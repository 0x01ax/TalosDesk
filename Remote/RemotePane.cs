using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TalosDesk.Agent;
using TalosDesk.Rdp;
using TalosDesk.Views;
using TalosDesk.Vnc;
using Windows.Win32;

namespace TalosDesk.Remote;

/// <summary>
/// 远程图形窗格:一块位图画布 + 输入转发。
///
/// 和 TerminalPane 是兄弟关系:终端窗格收字节吐字符,这里收脏矩形吐像素,
/// 键盘鼠标按远端坐标换算后交给会话。会话自己管连接生死,窗格只管画。
/// </summary>
public sealed class RemotePane : Grid, IAgentRemote, IDisposable
{
    /// <summary>窗格还没量出尺寸时先按这个连,布局定下来再改成真实大小。</summary>
    private const int FallbackWidth = 1280;
    private const int FallbackHeight = 800;

    private const int MinRemoteWidth = 320;
    private const int MinRemoteHeight = 240;

    /// <summary>
    /// 画布宿主。画面按远端原始像素尺寸摆在里面,再靠 <see cref="_view"/> 上的
    /// RenderTransform 缩放显示 —— 见 <see cref="UpdateViewTransform"/> 的说明。
    /// </summary>
    private readonly Canvas _host = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private readonly Image _view = new()
    {
        // 关键:不用 Stretch.Uniform。
        //
        // Stretch.Uniform 会让 WPF 在**每次**上屏时都用 CPU 的 HighQuality 滤镜
        // 把整幅远端位图重新缩放重采样一遍 —— 1024x768 就是每帧重算一遍百万像素,
        // 而且缩放结果没有缓存,下一帧又重算。服务端一块块发 390 张贴片时,
        // 就是每 16ms 重采样一次全屏,这就是「顿」的真正来源。
        //
        // 改成 Stretch.None + RenderTransform:位图按原始像素画一次,缩放交给
        // 合成器(GPU 的双线性),WPF 只在源位图那一小块被改过时重传那部分纹理。
        // 文字清晰度用 Linear 足够,速度是数量级的差别。
        Stretch = Stretch.None,
        SnapsToDevicePixels = true,
        RenderTransformOrigin = new Point(0, 0),
    };

    /// <summary>
    /// 远端光标叠加层。服务端把光标形状单独发(FastPath 指针更新)、不烧在
    /// 像素里,所以要自己画;画的时候把窗格自己的箭头藏掉,不然屏幕上两个光标打架。
    /// 平时不参与命中(IsHitTestVisible=false),免得挡了输入;Cursor=None 只在
    /// 它真的盖在画面上时生效。
    /// </summary>
    private readonly Canvas _cursorLayer = new()
    {
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false,
        Cursor = Cursors.None,
    };

    private readonly Image _cursorImage = new()
    {
        Stretch = Stretch.None,
        SnapsToDevicePixels = true,
    };

    private readonly Border _overlay;
    private readonly TextBox _status;

    /// <summary>断连后盖在画面上的那层。收起时就是「正在连接…」,展开时是断开提示。</summary>
    private readonly StackPanel _overlayContent;

    /// <summary>断开时点一下能重连的按钮。隐藏时为 null。</summary>
    private Button? _reconnectButton;

    /// <summary>建会话。参数是「想要多大的桌面」,空的可忽略(VNC 就忽略)。</summary>
    private readonly Func<int, int, IRemoteSession> _open;

    /// <summary>窗口拖动时尺寸一直在变,攒一下再发改分辨率,不然每帧一条。</summary>
    private readonly DispatcherTimer _resizeTimer;

    /// <summary>尺寸变化后多久还没等到远端的新分辨率,就放行缩放比。</summary>
    private static readonly TimeSpan SizeLockTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>
    /// 兜底计时器:远端一直没换分辨率(VNC 不支持改尺寸、服务端拒绝、或它就是没动),
    /// 锁不能一直拿着 —— 那画面就永远按老比例摆,新的窗格尺寸用不上了。
    /// 超时后放行,画面重新按当前窗格尺寸摆(可能糊一下,但能用)。
    /// </summary>
    private readonly DispatcherTimer _sizeLockTimer;

    private IRemoteSession? _session;
    private WriteableBitmap? _bitmap;
    private int _width;
    private int _height;
    private int _buttons;

    /// <summary>
    /// 本地尺寸已经变了、但远端还没确认新分辨率。
    ///
    /// 这段时间里缩放比是**锁住**的:画面继续按老比例显示(可能露边),
    /// 但始终是清晰的。等远端把新尺寸的帧送回来,再一次性把缩放比换掉。
    ///
    /// 【为什么要锁】
    /// 助手面板一开一合,窗格宽度就变一次。不锁的话:
    ///   尺寸变 → 立刻换缩放比(旧分辨率的图被拉伸,糊) → 400ms 后远端才换分辨率
    ///   → 又换一次缩放比(再糊一次)
    /// 用户看到的就是「画面在闪 / 变形」。锁住之后只有一次变化,而且那一刻是清晰的。
    /// </summary>
    private bool _awaitingRemoteSize;

    /// <summary>
    /// 当前在远端处于按下状态的键(keysym)。
    ///
    /// 【为什么得记】失去键盘焦点时收不到 KeyUp,那个键就**永远卡在远端按下**。
    /// Alt 最典型:按了 Alt 后用 Alt+Tab 切本地程序/点顶栏/弹对话框,焦点走了,
    /// KeyUp 再也不回来 —— 之后再在远端双击图标就是 Alt+双击,Windows 把它当「属性」。
    /// 用户看到的就是「第一次双击是打开文件,第二次变成属性」。
    /// </summary>
    private readonly HashSet<int> _downKeys = [];

    /// <summary>VNC 字符烘进自维护的 Caps 状态:CapsLock 不再发远端(那边会吞),本端自己翻。</summary>
    private bool _vncCaps;

    /// <summary>烘进按下中的物理 vk → 已发远端的字符 keysym,抬起时按它发抬起。</summary>
    private readonly Dictionary<int, int> _bakedDown = [];

    // 取证开关:和键盘托管同一个环境变量,逐键落烘进决策。
    private static readonly bool _kbdTrace = Environment.GetEnvironmentVariable("TALOS_KBD_TRACE") == "1";
    private bool _started;
    private bool _disposed;
    private bool _sawFrame;

    // ---- 首屏闸门的诊断计数 ----
    //
    // 这两个数是排查用的:首屏闸门如果没在拦,FramesBlocked 会是 0,
    // 而 FramesPassed 会等于收到的帧数 —— 一眼就能看出闸门失效了。
    // 实测正常的首屏是「拦 600~900 帧、放 1 帧」。
    // 它们只累加,不参与任何逻辑判断,开销可以忽略。
    private int _framesBlocked;
    private int _framesPassed;

    /// <summary>被首屏闸门拦下、没上屏的帧数。</summary>
    public int FramesBlocked => _framesBlocked;

    /// <summary>通过了首屏闸门的帧数。</summary>
    public int FramesPassed => _framesPassed;

    /// <summary>
    /// 上屏耗时统计。上屏跑在 UI 线程上 —— 这里要是每帧几毫秒,本地界面就会
    /// 跟着远端画面一起顿。脏区占比一并报出来,是为了分辨「帧太密」和「每帧都把整屏当脏区」。
    /// 每 3 秒落一行,和 RdpClient 的解码统计对得上时间。
    /// </summary>
    private long _presentWindowTicks = Stopwatch.GetTimestamp();
    private long _presentTicks;
    private long _presentMaxTicks;
    private int _presentCount;
    private long _presentDirtyPixels;
    private long _presentScreenPixels;

    /// <summary>
    /// 锁内扩盒的次数与扩出来的像素面积。
    ///
    /// 一次都没发生说明脏盒在 <c>_bitmap.Lock()</c> 期间没被收帧线程撑大;真涨了就说明
    /// 旧行为「按旧盒拷贝 + 整片清脏」正在丢更新 —— 那正是画面某块停在旧帧的成因。
    /// </summary>
    private int _dirtyPeakBoxes;

    /// <summary>
    /// 上一次上屏的来源。用来定位「谁把闸门绕过去了」。
    ///
    /// 闸门在 OnFrame 里,只拦「贴片驱动的上屏」。但上屏还有别的入口:
    /// 守望者计时器(静默检测)、Present() 内部的续排。哪条路先到,这里就记哪个。
    /// 正常首屏应该是 "watcher" —— 说明是守望者判定画面静止后才上屏的。
    /// </summary>
    public string LastPresentSource { get; private set; } = "-";

    /// <summary>这一轮上屏是从哪儿排出来的。</summary>
    private string _presentSource = "-";

    /// <summary>
    /// 会话已经断开。断开之后还在排队的帧(收帧线程里已经进来的)不能再拿来上屏,
    /// 否则它们会把遮罩层重新收掉,用户看到的还是断前那一帧,像是没断开。
    /// </summary>
    private bool _closed;

    // 远端光标状态。位置优先用服务端报的(键盘推光标那种),本端鼠标一动就收回主导权。
    private RemotePointerState? _pointer;
    private (int X, int Y)? _localPointer;
    private (int X, int Y)? _serverPointer;
    private ContextMenu? _remoteMenu;

    /// <summary>
    /// 当前画在叠加层里的形状。用来判断「位图内容变了没有」——
    /// 内容没变就不该重写 WriteableBitmap(见 UpdateCursorOverlay)。
    /// </summary>
    private object? _cursorShape;

    /// <summary>形状位图需要重画(新建了 WriteableBitmap、或形状换了)。</summary>
    private bool _cursorShapeDirty = true;

    /// <summary>
    /// 悬停(没按键)的鼠标移动,两次上报之间的最小间隔(毫秒)。
    ///
    /// 取 16ms ≈ 60Hz:再密也看不出差别(人眼分辨不出 60Hz 以上的光标移动),
    /// 但能让发给服务端的报文量降下来一大截。
    /// </summary>
    private const double PointerSendIntervalMs = 16;

    /// <summary>上一次真正发给服务端的鼠标位置时间。</summary>
    private DateTime _lastPointerSentAt = DateTime.MinValue;

    /// <summary>还没到发送间隔、攒着待发的最新位置。</summary>
    private (int X, int Y)? _pendingPointer;

    /// <summary>待发位置的补发计时器(到点把攒下的位置发出去)。</summary>
    private readonly DispatcherTimer _pointerFlushTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(PointerSendIntervalMs),
    };

    // 收帧线程可能瞬间砸来几百帧(初始全屏刷新、176.59 锁屏壁纸那种),一帧一个
    // Invoke 会把输入饿死。这里不再攒帧列表(攒多了 Clear 丢帧会留下半屏黑 ——
    // 离线重放同一批码流是全的,丢就丢在实时渲染),而是把每帧直接并进一份常驻
    // 后备缓冲 _back,只记脏包围盒;Drain 每轮把脏盒快照出来一次 WritePixels。
    // 既不丢像素,又顺带把一个爆发合并成一次上屏。
    private readonly object _gate = new();
    private byte[]? _back;
    private int _backW, _backH;

    // ---- VNC 预缩放(见 LanczosScaler)----
    //
    // _bitmap 永远是远端原始尺寸(智能体截屏要原始像素);真上屏的是 _scaled
    // 这张设备像素尺寸的画布,NearestNeighbor 1:1 摆上去不再二次采样。
    // 缩放比/窗口一变只记 _rescaleAll,下一轮上屏整幅重缩;平时只缩脏区。
    private WriteableBitmap? _scaled;
    private LanczosScaler? _scaler;
    private double _devScaleX = 1;
    private double _devScaleY = 1;
    private double _pendingDevScaleX = 1;
    private double _pendingDevScaleY = 1;
    private bool _rescaleAll;

    // 整幅重缩(窗口缩放/改分辨率)放后台线程:1630x922 的 Lanczos-3 在 UI 线程
    // 要 150~200ms,低层键盘钩子的回调就挂在 UI 线程消息循环上,卡这么久会被
    // Windows 按超时静默摘除 —— 钩子没了 IsAttached 还 true,击键只吞不转发,
    // 表现就是「键盘完全失灵」。后台算完回 UI 线程 WritePixels,尖峰彻底消失。
    private bool _bgRescaleRunning;

    // ---- 拖动跟手:大面积更新的快速路径 ----
    //
    // 拖远端窗口时服务端每帧送大面积/整屏更新,逐脏区在 UI 线程做 Lanczos
    // 重缩单帧要几百毫秒 —— 输入和渲染都被堵死,就是「不跟手」的根源。
    // 快速模式直接呈现原始画布,缩放交给 GPU 合成器(只重传脏区纹理);
    // 画面静止一小段后后台整幅精修,换回 Lanczos 画布 —— 静止清晰度不变。
    private bool _fastMode;
    private readonly DispatcherTimer _refineTimer;

    /// <summary>增量重缩复用的目的缓冲,免得每块脏区新分配一大块 byte[]。</summary>
    private byte[]? _regionBuf;

    /// <summary>脏区超过整屏 1/16 就走快速路径:再小的更新 CPU 重缩也追不上帧率。</summary>
    private const long FastModeDirtyDivisor = 16;

    /// <summary>快速模式下画面静止这么久就精修回 Lanczos 画布。</summary>
    private static readonly TimeSpan RefineQuiet = TimeSpan.FromMilliseconds(250);

    /// <summary>预缩放只给 VNC 用:RDP 自己的 gfx 管线帧率太高,CPU 重缩吃不消。</summary>
    private bool UsePreScale => _session is Vnc.VncClient;

    /// <summary>
    /// 待上屏的脏矩形(闭区间)。
    ///
    /// 【为什么不再用单个并集盒】原来只记一个包围盒:两块相距很远的更新(左上角一个
    /// 图标 + 右下角时钟)会被并成几乎整屏,于是每次上屏都要拷半屏以上,WPF 还得把
    /// 整幅位图重新合成一遍。实测脏区平均 30%~64%,绝大部分字节根本没被改过 ——
    /// 这也是「画面一直有细碎更新时手感发滞」的主因。改成按块记之后,小更新只拷那一块。
    /// </summary>
    private readonly List<(int L, int T, int R, int B)> _dirty = [];

    /// <summary>
    /// 脏块超过这个数就并成一个包围盒。
    ///
    /// 一次爆发里能来几百上千块(首屏、拖窗口),逐块贴的开销会超过省下的拷贝量。
    /// 24 块是实测的分水岭:再小就没收益,再大就看着像卡了一下。
    /// </summary>
    private const int MaxDirtyRects = 24;

    private bool _drainScheduled;

    /// <summary>
    /// 上屏的节流时钟。
    ///
    /// 为什么要节流:实测 198.51.100.59 首屏时,服务端是**一块 64x64 贴一块**
    /// 发过来的(390 条位图更新、192 个格子),而且 356 次帧间隔在 5ms 以内 ——
    /// 几乎是一口气倒完的。原来每来一块就 Dispatcher.InvokeAsync 一次 Drain,
    /// 于是 UI 线程在两秒里被要求做 390 次「快照脏区 + WritePixels + 重新合成」,
    /// 而每次合成都要把整幅位图按 Stretch.Uniform 重新缩放绘制一遍。
    /// 表现就是:画面一块一块往上爬(因为脏区每次只有一块,中间是空的),
    /// 而且鼠标一动就顿(合成队列排不上,输入被渲染挤掉)。
    ///
    /// 改成按固定节奏上屏(默认 60fps,上限 16ms 一帧):一次爆发里的几百块
    /// 贴片会先全部并进后备缓冲,再合成一次上屏 —— 屏幕是整块的,不再一块块爬;
    /// 渲染次数也从 390 次降到实际刷新率那么多。
    /// </summary>
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(16);

    /// <summary>上次上屏的时刻,用来算这一轮该等多久。</summary>
    private long _lastPresentTicks;

    /// <summary>这一轮上屏要等到的时刻(0 = 不设限)。</summary>
    private long _presentDueTicks;

    /// <summary>上屏用的计时器。空闲时停着,不空转。</summary>
    private readonly DispatcherTimer _presentTimer;

    /// <summary>
    /// 首屏还差多少没画到,以及每块最后一次被画是什么时候。
    ///
    /// 服务端把整屏拆成 64x64 的小块一块块发过来(实测 198.51.100.59 首屏
    /// 是 390 条位图更新、192 个格子,356 次间隔在 5ms 以内 —— 几乎一口气倒完)。
    /// 每来一块就上屏一次,用户看到的就是「黑屏上东一块西一块慢慢长满」。
    /// 系统自带远程桌面是等首屏齐了再整块呈现,所以人家连上直接出全屏。
    ///
    /// 【判据为什么不能只看几何覆盖 —— 这是踩过的坑】
    ///
    /// 实测 .59 的服务端会**先把整屏铺成纯色块**(黑色、Windows accent 蓝),
    /// 再把真实内容一块块盖回来。逐贴片时间线(tools/rdp-check --tiletimeline):
    ///   t=2319ms  598 块纯色占位一瞬间铺满全屏
    ///   t=2399ms  真实内容开始盖回来
    ///   t=3600ms  才真正画完
    ///
    /// 纯色块也是合法贴片,几何上把整屏盖得严严实实 ——
    /// 所以「几何覆盖到 100%」会在 t=2319ms 就成立,首屏被误判成「已完成」。
    /// 用户看到的就是一整片纯色底 + 内容往上爬(实测 74% 的像素是同一个颜色)。
    ///
    /// 纯色块用任何几何办法都区分不出来,但**时间**能区分:真实内容是后到的,
    /// 盖完之后画面就静止了。所以判据是「所有格子都 N 毫秒没被碰过了」。
    /// 这对任何占位色都自动成立 —— 不管服务端铺的是黑是蓝是灰。
    /// </summary>
    private RdpScreenCoverage? _coverage;

    /// <summary>
    /// 首屏是不是可以放行了。守望者和 OnFrame 两处共用这一套判据。
    ///
    /// 【这里曾经是首屏卡 9 秒的元凶】
    ///
    /// 原来的判据只有一条:「所有格子在静默期内都没被碰过」+
    /// 「画面不是一整片纯色」。静默期是自适应的,上限 1200ms。
    ///
    /// 问题在于自适应静默期是**单调递增、永不衰减**的,而用户一动鼠标,
    /// 服务端就持续重画整屏 —— 同一格两次重画隔七八百毫秒很常见,
    /// 于是静默期被顶到 1200ms 上限,判据变成「1200ms 内一格都不许动」。
    /// 服务端一直在重画 → 永远不满足 → 只能等 8 秒超时兜底。
    ///
    /// 实测日志(覆盖 322/322、主色占比 0.2%、静默期 1200ms、超时=False)
    /// 正是这个状态:画面早就画完了,闸门却不放。
    ///
    /// 【现在有三条独立的放行理由,任何一条成立就放】
    ///   1. 内容就位 —— 几何覆盖满了,且绝大多数格子被画过两遍以上
    ///      (服务端先铺纯色占位、再盖真内容,真内容就是第二遍);
    ///      同时画面不是一整片纯色(纯色 = 还是占位屏)。
    ///      这条不看时间,不受后续重画影响,是主力判据。
    ///   2. 画面静止 —— 所有格子在静默期内没被碰过(用户没动鼠标时的常见情形)。
    ///   3. 超时兜底 —— 交给调用方处理。
    ///
    /// 第 1 条是新增的,它把首屏时间从 9 秒压回到 1 秒出头。
    /// </summary>
    private static bool IsFirstScreenReady(RdpScreenCoverage coverage, long tick, long quietTicks, double dominant)
    {
        // 纯色屏 = 服务端的占位屏,永远不能放。
        if (dominant >= PlaceholderColorRatio)
            return false;

        // 判据 2:画面确实静止了。
        if (coverage.IsQuiet(tick, quietTicks))
            return true;

        // 判据 1:内容已经就位 —— 覆盖满了,而且大多数格子画过不止一遍。
        //
        // 「大多数」取八成:服务端铺完占位后会整屏盖真内容,覆盖到满屏时
        // 绝大多数格子都已经有了第二遍。留两成余量是为了容忍边角上
        // 只有一块占位色(比如任务栏纯色块)的情况。
        return coverage.Complete
            && coverage.RedrawnBlocks * 5 >= coverage.TotalBlocks * 4;
    }

    /// <summary>
    /// 首屏的「静默期」基础值:这么久之内没有任何一格被更新过,就认为画面画完了。
    ///
    /// 【为什么基础值要 400ms,而不是拍脑袋定 150ms】
    ///
    /// 服务端画整屏是**分批**的,而且批次之间会有空档。实测 198.51.100.59:
    ///   t=2319ms  598 块纯色占位铺满全屏
    ///   t=2365ms  第二轮纯色占位
    ///   t=2399ms  第一轮真内容(粗略版)
    ///   t=3179ms  第二轮真内容(精细版,才是最终画面)
    ///
    /// 纯色占位批次和真内容批次之间的空档,实测有 170ms、178ms、280ms 等多种长度
    /// (取决于服务端当时的调度)。静默期比这个空档短,就会在空档刚过时
    /// 误判成「画面静止了」,把纯色底放给用户 —— 也就是原来那个「一块一块往上爬」。
    ///
    /// 400ms 是实测空档最大值(280ms)的余量。宁可多等 0.4 秒,也不漏放一次中间态。
    ///
    /// 这个值还会被 <see cref="RdpScreenCoverage.AdaptiveQuietTicks"/> 按实际
    /// 观测到的节奏往上抬 —— 基础值只是「第一次刷新时还没学到节奏」的底线。
    /// </summary>
    private static readonly TimeSpan FirstScreenQuiet = TimeSpan.FromMilliseconds(400);

    /// <summary>
    /// 首屏等待的兜底上限。超过这个时间还没就绪就强制上屏,不能让用户干等。
    ///
    /// 【为什么从 8 秒收到 3 秒】
    ///
    /// 原来给 8 秒是因为判据不可靠 —— 只能靠「画面静止了」来猜,
    /// 万一猜错(比如用户一直在动鼠标)就得多等一会儿兜底。
    /// 现在多了一条不看时间的判据(「内容就位」:覆盖满了且大多数格子画过两遍以上),
    /// 正常情况下 1 秒出头就能放行,8 秒的兜底几乎用不上。
    ///
    /// 真到了兜底(服务端就是不发完整的屏),3 秒也比 8 秒好 ——
    /// 用户宁可看一张不完整的画面,也不愿意盯着「正在连接…」发呆。
    /// </summary>
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(3);

    /// <summary>首屏开始等的时刻。</summary>
    private DateTime _firstFrameSince;

    /// <summary>
    /// 首屏等待的兜底计时器。
    ///
    /// 覆盖没齐的时候,画面是压着不上的(等齐了整屏一次呈现,和系统自带远程桌面一样)。
    /// 但「等齐」这个条件不能只靠下一帧来触发 —— 服务端要是发到一半就不发了
    /// (锁屏、分辨率变化、连接抖动),那就永远等不齐,用户盯着黑屏。
    /// 所以另起一个计时器,到点就强制上屏,哪怕只有半屏。
    /// </summary>
    private readonly DispatcherTimer _firstScreenTimer;

    /// <summary>标签与状态栏上的标题。</summary>
    public string Title { get; }

    /// <summary>协议种类:rdp / vnc。智能体的会话清单靠它区分。</summary>
    public string Protocol { get; init; } = "remote";

    /// <summary>状态栏里跟在标题后面那一小段,形如 host:port。</summary>
    public string Subtitle { get; }

    public bool IsAlive => !_disposed && _session is { IsAlive: true };

    /// <summary>远端桌面尺寸;还没连上时是 0×0。</summary>
    public (int Width, int Height) ScreenSize => (_width, _height);

    /// <summary>
    /// 累计上屏次数(诊断用)。
    ///
    /// 「上屏」= 真正往屏幕上贴一次。服务端发了几百块贴片不代表上屏了几百次 ——
    /// 贴片会先并进后备缓冲,再按节奏合并上屏。这个计数能直接看出
    /// 合并得够不够:数值接近 1 就说明贴片被有效合并了。
    /// </summary>
    public long Presents { get; private set; }

    /// <summary>会话断开,参数是退出码。</summary>
    public event Action<RemotePane, int>? Closed;

    /// <summary>画面尺寸变了,状态栏据此刷新。</summary>
    public event Action<RemotePane>? GridChanged;

    /// <summary>用户点进这个窗格。</summary>
    public event Action<RemotePane>? Activated;

    /// <summary>远端复制了文本,内容已经取回来;上层据此写进本机剪贴板(只有 RDP 会走到这)。</summary>
    public event Action<RemotePane, string>? ClipboardFromRemote;

    /// <summary>远端复制了文件,内容已取回到本机临时目录;上层据此写成本机剪贴板的文件列表。</summary>
    public event Action<RemotePane, IReadOnlyList<string>>? ClipboardFilesFromRemote;

    /// <summary>
    /// 断开的会话重新连上了。上层据此把「已断开」的标记撤掉 ——
    /// 不然画面回来了,状态栏还挂着「已断开」,自己打自己的脸。
    /// </summary>
    public event Action<RemotePane>? Restored;

    /// <param name="open">建会话,参数是想要的桌面尺寸。失败自己抛,窗格把错误画在中间。</param>
    public RemotePane(string title, string subtitle, Func<int, int, IRemoteSession> open)
    {
        Title = title;
        Subtitle = subtitle;
        _open = open;

        // 底色比终端深一档:画面边缘留白时不会和标签栏糊在一起。
        SetResourceReference(BackgroundProperty, "BgInsetBrush");
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;

        // 状态/报错落在遮罩上:断开原因要能拖选复制,不靠截图转述。
        _status = SelectableText.Plain("", 12, "TextDimBrush");
        _status.HorizontalAlignment = HorizontalAlignment.Center;
        _status.TextAlignment = TextAlignment.Center;
        _status.SetResourceReference(Control.FontFamilyProperty, "UiFont");

        // 遮罩层里除了状态文字,断开时还会多一个重连按钮,所以内容是个竖排容器。
        _overlayContent = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _overlayContent.Children.Add(_status);

        _overlay = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(18, 12, 18, 12),
            CornerRadius = new CornerRadius(2),
            Child = _overlayContent,
        };
        _overlay.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        _overlay.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _overlay.BorderThickness = new Thickness(1);

        Children.Add(_host);
        _host.Children.Add(_view);
        Children.Add(_cursorLayer);
        _cursorLayer.Children.Add(_cursorImage);
        Children.Add(_overlay);

        _status.Text = "正在连接…";

        // 画面缩放交给合成器(见 _view 的说明和 UpdateViewTransform)。
        // 缩放质量按会话挑:连上会话那一刻设(见 Attach 处),VNC 无损源开
        // HighQuality,RDP 高帧率走 Linear。这里不预设,免得盖掉会话的选择。
        //
        // 光标叠加层按远端像素的分数尺寸摆放,别跟着取整 ——
        // 125%/150% 缩放下取整会让光标热点差半格,点按钮总偏。
        _cursorLayer.UseLayoutRounding = false;
        UseLayoutRounding = true;

        _resizeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _resizeTimer.Tick += (_, _) =>
        {
            _resizeTimer.Stop();
            RequestResize();
        };

        // 锁的兜底:远端一直不回新尺寸,就自己放行。
        _sizeLockTimer = new DispatcherTimer { Interval = SizeLockTimeout };
        _sizeLockTimer.Tick += (_, _) =>
        {
            _sizeLockTimer.Stop();
            if (!_awaitingRemoteSize)
                return;

            // 远端没换分辨率(或者换了但没走重建画布那条路),放行缩放比。
            _awaitingRemoteSize = false;
            UpdateViewTransform();
            UpdateCursorOverlay();
        };

        // 上屏节流用的计时器。空闲时它是停的,只有真有脏区才走。
        _presentTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = FrameInterval,
        };
        _presentTimer.Tick += (_, _) => Present();

        // 快速路径的精修闹钟:大面积更新每来一轮就拨后,静止到点才整幅重缩。
        _refineTimer = new DispatcherTimer { Interval = RefineQuiet };
        _refineTimer.Tick += (_, _) => RefineAfterQuiet();

        // 悬停鼠标位置的补发计时器。
        //
        // 【为什么不用 DispatcherTimer 的低优先级】这里要跟的是人的手,
        // 不是渲染 —— 补发晚了,远端光标就顿一下。
        // 但也不能用 Render 优先级去抢上屏的带宽。
        _pointerFlushTimer.Tick += (_, _) =>
        {
            _pointerFlushTimer.Stop();
            if (_pendingPointer is not { } pending)
                return;

            _pendingPointer = null;
            _session?.SendPointer(pending.X, pending.Y, _buttons);
            _lastPointerSentAt = DateTime.UtcNow;
        };

        // 宿主画布尺寸变了要重摆画面。
        //
        // 光靠窗格自己的 SizeChanged 不够:画面是在连接之后才到的,
        // 那时宿主可能早就量好了,窗格的 SizeChanged 不会再触发,
        // 画面就会停在 1:1 顶在左上角,不缩放也不居中。
        _host.SizeChanged += (_, _) => UpdateViewTransform();

        // 首屏的守望者:周期性地问一句「画面静止了吗」。
        //
        // 它有两个职责:
        //   1. 静默检测 —— 画面静止了(所有格子都 N 毫秒没被碰过)就上屏。
        //      这一条不能只在 OnFrame 里做:服务端铺完纯色块就停手的话,
        //      就没有「下一帧」来触发检查了,画面会一直压在「正在连接…」下面。
        //   2. 超时兜底 —— 太久还没静止就强制上屏,不能让用户干等。
        //
        // 间隔取基础静默期的一半(75ms):静默期 150ms、轮询 75ms,
        // 意味着「画面静止」最多晚 75ms 被发现 —— 察觉得足够快,又不会空转太勤。
        // 自适应静默期变长时,轮询也跟着放宽,免得空转太勤。
        _firstScreenTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(75),
        };
        _firstScreenTimer.Tick += (_, _) =>
        {
            if (_sawFrame || _disposed || _closed)
            {
                _firstScreenTimer.Stop();
                return;
            }

            var quietTicks = (long)(FirstScreenQuiet.TotalSeconds * Stopwatch.Frequency);
            var tick = Stopwatch.GetTimestamp();
            var expired = DateTime.UtcNow - _firstFrameSince >= FirstFrameTimeout;

            bool ready;
            int covered = 0, total = 0, touched = 0;
            long newest = 0;
            long need = quietTicks;
            double dominant = 0;
            lock (_gate)
            {
                covered = _coverage?.CoveredBlocks ?? 0;
                total = _coverage?.TotalBlocks ?? 0;
                need = _coverage?.AdaptiveQuietTicks(quietTicks) ?? quietTicks;
                touched = _coverage?.CountTouchedSince(tick - need) ?? 0;
                newest = _coverage?.NewestTouchTicks ?? 0;
                dominant = DominantColorRatio();
                ready = _coverage is not null
                    && (IsFirstScreenReady(_coverage, tick, need, dominant) || expired);
            }

            if (!ready)
                return;

            // 诊断:把判定依据打出来,好知道是「真的静止」还是「判据有漏洞」。
            AppLog.Write($"RDP 首屏就绪: 覆盖 {covered}/{total}  静默期内被碰 {touched}  " +
                $"最新一块距今 {(tick - newest) * 1000.0 / Stopwatch.Frequency:F0} ms  " +
                $"静默期 {need * 1000.0 / Stopwatch.Frequency:F0} ms  " +
                $"主色占比 {dominant * 100:F1}%  超时={expired}");

            // 【关键】不要在这里停守望者。
            //
            // 以前是「先 Stop 再排上屏」,结果排上屏那一步可能被下面的
            // _drainScheduled 判断挡掉(那一帧已经有人在排队了),
            // 于是:守望者停了 → 没人再上屏 → 遮罩永远不收 → 用户只看到「正在连接…」。
            //
            // 改成:先确认上屏真的排上了,再停守望者。
            // 万一上屏没排上,守望者下一拍(75ms 后)会再来 —— 它本来就是干这个的。

            // 排一次上屏,把已经攒到的画面一次贴出来。
            //
            // _drainScheduled 为 true 表示「已经有一轮上屏在排队/进行中」。
            // 这种情况下**不能**放弃 —— 那一轮可能是闸门放行时排的,
            // 而闸门放行恰恰是我们要等的那一刻。放弃就等于首屏永远出不来。
            // 照常再排一轮就是了:Present() 会自己看脏区,没脏区就直接结束,不会多画。
            lock (_gate)
            {
                _drainScheduled = true;
            }

            SchedulePresent("watcher");

            // 上屏真的排上了,才停守望者。
            _firstScreenTimer.Stop();
        };

        // 自定义组合键变了,缓存的菜单要作废重建。
        RemoteKeys.Changed += OnRemoteKeysChanged;

        // 尺寸要等布局出来才知道,所以连接推到 Loaded,免得先按 1024x768 连一遍再改。
        Loaded += (_, _) => EnsureStarted();
        SizeChanged += (_, _) => OnSizeChanged();

        // 兜底:窗格没进可视树(刚建好就被切走)时 Loaded 不会来,到空闲期再连。
        Dispatcher.InvokeAsync(EnsureStarted, DispatcherPriority.ApplicationIdle);

        GotKeyboardFocus += (_, _) =>
        {
            // 烘进的 Caps 初值:接管那一刻本机的 Caps 状态。用户所见即所得,
            // 远端 Caps 亮不亮不再影响打出什么字符。
            _vncCaps = (PInvoke.GetAsyncKeyState(0x14) & 1) != 0;
            _bakedDown.Clear();
            Activated?.Invoke(this);
            // 已断开的窗格没有会话可转发键盘:别接管,挂了只会把本地击键吞掉;
            // 重连成功由 AttachSession 在焦点仍在窗格上时补挂。
            if (!IsAlive)
                return;
            KeyboardGrab.Attach(this);
        };
        MouseDown += (_, _) => Keyboard.Focus(this);

        // 焦点一离开就把按住的键/钮全放开,不然远端会一直以为 Alt 还按着。
        LostKeyboardFocus += (_, _) =>
        {
            KeyboardGrab.Detach(this);
            ReleaseAllInput();
        };

        // 焦点在本窗格时关掉本机输入法(②):不然中文输入法会把击键吞进
        // 本地候选条,远端一个字符都收不到。远端有自己的输入法,让它去处理。
        InputMethod.SetIsInputMethodEnabled(this, false);

        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;
        TextInput += OnTextInput;
        MouseMove += OnMouseMove;
        MouseLeftButtonDown += (_, e) => Press(e.ChangedButton);
        MouseLeftButtonUp += (_, e) => Release(e.ChangedButton);
        MouseRightButtonDown += (_, e) => Press(e.ChangedButton);
        MouseRightButtonUp += (_, e) => Release(e.ChangedButton);
        MouseWheel += OnWheel;

        // 中键拖拽 = 1:1 模式下的平移手势。中键点击本来就不转发给远端,
        // 拿它做平移不抢任何现有输入;适应模式下中键依旧什么都不做。
        // (WPF 没有 MouseMiddleButtonDown 这种便利事件,走 MouseDown 判 ChangedButton。)
        MouseDown += (_, e) => { if (e.ChangedButton == MouseButton.Middle) OnMiddleDown(e.GetPosition(_host)); };
        MouseUp += (_, e) => { if (e.ChangedButton == MouseButton.Middle) OnMiddleUp(); };

        // 鼠标出了窗格:远端光标跟着藏回来,本地箭头恢复。
        MouseLeave += (_, _) =>
        {
            _localPointer = null;
            _serverPointer = null;
            UpdateCursorOverlay();
        };

        // Shift+右键 = 远程桌面菜单(和系统自带远程桌面一致)。普通右键要原样发给远端,
        // 所以只拦 Shift 组合,Preview 阶段吃掉事件不让它转成远端点击。
        PreviewMouseRightButtonDown += (_, e) =>
        {
            // 托管时物理 Shift 按下被钩子吞了,Keyboard.Modifiers 看不到,拿钩子的补。
            var shift = Keyboard.Modifiers | KeyboardGrab.HeldModifiers;
            if ((shift & ModifierKeys.Shift) == 0)
                return;

            ShowRemoteMenu();
            e.Handled = true;
        };
    }

    private void ShowRemoteMenu()
    {
        _remoteMenu ??= BuildRemoteMenu();

        if (_zoomMenuItem is { } zoomItem)
            zoomItem.IsChecked = _actualPixels;
        _remoteMenu.IsOpen = true;
    }

    /// <summary>
    /// 窗格内的远程菜单(Shift+右键叫出来)。
    ///
    /// 【为什么把整组组合键都摆进来】
    /// 原来这里只有一条「发送 Ctrl+Alt+Del」,其余组合还得回工具栏找。
    /// 现在组合键目录统一在 <see cref="RemoteKeys"/> 里,这里直接铺满,
    /// 和工具栏、标签右键看到的是同一份,不会漏、也不会各写各的。
    /// 菜单只建一次;命令是只读目录,不随会话变化。
    /// </summary>
    private ContextMenu BuildRemoteMenu()
    {
        var menu = new ContextMenu
        {
            PlacementTarget = this,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };
        if (TryFindResource("MenuDark") is Style menuStyle)
            menu.Style = menuStyle;

        foreach (var command in RemoteKeys.All)
        {
            var item = new MenuItem { Header = command.Label };
            if (TryFindResource("MenuItemDark") is Style style)
                item.Style = style;
            var captured = command;
            item.Click += (_, _) => SendKeyCombo(captured);
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());

        // 呈现模式切换。菜单只建一次,勾选态每次开菜单时刷新。
        var zoom = new MenuItem { Header = "实际像素", IsCheckable = true };
        if (TryFindResource("MenuItemDark") is Style zoomStyle)
            zoom.Style = zoomStyle;
        zoom.Click += (_, _) => SetActualPixels(zoom.IsChecked);
        menu.Items.Add(zoom);
        _zoomMenuItem = zoom;

        menu.Items.Add(new Separator());

        // 录一条自己的组合键。改完 RemoteKeys 会发 Changed,菜单在这里被置空,
        // 下次右键就是带新条目的一份。
        var custom = new MenuItem { Header = "自定义…" };
        if (TryFindResource("MenuItemDark") is Style customStyle)
            custom.Style = customStyle;
        custom.Click += (_, _) => RemoteKeyDialog.Edit(Window.GetWindow(this));
        menu.Items.Add(custom);

        return menu;
    }

    /// <summary>自定义组合键改过:丢掉缓存的菜单,下次右键按新目录重建。</summary>
    private void OnRemoteKeysChanged()
    {
        _remoteMenu = null;
        _zoomMenuItem = null;
    }

    /// <summary>切适应/1:1。切回时平移归零,画面重新居中。</summary>
    private void SetActualPixels(bool on)
    {
        if (_actualPixels == on)
            return;

        _actualPixels = on;
        _panX = 0;
        _panY = 0;

        // 1:1 必须看原始画布;切回适应时预缩放画布就绪就换回去。
        var dpi0 = VisualTreeHelper.GetDpi(this);
        if (on)
        {
            _fastMode = false;
            _refineTimer.Stop();
            if (_bitmap is { } raw && !ReferenceEquals(_view.Source, raw))
            {
                _view.Source = raw;
                _view.Width = raw.PixelWidth / dpi0.DpiScaleX;
                _view.Height = raw.PixelHeight / dpi0.DpiScaleY;
            }
        }
        else if (_scaled is { } sb && !(_rescaleAll && _bgRescaleRunning)
            && !ReferenceEquals(_view.Source, sb))
        {
            _view.Source = sb;
            _view.Width = sb.PixelWidth / dpi0.DpiScaleX;
            _view.Height = sb.PixelHeight / dpi0.DpiScaleY;
        }

        UpdateViewTransform();
        UpdateCursorOverlay();
    }

    /// <summary>1:1 下画面是否比窗格大(大了才需要平移)。</summary>
    private bool HasOverflow()
    {
        if (!_actualPixels || _width <= 0)
            return false;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        return RemoteFit.TryComputeActualPixels(_host.ActualWidth, _host.ActualHeight,
            _width, _height, _panX, _panY,
            out _, out _, out _, out var overflow, dpi) && overflow;
    }

    private void OnMiddleDown(Point start)
    {
        if (!HasOverflow())
            return;

        _panning = true;
        _panStart = start;
        CaptureMouse();
    }

    private void OnMiddleUp()
    {
        if (!_panning)
            return;

        _panning = false;
        ReleaseMouseCapture();
    }

    /// <summary>
    /// 把一条组合键序列发给远端:按下按目录顺序、抬起按反序。
    /// 本机的 Ctrl+Alt+Del、Alt+Tab 这类组合会被操作系统先截走、到不了窗格,
    /// 只能由客户端按协议主动发(VNC/RDP 都是 keysym)。
    /// </summary>
    public void SendKeyCombo(RemoteKeyCommand command)
    {
        var session = _session;
        if (session is null || !IsAlive)
            return;

        var keys = command.Keysyms;
        if (keys.Count == 0)
            return;

        foreach (var keysym in keys)
            session.SendKey(true, keysym);
        for (var i = keys.Count - 1; i >= 0; i--)
            session.SendKey(false, keys[i]);
    }

    /// <summary>
    /// 把 Ctrl+Alt+Del 作为扫描码序列发给远端(④)。Windows 服务端把这条物理
    /// 组合识别为安全注意序列(SAS),等价于系统自带远程桌面菜单里的「发送 Ctrl+Alt+Del」;
    /// 本机的 Ctrl+Alt+Del 是安全序列、应用拦不到也发不出去,只能走这条路。
    /// </summary>
    public void SendCtrlAltDel() => SendKeyCombo(RemoteKeys.CtrlAltDel);

    // ---- 智能体操作入口 ----
    // 模型拿到的坐标是远端原始像素(截屏就是原始尺寸),不走窗格缩放换算,
    // 直接交给会话。三个方法都必须在 UI 线程调(位图与会话状态都在这一侧)。

    /// <summary>把当前画面编成 PNG。没连上或还没收到画面时返回 null。</summary>
    public byte[]? CapturePng()
    {
        var bitmap = _bitmap;
        if (bitmap is null || !IsAlive)
            return null;

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new System.IO.MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // ---- IAgentRemote:UI 线程调度与截屏 ----

    public void RunOnUi(Action action) => Dispatcher.Invoke(action);

    public T RunOnUi<T>(Func<T> func) => Dispatcher.Invoke(func);

    public Task RunOnUiAsync(Action action) => Dispatcher.InvokeAsync(action).Task;

    public Task<T> RunOnUiAsync<T>(Func<T> func) => Dispatcher.InvokeAsync(func).Task;

    /// <summary>
    /// 截屏并按宽等比缩到 maxWidth 以内(未超宽就原样返回)。
    /// 必须在 UI 线程调 —— 位图只在这一侧。
    /// </summary>
    public AgentShot? CaptureShot(int maxWidth)
    {
        var png = CapturePng();
        if (png is null)
            return null;

        var decoder = BitmapDecoder.Create(
            new System.IO.MemoryStream(png), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        var frame = decoder.Frames[0];
        var width = frame.PixelWidth;
        var height = frame.PixelHeight;
        if (maxWidth <= 0 || width <= maxWidth)
            return new AgentShot(png, width, height, 1);

        var scale = (double)maxWidth / width;
        var scaled = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(scaled));
        using var stream = new System.IO.MemoryStream();
        encoder.Save(stream);
        return new AgentShot(stream.ToArray(), scaled.PixelWidth, scaled.PixelHeight, scale);
    }

    /// <summary>按远端像素坐标发鼠标。buttons 是 X11 掩码:1 左、2 中、4 右。越界拒绝。</summary>
    public bool AgentPointer(int x, int y, int buttons)
    {
        var session = _session;
        if (session is null || !IsAlive)
            return false;

        var (width, height) = ScreenSize;
        if (x < 0 || y < 0 || x >= width || y >= height)
            return false;

        session.SendPointer(x, y, buttons);
        return true;
    }

    /// <summary>发一个 X11 keysym,按下与抬起都要调。</summary>
    public bool AgentKey(bool down, int keysym)
    {
        var session = _session;
        if (session is null || !IsAlive)
            return false;

        session.SendKey(down, keysym);
        return true;
    }

    /// <summary>按远端像素坐标发滚轮,delta 为正向上(120 约一格)。越界拒绝。</summary>
    public bool AgentWheel(int x, int y, int delta)
    {
        var session = _session;
        if (session is null || !IsAlive)
            return false;

        var (width, height) = ScreenSize;
        if (x < 0 || y < 0 || x >= width || y >= height)
            return false;

        session.SendWheel(x, y, 0, delta);
        return true;
    }

    private void EnsureStarted()
    {
        if (_started || _disposed)
            return;

        _started = true;
        var (width, height) = MeasureTarget();
        Start(width, height);
    }

    /// <summary>
    /// 建立远端会话。
    ///
    /// 【连接要放到后台线程】—— 这一步是 RDP 握手:协商、TLS、CredSSP(NTLM 校验),
    /// 实测要 2.3 秒左右。放在 UI 线程上,整个 WPF Dispatcher 就卡住 2.3 秒:
    ///   · 窗口画不出来(白屏),连「正在连接…」这几个字都是死的那一瞬间才显示的;
    ///   · 计时器不转,布局不更新,鼠标事件排队;
    ///   · 解除阻塞的瞬间,积压的帧和计时器一起爆出来,画面像「炸开」一样。
    ///
    /// 放在后台线程之后,UI 线程全程通畅:遮罩转圈、窗口能拖、日志能写。
    /// 握手的 2.3 秒本来也只是一段等待,没什么可看的。
    /// </summary>
    private void Start(int width, int height)
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            IRemoteSession? session = null;
            Exception? failure = null;

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    session = _open(width, height);
                    break;
                }
                catch (Exception ex) when (attempt <= 2 && IsTransient(ex))
                {
                    // 服务端「没顾上」的偶发毛病,断开重连基本就好,和系统自带远程桌面的内置重试一致。
                    AppLog.Write($"打开远程会话 {Title} 偶发失败(第 {attempt} 次,自动重试):{ex.Message}");
                    Dispatcher.InvokeAsync(() => _status.Text = $"连接被服务端打断,正在重试(第 {attempt + 1} 次)…");
                    Thread.Sleep(700);
                }
                catch (Exception ex)
                {
                    failure = ex;
                    break;
                }
            }

            // 会话对象是后台线程建的,后面所有操作都得回 UI 线程做。
            Dispatcher.InvokeAsync(() => AttachSession(session, failure));
        });
    }

    /// <summary>把建好的会话接到窗格上,或者把失败原因显示出来。</summary>
    private void AttachSession(IRemoteSession? session, Exception? failure)
    {
        if (_disposed || _closed)
        {
            session?.Dispose();
            return;
        }

        if (session is null)
        {
            var ex = failure!;
            AppLog.Write($"打开远程会话 {Title} 失败: {ex}");
            // 连不上也得让人看见,还得给人一个再试一次的机会。
            ShowDisconnectOverlay(-1);
            _status.Text = "连接失败: " + ex.Message;
            return;
        }

        _session = session;

        // 缩放滤镜不固定:按设备像素比分档挑(整数倍=位精确/放大=Linear/缩小=Fant),
        // 见 ApplyScalingMode。这里先垫一个保守默认,首次摆画面时就会被校正。
        // RDP 帧率高(60fps 预算 16ms),始终走合成器的 Linear,不抢渲染线程。
        RenderOptions.SetBitmapScalingMode(_view, BitmapScalingMode.HighQuality);

        _session.Frame += OnFrame;
        _session.Status += text => Dispatcher.InvokeAsync(() => _status.Text = text);
        _session.Closed += code => Dispatcher.InvokeAsync(() => OnSessionClosed(code));
        _session.Pointer += state => Dispatcher.InvokeAsync(() => ApplyPointer(state));
        _session.PointerPosition += (x, y) => Dispatcher.InvokeAsync(() =>
        {
            _serverPointer = (x, y);
            UpdateCursorOverlay();
        });
        _session.ClipboardFromRemote += text => Dispatcher.InvokeAsync(() => ClipboardFromRemote?.Invoke(this, text));
        _session.ClipboardFilesFromRemote += files => Dispatcher.InvokeAsync(() => ClipboardFilesFromRemote?.Invoke(this, files));

        // 断开时 OnSessionClosed 已经释放过键盘托管:重连成功后焦点还在窗格上就补挂回来,
        // 不然用户得再点一下窗格,键盘才重新交给远程。
        if (IsKeyboardFocused)
            KeyboardGrab.Attach(this);
    }

    /// <summary>
    /// 本机剪贴板的内容(文本和/或文件清单)变了,交给这个窗格的远端。
    /// 会话不支持剪贴板(VNC)时接口给的是空实现,调了也没副作用。
    /// </summary>
    public void SendLocalClipboard(HostClipboard.Snapshot snapshot) =>
        _session?.OfferClipboard(snapshot.Text, snapshot.Files);

    /// <summary>
    /// 会话断了。把画面重新盖上,并写清楚为什么断、能不能重连 ——
    /// 之前这里只把事件抛给上层,画面上留着断前那一帧,用户看着像「卡住了」。
    /// </summary>
    private void OnSessionClosed(int code)
    {
        if (_disposed)
            return;

        // 会话没了,先把旧的收掉,免得重连时旧会话还挂着。
        try
        {
            _session?.Dispose();
        }
        catch
        {
            // 旧会话关不掉没什么可做的,反正已经断了。
        }

        _session = null;
        _closed = true;

        // 会话没了就立刻放开键盘托管:断开的窗格不再有键可转发,继续挂着会把本地击键吞掉。
        KeyboardGrab.Detach(this);

        // 断开后别再有排队中的上屏把遮罩收掉 —— 用户看到的应该是明确的断开提示,
        // 而不是断前那一帧又闪回来(像是没断开)。
        _presentTimer.Stop();
        _firstScreenTimer.Stop();
        _refineTimer.Stop();
        _fastMode = false;
        lock (_gate)
        {
            _drainScheduled = false;
        }

        ShowDisconnectOverlay(code);
        Closed?.Invoke(this, code);
    }

    /// <summary>盖上遮罩层,写明断开原因,并给一个重连入口。</summary>
    private void ShowDisconnectOverlay(int code)
    {
        _status.Text = DisconnectMessage(code);
        _status.SetResourceReference(Control.ForegroundProperty, "DangerBrush");

        // 重连按钮每次重建:上一次那个已经跟着旧会话一起没意义了。
        if (_reconnectButton is not null)
            _overlayContent.Children.Remove(_reconnectButton);

        var button = new Button
        {
            Content = "重新连接",
            Margin = new Thickness(0, 12, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Padding = new Thickness(14, 5, 14, 5),
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, "OutlineButton");
        button.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        button.Click += (_, _) => Reconnect();
        _reconnectButton = button;
        _overlayContent.Children.Add(button);

        _overlay.Visibility = Visibility.Visible;
    }

    /// <summary>把断开原因翻译成一句人话(画面遮罩上用,完整一句)。</summary>
    private static string DisconnectMessage(int code) => code switch
    {
        0 => "远程主机已正常关闭会话",
        -1 => "远程会话被中断",
        _ => $"与远程主机的连接已断开(退出码 {code})",
    };

    /// <summary>把断开原因翻译成一句人话(提示条正文用,短一点)。</summary>
    public static string DescribeDisconnect(int code) => code switch
    {
        0 => "远程主机已正常关闭会话",
        -1 => "远程会话被中断",
        _ => $"退出码 {code}",
    };

    /// <summary>
    /// 重新连一次。断开不等于会话没了 —— 用户常常就是想接着用。
    /// 重连成功就把遮罩层收起来,回到正常画面。
    /// </summary>
    public void Reconnect()
    {
        if (_disposed)
            return;

        // 正在重连的时候别让人连点。
        if (_reconnectButton is not null)
            _reconnectButton.IsEnabled = false;

        _status.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        _status.Text = "正在重新连接…";
        _overlay.Visibility = Visibility.Visible;

        // 新会话接手,旧会话留下的东西不算数了。
        _closed = false;
        _sawFrame = false;
        _fastMode = false;

        // 首屏覆盖图也要重置:新会话的画面得重新攒齐才能整屏呈现,
        // 不然会拿旧会话的覆盖进度直接放行,首屏只出半张。
        lock (_gate)
        {
            _coverage = null;
            _drainScheduled = false;
        }

        _firstScreenTimer.Stop();

        var (width, height) = MeasureTarget();
        Start(width, height);
    }

    /// <summary>
    /// 本机剪贴板的文本变了,交给这个窗格的远端(老路子,不带文件)。
    /// </summary>
    public void SendLocalClipboardText(string text) => _session?.OfferClipboardText(text);

    /// <summary>
    /// 判断是不是「偶发、重试有意义」的错误。典型症状:刚建好的 TLS 连接上服务端回了
    /// 密钥流对不上的记录,SslStream 报 "The decryption operation failed"
    /// (内部 0x80090304 SEC_E_INTERNAL_ERROR / 0x80090328 SEC_E_ILLEGAL_MESSAGE),
    /// 或握手途中被提前掐断 —— 多是服务端 TermService 忙、上一个会话还没拆干净,
    /// 重连一次就好。密码错不算(NLA 会走协议层正常拒绝),不白重试。
    /// </summary>
    private static bool IsTransient(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is System.ComponentModel.Win32Exception w &&
                (w.HResult == unchecked((int)0x80090304) || w.HResult == unchecked((int)0x80090328) ||
                 w.HResult == unchecked((int)0x80090330)))
                return true;

            if (e is TalosDesk.Rdp.RdpException r && r.Message.Contains("提前关闭"))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 窗格该向远端要多大一块桌面。WPF 的尺寸是 DIP,乘上 DPI 缩放才是真实像素;
    /// 对齐成偶数是免得服务端自己向下取整、回的尺寸和请求的对不上。
    /// </summary>
    private (int Width, int Height) MeasureTarget()
    {
        if (ActualWidth < 1 || ActualHeight < 1)
            return (FallbackWidth, FallbackHeight);

        var dpi = VisualTreeHelper.GetDpi(this);
        var width = (int)Math.Round(ActualWidth * dpi.DpiScaleX);
        var height = (int)Math.Round(ActualHeight * dpi.DpiScaleY);

        return (Math.Max(MinRemoteWidth, width & ~1), Math.Max(MinRemoteHeight, height & ~1));
    }

    private void OnSizeChanged()
    {
        if (_session is null || _disposed)
            return;

        // 最小化会量到 0,不能拿它去改远端分辨率。
        if (ActualWidth < 1 || ActualHeight < 1)
            return;

        // 【★ VNC 不进「等远端确认新尺寸」的锁】
        //
        // 这把锁是给 RDP 用的:RDP 改分辨率要一个来回,期间锁住缩放比,
        // 免得旧分辨率的图被按新比例拉糊。VNC 不上这把锁,原因有二:
        //   1. 服务端不一定支持 ExtendedDesktopSize(改分辨率)——不支持时远端永远不回
        //      新尺寸,上锁就会死等 1.5 秒兜底计时器,这期间画面按旧比例摆在新窗格里=「缩放不对」。
        //   2. 就算支持,与其冻住画面,不如先按当前窗格重摆(可能短暂降采样),
        //      远端回了新尺寸再一次性 snap 到 1:1 —— 这比冻 1.5 秒更跟手。
        // 所以 VNC 直接重摆,但仍要按防抖发一次改分辨率请求(现在 VNC 支持 ExtendedDesktopSize 了,
        // 服务端会把帧缓冲改成窗格尺寸做到 1:1 清晰;不支持的服务端里 Resize 自己会 no-op)。
        if (_session is Vnc.VncClient)
        {
            _awaitingRemoteSize = false;
            _sizeLockTimer.Stop();
            UpdateViewTransform();
            UpdateCursorOverlay();
            _resizeTimer.Stop();
            _resizeTimer.Start();
            return;
        }

        // 尺寸变了,远端还没跟上:这段时间里**锁住缩放比**,等远端确认新尺寸再换。
        // 不锁的话,画面会先被按新比例拉一下(糊),远端换完分辨率又拉一次(再糊一次)。
        _awaitingRemoteSize = true;

        // 光标叠加层跟着重摆一次(它的位置依赖缩放比)。
        UpdateCursorOverlay();

        // 兜底:远端要是不换分辨率,1.5 秒后自己放行。
        _sizeLockTimer.Stop();
        _sizeLockTimer.Start();

        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void RequestResize()
    {
        var (width, height) = MeasureTarget();
        _session?.Resize(width, height);
    }

    /// <summary>键盘焦点交给本窗格。切标签时走这里。</summary>
    public void FocusTerminal() => Keyboard.Focus(this);

    /// <summary>按当前尺寸重新要一帧全量,窗口从最小化回来时用。</summary>
    public void Refresh() => _session?.RequestFullUpdate();

    // ---- 画面 ----

    private void OnFrame(RemoteFrame frame)
    {
        if (_disposed || _closed)
            return;

        bool needPresent;
        lock (_gate)
        {
            // 尺寸变了(或首帧):重建后备缓冲并整屏标脏,保证重画一遍。
            var rebuilt = _back is null || _backW != frame.ScreenWidth || _backH != frame.ScreenHeight;
            if (rebuilt)
            {
                _backW = frame.ScreenWidth;
                _backH = frame.ScreenHeight;
                _back = new byte[checked(_backW * _backH * 4)];
                _dirty.Clear();
                _dirty.Add((0, 0, _backW - 1, _backH - 1));
            }

            // 【刚重建的缓冲是全零的】改分辨率之后服务端常年只补变化的那几个矩形,
            // 只按脏矩形贴的话,剩下的区域就停在「零」上,而脏盒已经整屏标了、照样上屏 ——
            // 屏幕上就是一片片 64 对齐的黑块,要等那块下次被改动才会好。
            // 帧里带着整幅缓冲(Source),这时候直接整屏抄一遍最省事。
            if (!(rebuilt && BlitWhole(frame)))
                Blit(frame);

            // 首屏覆盖图:记下这块贴片覆盖了哪些格子,以及它什么时候到的。
            //
            // tick 用 Stopwatch 而不是 DateTime —— 判据要和贴片到达时刻做比较,
            // 用同一把钟才准(DateTime.Now 精度和时钟跳变都靠不住)。
            var tick = Stopwatch.GetTimestamp();
            var quietTicks = (long)(FirstScreenQuiet.TotalSeconds * Stopwatch.Frequency);

            if (_coverage is null)
            {
                _coverage = new RdpScreenCoverage(frame.ScreenWidth, frame.ScreenHeight);
                _firstFrameSince = DateTime.UtcNow;

                // 首帧到了,开始计时:万一后面服务端不再发贴片,
                // 到点也会把已收到的部分上屏,不会一直黑着。
                // OnFrame 跑在收帧线程上,计时器得回 UI 线程去开停。
                Dispatcher.InvokeAsync(() =>
                {
                    _firstScreenTimer.Stop();
                    _firstScreenTimer.Start();
                }, DispatcherPriority.Render);
            }
            else if (_coverage.Width != frame.ScreenWidth || _coverage.Height != frame.ScreenHeight)
            {
                // 分辨率变了 —— 服务端会重发一整屏。
                //
                // 【必须把 _sawFrame 打回 false】,不然闸门就失效了:
                // _sawFrame 为 true 时,OnFrame 里的闸门整段被跳过,
                // 服务端每发一块贴片就立刻上屏一次 —— 画面又变成一块一块往上爬。
                // 这就是「改分辨率之后画面突然又开始爬」的原因。
                //
                // 覆盖图也要重置:新尺寸的格子跟旧的不一样,旧进度不算数。
                //
                // 【不盖遮罩】:用户这会儿正看着画面呢,盖回去是倒退。
                // 旧画面先留在屏幕上,新画面攒齐了再整块换上去。
                _coverage.Reset(frame.ScreenWidth, frame.ScreenHeight);
                _sawFrame = false;
                _firstFrameSince = DateTime.UtcNow;

                Dispatcher.InvokeAsync(() =>
                {
                    _firstScreenTimer.Stop();
                    _firstScreenTimer.Start();
                }, DispatcherPriority.Render);
            }

            _coverage.Mark(frame.X, frame.Y,
                frame.X + frame.Width - 1, frame.Y + frame.Height - 1, tick);

            // 首屏还没画完就先不上屏 —— 等画面静止了再整块呈现,和系统自带远程桌面一个样子。
            //
            // 判据是「画面静止」而不是「几何覆盖满」:服务端的纯色占位块会把几何覆盖
            // 提前凑到 100%,那时候画面其实还是一张纯色底 + 内容正在往上爬。
            // 详见 _coverage 的说明。
            if (!_sawFrame)
            {
                // 注意 IsQuiet 要拿**当前时刻**去比,不是拿这一帧的到达时刻:
                // 这一帧可能已经在队列里躺了一会儿,拿它的时刻当「现在」会低估静止程度。
                //
                // 静默期是自适应的:覆盖图记下了贴片流里出现过的最大间隔,
                // 要求静止期至少盖得住那个空档,不然空档一过就误判成「画完了」。
                var now = Stopwatch.GetTimestamp();
                var need = _coverage.AdaptiveQuietTicks(quietTicks);
                var expired = DateTime.UtcNow - _firstFrameSince >= FirstFrameTimeout;

                // 【硬闸门】画面还是一整片纯色 → 服务端的占位屏,绝不能放出去。
                //
                // 这条不依赖时间,所以不赌。服务端铺占位块时画面 100% 是同一个颜色;
                // 真画面永远不是(有壁纸渐变、窗口、图标)。等到画面不再是纯色,
                // 才说明真内容已经盖上来了。
                var dominant = DominantColorRatio();

                // 和守望者用同一套判据(见 IsFirstScreenReady 的说明):
                // 「内容就位」这条不看时间,所以用户一直动鼠标也不会卡住首屏。
                if (!IsFirstScreenReady(_coverage, now, need, dominant) && !expired)
                {
                    _framesBlocked++;
                    return;
                }

                _framesPassed++;
                // 静止了(或超时兜底):不用再等守望者了。
                Dispatcher.InvokeAsync(_firstScreenTimer.Stop, DispatcherPriority.Render);
            }

            // 一轮爆发里(服务端一块一块发)只排一次上屏,后面的贴片直接并进
            // 后备缓冲,等这一轮到点了再一次性合成。
            needPresent = !_drainScheduled;
            if (needPresent)
                _drainScheduled = true;
        }

        if (!needPresent)
            return;

        SchedulePresent("frame");
    }

    /// <summary>
    /// 排一次上屏,并保证两次上屏之间至少隔 <see cref="FrameInterval"/>。
    ///
    /// 节流的用意:服务端把整屏拆成几百块 64x64 贴片一口气发过来时,
    /// 每块都上屏一次,UI 线程会被几百次「快照 + WritePixels + 缩放合成」打爆,
    /// 画面变成一块块往上爬,鼠标也被挤得没反应。
    /// 按节奏合并成一次,屏幕才是整块出来的。
    ///
    /// 【按到达节拍,不对齐固定网格】这一版判的是「距上次上屏过了多久」,
    /// 而不是「现在是不是某个 16ms 网格点」。
    ///
    /// 对齐网格的做法是:due = 上次上屏 + 16ms,于是每帧都要等到那个边界才上屏。
    /// 帧来得越密,这个等待越接近 16ms —— 白白多出将近一帧的延迟,
    /// 表现出来就是「画面总差那么一点点」。
    /// 按到达节拍则是:间隔够了就**立刻**上屏,不够才排一个精确的 timer。
    ///
    /// 注意 OnFrame 跑在收帧线程上,所以真正上屏必须回 Dispatcher。
    /// </summary>
    private void SchedulePresent(string source = "frame")
    {
        _presentSource = source;

        var now = Stopwatch.GetTimestamp();
        var intervalTicks = (long)(FrameInterval.TotalSeconds * Stopwatch.Frequency);

        // 上一次上屏才刚过,那就把这一轮推到下一个节拍点。
        var due = _lastPresentTicks + intervalTicks;
        if (due < now)
            due = now;

        _presentDueTicks = due;
        var delay = due - now;

        _presentTimer.Stop();
        if (delay <= 0)
        {
            // 已经到点了,直接回 UI 线程上屏。
            Dispatcher.InvokeAsync(Present, DispatcherPriority.Render);
            return;
        }

        _presentTimer.Interval = TimeSpan.FromMilliseconds(
            delay * 1000.0 / Stopwatch.Frequency);
        _presentTimer.Start();
    }

    /// <summary>
    /// 把后备缓冲的脏区上屏。只在 UI 线程调用。
    /// 外壳只干一件事:PresentCore 无论抛什么,_drainScheduled 都必须复位 ——
    /// 以前异常直接捅穿 Dispatcher,这个标志永久卡 true,后续帧再也不排上屏,
    /// 画面就此冻结(用户看到的「键鼠完全没反应」有一大半是它)。
    /// </summary>
    private void Present()
    {
        try
        {
            PresentCore();
        }
        catch (Exception ex)
        {
            // 带上现场快照:光一句 Message 定不了位 —— 把画布/后备缓冲/脏盒/
            // 缩放器的尺寸都记下来,下一次复发直接对着数字找越界的那一块。
            string state;
            lock (_gate)
            {
                var sample = string.Join(";", _dirty.Take(8).Select(d => $"({d.Item1},{d.Item2})-({d.Item3},{d.Item4})"));
                state = $"画布={_bitmap?.PixelWidth}x{_bitmap?.PixelHeight} 后备={_backW}x{_backH} " +
                    $"脏盒={_dirty.Count}[{sample}] 缩放器={_scaler?.DstWidth}x{_scaler?.DstHeight} " +
                    $"预缩放={_scaled?.PixelWidth}x{_scaled?.PixelHeight} 整幅重缩={_rescaleAll}/{_bgRescaleRunning}";
            }
            AppLog.Write($"上屏异常(已兜底,下一帧重试): {ex.Message} | {state} | {ex.StackTrace}");
            lock (_gate)
            {
                _drainScheduled = false;
            }
        }
    }

    private void PresentCore()
    {
        if (_disposed || _closed)
            return;

        var startedAt = Stopwatch.GetTimestamp();

        int bw, bh;
        lock (_gate)
        {
            // 没脏区也没待整幅重缩:这一轮没活干。
            if (_back is null || (_dirty.Count == 0 && !_rescaleAll))
            {
                _drainScheduled = false;
                return;
            }

            bw = _backW;
            bh = _backH;
        }

        // 会话刚改过尺寸:先按新尺寸重建画布,再上屏。
        if (_bitmap is null || _bitmap.PixelWidth != bw || _bitmap.PixelHeight != bh)
        {
            _width = bw;
            _height = bh;
            _bitmap = new WriteableBitmap(_width, _height, 96, 96, PixelFormats.Bgra32, null);
            _view.Source = _bitmap;

            // Stretch.None 下 Image 的尺寸由 Source 决定,但在 Canvas 里
            // 显式写死更稳(免得某一帧 Source 还没生效时量到 0)。
            _view.Width = _width;
            _view.Height = _height;

            // 旧坐标系的脏盒一律作废:远端刚换了分辨率,_dirty 里攒的还是旧尺寸的
            // 矩形,拿它们喂新画布会越界(WritePixels 直接抛「缓冲区不够大」)。
            // 整幅标脏,下面按新尺寸把整帧搬一遍。
            lock (_gate)
            {
                _dirty.Clear();
                _dirty.Add((0, 0, _width - 1, _height - 1));
            }

            // 远端确认了新分辨率 —— 解锁缩放比,这一次性换到新的比例上。
            _awaitingRemoteSize = false;
            _sizeLockTimer.Stop();

            GridChanged?.Invoke(this);
            UpdateViewTransform();
        }

        // 预缩放画布:源尺寸或设备比变了就重建,并整幅重缩一遍。
        var preScale = UsePreScale;
        var dpi = VisualTreeHelper.GetDpi(this);
        var dpiX = dpi.DpiScaleX;
        var dpiY = dpi.DpiScaleY;
        var swapSource = false;
        if (preScale)
        {
            var devX = _pendingDevScaleX;
            var devY = _pendingDevScaleY;
            if (_scaler is null || _scaled is null
                || _scaler.SrcWidth != bw || _scaler.SrcHeight != bh
                || Math.Abs(devX - _devScaleX) > 1e-9
                || Math.Abs(devY - _devScaleY) > 1e-9)
            {
                _devScaleX = devX;
                _devScaleY = devY;
                _scaler = new LanczosScaler(bw, bh, devX, devY);
                _scaled = new WriteableBitmap(Math.Max(1, _scaler.DstWidth), Math.Max(1, _scaler.DstHeight),
                    96, 96, PixelFormats.Bgra32, null);
                _rescaleAll = true;
                swapSource = true;
            }
        }

        // 直接往 WriteableBitmap 的后备存储里搬脏区,只走一遍内存。
        //
        // 以前是「先拷进一块快照缓冲,再让 WritePixels 把快照拷进后备存储」——
        // 整屏刷新时同一份 4.7MB 要搬两遍。真机实测那两次 27ms 的上屏尖峰就出在这。
        //
        // 拷贝必须在 _gate 里做:以前靠「快照已经拷完」把收帧线程隔开,现在目标就是
        // 后备存储,只能自己把这段时间挡住。Lock 会挡住 WPF 渲染线程,所以锁内只留
        // 纯 memcpy,不写日志、不碰 UI。
        _bitmap.Lock();
        var stale = false;
        var enterFast = false;
        var dirtyPixels = 0L;
        var boxes = 0;
        try
        {
            lock (_gate)
            {
                // 两次取尺寸之间尺寸可能变过(重连/改窗口),那这一轮作废 ——
                // 脏标记不动,下面按新尺寸重新排一次。
                if (_back is null || _backW != bw || _backH != bh)
                {
                    stale = true;
                }
                else
                {
                    // 【拷贝必须持 _gate】目标是位图后备存储,而收帧线程还在往 _back 写。
                    // 把这一轮拿到的脏块全部拷完再清表,「拷过的」和「清掉的」才是一批。
                    var dstBase = _bitmap.BackBuffer;
                    var dstStride = _bitmap.BackBufferStride;
                    var srcStride = bw * 4;
                    boxes = _dirty.Count;
                    var dirtyBoxes = _dirty.ToArray();

                    foreach (var (bl, bt, br, bb) in dirtyBoxes)
                    {
                        // 脏盒四边先夹进后备缓冲:任何一条漏网的旧坐标/越界盒,
                        // 夹完最多白拷一块,绝不能让 Marshal.Copy 读越界。
                        var x = Math.Clamp(bl, 0, bw - 1);
                        var y = Math.Clamp(bt, 0, bh - 1);
                        var width = Math.Clamp(br + 1, 0, bw) - x;
                        var height = Math.Clamp(bb + 1, 0, bh) - y;
                        if (width <= 0 || height <= 0)
                            continue;

                        var rowBytes = width * 4;
                        if (dstStride == srcStride && x == 0 && rowBytes == srcStride)
                        {
                            // 整行覆盖(全屏刷新就是这种):源和目的布局一致,一次搬完。
                            Marshal.Copy(_back, y * srcStride, IntPtr.Add(dstBase, y * dstStride), height * srcStride);
                        }
                        else
                        {
                            for (var row = 0; row < height; row++)
                            {
                                Marshal.Copy(
                                    _back,
                                    (y + row) * srcStride + x * 4,
                                    IntPtr.Add(dstBase, (y + row) * dstStride + x * 4),
                                    rowBytes);
                            }
                        }

                        _bitmap.AddDirtyRect(new Int32Rect(x, y, width, height));
                        dirtyPixels += (long)width * height;
                    }

                    // 预缩放:整幅重缩走后台线程(不卡 UI/键盘钩子),增量脏区
                    // 在 UI 线程顺手缩。读 _back 写 _scaled 都在 _gate 里。
                    //
                    // 【快速路径】拖窗口时大面积更新每帧都来,CPU 重缩追不上 ——
                    // 直接呈现原始画布(上面已拷好),缩放交给 GPU 合成器,
                    // 静止后由 RefineAfterQuiet 整幅精修回锐利画布。
                    if (preScale && _scaler is { } scaler && _scaled is { } scaledBmp)
                    {
                        if (_fastMode || (!_actualPixels && !_rescaleAll
                            && dirtyPixels * FastModeDirtyDivisor > (long)bw * bh))
                        {
                            enterFast = !_fastMode;
                            _fastMode = true;
                        }
                        else
                        {
                            if (_rescaleAll && !_bgRescaleRunning)
                                StartBackgroundRescale(scaler, bw, bh, srcStride);

                            // 增量脏区:外扩滤波 tap 后映射到目的矩形,夹到画幅内再写。
                            if (!_rescaleAll && dirtyBoxes.Length > 0)
                            {
                                foreach (var (bl, bt, br, bb) in dirtyBoxes)
                                {
                                    // 脏盒同样先夹进源画幅:旧坐标系的盒子喂给新缩放器,
                                    // 反查出来的目的矩形会整个飘出画幅。
                                    var sl = Math.Clamp(bl, 0, bw - 1);
                                    var st = Math.Clamp(bt, 0, bh - 1);
                                    var sr = Math.Clamp(br, 0, bw - 1);
                                    var sbot = Math.Clamp(bb, 0, bh - 1);
                                    if (sr < sl || sbot < st)
                                        continue;

                                    var (dx0, dy0, dx1, dy1) = scaler.DestRectFor(sl, st, sr, sbot);
                                    dx0 = Math.Clamp(dx0, 0, scaledBmp.PixelWidth - 1);
                                    dx1 = Math.Clamp(dx1, 0, scaledBmp.PixelWidth - 1);
                                    dy0 = Math.Clamp(dy0, 0, scaledBmp.PixelHeight - 1);
                                    dy1 = Math.Clamp(dy1, 0, scaledBmp.PixelHeight - 1);
                                    var rw = dx1 - dx0 + 1;
                                    var rh = dy1 - dy0 + 1;
                                    if (rw <= 0 || rh <= 0)
                                        continue;

                                    // 目的缓冲常驻复用:WritePixels 当场拷走,下一块再用同一块。
                                    var need = rw * rh * 4;
                                    if (_regionBuf is null || _regionBuf.Length < need)
                                        _regionBuf = new byte[need];
                                    var buf = _regionBuf;
                                    scaler.RescaleRegion(_back, srcStride, buf, rw * 4, dx0, dy0, dx1, dy1);

                                    // 最后一道闸:矩形/跨距/缓冲三者必须自洽,不自洽就跳过这一块
                                    // 并记下现场 —— 宁可少画一块(下一帧补),不能把整轮上屏炸掉。
                                    if (dx0 + rw > scaledBmp.PixelWidth || dy0 + rh > scaledBmp.PixelHeight
                                        || buf.Length < (rh - 1) * (rw * 4) + rw * 4)
                                    {
                                        AppLog.Write($"增量重缩越界已跳过: rect=({dx0},{dy0},{rw},{rh}) " +
                                            $"预缩放={scaledBmp.PixelWidth}x{scaledBmp.PixelHeight} buf={buf.Length} 源盒=({sl},{st})-({sr},{sbot})");
                                        continue;
                                    }

                                    // 【源矩形 vs 目的坐标】WritePixels 的 sourceRect 是「源缓冲内」
                                    // 要拷的子矩形,destX/destY 才是写进位图的位置。buf 是 rw×rh 的
                                    // 紧凑缓冲、从 (0,0) 起 —— 源矩形必须是 (0,0,rw,rh),目的坐标
                                    // 放 (dx0,dy0)。以前把 (dx0,dy0) 填进源矩形、目的给 (0,0),
                                    // 只要脏区不在左上角,WPF 就按 (dy0+rh) 行去算源缓冲大小,
                                    // 必抛「缓冲区不够大」—— 光标闪烁那种小脏区每帧炸,画面永不更新。
                                    scaledBmp.WritePixels(new Int32Rect(0, 0, rw, rh), buf, rw * 4, dx0, dy0);
                                }
                            }
                        }
                    }

                    // 整幅重缩进行中:这一批脏盒不缩也不清 —— 快照是开工那一刻的,
                    // 现在缩进去也会被落地的整幅结果盖掉;留着,落地后下一轮再缩,
                    // 重缩期间到达的帧才不丢。
                    // 快速模式的脏盒则直接清:像素已在原始画布上,GPU 直接呈现。
                    if (!_rescaleAll || _fastMode)
                        _dirty.Clear();
                }
            }
        }
        finally
        {
            _bitmap.Unlock();
        }

        if (stale)
        {
            // 脏标记还在,重新排一轮:下一轮按新尺寸重建画布。
            SchedulePresent("drain");
            return;
        }

        // 快速路径:这一轮有更新就把精修闹钟拨后 —— 拖动一直在继续就不精修,
        // 真静止了才整幅重缩换回锐利画布。刚进快速模式还要把 Source 换成原始画布。
        if (_fastMode && boxes > 0)
        {
            if (enterFast)
            {
                _view.Source = _bitmap;
                _view.Width = bw / dpiX;
                _view.Height = bh / dpiY;
                UpdateViewTransform();
            }

            _refineTimer.Stop();
            _refineTimer.Start();
        }

        // 预缩放画布这轮刚建好:后台重缩没在跑才立刻换 Source;
        // 在跑就等结果落地再换(ApplyBackgroundRescale),不然重缩这一两百毫秒
        // 里 _scaled 还是空的,用户看到黑屏一闪。等待期间继续显示全分辨率画布。
        // 快速模式/实际像素下不换:前者正靠原始画布跟手,后者恒看原始画布。
        if (swapSource && !_fastMode && !_actualPixels && !_bgRescaleRunning && _scaled is { } sb)
        {
            _view.Source = sb;
            _view.Width = sb.PixelWidth / dpiX;
            _view.Height = sb.PixelHeight / dpiY;
            UpdateViewTransform();
        }

        _lastPresentTicks = Stopwatch.GetTimestamp();
        LastPresentSource = _presentSource;
        Presents++;
        if (boxes > _dirtyPeakBoxes)
            _dirtyPeakBoxes = boxes;
        CountPresent(_lastPresentTicks - startedAt, dirtyPixels, bw * bh);

        // 【首屏收尾】画面第一次真的上屏了 —— 把遮罩收掉。
        //
        // 这一段必须紧跟在 WritePixels 之后、**不能**被下面的 drain 分支跳过。
        // 以前它写在函数末尾,而 drain 分支会先 return,于是:
        //   上屏了 → 但 _sawFrame 还是 false → 闸门继续拦 → 遮罩一直不收
        //   → 用户永远只看到「正在连接…」,哪怕画面早就画好了。
        // 那一轮 drain 之后 _drainScheduled 还被置成 true,Present() 空转不停
        // (脏区已经是空的,每 15ms 转一次),UI 线程被这个空转占着。
        if (!_sawFrame)
        {
            _sawFrame = true;

            // 重连成功、画面回来了:把断开时加的那层收掉,重连按钮也撤了。
            if (_reconnectButton is not null)
            {
                _overlayContent.Children.Remove(_reconnectButton);
                _reconnectButton = null;
            }

            _status.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
            _overlay.Visibility = Visibility.Collapsed;

            AppLog.Write($"RDP 首屏已呈现(累计 {Presents} 次上屏),画面 {bw}x{bh},遮罩已收起");

            // 画面回来了:告诉上层把「已断开」的标记撤掉。
            Restored?.Invoke(this);

        }

        // 还有贴片在排队(上屏期间又进来新的),接着排下一轮。
        // 整幅重缩在后台跑时不排:脏盒是故意留着的,落地回调自会排下一轮,
        // 这里再排就是每 15ms 空转一圈。
        lock (_gate)
        {
            if (_dirty.Count > 0 && !(_rescaleAll && _bgRescaleRunning))
            {
                SchedulePresent("drain");
                return;
            }

            _drainScheduled = false;
        }
    }

    /// <summary>
    /// 整幅重缩的后台工序:持 _gate 快照一份源帧(纯 memcpy,几毫秒),
    /// 然后把 Lanczos 计算丢给线程池。_rescaleAll 保持 true 直到结果落地 ——
    /// 期间增量脏区照常上屏,不被整幅重缩堵住。
    /// </summary>
    private void StartBackgroundRescale(LanczosScaler scaler, int bw, int bh, int srcStride)
    {
        byte[] snapshot;
        lock (_gate)
        {
            if (_back is null || _backW != bw || _backH != bh)
                return;
            snapshot = new byte[bw * bh * 4];
            Buffer.BlockCopy(_back, 0, snapshot, 0, snapshot.Length);
        }

        _bgRescaleRunning = true;
        var dstW = scaler.DstWidth;
        var dstH = scaler.DstHeight;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            var buf = new byte[dstW * dstH * 4];
            try
            {
                scaler.RescaleRegion(snapshot, srcStride, buf, dstW * 4, 0, 0, dstW - 1, dstH - 1);
            }
            catch (Exception ex)
            {
                AppLog.Write($"后台重缩失败: {ex.Message}");
            }

            Dispatcher.InvokeAsync(() => ApplyBackgroundRescale(scaler, buf));
        });
    }

    /// <summary>后台重缩结果回 UI 线程落地。缩放器已重建(窗口又变了)就丢弃这份过期结果。</summary>
    private void ApplyBackgroundRescale(LanczosScaler scaler, byte[] buf)
    {
        _bgRescaleRunning = false;

        if (_disposed || _closed)
            return;

        if (!ReferenceEquals(scaler, _scaler) || _scaled is not { } bmp
            || bmp.PixelWidth != scaler.DstWidth || bmp.PixelHeight != scaler.DstHeight)
        {
            // 画布换了:这份结果过期。_rescaleAll 仍 true,下一轮按新缩放器重缩。
            SchedulePresent("rescale");
            return;
        }

        bmp.WritePixels(new Int32Rect(0, 0, bmp.PixelWidth, bmp.PixelHeight),
            buf, bmp.PixelWidth * 4, 0, 0);
        _rescaleAll = false;

        // 结果落地才换 Source:重缩期间一直显示全分辨率画布,没有黑屏闪。
        // 实际像素模式恒看原始画布,精修结果只落缓冲不换呈现。
        if (!_actualPixels && !ReferenceEquals(_view.Source, bmp))
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _view.Source = bmp;
            _view.Width = bmp.PixelWidth / dpi.DpiScaleX;
            _view.Height = bmp.PixelHeight / dpi.DpiScaleY;
            UpdateViewTransform();
        }

        SchedulePresent("rescale-done");
    }

    /// <summary>
    /// 快速路径的精修闹钟:大面积更新停了一小段,画面静止了 —— 退出快速模式,
    /// 排一轮整幅重缩(后台线程算,落地时 ApplyBackgroundRescale 换回设备像素画布)。
    /// 精修期间原始画布照常上屏,画面不冻结;用户又拖起来就再进快速模式。
    /// </summary>
    private void RefineAfterQuiet()
    {
        _refineTimer.Stop();
        if (_disposed || _closed || !_fastMode)
            return;

        _fastMode = false;
        _rescaleAll = true;
        SchedulePresent("refine");
    }

    /// <summary>
    /// 累加上屏耗时,满一个统计窗口就落一行日志。
    /// 脏区占比能把两种完全不同的慢区分开:占比高就是每帧都在重传整屏,
    /// 占比低但次数多就是帧太密 —— 两种改法不一样。
    /// </summary>
    private void CountPresent(long elapsedTicks, long dirtyPixels, int screenPixels)
    {
        _presentCount++;
        _presentTicks += elapsedTicks;
        _presentDirtyPixels += dirtyPixels;
        _presentScreenPixels += screenPixels;
        if (elapsedTicks > _presentMaxTicks)
            _presentMaxTicks = elapsedTicks;

        var window = Stopwatch.GetTimestamp() - _presentWindowTicks;
        if (window < Stopwatch.Frequency * 3)
            return;

        var totalMs = _presentTicks * 1000.0 / Stopwatch.Frequency;
        var maxMs = _presentMaxTicks * 1000.0 / Stopwatch.Frequency;
        var share = _presentScreenPixels <= 0
            ? 0
            : _presentDirtyPixels * 100.0 / _presentScreenPixels;
        AppLog.Write($"RDP 上屏统计: {window * 1.0 / Stopwatch.Frequency:F1}s 内 {_presentCount} 次," +
            $"合计 {totalMs:F0}ms  单次峰值 {maxMs:F1}ms  脏区平均 {share:F0}%" +
            (_dirtyPeakBoxes > 1
                ? $"  脏块峰值 {_dirtyPeakBoxes}"
                : ""));

        _presentWindowTicks = Stopwatch.GetTimestamp();
        _presentCount = 0;
        _presentTicks = 0;
        _presentMaxTicks = 0;
        _presentDirtyPixels = 0;
        _presentScreenPixels = 0;
        _dirtyPeakBoxes = 0;
    }

    /// <summary>
    /// 后备缓冲里「最大同色块」占的比例。
    ///
    /// 这是判别「服务端占位屏」和「真实画面」的结构性信号,不依赖时间。
    ///
    /// 为什么要它:光靠「画面静止多久」是**赌**。服务端铺完占位块到开始盖真内容
    /// 之间的空档长度实测有 170ms、280ms、476ms、568ms 等多种,还会随调度变。
    /// 固定窗口赌输了就会把一整片纯色放给用户 —— 也就是原来那个「一块一块往上爬」。
    /// 而「画面是不是一片纯色」跟时间无关,占位屏永远是纯色,真画面永远不是。
    ///
    /// 判据本身在 <see cref="PlaceholderDetector"/> 里,那里有完整的道理说明。
    /// </summary>
    private double DominantColorRatio() =>
        PlaceholderDetector.DominantColorRatio(_back!, _backW, _backH);

    /// <summary>
    /// 画面是不是「服务端还没画完的占位屏」。
    ///
    /// 判据:画面几乎是一个颜色(默认 98% 以上)。占位屏一定是这样的;
    /// 真实画面一定不是 —— 桌面有壁纸渐变、窗口、图标、文字,同色块再大也到不了 98%。
    ///
    /// 阈值定 98% 是实测出来的:占位屏是 100%,而真实桌面最大的同色块只有 1~2%
    /// (大面积的纯白窗口也才 40% 左右)。两者中间空得很远,阈值怎么取都对。
    /// </summary>
    private const double PlaceholderColorRatio = PlaceholderDetector.PlaceholderRatio;

    /// <summary>
    /// 画面当前**实际摆上去**的缩放比和留白。
    ///
    /// 画面摆好了之后,这套值就是权威的:鼠标换算、光标叠加层都必须按它来,
    /// 不能重新按当前窗格尺寸算一遍 —— 锁定期里(等远端换分辨率)两者是不一致的,
    /// 按「理想值」算就会点偏。
    /// </summary>
    private double _appliedScaleX;
    private double _appliedScaleY;
    private double _appliedOffsetX;
    private double _appliedOffsetY;

    /// <summary>
    /// 呈现模式:false = 适应窗格(等比缩放),true = 实际像素 1:1。
    ///
    /// 服务端分辨率改不动时(老式 VNC 服务端这类不支持 ExtendedDesktopSize 的),
    /// 缩小呈现必然发糊 —— WPF 最好的 Fant 滤镜也变不出丢掉的像素。
    /// 1:1 让 1 个远端像素落 1 个设备像素,看小字时切过来就是锐的;
    /// 画面比窗格大时中键拖拽平移。
    /// </summary>
    private bool _actualPixels;
    private double _panX;
    private double _panY;
    private bool _panning;
    private Point _panStart;
    private MenuItem? _zoomMenuItem;

    /// <summary>
    /// 把画面按「等比缩放 + 居中留白」摆到宿主画布上。
    ///
    /// 缩放用 <see cref="ScaleTransform"/> 而不是 Image 的 Stretch:
    /// Stretch 走的是 WPF 的 CPU 重采样(每帧重算全屏),RenderTransform 由
    /// 合成器在 GPU 上做,只重传被改过的那块纹理。
    ///
    /// 缩放比和留白,和 <see cref="TryGetScale"/> 是同一套口径 ——
    /// 鼠标坐标换算必须和画面实际呈现的位置一致,否则点哪儿偏哪儿。
    /// </summary>
    private void UpdateViewTransform()
    {
        if (_width <= 0 || _height <= 0)
            return;

        // 这把锁只给 RDP:等远端确认新分辨率后再换比例,避免旧图先被拉糊。
        // VNC 在 OnSizeChanged 里已经放行,固定分辨率服务端直接整窗适配。
        if (_awaitingRemoteSize)
            return;

        if (!TryGetScale(out var scaleX, out var scaleY, out var offsetX, out var offsetY))
            return;

        // 记下实际摆上去的值:鼠标换算和光标叠加层都以它为准。
        _appliedScaleX = scaleX;
        _appliedScaleY = scaleY;
        _appliedOffsetX = offsetX;
        _appliedOffsetY = offsetY;

        var dpi = VisualTreeHelper.GetDpi(this);
        var dpiX = dpi.DpiScaleX;
        var dpiY = dpi.DpiScaleY;

        // VNC 预缩放:这里只记目标设备比,画布重建/整幅重缩在下一轮 Present 做。
        // 横纵轴分别记,固定分辨率服务端靠它把完整桌面铺满窗格。
        // 阈值给 0.0005:窗口拖拽时的连续微变不该每帧都整幅重缩。
        if (UsePreScale && (Math.Abs(scaleX * dpiX - _pendingDevScaleX) > 0.0005
                            || Math.Abs(scaleY * dpiY - _pendingDevScaleY) > 0.0005))
        {
            _pendingDevScaleX = scaleX * dpiX;
            _pendingDevScaleY = scaleY * dpiY;
            if (_scaled is not null)
            {
                _rescaleAll = true;
                SchedulePresent("rescale");
            }
        }

        ApplyScalingMode(scaleX, scaleY, dpiX, dpiY);

        if (_view.RenderTransform is not ScaleTransform st)
        {
            st = new ScaleTransform(1, 1);
            _view.RenderTransform = st;
        }

        double displayX;
        double displayY;
        if (!_actualPixels && UsePreScale && _view.Source is BitmapSource source
            && source.PixelWidth > 0 && source.PixelHeight > 0)
        {
            // 当前不管是旧预缩放图还是原始图,先按它现有的像素尺寸铺满宿主。
            // 后台重缩完成后换成新画布,这里再按新尺寸复算,期间不露灰边。
            displayX = _host.ActualWidth / source.PixelWidth;
            displayY = _host.ActualHeight / source.PixelHeight;
        }
        else
        {
            // 实际像素模式恒为 1/dpi;RDP 和画布未就绪时按目标缩放比摆原始尺寸位图。
            displayX = !_actualPixels && UsePreScale && _scaled is not null ? 1 / dpiX : scaleX;
            displayY = !_actualPixels && UsePreScale && _scaled is not null ? 1 / dpiY : scaleY;
        }

        st.ScaleX = displayX;
        st.ScaleY = displayY;

        Canvas.SetLeft(_view, offsetX);
        Canvas.SetTop(_view, offsetY);
    }

    /// <summary>
    /// 按设备像素比挑 VNC 的缩放滤镜。
    ///
    /// 原生查看器的锐利感来自 GDI 的 HALFTONE:放大时是窄滤镜,笔画对比度保得住。
    /// WPF 的 Fant 是宽核低通,**放大**时把 1px 文字的边缘磨得发软 —— 与原生对照
    /// 「左锐右糊」的差距就在这。Fant 只在**缩小**时才是最优解(正确平均、不锯齿)。
    /// 所以:设备像素整数倍用 NearestNeighbor(位精确,零重采样);
    /// 放大用 Linear(与 HALFTONE 同族的窄滤镜,锐);缩小保持 Fant。
    /// </summary>
    private void ApplyScalingMode(double scaleX, double scaleY, double dpiX, double dpiY)
    {
        BitmapScalingMode mode;
        if (_session is not Vnc.VncClient)
        {
            mode = BitmapScalingMode.Linear;
        }
        else if (!_fastMode && ReferenceEquals(_view.Source, _scaled) && !(_rescaleAll && _bgRescaleRunning))
        {
            // 最终预缩放画布就是设备像素尺寸,上屏不再采样。
            // 呈现的是原始画布时(快速模式/重缩等待期)绝不能走这条 ——
            // NearestNeighbor 缩原始图会锯齿,得交给下面的 GPU 滤镜。
            mode = BitmapScalingMode.NearestNeighbor;
        }
        else
        {
            var deviceX = scaleX * dpiX;
            var deviceY = scaleY * dpiY;
            mode = Math.Abs(deviceX - 1) < 0.005 && Math.Abs(deviceY - 1) < 0.005
                ? BitmapScalingMode.NearestNeighbor
                : deviceX > 1 || deviceY > 1 ? BitmapScalingMode.Linear
                : BitmapScalingMode.HighQuality;
        }

        RenderOptions.SetBitmapScalingMode(_view, mode);
    }

    /// <summary>把一帧并进后备缓冲,撑大脏包围盒。只在 _gate 内调用。</summary>
    private void Blit(RemoteFrame frame)
    {
        if (_back is not { } back)
            return;

        // 像素可能来自会话的整幅帧缓冲(RDP 直接递引用,零拷贝),也可能是脏块本身(VNC)。
        // 两者只差行跨距和首像素下标,取值口径收在 RemoteFrame 里。
        var source = frame.PixelSource;
        if (source.Length == 0)
            return;

        var x0 = Math.Max(0, frame.X);
        var y0 = Math.Max(0, frame.Y);
        var x1 = Math.Min(_backW, frame.X + frame.Width);
        var y1 = Math.Min(_backH, frame.Y + frame.Height);
        if (x1 <= x0 || y1 <= y0)
            return;

        var rowBytes = (x1 - x0) * 4;
        var srcStride = frame.PixelStride;
        var srcBase = frame.PixelOffset;
        for (var y = y0; y < y1; y++)
        {
            var srcRow = srcBase + ((y - frame.Y) * srcStride) + ((x0 - frame.X) * 4);
            if (srcRow + rowBytes > source.Length)
                break; // 帧数据被截断:画到这儿为止,别越界。

            Buffer.BlockCopy(source, srcRow, back, (y * _backW + x0) * 4, rowBytes);
        }

        AddDirty(x0, y0, x1 - 1, y1 - 1);
    }

    /// <summary>
    /// 记一块脏矩形。只在 _gate 内调用。
    ///
    /// 块数到顶就并成一个包围盒 —— 宁可多拷几块空地,也不能让「几千块逐块贴」
    /// 把一帧的上屏开销顶上去。
    /// </summary>
    private void AddDirty(int l, int t, int r, int b)
    {
        if (_dirty.Count >= MaxDirtyRects)
        {
            var (nl, nt, nr, nb) = _dirty[0];
            foreach (var (dl, dt, dr, db) in _dirty)
            {
                if (dl < nl) nl = dl;
                if (dt < nt) nt = dt;
                if (dr > nr) nr = dr;
                if (db > nb) nb = db;
            }

            if (l < nl) nl = l;
            if (t < nt) nt = t;
            if (r > nr) nr = r;
            if (b > nb) nb = b;

            _dirty.Clear();
            _dirty.Add((nl, nt, nr, nb));
            return;
        }

        _dirty.Add((l, t, r, b));
    }

    /// <summary>
    /// 整幅帧缓冲抄进后备缓冲(行跨距不一样也能抄)。
    ///
    /// 只在刚重建 _back / 会话换了分辨率时用 —— 那时后备缓冲是全零的,
    /// 而服务端下一帧可能只送变化的那几块,只贴脏矩形会留下大片黑块。
    /// 返回 false 表示这帧没带整幅数据(VNC 那种一块一块给的),调用方退回按脏矩形贴。
    /// 只在 _gate 内调用。
    /// </summary>
    private bool BlitWhole(RemoteFrame frame)
    {
        if (_back is not { } back || frame.Source is not { } source || frame.SourceStride <= 0)
            return false;

        var stride = frame.SourceStride;
        if (stride < _backW * 4 || source.Length < (long)stride * _backH)
            return false;

        if (stride == _backW * 4)
        {
            Buffer.BlockCopy(source, 0, back, 0, _backW * _backH * 4);
            return true;
        }

        for (var y = 0; y < _backH; y++)
            Buffer.BlockCopy(source, y * stride, back, y * _backW * 4, _backW * 4);

        return true;
    }

    // ---- 输入 ----

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var keysym = KeyMap.ToKeysym(Normalize(e));
        if (keysym == 0)
            return;

        // 钩子接管时击键只走钩子一条路:这里再转发一遍会给远端发双份,
        // 直通的本地快捷键还会把幽灵修饰键漏给远端。只标 Handled 挡 WPF 默认行为。
        if (KeyboardGrab.IsAttached(this))
        {
            // 钩子活着且闸门成立:这一键(物理键和远控软件注入的键都一样)
            // 已被钩子吞掉/直通处理,WPF 不碰。
            // 闸门不成立(鼠标在窗外)时钩子只放行,键落到这里就得自己转发。
            if (KeyboardGrab.HookAlive && KeyboardGrab.InScope())
            {
                e.Handled = true;
                return;
            }

            // 钩子被 Windows 按超时静默摘了(句柄还在、回调不来):不能继续只吞不转发,
            // 不然键盘完全失灵。顺手重装钩子,这一键走 WPF 兜底 ——
            // 直通键(本应用快捷键)留给本地,其余照发远端。
            KeyboardGrab.ReviveIfDead();
            if (KeyboardGrab.IsPassthrough(Normalize(e), Keyboard.Modifiers))
                return;

            // 钩子死前状态机可能正挂着修饰键没抬起,兜底不经过状态机,
            // 先清掉远端的幽灵按住态(物理真按着的不放,组合键还得靠它)。
            ReleaseHeldModifiers();
        }

        _session?.SendKey(true, keysym);
        _downKeys.Add(keysym);
        e.Handled = true;
    }

    /// <summary>这个键当前在远端是按下状态吗(键盘托管的状态机查它决定要不要补发抬起)。</summary>
    internal bool IsKeyForwarded(int keysym) => _downKeys.Contains(keysym);

    /// <summary>
    /// 字符烘进入口(键盘托管状态机回调):VNC 路径把可打印键的最终字符烧进 keysym。
    ///
    /// 【为什么】线路时序是对的,但远端 IME/服务端吞 Shift/CapsLock:
    /// Shift+字母出不来大写、CapsLock 点不亮,而小写是好的。那就让大写和小写
    /// 一样不依赖远端状态:本端按物理 Shift + 自维护 Caps 算出字符直接发。
    /// CapsLock 两边沿全吞,只翻本端状态 —— 发过去也是被吞,还留个远端 Caps 幽灵态。
    /// </summary>
    internal bool TryBakeKey(GrabState s, int vk, int scan, bool extended, bool up)
    {
        if (_session is not VncClient)
            return false;

        if (vk == 0x14) // CapsLock
        {
            if (!up)
                _vncCaps = !_vncCaps;
            return true;
        }

        if (up)
        {
            if (!_bakedDown.Remove(vk, out var baked))
                return false;
            ForwardKey(false, baked);
            SyncShiftWithPhysical(s);
            return true;
        }

        if (!VncCharBake.IsPrintable(KeyInterop.KeyFromVirtualKey(vk)))
            return false;
        // Ctrl/Alt/Win 组合走老路:快捷键与控制字符不能被烘进拆掉。
        if (ModHeld(s, 0xFFE3, 0xFFE4, 0x11, 0x11)
            || ModHeld(s, 0xFFE9, 0xFFEA, 0x12, 0x12)
            || ModHeld(s, 0xFFEB, 0xFFEC, 0x5B, 0x5C))
            return false;

        var shiftHeld = ShiftSideHeld(s) != 0;
        var ch = VncCharBake.ToChar(vk, scan, shift: shiftHeld, caps: _vncCaps);
        if (_kbdTrace)
            AppLog.Write($"bake vk={vk} scan={scan} shift={shiftHeld} caps={_vncCaps} ch={(int)ch}");
        if (ch == 0)
            return false; // 死键/非 ASCII:退回老路径

        // 大小写已在字符里:远端 Shift 放掉、Pending 里的 Shift 取消,
        // 不让远端 IME 吞到单独一个 Shift 事件(吞一个就翻一次中英文,污染后续输入)。
        DropServerShift();
        foreach (var mod in new[] { 0xFFE1, 0xFFE2 })
            if (s.Pending.Remove(mod))
                s.UsedLocal.Add(mod);

        _bakedDown[vk] = ch;
        ForwardKey(true, ch);
        return true;
    }

    /// <summary>把远端 Shift 对齐物理状态:烘进扣下了可打印键的 Shift,
    /// Shift+方向键/Shift+点击的选择还得靠远端 Shift 按着。</summary>
    internal void SyncShiftWithPhysical(GrabState s)
    {
        var held = ShiftSideHeld(s);
        if (held != 0 && !_downKeys.Contains(held))
            ForwardKey(true, held);
        foreach (var mod in new[] { 0xFFE1, 0xFFE2 })
            if (mod != held && _downKeys.Contains(mod))
                ForwardKey(false, mod);
    }

    /// <summary>
    /// Shift 按着没有:先查托管状态机(Pending + 已转发),再查物理异步态。
    /// 钩子吞掉击键后键状态不再更新,GetAsyncKeyState 对被吞的修饰键是瞎的 ——
    /// 只查它的话 Shift+字母会烘成小写(用户主诉的原样复现)。
    /// 返回按住的那边的 keysym(0xFFE1/0xFFE2),没按 0。
    /// </summary>
    private static int ShiftSideHeld(GrabState s)
    {
        if (s.Pending.Contains(0xFFE1) || s.IsForwarded(0xFFE1))
            return 0xFFE1;
        if (s.Pending.Contains(0xFFE2) || s.IsForwarded(0xFFE2))
            return 0xFFE2;
        if (Held(0xA0))
            return 0xFFE1;
        if (Held(0xA1))
            return 0xFFE2;
        return 0;
    }

    /// <summary>Ctrl/Alt/Win 同理:状态机里挂着或物理按着都算按着。</summary>
    private static bool ModHeld(GrabState s, int ks1, int ks2, int vk1, int vk2) =>
        s.Pending.Contains(ks1) || s.IsForwarded(ks1)
        || s.Pending.Contains(ks2) || s.IsForwarded(ks2)
        || Held(vk1) || Held(vk2);

    private void DropServerShift()
    {
        foreach (var mod in new[] { 0xFFE1, 0xFFE2 })
            if (_downKeys.Contains(mod))
                ForwardKey(false, mod);
    }

    /// <summary>钩子失效兜底时清「幽灵修饰键」:远端记着按下、物理却已松开的。
    /// 钩子死前状态机可能挂在半路(修饰键已转发但抬起被吞了)。物理真按着的不放 ——
    /// 兜底模式下修饰键也走 WPF 逐个转发,Ctrl+C 这类组合还得靠它按着。</summary>
    private void ReleaseHeldModifiers()
    {
        foreach (var (mod, vk1, vk2) in new[]
        {
            (0xFFE1, 0xA0, 0xA1), (0xFFE2, 0xA0, 0xA1),
            (0xFFE3, 0xA2, 0xA3), (0xFFE4, 0xA2, 0xA3),
            (0xFFE9, 0xA4, 0xA5), (0xFFEA, 0xA4, 0xA5),
            (0xFFEB, 0x5B, 0x5C), (0xFFEC, 0x5B, 0x5C),
        })
        {
            if (_downKeys.Contains(mod) && !Held(vk1) && !Held(vk2))
                ForwardKey(false, mod);
        }
    }

    private static bool Held(int vk) => (PInvoke.GetAsyncKeyState(vk) & 0x8000) != 0;

    /// <summary>
    /// 键盘托管的转发出口:低层钩子吞掉的击键从这里发给远端。
    /// 钩子回调装在 UI 线程的消息循环上,和 _downKeys 的其它访问同线程,不用加锁。
    /// </summary>
    internal void ForwardKey(bool down, int keysym)
    {
        if (_session is null || !IsAlive)
            return;

        _session.SendKey(down, keysym);
        if (down)
            _downKeys.Add(keysym);
        else
            _downKeys.Remove(keysym);
    }

    private void OnKeyUp(object sender, KeyEventArgs e)
    {
        var keysym = KeyMap.ToKeysym(Normalize(e));
        if (keysym == 0)
            return;

        // 同 OnKeyDown:接管时抬起也归钩子管(含它补的平衡抬起),这里不重复发。
        // 钩子已死则走兜底:直通键留本地,其余补发抬起 —— 钩子死前按下的键
        // 远端还挂着,不补抬起就是一个幽灵按住态。
        if (KeyboardGrab.IsAttached(this))
        {
            if (KeyboardGrab.HookAlive && KeyboardGrab.InScope())
            {
                e.Handled = true;
                return;
            }

            KeyboardGrab.ReviveIfDead();
            if (KeyboardGrab.IsPassthrough(Normalize(e), Keyboard.Modifiers))
                return;

            ReleaseHeldModifiers();
        }

        _session?.SendKey(false, keysym);
        _downKeys.Remove(keysym);
        e.Handled = true;
    }

    /// <summary>
    /// 注入通道的文本上屏:远控软件(SendInput 的 KEYEVENTF_UNICODE)、屏幕键盘、
    /// 语音输入送来的字符在低层钩子里是 VK_PACKET,换不出键位 keysym,只能落成
    /// 本地 WM_CHAR;这里把整串字符交给远端(中文/表情只能走这条路)。
    ///
    /// 【只补钩子放行的那一份】判据和 OnKeyDown 里「这一键已被钩子处理」是同一个式子:
    /// 闸门成立时钩子把这一键放行 = 它没转发过,文本这条路必须补上;
    /// 钩子死了或闸门不成立时击键走 WPF 兜底、已按 keysym 发过,这里再发就是双份。
    /// 物理可打印键根本到不了这里 —— 它们在钩子里就被吞了,不生成 WM_CHAR。
    /// </summary>
    private void OnTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_session is null || !IsAlive || string.IsNullOrEmpty(e.Text))
            return;
        if (!KeyboardGrab.IsAttached(this) || !KeyboardGrab.HookAlive || !KeyboardGrab.InScope())
            return;

        _session.SendText(e.Text);
        e.Handled = true;
    }

    /// <summary>
    /// Alt 组合键(e.Key 报 System)和输入法抢走的键,真实按键藏在 SystemKey/ImeProcessedKey 里。
    /// 不拆出来就会把 Alt+Tab、Alt+F4 整条吞掉 —— 远端感觉「少了个 Alt」。
    /// </summary>
    private static Key Normalize(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey,
        Key.ImeProcessed => e.ImeProcessedKey,
        Key.DeadCharProcessed => e.DeadCharProcessedKey,
        var key => key,
    };

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        // 1:1 平移中:只改偏移不往远端发鼠标,不然远端光标会跟着乱跑。
        if (_panning)
        {
            var p = e.GetPosition(_host);
            _panX += p.X - _panStart.X;
            _panY += p.Y - _panStart.Y;
            _panStart = p;
            UpdateViewTransform();
            UpdateCursorOverlay();
            e.Handled = true;
            return;
        }

        // 服务端不单独发光标位置,远端光标就镜像本端鼠标(和系统自带远程桌面同一套逻辑),
        // 所以没按键时也要记位置 —— 悬停高亮、光标形状都靠它摆。
        if (!TryMapPoint(e.GetPosition(_host), out var x, out var y))
        {
            _localPointer = null;
            UpdateCursorOverlay();
            return;
        }

        _localPointer = (x, y);
        _serverPointer = null;
        UpdateCursorOverlay();

        // 【没按键也要上报】原来只在按下按钮时才发,于是「纯移动」完全不到服务端:
        //   · 远端悬停效果(链接变色、按钮高亮)不出现;
        //   · 远端光标形状不跟着变(悬停到不同控件上本该换形状);
        //   · 服务端不知道光标在哪,光标相关的重绘也就不会来。
        // 这正是「画面看着卡、光标也不跟手」的一部分原因。
        //
        // 【但要合并】WPF 的 MouseMove 是按显示器刷新率来的(120Hz 屏就是 120 次/秒),
        // 每一次都发一条 FastPath 会把带宽和远端的输入处理都打满,
        // 反而更卡。所以按固定间隔合并,只发最新的位置。
        if (_buttons != 0)
        {
            // 按住的时候必须每次都发 —— 拖拽要跟手,不能合并。
            _session?.SendPointer(x, y, _buttons);
            _lastPointerSentAt = DateTime.UtcNow;
            _pendingPointer = null;
            return;
        }

        var now = DateTime.UtcNow;
        if ((now - _lastPointerSentAt).TotalMilliseconds >= PointerSendIntervalMs)
        {
            _session?.SendPointer(x, y, _buttons);
            _lastPointerSentAt = now;
            _pendingPointer = null;
            return;
        }

        // 还没到发送间隔 —— 记下最新位置,到点补发。
        _pendingPointer = (x, y);
        if (!_pointerFlushTimer.IsEnabled)
            _pointerFlushTimer.Start();
    }

    private void Press(MouseButton button)
    {
        _buttons |= Mask(button);
        if (TryMapPoint(Mouse.GetPosition(_host), out var x, out var y))
        {
            _localPointer = (x, y);
            _serverPointer = null;
            UpdateCursorOverlay();
            _session?.SendPointer(x, y, _buttons);

            // 按下/抬起也发过位置,把节流时钟拨到当前 ——
            // 否则紧跟着的一次移动会因为「距上次发送不到 16ms」而被攒住,
            // 按下去的那一下反而没跟上。
            _lastPointerSentAt = DateTime.UtcNow;
            _pendingPointer = null;
        }
    }

    private void Release(MouseButton button)
    {
        _buttons &= ~Mask(button);
        if (TryMapPoint(Mouse.GetPosition(_host), out var x, out var y))
        {
            _localPointer = (x, y);
            _serverPointer = null;
            UpdateCursorOverlay();
            _session?.SendPointer(x, y, _buttons);
            _lastPointerSentAt = DateTime.UtcNow;
            _pendingPointer = null;
        }
    }

    /// <summary>
    /// 把本端认为「还按着」的键和鼠标键全部向远端抬起。
    ///
    /// 只在失去焦点时调 —— 那一刻之后的 KeyUp 我们收不到,不发这一下,
    /// 远端就会卡着一个按住的 Alt/Ctrl/Shift(见 <see cref="_downKeys"/> 的注释)。
    /// </summary>
    private void ReleaseAllInput()
    {
        var session = _session;
        if (session is null)
            return;

        foreach (var keysym in _downKeys)
        {
            try
            {
                session.SendKey(false, keysym);
            }
            catch (Exception ex)
            {
                AppLog.Write($"RDP 失焦抬键失败({keysym:X}): {ex.Message}");
            }
        }

        _downKeys.Clear();

        if (_buttons == 0)
            return;

        var at = _localPointer ?? (0, 0);
        _buttons = 0;
        try
        {
            session.SendPointer(at.X, at.Y, 0);
        }
        catch (Exception ex)
        {
            AppLog.Write($"RDP 失焦抬鼠标键失败: {ex.Message}");
        }
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (!TryMapPoint(e.GetPosition(_host), out var x, out var y))
            return;

        _session?.SendWheel(x, y, _buttons, e.Delta);
        e.Handled = true;
    }

    private static int Mask(MouseButton button) => button switch
    {
        MouseButton.Left => 1,
        MouseButton.Middle => 2,
        MouseButton.Right => 4,
        _ => 0,
    };

    /// <summary>
    /// 宿主画布坐标 → 远端像素坐标。
    ///
    /// 画面按原始像素摆(Stretch.None),再整体缩放 s 倍,所以去掉留白、
    /// 除以缩放比就是远端像素 —— 位图是 96dpi 建的,1 远端像素 = 1 局部单位。
    /// </summary>
    private bool TryMapPoint(Point point, out int x, out int y)
    {
        // 用实际摆上去的两轴缩放比;VNC 整窗适配时横纵轴比例不同。
        if (_appliedScaleX > 0 && _appliedScaleY > 0)
        {
            return RemoteFit.TryToRemoteScaled(_appliedScaleX, _appliedScaleY,
                _appliedOffsetX, _appliedOffsetY,
                _width, _height, point.X, point.Y, out x, out y);
        }

        if (!TryGetScale(out var scaleX, out var scaleY, out var offsetX, out var offsetY))
        {
            x = y = 0;
            return false;
        }

        return RemoteFit.TryToRemoteScaled(scaleX, scaleY, offsetX, offsetY,
            _width, _height, point.X, point.Y, out x, out y);
    }

    /// <summary>远端像素坐标 → 宿主画布坐标,和 <see cref="TryMapPoint"/> 互逆。</summary>
    private bool TryMapPointBack(int x, int y, out Point point)
    {
        double scaleX;
        double scaleY;
        double offsetX;
        double offsetY;
        if (_appliedScaleX > 0 && _appliedScaleY > 0)
        {
            scaleX = _appliedScaleX;
            scaleY = _appliedScaleY;
            offsetX = _appliedOffsetX;
            offsetY = _appliedOffsetY;
        }
        else if (!TryGetScale(out scaleX, out scaleY, out offsetX, out offsetY))
        {
            point = default;
            return false;
        }

        if (!RemoteFit.TryToLocalScaled(scaleX, scaleY, offsetX, offsetY, x, y, out var lx, out var ly))
        {
            point = default;
            return false;
        }

        point = new Point(lx, ly);
        return true;
    }

    /// <summary>
    /// 画面在窗格里的缩放比例和留白(摆放、鼠标、光标共用同一套口径)。
    /// VNC 默认整窗适配,横纵轴各自缩放;RDP 仍等比缩放并居中留白。
    /// </summary>
    private bool TryGetScale(out double scaleX, out double scaleY, out double offsetX, out double offsetY)
    {
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;

        if (_actualPixels)
        {
            if (!RemoteFit.TryComputeActualPixels(_host.ActualWidth, _host.ActualHeight,
                    _width, _height, _panX, _panY,
                    out scaleX, out offsetX, out offsetY, out _, dpi))
            {
                scaleY = 0;
                return false;
            }

            scaleY = scaleX;
            return true;
        }

        if (_session is Vnc.VncClient)
            return RemoteFit.TryComputeStretch(_host.ActualWidth, _host.ActualHeight,
                _width, _height, out scaleX, out scaleY, out offsetX, out offsetY);

        if (!RemoteFit.TryCompute(_host.ActualWidth, _host.ActualHeight,
                _width, _height, out scaleX, out offsetX, out offsetY, dpi))
        {
            scaleY = 0;
            return false;
        }

        scaleY = scaleX;
        return true;
    }

    /// <summary>收到远端光标形状/可见性变化(已在 UI 线程)。</summary>
    private void ApplyPointer(RemotePointerState state)
    {
        _pointer = state;
        UpdateCursorOverlay();
    }

    /// <summary>
    /// 按当前状态摆光标叠加层。三种收口:没形状/被远端隐藏 → 本地箭头照常;
    /// 有形状 → 画形状并让叠加层接管命中(Cursor=None 把本地箭头藏起来)。
    /// </summary>
    private void UpdateCursorOverlay()
    {
        var shape = _pointer?.Shape;
        var pos = _serverPointer ?? _localPointer;

        if (shape is null || _pointer is { Visible: false } || pos is null ||
            !TryMapPointBack(pos.Value.X, pos.Value.Y, out var at))
        {
            _cursorLayer.Visibility = Visibility.Collapsed;
            _cursorLayer.IsHitTestVisible = false;
            return;
        }

        // 缩放口径和画面共用:用**实际摆上去的**那套缩放比,
        // 不按当前窗格尺寸现算 —— 锁定期里画面是老比例,光标必须跟着老比例。
        var scaleX = _appliedScaleX;
        var scaleY = _appliedScaleY;
        if (scaleX <= 0 || scaleY <= 0)
        {
            if (!TryGetScale(out scaleX, out scaleY, out _, out _))
                return;
        }

        _cursorImage.Width = shape.Width * scaleX;
        _cursorImage.Height = shape.Height * scaleY;

        // 【位图只在形状真的变了才重写】原来每次鼠标移动都 WritePixels 一遍:
        // 一帧 32×32 就是 4KB 的拷贝 + 一次 WriteableBitmap 脏标记,
        // 在 UI 线程上高频跑,直接把主线程占满 —— 这是「光标一动就卡」的元凶。
        // 形状不变时位图内容也不变,只挪位置就够了。
        if (_cursorImage.Source is not WriteableBitmap wb ||
            wb.PixelWidth != shape.Width || wb.PixelHeight != shape.Height)
        {
            wb = new WriteableBitmap(shape.Width, shape.Height, 96, 96, PixelFormats.Bgra32, null);
            _cursorImage.Source = wb;
            _cursorShapeDirty = true;
        }

        if (_cursorShapeDirty || !ReferenceEquals(_cursorShape, shape))
        {
            wb.WritePixels(new Int32Rect(0, 0, shape.Width, shape.Height), shape.Bgra, shape.Width * 4, 0);
            _cursorShape = shape;
            _cursorShapeDirty = false;
        }

        Canvas.SetLeft(_cursorImage, at.X - shape.HotspotX * scaleX);
        Canvas.SetTop(_cursorImage, at.Y - shape.HotspotY * scaleY);

        _cursorLayer.Visibility = Visibility.Visible;
        // 只有叠加层真的盖在画面上才接管命中、藏本地箭头;留白区外不挡输入。
        _cursorLayer.IsHitTestVisible = true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        RemoteKeys.Changed -= OnRemoteKeysChanged;
        KeyboardGrab.Detach(this);
        _resizeTimer.Stop();
        _sizeLockTimer.Stop();
        _presentTimer.Stop();
        _firstScreenTimer.Stop();
        _refineTimer.Stop();
        _pointerFlushTimer.Stop();
        _session?.Dispose();
        _session = null;
    }
}
