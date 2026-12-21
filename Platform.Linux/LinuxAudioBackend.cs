using System.Diagnostics;
using System.IO;
using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// Linux 声音输出后端:借本机的 paplay(PulseAudio/PipeWire)或 aplay(ALSA)播原始 PCM。
/// 子进程的 stdin 管道容量有限,RDP 读线程不能直接写,所以每次 Write 只把数据入队,
/// 由一条后台写线程慢慢灌进管道。
/// </summary>
internal sealed class LinuxAudioBackend : IAudioBackend
{
    public bool IsAvailable => OperatingSystem.IsLinux() && FindTool() is not null;

    public IAudioStream? Open(int sampleRate, int channels, int bitsPerSample)
    {
        if (sampleRate <= 0 || channels <= 0 || bitsPerSample <= 0)
            return null;

        var tool = FindTool();
        if (tool is null)
            return null;

        try
        {
            return new ProcessAudioStream(tool, sampleRate, channels, bitsPerSample);
        }
        catch
        {
            // 没有声卡/守护进程没起等:返回 null,协议层丢弃音频但会话继续
            return null;
        }
    }

    private static string? FindTool()
    {
        foreach (var name in new[] { "paplay", "aplay" })
        {
            if (FindInPath(name) is { } path)
                return path;
        }
        return null;
    }

    private static string? FindInPath(string name)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // 个别 PATH 项不合法,跳过继续找。
            }
        }
        return null;
    }

    private sealed class ProcessAudioStream : IAudioStream
    {
        /// <summary>排队上限(毫秒):超过就丢新块(与协议层的积压保护双保险)。</summary>
        private const int MaxQueuedMs = 2000;

        private readonly Process _process;
        private readonly Thread _writer;
        private readonly object _lock = new();
        private readonly Queue<byte[]> _queue = new();
        private readonly AutoResetEvent _signal = new(false);
        private readonly long _bytesPerSecond;
        private int _queuedBytes;
        private bool _stopping;
        private bool _disposed;

        public ProcessAudioStream(string tool, int sampleRate, int channels, int bitsPerSample)
        {
            _bytesPerSecond = (long)sampleRate * channels * bitsPerSample / 8;

            var start = new ProcessStartInfo
            {
                FileName = tool,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (Path.GetFileName(tool) == "paplay")
            {
                start.ArgumentList.Add("--raw");
                start.ArgumentList.Add("--format=s16le");
                start.ArgumentList.Add($"--rate={sampleRate}");
                start.ArgumentList.Add($"--channels={channels}");
            }
            else
            {
                start.ArgumentList.Add("-q");
                start.ArgumentList.Add("-t");
                start.ArgumentList.Add("raw");
                start.ArgumentList.Add("-f");
                start.ArgumentList.Add("S16_LE");
                start.ArgumentList.Add("-r");
                start.ArgumentList.Add(sampleRate.ToString());
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add(channels.ToString());
            }

            var process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} 启动失败");
            _process = process;
            _writer = new Thread(WriterLoop) { IsBackground = true, Name = "rdpsnd-audio" };
            _writer.Start();
        }

        public int QueuedBytes
        {
            get
            {
                lock (_lock)
                    return _queuedBytes;
            }
        }

        public int Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
                return 0;
            if (offset < 0 || count > buffer.Length - offset)
                throw new ArgumentOutOfRangeException(nameof(count));

            var copy = new byte[count];
            Buffer.BlockCopy(buffer, offset, copy, 0, count);

            lock (_lock)
            {
                if (_disposed || _stopping)
                    return -1;
                if (_bytesPerSecond > 0 && (long)(_queuedBytes + count) * 1000 > _bytesPerSecond * MaxQueuedMs)
                    return -1;
                _queue.Enqueue(copy);
                _queuedBytes += count;
                _signal.Set();
                return (int)((long)_queuedBytes * 1000 / Math.Max(1, _bytesPerSecond));
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                _queue.Clear();
                _queuedBytes = 0;
            }
        }

        private void WriterLoop()
        {
            try
            {
                var stdin = _process.StandardInput.BaseStream;
                while (true)
                {
                    byte[]? chunk;
                    lock (_lock)
                    {
                        if (_queue.Count == 0)
                        {
                            if (_stopping)
                                return;
                            chunk = null;
                        }
                        else
                        {
                            chunk = _queue.Dequeue();
                            _queuedBytes -= chunk.Length;
                            if (_queuedBytes < 0)
                                _queuedBytes = 0;
                        }
                    }

                    if (chunk is null)
                    {
                        _signal.WaitOne(200);
                        continue;
                    }

                    stdin.Write(chunk, 0, chunk.Length);
                    stdin.Flush();
                }
            }
            catch
            {
                // 播放工具退出/管道断开:写线程结束,后续 Write 由上层丢弃
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _stopping = true;
                _queue.Clear();
                _queuedBytes = 0;
            }
            _signal.Set();

            if (_writer.IsAlive && _writer != Thread.CurrentThread)
                _writer.Join(500);

            try
            {
                _process.StandardInput.Close();
            }
            catch
            {
                // 管道可能已断
            }

            try
            {
                if (!_process.WaitForExit(300))
                    _process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程可能已退出
            }

            _process.Dispose();
            _signal.Dispose();
        }
    }
}
