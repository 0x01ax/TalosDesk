using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace TalosDesk.Remote;

/// <summary>
/// 远程图形窗格:一块位图画布 + 输入转发。
///
/// 和 TerminalPane 是兄弟关系:终端窗格收字节吐字符,这里收脏矩形吐像素,
/// 键盘鼠标按远端坐标换算后交给会话。会话自己管连接生死,窗格只管画。
/// </summary>
public sealed class RemotePane : Grid, IDisposable
{
    /// <summary>窗格还没量出尺寸时先按这个连,布局定下来再改成真实大小。</summary>
    private const int FallbackWidth = 1280;
    private const int FallbackHeight = 800;

    private const int MinRemoteWidth = 320;
    private const int MinRemoteHeight = 240;

    private readonly Image _view = new()
    {
        Stretch = Stretch.Uniform,
        SnapsToDevicePixels = true,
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
    private readonly TextBlock _status;

    /// <summary>建会话。参数是「想要多大的桌面」,空的可忽略(VNC 就忽略)。</summary>
    private readonly Func<int, int, IRemoteSession> _open;

    /// <summary>窗口拖动时尺寸一直在变,攒一下再发改分辨率,不然每帧一条。</summary>
    private readonly DispatcherTimer _resizeTimer;

    private IRemoteSession? _session;
    private WriteableBitmap? _bitmap;
    private int _width;
    private int _height;
    private int _buttons;
    private bool _started;
    private bool _disposed;
    private bool _sawFrame;

    // 远端光标状态。位置优先用服务端报的(键盘推光标那种),本端鼠标一动就收回主导权。
    private RemotePointerState? _pointer;
    private (int X, int Y)? _localPointer;
    private (int X, int Y)? _serverPointer;
    private ContextMenu? _remoteMenu;

    // 收帧线程可能瞬间砸来几百帧(初始全屏刷新、176.59 锁屏壁纸那种),一帧一个
    // Invoke 会把输入饿死。这里不再攒帧列表(攒多了 Clear 丢帧会留下半屏黑 ——
    // 离线重放同一批码流是全的,丢就丢在实时渲染),而是把每帧直接并进一份常驻
    // 后备缓冲 _back,只记脏包围盒;Drain 每轮把脏盒快照出来一次 WritePixels。
    // 既不丢像素,又顺带把一个爆发合并成一次上屏。
    private readonly object _gate = new();
    private byte[]? _back;
    private int _backW, _backH;
    private int _dirtyL = int.MaxValue, _dirtyT = int.MaxValue, _dirtyR = -1, _dirtyB = -1;
    private bool _drainScheduled;

    /// <summary>标签与状态栏上的标题。</summary>
    public string Title { get; }

    /// <summary>状态栏里跟在标题后面那一小段,形如 host:port。</summary>
    public string Subtitle { get; }

    public bool IsAlive => !_disposed && _session is { IsAlive: true };

    /// <summary>远端桌面尺寸;还没连上时是 0×0。</summary>
    public (int Width, int Height) ScreenSize => (_width, _height);

    /// <summary>会话断开,参数是退出码。</summary>
    public event Action<RemotePane, int>? Closed;

    /// <summary>画面尺寸变了,状态栏据此刷新。</summary>
    public event Action<RemotePane>? GridChanged;

    /// <summary>用户点进这个窗格。</summary>
    public event Action<RemotePane>? Activated;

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

        _status = new TextBlock
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            FontSize = 12,
        };
        _status.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        _status.SetResourceReference(TextBlock.FontFamilyProperty, "UiFont");

        _overlay = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(18, 12, 18, 12),
            CornerRadius = new CornerRadius(6),
            Child = _status,
        };
        _overlay.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        _overlay.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        _overlay.BorderThickness = new Thickness(1);

        Children.Add(_view);
        Children.Add(_cursorLayer);
        _cursorLayer.Children.Add(_cursorImage);
        Children.Add(_overlay);

        _status.Text = "正在连接…";

        // 缩放用高质量:拖动窗口的那一下远端还没跟上新尺寸,这段时间只能靠缩放,
        // 低质量(Fant 之外的最快档)会把文字拉成一块一块的。
        RenderOptions.SetBitmapScalingMode(_view, BitmapScalingMode.HighQuality);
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

        // 尺寸要等布局出来才知道,所以连接推到 Loaded,免得先按 1024x768 连一遍再改。
        Loaded += (_, _) => EnsureStarted();
        SizeChanged += (_, _) => OnSizeChanged();

        // 兜底:窗格没进可视树(刚建好就被切走)时 Loaded 不会来,到空闲期再连。
        Dispatcher.InvokeAsync(EnsureStarted, DispatcherPriority.ApplicationIdle);

        GotKeyboardFocus += (_, _) => Activated?.Invoke(this);
        MouseDown += (_, _) => Keyboard.Focus(this);

        // 焦点在本窗格时关掉本机输入法(②):不然中文输入法会把击键吞进
        // 本地候选条,远端一个字符都收不到。远端有自己的输入法,让它去处理。
        InputMethod.SetIsInputMethodEnabled(this, false);

        KeyDown += OnKeyDown;
        KeyUp += OnKeyUp;
        MouseMove += OnMouseMove;
        MouseLeftButtonDown += (_, e) => Press(e.ChangedButton);
        MouseLeftButtonUp += (_, e) => Release(e.ChangedButton);
        MouseRightButtonDown += (_, e) => Press(e.ChangedButton);
        MouseRightButtonUp += (_, e) => Release(e.ChangedButton);
        MouseWheel += OnWheel;

        // 鼠标出了窗格:远端光标跟着藏回来,本地箭头恢复。
        MouseLeave += (_, _) =>
        {
            _localPointer = null;
            _serverPointer = null;
            UpdateCursorOverlay();
        };

        // Shift+右键 = 远程桌面菜单(和 mstsc 一致)。普通右键要原样发给远端,
        // 所以只拦 Shift 组合,Preview 阶段吃掉事件不让它转成远端点击。
        PreviewMouseRightButtonDown += (_, e) =>
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0)
                return;

            ShowRemoteMenu();
            e.Handled = true;
        };
    }

    private void ShowRemoteMenu()
    {
        _remoteMenu ??= new ContextMenu
        {
            PlacementTarget = this,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };
        if (_remoteMenu.Items.Count == 0)
        {
            var cad = new MenuItem { Header = "发送 Ctrl+Alt+Del" };
            if (TryFindResource("MenuItemDark") is Style style)
                cad.Style = style;
            if (TryFindResource("MenuDark") is Style menuStyle)
                _remoteMenu.Style = menuStyle;
            cad.Click += (_, _) => SendCtrlAltDel();
            _remoteMenu.Items.Add(cad);
        }

        _remoteMenu.IsOpen = true;
    }

    /// <summary>
    /// 把 Ctrl+Alt+Del 作为扫描码序列发给远端(④)。Windows 服务端把这条物理
    /// 组合识别为安全注意序列(SAS),等价于 mstsc 菜单里的「发送 Ctrl+Alt+Del」;
    /// 本机的 Ctrl+Alt+Del 是安全序列、应用拦不到也发不出去,只能走这条路。
    /// </summary>
    public void SendCtrlAltDel()
    {
        var session = _session;
        if (session is null || !IsAlive)
            return;

        session.SendKey(true, 0xFFE3);    // Control_L
        session.SendKey(true, 0xFFE9);    // Alt_L
        session.SendKey(true, 0xFF9F);    // Delete
        session.SendKey(false, 0xFF9F);
        session.SendKey(false, 0xFFE9);
        session.SendKey(false, 0xFFE3);
    }

    private void EnsureStarted()
    {
        if (_started || _disposed)
            return;

        _started = true;
        var (width, height) = MeasureTarget();
        Start(width, height);
    }

    private void Start(int width, int height)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _session = _open(width, height);
                break;
            }
            catch (Exception ex) when (attempt <= 2 && IsTransient(ex))
            {
                // 服务端「没顾上」的偶发毛病,断开重连基本就好,和 mstsc 的内置重试一致。
                AppLog.Write($"打开远程会话 {Title} 偶发失败(第 {attempt} 次,自动重试):{ex.Message}");
                _status.Text = $"连接被服务端打断,正在重试(第 {attempt + 1} 次)…";
                Thread.Sleep(700);
            }
            catch (Exception ex)
            {
                AppLog.Write($"打开远程会话 {Title} 失败: {ex}");
                _status.Text = "连接失败: " + ex.Message;
                return;
            }
        }

        _session.Frame += OnFrame;
        _session.Status += text => Dispatcher.InvokeAsync(() => _status.Text = text);
        _session.Closed += code => Dispatcher.InvokeAsync(() => Closed?.Invoke(this, code));
        _session.Pointer += state => Dispatcher.InvokeAsync(() => ApplyPointer(state));
        _session.PointerPosition += (x, y) => Dispatcher.InvokeAsync(() =>
        {
            _serverPointer = (x, y);
            UpdateCursorOverlay();
        });
    }

    /// <summary>
    /// 判断是不是「偶发、重试有意义」的错误。典型症状:刚建好的 TLS 连接上服务端回了
    /// 密钥流对不上的记录,SslStream 报 "The decryption operation failed"
    /// (内部 0x80090304 SEC_E_INTERNAL_ERROR / 0x80090328 SEC_E_ILLEGAL_MESSAGE),
    /// 或握手途中被提前掐断 —— 多是服务端 TermService 忙、上一个会话还没拆干净,
    /// 重连一次就好。口令错不算(NLA 会走协议层正常拒绝),不白重试。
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

        // 画面缩放比变了,光标叠加层跟着重摆一次。
        UpdateCursorOverlay();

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
        if (_disposed)
            return;

        lock (_gate)
        {
            // 尺寸变了(或首帧):重建后备缓冲并整屏标脏,保证重画一遍。
            if (_back is null || _backW != frame.ScreenWidth || _backH != frame.ScreenHeight)
            {
                _backW = frame.ScreenWidth;
                _backH = frame.ScreenHeight;
                _back = new byte[checked(_backW * _backH * 4)];
                _dirtyL = 0;
                _dirtyT = 0;
                _dirtyR = _backW - 1;
                _dirtyB = _backH - 1;
            }

            Blit(frame);

            if (_drainScheduled)
                return;

            _drainScheduled = true;
        }

        // 用 Background:比输入消息低,鼠标键盘不会被画面刷得没机会处理。
        Dispatcher.InvokeAsync(Drain, DispatcherPriority.Background);
    }

    /// <summary>把一帧并进后备缓冲,撑大脏包围盒。只在 _gate 内调用。</summary>
    private void Blit(RemoteFrame frame)
    {
        if (_back is not { } back || frame.Block.Length == 0)
            return;

        var x0 = Math.Max(0, frame.X);
        var y0 = Math.Max(0, frame.Y);
        var x1 = Math.Min(_backW, frame.X + frame.Width);
        var y1 = Math.Min(_backH, frame.Y + frame.Height);
        if (x1 <= x0 || y1 <= y0)
            return;

        var rowBytes = (x1 - x0) * 4;
        var srcStride = frame.Width * 4;
        for (var y = y0; y < y1; y++)
        {
            var srcRow = (y - frame.Y) * srcStride + (x0 - frame.X) * 4;
            if (srcRow + rowBytes > frame.Block.Length)
                break; // 帧数据被截断:画到这儿为止,别越界。

            Buffer.BlockCopy(frame.Block, srcRow, back, (y * _backW + x0) * 4, rowBytes);
        }

        if (x0 < _dirtyL) _dirtyL = x0;
        if (y0 < _dirtyT) _dirtyT = y0;
        if (x1 - 1 > _dirtyR) _dirtyR = x1 - 1;
        if (y1 - 1 > _dirtyB) _dirtyB = y1 - 1;
    }

    private void Drain()
    {
        if (_disposed)
            return;

        int l, t, w, h, bw, bh;
        byte[] snap;
        lock (_gate)
        {
            _drainScheduled = false;
            if (_back is null || _dirtyR < _dirtyL)
                return;

            l = _dirtyL;
            t = _dirtyT;
            w = _dirtyR - l + 1;
            h = _dirtyB - t + 1;
            _dirtyL = int.MaxValue;
            _dirtyT = int.MaxValue;
            _dirtyR = -1;
            _dirtyB = -1;
            bw = _backW;
            bh = _backH;

            // 快照脏区,好让 WritePixels 在锁外跑,收帧线程不被 UI 卡住。
            snap = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
                Buffer.BlockCopy(_back, ((t + y) * bw + l) * 4, snap, y * w * 4, w * 4);
        }

        // 会话刚改过尺寸:先按新尺寸重建画布,再上屏。
        if (_bitmap is null || _bitmap.PixelWidth != bw || _bitmap.PixelHeight != bh)
        {
            _width = bw;
            _height = bh;
            _bitmap = new WriteableBitmap(_width, _height, 96, 96, PixelFormats.Bgra32, null);
            _view.Source = _bitmap;
            GridChanged?.Invoke(this);
        }

        _bitmap.WritePixels(new Int32Rect(l, t, w, h), snap, w * 4, 0);

        if (!_sawFrame)
        {
            _sawFrame = true;
            _overlay.Visibility = Visibility.Collapsed;
        }
    }

    // ---- 输入 ----

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var keysym = KeyMap.ToKeysym(Normalize(e));
        if (keysym == 0)
            return;

        _session?.SendKey(true, keysym);
        e.Handled = true;
    }

    private void OnKeyUp(object sender, KeyEventArgs e)
    {
        var keysym = KeyMap.ToKeysym(Normalize(e));
        if (keysym == 0)
            return;

        _session?.SendKey(false, keysym);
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
        // 服务端不单独发光标位置,远端光标就镜像本端鼠标(和 mstsc 同一套逻辑),
        // 所以没按键时也要记位置 —— 悬停高亮、光标形状都靠它摆。
        if (!TryMapPoint(e.GetPosition(_view), out var x, out var y))
        {
            _localPointer = null;
            UpdateCursorOverlay();
            return;
        }

        _localPointer = (x, y);
        _serverPointer = null;
        UpdateCursorOverlay();

        if (_buttons != 0 || e.LeftButton == MouseButtonState.Pressed || e.RightButton == MouseButtonState.Pressed)
            _session?.SendPointer(x, y, _buttons);
    }

    private void Press(MouseButton button)
    {
        _buttons |= Mask(button);
        if (TryMapPoint(Mouse.GetPosition(_view), out var x, out var y))
        {
            _localPointer = (x, y);
            _serverPointer = null;
            UpdateCursorOverlay();
            _session?.SendPointer(x, y, _buttons);
        }
    }

    private void Release(MouseButton button)
    {
        _buttons &= ~Mask(button);
        if (TryMapPoint(Mouse.GetPosition(_view), out var x, out var y))
        {
            _localPointer = (x, y);
            _serverPointer = null;
            UpdateCursorOverlay();
            _session?.SendPointer(x, y, _buttons);
        }
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (!TryMapPoint(e.GetPosition(_view), out var x, out var y))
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
    /// 控件坐标 → 远端像素坐标。画面是等比缩放的,所以要先算实际比例和居中留白。
    /// </summary>
    private bool TryMapPoint(Point point, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (!TryGetScale(out var scale, out var offsetX, out var offsetY))
            return false;

        var px = (point.X - offsetX) / scale;
        var py = (point.Y - offsetY) / scale;
        if (px < 0 || py < 0 || px >= _width || py >= _height)
            return false;

        x = (int)px;
        y = (int)py;
        return true;
    }

    /// <summary>远端像素坐标 → 控件坐标,和 <see cref="TryMapPoint"/> 互逆。</summary>
    private bool TryMapPointBack(int x, int y, out Point point)
    {
        point = default;
        if (!TryGetScale(out var scale, out var offsetX, out var offsetY))
            return false;

        point = new Point(offsetX + x * scale, offsetY + y * scale);
        return true;
    }

    /// <summary>画面在控件里的等比缩放比例和居中留白(两边共用,口径必须一致)。</summary>
    private bool TryGetScale(out double scale, out double offsetX, out double offsetY)
    {
        scale = 0;
        offsetX = 0;
        offsetY = 0;
        if (_width <= 0 || _height <= 0)
            return false;

        var viewWidth = _view.ActualWidth;
        var viewHeight = _view.ActualHeight;
        if (viewWidth <= 0 || viewHeight <= 0)
            return false;

        scale = Math.Min(viewWidth / _width, viewHeight / _height);
        if (scale <= 0)
            return false;

        offsetX = (viewWidth - _width * scale) / 2;
        offsetY = (viewHeight - _height * scale) / 2;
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

        // 缩放口径和画面共用 TryGetScale,别两套。
        if (!TryGetScale(out var scale, out _, out _))
            return;

        _cursorImage.Width = shape.Width * scale;
        _cursorImage.Height = shape.Height * scale;

        if (_cursorImage.Source is not WriteableBitmap wb ||
            wb.PixelWidth != shape.Width || wb.PixelHeight != shape.Height)
        {
            wb = new WriteableBitmap(shape.Width, shape.Height, 96, 96, PixelFormats.Bgra32, null);
            _cursorImage.Source = wb;
        }
        wb.WritePixels(new Int32Rect(0, 0, shape.Width, shape.Height), shape.Bgra, shape.Width * 4, 0);

        Canvas.SetLeft(_cursorImage, at.X - shape.HotspotX * scale);
        Canvas.SetTop(_cursorImage, at.Y - shape.HotspotY * scale);

        _cursorLayer.Visibility = Visibility.Visible;
        // 只有叠加层真的盖在画面上才接管命中、藏本地箭头;留白区外不挡输入。
        _cursorLayer.IsHitTestVisible = true;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _resizeTimer.Stop();
        _session?.Dispose();
        _session = null;
    }
}
