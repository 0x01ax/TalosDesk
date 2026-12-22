using Avalonia.Controls;
using Avalonia.Threading;
using TalosDesk.Hosts;
using TalosDesk.Rdp;
using TalosDesk.Remote;
using TalosDesk.Sessions;
using TalosDesk.Views;
using TalosDesk.Vnc;

namespace TalosDesk;

/// <summary>
/// 远程图形会话(VNC/RDP)的接线:建窗格、剪贴板桥、键盘托管的安装与卸载、
/// 工具栏「远程按键」的目标解析。逻辑对齐 WPF 壳 MainWindow.xaml.cs 的远程部分。
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// 本机剪贴板 ↔ 远端会话。整个应用一个,只把内容交给「正在用的那一格远程会话」;
    /// 终端标签、SFTP 标签一概不碰远端剪贴板。
    /// </summary>
    private HostClipboard? _clipboard;

    /// <summary>最近一次拿到键盘焦点的远程窗格(剪贴板的兜底目标)。</summary>
    private RemotePane? _lastRemoteFocus;

    /// <summary>工具栏「远程按键」上次选的目标会话。</summary>
    private SessionTab? _remoteKeyTarget;

    /// <summary>启动时把远程这套装上:组合键目录、键盘钩子、剪贴板桥。</summary>
    private void InitRemote()
    {
        RemoteKeys.Load();
        KeyboardGrab.Install();

        _clipboard = new HostClipboard(this);
        _clipboard.LocalChanged += snap => ClipboardTarget()?.SendLocalClipboard(snap);
    }

    /// <summary>退出时拆掉:钩子不摘会留在系统里,剪贴板桥的计时器也要停。</summary>
    private void ShutdownRemote()
    {
        KeyboardGrab.Uninstall();

        _clipboard?.Dispose();
        _clipboard = null;
    }

    /// <summary>
    /// 建一块 VNC 画面窗格。握手是同步的,失败由窗格自己把原因画在画面中间 ——
    /// 这里不再 try/catch,免得同一个错误既弹框又画画。
    /// VNC 的尺寸由服务端定,窗格给的两个参数它用不上。
    /// </summary>
    private static RemotePane MakeVncPane(string title, string subtitle, string host, int port, string password,
        ProxyRecord? proxy = null) =>
        new(title, subtitle, (_, _) => VncClient.Connect(host, port, password, AppLog.Write, proxy))
        {
            Protocol = "vnc",
        };

    /// <summary>
    /// RDP 画面窗格。桌面尺寸跟着窗格走:连接时就按它当前大小要一块桌面,
    /// 之后窗口拖动/最大化会通过显示器布局通道(MS-RDPEDISP)让服务端改分辨率。
    /// </summary>
    private static RemotePane MakeRdpPane(string title, string subtitle, string host, int port, string user,
        string password, ProxyRecord? proxy = null, DeviceRecord? device = null) =>
        new(title, subtitle, (width, height, ct) =>
        {
            var client = RdpClient.Connect(host, port, user, password, AppLog.Write, width: width, height: height,
                proxy: proxy,
                driveRedirection: device?.RdpDriveRedirect ?? false,
                driveWritable: device?.RdpDriveWritable ?? false,
                clipboard: device?.RdpClipboard ?? true,
                audio: device?.RdpAudio ?? false,
                skipNla: device?.RdpSkipNla ?? false,
                timeoutSeconds: device?.RdpTimeoutSeconds ?? 15,
                cancellationToken: ct,
                certificateAcceptor: RdpCertificatePrompt.Confirm,
                udpTransport: device?.RdpUdpTransport ?? false,
                serialPort: device?.RdpSerialPort,
                multiMonitor: device?.RdpMultiMonitor ?? false,
                performanceFlags: (device?.RdpBandwidthSaving ?? false) ? RdpClientInfo.BandwidthSavingFlags : 0);

            AttachBitmapDump(client);
            return client;
        })
        {
            Protocol = "rdp",
        };

    /// <summary>
    /// 诊断开关:环境变量 TALOSDESK_RDP_DUMP 指定路径时,把服务端发的原始位图码流落盘。
    /// 离线重放这份码流得到的画面就是「解码层」的真相,拿它和窗口截图一比,
    /// 就能分清是解码坏了还是渲染坏了。落盘失败只记日志,不能因此把会话连死。
    /// </summary>
    private static void AttachBitmapDump(RdpClient client)
    {
        var dumpPath = Environment.GetEnvironmentVariable("TALOSDESK_RDP_DUMP");
        if (string.IsNullOrEmpty(dumpPath))
            return;

        try
        {
            var stream = File.Create(dumpPath);
            var writer = new BinaryWriter(stream);
            client.RawBitmapData = raw =>
            {
                lock (writer)
                {
                    try
                    {
                        writer.Write(raw.Length);
                        writer.Write(raw);
                        writer.Flush();
                    }
                    catch (Exception ex)
                    {
                        AppLog.Write($"RDP 位图落盘失败: {ex.Message}");
                    }
                }
            };
        }
        catch (Exception ex)
        {
            AppLog.Write($"RDP 位图落盘初始化失败({dumpPath}): {ex.Message}");
        }
    }

    /// <summary>
    /// 把远程标签的事件接到主窗口:剪贴板、状态栏、标签条、工具栏按钮。
    /// 终端标签走的是 AddTab 里那套,这里只管远程那一半。
    /// </summary>
    private void WireRemoteTab(SessionTab tab)
    {
        if (tab.Remote is not { } remote)
            return;

        // 远端复制的文本/文件落到本机剪贴板。回环由 HostClipboard 挡(它认得刚写进去的那一份)。
        remote.ClipboardFromRemote += (_, text) => _clipboard?.WriteFromRemote(text);
        remote.ClipboardFilesFromRemote += (_, files) => _clipboard?.WriteFromRemoteFiles(files);
        remote.ClipboardImageFromRemote += (_, dib) => _clipboard?.WriteFromRemoteImage(dib);
        remote.ClipboardHtmlFromRemote += (_, html) => _clipboard?.WriteFromRemoteHtml(html);
        remote.ClipboardFetchProgress += (_, done, total, name) =>
        {
            if (total <= 0)
                return;
            if (done >= total)
                AppLog.Write($"远端文件取回完成({total} 项)");
            else if (done <= 1 || done % 10 == 0)
                AppLog.Write($"远端文件取回进度 {done}/{total}:{name}");
        };

        // 点进这个远程窗格:它就是本机剪贴板的目标(分离到独立窗口的也算),
        // 顺手把本机现成的内容报给它一次 —— 用户先复制、再点进来的那一趟不会漏。
        remote.Activated += pane =>
        {
            _lastRemoteFocus = pane;
            PushLocalClipboard(pane);
        };

        // 连上就把本机现成的内容交出去。协议层在服务端就绪之前只记不发,
        // 这里早给晚给都一样。
        if (_clipboard is { } bridge)
            remote.SendLocalClipboard(bridge.CurrentSnapshot());

        tab.RemoteClosed += (t, _, code) =>
        {
            AppLog.Write($"{t.Title} 远程会话结束 code={code}");
            UpdateStatus();
            RebuildTabStrip();
            // 断开不弹右上角提示(用户嫌吵):窗格中央的断开遮罩 + 状态栏红点
            // 已经足够表达「断了、可重连」,重连入口也在那两处。
        };
        tab.RemoteGridChanged += (t, _) =>
        {
            if (ReferenceEquals(_active, t))
                UpdateStatus();
        };
        tab.RemoteRestored += (t, _) =>
        {
            // 重连成功了,状态栏里那个「已断开」要撤掉。
            UpdateStatus();
            RebuildTabStrip();
        };
        tab.RemoteActivated += (_, _) =>
        {
            // 【只刷状态栏,不重铺标签条/布局】
            // 激活窗格不改变结构;而重铺布局会把含焦点的窗格从可视树上摘下来,
            // Avalonia 随即清掉焦点 —— 键盘托管释放,按键掉回本机。
            UpdateStatus();
        };

        RefreshRemoteKeysButton();
    }

    /// <summary>
    /// 本机剪贴板变了该交给哪个远程窗格。
    ///
    /// 【为什么不能只看 _active】分离到独立窗口的会话永远不是主窗口的「当前标签」
    /// (分离时 _active 会让位给还留在主窗口的那个),照 _active 派发就等于
    /// 独立窗口里的远程会话一个字节都收不到。所以先看键盘焦点落在哪个远程窗格上,
    /// 都没有再退到最近一次拿过焦点的那个。
    /// </summary>
    private RemotePane? ClipboardTarget()
    {
        foreach (var tab in _tabs)
        {
            if (tab.Remote is { } remote && remote.IsVisible && remote.IsKeyboardFocusWithin)
                return remote;
        }

        if (_lastRemoteFocus is { IsAlive: true } last)
            return last;

        return _active?.Remote;
    }

    /// <summary>
    /// 远程窗格拿到键盘焦点时,把本机剪贴板现成的内容报给它一次。
    ///
    /// 剪贴板轮询只报「变更」:用户先在别处复制、再点进远程窗格时,那次复制发生在
    /// 窗格还没焦点的时候,远端那边就一直停在旧内容上。内容和已经报过的一样时
    /// 协议层自己会认掉,不会重复发格式表。
    /// </summary>
    private void PushLocalClipboard(RemotePane pane)
    {
        if (_clipboard is not { } bridge || !pane.IsAlive)
            return;

        pane.SendLocalClipboard(bridge.CurrentSnapshot());
    }

    /// <summary>
    /// 工具栏「远程按键」下拉:先选目标会话,再点要发的组合键。
    ///
    /// 【为什么工具栏要选目标而不是直接发当前标签】
    /// 工具栏是全局的 —— 可能同时开着好几个远程标签、甚至分了屏。
    /// 先把在线远程列出来让用户选(默认当前标签/上次选的),选完再发;
    /// 只开着一个远程时省掉这一步,直接就是它。
    /// </summary>
    private void ShowRemoteKeysMenu(Button anchor)
    {
        var targets = _tabs.Where(t => t.Remote is { IsAlive: true }).ToList();

        var entries = new List<(string Text, Action? Action, bool Enabled)>();

        if (targets.Count == 0)
        {
            entries.Add((Loc.T("没有在线的远程桌面会话"), null, false));
            entries.Add(("", null, false));
            // 没会话也该能先把组合键配好,不用等连上再回来。
            entries.Add((Loc.T("自定义…"), () => RemoteKeyDialog.Edit(this), true));
            PopupMenu.Show(ToolBarHost, anchor, entries, 230);
            return;
        }

        // 解析当前目标:上次选的 > 当前标签 > 第一个在线远程。
        var target = targets.FirstOrDefault(t => ReferenceEquals(t, _remoteKeyTarget))
            ?? targets.FirstOrDefault(t => ReferenceEquals(t, _active))
            ?? targets[0];
        _remoteKeyTarget = target;

        if (targets.Count > 1)
        {
            entries.Add((Loc.T("发送到"), null, false));
            foreach (var t in targets)
            {
                var captured = t;
                entries.Add((TargetMark(ReferenceEquals(t, target)) + t.Title, () =>
                {
                    // 选中目标后重开菜单,好让用户紧接着点组合键(菜单点一下就收)。
                    _remoteKeyTarget = captured;
                    Dispatcher.UIThread.Post(() => ShowRemoteKeysMenu(anchor), DispatcherPriority.Background);
                }, true));
            }

            entries.Add(("", null, false));
        }
        else
        {
            // 只有一个远程时不用选,但把目标标在顶上,心里有数。
            entries.Add((Loc.T($"发送到：{target.Title}"), null, false));
            entries.Add(("", null, false));
        }

        foreach (var command in RemoteKeys.All)
        {
            var captured = command;
            entries.Add((captured.Label, () => ResolveRemoteKeyTarget()?.Remote?.SendKeyCombo(captured), true));
        }

        entries.Add(("", null, false));
        entries.Add((Loc.T("自定义…"), () => RemoteKeyDialog.Edit(this), true));

        PopupMenu.Show(ToolBarHost, anchor, entries, 230);
    }

    /// <summary>目标会话前面那个选中/未选中的圆点。</summary>
    private static string TargetMark(bool selected) => selected ? "●  " : "○  ";

    /// <summary>解析工具栏「远程按键」此刻该发给哪个会话(会话可能已经关掉)。</summary>
    private SessionTab? ResolveRemoteKeyTarget()
    {
        var targets = _tabs.Where(t => t.Remote is { IsAlive: true }).ToList();
        return targets.FirstOrDefault(t => ReferenceEquals(t, _remoteKeyTarget))
            ?? targets.FirstOrDefault(t => ReferenceEquals(t, _active))
            ?? targets.FirstOrDefault();
    }

    /// <summary>标签右键菜单里的远程按键那一段:发给这个标签自己的远端。</summary>
    private void AddRemoteKeyEntries(List<MenuEntry> entries, SessionTab tab,
        Func<string, Action, MenuEntry> item)
    {
        if (tab.Remote is not { IsAlive: true } remote)
            return;

        entries.Add(new MenuEntry(Loc.T("远程按键"), null, IsEnabled: false));
        foreach (var command in RemoteKeys.All)
        {
            var captured = command;
            entries.Add(item(captured.Label, () => remote.SendKeyCombo(captured)));
        }

        entries.Add(item(Loc.T("自定义…"), () => RemoteKeyDialog.Edit(this)));
        entries.Add(new MenuEntry(""));
    }

    /// <summary>工具栏「远程按键」按钮可见性:没有在线远程会话时不出现。</summary>
    private void RefreshRemoteKeysButton()
    {
        if (_remoteKeysButton is null)
            return;

        _remoteKeysButton.IsVisible = _tabs.Any(t => t.Remote is { IsAlive: true });
    }
}
