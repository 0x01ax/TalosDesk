using System.Text;

namespace TalosDesk.Remote;

/// <summary>
/// 远程图形会话。VNC 和 RDP 都实现这一层,窗格只认接口 ——
/// 画面怎么来、输入怎么编码,上层不用关心。
/// </summary>
public interface IRemoteSession : IDisposable
{
    /// <summary>一块脏矩形。像素是 BGRA32,行主序。</summary>
    event Action<RemoteFrame>? Frame;

    /// <summary>状态文字:正在连接 / 已连上 / 断开原因。可能在任意线程触发。</summary>
    event Action<string>? Status;

    /// <summary>会话结束,参数为退出码。</summary>
    event Action<int>? Closed;

    /// <summary>
    /// 断开时服务端告知的 ERRINFO 错误码(只有 RDP 会填);不是服务端主动断开则为 null。
    /// 断开后读它,可区分「被别处登录挤下线」这类不该自动重连的原因。
    /// </summary>
    uint? CloseErrorInfo => null;

    bool IsAlive { get; }

    int Width { get; }
    int Height { get; }

    /// <summary>按下一帧(全量)刷新。</summary>
    void RequestFullUpdate();

    /// <summary>
    /// 把远端桌面改成指定像素尺寸(窗格尺寸变了时调)。
    /// 能不能真改看服务端:实现方可以忽略(VNC 大多不支持客户端改分辨率)。
    /// </summary>
    void Resize(int width, int height);

    /// <summary>keysym 是 X11 的键码,按下与抬起都要发。</summary>
    void SendKey(bool down, int keysym);

    /// <summary>
    /// 整串文本(注入通道来的:远控软件的 KEYEVENTF_UNICODE、屏幕键盘、语音输入)。
    /// 这类击键在低层钩子里是 VK_PACKET,换不出键位 keysym,只能按字符送。
    /// 缺省实现逐码点发 Unicode keysym,VNC 直接用;
    /// RDP 覆盖成 Unicode 输入事件 —— 那边不经过键盘布局,中文才进得去。
    /// </summary>
    void SendText(string text)
    {
        foreach (var rune in text.EnumerateRunes())
        {
            var keysym = UnicodeKeysym.FromChar(rune.Value);
            if (keysym == 0)
                continue;
            SendKey(true, keysym);
            SendKey(false, keysym);
        }
    }

    /// <summary>buttons 是 X11 掩码:1 左、2 中、4 右,按下抬起都发。</summary>
    void SendPointer(int x, int y, int buttons);

    /// <summary>滚轮。delta 为正向上。</summary>
    void SendWheel(int x, int y, int buttons, int delta);

    /// <summary>
    /// 横向滚轮。delta 为正向右。
    /// 缺省实现空——VNC 没协商横向滚轮伪编码,RDP 用 HWEEL 旗标发 FastPath 鼠标事件。
    /// </summary>
    void SendHWheel(int x, int y, int buttons, int delta) { }

    /// <summary>
    /// 远端光标形状/可见性变化(RDP 走指针更新;缺省实现是空 ——
    /// VNC 没协商光标伪编码,光标本来就烧在像素里,不需要这一路)。
    /// </summary>
    event Action<RemotePointerState>? Pointer { add { } remove { } }
    /// <summary>已协商独立光标；控制模式优先本地位置，观看模式显示远端位置。</summary>
    bool HasIndependentCursor => false;
    bool PreferLocalPointer => HasIndependentCursor;
    event Action<RemoteCursorUpdate>? CursorUpdate { add { } remove { } }

    /// <summary>服务端主动报告的光标位置(键盘推动光标那种场景)。缺省同样为空。</summary>
    event Action<int, int>? PointerPosition { add { } remove { } }

    /// <summary>
    /// 远端复制了文本,内容已经取回来(RDP 走 cliprdr;缺省为空 —— VNC 没有剪贴板通道)。
    /// 可能在任意线程触发,接收方自己回 UI 线程。
    /// </summary>
    event Action<string>? ClipboardFromRemote { add { } remove { } }

    /// <summary>
    /// 远端复制了文件,内容已经取回到本机临时目录(RDP 走 cliprdr;缺省为空)。
    /// 同样可能在任意线程触发,接收方自己回 UI 线程。
    /// </summary>
    event Action<IReadOnlyList<string>>? ClipboardFilesFromRemote { add { } remove { } }

    /// <summary>
    /// 本机剪贴板里的文本变了,交给远端(实现方自己决定什么时候报格式表)。缺省为空。
    /// </summary>
    void OfferClipboardText(string text) { }

    /// <summary>
    /// 本机剪贴板的文本与文件清单一起交给远端;files 为空表示此刻只有文本。缺省为空。
    /// </summary>
    void OfferClipboard(string text, IReadOnlyList<string>? files) { }

    /// <summary>
    /// 本机剪贴板的文本、文件、位图(CF_DIB 原始字节)与 HTML 一起交给远端。
    /// 缺省退回到只有文本与文件;不支持图片/HTML 的会话(VNC)实现方不用管。
    /// </summary>
    void OfferClipboard(string text, IReadOnlyList<string>? files, byte[]? dib, string? html) =>
        OfferClipboard(text, files);

    /// <summary>远端复制了位图(CF_DIB 原始字节)。可能在任意线程触发。</summary>
    event Action<byte[]>? ClipboardImageFromRemote { add { } remove { } }

    /// <summary>远端复制了 HTML 片段。可能在任意线程触发。</summary>
    event Action<string>? ClipboardHtmlFromRemote { add { } remove { } }

    /// <summary>远端文件取回进度:(已完成条数, 总条数, 当前条目名)。可能在任意线程触发。</summary>
    event Action<int, int, string>? ClipboardFetchProgress { add { } remove { } }
}

/// <summary>远端光标的一块形状:BGRA32、行主序、自上而下,带热点。</summary>
public sealed record RemotePointerShape(byte[] Bgra, int Width, int Height, int HotspotX, int HotspotY);

/// <summary>
/// 远端光标状态。三种情形:
///   · Shape 非空 → 画这块形状;
///   · Shape 为空且 Visible → 「系统默认箭头」,把本地箭头还回来就行;
///   · Visible 为 false → 隐藏(锁屏、全屏视频那种) —— 也还本地箭头,别留个死影。
/// </summary>
public sealed record RemotePointerState(RemotePointerShape? Shape, bool Visible, int DesktopWidth = 0, int DesktopHeight = 0,
    bool OutsideSharedDesktop = false, bool Available = true);

public sealed record RemoteCursorUpdate(long Sequence, RemotePointerState State, int X, int Y);

/// <summary>
/// 一块更新区域。像素是 BGRA32、行主序,只含这块矩形的内容 ——
/// 整幅画面每帧拷一遍太贵,服务端本来也只送变化的部分。
/// </summary>
public sealed class RemoteFrame
{
    public int X { get; init; }
    public int Y { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }

    /// <summary>脏矩形的像素,步长 = Width * 4。Source 非空时不用它。</summary>
    public byte[] Block { get; init; } = [];

    /// <summary>
    /// 整幅帧缓冲。会话手里本来就有一份完整的画面,再为每块脏矩形拷一份纯属白发 ——
    /// 1440x810 一块就是 4.7MB,每帧一次就是大对象堆上的定时炸弹(GC 一抖,本地界面就跟着卡)。
    /// 给了它之后 <see cref="Block"/> 为空,像素直接按 <see cref="SourceStride"/> 从整幅缓冲里取。
    ///
    /// 【生命周期】只在 Frame 回调当场有效 —— 那是收帧线程的私有缓冲,一旦回调返回,
    /// 下一条更新就会覆写它。订阅方必须在回调里把像素拷走(RemotePane 就是这么做的)。
    /// </summary>
    public byte[]? Source { get; init; }

    /// <summary>Source 的行跨距(字节)。</summary>
    public int SourceStride { get; init; }

    /// <summary>像素来源:能用整幅缓冲就用它,否则用 Block(VNC 这种一块一块给的)。</summary>
    public byte[] PixelSource => Source ?? Block;

    /// <summary>PixelSource 的行跨距。</summary>
    public int PixelStride => Source is not null ? SourceStride : Width * 4;

    /// <summary>矩形首像素在 PixelSource 里的字节下标。</summary>
    public int PixelOffset => Source is not null ? (Y * SourceStride) + (X * 4) : 0;

    /// <summary>当前整幅画面的尺寸,画布按它定大小。</summary>
    public int ScreenWidth { get; init; }
    public int ScreenHeight { get; init; }

    /// <summary>会话换了分辨率,画布要重建位图。</summary>
    public bool Resized { get; init; }

    /// <summary>解码层确认整幅有效像素，含必要的纯色重绘复核。数组长度、脏区包围框或超时均不能构成确认。</summary>
    public bool CompleteImage { get; init; }
}
