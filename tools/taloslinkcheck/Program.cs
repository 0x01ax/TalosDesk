using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using TalosDesk.Platform;
using TalosDesk.PlatformSupport;
using TalosDesk.TalosLink;

#if TALOS_WINDOWS
PlatformServices.TalosVideo = new WindowsTalosVideo();
#else
PlatformServices.TalosVideo = new LinuxTalosVideo();
#endif
if (args.Length > 0 && args[0] is "--serve" or "--connect" or "--motion-window")
{
    await LiveCrossCheck.Run(args);
    return;
}

if (args is ["--video-check"])
{
    using var encoder = PlatformServices.TalosVideo.TryCreateEncoder(128, 96, 120, 24000000, out var note);
    if (encoder is null) { Console.WriteLine("encoder-unavailable=" + note); return; }
    using var decoder = PlatformServices.TalosVideo.TryCreateDecoder(128, 96, out note);
    if (decoder is null) throw new InvalidOperationException("decoder-unavailable=" + note);
    var pixels = new byte[128 * 96 * 4]; var last = -1;
    for (var index = 0; index < 12; index++)
    {
        for (var at = 0; at < pixels.Length; at += 4)
        { pixels[at] = pixels[at + 1] = pixels[at + 2] = (byte)(24 + index * 16); pixels[at + 3] = 255; }
        var packet = encoder.Encode(pixels, index * 1000000L / 120, index == 0) ?? throw new InvalidOperationException("编码无输出");
        if (index == 0 && !TalosVideoFrame.HasIdrAndParameters(packet.AnnexB)) throw new InvalidOperationException("首帧参数不完整");
        var frame = decoder.Decode(packet.AnnexB, index * 1000000L / 120) ?? throw new InvalidOperationException("解码无输出");
        if (frame.Length != pixels.Length || Math.Abs(frame[0] - pixels[0]) > 4 || frame[0] <= last) throw new InvalidOperationException("独立帧往返失败");
        last = frame[0];
    }
    Console.WriteLine("persistent-codec-independent-frames=12 PASS throughput-120hz=NOT-TESTED"); return;
}

if (OperatingSystem.IsWindows() && args is ["--windows-live"])
{
    WindowsLiveCheck.Run();
    return;
}

if (OperatingSystem.IsWindows() && args is ["--capture-only"])
{
    using var windows = new WindowsTalosDesktop();
    using var captured = windows.Capture(windows.Monitors[0].Id);
    using var pixels = TalosFrames.Scale(captured, false);
    var decoded = new TalosFrames().Decode(new TalosFrames().Encode(pixels, true)!);
    if (!decoded.PixelSource.AsSpan().SequenceEqual(pixels.Bgra)) throw new InvalidOperationException("Windows 原生画面协议往返失败");
    Console.WriteLine($"windows-native-capture={captured.Width}x{captured.Height} protocol-roundtrip=PASS input-injection=NOT-TESTED");
    return;
}

if (!OperatingSystem.IsLinux() || args.Length != 1 || !args[0].StartsWith(':') || args[0] == Environment.GetEnvironmentVariable("DISPLAY"))
    throw new InvalidOperationException("只允许指定与当前桌面不同的隔离 X11 显示");

using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = timeout.Token;
using var window = new ProbeWindow(args[0]);
using var desktop = new LinuxTalosDesktop(args[0]);
using var host = TalosIdentity.Create(); using var identity = TalosIdentity.Create();
var approvals = 0;
await using var server = new TalosServer(host, desktop, desktop.Monitors[0].Id,
    (_, _) => { ++approvals; return Task.FromResult(true); }, 0, IPAddress.Loopback);
server.Status += Console.WriteLine;
using var client = await TalosClient.Connect(IPAddress.Loopback, server.Port, server.VerifyCode, TalosMode.View,
    identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), token);
var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
client.Frame += f =>
{
    if (first.Task.IsCompleted) return;
    var data = f.PixelSource;
    Console.WriteLine($"frame={f.ScreenWidth}x{f.ScreenHeight} bytes={data.Length} sha256={Convert.ToHexString(SHA256.HashData(data))}");
    first.TrySetResult(data.Distinct().Count() > 2);
};
client.RequestFullUpdate();
if (!await first.Task.WaitAsync(token)) throw new InvalidOperationException("隔离桌面画面不完整");
window.Drain();
client.SendKey(true, 65); client.SendText("blocked"); client.SendPointer(100, 100, 1);
await Task.Delay(150, token);
if (window.InputCount() != 0) throw new InvalidOperationException("仅观看发生输入");
Console.WriteLine("view-input=0");
var upgraded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
client.ModeChanged += mode => { if (mode == TalosMode.Control) upgraded.TrySetResult(true); };
client.RequestMode(TalosMode.Control); await upgraded.Task.WaitAsync(token);
client.SendPointer(100, 100, 0); client.SendKey(true, 65); client.SendKey(false, 65);
client.SendText("中"); await Task.Delay(100, token); window.InputCount();
client.SendText("文"); client.SendWheel(100, 100, 0, 120);
await Task.Delay(100, token);
var events = window.InputCount();
if (events < 4 || !window.Symbols.Contains(0x01004e2d) || !window.Symbols.Contains(0x01006587))
    throw new InvalidOperationException($"键鼠与中文符号校验失败: {events}");
Console.WriteLine($"control-input={events} unicode-symbols=中文 approvals={approvals}");
client.SendKey(true, 0xffe3); client.SendKey(true, 66);
await Task.Delay(100, token);
if (!window.AnyKeyHeld()) throw new InvalidOperationException("隔离桌面未收到组合按键");
var downgraded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
client.ModeChanged += mode => { if (mode == TalosMode.View) downgraded.TrySetResult(true); };
server.Downgrade(); await downgraded.Task.WaitAsync(token);
if (window.AnyKeyHeld()) throw new InvalidOperationException("降权没有释放组合按键");
Console.WriteLine("combination-release=PASS");
window.Drain(); client.SendText("late"); client.SendKey(true, 66);
await Task.Delay(100, token);
if (window.InputCount() != 0) throw new InvalidOperationException("降权后发生输入");
Console.WriteLine("downgraded-input=0 native-isolation=PASS");
client.Dispose();
foreach (var quality in Enum.GetValues<TalosQuality>())
{
    using var qualityDesktop = new LinuxTalosDesktop(args[0]);
    await using var qualityServer = new TalosServer(host, qualityDesktop, qualityDesktop.Monitors[0].Id,
        (_, _) => Task.FromResult(true), 0, IPAddress.Loopback, quality);
    using var qualityClient = await TalosClient.Connect(IPAddress.Loopback, qualityServer.Port, qualityServer.VerifyCode,
        TalosMode.View, identity, (fp, _) => Task.FromResult(fp == host.Fingerprint), token);
    var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    qualityClient.Frame += f => received.TrySetResult(f.PixelSource.Length == f.ScreenWidth * f.ScreenHeight * 4);
    qualityClient.RequestFullUpdate();
    if (!await received.Task.WaitAsync(token) || qualityServer.Performance.TargetFramesPerSecond > TalosQualityLimits.For(quality).FramesPerSecond)
        throw new InvalidOperationException("Linux 质量档位原生画面验证失败");
    Console.WriteLine($"linux-native-v2-quality={quality} frame=PASS fps-limit={qualityServer.Performance.TargetFramesPerSecond}");
}

sealed class ProbeWindow : IDisposable
{
    private readonly nint _display;
    private readonly nuint _window, _gc;
    public ProbeWindow(string display)
    {
        _display = XOpenDisplay(display);
        if (_display == 0) throw new InvalidOperationException("隔离显示不可用");
        _window = XCreateSimpleWindow(_display, XDefaultRootWindow(_display), 0, 0, 640, 480, 0, 0, 0x204080);
        XStoreName(_display, _window, "TalosLink isolation");
        XSelectInput(_display, _window, 1 | 2 | 4 | 8 | 64);
        XMapWindow(_display, _window); XSync(_display, false);
        XSetInputFocus(_display, _window, 1, 0);
        _gc = XCreateGC(_display, _window, 0, 0);
        for (var y = 0; y < 480; y += 32)
            for (var x = 0; x < 640; x += 32)
            {
                XSetForeground(_display, _gc, ((x + y) / 32 % 2) == 0 ? 0x204080u : 0xe0a040u);
                XFillRectangle(_display, _window, _gc, x, y, 32, 32);
            }
        XSync(_display, false);
    }
    public HashSet<nuint> Symbols { get; } = [];
    public bool AnyKeyHeld()
    {
        var keys = new byte[32]; XQueryKeymap(_display, keys);
        return keys.Any(b => b != 0);
    }
    public int InputCount()
    {
        XSync(_display, false); var buffer = Marshal.AllocHGlobal(192); var count = 0;
        try
        {
            while (XPending(_display) > 0)
            {
                XNextEvent(_display, buffer); var type = Marshal.ReadInt32(buffer);
                if (type == 34) XRefreshKeyboardMapping(buffer);
                if (type == 2) Symbols.Add(XLookupKeysym(buffer, 0));
                if (type is >= 2 and <= 6) ++count;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return count;
    }
    public void Drain() => InputCount();
    public void Dispose() { XFreeGC(_display, _gc); XDestroyWindow(_display, _window); XCloseDisplay(_display); }
    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(string name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")] private static extern nuint XCreateSimpleWindow(nint display, nuint parent, int x, int y, uint width, uint height, uint border, nuint borderPixel, nuint background);
    [DllImport("libX11.so.6")] private static extern int XStoreName(nint display, nuint window, string name);
    [DllImport("libX11.so.6")] private static extern int XSelectInput(nint display, nuint window, nint mask);
    [DllImport("libX11.so.6")] private static extern int XMapWindow(nint display, nuint window);
    [DllImport("libX11.so.6")] private static extern int XSetInputFocus(nint display, nuint window, int revert, nuint time);
    [DllImport("libX11.so.6")] private static extern int XSync(nint display, bool discard);
    [DllImport("libX11.so.6")] private static extern int XPending(nint display);
    [DllImport("libX11.so.6")] private static extern int XNextEvent(nint display, nint events);
    [DllImport("libX11.so.6")] private static extern int XRefreshKeyboardMapping(nint eventBuffer);
    [DllImport("libX11.so.6")] private static extern nuint XLookupKeysym(nint eventBuffer, int index);
    [DllImport("libX11.so.6")] private static extern int XQueryKeymap(nint display, [Out] byte[] keys);
    [DllImport("libX11.so.6")] private static extern nuint XCreateGC(nint display, nuint window, nuint mask, nint values);
    [DllImport("libX11.so.6")] private static extern int XSetForeground(nint display, nuint gc, nuint color);
    [DllImport("libX11.so.6")] private static extern int XFillRectangle(nint display, nuint window, nuint gc, int x, int y, uint width, uint height);
    [DllImport("libX11.so.6")] private static extern int XFreeGC(nint display, nuint gc);
    [DllImport("libX11.so.6")] private static extern int XDestroyWindow(nint display, nuint window);
}
