using System.Runtime.InteropServices;
using NAudio.Wave;

namespace BassSplit.Audio;

/// <summary>
/// Event-driven WASAPI render stream on our own COM interop. Modes, in order of preference:
///  1. Exclusive (lowest latency: device minimum period, ~3 ms, no Windows mixer in the path)
///  2. Shared low-latency via IAudioClient3 (if the driver offers small shared periods)
///  3. Classic shared mode
/// Only ever opened on the speaker device; the source device is never opened for output.
/// </summary>
internal sealed class RenderStream : IDisposable
{
    private const int CLSCTX_ALL = 23;
    private const int SHARED = 0, EXCLUSIVE = 1;
    private const uint AUDCLNT_STREAMFLAGS_EVENTCALLBACK = 0x00040000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
    private const int AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED = unchecked((int)0x88890019);
    private static readonly Guid ClsidEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IID_IAudioClient3 = new("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42");
    private static readonly Guid IID_IAudioRenderClient = new("F294ACFC-3146-4483-A7BF-ADDCA7C260E2");
    private static readonly Guid SubtypePcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid SubtypeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    private readonly string _deviceId;
    private IAudioClient3 _client;
    private readonly IAudioRenderClient _render;

    public RenderStream(string deviceId, bool allowLowLatency, IntPtr eventHandle, bool tryExclusive = false)
    {
        _deviceId = deviceId;
        _client = Activate();
        Check(_client.GetMixFormat(out IntPtr mix));
        try
        {
            var mixWf = WaveFormat.MarshalFromPtr(mix);
            Check(_client.GetDevicePeriod(out long defaultHns, out long minHns));
            int rate = mixWf.SampleRate;

            int hrSm = _client.GetSharedModeEnginePeriod(mix, out uint smDefault, out uint smFund, out uint smMin, out _);
            if (hrSm == 0) { SharedMin = (int)smMin; SharedDefault = (int)smDefault; SharedFundamental = (int)smFund; }

            string? exclusiveError = null;
            if (tryExclusive)
            {
                exclusiveError = TryExclusive(mixWf, minHns, out var fmt);
                if (exclusiveError == null) { Format = fmt!; Exclusive = true; }
            }
            ExclusiveError = exclusiveError;

            if (!Exclusive)
            {
                if (tryExclusive) { Marshal.ReleaseComObject(_client); _client = Activate(); }
                Format = new SampleFormat(mixWf);
                bool done = false;
                if (allowLowLatency && hrSm == 0 && smMin < smDefault)
                {
                    if (_client.InitializeSharedAudioStream(AUDCLNT_STREAMFLAGS_EVENTCALLBACK, smMin, mix, IntPtr.Zero) == 0)
                    { PeriodFrames = (int)smMin; LowLatencyShared = true; done = true; }
                }
                if (!done)
                {
                    Check(_client.Initialize(SHARED, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, defaultHns * 3, 0, mix, IntPtr.Zero));
                    PeriodFrames = (int)Math.Round(defaultHns / 1e7 * rate);
                }
            }
        }
        finally { Marshal.FreeCoTaskMem(mix); }

        Check(_client.SetEventHandle(eventHandle));
        Check(_client.GetBufferSize(out uint bs));
        BufferSize = (int)bs;
        if (Exclusive) PeriodFrames = BufferSize; // exclusive event mode: the whole buffer each period
        Check(_client.GetStreamLatency(out long lat));
        StreamLatencyHns = lat;
        var riid = IID_IAudioRenderClient;
        Check(_client.GetService(ref riid, out object rc));
        _render = (IAudioRenderClient)rc;
    }

    public SampleFormat Format { get; private set; } = null!;
    public int PeriodFrames { get; private set; }
    public int BufferSize { get; }
    public long StreamLatencyHns { get; }
    public bool Exclusive { get; private set; }
    public bool LowLatencyShared { get; private set; }
    public string? ExclusiveError { get; private set; }
    public int SharedMin { get; }
    public int SharedDefault { get; }
    public int SharedFundamental { get; }

    public string Describe => Exclusive
        ? $"exclusive, {PeriodFrames * 1000.0 / Format.Rate:F2} ms period"
        : $"shared{(LowLatencyShared ? " low-latency" : "")}, {PeriodFrames * 1000.0 / Format.Rate:F2} ms period" +
          (ExclusiveError != null ? $" (exclusive refused: {ExclusiveError})" : "");

    public int Padding { get { Check(_client.GetCurrentPadding(out uint p)); return (int)p; } }

    public IntPtr GetBuffer(int frames) { Check(_render.GetBuffer((uint)frames, out IntPtr p)); return p; }
    public void Release(int frames, bool silent = false) => Check(_render.ReleaseBuffer((uint)frames, silent ? AUDCLNT_BUFFERFLAGS_SILENT : 0));
    public void Start() => Check(_client.Start());
    public void Stop() { try { _client.Stop(); } catch { } }
    /// <summary>Discards queued audio and rewinds the stream position to 0 (stream must be stopped).</summary>
    public void Reset() => Check(_client.Reset());

    private IAudioClock? _clock;
    private ulong _clockFreq;

    /// <summary>Stream position in frames that has been played, and the QPC time (100 ns) of that position.</summary>
    public bool TryGetClock(out double frames, out long qpc100ns)
    {
        frames = 0; qpc100ns = 0;
        if (_clock == null)
        {
            var iid = new Guid("CD63314F-3FBA-4a1b-812C-EF96358728E7");
            if (_client.GetService(ref iid, out object c) < 0) return false;
            _clock = (IAudioClock)c;
            if (_clock.GetFrequency(out _clockFreq) < 0 || _clockFreq == 0) return false;
        }
        if (_clock.GetPosition(out ulong pos, out ulong qpc) < 0) return false;
        frames = (double)pos * Format.Rate / _clockFreq;
        qpc100ns = (long)qpc;
        return true;
    }

    private ISimpleAudioVolume? _volume;

    /// <summary>
    /// Keeps this stream's session (what the Windows volume mixer shows) at 100 % and unmuted. Returns true if
    /// it had to correct it. Used by the relay, whose exact subtraction assumes unity gain.
    /// </summary>
    public bool PinSessionVolume()
    {
        if (_volume == null)
        {
            var iid = new Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8");
            if (_client.GetService(ref iid, out object v) < 0) return false;
            _volume = (ISimpleAudioVolume)v;
        }
        bool fixedIt = false;
        var ctx = Guid.Empty;
        if (_volume.GetMasterVolume(out float level) == 0 && level != 1f) { _volume.SetMasterVolume(1f, ref ctx); fixedIt = true; }
        if (_volume.GetMute(out int mute) == 0 && mute != 0) { _volume.SetMute(0, ref ctx); fixedIt = true; }
        return fixedIt;
    }

    private IAudioClient3 Activate()
    {
        // Created by CLSID (not via a ComImport class) so it doesn't collide with NAudio's RCW type.
        var en = (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(ClsidEnumerator, true)!)!;
        try
        {
            Check(en.GetDevice(_deviceId, out var dev));
            try
            {
                var iid = IID_IAudioClient3;
                Check(dev.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out object o));
                return (IAudioClient3)o;
            }
            finally { Marshal.ReleaseComObject(dev); }
        }
        finally { Marshal.ReleaseComObject(en); }
    }

    /// <summary>Negotiates a format and the minimum period in exclusive mode. Returns null on success.</summary>
    private string? TryExclusive(WaveFormat mix, long minHns, out SampleFormat? chosen)
    {
        chosen = null;
        int rate = mix.SampleRate, ch = Math.Max(2, Math.Min(mix.Channels, 2));
        var candidates = new (Guid sub, int bits, int valid)[]
        {
            (SubtypeFloat, 32, 32), (SubtypePcm, 32, 32), (SubtypePcm, 32, 24), (SubtypePcm, 24, 24), (SubtypePcm, 16, 16),
        };
        string last = "no format accepted";
        foreach (var c in candidates)
        {
            IntPtr wfx = MakeFormat(rate, ch, c.bits, c.valid, c.sub);
            try
            {
                int hr = _client.IsFormatSupported(EXCLUSIVE, wfx, out IntPtr closest);
                if (closest != IntPtr.Zero) Marshal.FreeCoTaskMem(closest);
                if ((uint)hr == 0x8889000E) return "exclusive mode not allowed for this device (Sound settings > device > Advanced)";
                if (hr != 0 && (uint)hr != 0x8889000A) { last = $"format 0x{hr:X8}"; continue; }

                long period = minHns;
                hr = _client.Initialize(EXCLUSIVE, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, period, period, wfx, IntPtr.Zero);
                // A shared stream we just closed is released asynchronously by the audio service:
                // "in use" right after a restart usually clears within a few hundred ms.
                for (int retry = 0; (uint)hr == 0x8889000A && retry < 6; retry++)
                {
                    Marshal.ReleaseComObject(_client);
                    Thread.Sleep(200);
                    _client = Activate();
                    hr = _client.Initialize(EXCLUSIVE, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, period, period, wfx, IntPtr.Zero);
                }
                if (hr == AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED)
                {
                    Check(_client.GetBufferSize(out uint frames));
                    period = (long)(1e7 * frames / rate + 0.5);
                    Marshal.ReleaseComObject(_client);
                    _client = Activate();
                    hr = _client.Initialize(EXCLUSIVE, AUDCLNT_STREAMFLAGS_EVENTCALLBACK, period, period, wfx, IntPtr.Zero);
                }
                if (hr != 0)
                {
                    last = $"0x{hr:X8}";
                    Marshal.ReleaseComObject(_client);
                    _client = Activate();
                    if ((uint)hr is 0x8889000A or 0x8889000E) return last; // device in use / exclusive not allowed
                    continue;
                }
                chosen = new SampleFormat(WaveFormat.MarshalFromPtr(wfx));
                return null;
            }
            finally { Marshal.FreeHGlobal(wfx); }
        }
        return last;
    }

    private static IntPtr MakeFormat(int rate, int channels, int bits, int validBits, Guid sub)
    {
        // WAVEFORMATEXTENSIBLE (40 bytes)
        IntPtr p = Marshal.AllocHGlobal(40);
        short blockAlign = (short)(channels * bits / 8);
        Marshal.WriteInt16(p, 0, unchecked((short)0xFFFE));
        Marshal.WriteInt16(p, 2, (short)channels);
        Marshal.WriteInt32(p, 4, rate);
        Marshal.WriteInt32(p, 8, rate * blockAlign);
        Marshal.WriteInt16(p, 12, blockAlign);
        Marshal.WriteInt16(p, 14, (short)bits);
        Marshal.WriteInt16(p, 16, 22);
        Marshal.WriteInt16(p, 18, (short)validBits);
        Marshal.WriteInt32(p, 20, channels == 1 ? 0x4 : 0x3); // SPEAKER_FRONT_LEFT | SPEAKER_FRONT_RIGHT
        var g = sub.ToByteArray();
        Marshal.Copy(g, 0, p + 24, 16);
        return p;
    }

    private static void Check(int hr) { if (hr < 0) Marshal.ThrowExceptionForHR(hr); }

    public void Dispose()
    {
        Stop();
        try { if (_clock != null) Marshal.ReleaseComObject(_clock); } catch { }
        try { if (_volume != null) Marshal.ReleaseComObject(_volume); } catch { }
        try { Marshal.ReleaseComObject(_render); } catch { }
        try { Marshal.ReleaseComObject(_client); } catch { }
    }

    // ---- COM interop -------------------------------------------------------------------------

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("7ED4EE07-8E67-4CD4-8C1A-2B7A5987AD42"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient3
    {
        // IAudioClient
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
        // IAudioClient2
        [PreserveSig] int IsOffloadCapable(int category, out int capable);
        [PreserveSig] int SetClientProperties(IntPtr props);
        [PreserveSig] int GetBufferSizeLimits(IntPtr format, int eventDriven, out long min, out long max);
        // IAudioClient3
        [PreserveSig] int GetSharedModeEnginePeriod(IntPtr format, out uint defaultPeriod, out uint fundamentalPeriod, out uint minPeriod, out uint maxPeriod);
        [PreserveSig] int GetCurrentSharedModeEnginePeriod(out IntPtr format, out uint currentPeriod);
        [PreserveSig] int InitializeSharedAudioStream(uint streamFlags, uint periodInFrames, IntPtr format, IntPtr sessionGuid);
    }

    [ComImport, Guid("F294ACFC-3146-4483-A7BF-ADDCA7C260E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioRenderClient
    {
        [PreserveSig] int GetBuffer(uint frames, out IntPtr data);
        [PreserveSig] int ReleaseBuffer(uint frames, uint flags);
    }

    [ComImport, Guid("CD63314F-3FBA-4a1b-812C-EF96358728E7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClock
    {
        [PreserveSig] int GetFrequency(out ulong frequency);
        [PreserveSig] int GetPosition(out ulong position, out ulong qpcPosition);
        [PreserveSig] int GetCharacteristics(out uint characteristics);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute(int mute, ref Guid context);
        [PreserveSig] int GetMute(out int mute);
    }
}
