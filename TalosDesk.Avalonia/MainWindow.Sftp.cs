using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.Views;

namespace TalosDesk;

/// <summary>
/// SFTP 接线:会话底部文件面板的自动挂载 / 手动开关,以及「在终端中打开此目录」的反向联动。
/// 对齐 WPF 壳 MainWindow.xaml.cs 的 SFTP 段。
/// </summary>
public partial class MainWindow
{
    /// <summary>正在探测 SFTP 能力的会话。断开或换世代时取消,旧结果一律丢弃。</summary>
    private readonly Dictionary<SessionTab, CancellationTokenSource> _sftpProbes = new();

    /// <summary>
    /// 工具栏「会话文件面板」:开 = 收起,再点 = 展开(重连),没挂过就新建。
    ///
    /// 手动开的时候不做能力缓存检查 —— 用户明确要了,就去试;
    /// 试出来真的不支持,才记缓存。
    /// </summary>
    private void ToggleActiveFilePane()
    {
        if (_active is not { } tab)
        {
            Notify(Loc.T("当前没有会话"), Loc.T("先开一个会话"));
            return;
        }

        if (tab.FilePane is SessionFilePane pane)
        {
            // 面板已经在:开 = 收起,关 = 断开并撤掉。
            if (tab.IsFilePaneExpanded)
            {
                tab.CollapseFilePane();
                return;
            }

            CancelSftpProbe(tab);
            _ = ReopenFilePane(tab, pane);
            return;
        }

        if (tab.Ssh is not { } options)
        {
            Notify(Loc.T("这个会话没有文件服务"), Loc.T("只有 SSH 会话才有文件面板"));
            return;
        }

        // 手动试之前,把这个 host:port 下全部用户/主机密钥身份的旧结论抹掉。
        if (AppPreferences.Instance.ClearSftpUnsupported(options.Host, options.Port))
            AppPreferences.Instance.Save();

        CancelSftpProbe(tab);
        _ = ReopenFilePane(tab, CreateFilePane(tab), options);
    }

    /// <summary>
    /// 新建一个文件面板,顺手把它跟终端的「反向联动」接上。
    ///
    /// 【为什么只在新建时订阅】
    /// 面板会被 ReopenFilePane 反复复用(收起再展开、断开再连)。
    /// 复用的时候再订一次,右键「在终端中打开」就会一次打两遍 cd。
    /// </summary>
    private SessionFilePane CreateFilePane(SessionTab tab)
    {
        var pane = new SessionFilePane();
        pane.RevealInShell += path => RevealRemoteDirectory(tab, path);
        return pane;
    }

    /// <summary>
    /// shell 换了目录(OSC 7):让文件面板跟过去。
    ///
    /// 【面板收着也跟】
    /// 用户下次展开时看到的就是当前目录,省掉一次手动点。
    /// </summary>
    private void OnShellDirectoryChanged(SessionTab tab, string path)
    {
        if (tab.FilePane is SessionFilePane pane)
            pane.FollowRemote(path);
    }

    /// <summary>
    /// 面板右键「在终端中打开此目录」:把 cd 打进这个会话。
    /// 是用户点的,命令当然会显示在屏幕上,这正是他要的。
    /// </summary>
    private static void RevealRemoteDirectory(SessionTab tab, string path)
    {
        if (tab.ActivePane is not { IsConnected: true } pane)
            return;

        pane.Send($"cd {QuoteShellPath(path)}\r");
    }

    /// <summary>单引号最省事:远端 shell 里出现单引号就拆开再转义。</summary>
    private static string QuoteShellPath(string path) => "'" + path.Replace("'", "'\\''") + "'";

    private async Task ReopenFilePane(SessionTab tab, SessionFilePane pane, SshOptions? options = null)
    {
        options ??= tab.Ssh;
        if (options is null)
        {
            pane.Dispose();
            return;
        }

        var generation = tab.ConnectionGeneration;
        if (!IsCurrentSshConnection(tab, generation))
        {
            pane.Dispose();
            return;
        }

        if (pane.Parent is null)
        {
            tab.AttachFilePane(pane, new GridLength(220));
            if (!ReferenceEquals(tab.FilePane, pane))
            {
                pane.Dispose();
                return;
            }
        }

        var ok = await pane.ConnectAsync(options);
        if (!IsCurrentSshConnection(tab, generation))
        {
            if (ReferenceEquals(tab.FilePane, pane))
                tab.DetachFilePane();
            else
                pane.Dispose();
            return;
        }

        if (!ReferenceEquals(tab.FilePane, pane))
        {
            pane.Dispose();
            return;
        }

        if (!ok)
        {
            // 同世代已有更新的连接尝试时,旧尝试失败不能把正在重连的面板撤掉。
            if (pane.HasActiveConnection)
                return;
            tab.DetachFilePane();
            Notify(Loc.T("这台设备不提供文件服务"), Loc.T($"{options.Host} 没有 SFTP 子系统"), ToastKind.Warn);
            return;
        }

        // shell 早就报过它在哪了(OSC 7)。面板一上来就对齐,
        // 不用先停在 SFTP 家目录、干等用户下一次回车。
        pane.FollowRemote(tab.LastWorkingDirectory);
        tab.ExpandFilePane();
    }

    // ---- SFTP 自动挂载 ----

    /// <summary>
    /// SSH 认证通过了:探一下远端有没有 SFTP,有就把文件面板挂到会话下面。
    ///
    /// 【为什么是「探一下」而不是直接开】
    /// 交换机、路由器这类设备能开 SSH 终端,但没有 SFTP 子系统 ——
    /// 不探就硬开,用户看到的是一个永远空着的面板,或者一串看不懂的协议报错。
    ///
    /// 【不支持的时候怎么办】
    /// 安静地收起,不弹窗、不提示条:对一台交换机来说「没有文件服务」是常态。
    /// 这台机器会被记进偏好,下次连它就不再试了。
    /// </summary>
    private void OnSshConnected(SessionTab tab)
    {
        if (tab.Ssh is not { } options)
            return;

        var generation = tab.ConnectionGeneration;
        CancelSftpProbe(tab);

        // 探测是网络操作,不能占着 UI 线程。断开或换世代时立即 abort,旧结果一律丢弃。
        Dispatcher.UIThread.Post(async () =>
        {
            if (!IsCurrentSshConnection(tab, generation))
                return;

            CancelSftpProbe(tab);
            var cancellation = new CancellationTokenSource();
            _sftpProbes[tab] = cancellation;
            try
            {
                var support = await SftpCapability.ProbeAsync(options, AppLog.Write, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (!IsCurrentSshConnection(tab, generation))
                    return;

                switch (support)
                {
                    case SftpSupport.Supported:
                        await AttachFilePane(tab, options, generation);
                        break;

                    case SftpSupport.Unsupported:
                        // ProbeAsync 已按真实端点写入缓存;这里只负责持久化与安静记账。
                        AppPreferences.Instance.Save();
                        AppLog.Write($"[{options.Host}:{options.Port}] 此用户/主机密钥身份不支持 SFTP,已记下");
                        break;

                    default:
                        // 别的错(网络抖动之类):不算「不支持」,下次还得再试。
                        AppLog.Write($"[{options.Host}:{options.Port}] SFTP 探测未成功,下次仍会重试");
                        break;
                }
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // 标签已断开或换世代:取消是正常收尾,不留下自动挂载结果。
            }
            catch (Exception ex)
            {
                // 探测路上任何意外都不该把界面带走。
                AppLog.Write($"SFTP 探测异常 {options.Host}: {ex}");
            }
            finally
            {
                if (_sftpProbes.TryGetValue(tab, out var current) && ReferenceEquals(current, cancellation))
                    _sftpProbes.Remove(tab);
                cancellation.Dispose();
            }
        }, DispatcherPriority.ApplicationIdle);
    }

    private void OnSshDisconnected(SessionTab tab)
    {
        CancelSftpProbe(tab);
        tab.DetachFilePane();
    }

    private void CancelSftpProbe(SessionTab tab)
    {
        if (_sftpProbes.Remove(tab, out var probe))
            probe.Cancel();
    }

    private void CancelAllSftpProbes()
    {
        var probes = _sftpProbes.Values.ToArray();
        _sftpProbes.Clear();
        foreach (var probe in probes)
            probe.Cancel();
    }

    private static bool IsCurrentSshConnection(SessionTab tab, int generation) =>
        generation > 0 &&
        tab.ConnectionGeneration == generation &&
        tab.ActivePane is { IsConnected: true, ConnectionGeneration: var paneGeneration } &&
        paneGeneration == generation;

    /// <summary>把文件面板挂到这个会话的下面。</summary>
    private async Task AttachFilePane(SessionTab tab, SshOptions options, int generation)
    {
        if (!IsCurrentSshConnection(tab, generation))
            return;

        // 同一世代已有面板就复用;断开时旧面板已经释放,重连会走新建分支。
        if (tab.FilePane is SessionFilePane existing)
        {
            var reopened = await existing.ConnectAsync(options);
            if (!IsCurrentSshConnection(tab, generation))
            {
                if (ReferenceEquals(tab.FilePane, existing))
                    tab.DetachFilePane();
                else
                    existing.Dispose();
                return;
            }
            if (!ReferenceEquals(tab.FilePane, existing))
            {
                existing.Dispose();
                return;
            }
            if (reopened)
                tab.ExpandFilePane();
            else if (!existing.HasActiveConnection)
                tab.DetachFilePane();
            return;
        }

        var pane = CreateFilePane(tab);
        tab.AttachFilePane(pane, new GridLength(220));
        if (!ReferenceEquals(tab.FilePane, pane))
        {
            pane.Dispose();
            return;
        }

        var ok = await pane.ConnectAsync(options);
        if (!IsCurrentSshConnection(tab, generation))
        {
            if (ReferenceEquals(tab.FilePane, pane))
                tab.DetachFilePane();
            else
                pane.Dispose();
            return;
        }
        if (!ReferenceEquals(tab.FilePane, pane))
        {
            pane.Dispose();
            return;
        }
        if (!ok)
        {
            // 同世代已有更新的连接尝试时,旧尝试失败不能把正在重连的面板撤掉。
            if (pane.HasActiveConnection)
                return;
            // 连不上就把面板撤掉,不留一条空白的窄条在屏幕下面。
            tab.DetachFilePane();
        }
    }
}
