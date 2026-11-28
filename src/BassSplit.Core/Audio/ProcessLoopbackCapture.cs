using System.Runtime.InteropServices;

namespace BassSplit.Audio;

/// <summary>
/// WASAPI process loopback: captures what every process renders EXCEPT one process tree (e.g. Discord),
/// before it reaches any endpoint. Passive like endpoint loopback: the source device is never opened
/// or changed. Same consumer surface as <see cref="LoopbackCapture"/> (stereo float into a ring on an
/// MMCSS thread).
///
/// Notes: Microsoft documents this API from build 20348, but it works on Windows 10 2004+ (OBS uses it).
/// Exclusive-mode streams bypass the audio engine and are never captured, so our own exclusive speaker
/// output can't feed back. Shared-mode output from this process would be, so the caller excludes... only
/// one tree can be excluded; see Pipeline for how a shared fallback is handled.
/// </summary>
internal sealed class ProcessLoopbackCapture : IRelayInput
{
    private static long BufferHns => long.TryParse(Environment.GetEnvironmentVariable("BASSSPLIT_PROC_BUFFER_HNS"), out var v) ? v : 1_000_000;

    private readonly IAudioClient _client;
    private readonly IAudioCaptureClient _capture;
    private readonly AutoResetEvent _event = new(false);
    private readonly StereoRing _ring;
    private readonly PipelineStats _stats;
    private readonly Action<Exception> _onFault;
    private readonly float[] _scratch;
    private Thread? _thread;
    private volatile bool _stop;
    private long _lastPacketTime;
    private int _lastPacketFrames;

    /// <summary>Every packet with its arrival time (relay diagnostics, Lab), on the capture thread.</summary>
    public PacketTap? Tap { get; set; }

    public ProcessLoopbackCapture(int excludedProcessId, int rate, PipelineStats stats, Action<Exception> onFault, bool includeInstead = false)
    {
        _stats = stats;
        _onFault = onFault;
        Format = new SampleFormat(NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(rate, 2));
        _client = Activate(excludedProcessId, includeInstead);

        var wfx = new WaveFormatEx
        {
            FormatTag = 3, Channels = 2, SamplesPerSec = rate, BitsPerSample = 32,
            BlockAlign = 8, AvgBytesPerSec = rate * 8, Size = 0,
        };
        IntPtr pf = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
        try
        {
            Marshal.StructureToPtr(wfx, pf, false);
            const uint flags = 0x00020000 /*LOOPBACK*/ | 0x00040000 /*EVENTCALLBACK*/ | 0x80000000 /*AUTOCONVERTPCM*/ | 0x08000000 /*SRC_DEFAULT_QUALITY*/;
            Check(_client.Initialize(0, flags, BufferHns, 0, pf, IntPtr.Zero), "Initialize");
        }
        finally { Marshal.FreeHGlobal(pf); }
        Check(_client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle()), "SetEventHandle");
        var iid = typeof(IAudioCaptureClient).GUID;
        Check(_client.GetService(ref iid, out object svc), "GetService");
        _capture = (IAudioCaptureClient)svc;
        uint bufferFrames = 0;
        _client.GetBufferSize(out bufferFrames);
        // GetBufferSize is not meaningful for process loopback (returned garbage with a real target pid).
        _scratch = new float[rate * 2]; // 1 s, far more than any packet
        _ring = new StereoRing(rate);
    }

    public SampleFormat Format { get; }
    /// <summary>Process loopback has no device period; packets follow the source endpoint's engine (10 ms here).</summary>
    public double DevicePeriodMs => 10;
    public StereoRing Ring => _ring;
    private int _peakBits;

    /// <summary>Peak level of the captured audio since the last call (linear, 0..1).</summary>
    public float TakePeak() => BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref _peakBits, 0));

    public long LastPacketTime => Interlocked.Read(ref _lastPacketTime);
    public int LastPacketFrames => Volatile.Read(ref _lastPacketFrames);

    public void Start()
    {
        _thread = new Thread(Run) { Name = "BassSplit.ProcCapture", IsBackground = true, Priority = ThreadPriority.Highest };
        Check(_client.Start(), "Start");
        _thread.Start();
    }

    private void Run()
    {
        var mmcss = Native.EnterMmcss();
        try
        {
            while (!_stop)
            {
                _event.WaitOne(20);
                if (_stop) break;
                while (true)
                {
                    Check(_capture.GetNextPacketSize(out uint next), "GetNextPacketSize");
                    if (next == 0) break;
                    Check(_capture.GetBuffer(out IntPtr p, out uint n, out uint flags, out _, out _), "GetBuffer");
                    int frames = (int)n;
                    long t = Native.Now100ns();
                    if (frames > 0)
                    {
                        if (_lastPacketTime > 0)
                        {
                            double gapMs = (t - _lastPacketTime) / 10_000.0;
                            if (gapMs > 2.5 * DevicePeriodMs && gapMs < 200) _stats.Log($"capture gap {gapMs:F1} ms");
                            if (gapMs < 200 && gapMs > _stats.MaxPacketGapMs) _stats.MaxPacketGapMs = gapMs;
                        }
                        if ((flags & 1) != 0)
                        {
                            _stats.Discontinuities++;
                            _stats.Log($"capture discontinuity flag ({frames} frames)");
                        }
                        var dst = _scratch.AsSpan(0, Math.Min(frames * 2, _scratch.Length));
                        if ((flags & 2) != 0) dst.Clear();
                        else Format.ToStereo(p, dst, dst.Length / 2);
                        frames = dst.Length / 2;
                    }
                    _capture.ReleaseBuffer(n);
                    if (frames <= 0) continue;
                    Tap?.Invoke(_scratch.AsSpan(0, frames * 2), t);
                    float pk = 0;
                    for (int i = 0; i < frames * 2; i++) { float v = Math.Abs(_scratch[i]); if (v > pk) pk = v; }
                    if (pk > BitConverter.Int32BitsToSingle(Volatile.Read(ref _peakBits))) Volatile.Write(ref _peakBits, BitConverter.SingleToInt32Bits(pk));
                    if (_ring.Free >= frames)
                    {
                        var a = _ring.GetWriteSpan(frames, out var b);
                        _scratch.AsSpan(0, a.Length).CopyTo(a);
                        if (b.Length > 0) _scratch.AsSpan(a.Length, b.Length).CopyTo(b);
                        _ring.CommitWrite(frames);
                    }
                    Volatile.Write(ref _lastPacketFrames, frames);
                    Interlocked.Exchange(ref _lastPacketTime, Native.Now100ns());
                }
            }
        }
        catch (Exception ex)
        {
            if (!_stop) _onFault(ex);
        }
        finally
        {
            Native.LeaveMmcss(mmcss);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _event.Set();
        if (_thread != null && _thread != Thread.CurrentThread) _thread.Join(1000);
        try { _client.Stop(); } catch { }
        try { Marshal.FinalReleaseComObject(_capture); } catch { }
        try { Marshal.FinalReleaseComObject(_client); } catch { }
        _event.Dispose();
    }

    private static void Check(int hr, string what)
    {
        if (hr < 0) throw new COMException($"Process loopback {what} failed (0x{(uint)hr:X8})", hr);
    }

    // ---------- activation ----------

    private static IAudioClient Activate(int excludedProcessId, bool include)
    {
        var p = new ActivationParams { ActivationType = 1, TargetProcessId = (uint)excludedProcessId, Mode = include ? 0 : 1 /* 1 = exclude tree */ };
        int size = Marshal.SizeOf<ActivationParams>();
        IntPtr blob = Marshal.AllocHGlobal(size);
        IntPtr pv = Marshal.AllocHGlobal(24);
        try
        {
            Marshal.StructureToPtr(p, blob, false);
            // PROPVARIANT { VT_BLOB (65), reserved x3, BLOB { cbSize, pBlobData } }
            for (int i = 0; i < 24; i++) Marshal.WriteByte(pv, i, 0);
            Marshal.WriteInt16(pv, 0, 65);
            Marshal.WriteInt32(pv, 8, size);
            Marshal.WriteIntPtr(pv, 16, blob);
            var handler = new Completion();
            var iid = typeof(IAudioClient).GUID;
            int hr = ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref iid, pv, handler, out var op);
            if (hr < 0) throw new COMException($"Process loopback activation failed (0x{(uint)hr:X8})", hr);
            if (!handler.Done.Wait(3000)) throw new TimeoutException("Process loopback activation timed out.");
            try
            {
                Check(op.GetActivateResult(out int activateHr, out object iface), "GetActivateResult");
                Check(activateHr, "activation");
                return (IAudioClient)iface;
            }
            finally
            {
                // The operation holds a reference to the client; left to the GC, later activations in this
                // process failed with E_UNEXPECTED.
                Marshal.FinalReleaseComObject(op);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(pv);
            Marshal.FreeHGlobal(blob);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationParams { public int ActivationType; public uint TargetProcessId; public int Mode; }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatEx
    {
        public ushort FormatTag, Channels;
        public int SamplesPerSec, AvgBytesPerSec;
        public ushort BlockAlign, BitsPerSample, Size;
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        ref Guid riid, IntPtr activationParams, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

    private sealed class Completion : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly ManualResetEventSlim Done = new(false);
        public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op) { Done.Set(); return 0; } // op is released by the caller (FinalRelease)
    }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        [PreserveSig] int ActivateCompleted(IActivateAudioInterfaceAsyncOperation op);
    }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        [PreserveSig] int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, IntPtr sessionGuid);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint padding);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
