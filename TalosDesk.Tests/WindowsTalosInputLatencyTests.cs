#if TALOS_WINDOWS
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using TalosDesk.PlatformSupport;
using TalosDesk.TalosLink;
using Xunit;

namespace TalosDesk.Tests;

[Collection("Talos pointer stress")]
public sealed class WindowsTalosInputLatencyTests
{
    [Fact]
    public async Task InputDoesNotWaitBehindBusyCaptureLock()
    {
        var desktop = Create();
        var captureGate = typeof(WindowsTalosDesktop).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(desktop)!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var capture = Task.Run(() =>
        {
            lock (captureGate)
            {
                entered.Set();
                if (!release.Wait(5000)) throw new TimeoutException("capture release missing");
            }
        });
        try
        {
            Assert.True(entered.Wait(3000));
            // 未持有的抬键是无副作用的输入操作：不调用任何原生键鼠注入。
            await Task.Run(() => desktop.Key(false, 65)).WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally { release.Set(); await capture.WaitAsync(TimeSpan.FromSeconds(3)); }
    }

    [Fact]
    public void DisposedDesktopRejectsInputBeforeAnyNativeInjection()
    {
        var desktop = Create();
        typeof(WindowsTalosDesktop).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(desktop, true);
        Assert.Throws<ObjectDisposedException>(() => desktop.Key(true, 65));
        Assert.Throws<ObjectDisposedException>(() => desktop.Text("test"));
        Assert.Throws<ObjectDisposedException>(() => desktop.Pointer(1, 1, 1));
        Assert.Throws<ObjectDisposedException>(() => desktop.Wheel(120, false));
        desktop.ReleaseAll();
    }

    [Fact]
    public void AttachInputThreadPinsDedicatedThreadForPointerInjection()
    {
        var desktop = Create();
        var pinned = 0; uint threadId = 0;
        var thread = new Thread(() =>
        {
            ((ITalosInputThread)desktop).AttachInputThread();
            pinned = (int)typeof(WindowsTalosDesktop).GetField("_physicalThreadId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(desktop)!;
            threadId = GetCurrentThreadId();
        });
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
        Assert.NotEqual(0u, threadId);
        Assert.Equal((int)threadId, pinned);
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    private static WindowsTalosDesktop Create()
    {
        // 跳过构造器，不枚举显示器、不捕获桌面，也不修改真实鼠标/键盘状态。
        var desktop = (WindowsTalosDesktop)RuntimeHelpers.GetUninitializedObject(typeof(WindowsTalosDesktop));
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        typeof(WindowsTalosDesktop).GetField("_gate", flags)!.SetValue(desktop, new object());
        typeof(WindowsTalosDesktop).GetField("_inputGate", flags)!.SetValue(desktop, new object());
        typeof(WindowsTalosDesktop).GetField("_keys", flags)!.SetValue(desktop, new Dictionary<int, (ushort, uint)>());
        return desktop;
    }
}
#endif
