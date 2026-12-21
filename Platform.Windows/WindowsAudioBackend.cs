using System.Runtime.InteropServices;
using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// Windows 声音输出后端:直接调 winmm 的 waveOut 系列,输出到默认设备(WAVE_MAPPER)。
/// 每个音频流把 PCM 复制到非托管缓冲里排队播放;播完的回调只登记完成,
/// 实际的 unprepare/释放留到下次 Write/Reset/Dispose 做,不在驱动线程里折腾内存。
/// </summary>
internal sealed class WindowsAudioBackend : IAudioBackend
{
    public bool IsAvailable => OperatingSystem.IsWindows();

    public IAudioStream? Open(int sampleRate, int channels, int bitsPerSample)
    {
        if (!IsAvailable)
            return null;
        try
        {
            return new WaveOutStream(sampleRate, channels, bitsPerSample);
        }
        catch
        {
            // 没有声卡/设备被独占等:返回 null,协议层丢弃音频但会话继续
            return null;
        }
    }

    private sealed class WaveOutStream : IAudioStream
    {
        private const uint WaveMapper = 0xFFFFFFFF;
        private const uint CallbackFunction = 0x00030000;
        private const uint MessageDone = 0x0001; // WOM_DONE
        private const int MaxQueuedMs = 3000;

        private static readonly int HeaderSize = Marshal.SizeOf<WaveHdr>();

        private readonly IntPtr _handle;
        private readonly object _lock = new();
        private readonly object _doneLock = new();
        private readonly Queue<IntPtr> _done = new();
        private readonly Dictionary<IntPtr, Buffer> _buffers = new();
        private readonly WaveCallback _callback;
        private readonly int _bytesPerSecond;
        private int _queuedBytes;
        private bool _disposed;

        private sealed class Buffer
        {
            public IntPtr Data;
            public IntPtr Header;
            public int Length;
        }

        public WaveOutStream(int sampleRate, int channels, int bitsPerSample)
        {
            if (sampleRate <= 0 || channels <= 0 || bitsPerSample <= 0)
                throw new ArgumentException("音频格式无效");
            var blockAlign = channels * bitsPerSample / 8;
            _bytesPerSecond = sampleRate * blockAlign;
            if (blockAlign <= 0 || _bytesPerSecond <= 0)
                throw new ArgumentException("音频格式无效");

            var format = new WaveFormatEx
            {
                wFormatTag = 1, // WAVE_FORMAT_PCM
                nChannels = (ushort)channels,
                nSamplesPerSec = (uint)sampleRate,
                nAvgBytesPerSec = (uint)_bytesPerSecond,
                nBlockAlign = (ushort)blockAlign,
                wBitsPerSample = (ushort)bitsPerSample,
                cbSize = 0,
            };

            _callback = OnDone;
            var rc = waveOutOpen(out _handle, WaveMapper, ref format,
                Marshal.GetFunctionPointerForDelegate(_callback), IntPtr.Zero, CallbackFunction);
            if (rc != 0)
                throw new InvalidOperationException($"waveOutOpen 失败(0x{rc:X})");
        }

        public int QueuedBytes
        {
            get
            {
                lock (_lock)
                {
                    ReapDone();
                    return _queuedBytes;
                }
            }
        }

        public int Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
                return 0;
            if (offset < 0 || count > buffer.Length - offset)
                throw new ArgumentOutOfRangeException(nameof(count));

            lock (_lock)
            {
                if (_disposed)
                    return -1;
                ReapDone();

                // 已经排在设备里的音频超过 3 秒就不再往里塞,免得漂移越积越大。
                if ((long)_queuedBytes * 1000 >= (long)_bytesPerSecond * MaxQueuedMs)
                    return -1;

                var data = Marshal.AllocHGlobal(count);
                Marshal.Copy(buffer, offset, data, count);
                var header = Marshal.AllocHGlobal(HeaderSize);
                var hdr = new WaveHdr
                {
                    lpData = data,
                    dwBufferLength = (uint)count,
                };
                Marshal.StructureToPtr(hdr, header, false);

                if (waveOutPrepareHeader(_handle, header, HeaderSize) != 0 ||
                    waveOutWrite(_handle, header, HeaderSize) != 0)
                {
                    waveOutUnprepareHeader(_handle, header, HeaderSize);
                    Marshal.FreeHGlobal(data);
                    Marshal.FreeHGlobal(header);
                    return -1;
                }

                _buffers[header] = new Buffer { Data = data, Header = header, Length = count };
                _queuedBytes += count;

                // 返回排队音频的预估延迟(毫秒):服务端用它估算渲染延迟。
                return (int)((long)_queuedBytes * 1000 / _bytesPerSecond);
            }
        }

        public void Reset()
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                waveOutReset(_handle);
                ReapAll();
            }
        }

        public void Dispose()
        {
            lock (_lock)
            {
                if (_disposed)
                    return;
                _disposed = true;
                waveOutReset(_handle);
                ReapAll();
                waveOutClose(_handle);
            }
            GC.KeepAlive(_callback);
        }

        private void OnDone(IntPtr hwo, uint msg, IntPtr instance, IntPtr param1, IntPtr param2)
        {
            if (msg != MessageDone || param1 == IntPtr.Zero)
                return;
            // 驱动线程回调:只登记,不碰 _lock(Dispose 持 _lock 调 waveOutReset 时可能在等回调返回)。
            lock (_doneLock)
                _done.Enqueue(param1);
        }

        private void ReapDone()
        {
            while (true)
            {
                IntPtr header;
                lock (_doneLock)
                {
                    if (_done.Count == 0)
                        break;
                    header = _done.Dequeue();
                }

                if (!_buffers.Remove(header, out var buffer))
                    continue;
                waveOutUnprepareHeader(_handle, header, HeaderSize);
                Marshal.FreeHGlobal(buffer.Data);
                Marshal.FreeHGlobal(buffer.Header);
                _queuedBytes -= buffer.Length;
                if (_queuedBytes < 0)
                    _queuedBytes = 0;
            }
        }

        private void ReapAll()
        {
            lock (_doneLock)
                _done.Clear();
            foreach (var buffer in _buffers.Values)
            {
                waveOutUnprepareHeader(_handle, buffer.Header, HeaderSize);
                Marshal.FreeHGlobal(buffer.Data);
                Marshal.FreeHGlobal(buffer.Header);
            }
            _buffers.Clear();
            _queuedBytes = 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveFormatEx
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WaveHdr
        {
            public IntPtr lpData;
            public uint dwBufferLength;
            public uint dwBytesRecorded;
            public IntPtr dwUser;
            public uint dwFlags;
            public uint dwLoops;
            public IntPtr lpNext;
            public IntPtr reserved;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate void WaveCallback(IntPtr hwo, uint msg, IntPtr instance, IntPtr param1, IntPtr param2);

        [DllImport("winmm.dll")]
        private static extern uint waveOutOpen(out IntPtr hwo, uint deviceId, ref WaveFormatEx format,
            IntPtr callback, IntPtr instance, uint openFlags);

        [DllImport("winmm.dll")]
        private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr header, int headerSize);

        [DllImport("winmm.dll")]
        private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr header, int headerSize);

        [DllImport("winmm.dll")]
        private static extern uint waveOutWrite(IntPtr hwo, IntPtr header, int headerSize);

        [DllImport("winmm.dll")]
        private static extern uint waveOutReset(IntPtr hwo);

        [DllImport("winmm.dll")]
        private static extern uint waveOutClose(IntPtr hwo);
    }
}
