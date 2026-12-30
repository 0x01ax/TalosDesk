using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace TalosDesk.Ssh;

/// <summary>
/// 一次性执行一条远端命令,拿回输出。
///
/// 走的是 exec 通道,不分配终端 —— 命令的输出是干净的文本,没有提示符和回显,
/// 也不需要按 Ctrl+C 收尾。网络设备通常不开 exec,那种设备这里会直接报"不支持"。
/// </summary>
public static class SshCommand
{
    private const uint ChannelId = 1;
    private const uint LocalWindowSize = 512 * 1024;
    private const uint LocalMaxPacket = 32 * 1024;

    public static string Run(SshConnectOptions options, string command, int timeoutMs = 15000,
        CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeoutMs);
        try
        {
            return RunCore(options, command, timeoutMs, budget.Token, throwOnNonZero: true).Output;
        }
        catch (Exception) when (budget.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new SshException($"命令超时({timeoutMs / 1000} 秒)");
        }
    }

    /// <summary>执行命令并如实返回退出码,不因非零退出码抛异常。</summary>
    public static (string Output, int ExitCode) RunWithExitCode(SshConnectOptions options, string command,
        int timeoutMs = 15000, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeoutMs);
        try
        {
            return RunCore(options, command, timeoutMs, budget.Token, throwOnNonZero: false);
        }
        catch (Exception) when (budget.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            throw new SshException($"命令超时({timeoutMs / 1000} 秒)");
        }
    }

    private static (string Output, int ExitCode) RunCore(SshConnectOptions options, string command, int timeoutMs,
        CancellationToken token, bool throwOnNonZero)
    {
        token.ThrowIfCancellationRequested();
        var (link, transport) = SshConnection.ConnectAuthenticated(options, _ => { },
            line => AppLog.Write($"[exec] {line}"), token);
        try
        {
            // 超时挂在流上:直连是 NetworkStream,经跳板是隧道流,两边都认 ReadTimeout。
            link.Stream.ReadTimeout = timeoutMs;

            var channel = new ExecChannel(transport, token);
            channel.Open(command);
            var (text, stderr, exitCode) = channel.ReadToEnd(timeoutMs);
            if (throwOnNonZero && exitCode > 0)
            {
                var detail = stderr.Trim();
                throw new SshException(detail.Length > 0
                    ? $"命令退出码 {exitCode}: {detail}"
                    : $"命令执行失败,退出码 {exitCode}");
            }

            var combined = exitCode > 0 && stderr.Length > 0 ? text + stderr : text;
            return (combined, exitCode);
        }
        finally
        {
            transport.Dispose();
            link.Dispose();
        }
    }

    private sealed class ExecChannel
    {
        private readonly SshTransport _transport;
        private readonly CancellationToken _token;
        private readonly StringBuilder _output = new();
        private readonly StringBuilder _errors = new();

        private uint _remoteChannel;
        private long _remoteWindow;
        private uint _remoteMaxPacket = 32768;
        private uint _localWindowLeft = LocalWindowSize;
        private bool _eof;
        private int _exitCode = -1;
        private bool _closed;

        public ExecChannel(SshTransport transport, CancellationToken token)
        {
            _transport = transport;
            _token = token;
        }

        public void Open(string command)
        {
            _transport.WriteMessage(new SshWriter()
                .Byte(90)
                .String("session")
                .UInt32(ChannelId)
                .UInt32(LocalWindowSize)
                .UInt32(LocalMaxPacket)
                .ToArray(), _token);

            while (true)
            {
                var message = _transport.ReadMessage(_token);
                if (message.Length == 0)
                    continue;

                switch (message[0])
                {
                    case 91: // OPEN_CONFIRMATION
                    {
                        var reader = new SshReader(message, 1);
                        if (reader.UInt32() != ChannelId)
                            break;
                        _remoteChannel = reader.UInt32();
                        _remoteWindow = reader.UInt32();
                        var maxPacket = reader.UInt32();
                        _remoteMaxPacket = maxPacket is > 0 and <= 1024 * 1024 ? maxPacket : 32768;

                        _transport.WriteMessage(new SshWriter()
                            .Byte(98)
                            .UInt32(_remoteChannel)
                            .String("exec")
                            .Bool(true)
                            .String(command)
                            .ToArray(), _token);
                        break;
                    }

                    case 99: // CHANNEL_SUCCESS:exec 被接受
                        return;

                    case 100: // CHANNEL_FAILURE
                        throw new SshException("这台设备不接受 exec 通道 —— 网络设备一般要用终端会话敲命令");

                    case 92:
                    {
                        var reader = new SshReader(message, 1);
                        reader.UInt32();
                        var reason = reader.UInt32();
                        var description = reader.Text();
                        throw new SshException($"服务端拒绝打开命令通道: {description}(原因码 {reason})");
                    }

                    default:
                        Handle(message);
                        break;
                }
            }
        }

        public (string Text, string Errors, int ExitCode) ReadToEnd(int timeoutMs)
        {
            var watch = Stopwatch.StartNew();

            while (!_closed)
            {
                if (watch.ElapsedMilliseconds > timeoutMs)
                    throw new SshException($"命令超时({timeoutMs / 1000} 秒)");

                byte[] message;
                try
                {
                    message = _transport.ReadMessage(_token);
                }
                catch (IOException ex)
                {
                    // NetworkStream 的接收超时也走 IOException,分开报更好定位。
                    throw new SshException(_eof ? $"命令收尾超时: {ex.Message}" : $"读取命令输出超时: {ex.Message}", ex);
                }

                if (message.Length == 0)
                    continue;

                if (message[0] == 97)
                {
                    if (new SshReader(message, 1).UInt32() == ChannelId)
                    {
                        SendClose();
                        break;
                    }
                    continue;
                }

                Handle(message);
            }

            return (_output.ToString(), _errors.ToString(), _exitCode);
        }

        private void Handle(byte[] message)
        {
            switch (message[0])
            {
                case 93:
                {
                    var reader = new SshReader(message, 1);
                    if (reader.UInt32() != ChannelId)
                        break;
                    var increment = reader.UInt32();
                    _remoteWindow = Math.Min((long)uint.MaxValue, _remoteWindow + increment);
                    break;
                }

                case 94: // CHANNEL_DATA
                case 95: // CHANNEL_EXTENDED_DATA
                {
                    var reader = new SshReader(message, 1);
                    if (reader.UInt32() != ChannelId)
                        break;
                    if (message[0] == 95)
                        reader.UInt32();
                    var data = reader.String();
                    if (message[0] == 94)
                        _output.Append(Encoding.UTF8.GetString(data));
                    else
                        _errors.Append(Encoding.UTF8.GetString(data));

                    ReplenishWindow(data.Length);
                    break;
                }

                case 96: // EOF
                    if (new SshReader(message, 1).UInt32() == ChannelId)
                        _eof = true;
                    break;

                case 97: // CLOSE
                    if (new SshReader(message, 1).UInt32() == ChannelId)
                        _closed = true;
                    break;

                case 98: // CHANNEL_REQUEST
                {
                    var reader = new SshReader(message, 1);
                    if (reader.UInt32() != ChannelId)
                        break;
                    var request = reader.Text();
                    var wantReply = reader.Bool();
                    var known = request == "exit-status";
                    if (known)
                        _exitCode = (int)reader.UInt32();

                    if (wantReply)
                        _transport.WriteMessage(new SshWriter().Byte(known ? (byte)99 : (byte)100).UInt32(_remoteChannel).ToArray(), _token);
                    break;
                }

                default:
                    break;
            }
        }

        private void ReplenishWindow(int consumed)
        {
            uint adjust;
            if ((uint)consumed >= _localWindowLeft)
                _localWindowLeft = 0;
            else
                _localWindowLeft -= (uint)consumed;
            if (_localWindowLeft >= LocalWindowSize / 2)
                return;
            adjust = LocalWindowSize - _localWindowLeft;
            _localWindowLeft = LocalWindowSize;

            _transport.WriteMessage(new SshWriter().Byte(93).UInt32(_remoteChannel).UInt32(adjust).ToArray(), _token);
        }

        private void SendClose()
        {
            try
            {
                _transport.WriteMessage(new SshWriter().Byte(97).UInt32(_remoteChannel).ToArray(), _token);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SshException)
            {
                // 通道可能已经没了
            }
        }
    }
}
