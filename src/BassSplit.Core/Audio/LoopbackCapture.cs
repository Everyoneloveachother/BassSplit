using NAudio.CoreAudioApi;

namespace BassSplit.Audio;

/// <summary>
/// WASAPI shared-mode loopback capture of a render endpoint. Passive: it only reads the
/// endpoint's mix; the source device's own stream, format, and volume are never touched.
/// Writes stereo float into the ring on a dedicated MMCSS thread.
/// </summary>
internal sealed class LoopbackCapture : IRelayInput
{
    private const long BufferHns = 1_000_000; // 100 ms capture buffer: headroom only, adds no latency

    private readonly AudioClient _client;
    private readonly AudioCaptureClient _capture;
    private readonly AutoResetEvent _event = new(false);
    private readonly StereoRing _ring;
    private readonly PipelineStats _stats;
    private readonly Action<Exception> _onFault;
    private readonly float[] _scratch;
    private Thread? _thread;
    private volatile bool _stop;

    // Read by the render thread for level estimation.
    private long _lastPacketTime;   // Native.Now100ns() when the last packet was taken
    private int _lastPacketFrames;
    private long _index;            // frames captured since start (alignment reference for the relay)

    /// <summary>Set by the pipeline while an app relay runs: its samples are subtracted from every packet.</summary>
    public volatile AppRelay.Tap? Relay;

    /// <summary>Relay input use: every packet goes here, and its peak is tracked (see <see cref="TakePeak"/>).</summary>
    public PacketTap? Tap { get; set; }
    public bool TrackPeak { get; init; }
    private int _peakBits;

    public float TakePeak() => BitConverter.Int32BitsToSingle(Interlocked.Exchange(ref _peakBits, 0));

    public LoopbackCapture(MMDevice device, PipelineStats stats, Action<Exception> onFault)
    {
        _stats = stats;
        _onFault = onFault;
        _client = device.AudioClient;
        Format = new SampleFormat(_client.MixFormat);
        _ring = new StereoRing(Format.Rate); // ~1 s of headroom
        _client.Initialize(AudioClientShareMode.Shared,
            AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback,
            BufferHns, 0, _client.MixFormat, Guid.Empty);
        _client.SetEventHandle(_event.SafeWaitHandle.DangerousGetHandle());
        _capture = _client.AudioCaptureClient;
        _scratch = new float[_client.BufferSize * 2 + 16];
        DevicePeriodMs = _client.DefaultDevicePeriod / 10_000.0;
    }

    public SampleFormat Format { get; }
    public double DevicePeriodMs { get; }
    public StereoRing Ring => _ring;

    public long LastPacketTime => Interlocked.Read(ref _lastPacketTime);
    public int LastPacketFrames => Volatile.Read(ref _lastPacketFrames);

    public void Start()
    {
        _thread = new Thread(Run) { Name = "BassSplit.Capture", IsBackground = true, Priority = ThreadPriority.Highest };
        _client.Start();
        _thread.Start();
    }

    private void Run()
    {
        var mmcss = Native.EnterMmcss();
        try
        {
            while (!_stop)
            {
                // Event normally fires every device period; the timeout also covers builds where
                // loopback events are not signalled while the endpoint is idle.
                _event.WaitOne(20);
                if (_stop) break;
                int next;
                while ((next = _capture.GetNextPacketSize()) > 0)
                {
                    IntPtr p = _capture.GetBuffer(out int frames, out var flags, out _, out long qpc);
                    if (frames > 0)
                    {
                        long t = Native.Now100ns();
                        if (_lastPacketTime > 0)
                        {
                            double gapMs = (t - _lastPacketTime) / 10_000.0;
                            if (gapMs > 2.5 * DevicePeriodMs && gapMs < 200) _stats.Log($"capture gap {gapMs:F1} ms");
                            if (gapMs < 200 && gapMs > _stats.MaxPacketGapMs) _stats.MaxPacketGapMs = gapMs;
                        }
                        if ((flags & AudioClientBufferFlags.DataDiscontinuity) != 0)
                        {
                            Relay?.Invalidate(); // frames were lost: the relay offset changed
                            _stats.Discontinuities++;
                            _stats.Log($"capture discontinuity flag ({frames} frames, {((flags & AudioClientBufferFlags.Silent) != 0 ? "silent" : "audio")})");
                        }
                        var dst = _scratch.AsSpan(0, frames * 2);
                        if ((flags & AudioClientBufferFlags.Silent) != 0) dst.Clear();
                        else Format.ToStereo(p, dst, frames);
                        // Remove the relayed app (Discord) exactly; the K7 mix is a plain float sum.
                        Relay?.Subtract(dst, frames, _index, qpc);
                        _index += frames;
                        Tap?.Invoke(dst, t);
                        if (TrackPeak)
                        {
                            float pk = 0;
                            foreach (float v in dst) { float m = Math.Abs(v); if (m > pk) pk = m; }
                            if (pk > BitConverter.Int32BitsToSingle(Volatile.Read(ref _peakBits))) Volatile.Write(ref _peakBits, BitConverter.SingleToInt32Bits(pk));
                        }
                    }
                    _capture.ReleaseBuffer(frames);
                    if (frames <= 0) continue;

                    if (_ring.Free >= frames)
                    {
                        var a = _ring.GetWriteSpan(frames, out var b);
                        _scratch.AsSpan(0, a.Length).CopyTo(a);
                        if (b.Length > 0) _scratch.AsSpan(a.Length, b.Length).CopyTo(b);
                        _ring.CommitWrite(frames);
                    }
                    // else: consumer is far behind (stalled); dropping is the right thing and the
                    // render side will resync on its own.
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
        try { _capture.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
        _event.Dispose();
    }
}
