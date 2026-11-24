using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace TalosDesk.Rdp;

/// <summary>
/// 用 Windows 自带的 Media Foundation 解 H.264(Annex B 字节流)。
///
/// 【为什么走 Media Foundation 而不是自己写解码器】
/// H.264 的预测/变换/补偿/去块滤波加起来是好几百行,写出来还必然比硬件慢。
/// Media Foundation 的 H.264 解码器在有显卡的机器上直接走 GPU,CPU 占用极低。
/// 而且它零依赖:Windows 自带,不用发版、不用管第三方库的 CVE 和体积。
///
/// 【为什么不用 WPF 的 MediaPlayer / MediaElement】
/// 那套是给播放文件用的,不做「喂一帧进去、拿一帧出来」这种逐帧控制,
/// 拿不到解码后的原始像素。
///
/// 【注意:Annex B】规范 2.2.4.4 说 AVC420 的码流遵循 [ITU-H.264] Annex B
/// 字节流格式 —— 也就是每段前面带 00 00 01 起始码。
/// Media Foundation 的 MFT 直接吃这个格式,不需要额外转封装。
///
/// 【★ 本类最重要的一条经验:必须 END_OF_STREAM + DRAIN 才能拿到帧】
/// 内置解码器(MSH264Decoder)在 ProcessInput 之后**不会**立刻吐出画面 ——
/// ProcessOutput 一律返回 MF_E_TRANSFORM_NEED_MORE_INPUT(0xC00D6D72)。
/// 必须显式发 MFT_MESSAGE_NOTIFY_END_OF_STREAM 再发 MFT_MESSAGE_COMMAND_DRAIN,
/// 它才会把攒下的帧吐出来。
///
/// 这条是实测出来的(不是查文档):用真实 H.264 码流逐个试过
///   · 喂一个 AU 后立刻取输出        → NEED_MORE,0 字节
///   · 喂完等 1 秒再取              → NEED_MORE,0 字节(不是异步时序问题)
///   · 喂完 END_OF_STREAM + DRAIN   → 353280 字节,正好是 640×368 的 NV12
///   · 输出缓冲 353280 / 471040 / 4147200 / 8MB 都是 NEED_MORE —— 与缓冲大小无关
/// 所以「解码器不出帧」不能靠调缓冲大小解决,只能靠 DRAIN。
///
/// 【★ 第二个经验:每个 AVC420 块必须开一个独立的解码会话】
/// GFX 通道里的每个 AVC420 块是一段**独立的码流**(规范 2.2.4.4),
/// 服务端不会跨块复用参考帧 —— 每一块都是自包含的(带自己的 SPS/PPS)。
/// 如果试图复用一个 transform 跨块解码,会遇到两个问题:
///   1. 每块都要 BEGIN_STREAMING / END_OF_STREAM / DRAIN,状态机很别扭;
///   2. 解码器的参考帧缓存(DPB)会被上一个块的残帧污染,解出来的画面会花。
/// 所以这里每次调用都开一个新会话、读完就扔。
///
/// 【性能】实测每次「枚举解码器 + 激活 + 设置类型 + 解一帧」约 4~6ms。
/// 对于一个 30fps 的流来说,每帧 5ms 是可以接受的(占了 16ms 预算的 1/3)。
/// MFStartup/MFShutdown 更贵(0.3ms/次)但真正贵的是枚举,所以把它提到进程级。
/// </summary>
internal static class MediaFoundationH264
{
    /// <summary>
    /// 解一段 Annex B 的 H.264,输出对齐尺寸的 NV12(YUV420p)像素。
    ///
    /// 【为什么输出 NV12 而不是 BGRA】
    /// Windows 自带的 H.264 解码器(MSH264Decoder)只输出 NV12/I420/YUY2 这类
    /// YUV 格式,不支持 RGB32。实测 GetOutputAvailableType 返回的前五项依次是
    /// NV12 / NV12(YUV2) / UYVY / I420 / YUY2 —— 没有 RGB32。
    /// 强行 SetOutputType(RGB32)会得到 MF_E_INVALIDMEDIATYPE(0xC00D36B4)。
    /// 所以 YUV→RGB 这一步必须我们自己做(见 <see cref="Yuv420ToBgra"/>),
    /// 而规范 3.3.8.3.1 恰好就规定了该怎么转(BT.709 全范围)。
    /// </summary>
    /// <param name="annexB">Annex B 字节流。</param>
    /// <param name="alignedWidth">按 16 对齐后的宽。</param>
    /// <param name="alignedHeight">按 16 对齐后的高。</param>
    /// <param name="nv12">输出的 NV12 像素(宽高按对齐值)。</param>
    /// <param name="note">失败原因。</param>
    public static bool TryDecodeAnnexB(
        byte[] annexB, int alignedWidth, int alignedHeight,
        out byte[] nv12, out string note)
    {
        nv12 = [];
        note = "";

        if (!EnsureStarted(out note))
            return false;

        try
        {
            return DecodeCore(annexB, alignedWidth, alignedHeight, out nv12, out note);
        }
        catch (Exception ex)
        {
            note = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// MFStartup 是进程级的全局初始化。重复调用会返回 MF_E_ALREADY_INITIALIZED,
    /// 所以这里用引用计数管起来:第一次进来初始化,进程退出时(最后一个用完)才关。
    ///
    /// 【为什么不能每块调一次】
    /// MFStartup/MFShutdown 一对实测 0.3ms。而一个 AVC420 块平均只有几 KB,
    /// 为了解一帧付 0.3ms 的启动开销不值当 —— 30fps 下就是每秒 9ms 白扔。
    /// </summary>
    private static readonly object _startupLock = new();
    private static int _startupCount;

    /// <summary>
    /// 系统里有没有 Media Foundation 组件(mfplat.dll)。
    ///
    /// 【为什么必须探】MF 不是 Windows 的必有组件:Server 默认不装「Media Foundation」
    /// 功能,N/KN 版(欧盟/韩国无媒体版)整个剥掉了它。这些机器上 mfplat.dll 不存在,
    /// CsWin32 生成的 DllImport 第一次调用就抛 DllNotFoundException —— 不探的话
    /// RDP 一连上就崩,而不是「画面差一点但能用」。
    ///
    /// 只探 DLL 和导出函数在不在,不做 MFStartup(那是 COM 初始化,有副作用)。
    /// 结果进程级缓存:组件不会在运行中凭空出现。
    /// </summary>
    public static bool IsAvailable
    {
        get
        {
            if (_mfAvailable is { } cached)
                return cached;

            var ok = NativeLibrary.TryLoad("mfplat.dll", out var handle);
            if (ok)
            {
                ok = NativeLibrary.TryGetExport(handle, "MFStartup", out _);
                NativeLibrary.Free(handle);
            }

            _mfAvailable = ok;
            return ok;
        }
    }

    private static bool? _mfAvailable;

    private static bool EnsureStarted(out string note)
    {
        note = "";

        // 组件缺席直接判失败,别走到 DllImport 抛异常那一步 ——
        // 调用方(渲染循环)拿的是 bool,异常穿透上去就是崩。
        if (!IsAvailable)
        {
            note = "系统未安装 Media Foundation 组件(mfplat.dll 缺失)";
            return false;
        }

        lock (_startupLock)
        {
            if (_startupCount > 0)
            {
                _startupCount++;
                return true;
            }

            try
            {
                var hr = PInvoke.MFStartup(MF_VERSION, MF_STARTUP_LITE);
                if (hr.Failed)
                {
                    note = $"MFStartup 失败 0x{hr.Value:X8}";
                    return false;
                }
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // 探针过了但加载仍失败(例如 DLL 在而依赖的组件被剥):
                // 同样按「不可用」处理,不向上抛。
                note = $"Media Foundation 加载失败: {ex.Message}";
                return false;
            }

            _startupCount = 1;
            return true;
        }
    }

    /// <summary>
    /// 释放一次 MFStartup 引用。计数归零时真正 MFShutdown。
    ///
    /// 【为什么不在每次解码后都调用】
    /// 内置解码器在 MFShutdown 之后仍可能持有资源,紧接着再 MFStartup
    /// 在某些机器上会拿到半初始化的状态。保持「进程活着就一直开着」最稳。
    /// </summary>
    public static void Release()
    {
        lock (_startupLock)
        {
            if (_startupCount > 0)
                _startupCount--;
        }
    }

    private static unsafe bool DecodeCore(
        byte[] annexB, int alignedWidth, int alignedHeight,
        out byte[] nv12, out string note)
    {
        nv12 = [];
        note = "";

        // 枚举解码器。输入类型用 MFT_REGISTER_TYPE_INFO 描述「我要解 H.264」。
        var inputType = new MFT_REGISTER_TYPE_INFO
        {
            guidMajorType = PInvoke.MFMediaType_Video,
            guidSubtype = PInvoke.MFVideoFormat_H264,
        };

        // 优先硬件解码,拿不到就退回软解。
        //
        // 【为什么不能只按 HARDWARE 过滤】HARDWARE 只是个「优先」标志,
        // 一旦同时带上 SORTANDFILTER,没有硬件解码器的机器(虚拟机、
        // 老机器、未装显卡驱动的服务器)会一个都枚举不到 —— count=0。
        // 微软自带的 H.264 软解是永远在的,所以必须留一条软解的退路。
        var lastNote = "";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var flags = attempt == 0
                ? MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER
                : MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER;

            var hr = PInvoke.MFTEnumEx(
                PInvoke.MFT_CATEGORY_VIDEO_DECODER,
                flags,
                inputType,
                null,
                out var activates,
                out var count);
            if (hr.Failed || count == 0 || activates == null)
                continue;

            var ok = TryDecoder(activates, count, annexB, alignedWidth, alignedHeight, out nv12, out note);
            ReleaseAll(activates, count);
            if (ok)
                return true;

            lastNote = note;
            note = attempt == 0
                ? $"硬件解码失败({note}),改用软解"
                : note;
        }

        note = lastNote.Length > 0 ? lastNote : "找不到可用的 H.264 解码器(硬件和软解都没有)";
        return false;
    }

    /// <summary>
    /// 逐个试枚举到的解码器,第一个能解出画面的就算成功。
    /// </summary>
    private static unsafe bool TryDecoder(
        IMFActivate_unmanaged** activates, uint count,
        byte[] annexB, int alignedWidth, int alignedHeight,
        out byte[] nv12, out string note)
    {
        nv12 = [];
        note = "";

        for (var i = 0; i < (int)count; i++)
        {
            // 【★ 必须用指针传,不能按值传】见 TryOne 的详细说明。
            var ok = TryOne(activates[i], annexB, alignedWidth, alignedHeight, out nv12, out note);
            if (ok)
                return true;
        }

        return false;
    }

    /// <summary>
    /// 用一个 IMFActivate 解一段码流。
    ///
    /// 【关键:必须用 ActivateObject,不能用 QueryInterface】
    /// 最初的实现走 QueryInterface(IMFTransform),实测直接返回
    /// E_NOINTERFACE(0x80004002) —— MFTEnumEx 给回来的 IMFActivate
    /// 虽然实现了 IMFTransform,但 COM 层的 QI 不认这个 IID。
    /// 而 ActivateObject(IID_IMFTransform) 是能正常拿到对象的。
    /// 这个坑很隐蔽:错误被 catch 住只记了个 note,函数返回 false,
    /// 表现是「解码永远失败」,但日志里看不出是哪一步错的。
    ///
    /// 【★★ 第二个坑(更致命):IMFActivate_unmanaged 只能按「指针」传】
    /// CsWin32 生成的 IMFActivate_unmanaged 是个 struct,里面**只有一个字段**:
    /// `private void** lpVtbl;` —— 也就是它只存了 vtable 指针,没有存真实的 COM 对象。
    /// 它的每个方法都长这样:
    ///
    ///     ((delegate*unmanaged[Stdcall]&lt;...&gt;)lpVtbl[33])(
    ///         (IMFActivate_unmanaged*)Unsafe.AsPointer(ref this), ...)
    ///
    /// 注意 `ref this` —— 传的是**当前这个 struct 自己的地址**当 native 的 this。
    /// 所以一旦把 struct 按值传给别的方法,方法里再调用它,this 指向的就是
    /// **栈上那个副本**,而不是 MFTEnumEx 给的那个真对象。
    ///
    /// 【后果】native 侧读到的 lpVtbl 恰好是对的(offset 0),
    /// 但它要访问对象自身的其它成员时(IMFActivate 内部有 m_pUnknown 等字段),
    /// 读到的就是栈上的垃圾 —— 表现是:
    ///   · SEHException,HRESULT 0x80004005(E_FAIL),"外部组件引发异常"
    ///   · 或者干脆 0xC0000005 访问违例,进程直接崩
    /// 而且崩溃点在 native 里,C# 的 try/catch 拦不住(只能变成 SEHException)。
    ///
    /// 【实测】把 activate 按值传给 TryOne → 必崩;
    /// 改成按指针传 &activates[i] → 一切正常。
    /// 排查这个问题花了不少时间:先怀疑 MFTEnumEx 的枚举 flags、
    /// 怀疑 vtable 槽位排错、怀疑 CsWin32 元数据版本 ——
    /// 最后靠「同一次枚举,原地调能成功,按值传就崩」这个对照实验才定位到。
    /// </summary>
    private static unsafe bool TryOne(
        IMFActivate_unmanaged* activate,
        byte[] annexB, int alignedWidth, int alignedHeight,
        out byte[] nv12, out string note)
    {
        nv12 = [];
        note = "";

        void* raw = activate->ActivateObject(IID_IMFTransform);
        if (raw == null)
        {
            note = "ActivateObject(IMFTransform) 失败";
            return false;
        }

        IMFTransform? transform = null;
        try
        {
            transform = (IMFTransform)Marshal.GetObjectForIUnknown((nint)raw);
            return DecodeWith(transform, annexB, alignedWidth, alignedHeight, out nv12, out note);
        }
        catch (Exception ex)
        {
            note = ex.Message;
            return false;
        }
        finally
        {
            if (transform is not null)
                _ = Marshal.ReleaseComObject(transform);
            else
                Marshal.Release((nint)raw);
        }
    }

    private static bool DecodeWith(
        IMFTransform transform, byte[] annexB, int alignedWidth, int alignedHeight,
        out byte[] nv12, out string note)
    {
        nv12 = [];
        note = "";

        // ---- 输入类型 ----
        //
        // 【关键:MF_MT_MAJOR_TYPE 必须用 SetGUID】
        // 写成 SetString("Video") 会被解码器拒绝(E_INVALIDARG 0x80070057)。
        // 这个属性的类型是 GUID,值是 MFMediaType_Video。
        //
        // 另外别设 MF_MT_FRAME_SIZE:真实尺寸要等解码器读完 SPS 才知道,
        // 提前写死反而会让它拒绝(实测加了这个属性也一样 NEED_MORE,没用)。
        var hr = PInvoke.MFCreateMediaType(out var inputType);
        if (hr.Failed || inputType is null)
        {
            note = $"创建 H.264 输入类型失败 0x{hr.Value:X8}";
            return false;
        }

        try
        {
            inputType.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
            inputType.SetGUID(PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_H264);

            try
            {
                transform.SetInputType(0, inputType, 0);
            }
            catch (Exception ex)
            {
                note = $"设置 H.264 输入类型失败: {ex.Message}";
                return false;
            }
        }
        finally
        {
            _ = Marshal.ReleaseComObject(inputType);
        }

        // ---- 输出类型 ----
        //
        // 【关键:输出类型必须向 MFT 要,不能自己造】
        // 自己造一个 RGB32 塞进去会得到 MF_E_INVALIDMEDIATYPE(0xC00D36B4) ——
// 内置 H.264 解码器根本不支持 RGB32 输出。
        // GetOutputAvailableType 给出来的第一项是 NV12,直接用它。
        if (!TrySetOutputType(transform, out note))
            return false;

        // BEGIN_STREAMING:让解码器分配内部资源。
        try
        {
            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        }
        catch (Exception ex)
        {
            note = $"BEGIN_STREAMING 失败: {ex.Message}";
            return false;
        }

        // ---- 喂码流 ----
        //
        // 【关键:一个 sample 喂一个访问单元(AU),不是一个 NAL】
        // 内置解码器是按「访问单元」推进状态机的:
        // 一个 AU = 参数集(SPS/PPS)+ 可选 SEI + 一个 VCL NAL(1/5)。
        // 逐 NAL 喂会一直 NEED_MORE(实测四种喂法都试过:逐 NAL、整段一个 sample、
        // SPS+PPS+IDR 一个 sample —— 都得靠 DRAIN 才出帧,但整段/AU 的方式
        // 一次 DRAIN 就能拿到 4 帧,逐 NAL 只能拿到 1 帧,说明 AU 切分是对的)。
        var aus = SplitAccessUnits(annexB);
        if (aus.Count == 0)
        {
            note = "码流里找不到 NAL(没有起始码?)";
            return false;
        }

        var time = 0L;
        const long frameDuration = 10000000L / 30;
        for (var i = 0; i < aus.Count; i++)
        {
            if (!Feed(transform, aus[i], time, frameDuration, out note))
                return false;
            time += frameDuration;
        }

        // ---- 收尾:这一步是能不能出画面的关键 ----
        //
        // 【关键:必须 END_OF_STREAM + DRAIN】
        // 不发这两条,ProcessOutput 永远返回 NEED_MORE_INPUT,
        // 画面一块都出不来。详见类注释里的实测记录。
        try
        {
            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_DRAIN, 0);
        }
        catch (Exception ex)
        {
            note = $"结束流失败: {ex.Message}";
            return false;
        }

        // 把 DRAIN 出来的帧全取走。解码器是「延迟输出」的:
        // 喂了 N 个 AU 就可能吐出 N 帧(实测喂 4 个 IDR + DRAIN 拿到 4 帧)。
        // 我们只取最后一帧 —— 前面的帧是同一个画面的重复(IDR 自包含)。
        byte[]? last = null;
        for (var i = 0; i < 16; i++)
        {
            if (!TryTakeOutput(transform, alignedWidth, alignedHeight, out var frame, out note))
            {
                // note 非空 = 真出错;note 为空 = 只是暂时没有帧(正常的 NEED_MORE)。
                if (note.Length > 0)
                    return false;
                break;
            }

            last = frame;
        }

        if (last is null || last.Length == 0)
        {
            note = "解码器没有输出任何画面";
            return false;
        }

        nv12 = last;
        return true;
    }

    /// <summary>
    /// 问解码器要它支持的输出类型并设置上去。
    ///
    /// 【★ 必须显式设 MF_MT_DEFAULT_STRIDE】不设的话解码器按宽度取行距,
    /// 而实际行距可能比宽度大(每行补齐到 16/32 的倍数)——
    /// 于是取出来的字节每行错开几个像素,满屏噪点。
    /// </summary>
    internal static bool TrySetOutputType(IMFTransform transform, out string note)
    {
        note = "";

        for (var i = 0u; i < 8u; i++)
        {
            IMFMediaType? type = null;
            try
            {
                transform.GetOutputAvailableType(0, i, out type);
            }
            catch
            {
                // 枚举完了,或者一个都没有
                break;
            }

            if (type is null)
                break;

            try
            {
                transform.SetOutputType(0, type, 0);
                return true;
            }
            catch
            {
                // 这一项不支持,试下一项
            }
        }

        note = "解码器没有可用的输出类型";
        return false;
    }

    /// <summary>
    /// 从**当前输出类型**里读行距(MF_MT_DEFAULT_STRIDE)。
    ///
    /// 返回 0 表示「没有这一项」—— 那就退回用画面宽度当行距
    /// (大多数解码器在宽度 16 对齐时就是这样)。
    /// </summary>
    internal static int GetOutputStride(IMFTransform transform)
    {
        try
        {
            transform.GetOutputCurrentType(0, out var type);
            if (type is null)
                return 0;

            try
            {
                type.GetUINT32(MfMtDefaultStride, out var stride);

                // 行距可能是负的(某些解码器用负数表示「从后往前」)。
                return (int)stride;
            }
            finally
            {
                _ = Marshal.ReleaseComObject(type);
            }
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 从**当前输出类型**里读画幅尺寸(MF_MT_FRAME_SIZE)。
    ///
    /// 【★ 为什么必须读】MF 的解码器输出的是**裁剪后**的尺寸,
    /// 不是「按 16 对齐」的尺寸。
    /// H.264 的 SPS 里带裁剪参数(frame_cropping_offset),
    /// 编码器可以把 1460×850 编码成 1472×864 的宏块画幅,
    /// 但显示尺寸只有 1460×850。
    ///
    /// 我们之前按「对齐尺寸」去取字节(以为输出是 1472×864),
    /// 实际输出只有 1460×850 —— 于是色度平面整体偏移,
    /// **每行的色度都取自错误的位置** → 横向条纹。
    ///
    /// 规范:mfapi.h,`MF_MT_FRAME_SIZE`(高 32 位是宽,低 32 位是高)。
    /// </summary>
    internal static (int Width, int Height) GetOutputSize(IMFTransform transform)
    {
        try
        {
            transform.GetOutputCurrentType(0, out var type);
            if (type is null)
                return (0, 0);

            try
            {
                // 【★ MF_MT_FRAME_SIZE 是 UINT64,不是 UINT32】
                // 规范:mfapi.h —— `MF_MT_FRAME_SIZE {UINT64 (HI32(Width),LO32(Height))}`。
                // 高 32 位是宽、低 32 位是高。
                //
                // 用 GetUINT32 读它 → 属性类型不匹配 → 直接抛异常 →
                // 尺寸永远读不到(被 catch 吞掉返回 0,0)。
                type.GetUINT64(PInvoke.MF_MT_FRAME_SIZE, out var size);
                var w = (int)(size >> 32);
                var h = (int)(size & 0xFFFFFFFF);
                return (w, h);
            }
            finally
            {
                _ = Marshal.ReleaseComObject(type);
            }
        }
        catch
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// 按 **AUD(NAL type 9)** 把码流分组为「访问单元」(AU)。
    ///
    /// 【★ 为什么必须按 AUD 切,不能按 VCL NAL 切】
    /// 一帧画面在 H.264 里可能被编码成**多个 slice**(实测服务端每个画面都发 4 个 slice)。
    /// 解码器要收齐这一帧的所有 slice 才吐一帧 —— 只喂 1/4 帧的话,
    /// ProcessOutput 会一直返回 MF_E_TRANSFORM_NEED_MORE_INPUT,永远出不来画面。
    ///
    /// 旧的 <see cref="SplitAccessUnits"/> 按「遇到一个 VCL NAL(type 1/5)就切一刀」,
    /// 于是把一帧的 4 个 slice 拆成 4 个 AU —— 这正是之前 AVC444 帧帧失败的直接原因。
    ///
    /// 【★ 切分规则:AUD 到下一个 AUD 之间 = 一个完整 AU】
    /// AUD(Access Unit Delimiter)是 H.264 专门用来标记「访问单元边界」的 NAL。
    /// 一个 AU 可能含多个 slice,也可能含 SEI/SPS/PPS —— 全部归在一起。
    /// 所以正确规则是:**遇到 AUD 就开一个新 AU,遇到下一个 AUD 才收尾**,
    /// 而不是遇到 slice 就收尾。
    ///
    /// 实测服务端每块码流的结构:
    ///   块 000 = AUD, SPS, PPS, SEI×2, IDR×4   → 1 个 AU
    ///   块 001 = AUD, P×4                       → 1 个 AU
    /// 每块开头都有 AUD,正好对齐「一块 = 一帧」。
    ///
    /// 【兼容性】没有 AUD 的码流(比如老服务器的 AVC420)退回按 VCL 切,
    /// 保持和以前一致的行为。
    /// </summary>
    public static List<byte[]> SplitAccessUnitsByAud(byte[] data)
    {
        var nals = SplitAnnexB(data);
        if (!nals.Any(n => n.Type == 9))
            return SplitAccessUnits(data);

        var result = new List<byte[]>();
        var current = new List<byte>();
        var seenAud = false;

        foreach (var nal in nals)
        {
            if (nal.Type == 9)
            {
                // AUD 是分界符:上一个 AU 到此结束(含它的参数集)。
                if (seenAud && current.Count > 0)
                {
                    result.Add(current.ToArray());
                    current.Clear();
                }

                current.AddRange(nal.Data);
                seenAud = true;
                continue;
            }

            current.AddRange(nal.Data);
        }

        if (current.Count > 0)
            result.Add(current.ToArray());

        return result;
    }

    /// <summary>
    /// 开一个常驻的解码会话:枚举解码器 → 激活 → 设置输入/输出类型 → BEGIN_STREAMING。
    ///
    /// 【和 TryDecodeAnnexB 的区别】那个是「一次性」的:解完一整段就 END_OF_STREAM+DRAIN
    /// 把解码器丢掉。这个是给 AVC444 用的 —— 那边的码块是一条**连续的**码流,
    /// P 帧要引用前一帧,解码器必须跨块存活。
    ///
    /// 返回 null 表示开不出来(硬件和软解都试过了),原因在 <paramref name="note"/>。
    /// </summary>
    public static IMFTransform? TryCreateSession(out string note)
    {
        return TryCreateSession(hardwareFirst: true, out note);
    }

    /// <summary>
    /// 开一个常驻的解码会话,可指定优先用硬件还是软件解码。
    ///
    /// 【为什么有时要指定软件】硬件解码器(DXVA)有较深的流水线:
    /// 实测它要攒够约 22 帧才吐第一帧,之后才稳定成一帧一帧出。
    /// 软件解码器没有这个攒批行为,延迟低得多。
    /// </summary>
    public static unsafe IMFTransform? TryCreateSession(bool hardwareFirst, out string note)
    {
        note = "";

        if (!EnsureStarted(out note))
            return null;

        var inputType = new MFT_REGISTER_TYPE_INFO
        {
            guidMajorType = PInvoke.MFMediaType_Video,
            guidSubtype = PInvoke.MFVideoFormat_H264,
        };

        var lastNote = "";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var useHardware = hardwareFirst ? attempt == 0 : attempt == 1;
            var flags = useHardware
                ? MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER
                : MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER;

            var hr = PInvoke.MFTEnumEx(
                PInvoke.MFT_CATEGORY_VIDEO_DECODER,
                flags,
                inputType,
                null,
                out var activates,
                out var count);
            if (hr.Failed || count == 0 || activates == null)
                continue;

            for (var i = 0; i < (int)count; i++)
            {
                var transform = TryActivate(activates[i], out var activateNote);
                if (transform is null)
                {
                    lastNote = activateNote;
                    continue;
                }

                if (TryPrepare(transform, out var prepareNote))
                {
                    ReleaseAll(activates, count);
                    return transform;
                }

                lastNote = prepareNote;
                _ = Marshal.ReleaseComObject(transform);
            }

            ReleaseAll(activates, count);
        }

        note = lastNote.Length > 0 ? lastNote : "找不到可用的 H.264 解码器(硬件和软解都没有)";
        return null;
    }

    /// <summary>激活一个 IMFActivate,拿到 IMFTransform。</summary>
    private static unsafe IMFTransform? TryActivate(IMFActivate_unmanaged* activate, out string note)
    {
        note = "";

        void* raw = activate->ActivateObject(IID_IMFTransform);
        if (raw == null)
        {
            note = "ActivateObject(IMFTransform) 失败";
            return null;
        }

        try
        {
            return (IMFTransform)Marshal.GetObjectForIUnknown((nint)raw);
        }
        catch (Exception ex)
        {
            note = ex.Message;
            Marshal.Release((nint)raw);
            return null;
        }
    }

    /// <summary>设置输入/输出类型并开始流式处理。</summary>
    internal static bool TryPrepareSession(IMFTransform transform, out string note)
    {
        return TryPrepare(transform, out note);
    }

    /// <summary>
    /// CODECAPI_AVLowLatencyMode 的属性 GUID。
    ///
    /// 【这是本项目 H.264 实时解码的**关键开关**】
    /// Media Foundation 自带的 H.264 解码器内部有一个**重排序缓冲**,
    /// 默认要攒够约 25 帧才吐出第一帧,之后才稳定成一帧一帧出。
    ///
    /// 实测(192.0.2.10 抓的 43 块真实 AVC444v2 码流):
    ///   · 不设这个开关:前 22 块一块画面都不出,第 22 块起才正常,
    ///     而且**轮询 5 秒也催不出来**(说明不是后台线程没被唤醒,
    ///     是解码器按自己的节奏攒批)。
    ///   · 线上表现:20 秒 52 帧(2.6 fps),其中 23 块直接失败。
    ///
    /// 设上之后解码器不再为重排序攒帧,喂一帧出一帧 —— 这正是
    /// 远程桌面这种「实时、低延迟」场景要的。
    ///
    /// 规范:MSDN「CODECAPI_AVLowLatencyMode property (Codecapi.h)」。
    /// 注意 **MF 的 H.264 解码器这一项用的是 VT_UI4**,不是 VT_BOOL ——
    /// 所以要用 SetUINT32(而不是 SetBool),设错类型解码器会忽略掉。
    /// </summary>
    private static readonly Guid CodecApiAvLowLatencyMode =
        new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    /// <summary>
    /// MF_MT_DEFAULT_STRIDE:解码输出的**行距**(每行多少字节)。
    ///
    /// 【为什么必须读它】NV12 的行距不一定等于画面宽度 ——
    /// 解码器常把每行补齐到 16 或 32 的倍数(1440 这种不对齐的
    /// 宽度尤其明显)。按宽度算行距去取字节,每行就会错开几个像素,
    /// 逐行累积下来画面被斜着切开 —— **表现是满屏噪点**,
    /// 而且解码日志会显示「成功、零失败」,极难定位。
    ///
    /// 规范:mfapi.h,`MF_MT_DEFAULT_STRIDE`。
    /// </summary>
    private static readonly Guid MfMtDefaultStride =
        new("644B4E48-1E02-4516-B0EB-C01CA9D49AC6");

    /// <summary>
    /// 行距属性的 GUID —— 暴露成 internal 让测试能跟 SDK 的权威值比对。
    ///
    /// 【为什么必须暴露】GUID 写错一个字符,MF **不会报错**:
    /// GetUINT32 只是「查不到这个属性」,抛异常,被 catch 吞掉,
    /// 于是行距静悄悄变成 0 → 按宽度取字节 → 逐行累积剪切 → 满屏噪点,
    /// 而解码统计显示「成功、零失败」。
    /// 这种错肉眼根本看不出来,所以让测试钉住。
    /// </summary>
    internal static Guid MfMtDefaultStrideGuid => MfMtDefaultStride;

    /// <summary>
    /// 打开解码器的低延迟模式。
    ///
    /// 【失败不致命】有的解码器不支持这一项(硬解的 DXVA 管线有时会拒),
    /// 那就退回默认行为(攒够一批再吐)—— 画面会晚一点出来,但不会错。
    /// </summary>
    private static bool TryEnableLowLatency(IMFTransform transform)
    {
        try
        {
            transform.GetAttributes(out var attributes);
            if (attributes is null)
                return false;

            try
            {
                attributes.SetUINT32(CodecApiAvLowLatencyMode, 1);
                return true;
            }
            finally
            {
                _ = Marshal.ReleaseComObject(attributes);
            }
        }
        catch (Exception)
        {
            // 这个接口是可选的(MFT 可以不实现 GetAttributes),
            // 不支持就当没开,不影响别的。
            return false;
        }
    }

    private static bool TryPrepare(IMFTransform transform, out string note)
    {
        note = "";

        // 【顺序很重要】低延迟模式要在 SetInputType **之前**设上 ——
        // 解码器是照着输入类型来配自己的流水线的,事后改来不及。
        var lowLatency = TryEnableLowLatency(transform);

        var hr = PInvoke.MFCreateMediaType(out var inputType);
        if (hr.Failed || inputType is null)
        {
            note = $"创建 H.264 输入类型失败 0x{hr.Value:X8}";
            return false;
        }

        try
        {
            inputType.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
            inputType.SetGUID(PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_H264);

            try
            {
                transform.SetInputType(0, inputType, 0);
            }
            catch (Exception ex)
            {
                note = $"设置 H.264 输入类型失败: {ex.Message}";
                return false;
            }
        }
        finally
        {
            _ = Marshal.ReleaseComObject(inputType);
        }

        if (!TrySetOutputType(transform, out note))
            return false;

        try
        {
            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
        }
        catch (Exception ex)
        {
            note = $"BEGIN_STREAMING 失败: {ex.Message}";
            return false;
        }

        LastLowLatencyEnabled = lowLatency;
        return true;
    }

    /// <summary>
    /// 最近一次开出来的解码器有没有成功打开低延迟模式。
    ///
    /// 【为什么要记】低延迟模式打不开的话,解码器会攒够约 25 帧才吐第一帧 ——
    /// 现象是「连上后前几秒画面空白」。这个标记让日志能一眼看出是不是这个原因。
    /// </summary>
    public static bool LastLowLatencyEnabled { get; private set; }

    /// <summary>
    /// 喂一个访问单元给解码器。
    /// </summary>
    internal static unsafe bool Feed(
        IMFTransform transform, byte[] au, long time, long duration, out string note)
    {
        note = "";

        var hr = PInvoke.MFCreateSample(out var sample);
        if (hr.Failed || sample is null)
        {
            note = $"创建样本失败 0x{hr.Value:X8}";
            return false;
        }

        try
        {
            hr = PInvoke.MFCreateMemoryBuffer((uint)au.Length, out var buffer);
            if (hr.Failed || buffer is null)
            {
                note = $"创建缓冲失败 0x{hr.Value:X8}";
                return false;
            }

            try
            {
                unsafe
                {
                    byte* ptr;
                    uint maxLen;
                    uint curLen;
                    buffer.Lock(out ptr, out maxLen, out curLen);
                    if (ptr == null)
                    {
                        note = "锁定缓冲失败";
                        return false;
                    }

                    try
                    {
                        fixed (byte* src = au)
                        {
                            Buffer.MemoryCopy(src, ptr, au.Length, au.Length);
                        }
                    }
                    finally
                    {
                        buffer.Unlock();
                    }
                }

                buffer.SetCurrentLength((uint)au.Length);
                sample.AddBuffer(buffer);

                // 时间戳必须给:PTS 为 0xFFFFFFFF 的样本很多解码器直接拒收。
                sample.SetSampleTime(time);
                sample.SetSampleDuration(duration);

                try
                {
                    transform.ProcessInput(0, sample, 0);
                }
                catch (Exception ex)
                {
                    // 【为什么要带 HRESULT】
                    // MF_E_NOTACCEPTING(0xC00D36B5)= 解码器输入队列满了,
                    // MF_E_INVALIDREQUEST(0xC00D36B5 附近的码)= 流状态不对。
                    // 这两个错误的区别决定了策略:
                    //   · 队列满 → 要先把输出取出来(流控)
                    //   · 状态不对 → 解码器已经进入 drain 状态,得重新 START_OF_STREAM
                    LastInputHResult = ex.HResult;
                    note = $"喂输入失败 0x{ex.HResult:X8}: {ex.Message}";
                    return false;
                }

                LastInputHResult = 0;
                return true;
            }
            finally
            {
                _ = Marshal.ReleaseComObject(buffer);
            }
        }
        finally
        {
            _ = Marshal.ReleaseComObject(sample);
        }
    }

    /// <summary>
    /// 取一帧输出。
    ///
    /// 返回 true 表示拿到了一帧(在 <paramref name="frame"/> 里);
    /// 返回 false 表示暂时没有帧 —— **这不是错误**,解码器可能还在攒数据。
    /// 真出错了原因在 <paramref name="note"/> 里。
    /// </summary>
    internal static bool TryTakeOutput(
        IMFTransform transform, int alignedWidth, int alignedHeight,
        out byte[] frame, out string note)
    {
        frame = [];
        note = "";

        for (var attempt = 0; attempt < 4; attempt++)
        {
            // 输出 sample 必须自己分配:解码器的 MFT_OUTPUT_STREAM_INFO.flags
            // 是 0x00000007(WHOLE_SAMPLES | SINGLE_SAMPLE_PER_BUFFER | FIXED_SAMPLE_SIZE),
            // 没有 MFT_OUTPUT_STREAM_PROVIDES_SAMPLES(0x100)—— 意味着它不自己分配。
            var hr = PInvoke.MFCreateSample(out var outSample);
            if (hr.Failed || outSample is null)
            {
                note = $"创建输出样本失败 0x{hr.Value:X8}";
                return false;
            }

            try
            {
                // 缓冲给足:解码器报的 cbSize 是「最大分辨率」的量(实测 4147200
                // = 1920×1080×2),给小了会写不下。给大一点无所谓,
                // 实际写入的是 w×h×1.5。
                var needed = (uint)Math.Max(
                    alignedWidth * alignedHeight * 3 / 2,
                    alignedWidth * alignedHeight * 2);
                hr = PInvoke.MFCreateMemoryBuffer(needed, out var outBuffer);
                if (hr.Failed || outBuffer is null)
                {
                    note = $"创建输出缓冲失败 0x{hr.Value:X8}";
                    return false;
                }

                try
                {
                    outSample.AddBuffer(outBuffer);

                    var outputs = new MFT_OUTPUT_DATA_BUFFER[1];
                    outputs[0].dwStreamID = 0;
                    outputs[0].pSample = outSample;

                    try
                    {
                        transform.ProcessOutput(0, 1, outputs, out _);
                    }
                    catch (Exception ex)
                    {
                        var hrCode = ex.HResult;

                        // 【诊断用】记下每次取输出的 HRESULT。
                        // 异步 MFT 的行为很反直觉:喂完不取 → 一帧都取不到;
                        // 边喂边取 → 隔二十几帧才开始出。这个序列是定位问题的关键线索。
                        LastOutputHResult = hrCode;

                        // STREAM_CHANGE:解码器读完 SPS 才知道真实尺寸,
                        // 于是要求重新协商输出类型。必须响应它,否则永远出不来画面。
                        if (hrCode == HResultStreamChange)
                        {
                            if (!TrySetOutputType(transform, out note))
                                return false;
                            continue;
                        }

                        // NEED_MORE_INPUT:还没攒够一帧,不是错误。
                        if (hrCode == HResultNeedMoreInput)
                            return false;

                        note = $"取输出失败 0x{hrCode:X8}: {ex.Message}";
                        return false;
                    }

                    LastOutputHResult = 0;

                    if (outputs[0].pSample is null)
                        return false;

                    // 【★ 不能在这里 ReleaseComObject(outputs[0].pSample)】
                    // outputs[0].pSample 就是上面创建的 outSample —— 是同一个对象。
                    // 释放它一次,下面的 finally 就会再释放一次,变成双重释放,
                    // COM 直接把进程打挂(0xC0000409 栈缓冲区溢出)。
                    //
                    // 这个 bug 表现为「跑解码测试时测试宿主进程崩溃」,
                    // 堆栈里只有 ProcessOutput,非常难定位 ——
                    // 因为崩的是原生代码,C# 侧的 try/finally 完全拦不住。
                    // 【★★ 尺寸和行距都必须问 MF,不能想当然】
                    //
                    // MF 的解码器输出的是**裁剪后**的尺寸(1460×850),
                    // 不是「按 16 对齐」的尺寸(1472×864)。
                    // SPS 里有 frame_cropping_offset,编码器把 1460×850
                    // 编码成 1472×864 的宏块画幅,显示时裁回 1460×850。
                    //
                    // 之前按对齐尺寸取字节 → 色度平面整体错位 →
                    // 每行色度取自错误位置 → **横向条纹**。
                    //
                    // 所以这里:先问 MF 真实输出多大、行距多少,再按那个取。
                    var (mfW, mfH) = GetOutputSize(transform);
                    var stride = GetOutputStride(transform);
                    LastOutputStride = stride;
                    LastOutputWidth = mfW;
                    LastOutputHeight = mfH;

                    // MF 报的尺寸优先;报不出来才用调用方传的。
                    var outW = mfW > 0 ? mfW : alignedWidth;
                    var outH = mfH > 0 ? mfH : alignedHeight;

                    if (!TryExtract(outputs[0].pSample, outW, outH, stride,
                            out frame, out note))
                        return false;

                    return frame.Length > 0;
                }
                finally
                {
                    _ = Marshal.ReleaseComObject(outBuffer);
                }
            }
            finally
            {
                _ = Marshal.ReleaseComObject(outSample);
            }
        }

        return false;
    }

    /// <summary>
    /// 从输出样本里把像素抠出来,整理成**紧凑的 NV12**。
    ///
    /// 【★★ 行距(stride)必须逐行处理,不能整块 memcpy】
    /// MF 的 NV12 输出,每行的实际字节数是 **stride**,不一定等于画面宽度 ——
    /// 解码器常把每行补齐到 16/32 的倍数。
    ///
    /// 整块 memcpy 的后果:色度平面整体偏移了 (stride-width)×行数 字节,
    /// 于是每行的色度都取自上一行 —— **画面被横向撕裂成彩色条纹**,
    /// 表现就是满屏噪点。而解码日志显示「成功、零失败」。
    ///
    /// 所以这里按 stride 逐行拷:
    ///   · Y 平面:每行取 width 字节,跳到下一行时跳过 (stride-width) 字节;
    ///   · UV 平面:同理,每行取 width 字节(一半 U 一半 V 交错)。
    ///
    /// 输出的紧凑 NV12 布局是 [Y w×h][UV 交错 w×h/2],后续代码按这个读。
    /// </summary>
    /// <param name="sample">输出样本。</param>
    /// <param name="width">画面宽(按 16 对齐)。</param>
    /// <param name="height">画面高(按 16 对齐)。</param>
    /// <param name="stride">解码器给的行距;0 或负数表示「等于宽度」。</param>
    private static bool TryExtract(
        IMFSample sample, int width, int height, int stride, out byte[] nv12, out string note)
    {
        nv12 = [];
        note = "";

        sample.ConvertToContiguousBuffer(out var buffer);
        if (buffer is null)
        {
            note = "取输出缓冲失败";
            return false;
        }

        try
        {
            unsafe
            {
                byte* ptr;
                uint maxLen;
                uint curLen;
                buffer.Lock(out ptr, out maxLen, out curLen);
                if (ptr == null)
                {
                    note = "锁定输出失败";
                    return false;
                }

                try
                {
                    // 行距:负数表示「从后往前」(有些解码器这么干),取绝对值。
                    var lumaStride = Math.Abs(stride);
                    if (lumaStride < width)
                        lumaStride = width;

                    var ySize = (long)lumaStride * height;
                    var uvSize = (long)lumaStride * height / 2;
                    var need = ySize + uvSize;
                    if (curLen < need)
                    {
                        // 解码器给的字节数比「按行距算出来的」少 ——
                        // 说明行距猜错了,退回按宽度算(宁可少也不要错位)。
                        lumaStride = width;
                        ySize = (long)lumaStride * height;
                        uvSize = (long)lumaStride * height / 2;
                        need = ySize + uvSize;
                        if (curLen < need)
                        {
                            note = $"输出数据不足 {curLen} 字节,需要 {need}";
                            return false;
                        }
                    }

                    var yLen = width * height;
                    var uvLen = width * height / 2;
                    nv12 = new byte[yLen + uvLen];

                    // Y 平面:逐行拷,每行 width 字节。
                    for (var y = 0; y < height; y++)
                    {
                        var src = (long)y * lumaStride;
                        var dst = (long)y * width;
                        new ReadOnlySpan<byte>(ptr + src, width)
                            .CopyTo(new Span<byte>(nv12, (int)dst, width));
                    }

                    // UV 平面:紧跟 Y 平面之后,同样逐行拷。
                    // NV12 里 UV 是交错的,一行 width 字节(= width/2 对 U/V)。
                    var uvSrcBase = ySize;
                    var uvDstBase = (long)yLen;
                    for (var y = 0; y < height / 2; y++)
                    {
                        var src = uvSrcBase + (long)y * lumaStride;
                        var dst = uvDstBase + (long)y * width;
                        new ReadOnlySpan<byte>(ptr + src, width)
                            .CopyTo(new Span<byte>(nv12, (int)dst, width));
                    }
                }
                finally
                {
                    buffer.Unlock();
                }
            }

            return true;
        }
        finally
        {
            _ = Marshal.ReleaseComObject(buffer);
        }
    }

    /// <summary>
    /// 按 Annex B 起始码把码流切成 NAL 单元。
    ///
    /// 起始码有两种:4 字节的 00 00 00 01 和 3 字节的 00 00 01。
    /// 切出来的每一段都**带着自己的起始码** —— 解码器要靠它识别 NAL 边界。
    ///
    /// 【★ 这里曾经有一个严重的 bug】
    /// 原来的实现只返回 byte[],NAL 头位置靠「硬编码 nal[3]」推断。
    /// 但 3 字节起始码的 NAL 头在 nal[3],4 字节起始码的 NAL 头在 nal[4] ——
    /// 硬编码 [3] 对 4 字节起始码就偏了一位,会把 SPS(类型 7)读成 1,
    /// 于是 SPS 解析失败、真实尺寸拿不到。
    /// 现在返回 <see cref="H264Nal"/>,头位置由切分时一并记下。
    /// </summary>
    public static List<H264Nal> SplitAnnexB(byte[] data)
    {
        var result = new List<H264Nal>();
        var starts = new List<(int Offset, int Length)>();

        for (var i = 0; i + 3 <= data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0)
                continue;

            if (data[i + 2] == 1)
            {
                starts.Add((i, 3));
                i += 2;
            }
            else if (i + 4 <= data.Length && data[i + 2] == 0 && data[i + 3] == 1)
            {
                starts.Add((i, 4));
                i += 3;
            }
        }

        for (var k = 0; k < starts.Count; k++)
        {
            var (offset, length) = starts[k];
            var end = k + 1 < starts.Count ? starts[k + 1].Offset : data.Length;
            if (end > offset)
                result.Add(new H264Nal(data[offset..end], length));
        }

        return result;
    }

    /// <summary>
    /// 把码流分组为「访问单元」(AU)。
    ///
    /// 【AU 是什么】一个 AU = 参数集(SPS=7 / PPS=8)+ 可选 SEI(6)+ 一个 VCL NAL(1 或 5)。
    /// 解码器的状态机以 AU 为单位推进 —— 一个 sample 装一个 AU。
    ///
    /// 【怎么分】从头扫,把「下一个 VCL NAL 到来之前」的所有 NAL 归为一个 AU。
    /// 结尾如果还剩一堆(比如只有 SEI 没跟上 VCL),也算一个 AU。
    /// </summary>
    public static List<byte[]> SplitAccessUnits(byte[] data)
    {
        var result = new List<byte[]>();
        var current = new List<byte>();

        foreach (var nal in SplitAnnexB(data))
        {
            current.AddRange(nal.Data);

            // 1 = 非 IDR 切片,5 = IDR 切片:这两种是「画面」,一个 AU 到此结束。
            if (nal.Type is 1 or 5)
            {
                result.Add(current.ToArray());
                current.Clear();
            }
        }

        if (current.Count > 0)
            result.Add(current.ToArray());

        return result;
    }

    private static unsafe void ReleaseAll(IMFActivate_unmanaged** activates, uint count)
    {
        // IMFActivate 数组:每个元素 Release 一次,再整体释放数组内存。
        //
        // 【注意:也要用指针形式】activates[i] 本身就是一个 IMFActivate* 槽位,
        // 按值取出来再调 Release() 会把 native 的 this 指向栈上的副本 —— 同一个坑。
        for (var i = 0; i < (int)count; i++)
            activates[i]->Release();
        Marshal.FreeCoTaskMem((IntPtr)activates);
    }

    /// <summary>
    /// 把 NV12(YUV420p)转成 BGRA。
    ///
    /// 【为什么用 BT.709 全范围】MS-RDPEGFX 3.3.8.3.1 明确规定:
    /// AVC 的色彩转换基于 **full-range BT.709**。用 BT.601 或 limited range
    /// 都会让颜色整体偏色 —— 那种「解码了但看着不对」的 bug 最难查。
    ///
    /// 公式(full range,即 Y/U/V 都是 0~255 映射):
    ///   R = Y + 1.5748 * V
    ///   G = Y - 0.1873 * U - 0.4681 * V
    ///   B = Y + 1.8556 * U
    /// 其中 U、V 已经减掉了 128 的中心值。
    ///
    /// 【★★ NV12 的色度是**交错**的】
    /// 布局是 [ Y 平面 w×h ][ U0 V0 U1 V1 … ],
    /// 不是 I420 的 [Y][U 平面][V 平面]。
    /// 按 I420 读会拿到「U、V 交替」的字节,色度彻底串掉 ——
    /// 表现是满屏彩色噪点。判据见 tools/rdp-check/AvcLayout.cs。
    ///
    /// 【性能】四个色度乘积按 2×2 块共享(U/V 本来就是四个像素一份),
    /// 大帧按行并行。每个像素的运算顺序与标量版完全一致(double 结合顺序不动),
    /// 输出位精确 —— 由 YuvConversionTests 对着标量参考实现逐字节钉住。
    /// </summary>
    public static byte[] Yuv420ToBgra(byte[] nv12, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        if (nv12.Length < width * height * 3 / 2)
            return bgra;

        var uvOffset = width * height;
        var chromaWidth = width / 2;

        void ConvertRow(int y)
        {
            var row = y * width;
            // NV12 里一行色度是 chromaWidth 对(U,V 成对)。
            var chromaRow = uvOffset + (y / 2) * chromaWidth * 2;

            var x = 0;
            for (; x + 1 < width; x += 2)
            {
                // x 是偶数,(x/2)*2 == x:一对 U/V 供本行相邻两个像素。
                var chroma = chromaRow + x;
                double u = nv12[chroma] - 128;
                double v = nv12[chroma + 1] - 128;

                // 色度乘积提升到块级:四个像素只算一遍。
                var rAdd = 1.5748 * v;
                var gSubU = 0.1873 * u;
                var gSubV = 0.4681 * v;
                var bAdd = 1.8556 * u;

                var i = (row + x) * 4;
                for (var k = 0; k < 2; k++)
                {
                    var yy = nv12[row + x + k];
                    // G 保持 (yy - 0.1873u) - 0.4681v 的结合顺序,位精确的前提。
                    bgra[i] = (byte)Math.Clamp(yy + bAdd, 0, 255);
                    bgra[i + 1] = (byte)Math.Clamp((yy - gSubU) - gSubV, 0, 255);
                    bgra[i + 2] = (byte)Math.Clamp(yy + rAdd, 0, 255);
                    // XRGB_8888 的第 4 字节「不用」,但上屏时按 alpha 合成,
                    // 必须是 0xFF 才不透出底色。
                    bgra[i + 3] = 0xFF;
                    i += 4;
                }
            }

            // 奇数宽的最后一列:色度索引与标量版 (x/2)*2 一致。
            if (x < width)
            {
                var yy = nv12[row + x];
                var chroma = chromaRow + (x / 2) * 2;
                var u = nv12[chroma] - 128;
                var v = nv12[chroma + 1] - 128;
                var i = (row + x) * 4;
                bgra[i] = (byte)Math.Clamp(yy + 1.8556 * u, 0, 255);
                bgra[i + 1] = (byte)Math.Clamp(yy - 0.1873 * u - 0.4681 * v, 0, 255);
                bgra[i + 2] = (byte)Math.Clamp(yy + 1.5748 * v, 0, 255);
                bgra[i + 3] = 0xFF;
            }
        }

        // 小帧并行收益不抵调度开销;256×256 以上才按行拆。
        if (width * height >= 65536)
            Parallel.For(0, height, ConvertRow);
        else
            for (var y = 0; y < height; y++)
                ConvertRow(y);

        return bgra;
    }

    /// <summary>MFStartup 的版本号(= 0x00020070,MF_VERSION)。</summary>
    private const uint MF_VERSION = 0x00020070;

    /// <summary>MF_STARTUP_LITE:不装 HTTP 相关组件,启动快一点。</summary>
    private const uint MF_STARTUP_LITE = 0x00000001;

    /// <summary>IMFTransform 的 IID。</summary>
    private static readonly Guid IID_IMFTransform =
        new("BF94C121-5B05-4E6F-8000-BA598961414D");

    /// <summary>MF_E_TRANSFORM_NEED_MORE_INPUT:还没攒够一帧。</summary>
    private const int HResultNeedMoreInput = unchecked((int)0xC00D6D72);

    /// <summary>MF_E_TRANSFORM_STREAM_CHANGE:输出类型要重新协商。</summary>
    private const int HResultStreamChange = unchecked((int)0xC00D6D61);

    /// <summary>
    /// 最近一次 ProcessInput 的 HRESULT(0 表示成功)。
    ///
    /// 【为什么要单独记】ProcessInput 失败时,CsWin32 抛的异常消息是
    /// 「喂输入失败 0x…:…」这种套话,真正的错误码藏在 ex.HResult 里,
    /// 不单独记下来就没法区分「队列满」和「流状态不对」这两种完全不同的故障。
    /// </summary>
    public static int LastInputHResult { get; private set; }

    /// <summary>
    /// 最近一次 ProcessOutput 的 HRESULT(0 表示成功)。
    ///
    /// 【为什么要单独记】区分「暂时没有帧」(MF_E_TRANSFORM_NEED_MORE_INPUT)
    /// 和「流状态不对」这两类完全不同的返回 —— 前者是正常的,后者要重新
    /// START_OF_STREAM。只看 note 里的中文描述会丢掉这个信息。
    /// </summary>
    public static int LastOutputHResult { get; private set; }

    /// <summary>
    /// 最近一次输出帧的行距(0 = 解码器没给,按宽度算)。
    ///
    /// 【为什么记】行距不等于宽度时,按宽度取字节会逐行错位 →
    /// 满屏彩色噪点。记下来才能在出问题时第一时间判断
    /// 「是不是行距和宽度不等」。
    /// </summary>
    public static int LastOutputStride { get; private set; }

    /// <summary>最近一次输出帧的真实宽度(MF 报告的裁剪后尺寸)。</summary>
    public static int LastOutputWidth { get; private set; }

    /// <summary>最近一次输出帧的真实高度(MF 报告的裁剪后尺寸)。</summary>
    public static int LastOutputHeight { get; private set; }
}

/// <summary>
/// 一个 H.264 NAL 单元。
///
/// 【为什么要专门一个类型】因为 NAL 头的位置**不固定**:
/// 3 字节起始码(00 00 01)后面第 4 个字节才是 NAL 头;
/// 4 字节起始码(00 00 00 01)后面第 5 个字节才是。
/// 之前靠硬编码 nal[3] 去读类型,对 4 字节起始码就整体错位一位。
/// </summary>
/// <param name="Data">含起始码的完整 NAL 字节。</param>
/// <param name="HeaderOffset">NAL 头在 <paramref name="Data"/> 里的偏移。</param>
internal readonly record struct H264Nal(byte[] Data, int HeaderOffset)
{
    /// <summary>NAL 头的类型(低 5 位)。7=SPS,8=PPS,5=IDR,1=非 IDR 切片,6=SEI。</summary>
    public int Type => Data.Length > HeaderOffset ? Data[HeaderOffset] & 0x1F : 0;
}
