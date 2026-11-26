using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;

namespace AudioBridge
{
    // IAudioRenderClient is the only extra interface needed for playback.
    // All other WASAPI interop types live in WasapiLoopback.cs.
    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint NumFramesRequested, out IntPtr ppData);
        [PreserveSig] int ReleaseBuffer(uint NumFramesWritten, uint dwFlags);
    }

    /// <summary>
    /// Plays 48 kHz / 16-bit / stereo PCM (what the phone sends) on the default Windows output
    /// device. Shared mode; Windows converts to the device's own format.
    /// </summary>
    public sealed class WasapiPlayback : IDisposable
    {
        private static readonly Guid IID_IAudioClient =
            new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioRenderClient =
            new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");

        private const int AUDCLNT_SHAREMODE_SHARED = 0;
        private const int CLSCTX_ALL               = 23;
        private const int eRender                  = 0;

        // Shared mode only accepts the device's own mix format unless these flags are set.
        // Without them, Initialize() with 48 kHz/16-bit PCM fails (AUDCLNT_E_UNSUPPORTED_FORMAT)
        // on any device whose mix format is float or another sample rate, i.e. most devices.
        private const int AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM      = unchecked((int)0x80000000);
        private const int AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY = 0x08000000;

        private const int BytesPerFrame = 4; // stereo, 16-bit

        // Cap the queue at ~150 ms (15 packets of 10 ms). If the network delivers a burst, the
        // oldest audio is dropped so playback stays close to real time instead of drifting late.
        private const int MaxBacklogPackets = 15;
        private const int PrerollPackets    = 3;

        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);

        private IMMDevice?          _device;
        private IAudioClient?       _audioClient;
        private IAudioRenderClient? _renderClient;

        private Thread?       _thread;
        private volatile bool _running;

        private readonly ConcurrentQueue<byte[]> _pcmQueue = new();
        private int _backlogPackets;

        public event Action<string>? OnStatus;

        public void Start()
        {
            var enumerator = WasapiLoopback.CreateDeviceEnumerator();

            Marshal.ThrowExceptionForHR(
                enumerator.GetDefaultAudioEndpoint(eRender, 0, out _device));

            var iid = IID_IAudioClient;
            Marshal.ThrowExceptionForHR(
                _device!.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object audioObj));
            _audioClient = (IAudioClient)audioObj;

            var fmt = new WAVEFORMATEX
            {
                wFormatTag      = 1, // WAVE_FORMAT_PCM
                nChannels       = 2,
                nSamplesPerSec  = 48000,
                wBitsPerSample  = 16,
                nBlockAlign     = BytesPerFrame,
                nAvgBytesPerSec = 48000 * BytesPerFrame,
                cbSize          = 0,
            };

            IntPtr fmtPtr = Marshal.AllocCoTaskMem(Marshal.SizeOf<WAVEFORMATEX>());
            Marshal.StructureToPtr(fmt, fmtPtr, false);
            try
            {
                // 60 ms device buffer: room for network jitter without an audible delay.
                Marshal.ThrowExceptionForHR(_audioClient.Initialize(
                    AUDCLNT_SHAREMODE_SHARED,
                    AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY,
                    600_000L, 0L, fmtPtr, IntPtr.Zero));
            }
            finally
            {
                Marshal.FreeCoTaskMem(fmtPtr);
            }

            iid = IID_IAudioRenderClient;
            Marshal.ThrowExceptionForHR(_audioClient.GetService(ref iid, out object renderObj));
            _renderClient = (IAudioRenderClient)renderObj;

            Marshal.ThrowExceptionForHR(_audioClient.Start());
            _running = true;
            _thread  = new Thread(RenderLoop) { IsBackground = true, Name = "WasapiRender" };
            _thread.Start();

            OnStatus?.Invoke("Playback ready: 48000 Hz, 2 ch, 16-bit");
        }

        private void RenderLoop()
        {
            byte[]? chunk = null;
            int offset = 0;
            bool primed = false;
            var waiting = new System.Diagnostics.Stopwatch();

            // The default Windows timer tick is ~15.6 ms; ask for 1 ms so Sleep(5) really is ~5 ms.
            timeBeginPeriod(1);
            try
            {
                Marshal.ThrowExceptionForHR(_audioClient!.GetBufferSize(out uint bufferFrames));

                while (_running)
                {
                    Thread.Sleep(5);

                    Marshal.ThrowExceptionForHR(_audioClient.GetCurrentPadding(out uint padding));
                    uint availableFrames = bufferFrames - padding;
                    if (availableFrames == 0) continue;

                    // Nothing queued: write nothing. The audio engine plays silence by itself, and
                    // (unlike zero-filling) that does not push the real audio further into the future.
                    bool chunkDone = chunk == null || offset >= chunk.Length;
                    if (chunkDone && _pcmQueue.IsEmpty)
                    {
                        primed = false;
                        continue;
                    }

                    // After running dry, collect a small cushion (~30 ms, or whatever arrived within
                    // 40 ms) before playing again, so ordinary network jitter doesn't cause clicks.
                    if (!primed)
                    {
                        if (!waiting.IsRunning) waiting.Restart();
                        if (Volatile.Read(ref _backlogPackets) < PrerollPackets && waiting.ElapsedMilliseconds < 40)
                            continue;
                        waiting.Reset();
                        primed = true;
                    }

                    Marshal.ThrowExceptionForHR(_renderClient!.GetBuffer(availableFrames, out IntPtr dataPtr));

                    int bytesWanted = (int)availableFrames * BytesPerFrame;
                    int written = 0;
                    while (written < bytesWanted)
                    {
                        if (chunk == null || offset >= chunk.Length)
                        {
                            if (!_pcmQueue.TryDequeue(out chunk)) { chunk = null; break; }
                            offset = 0;
                            if (Interlocked.Decrement(ref _backlogPackets) < 0)
                                Interlocked.Exchange(ref _backlogPackets, 0);
                        }

                        int take = Math.Min(bytesWanted - written, chunk.Length - offset);
                        Marshal.Copy(chunk, offset, dataPtr + written, take);
                        offset  += take;
                        written += take;
                    }

                    // FeedPcm16 only queues whole frames, so 'written' is always a whole number of frames.
                    Marshal.ThrowExceptionForHR(_renderClient.ReleaseBuffer((uint)(written / BytesPerFrame), 0));
                }
            }
            catch (Exception ex)
            {
                // e.g. the output device was unplugged.
                if (_running)
                {
                    _running = false;
                    OnStatus?.Invoke($"Audio playback stopped: {ex.Message}");
                }
            }
            finally
            {
                timeEndPeriod(1);
            }
        }

        /// <summary>Queues decoded 16-bit stereo PCM for playback.</summary>
        public void FeedPcm16(byte[] pcm16)
        {
            if (pcm16 == null || !_running) return;

            int usable = pcm16.Length - (pcm16.Length % BytesPerFrame);
            if (usable == 0) return;
            if (usable != pcm16.Length) Array.Resize(ref pcm16, usable);

            _pcmQueue.Enqueue(pcm16);
            if (Interlocked.Increment(ref _backlogPackets) > MaxBacklogPackets)
            {
                if (_pcmQueue.TryDequeue(out _))
                    Interlocked.Decrement(ref _backlogPackets);
            }
        }

        public void Stop()
        {
            _running = false;
            _thread?.Join(800);
            try { _audioClient?.Stop(); } catch { }
            try { _audioClient?.Reset(); } catch { }
        }

        public void Dispose()
        {
            Stop();
            if (_renderClient != null) { Marshal.ReleaseComObject(_renderClient); _renderClient = null; }
            if (_audioClient  != null) { Marshal.ReleaseComObject(_audioClient);  _audioClient  = null; }
            if (_device       != null) { Marshal.ReleaseComObject(_device);       _device       = null; }

            while (_pcmQueue.TryDequeue(out _)) { }
            _backlogPackets = 0;
        }
    }
}
