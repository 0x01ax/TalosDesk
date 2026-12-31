using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using TalosDesk.Agent;
using TalosDesk.Rdp;
using TalosDesk.Theming;
using TalosDesk.Views;
using TalosDesk.Vnc;
using TalosDesk.TalosLink;

namespace TalosDesk.Remote;

/// <summary>
/// 远程图形窗格:一块位图画布 + 输入转发。
///
/// 和 TerminalPane 是兄弟关系:终端窗格收字节吐字符,这里收脏矩形吐像素,
/// 键盘鼠标按远端坐标换算后交给会话。会话自己管连接生死,窗格只管画。
///
/// 【画面怎么上屏】远端的脏矩形先并进后备缓冲(byte[]),按 16ms 合帧后一次性
/// 拷进 WriteableBitmap,缩放交给合成器(RenderTransform ScaleTransform)。
/// 不做 CPU 预缩放:WPF 那版的全幅重采样是「画面一顿一顿」的来源,而这里的
/// 采样由 GPU 按设备像素比挑档位(见 UpdateViewTransform)。
/// </summary>
public sealed class RemotePane : Grid, IAgentRemote, IDisposable
{
    /// <summary>窗格还没量出尺寸时先按这个连,布局定下来再改成真实大小。</summary>
    private const int FallbackWidth = 1280;
    private const int FallbackHeight = 800;

    private const int MinRemoteWidth = 320;
    private const int MinRemoteHeight = 240;

    /// <summary>一轮上屏里最多记这么多块脏矩形,再多就并成一个包围盒。</summary>
    private const int MaxDirtyRects = 24;

    /// <summary>纯色占比到这条线就认定是服务端的占位屏,绝不放行。</summary>
    private const double PlaceholderColorRatio = PlaceholderDetector.PlaceholderRatio;

    /// <summary>合并上屏的节拍。</summary>
    private static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(16);

    private static readonly TimeSpan SizeLockTimeout = TimeSpan.FromSeconds(1.5);

    /// <summary>首屏的「静默期」基础值(见 IsFirstScreenReady 的说明)。</summary>
    private static readonly TimeSpan FirstScreenQuiet = TimeSpan.FromMilliseconds(400);

    /// <summary>首屏等待的兜底上限。</summary>
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan RdpFirstImageTimeout = TimeSpan.FromSeconds(8);

    private static readonly bool _kbdTrace = Environment.GetEnvironmentVariable("TALOS_KBD_TRACE") == "1";

    // ---- 视觉树 ----

    /// <summary>画面宿主。画面按远端原始像素摆在里面,再靠 <see cref="_view"/> 上的
    /// RenderTransform 缩放显示。</summary>
    private readonly Canvas _host = new()
    {
        ClipToBounds = true,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    private readonly Image _view = new()
    {
        IsHitTestVisible = false,
        Stretch = Stretch.Fill,
        RenderTransformOrigin = RelativePoint.TopLeft,
    };

    /// <summary>远端光标叠加层(只 RDP 给形状;原生光标不可用时的回退)。</summary>
    private readonly Canvas _cursorLayer = new() { IsHitTestVisible = false };
    private readonly Image _cursorImage = new() { IsHitTestVisible = false };
    private readonly TranslateTransform _cursorTranslate = new();
    private Cursor? _hiddenCursor;
    private bool _hiddenCursorTried;

    // ---- 原生系统光标 ----
    //
    // 【为什么优先用系统原生光标】叠加层是靠本端 UI/渲染线程重画一个 Image 来“演”光标,
    // 整屏刷新时 UI 线程被上屏挤满,光标就会掉帧、显得粘手。原生光标(HICURSOR)
    // 由 Windows/DWM 直接画和移动,与本端渲染管线解耦。
    private Cursor? _nativeCursor;
    private IDisposable? _nativeCursorBitmap;
    private RemotePointerShape? _nativeCursorShape;
    private double _nativeCursorScaleX;
    private double _nativeCursorScaleY;
    private double _nativeCursorDpi;
    private bool _nativeCursorFailed;
    private string _cursorRenderPath = "";
    private TopLevel? _scalingSource;

    private readonly Border _overlay;
    private readonly TextBox _status;
    private readonly StackPanel _overlayContent;
    private Button? _reconnectButton;

    private readonly Func<int, int, CancellationToken, IRemoteSession> _open;

    /// <summary>当前在建连任务的取消源:重新连接/销毁窗格时取消。</summary>
    private CancellationTokenSource? _connectCts;

    /// <summary>建连世代号:旧的建连线程回来后发现世代对不上就丢弃结果。</summary>
    private int _connectGen;

    // ---- 会话与帧缓冲 ----

    private IRemoteSession? _session;
    private readonly object _gate = new();

    private byte[]? _back;
    private int _backW;
    private int _backH;
    private readonly List<(int L, int T, int R, int B)> _dirty = [];

    private WriteableBitmap? _bitmap;
    private RdpScreenCoverage? _coverage;
    private bool _sawFrame;
    private DateTime _firstFrameSince;
    private bool _rdpAwaitingImage, _rdpFirstImageReady;
    private bool _rdpFirstImageFailed;
    private int _rdpFirstImageRefreshes;
    private DateTime _sessionAttachedAt;
    private bool IsRdp => Protocol == "rdp" || _session is RdpClient;
    private bool _drainScheduled;
    private long _lastPresentTicks;

    private int _talosGeneration;
    private long _talosSequence;
    private bool _talosShown;
    private int _talosDesktopEpoch;
    private int _animationGeneration;
    private bool _animationPending;
    private readonly TalosPresentationClock _talosClock = new(Stopwatch.Frequency);

    private void ResetTalosPresentation()
    {
        ++_animationGeneration; _animationPending = false; _talosClock.Reset();
        _talosShown = false;
        _lastPresentTicks = 0;
    }

    // 仅 RDP 接入,共用协议层账本。时间终点是 CPU 位图提交,不是 GPU/屏幕呈现。
    private RenderPerformance? _renderPerformance;
    private long _batchOldestTicks;
    private long _batchLatestTicks;

    private bool _started;
    private bool _closed;
    private bool _disposed;

    /// <summary>非正常断开后自动重连的最大尝试次数(退避 1s/2s/4s)。</summary>
    private const int MaxAutoReconnect = 3;

    /// <summary>连接稳住这么久才把自动重连计数清零;连上几秒就再断不算恢复,免得无限重连。</summary>
    private static readonly TimeSpan AutoReconnectHealthy = TimeSpan.FromSeconds(20);

    private int _autoReconnectAttempts;

    /// <summary>自动重连的世代号:手动重连、连上、销毁都把它加一,旧定时器回调自行失效。</summary>
    private int _autoReconnectGen;

    private int _width;
    private int _height;

    // ---- 布局 / 缩放 ----

    private double _appliedScaleX;
    private double _appliedScaleY;
    private double _appliedOffsetX;
    private double _appliedOffsetY;
    private bool _actualPixels;
    private bool _awaitingRemoteSize;
    private double _panX;
    private double _panY;
    private bool _panning;
    private Point _panStart;

    // ---- 输入状态 ----

    /// <summary>本端认为在远端仍按着的键。失焦时要逐个抬起来,不然远端一直按着。</summary>
    private readonly HashSet<int> _downKeys = [];

    /// <summary>VNC 烘进过的键:vk → 当初发出去的字符 keysym(抬起按它发)。</summary>
    private readonly Dictionary<int, int> _bakedDown = [];

    /// <summary>本端自维护的 CapsLock 状态(VNC 专用)。</summary>
    private bool _vncCaps;
    private bool _vncCapsDown;

    private int _buttons;
    private (int X, int Y)? _localPointer;
    private (int X, int Y)? _serverPointer;
    private sealed record PointerPositionValue(int X, int Y);
    private sealed class PointerMailbox(IRemoteSession source)
    {
        internal readonly IRemoteSession Source = source;
        internal PointerPositionValue? Pending;
        internal int Posted;
    }
    private PointerMailbox? _pointerMailbox;
    private sealed class CursorMailbox(IRemoteSession source)
    {
        internal readonly IRemoteSession Source = source;
        internal RemoteCursorUpdate? Pending;
        internal int Posted;
        internal long Applied;
    }
    private CursorMailbox? _cursorMailbox;
    private Point? _pointerViewPosition;
    private bool _pointerInside;
    private RemotePointerState? _pointer;
    private RemotePointerShape? _cursorShape;
    private bool _cursorShapeDirty;

    // ---- 计时器 ----

    private readonly DispatcherTimer _resizeTimer;
    private readonly DispatcherTimer _sizeLockTimer;
    private readonly DispatcherTimer _presentTimer;
    private readonly DispatcherTimer _firstScreenTimer;

    /// <summary>标签与状态栏上的标题。</summary>
    public string Title { get; }

    /// <summary>协议种类:rdp / vnc。智能体的会话清单靠它区分。</summary>
    public string Protocol { get; init; } = "remote";

    /// <summary>状态栏里跟在标题后面那一小段,形如 host:port。</summary>
    public string Subtitle { get; }

    public bool IsAlive => !_disposed && _session is { IsAlive: true };
    internal bool CanControl => _session is not TalosClient { Mode: TalosMode.View };

    /// <summary>远端桌面尺寸;还没连上时是 0×0。</summary>
    public (int Width, int Height) ScreenSize => (_width, _height);

    /// <summary>累计上屏次数(诊断用)。</summary>
    public long Presents { get; private set; }

    /// <summary>因为首屏闸门被压住的帧数(诊断用)。</summary>
    public int FramesBlocked => _framesBlocked;
    private int _framesBlocked;

    /// <summary>放行的帧数(诊断用)。</summary>
    public int FramesPassed => _framesPassed;
    private int _framesPassed;

    /// <summary>
    /// 最近一次断开时服务端 Set Error Info 给的 ERRINFO 错误码(RDP);不是服务端告知的断开为 null。
    /// 遮罩与状态条据此显示真实原因,自动重连也据此避开「被别处登录挤下线」。
    /// </summary>
    public uint? CloseErrorInfo { get; private set; }

    /// <summary>「实际像素」(1:1)开关当前是否打开。</summary>
    public bool ActualPixels => _actualPixels;

    /// <summary>会话断开,参数是退出码。</summary>
    public event Action<RemotePane, int>? Closed;

    /// <summary>画面尺寸变了,状态栏据此刷新。</summary>
    public event Action<RemotePane>? GridChanged;

    /// <summary>会话挂接等连接状态变化（早于首帧）,状态栏据此刷新生死状态。</summary>
    public event Action<RemotePane>? StatusChanged;

    /// <summary>用户点进这个窗格。</summary>
    public event Action<RemotePane>? Activated;

    /// <summary>远端复制了文本,内容已经取回来;上层据此写进本机剪贴板(只有 RDP 会走到这)。</summary>
    public event Action<RemotePane, string>? ClipboardFromRemote;

    /// <summary>远端复制了文件,内容已取回到本机临时目录;上层据此写成本机剪贴板的文件列表。</summary>
    public event Action<RemotePane, IReadOnlyList<string>>? ClipboardFilesFromRemote;

    /// <summary>远端复制了位图(CF_DIB 原始字节);上层据此写进本机剪贴板。</summary>
    public event Action<RemotePane, byte[]>? ClipboardImageFromRemote;

    /// <summary>远端复制了 HTML 片段;上层据此写进本机剪贴板。</summary>
    public event Action<RemotePane, string>? ClipboardHtmlFromRemote;

    /// <summary>远端文件取回进度:(已完成条数, 总条数, 当前条目名)。</summary>
    public event Action<RemotePane, int, int, string>? ClipboardFetchProgress;

    /// <summary>
    /// 断开的会话重新连上了。上层据此把「已断开」的标记撤掉 ——
    /// 不然画面回来了,状态栏还挂着「已断开」,自己打自己的脸。
    /// </summary>
    public event Action<RemotePane>? Restored;

    /// <summary>「实际像素」缩放开关被切换(工具栏或窗格菜单),上层据此同步勾选状态。</summary>
    public event Action<RemotePane>? ScaleModeChanged;

    /// <param name="open">建会话,参数是想要的桌面尺寸。失败自己抛,窗格把错误画在中间。</param>
    public RemotePane(string title, string subtitle, Func<int, int, IRemoteSession> open)
        : this(title, subtitle, (width, height, _) => open(width, height))
    {
    }

    /// <param name="open">建会话,参数是想要的桌面尺寸与取消令牌(窗格销毁/重连时取消)。失败自己抛,窗格把错误画在中间。</param>
    public RemotePane(string title, string subtitle, Func<int, int, CancellationToken, IRemoteSession> open)
    {
        Title = title;
        Subtitle = subtitle;
        _open = open;

        Background = ThemeLookup.Brush("BgInsetBrush");
        Focusable = true;
        ClipToBounds = true;

        // 状态/报错落在遮罩上:断开原因要能拖选复制,不靠截图转述。
        _status = ViewText.Plain(Loc.T("正在连接…"), 12, "TextDimBrush");
        _status.HorizontalAlignment = HorizontalAlignment.Center;
        _status.TextAlignment = TextAlignment.Center;
        _status.MaxWidth = 640;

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
            Padding = new Thickness(22, 16, 22, 16),
            CornerRadius = new CornerRadius(12),
            Background = ThemeLookup.Brush("BgElevBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            Child = _overlayContent,
        };

        _host.Children.Add(_view);
        _cursorImage.RenderTransformOrigin = RelativePoint.TopLeft;
        _cursorImage.RenderTransform = _cursorTranslate;
        _cursorLayer.Children.Add(_cursorImage);
        Children.Add(_host);
        Children.Add(_cursorLayer);
        Children.Add(_overlay);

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

            _awaitingRemoteSize = false;
            UpdateViewTransform();
            UpdateCursorOverlay();
        };

        // 上屏节流用的计时器。空闲时它是停的,只有真有脏区才走。
        _presentTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = FrameInterval };
        _presentTimer.Tick += (_, _) =>
        {
            // 每次排程只上屏一次,包括无脏区和异常分支;新帧到达后再按剩余间隔排程。
            _presentTimer.Stop();
            Present();
        };

        // 首屏的守望者:周期性地问一句「画面静止了吗」。
        // 服务端铺完纯色块就停手的话,就没有「下一帧」来触发检查了。
        _firstScreenTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(75) };
        _firstScreenTimer.Tick += (_, _) => TickFirstScreen();

        // 宿主画布尺寸变了要重摆画面:画面是在连接之后才到的,
        // 那时宿主可能早就量好了,窗格的 SizeChanged 不会再触发。
        _host.SizeChanged += (_, _) =>
        {
            UpdateViewTransform();
            UpdateCursorOverlay();
        };

        AttachedToVisualTree += (_, _) =>
        {
            ObserveScaling(TopLevel.GetTopLevel(this));
            EnsureStarted();
        };
        DetachedFromVisualTree += (_, _) => ObserveScaling(null);
        SizeChanged += (_, _) => OnSizeChanged();

        // 兜底:窗格没进可视树(刚建好就被切走)时到空闲期再连。
        Dispatcher.UIThread.Post(EnsureStarted, DispatcherPriority.Background);

        GotFocus += (_, _) =>
        {
            if (!IsFocused)
                return;

            // 烘进的 Caps 初值:接管那一刻本机的 Caps 状态。用户所见即所得,
            // 远端 Caps 亮不亮不再影响打出什么字符。
            // 非 Windows 没有 GetAsyncKeyState(也没有低层钩子),Caps 初值置否。
            _vncCaps = OperatingSystem.IsWindows() && (GetAsyncKeyState(0x14) & 1) != 0;
            _bakedDown.Clear();
            Activated?.Invoke(this);
            // 激活回调里可能重建了布局、把焦点清掉:已经没有焦点了就别再挂键盘托管。
            // 会话已断开也不挂:没有会话可转发键盘,挂上只会把本地击键吞掉,
            // 等重连成功由 AttachSession 在焦点仍在窗格上时补挂。
            if (!ShouldGrabKeyboard(IsFocused, IsAlive && CanControl))
                return;
            KeyboardGrab.Attach(this);
        };

        // 焦点一离开就把按住的键/钮全放开,不然远端会一直以为 Alt 还按着。
        LostFocus += (_, _) =>
        {
            if (IsFocused)
                return;

            KeyboardGrab.Detach(this);
            ReleaseAllInput();
        };

        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;
        TextInput += OnTextInput;
        PointerPressed += OnPointerPressed;
        PointerReleased += OnPointerReleased;
        PointerMoved += OnPointerMoved;
        PointerEntered += (_, e) =>
        {
            _pointerInside = true; _pointerViewPosition = e.GetPosition(_host);
            if (TryMapPoint(_pointerViewPosition.Value, out var x, out var y)) _localPointer = (x, y);
            UpdateCursorOverlay();
        };
        PointerWheelChanged += OnPointerWheelChanged;

        // 独立光标离开窗格时保留远端位置，切回观看无需等远端再次移动。
        PointerExited += (_, _) =>
        {
            _pointerInside = false; _pointerViewPosition = null;
            _localPointer = null;
            if (_session?.HasIndependentCursor != true) _serverPointer = null;
            UpdateCursorOverlay();
        };
    }

    // ---- 生命周期 ----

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
    /// 【连接要放到后台线程】RDP 握手(协商、TLS、CredSSP)实测要 2 秒多。
    /// 放在 UI 线程上,整个界面就卡住:遮罩画不出来、窗口拖不动、计时器不转;
    /// 解除阻塞的瞬间积压的帧一起爆出来,画面像「炸开」一样。
    /// </summary>
    private void Start(int width, int height)
    {
        // 上一次还在连的任务先取消(重连/重试用新令牌),旧线程尽快退出。
        _connectCts?.Cancel();
        _connectCts?.Dispose();
        var cts = new CancellationTokenSource();
        _connectCts = cts;
        var token = cts.Token;
        var gen = ++_connectGen;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            IRemoteSession? session = null;
            Exception? failure = null;

            for (var attempt = 1; ; attempt++)
            {
                if (token.IsCancellationRequested)
                    break;

                try
                {
                    session = _open(width, height, token);
                    break;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (attempt <= 2 && IsTransient(ex) && !token.IsCancellationRequested)
                {
                    // 服务端「没顾上」的偶发毛病,断开重连基本就好。
                    AppLog.Write($"打开远程会话 {Title} 偶发失败(第 {attempt} 次,自动重试):{ex.Message}");
                    var retry = attempt + 1;
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (!_disposed && !_closed && gen == _connectGen)
                            _status.Text = Loc.T($"连接被服务端打断,正在重试(第 {retry} 次)…");
                    });
                    if (token.WaitHandle.WaitOne(700))
                        break;
                }
                catch (Exception ex)
                {
                    failure = ex;
                    break;
                }
            }

            // 会话对象是后台线程建的,后面所有操作都得回 UI 线程做。
            Dispatcher.UIThread.Post(() => AttachSession(session, failure, gen));
        });
    }

    /// <summary>把建好的会话接到窗格上,或者把失败原因显示出来。</summary>
    private void AttachSession(IRemoteSession? session, Exception? failure, int gen)
    {
        if (gen != _connectGen || _disposed || _closed)
        {
            session?.Dispose();
            return;
        }

        if (session is null)
        {
            // 被取消(窗格销毁或又发起了新连接):不画错误、不排重连。
            if (failure is null)
                return;

            var ex = failure;
            AppLog.Write($"打开远程会话 {Title} 失败: {ex}");
            // 连不上也得让人看见,还得给人一个再试一次的机会。
            ShowDisconnectOverlay(-1);
            _status.Text = Loc.T("连接失败: ") + ex.Message;
            ScheduleAutoReconnect(-1);
            return;
        }

        ResetCursorPresentation();
        lock (_gate)
        {
            _session = session;
            _sessionAttachedAt = DateTime.UtcNow;
            if (IsRdp) BeginRdpImageWait();
        }
        _renderPerformance = (session as RdpClient)?.Performance;

        // 旧会话迟到的帧/断开回调不能动到新会话:每个回调都认准自己属于哪一次会话。
        _session.Frame += frame => OnFrame(session, frame);
        _session.Status += text => Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_session, session)) return;
            // 桌面未就绪时遮罩显示的是桌面状态（恢复中/失败原因），连接类状态不能把它盖掉。
            if (session is TalosClient { DesktopStatus.State: not TalosDesktopState.Ready } && _overlay.IsVisible) return;
            _status.Text = text;
        });
        _session.Closed += code => Dispatcher.UIThread.Post(() => OnSessionClosed(session, code));
        _session.Pointer += state => Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_session, session))
                ApplyPointer(state);
        }, DispatcherPriority.Input);
        var mailbox = new PointerMailbox(session);
        _pointerMailbox = mailbox;
        _session.PointerPosition += (x, y) => QueueServerPointer(mailbox, x, y);
        var cursorMailbox = new CursorMailbox(session);
        _cursorMailbox = cursorMailbox;
        session.CursorUpdate += update => QueueCursor(cursorMailbox, update);
        if (session is TalosClient talos)
        {
            _talosDesktopEpoch = talos.DesktopStatus.Epoch;
            talos.ModeChanged += _ => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_session, session)) UpdateCursorOverlay();
            }, DispatcherPriority.Input);
            talos.DesktopStatusChanged += status => Dispatcher.UIThread.Post(() => OnTalosDesktopStatus(session, status), DispatcherPriority.Input);
        }
        _session.ClipboardFromRemote += text => Dispatcher.UIThread.Post(() => ClipboardFromRemote?.Invoke(this, text));
        _session.ClipboardFilesFromRemote += files => Dispatcher.UIThread.Post(() => ClipboardFilesFromRemote?.Invoke(this, files));
        _session.ClipboardImageFromRemote += dib => Dispatcher.UIThread.Post(() => ClipboardImageFromRemote?.Invoke(this, dib));
        _session.ClipboardHtmlFromRemote += html => Dispatcher.UIThread.Post(() => ClipboardHtmlFromRemote?.Invoke(this, html));
        _session.ClipboardFetchProgress += (done, total, name) =>
            Dispatcher.UIThread.Post(() => ClipboardFetchProgress?.Invoke(this, done, total, name));

        // 连上了:取消 pending 的自动重连。次数不在这里清零 —— 连上几秒又被踢下来
        // 说明重连没稳住,清零会让 1s/2s/4s 的上限失效,和无上限重连一样。
        _autoReconnectGen++;

        // 【首帧早到被丢,画面就永远停在「正在连接…」】VNC 的读线程在 Connect 返回前
        // 就起来了,首个 FramebufferUpdate 可能在本方法挂上 Frame 订阅之前到达(那时
        // Frame 还是 null,直接被扔掉)。之后服务端只在画面变化时推增量,登录屏这种
        // 静止画面再也不会回帧,_sawFrame 永远为假,遮罩永远不收。事件挂好后主动要
        // 一次全量刷新,把这个竞态兜住。
        if (!session.IsAlive)
        {
            // 会话在挂事件之前就已经断了:Closed 事件同样错过,直接走断开流程。
            OnSessionClosed(session, -1);
            return;
        }

        // 稳住一段时间才算真的恢复:此时才把自动重连计数清零。
        var settled = session;
        DispatcherTimer.RunOnce(() =>
        {
            if (!_disposed && ReferenceEquals(_session, settled) && settled.IsAlive && _sawFrame && !_rdpAwaitingImage)
                _autoReconnectAttempts = 0;
        }, AutoReconnectHealthy);

        RequestSessionRefresh(session);
        // 初始画面即跟随窗格画幅：让远端显示器比例贴近窗格，等比缩放后铺满，不必等用户先拖动窗口。
        if (session is TalosClient) RequestResize();

        // 挂接完成但首帧未上屏时：会话其实已活着，立刻通知状态栏撤掉「已断开」，遮罩改为等待画面/桌面状态而非一直「正在连接…」。
        if (_overlay.IsVisible)
        {
            if (session is TalosClient { DesktopStatus.State: not TalosDesktopState.Ready } pendingTalos)
                ShowDesktopStatusOverlay(pendingTalos.DesktopStatus.State);
            else
            {
                _status.Text = Loc.T("已连接，等待远端画面…");
                _status.Foreground = ThemeLookup.Brush("TextDimBrush");
            }
        }
        StatusChanged?.Invoke(this);

        // 断开时 OnSessionClosed 已经释放过键盘托管:重连成功后焦点还在窗格上就补挂回来,
        // 不然用户得再点一下窗格,键盘才重新交给远程。
        if (ShouldGrabKeyboard(IsFocused, IsAlive && CanControl))
            KeyboardGrab.Attach(this);
    }

    /// <summary>
    /// 会话断了。把画面重新盖上,并写清楚为什么断、能不能重连 ——
    /// 不然画面上留着断前那一帧,用户看着像「卡住了」。
    /// </summary>
    private void OnSessionClosed(IRemoteSession session, int code)
    {
        if (_disposed || !ReferenceEquals(_session, session))
            return;

        // 趁会话还没清掉,把服务端 Set Error Info 给的原因记下来(遮罩文案、自动重连判断都要用)。
        var closeError = session.CloseErrorInfo;
        var closeReason = (session as TalosClient)?.CloseReason;
        CloseErrorInfo = closeError;
        KeyboardGrab.Detach(this);
        ReleaseAllInput();

        lock (_gate) { _session = null; _closed = true; _drainScheduled = false; }
        ResetCursorPresentation();

        try
        {
            session.Dispose();
        }
        catch
        {
            // 旧会话关不掉没什么可做的,反正已经断了。
        }

        CloseRenderPerformance(session);

        // 会话没了就立刻放开键盘托管:断开的窗格不再有键可转发,继续挂着会把本地击键吞掉。
        KeyboardGrab.Detach(this);

        // 断开后别再有排队中的上屏把遮罩收掉 —— 用户看到的应该是明确的断开提示。
        _presentTimer.Stop();
        _firstScreenTimer.Stop();
        ResetTalosPresentation();
        lock (_gate)
        {
            _drainScheduled = false;
        }

        ShowDisconnectOverlay(code, closeError, closeReason);
        Closed?.Invoke(this, code);
        ScheduleAutoReconnect(code, closeError);
    }

    /// <summary>
    /// 这次断开要不要排队自动重连。正常退出(退出码 0)不连,免得主动注销又被弹回来;
    /// 服务端发来 Set Error Info 主动断开(被别处登录挤下线、用户注销、空闲超时、关机等)
    /// 也不连 —— 服务端已经明确终止了这次连接,本端立刻重连会把对方顶掉或原地打转,
    /// 远端还会卡在登录过渡界面,只留手动重连按钮。
    /// </summary>
    internal static bool ShouldAutoReconnect(int code, uint? closeError) =>
        code != 0 && closeError is null;

    /// <summary>
    /// 窗格此刻要不要把本地键盘交给托管:焦点在窗格上、且会话还活着。
    /// 断开的窗格没有会话可转发键盘,挂上托管后钩子会吞键却不转发,本地击键就丢了。
    /// </summary>
    internal static bool ShouldGrabKeyboard(bool isFocused, bool isAlive) =>
        isFocused && isAlive;

    /// <summary>
    /// 非正常断开(退出码非 0 且不是服务端 Set Error Info)后按 1s/2s/4s 退避自动重连;
    /// 手动重连、连上并稳住、销毁都会取消它。正常退出(退出码 0)不自动连，免得用户主动注销又被弹回来。
    /// </summary>
    private void ScheduleAutoReconnect(int code, uint? closeError = null)
    {
        if (_disposed || Protocol == "taloslink" || !ShouldAutoReconnect(code, closeError) || _autoReconnectAttempts >= MaxAutoReconnect)
            return;

        var gen = ++_autoReconnectGen;
        var delay = TimeSpan.FromSeconds(1 << _autoReconnectAttempts);
        DispatcherTimer.RunOnce(() =>
        {
            if (_disposed || gen != _autoReconnectGen || _session is not null)
                return;

            _autoReconnectAttempts++;
            _status.Text = Loc.T($"连接中断,正在自动重连({_autoReconnectAttempts}/{MaxAutoReconnect})…");
            ReconnectCore();
        }, delay);
    }

    /// <summary>盖上遮罩层,写明断开原因,并给一个重连入口。</summary>
    private void ShowDisconnectOverlay(int code, uint? closeError = null, string? reason = null)
    {
        _status.Text = string.IsNullOrEmpty(reason) ? DisconnectMessage(code, closeError) : Loc.T(reason);
        _status.Foreground = ThemeLookup.Brush("DangerBrush");

        // 重连按钮每次重建:上一次那个已经跟着旧会话一起没意义了。
        if (_reconnectButton is not null)
            _overlayContent.Children.Remove(_reconnectButton);

        var button = new Button
        {
            Classes = { "primary" },
            Content = Loc.T("重新连接"),
            Margin = new Thickness(0, 14, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            Height = 30,
            Padding = new Thickness(16, 0, 16, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        button.Click += (_, _) => Reconnect();
        _reconnectButton = button;
        _overlayContent.Children.Add(button);

        _overlay.IsVisible = true;
    }

    private void HideOverlay()
    {
        _overlay.IsVisible = false;
        if (_reconnectButton is not null)
        {
            _overlayContent.Children.Remove(_reconnectButton);
            _reconnectButton = null;
        }
    }

    /// <summary>把断开原因翻译成一句人话(画面遮罩上用,完整一句)。</summary>
    private static string DisconnectMessage(int code, uint? closeError = null) => closeError is uint e
        ? Loc.T($"与远程主机的连接已断开:{RdpErrorInfo.Describe(e)}")
        : code switch
        {
            0 => Loc.T("远程主机已正常关闭会话"),
            -1 => Loc.T("远程会话被中断"),
            _ => Loc.T($"与远程主机的连接已断开(退出码 {code})"),
        };

    /// <summary>把断开原因翻译成一句人话(提示条正文用,短一点)。</summary>
    public static string DescribeDisconnect(int code, uint? closeError = null) => closeError switch
    {
        uint e => Loc.T(RdpErrorInfo.Describe(e)),
        _ => code switch
        {
            0 => Loc.T("远程主机已正常关闭会话"),
            -1 => Loc.T("远程会话被中断"),
            _ => Loc.T($"退出码 {code}"),
        },
    };

    /// <summary>
    /// 重新连一次。断开不等于会话没了 —— 用户常常就是想接着用。
    /// 重连成功就把遮罩层收起来,回到正常画面。
    /// </summary>
    public void Reconnect()
    {
        if (_disposed)
            return;

        // 手动重连:取消 pending 的自动重连,次数重新计。
        _autoReconnectAttempts = 0;
        _autoReconnectGen++;
        ReconnectCore();
    }

    private void ReconnectCore()
    {
        // 会话还在(例如连着的时候按了重连快捷键):先把旧会话按规程断干净,
        // 不能直接建第二条 —— 同账户两条连接会互相顶,旧连接还一直占着。
        var previous = _session;
        KeyboardGrab.Detach(this);
        ReleaseAllInput();
        lock (_gate) _session = null;
        if (previous is not null)
        {
            try
            {
                previous.Dispose();
            }
            catch
            {
                // 旧会话关不掉不影响新连接。
            }
        }

        CloseRenderPerformance(previous);

        // 正在重连的时候别让人连点。
        if (_reconnectButton is not null)
            _reconnectButton.IsEnabled = false;

        _status.Foreground = ThemeLookup.Brush("TextDimBrush");
        _status.Text = Loc.T("正在重新连接…");
        _overlay.IsVisible = true;

        _closed = false;
        _sawFrame = false;
        CloseErrorInfo = null;
        _presentTimer.Stop();
        ResetTalosPresentation();

        // 首屏覆盖图也要重置:新会话的画面得重新攒齐才能整屏呈现,
        // 不然会拿旧会话的覆盖进度直接放行,首屏只出半张。
        lock (_gate)
        {
            _coverage = null;
            _rdpAwaitingImage = _rdpFirstImageReady = false;
            _rdpFirstImageFailed = false;
            _rdpFirstImageRefreshes = 0;
            _drainScheduled = false;
            _back = null; _dirty.Clear(); _talosGeneration = 0; _talosSequence = 0;
        }
        ResetCursorPresentation();

        _firstScreenTimer.Stop();

        var (width, height) = MeasureTarget();
        Start(width, height);
    }

    /// <summary>
    /// 判断是不是「偶发、重试有意义」的错误。典型症状:刚建好的 TLS 连接上服务端回了
    /// 密钥流对不上的记录,或握手途中被提前掐断 —— 多是服务端 TermService 忙,
    /// 重连一次就好。密码错不算,不白重试。
    /// </summary>
    private static bool IsTransient(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (e is System.ComponentModel.Win32Exception w &&
                (w.HResult == unchecked((int)0x80090304) || w.HResult == unchecked((int)0x80090328) ||
                 w.HResult == unchecked((int)0x80090330)))
                return true;

            if (e is RdpException r && r.Message.Contains("提前关闭"))
                return true;
        }

        return false;
    }

    /// <summary>
    /// 窗格该向远端要多大一块桌面。框架的尺寸是 DIP,乘上渲染缩放才是真实像素;
    /// 对齐成偶数是免得服务端自己向下取整、回的尺寸和请求的对不上。
    /// </summary>
    private (int Width, int Height) MeasureTarget()
    {
        if (Bounds.Width < 1 || Bounds.Height < 1)
            return (FallbackWidth, FallbackHeight);

        var dpi = RenderScaling;
        var width = (int)Math.Round(Bounds.Width * dpi);
        var height = (int)Math.Round(Bounds.Height * dpi);

        return (Math.Max(MinRemoteWidth, width & ~1), Math.Max(MinRemoteHeight, height & ~1));
    }

    /// <summary>当前渲染缩放(物理像素 / DIP)。</summary>
    private double RenderScaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

    private void ObserveScaling(TopLevel? source)
    {
        if (ReferenceEquals(_scalingSource, source)) return;
        if (_scalingSource is not null) _scalingSource.ScalingChanged -= OnRenderScalingChanged;
        _scalingSource = source;
        if (source is not null)
        {
            source.ScalingChanged += OnRenderScalingChanged;
            OnRenderScalingChanged(source, EventArgs.Empty);
        }
    }

    private void OnRenderScalingChanged(object? sender, EventArgs e)
    {
        if (_disposed) return;
        ReleaseNativeCursor(); _nativeCursorFailed = false;
        UpdateViewTransform(); UpdateCursorOverlay();
    }

    private void OnSizeChanged()
    {
        if (_session is null || _disposed)
            return;

        // 最小化会量到 0,不能拿它去改远端分辨率。
        if (Bounds.Width < 1 || Bounds.Height < 1)
            return;

        // 【★ VNC 不进「等远端确认新尺寸」的锁】VNC 服务端不一定支持改分辨率,
        // 上锁就会死等 1.5 秒兜底,这期间画面按旧比例摆在新窗格里 =「缩放不对」。
        if (_session is VncClient or TalosClient)
        {
            _awaitingRemoteSize = false;
            _sizeLockTimer.Stop();
            UpdateViewTransform();
            UpdateCursorOverlay();
            _resizeTimer.Stop();
            _resizeTimer.Start();
            return;
        }

        // 尺寸变了,远端还没跟上:这段时间里锁住缩放比,等远端确认新尺寸再换。
        _awaitingRemoteSize = true;
        UpdateCursorOverlay();

        _sizeLockTimer.Stop();
        _sizeLockTimer.Start();

        _resizeTimer.Stop();
        _resizeTimer.Start();
    }

    private void RequestResize()
    {
        // 尚未布局(或最小化)时 Bounds 为 0,不发兜底尺寸让远端多切一次分辨率;量出真实尺寸后由 OnSizeChanged 补发。
        if (Bounds.Width < 1 || Bounds.Height < 1)
            return;

        var (width, height) = MeasureTarget();
        _session?.Resize(width, height);
    }

    /// <summary>键盘焦点交给本窗格。切标签时走这里。</summary>
    public void FocusTerminal() => Focus();

    /// <summary>按当前尺寸重新要一帧全量,窗口从最小化回来时用。</summary>
    public void Refresh() => _session?.RequestFullUpdate();

    // ---- 画面 ----

    private void CloseRenderPerformance(IRemoteSession? session)
    {
        (session as RdpClient)?.ReportPerformance(force: true);
        _renderPerformance = null;
        lock (_gate)
            _batchOldestTicks = _batchLatestTicks = 0;
    }

    private void OnFrame(IRemoteSession source, RemoteFrame frame)
    {
        if (_disposed || _closed || !ReferenceEquals(_session, source))
            return;

        var performance = _renderPerformance;
        var receivedAt = performance?.Start() ?? 0;
        long waitTicks = 0, copyTicks = 0, copiedBytes = 0;
        try
        {
            OnFrameCore(source, frame, performance, receivedAt, out waitTicks, out copyTicks, out copiedBytes);
        }
        finally
        {
            // 账本不占画面锁;即使首屏闸门提前返回,复制样本也不丢。
            performance?.Record(RenderStage.ReceiveLock, waitTicks);
            performance?.Record(RenderStage.BackCopy, copyTicks, copiedBytes);
        }
    }

    private void OnFrameCore(IRemoteSession source, RemoteFrame frame, RenderPerformance? performance,
        long receivedAt, out long waitTicks, out long copyTicks, out long copiedBytes)
    {
        waitTicks = copyTicks = copiedBytes = 0;
        bool needPresent;

        lock (_gate)
        {
            if (_disposed || _closed || !ReferenceEquals(_session, source))
                return;
            if (performance is { Enabled: true })
                waitTicks = Stopwatch.GetTimestamp() - receivedAt;
            // 尺寸变了(或首帧):重建后备缓冲并整屏标脏,保证重画一遍。
            var hadBack = _back is not null;
            var rebuilt = !hadBack || _backW != frame.ScreenWidth || _backH != frame.ScreenHeight;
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
            // 屏幕上就是一片片 64 对齐的黑块。帧里带着整幅缓冲时直接整屏抄一遍最省事。
            var copyStarted = performance?.Start() ?? 0;
            var copiedWhole = rebuilt && BlitWhole(frame);
            if (copiedWhole)
                copiedBytes = (long)_backW * _backH * 4;
            else
                copiedBytes = Blit(frame);
            if (performance is { Enabled: true })
            {
                copyTicks = Stopwatch.GetTimestamp() - copyStarted;
                if (rebuilt)
                    _batchOldestTicks = _batchLatestTicks = 0;
                if (copiedBytes > 0)
                {
                    if (_batchOldestTicks == 0)
                        _batchOldestTicks = receivedAt;
                    _batchLatestTicks = receivedAt;
                }
            }

            // 首屏覆盖图只服务于首屏闸门:放行之后就不必再每帧维护 405 个格子+计时,
            // 也不需要每帧取 Stopwatch —— 那都是白做在上屏热路径上的开销。
            if (_session is TalosClient) _sawFrame = true;
            var rdpCopyValid = copiedWhole || (frame.Width > 0 && frame.Height > 0 &&
                copiedBytes == (long)frame.Width * frame.Height * 4);
            if (IsRdp && (rebuilt || _rdpAwaitingImage || frame.Resized || !frame.CompleteImage || !rdpCopyValid))
            {
                if (!_rdpAwaitingImage || (hadBack && rebuilt)) BeginRdpImageWait();
                // 完整 Source 数组可以包含尚未解码的黑洞，必须使用协议层的初始化确认。
                _rdpFirstImageReady = frame.CompleteImage && rdpCopyValid;
                if (!_rdpFirstImageReady)
                {
                    _framesBlocked++;
                    return;
                }
                _framesPassed++;
            }
            else if (!_sawFrame)
            {
                var tick = Stopwatch.GetTimestamp();
                var quietTicks = (long)(FirstScreenQuiet.TotalSeconds * Stopwatch.Frequency);

                if (_coverage is null)
                {
                    _coverage = new RdpScreenCoverage(frame.ScreenWidth, frame.ScreenHeight);
                    _firstFrameSince = DateTime.UtcNow;

                    // 首帧到了,开始计时:万一后面服务端不再发贴片,
                    // 到点也会把已收到的部分上屏,不会一直黑着。
                    Dispatcher.UIThread.Post(StartFirstScreenWatch, DispatcherPriority.Render);
                }
                else if (_coverage.Width != frame.ScreenWidth || _coverage.Height != frame.ScreenHeight)
                {
                    // 分辨率变了 —— 服务端会重发一整屏。
                    //
                    // 【必须把 _sawFrame 打回 false】,不然闸门就失效了:
                    // _sawFrame 为 true 时闸门整段被跳过,服务端每发一块贴片就立刻上屏一次,
                    // 画面又变成一块一块往上爬。覆盖图也要重置,旧尺寸的进度不算数。
                    _coverage.Reset(frame.ScreenWidth, frame.ScreenHeight);
                    _sawFrame = false;
                    _firstFrameSince = DateTime.UtcNow;

                    Dispatcher.UIThread.Post(StartFirstScreenWatch, DispatcherPriority.Render);
                }

                _coverage.Mark(frame.X, frame.Y,
                    frame.X + frame.Width - 1, frame.Y + frame.Height - 1, tick);

                // 首屏还没画完就先不上屏 —— 等画面静止了再整块呈现,和系统自带远程桌面一个样子。
                // 注意 IsQuiet 要拿**当前时刻**去比,不是拿这一帧的到达时刻。
                var now = Stopwatch.GetTimestamp();
                var need = _coverage.AdaptiveQuietTicks(quietTicks);
                var expired = DateTime.UtcNow - _firstFrameSince >= FirstFrameTimeout;

                // 【硬闸门】画面还是一整片纯色 → 服务端的占位屏,绝不能放出去。
                var dominant = DominantColorRatio();

                if (!IsFirstScreenReady(_coverage, now, need, dominant) && !expired)
                {
                    _framesBlocked++;
                    return;
                }

                _framesPassed++;
                Dispatcher.UIThread.Post(_firstScreenTimer.Stop, DispatcherPriority.Render);
            }

            if (source is TalosClient talos)
            { _talosGeneration = talos.StreamGeneration; _talosSequence = talos.FrameSequence; }
            // 一轮爆发里(服务端一块一块发)只排一次上屏,后面的贴片直接并进后备缓冲。
            needPresent = !_drainScheduled;
            if (needPresent)
                _drainScheduled = true;
        }

        if (!needPresent)
            return;

        Dispatcher.UIThread.Post(() => SchedulePresent("frame"), DispatcherPriority.Render);
    }

    /// <summary>
    /// 首屏就绪的判据,任何一条成立就放:
    ///   1. 内容就位 —— 几何覆盖满了,且绝大多数格子被画过两遍以上(服务端先铺纯色
    ///      占位、再盖真内容),同时画面不是一整片纯色。这条不看时间,是主力判据。
    ///   2. 画面静止 —— 所有格子在静默期内没被碰过(用户没动鼠标时的常见情形)。
    ///   3. 超时兜底 —— 交给调用方处理。
    /// </summary>
    private static bool IsFirstScreenReady(RdpScreenCoverage coverage, long tick, long quietTicks, double dominant)
    {
        // 纯色屏 = 服务端的占位屏,永远不能放。
        if (dominant >= PlaceholderColorRatio)
            return false;

        if (coverage.IsQuiet(tick, quietTicks))
            return true;

        // 「大多数」取八成:服务端铺完占位后会整屏盖真内容,覆盖到满屏时
        // 绝大多数格子都已经有了第二遍。留两成余量容忍边角上只有一块占位色。
        return coverage.Complete
            && coverage.RedrawnBlocks * 5 >= coverage.TotalBlocks * 4;
    }

    /// <summary>后备缓冲的主色占比(纯色屏判据)。调用方在 _gate 内持有锁。</summary>
    private double DominantColorRatio() =>
        _back is { } back && _backW > 0 && _backH > 0
            ? PlaceholderDetector.DominantColorRatio(back, _backW, _backH)
            : 1;

    /// <summary>起停首屏守望者(UI 线程)。</summary>
    private void StartFirstScreenWatch()
    {
        _firstScreenTimer.Stop();
        if (_disposed || _closed) return;
        if (IsRdp && (!_rdpAwaitingImage || _rdpFirstImageFailed)) return;
        _firstScreenTimer.Start();
    }

    /// <summary>守望者每一拍:画面静止了就放行,太久没静止就强制放行。</summary>
    private void TickFirstScreen()
    {
        if (IsRdp)
        {
            TickRdpFirstScreen();
            return;
        }
        if (_sawFrame || _disposed || _closed)
        {
            _firstScreenTimer.Stop();
            return;
        }

        var quietTicks = (long)(FirstScreenQuiet.TotalSeconds * Stopwatch.Frequency);
        var tick = Stopwatch.GetTimestamp();
        var expired = DateTime.UtcNow - _firstFrameSince >= FirstFrameTimeout;

        bool ready;
        int covered, total, touched;
        long newest, need;
        double dominant;

        lock (_gate)
        {
            covered = _coverage?.CoveredBlocks ?? 0;
            total = _coverage?.TotalBlocks ?? 0;
            need = _coverage?.AdaptiveQuietTicks(quietTicks) ?? quietTicks;
            touched = _coverage?.CountTouchedSince(tick - need) ?? 0;
            newest = _coverage?.NewestTouchTicks ?? 0;
            dominant = DominantColorRatio();
            ready = _coverage is not null && (IsFirstScreenReady(_coverage, tick, need, dominant) || expired);

            if (!ready)
                return;

            // 【关键】不要在这里停守望者:排上屏那一步可能被 _drainScheduled 挡掉,
            // 守望者一停就没人再上屏,遮罩永远不收。先排,排完再停。
            _drainScheduled = true;
        }

        AppLog.Write($"远程首屏就绪: 覆盖 {covered}/{total}  静默期内被碰 {touched}  " +
            Loc.T($"最新一块距今 {(tick - newest) * 1000.0 / Stopwatch.Frequency:F0} ms  ") +
            Loc.T($"静默期 {need * 1000.0 / Stopwatch.Frequency:F0} ms  ") +
            Loc.T($"主色占比 {dominant * 100:F1}%  超时={expired}"));

        SchedulePresent("watcher");
        _firstScreenTimer.Stop();
    }

    private void TickRdpFirstScreen()
    {
        IRemoteSession? refresh = null;
        var failed = false;
        lock (_gate)
        {
            if (_disposed || _closed || !_rdpAwaitingImage)
            {
                _firstScreenTimer.Stop();
                return;
            }
            if (_rdpFirstImageReady)
            {
                _drainScheduled = true;
            }
            else
            {
                // 超时只请求修复，不能把缺像素或占位屏强行上屏。最多两次，不形成刷新风暴。
                var age = (DateTime.UtcNow - _firstFrameSince).TotalMilliseconds;
                if (age >= RdpFirstImageTimeout.TotalMilliseconds)
                {
                    failed = !_rdpFirstImageFailed;
                    _rdpFirstImageFailed = true;
                    _firstScreenTimer.Stop();
                }
                else if (_rdpFirstImageRefreshes < 2 && age >= 500 + _rdpFirstImageRefreshes * 1000)
                {
                    _rdpFirstImageRefreshes++;
                    refresh = _session;
                }
            }
        }
        if (failed)
            ShowDisconnectOverlay(-1, reason: "尚未收到完整桌面画面，请重新连接；有效画面到达后将自动恢复。");
        if (refresh is not null) RequestSessionRefresh(refresh);
        if (_rdpFirstImageReady) SchedulePresent("complete-first-image");
    }

    // 调用方持有 _gate；首次连接、重激活和分辨率变化共用同一等待状态。
    private void BeginRdpImageWait()
    {
        _rdpAwaitingImage = true;
        _rdpFirstImageReady = _rdpFirstImageFailed = false;
        _rdpFirstImageRefreshes = 0;
        _firstFrameSince = DateTime.UtcNow;
        Dispatcher.UIThread.Post(StartFirstScreenWatch, DispatcherPriority.Render);
    }

    private void RequestSessionRefresh(IRemoteSession source)
    {
        var generation = _connectGen;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || _closed || generation != _connectGen || !ReferenceEquals(_session, source)) return;
            try { source.RequestFullUpdate(); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            { AppLog.Write($"远程刷新请求未完成 ({ex.GetType().Name})"); }
        });
    }

    /// <summary>
    /// 排一次上屏,并保证两次上屏之间至少隔 <see cref="FrameInterval"/>。
    ///
    /// 节流的用意:服务端把整屏拆成几百块贴片一口气发过来时,每块都上屏一次
    /// 会把 UI 线程打爆,画面变成一块块往上爬,鼠标也被挤得没反应。
    /// 按到达节拍判(而不是对齐固定网格):间隔够了就**立刻**上屏,不够才排计时器。
    /// </summary>
    private void SchedulePresent(string source)
    {
        _ = source;
        if (_disposed || _closed) return;
        _presentTimer.Stop();
        if (_session is TalosClient talos && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            if (_animationPending) return;
            var generation = _animationGeneration;
            _animationPending = true;
            try
            {
                topLevel.RequestAnimationFrame(_ =>
                {
                    if (generation != _animationGeneration) return;
                    _animationPending = false;
                    if (_disposed || _closed || !ReferenceEquals(_session, talos)) return;
                    talos.RenderCallback();
                    if (_talosClock.TryPresent(Stopwatch.GetTimestamp())) Present();
                    else SchedulePresent("talos-rate-limit");
                });
                return;
            }
            catch (InvalidOperationException) { _animationPending = false; }
        }

        var now = Stopwatch.GetTimestamp();
        var intervalTicks = (long)((_session is TalosClient ? 1d / 240 : FrameInterval.TotalSeconds) * Stopwatch.Frequency);
        var due = _lastPresentTicks + intervalTicks;
        if (due < now)
            due = now;

        var delay = due - now;

        // 【亚毫秒的等待必须直接上屏,不能交给 DispatcherTimer】
        // Avalonia 的 DispatcherTimer 用 (long)interval.TotalMilliseconds 截断算到期时刻:
        // 间隔落在 (0,1)ms 时截成 0,DueTime = Now 永远到期;FireTick 之后 Restart 又立刻
        // AddTimer,于是在 ExecuteJobsCore→PromoteTimers→Present 里原地自激,UI 线程
        // 100% 满转卡死(1.1.69 的 VNC「点一下画面就卡死」实测 _presentTimer 塞了 0.7704ms)。
        if (PresentImmediately(delay, Stopwatch.Frequency))
        {
            Present();
            return;
        }

        _presentTimer.Interval = TimeSpan.FromMilliseconds(delay * 1000.0 / Stopwatch.Frequency);
        _presentTimer.Start();
    }

    /// <summary>
    /// 这一拍该不该立刻上屏。已是(或不足 1 毫秒)就立刻做:
    /// 剩下交给计时器的间隔必须凑够整 1ms,不然会踩上面说的截断自激。
    /// </summary>
    internal static bool PresentImmediately(long delayTicks, long frequency) =>
        delayTicks <= 0 || delayTicks * 1000.0 / frequency < 1.0;

    /// <summary>
    /// 把后备缓冲的脏区上屏。外壳只干一件事:PresentCore 无论抛什么,
    /// _drainScheduled 都必须复位 —— 卡在 true 就再也不排上屏,画面就此冻结。
    /// </summary>
    private void Present()
    {
        try
        {
            if (_session is TalosClient talos) PresentTalos(talos);
            else PresentCore();
        }
        catch (Exception ex)
        {
            string state;
            lock (_gate)
            {
                var sample = string.Join(";", _dirty.Take(8).Select(d => $"({d.L},{d.T})-({d.R},{d.B})"));
                state = Loc.T($"画布={_bitmap?.PixelSize.Width}x{_bitmap?.PixelSize.Height} 后备={_backW}x{_backH} ") +
                    Loc.T($"脏盒={_dirty.Count}[{sample}]");
            }

            AppLog.Write($"上屏异常(已兜底,下一帧重试): {ex.Message} | {state} | {ex.StackTrace}");
            // TalosLink 已在 finally 中安排唯一重试；不能再次清掉它的排程标记。
            if (_session is not TalosClient)
                lock (_gate) _drainScheduled = false;
        }
    }

    private void PresentTalos(TalosClient client)
    {
        if (_disposed || _closed || !ReferenceEquals(_session, client)) return;
        var started = Stopwatch.GetTimestamp();
        int width, height, generation; long sequence; bool rebuilt;
        try
        {
            lock (_gate)
            {
                if (_back is null || _dirty.Count == 0) { _drainScheduled = false; return; }
                width = _backW; height = _backH; generation = _talosGeneration; sequence = _talosSequence;
                rebuilt = _bitmap is null || _bitmap.PixelSize != new PixelSize(width, height);
                if (rebuilt)
                {
                    _bitmap?.Dispose();
                    _bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
                    _view.Source = _bitmap;
                }
                if (_view.Width != width || _view.Height != height) { _view.Width = width; _view.Height = height; }
                _width = width; _height = height;
                // 直接在锁内从后备缓冲拷入位图，省掉 4K 每帧 33MB 的全屏快照拷贝与分配。
                using (var fb = _bitmap!.Lock())
                {
                    if (rebuilt) CopyRect(_back, width, height, 0, 0, width - 1, height - 1, fb);
                    else foreach (var (l, t, r, b) in _dirty) CopyRect(_back, width, height, l, t, r, b, fb);
                }
                _dirty.Clear();
            }
            _lastPresentTicks = Stopwatch.GetTimestamp(); Presents++;
            client.FrameSubmitted(generation, sequence, started);
            _view.InvalidateVisual();
            if (rebuilt) { GridChanged?.Invoke(this); UpdateViewTransform(); }
            if (!_talosShown)
            {
                _talosShown = true;
                // v6 在桌面未就绪（恢复中/失败原因）时保持遮罩，等服务端确认新桌面帧已解码后由状态回调收起。
                if (client.DesktopStatus.State == TalosDesktopState.Ready) HideOverlay();
                Restored?.Invoke(this);
            }
        }
        catch
        {
            lock (_gate) { _dirty.Clear(); _dirty.Add((0, 0, _backW - 1, _backH - 1)); }
            throw;
        }
        finally
        {
            bool again;
            lock (_gate) { again = _dirty.Count > 0 && !_disposed && !_closed; _drainScheduled = again; }
            if (again) Dispatcher.UIThread.Post(() => SchedulePresent("talos-pending"), DispatcherPriority.Render);
        }
    }

    private struct PresentTiming
    {
        internal bool Locked, Copied;
        internal long Wait, BitmapWait, Copy, Bytes, Oldest, Latest;
    }

    private void PresentCore()
    {
        var performance = _renderPerformance;
        var timing = new PresentTiming();
        try
        {
            PresentMeasured(performance, ref timing);
        }
        finally
        {
            if (performance is { Enabled: true })
            {
                if (timing.Locked)
                    performance.Record(RenderStage.PresentLock, timing.Wait);
                if (timing.Copied)
                {
                    performance.Record(RenderStage.BitmapLock, timing.BitmapWait);
                    performance.Record(RenderStage.BitmapCopy, timing.Copy, timing.Bytes);
                    if (timing.Oldest > 0)
                    {
                        performance.Record(RenderStage.BatchOldest, timing.Oldest);
                        performance.Record(RenderStage.BatchLatest, timing.Latest);
                    }
                }
            }
        }
    }

    private void PresentMeasured(RenderPerformance? performance, ref PresentTiming timing)
    {
        if (_disposed || _closed)
            return;

        var rebuilt = false;
        var presented = false;
        var firstImagePresented = false;
        var waitStarted = performance?.Start() ?? 0;
        lock (_gate)
        {
            if (performance is { Enabled: true })
            {
                timing.Wait = Stopwatch.GetTimestamp() - waitStarted;
                timing.Locked = true;
            }
            try
            {
                if (_back is not { } back)
                    return;
                if (IsRdp && _rdpAwaitingImage && !_rdpFirstImageReady)
                    return;

                var bw = _backW;
                var bh = _backH;

                // 会话刚改过尺寸:先按新尺寸重建画布,再上屏。
                if (_bitmap is null || _bitmap.PixelSize.Width != bw || _bitmap.PixelSize.Height != bh)
                {
                    _width = bw;
                    _height = bh;

                    _bitmap?.Dispose();
                    _bitmap = new WriteableBitmap(new PixelSize(bw, bh), new Vector(96, 96),
                        PixelFormat.Bgra8888, AlphaFormat.Opaque);
                    _view.Source = _bitmap;
                    _view.Width = bw;
                    _view.Height = bh;

                    // 旧坐标系的脏盒一律作废:远端刚换了分辨率,攒的还是旧尺寸的矩形。
                    _dirty.Clear();
                    _dirty.Add((0, 0, bw - 1, bh - 1));
                    rebuilt = true;
                }

                if (_dirty.Count == 0)
                    return;

                var bitmapStarted = performance?.Start() ?? 0;
                long copyStarted = 0;
                using (var fb = _bitmap!.Lock())
                {
                    if (performance is { Enabled: true })
                    {
                        copyStarted = Stopwatch.GetTimestamp();
                        timing.BitmapWait = copyStarted - bitmapStarted;
                    }
                    foreach (var (l, t, r, b) in _dirty)
                        timing.Bytes += CopyRect(back, bw, bh, l, t, r, b, fb);
                }

                _dirty.Clear();
                _lastPresentTicks = Stopwatch.GetTimestamp();
                if (performance is { Enabled: true })
                {
                    // 包含位图解锁提交,不包含 InvalidateVisual 后的 GPU/屏幕延迟。
                    timing.Copy = _lastPresentTicks - copyStarted;
                    timing.Copied = true;
                    if (_batchOldestTicks > 0)
                    {
                        timing.Oldest = _lastPresentTicks - _batchOldestTicks;
                        timing.Latest = _lastPresentTicks - _batchLatestTicks;
                    }
                }
                _batchOldestTicks = _batchLatestTicks = 0;
                Presents++;
                presented = true;
                firstImagePresented = IsRdp && _rdpAwaitingImage;
                _rdpAwaitingImage = false;
                _rdpFirstImageFailed = false;
            }
            finally
            {
                _drainScheduled = false;
            }
        }

        // 像素是直接写进 WriteableBitmap 的,Image 不会因为位图变化自动重绘 ——
        // 不主动失效的话,局部脏区可能停在旧画面上直到下次别的布局刷新。
        if (presented)
        {
            _view.InvalidateVisual();
        }
        if (firstImagePresented)
        {
            _firstScreenTimer.Stop();
            if (_sawFrame) HideOverlay();
            if (DateTime.UtcNow - _sessionAttachedAt >= AutoReconnectHealthy)
                _autoReconnectAttempts = 0;
        }

        if (rebuilt)
        {
            // 远端确认了新分辨率 —— 解锁缩放比,这一次性换到新的比例上。
            _awaitingRemoteSize = false;
            _sizeLockTimer.Stop();
            GridChanged?.Invoke(this);
            UpdateViewTransform();
            UpdateCursorOverlay();
        }

        // 首屏真的贴上来了:撤遮罩,顺手告诉上层「连上了」。
        if (!_sawFrame)
        {
            _sawFrame = true;
            HideOverlay();
            Restored?.Invoke(this);
        }
    }

    /// <summary>把后备缓冲的一块矩形拷进位图。</summary>
    private static long CopyRect(byte[] back, int bw, int bh,
        int left, int top, int right, int bottom, ILockedFramebuffer fb)
    {
        var x0 = Math.Max(0, left);
        var y0 = Math.Max(0, top);
        var x1 = Math.Min(bw - 1, right);
        var y1 = Math.Min(bh - 1, bottom);
        if (x1 < x0 || y1 < y0)
            return 0;

        var rowBytes = (x1 - x0 + 1) * 4;

        // 整宽而且后备/位图行距一致时,多行在两边都是连续内存 —— 一次 Marshal.Copy
        // 搞定整块,不用逐行调 930 次(全屏/右键刷新时每帧都走这里)。
        if (x0 == 0 && x1 == bw - 1 && fb.RowBytes == bw * 4)
        {
            var rows = y1 - y0 + 1;
            Marshal.Copy(back, y0 * bw * 4, fb.Address + (y0 * fb.RowBytes), rows * bw * 4);
            return (long)rows * bw * 4;
        }

        for (var y = y0; y <= y1; y++)
            Marshal.Copy(back, (y * bw + x0) * 4, fb.Address + (y * fb.RowBytes) + (x0 * 4), rowBytes);
        return (long)(y1 - y0 + 1) * rowBytes;
    }

    /// <summary>把一帧并进后备缓冲,撑大脏包围盒。只在 _gate 内调用。</summary>
    private long Blit(RemoteFrame frame)
    {
        if (_back is not { } back)
            return 0;

        // 像素可能来自会话的整幅帧缓冲(RDP 直接递引用,零拷贝),也可能是脏块本身(VNC)。
        // 两者只差行跨距和首像素下标,取值口径收在 RemoteFrame 里。
        var source = frame.PixelSource;
        if (source.Length == 0)
            return 0;

        var x0 = Math.Max(0, frame.X);
        var y0 = Math.Max(0, frame.Y);
        var x1 = Math.Min(_backW, frame.X + frame.Width);
        var y1 = Math.Min(_backH, frame.Y + frame.Height);
        if (x1 <= x0 || y1 <= y0)
            return 0;

        long copiedBytes = 0;
        var rowBytes = (x1 - x0) * 4;
        var srcStride = frame.PixelStride;
        var srcBase = frame.PixelOffset;

        // 整宽且两边行距一致时,多行在两边都是连续的 —— 单次 BlockCopy 搞定整块,
        // 避免全屏刷新时逐行 930 次调用。
        if (x0 == 0 && x1 == _backW && frame.X == 0 && srcStride == rowBytes)
        {
            var srcStart = srcBase + ((y0 - frame.Y) * srcStride);
            var len = (y1 - y0) * rowBytes;
            if (srcStart >= 0 && srcStart + len <= source.Length)
            {
                Buffer.BlockCopy(source, srcStart, back, y0 * _backW * 4, len);
                copiedBytes = len;
            }
            else
            {
                // 边界外就不整块拷了,退回逐行(逐行有截断保护)。
                for (var y = y0; y < y1; y++)
                {
                    var srcRow = srcStart + ((y - y0) * srcStride);
                    if (srcRow < 0 || srcRow + rowBytes > source.Length)
                        break;
                    Buffer.BlockCopy(source, srcRow, back, y * _backW * 4, rowBytes);
                    copiedBytes += rowBytes;
                }
            }

            AddDirty(x0, y0, x1 - 1, y1 - 1);
            return copiedBytes;
        }

        for (var y = y0; y < y1; y++)
        {
            var srcRow = srcBase + ((y - frame.Y) * srcStride) + ((x0 - frame.X) * 4);
            if (srcRow + rowBytes > source.Length)
                break; // 帧数据被截断:画到这儿为止,别越界。

            Buffer.BlockCopy(source, srcRow, back, (y * _backW + x0) * 4, rowBytes);
            copiedBytes += rowBytes;
        }

        AddDirty(x0, y0, x1 - 1, y1 - 1);
        return copiedBytes;
    }

    /// <summary>
    /// 记一块脏矩形。块数到顶就并成一个包围盒 —— 宁可多拷几块空地,
    /// 也不能让「几千块逐块贴」把一帧的上屏开销顶上去。只在 _gate 内调用。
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
    /// 只在刚重建后备缓冲时用 —— 那时它是全零的,而服务端下一帧可能只送
    /// 变化的那几块,只贴脏矩形会留下大片黑块。返回 false 表示这帧没带整幅数据。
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

    // ---- 摆放与缩放 ----

    /// <summary>
    /// 把画面的缩放比、留白、采样档位落实下去。
    ///
    /// 画面位图按远端原始像素建(1 像素 = 1 局部单位),整体缩放交给合成器;
    /// 采样档位按设备像素比挑:1:1 用 None(位精确、零重采样),放大用 LowQuality
    /// (窄滤镜,笔画锐),缩小用 HighQuality(正确平均、不锯齿)。
    /// </summary>
    private void UpdateViewTransform()
    {
        if (_width <= 0 || _height <= 0)
            return;

        if (!TryGetScale(out var scaleX, out var scaleY, out var offsetX, out var offsetY))
            return;

        _appliedScaleX = scaleX;
        _appliedScaleY = scaleY;
        _appliedOffsetX = offsetX;
        _appliedOffsetY = offsetY;

        if (_view.RenderTransform is ScaleTransform st)
        {
            st.ScaleX = scaleX;
            st.ScaleY = scaleY;
        }
        else
        {
            _view.RenderTransform = new ScaleTransform(scaleX, scaleY);
        }

        Canvas.SetLeft(_view, offsetX);
        Canvas.SetTop(_view, offsetY);

        var dpi = RenderScaling;
        var devX = scaleX * dpi;
        var devY = scaleY * dpi;
        // TalosLink 不改远端分辨率，窗口放大时 LowQuality(近邻)会让文字发毛出锯齿，放大也用高质量插值。
        var mode = Math.Abs(devX - 1) < 0.005 && Math.Abs(devY - 1) < 0.005
            ? BitmapInterpolationMode.None
            : IsTalosLink
                ? BitmapInterpolationMode.HighQuality
                : devX > 1 || devY > 1
                    ? BitmapInterpolationMode.LowQuality
                    : BitmapInterpolationMode.HighQuality;

        RenderOptions.SetBitmapInterpolationMode(_view, mode);
    }

    /// <summary>TalosLink 不改远端分辨率,等比缩放居中留白(不拉伸变形),不进 1:1 平移模式。</summary>
    private bool IsTalosLink => Protocol == "taloslink" || _session is TalosClient;

    /// <summary>1:1 下画面是否比窗格大(大了才需要平移)。</summary>
    private bool HasOverflow()
    {
        if (IsTalosLink || !_actualPixels || _width <= 0)
            return false;

        return RemoteFit.TryComputeActualPixels(_host.Bounds.Width, _host.Bounds.Height,
            _width, _height, _panX, _panY,
            out _, out _, out _, out var overflow, RenderScaling) && overflow;
    }

    /// <summary>切适应/1:1。切回时平移归零,画面重新居中。</summary>
    public void SetActualPixels(bool on)
    {
        if (IsTalosLink || _actualPixels == on)
            return;

        _actualPixels = on;
        _panX = 0;
        _panY = 0;

        UpdateViewTransform();
        UpdateCursorOverlay();
        ScaleModeChanged?.Invoke(this);
    }

    /// <summary>
    /// 画面在窗格里的缩放比例和留白(摆放、鼠标、光标共用同一套口径)。
    /// VNC 默认整窗适配,横纵轴各自缩放;RDP 与 TalosLink 等比缩放并居中留白。
    /// </summary>
    private bool TryGetScale(out double scaleX, out double scaleY, out double offsetX, out double offsetY)
    {
        var dpi = RenderScaling;
        var hostW = _host.Bounds.Width;
        var hostH = _host.Bounds.Height;

        if (IsTalosLink)
        {
            if (!RemoteFit.TryCompute(hostW, hostH, _width, _height, out var linkScale, out offsetX, out offsetY, dpi))
            {
                scaleX = scaleY = 0;
                return false;
            }
            scaleX = scaleY = linkScale;
            return true;
        }

        if (_actualPixels)
        {
            if (!RemoteFit.TryComputeActualPixels(hostW, hostH, _width, _height, _panX, _panY,
                    out var scale, out offsetX, out offsetY, out _, dpi))
            {
                scaleX = scaleY = 0;
                return false;
            }

            scaleX = scaleY = scale;
            return true;
        }

        if (_session is VncClient)
            return RemoteFit.TryComputeStretch(hostW, hostH, _width, _height,
                out scaleX, out scaleY, out offsetX, out offsetY);

        if (!RemoteFit.TryCompute(hostW, hostH, _width, _height, out var uniform, out offsetX, out offsetY, dpi))
        {
            scaleX = scaleY = 0;
            return false;
        }

        scaleX = scaleY = uniform;
        return true;
    }

    // ---- 输入 ----

    private bool _textFromForwardedKey;

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        var keysym = KeyMap.ToKeysym(e);
        _textFromForwardedKey = false;
        if (keysym == 0 || !IsAlive || !CanControl)
            return;

        // Windows 钩子返回 1 后不会生成框架事件。事件确实到这里就必须兜底,
        // 最近一次心跳不能证明当前这一个键已经处理。X11 抓取路径保留去重闸门。
        if (OperatingSystem.IsLinux() && KeyboardGrab.IsAttached(this)
            && KeyboardGrab.HookAlive && KeyboardGrab.InScope())
        {
            _textFromForwardedKey = true;
            e.Handled = true;
            return;
        }

        if (KeyboardGrab.IsAttached(this))
            KeyboardGrab.ReviveIfDead();
        if (!KeyboardGrab.ForwardFrameworkKey(this, keysym, up: false))
            ForwardKey(true, keysym);
        _textFromForwardedKey = true;
        e.Handled = true;
    }

    private void OnKeyUp(object? sender, KeyEventArgs e)
    {
        var keysym = KeyMap.ToKeysym(e);
        if (keysym == 0 || !IsAlive || !CanControl)
            return;
        if (OperatingSystem.IsLinux() && KeyboardGrab.IsAttached(this)
            && KeyboardGrab.HookAlive && KeyboardGrab.InScope())
        {
            e.Handled = true;
            return;
        }

        if (KeyboardGrab.IsAttached(this))
            KeyboardGrab.ReviveIfDead();
        if (!KeyboardGrab.ForwardFrameworkKey(this, keysym, up: true))
            ForwardKey(false, keysym);
        e.Handled = true;
    }

    /// <summary>Unicode 注入/IME 文本不依赖钩子心跳;已走键位的文本不重复发送。</summary>
    private void OnTextInput(object? sender, TextInputEventArgs e)
    {
        var alreadyForwarded = _textFromForwardedKey;
        _textFromForwardedKey = false;
        if (_session is null || !IsAlive || !CanControl || string.IsNullOrEmpty(e.Text))
            return;
        if (!alreadyForwarded)
            _session.SendText(e.Text);
        e.Handled = true;
    }

    internal bool DelayKeyboardModifiers => _session is VncClient;

    /// <summary>这个键当前在远端是按下状态吗(键盘托管的状态机查它决定要不要补发抬起)。</summary>
    internal bool IsKeyForwarded(int keysym) => _downKeys.Contains(keysym);

    /// <summary>
    /// 字符烘进入口(键盘托管状态机回调):VNC 路径把可打印键的最终字符烧进 keysym。
    ///
    /// 【为什么】线路时序是对的,但远端 IME/服务端吞 Shift/CapsLock:Shift+字母出不来大写、
    /// CapsLock 点不亮,而小写是好的。那就让大写和小写一样不依赖远端状态:
    /// 本端按物理 Shift + 自维护 Caps 算出字符直接发。CapsLock 两边沿全吞,只翻本端状态。
    /// </summary>
    internal bool TryBakeKey(GrabState s, int vk, int scan, bool extended, bool up)
    {
        _ = extended;

        if (_session is not VncClient)
            return false;

        if (vk == 0x14) // CapsLock
        {
            if (!up && !_vncCapsDown)
                _vncCaps = !_vncCaps;
            _vncCapsDown = !up;
            return true;
        }

        if (up)
        {
            if (!_bakedDown.Remove(vk, out var baked))
                return false;
            ForwardKey(false, baked);
            return true; // 字符抬起不补 Shift,只在下一次方向键或鼠标组合时同步。
        }

        if (_bakedDown.TryGetValue(vk, out var repeated))
        {
            ForwardKey(true, repeated); // 长按期间修饰键变化不能改变待抬起的字符身份。
            return true;
        }

        if (!VncCharBake.IsPrintable(vk))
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
        // 不让远端 IME 吞到单独一个 Shift 事件(吞一个就翻一次中英文)。
        foreach (var mod in new[] { 0xFFE1, 0xFFE2 })
            if (s.Pending.Remove(mod) || s.IsForwarded(mod))
                s.UsedLocal.Add(mod);
        DropServerShift();

        _bakedDown[vk] = ch;
        ForwardKey(true, ch);
        return true;
    }

    /// <summary>把远端 Shift 对齐物理状态:烘进扣下了可打印键的 Shift,
    /// Shift+方向键/Shift+点击的选择还得靠远端 Shift 按着。</summary>
    internal void SyncShiftWithPhysical(GrabState s)
    {
        if (_session is VncClient)
            KeyboardGrab.SyncShift(s, mod => Held(mod == 0xFFE1 ? 0xA0 : 0xA1));
    }

    /// <summary>
    /// Shift 按着没有:先查托管状态机(Pending + 已转发),再查物理异步态。
    /// 钩子吞掉击键后键状态不再更新,GetAsyncKeyState 对被吞的修饰键是瞎的 ——
    /// 只查它的话 Shift+字母会烘成小写。返回按住的那边的 keysym,没按 0。
    /// </summary>
    private static int ShiftSideHeld(GrabState s)
    {
        if (s.Pending.Contains(0xFFE1) || s.UsedLocal.Contains(0xFFE1) || s.IsForwarded(0xFFE1))
            return 0xFFE1;
        if (s.Pending.Contains(0xFFE2) || s.UsedLocal.Contains(0xFFE2) || s.IsForwarded(0xFFE2))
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

    private static bool Held(int vk) =>
        OperatingSystem.IsWindows()
            ? (GetAsyncKeyState(vk) & 0x8000) != 0
            : OperatingSystem.IsLinux() && KeyboardGrab.IsPhysicalKeyDown(vk);

    /// <summary>
    /// 键盘托管的转发出口:低层钩子吞掉的击键从这里发给远端。
    /// 钩子回调装在 UI 线程的消息循环上,和 _downKeys 的其它访问同线程,不用加锁。
    /// </summary>
    internal void ForwardKey(bool down, int keysym)
    {
        if (_session is null || !IsAlive || keysym == 0)
            return;
        if (!down && !_downKeys.Contains(keysym))
            return; // 孤立抬起不能污染新会话。
        if (down && keysym is (0xFFE1 or 0xFFE2 or 0xFFE3 or 0xFFE4 or 0xFFE9 or 0xFFEA or 0xFFEB or 0xFFEC)
            && _downKeys.Contains(keysym))
            return; // 普通键的重复 down 仍然保留。

        _session.SendKey(down, keysym);
        if (down)
            _downKeys.Add(keysym);
        else
            _downKeys.Remove(keysym);
    }

    private void OnPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        Focus();

        var point = e.GetCurrentPoint(this);
        var kind = point.Properties.PointerUpdateKind;

        // Shift+右键 = 远程桌面菜单(和系统自带远程桌面一致)。普通右键要原样发给远端,
        // 所以只拦 Shift 组合,吃掉事件不让它转成远端点击。
        if (kind == PointerUpdateKind.RightButtonPressed
            && (e.KeyModifiers | KeyboardGrab.HeldModifiers).HasFlag(KeyModifiers.Shift))
        {
            ShowRemoteMenu();
            e.Handled = true;
            return;
        }

        // 中键拖拽 = 1:1 模式下的平移手势。中键点击本来就不转发给远端,
        // 拿它做平移不抢任何现有输入;适应模式下中键依旧什么都不做。
        if (kind == PointerUpdateKind.MiddleButtonPressed)
        {
            if (!HasOverflow())
                return;

            _panning = true;
            _panStart = e.GetPosition(_host);
            e.Pointer.Capture(this);
            return;
        }

        var mask = Mask(kind);
        if (mask == 0)
            return;

        Press(mask, e.GetPosition(_host));
    }

    private void OnPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;

        if (kind == PointerUpdateKind.MiddleButtonReleased)
        {
            if (!_panning)
                return;

            _panning = false;
            e.Pointer.Capture(null);
            return;
        }

        var mask = Mask(kind);
        if (mask == 0)
            return;

        Release(mask, e.GetPosition(_host));
    }

    private void OnPointerMoved(object? sender, PointerEventArgs e)
    {
        _pointerInside = true; _pointerViewPosition = e.GetPosition(_host);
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

        TrackLocalPointer(x, y);

        // 【没按键也要上报】只在按下时才发的话,远端悬停效果不出现、光标形状不跟着变。
        // 合并交给 RdpClient 的输入线程(FIFO 队列里连续的无按键移动只留最新位置),
        // 这里直接入队 —— UI 线程不再等节流计时器,也不会同步写网络阻住自己。
        KeyboardGrab.PreparePointer(this);
        _session?.SendPointer(x, y, _buttons);
    }

    private void Press(int mask, Point at)
    {
        _buttons |= mask;
        if (!TryMapPoint(at, out var x, out var y))
            return;

        TrackLocalPointer(x, y);
        KeyboardGrab.PreparePointer(this);
        _session?.SendPointer(x, y, _buttons);
    }

    private void Release(int mask, Point at)
    {
        _buttons &= ~mask;
        if (!TryMapPoint(at, out var x, out var y))
            return;

        TrackLocalPointer(x, y);
        KeyboardGrab.PreparePointer(this);
        _session?.SendPointer(x, y, _buttons);
    }

    private void TrackLocalPointer(int x, int y)
    {
        _localPointer = (x, y);
        // 独立流保留远端位置用于切回观看/鼠标离开，控制模式的呈现仍优先本地位置。
        if (_session?.HasIndependentCursor != true) _serverPointer = null;
        UpdateCursorOverlay();
    }

    /// <summary>失焦、断线、重连和销毁统一释放;网络不可用也必须清空本地账本。</summary>
    internal void ReleaseAllInput()
    {
        var session = _session;
        var keys = _downKeys.ToArray();
        var buttons = _buttons;
        var at = _localPointer ?? (0, 0);
        ClearInputTracking();
        if (session is null)
            return;

        foreach (var keysym in keys)
        {
            try
            {
                session.SendKey(false, keysym);
            }
            catch (Exception ex)
            {
                AppLog.Write($"远程释放抬键失败({keysym:X}): {ex.Message}");
            }
        }
        if (buttons == 0)
            return;
        try
        {
            session.SendPointer(at.X, at.Y, 0);
        }
        catch (Exception ex)
        {
            AppLog.Write($"远程释放抬鼠标键失败: {ex.Message}");
        }
    }

    /// <summary>只清本端按键/鼠标账本，不向会话补发抬键（桌面世代切换时对端已整体释放）。</summary>
    private void ClearInputTracking()
    {
        _downKeys.Clear();
        _bakedDown.Clear();
        _buttons = 0;
        _panning = false;
        _vncCapsDown = false;
        _textFromForwardedKey = false;
    }

    private void OnPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (!TryMapPoint(e.GetPosition(_host), out var x, out var y))
            return;

        // 框架的滚轮一格约 1.0,协议口径是 120/格。
        // 横向优先用 X 分量(触控板/横向滚轮);按住 Shift 时竖向也转成横向(Windows 惯例)。
        var dx = e.Delta.X;
        var dy = e.Delta.Y;
        if (dx == 0 && ((e.KeyModifiers | KeyboardGrab.HeldModifiers) & KeyModifiers.Shift) != 0)
        {
            dx = dy;
            dy = 0;
        }

        var vertical = (int)Math.Round(dy * 120);
        var horizontal = (int)Math.Round(dx * 120);
        if (vertical == 0 && horizontal == 0)
            return;

        KeyboardGrab.PreparePointer(this);
        if (vertical != 0)
            _session?.SendWheel(x, y, _buttons, vertical);
        if (horizontal != 0)
            _session?.SendHWheel(x, y, _buttons, horizontal);
        e.Handled = true;
    }

    private static int Mask(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => 1,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => 2,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => 4,
        _ => 0,
    };

    /// <summary>
    /// 宿主画布坐标 → 远端像素坐标。
    ///
    /// 画面按原始像素摆,再整体缩放 s 倍,所以去掉留白、除以缩放比就是远端像素。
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
        double scaleX, scaleY, offsetX, offsetY;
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

    // ---- 远端光标 ----

    /// <summary>收到远端光标形状/可见性变化(已在 UI 线程)。</summary>
    private void ApplyPointer(RemotePointerState state)
    {
        _pointer = state;
        UpdateCursorOverlay();
    }

    private void ResetCursorPresentation()
    {
        _cursorMailbox = null; _pointerMailbox = null;
        _pointer = null; _localPointer = _serverPointer = null;
        HideCursorVisual();
        (_cursorImage.Source as IDisposable)?.Dispose(); _cursorImage.Source = null;
        _cursorShape = null; _cursorShapeDirty = true; _nativeCursorFailed = false;
        if (_hiddenCursor is null) _hiddenCursorTried = false;
    }

    /// <summary>远端桌面状态变化（已在 UI 线程）：新世代清旧桌面光标/输入账本；未就绪显示原因，就绪且有画面后收起遮罩。</summary>
    private void OnTalosDesktopStatus(IRemoteSession session, TalosDesktopStatus status)
    {
        if (_disposed || _closed || !ReferenceEquals(_session, session)) return;
        if (status.Epoch != _talosDesktopEpoch)
        {
            _talosDesktopEpoch = status.Epoch;
            // 服务端与工作进程已在切换时释放键鼠；这里只清本端账本并丢弃旧桌面光标，不向新桌面补发抬键。
            ClearInputTracking();
            ResetDesktopCursor();
        }
        if (status.State == TalosDesktopState.Ready)
        {
            if (_talosShown || _sawFrame) HideOverlay();
            return;
        }
        ShowDesktopStatusOverlay(status.State);
    }

    /// <summary>桌面未就绪时的居中状态卡片（恢复中/失败原因）；不提供重连按钮，连接本身仍然存活。</summary>
    private void ShowDesktopStatusOverlay(TalosDesktopState state)
    {
        _status.Text = TalosDesktopText.Describe(state);
        _status.Foreground = ThemeLookup.Brush(TalosDesktopText.IsFailure(state) ? "DangerBrush" : "TextDimBrush");
        if (_reconnectButton is not null)
        {
            _overlayContent.Children.Remove(_reconnectButton);
            _reconnectButton = null;
        }
        _overlay.IsVisible = true;
    }

    /// <summary>切换桌面世代：丢弃旧桌面的光标展示与未执行的排队项；保留 mailbox 引用，新世代光标仍能到达。</summary>
    private void ResetDesktopCursor()
    {
        _pointer = null; _localPointer = null; _serverPointer = null;
        if (_cursorMailbox is { } cursor)
        {
            Interlocked.Exchange(ref cursor.Pending, null);
            cursor.Applied = 0;
        }
        if (_pointerMailbox is { } pointer) Interlocked.Exchange(ref pointer.Pending, null);
        HideCursorVisual();
    }

    private void QueueCursor(CursorMailbox mailbox, RemoteCursorUpdate update)
    {
        RemoteCursorUpdate? old;
        do
        {
            old = Volatile.Read(ref mailbox.Pending);
            if (old is not null && old.Sequence > update.Sequence) return;
        } while (!ReferenceEquals(Interlocked.CompareExchange(ref mailbox.Pending, update, old), old));
        if (Interlocked.CompareExchange(ref mailbox.Posted, 1, 0) == 0)
            Dispatcher.UIThread.Post(() => DrainCursor(mailbox), DispatcherPriority.Input);
    }

    private void DrainCursor(CursorMailbox mailbox)
    {
        var update = Interlocked.Exchange(ref mailbox.Pending, null);
        if (!_disposed && !_closed && ReferenceEquals(_cursorMailbox, mailbox) && ReferenceEquals(_session, mailbox.Source) &&
            update is not null && update.Sequence > mailbox.Applied)
        {
            mailbox.Applied = update.Sequence; _pointer = update.State; _serverPointer = (update.X, update.Y);
            UpdateCursorOverlay();
        }
        Interlocked.Exchange(ref mailbox.Posted, 0);
        if (Volatile.Read(ref mailbox.Pending) is not null && Interlocked.CompareExchange(ref mailbox.Posted, 1, 0) == 0)
            Dispatcher.UIThread.Post(() => DrainCursor(mailbox), DispatcherPriority.Input);
    }

    private void QueueServerPointer(PointerMailbox mailbox, int x, int y)
    {
        Interlocked.Exchange(ref mailbox.Pending, new(x, y));
        if (Interlocked.CompareExchange(ref mailbox.Posted, 1, 0) == 0)
            Dispatcher.UIThread.Post(() => DrainServerPointer(mailbox), DispatcherPriority.Input);
    }

    private void DrainServerPointer(PointerMailbox mailbox)
    {
        var value = Interlocked.Exchange(ref mailbox.Pending, null);
        if (!_disposed && !_closed && ReferenceEquals(_pointerMailbox, mailbox) && ReferenceEquals(_session, mailbox.Source) && value is not null)
        {
            _serverPointer = (value.X, value.Y);
            UpdateCursorOverlay();
        }
        Interlocked.Exchange(ref mailbox.Posted, 0);
        if (Volatile.Read(ref mailbox.Pending) is not null && Interlocked.CompareExchange(ref mailbox.Posted, 1, 0) == 0)
            Dispatcher.UIThread.Post(() => DrainServerPointer(mailbox), DispatcherPriority.Input);
    }

    /// <summary>
    /// 按当前完整状态摆光标。控制端缺形状时使用默认箭头；明确隐藏时隐藏。
    /// 有形状 → 优先创建系统原生光标(Windows 自己画和移动,不跟本端渲染管线抢时间,
    /// 整屏刷新时也跟手);原生创建失败或尺寸超限才退回叠加层。
    /// </summary>
    private void UpdateCursorOverlay()
    {
        var independent = _session?.HasIndependentCursor == true;
        var controller = independent && _session?.PreferLocalPointer == true;
        var state = _pointer;
        var shape = state?.Shape ?? (controller ? TalosCursorPacket.DefaultArrow : null);
        if (independent && state is { Available: true } &&
            (!state.Visible || (!controller && state.OutsideSharedDesktop)))
        {
            HideCursorVisual("hidden"); Cursor = HiddenCursor(); return;
        }
        if (shape is null || (!controller && (state is { Available: false } || state is { Visible: false })))
        { HideCursorVisual(); return; }

        var sx = _appliedScaleX; var sy = _appliedScaleY;
        double ox = _appliedOffsetX, oy = _appliedOffsetY;
        if (sx <= 0 || sy <= 0)
            if (!TryGetScale(out sx, out sy, out ox, out oy)) { HideCursorVisual(); return; }
        var shapeX = sx; var shapeY = sy;
        if (state is { DesktopWidth: > 0, DesktopHeight: > 0 })
        {
            shapeX *= (double)_width / state.DesktopWidth;
            shapeY *= (double)_height / state.DesktopHeight;
        }
        if (controller && _localPointer is null && _pointerInside && _pointerViewPosition is { } view &&
            TryMapPoint(view, out var mx, out var my)) _localPointer = (mx, my);

        // 系统原生光标自行跟随本地鼠标，无需等待位置回报，也无需先触发一次移动。
        if ((controller || !independent) && TryApplyNativeCursor(shape, shapeX, shapeY))
        { _cursorLayer.IsVisible = false; ReportCursorPath("native"); return; }
        Point at;
        if (controller)
        {
            if (_localPointer is not { } pos || !TryMapPointBack(pos.X, pos.Y, out at))
            { HideCursorVisual(); return; }
        }
        else if (_serverPointer is { } remote)
        {
            // 保留分数坐标，先截成 int 会在缩小/放大切换时产生热点跳动。
            var x = state is { DesktopWidth: > 0 } ? (double)remote.X * _width / state.DesktopWidth : remote.X;
            var y = state is { DesktopHeight: > 0 } ? (double)remote.Y * _height / state.DesktopHeight : remote.Y;
            at = new Point(ox + x * sx, oy + y * sy);
        }
        else if (_localPointer is { } local && TryMapPointBack(local.X, local.Y, out var localAt)) at = localAt;
        else { HideCursorVisual(); return; }
        ReleaseNativeCursor();
        ApplyOverlayCursor(shape, shapeX, shapeY, at);
    }

    /// <summary>回退叠加层:把形状位图画进 Image,并用平移摆到光标位置。</summary>
    private void ApplyOverlayCursor(RemotePointerShape shape, double scaleX, double scaleY, Point at, bool hideLocal = true)
    {
        var hidden = hideLocal ? HiddenCursor() : null;
        if (hideLocal && hidden is null) { HideCursorVisual(); return; }
        if (!CursorLayout.TryCreate(shape, scaleX, scaleY, RenderScaling, out var layout)) { HideCursorVisual(); return; }
        var width = layout.DipWidth;
        var height = layout.DipHeight;
        // 【尺寸只在变了才写】不必每次鼠标移动都触发一次布局通知。
        if (_cursorImage.Width != width)
            _cursorImage.Width = width;
        if (_cursorImage.Height != height)
            _cursorImage.Height = height;

        // 【位图只在形状真的变了才重写】每次鼠标移动都写一遍位图,
        // 高频跑在 UI 线程上就是「光标一动就卡」。形状不变时只挪位置就够了。
        if (_cursorImage.Source is not WriteableBitmap wb ||
            wb.PixelSize.Width != shape.Width || wb.PixelSize.Height != shape.Height)
        {
            (_cursorImage.Source as IDisposable)?.Dispose();
            wb = new WriteableBitmap(new PixelSize(shape.Width, shape.Height),
                new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            _cursorImage.Source = wb;
            _cursorShapeDirty = true;
        }

        if (_cursorShapeDirty || !ReferenceEquals(_cursorShape, shape))
        {
            using (var fb = wb.Lock())
            {
                var rowBytes = shape.Width * 4;
                if (fb.RowBytes == rowBytes)
                {
                    Marshal.Copy(shape.Bgra, 0, fb.Address, Math.Min(shape.Bgra.Length, rowBytes * shape.Height));
                }
                else
                {
                    for (var y = 0; y < shape.Height; y++)
                        Marshal.Copy(shape.Bgra, y * rowBytes, fb.Address + (y * fb.RowBytes),
                            Math.Min(rowBytes, shape.Bgra.Length - (y * rowBytes)));
                }
            }

            _cursorShape = shape;
            _cursorShapeDirty = false;
        }

        // 位置走 RenderTransform:不触发 Canvas 布局,只重绘。
        _cursorTranslate.X = at.X - layout.DipHotspotX;
        _cursorTranslate.Y = at.Y - layout.DipHotspotY;

        _cursorLayer.IsVisible = true;
        ReportCursorPath("overlay");
        if (!hideLocal) Cursor = null;
        if (!ReferenceEquals(Cursor, hidden))
            Cursor = hidden;
    }

    /// <summary>没有远端光标要画:收起叠加层/原生光标,恢复本地箭头。</summary>
    private void HideCursorVisual(string path = "system")
    {
        ReportCursorPath(path);
        if (_cursorLayer.IsVisible)
            _cursorLayer.IsVisible = false;

        if (_nativeCursor is not null)
        {
            ReleaseNativeCursor();
            return;
        }

        if (Cursor is not null)
            Cursor = null;
    }

    private void ReportCursorPath(string path)
    {
        if (_cursorRenderPath == path) return;
        _cursorRenderPath = path;
        if (_session?.HasIndependentCursor == true)
            AppLog.Write($"[talos-cursor] renderer={path} control={_session.PreferLocalPointer} dpi={RenderScaling:F2}");
    }

    /// <summary>
    /// 把远端光标形状做成系统原生光标。
    ///
    /// 位图按「远端形状 × 画面缩放 × 渲染缩放」生成物理像素尺寸,热区同步换算;
    /// 像素用预乘 alpha 写入(Premul),半透明边缘不会锯齿。
    /// 同一形状/缩放只用重建一次,之后鼠标移动不再碰它。
    /// </summary>
    private bool TryApplyNativeCursor(RemotePointerShape shape, double scaleX, double scaleY)
    {
        if (_nativeCursorFailed)
            return false;

        var dpi = RenderScaling;
        if (_nativeCursor is not null &&
            ReferenceEquals(_nativeCursorShape, shape) &&
            _nativeCursorScaleX == scaleX && _nativeCursorScaleY == scaleY &&
            _nativeCursorDpi == dpi)
        {
            if (!ReferenceEquals(Cursor, _nativeCursor))
                Cursor = _nativeCursor;
            return true;
        }

        if (!CursorLayout.TryCreate(shape, scaleX, scaleY, dpi, out var layout)) return false;
        var pxW = layout.Width;
        var pxH = layout.Height;

        // Windows 光标位图太大(极端放大)时不折腾原生光标,交给叠加层。
        if (pxW > 256 || pxH > 256)
            return false;

        WriteableBitmap? bitmap = null;
        try
        {
            bitmap = new WriteableBitmap(new PixelSize(pxW, pxH), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);

            using (var fb = bitmap.Lock())
            {
                var srcW = shape.Width;
                var srcH = shape.Height;
                var src = shape.Bgra;
                var dst = new byte[pxW * 4];

                for (var y = 0; y < pxH; y++)
                {
                    var sy = Math.Min(srcH - 1, y * srcH / pxH);
                    for (var x = 0; x < pxW; x++)
                    {
                        var sx = Math.Min(srcW - 1, x * srcW / pxW);
                        var si = (sy * srcW + sx) * 4;
                        var a = src[si + 3];
                        if (a == 255)
                        {
                            dst[x * 4] = src[si];
                            dst[x * 4 + 1] = src[si + 1];
                            dst[x * 4 + 2] = src[si + 2];
                            dst[x * 4 + 3] = 255;
                        }
                        else if (a == 0)
                        {
                            dst[x * 4] = 0;
                            dst[x * 4 + 1] = 0;
                            dst[x * 4 + 2] = 0;
                            dst[x * 4 + 3] = 0;
                        }
                        else
                        {
                            dst[x * 4] = (byte)(src[si] * a / 255);
                            dst[x * 4 + 1] = (byte)(src[si + 1] * a / 255);
                            dst[x * 4 + 2] = (byte)(src[si + 2] * a / 255);
                            dst[x * 4 + 3] = a;
                        }
                    }

                    Marshal.Copy(dst, 0, fb.Address + (y * fb.RowBytes), Math.Min(dst.Length, fb.RowBytes));
                }
            }

            var hx = layout.HotspotX;
            var hy = layout.HotspotY;
            var cursor = new Cursor(bitmap, new PixelPoint(hx, hy));

            var oldCursor = _nativeCursor;
            var oldBitmap = _nativeCursorBitmap;
            _nativeCursor = cursor;
            _nativeCursorBitmap = bitmap;
            _nativeCursorShape = shape;
            _nativeCursorScaleX = scaleX;
            _nativeCursorScaleY = scaleY;
            _nativeCursorDpi = dpi;
            bitmap = null; // 已交给字段持有

            Cursor = cursor;
            try
            {
                oldCursor?.Dispose();
            }
            catch
            {
            }

            try
            {
                oldBitmap?.Dispose();
            }
            catch
            {
            }

            return true;
        }
        catch (Exception ex)
        {
            bitmap?.Dispose();
            _nativeCursorFailed = true;
            AppLog.Write($"创建系统原生光标失败(回退叠加层): {ex.Message}");
            return false;
        }
    }

    /// <summary>释放缓存的系统原生光标与其位图。</summary>
    private void ReleaseNativeCursor()
    {
        if (_nativeCursor is null && _nativeCursorBitmap is null)
            return;

        if (_nativeCursor is not null && ReferenceEquals(Cursor, _nativeCursor))
            Cursor = null;

        var cursor = _nativeCursor;
        var bitmap = _nativeCursorBitmap;
        _nativeCursor = null;
        _nativeCursorBitmap = null;
        _nativeCursorShape = null;
        _nativeCursorScaleX = 0;
        _nativeCursorScaleY = 0;
        _nativeCursorDpi = 0;

        try
        {
            cursor?.Dispose();
        }
        catch
        {
        }

        try
        {
            bitmap?.Dispose();
        }
        catch
        {
        }
    }

    /// <summary>隐藏本地箭头用的空光标；失败时禁用叠加层并保留系统箭头。</summary>
    private Cursor? HiddenCursor()
    {
        if (_hiddenCursorTried)
            return _hiddenCursor;

        _hiddenCursorTried = true;
        try
        {
            _hiddenCursor = new Cursor(StandardCursorType.None);
        }
        catch (Exception ex)
        {
            AppLog.Write($"隐藏本地光标失败，保留系统箭头并禁用叠加光标: {ex.Message}");
            _hiddenCursor = null;
        }

        return _hiddenCursor;
    }

    // ---- 组合键 / 智能体入口 ----

    /// <summary>
    /// 把一条组合键序列发给远端:按下按目录顺序、抬起按反序。
    /// 本机的 Ctrl+Alt+Del、Alt+Tab 这类组合会被操作系统先截走、到不了窗格,
    /// 只能由客户端按协议主动发(VNC/RDP 都是 keysym)。
    /// </summary>
    internal void SendKeyCombo(RemoteKeyCommand command)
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

    /// <summary>把 Ctrl+Alt+Del 作为安全注意序列发给远端。</summary>
    public void SendCtrlAltDel() => SendKeyCombo(RemoteKeys.CtrlAltDel);

    // ---- 智能体操作入口 ----
    // 模型拿到的坐标是远端原始像素(截屏就是原始尺寸),不走窗格缩放换算,直接交给会话。
    // 三个方法都必须在 UI 线程调(位图与会话状态都在这一侧)。

    /// <summary>把当前画面编成 PNG。没连上或还没收到画面时返回 null。</summary>
    public byte[]? CapturePng()
    {
        var bitmap = _bitmap;
        if (bitmap is null || !IsAlive)
            return null;

        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    // ---- IAgentRemote:UI 线程调度与截屏 ----

    public void RunOnUi(Action action) => Dispatcher.UIThread.Invoke(action);

    public T RunOnUi<T>(Func<T> func) => Dispatcher.UIThread.Invoke(func);

    public Task RunOnUiAsync(Action action) => Dispatcher.UIThread.InvokeAsync(action).GetTask();

    public Task<T> RunOnUiAsync<T>(Func<T> func) => Dispatcher.UIThread.InvokeAsync(func).GetTask();

    /// <summary>
    /// 截屏并按宽等比缩到 maxWidth 以内(未超宽就原样返回)。
    /// 必须在 UI 线程调 —— 位图只在这一侧。
    /// </summary>
    public AgentShot? CaptureShot(int maxWidth)
    {
        var png = CapturePng();
        if (png is null)
            return null;

        using var source = new MemoryStream(png);
        using var bitmap = new Bitmap(source);
        var width = bitmap.PixelSize.Width;
        var height = bitmap.PixelSize.Height;
        if (maxWidth <= 0 || width <= maxWidth || width <= 0)
            return new AgentShot(png, width, height, 1);

        var scale = (double)maxWidth / width;
        var target = new PixelSize(maxWidth, Math.Max(1, (int)Math.Round(height * scale)));
        using var scaled = new RenderTargetBitmap(target, new Vector(96, 96));
        using (var context = scaled.CreateDrawingContext())
            context.DrawImage(bitmap, new Rect(0, 0, target.Width, target.Height));

        using var output = new MemoryStream();
        scaled.Save(output, PngBitmapEncoderOptions.Default);
        return new AgentShot(output.ToArray(), target.Width, target.Height, scale);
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

    // ---- 剪贴板 ----

    /// <summary>
    /// 本机剪贴板的内容(文本和/或文件清单)变了,交给这个窗格的远端。
    /// 会话不支持剪贴板(VNC)时接口给的是空实现,调了也没副作用。
    /// </summary>
    public void SendLocalClipboard(HostClipboard.Snapshot snapshot) =>
        _session?.OfferClipboard(snapshot.Text, snapshot.Files, snapshot.Dib, snapshot.Html);

    /// <summary>本机剪贴板的文本变了,交给这个窗格的远端(老路子,不带文件)。</summary>
    public void SendLocalClipboardText(string text) => _session?.OfferClipboardText(text);

    // ---- 窗格菜单 ----

    /// <summary>
    /// 窗格内的远程菜单(Shift+右键叫出来)。
    ///
    /// 【为什么把整组组合键都摆进来】组合键目录统一在 <see cref="RemoteKeys"/> 里,
    /// 这里直接铺满,和工具栏看到的是同一份,不会漏、也不会各写各的。
    /// 每次打开重建:菜单就二十来项,重建的代价远小于「改了自定义键却看见旧菜单」。
    /// </summary>
    private void ShowRemoteMenu()
    {
        var entries = new List<(string Text, Action? Action, bool Enabled)>();

        foreach (var command in RemoteKeys.All)
        {
            var captured = command;
            entries.Add((captured.Label, () => SendKeyCombo(captured), true));
        }

        entries.Add(("", null, false));
        if (!IsTalosLink)
        {
            entries.Add((_actualPixels ? Loc.T("✓ 实际像素") : Loc.T("实际像素"),
                () => SetActualPixels(!_actualPixels), true));
            entries.Add(("", null, false));
        }
        entries.Add((Loc.T("自定义…"), () => RemoteKeyDialog.Edit(TopLevel.GetTopLevel(this) as Window), true));

        PopupMenu.Show(this, this, entries, 210);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        ObserveScaling(null);
        ResetTalosPresentation();
        lock (_gate) { _back = null; _dirty.Clear(); _drainScheduled = false; }
        _autoReconnectGen++;
        // 取消还在路上的建连,后台线程不必等到超时才退。
        _connectGen++;
        _connectCts?.Cancel();
        _connectCts?.Dispose();
        _connectCts = null;
        KeyboardGrab.Detach(this);
        ReleaseAllInput();
        _resizeTimer.Stop();
        _sizeLockTimer.Stop();
        _presentTimer.Stop();
        _firstScreenTimer.Stop();
        _session?.Dispose();
        CloseRenderPerformance(_session);
        _session = null;
        _bitmap?.Dispose();
        _bitmap = null;
        ReleaseNativeCursor();
        (_cursorImage.Source as IDisposable)?.Dispose();
        _cursorImage.Source = null;
        (_hiddenCursor as IDisposable)?.Dispose();
        _hiddenCursor = null;
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);
}
