using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace BassSplit.Audio;

/// <summary>
/// Owns the pipeline lifecycle on its own MTA thread. Starts it when devices are present and the
/// mode is not Off, and rebuilds it after any fault (unplug, format change, audio service restart)
/// or relevant device notification. Never throws to the caller.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    private static readonly Guid DeviceFormatKey = new("f19f064d-082c-4e27-bc73-6882a1bb8e4c");

    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _lock = new();
    private volatile bool _shutdown;
    private volatile bool _restart;
    private long _restartAtTicks;          // debounce for notification bursts
    private DeviceRef? _source, _output;
    private Pipeline? _pipeline;
    private double _initialDriftPpm;
    private EngineStatus _status = new(EngineState.Off, "Off", null, null, null);

    public AudioEngine(double initialDriftPpm = 0, SplitMode initialMode = SplitMode.Bass)
    {
        _initialDriftPpm = initialDriftPpm;
        Params.Mode = (int)initialMode;
        _onSourceVolume = _ => _wake.Set(); // a volume change on the source: update the relay gain now
        _thread = new Thread(Run) { Name = "BassSplit.Supervisor", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public EngineParams Params { get; } = new();

    /// <summary>Raised on the supervisor thread whenever the state changes.</summary>
    public event Action<EngineStatus>? StatusChanged;

    public EngineStatus Status { get { lock (_lock) return _status; } }

    /// <summary>Latest learned clock offset (persist it so the next start converges instantly).</summary>
    public double LearnedDriftPpm => _pipeline?.LearnedDriftPpm ?? _initialDriftPpm;

    public void SetDevices(DeviceRef? source, DeviceRef? output)
    {
        lock (_lock) { _source = source; _output = output; }
        RequestRestart(0);
    }

    private volatile bool _exclusive = true;

    /// <summary>Open the speaker device in exclusive mode (lowest latency); falls back to shared if refused.</summary>
    public bool ExclusiveOutput
    {
        get => _exclusive;
        set { if (_exclusive == value) return; _exclusive = value; RequestRestart(0); }
    }

    public void SetMode(SplitMode mode)
    {
        Params.Mode = (int)mode;
        _wake.Set();
    }

    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _log = new();

    /// <summary>Engine-level history (state changes, device notifications) that survives pipeline restarts.</summary>
    public string[] History => _log.ToArray();
    private long _historyCount;
    public long HistoryCount => Interlocked.Read(ref _historyCount);

    private void Log(string what)
    {
        Interlocked.Increment(ref _historyCount);
        _log.Enqueue($"{EventStamp.Now()} {what}");
        while (_log.Count > 80) _log.TryDequeue(out _);
    }

    private void RequestRestart(int delayMs, string? why = null)
    {
        if (why != null) Log($"notify: {why}");
        Interlocked.Exchange(ref _restartAtTicks, Environment.TickCount64 + delayMs);
        _restart = true;
        _wake.Set();
    }

    private void Publish(EngineState s, string msg, PipelineStats? stats = null)
    {
        EngineStatus st;
        lock (_lock)
        {
            st = new EngineStatus(s, msg, _source?.Display, _output?.Display, stats);
            if (_status.State == st.State && _status.Message == st.Message && ReferenceEquals(_status.Stats, stats)) return;
            _status = st;
        }
        Log($"engine {s}: {msg}");
        try { StatusChanged?.Invoke(st); } catch { }
    }

    private void Run()
    {
        MMDeviceEnumerator? en = null;
        Notifier? notifier = null;
        long nextAttempt = 0;
        string lastError = "";
        try
        {
            en = new MMDeviceEnumerator();
            notifier = new Notifier(this);
            en.RegisterEndpointNotificationCallback(notifier);
        }
        catch (Exception ex)
        {
            lastError = ex.Message;
        }

        while (!_shutdown)
        {
            bool wantRun = Params.SplitMode != SplitMode.Off;

            if (_pipeline != null)
            {
                bool restartDue = _restart && Environment.TickCount64 >= Interlocked.Read(ref _restartAtTicks);
                if (!wantRun || restartDue || _pipeline.Fault != null)
                {
                    if (!wantRun) Thread.Sleep(80); // let the gain ramp reach zero before releasing the device
                    var fault = _pipeline.Fault;
                    _initialDriftPpm = _pipeline.LearnedDriftPpm;
                    _pipeline.Dispose();
                    _pipeline = null;
                    if (restartDue) _restart = false;
                    if (fault != null)
                    {
                        lastError = Describe(fault);
                        nextAttempt = Environment.TickCount64 + 500;
                        Publish(EngineState.Waiting, $"Restarting: {lastError}");
                    }
                    else
                    {
                        nextAttempt = 0;
                    }
                    continue;
                }
            }
            else if (wantRun)
            {
                if (_restart && Environment.TickCount64 >= Interlocked.Read(ref _restartAtTicks)) { _restart = false; nextAttempt = 0; }
                if (Environment.TickCount64 >= nextAttempt)
                {
                    TryStart(ref en, ref notifier, ref lastError);
                    if (_pipeline == null) nextAttempt = Environment.TickCount64 + 2000;
                }
            }
            else
            {
                _restart = false;
                Publish(EngineState.Off, "Off");
            }

            ManageRelay(en);
            _wake.WaitOne(_pipeline != null || !wantRun ? 250 : 500);
        }

        DropRelay(null);
        _scanner?.Dispose();
        _pipeline?.Dispose();
        _pipeline = null;
        if (en != null && notifier != null) { try { en.UnregisterEndpointNotificationCallback(notifier); } catch { } }
        en?.Dispose();
        Publish(EngineState.Off, "Stopped");
    }

    private void TryStart(ref MMDeviceEnumerator? en, ref Notifier? notifier, ref string lastError)
    {
        DeviceRef? srcRef, outRef;
        lock (_lock) { srcRef = _source; outRef = _output; }
        if (srcRef == null || outRef == null) { Publish(EngineState.Waiting, "Choose source and speaker devices in Settings."); return; }

        MMDevice? src = null, dst = null;
        try
        {
            if (en == null)
            {
                en = new MMDeviceEnumerator();
                notifier = new Notifier(this);
                en.RegisterEndpointNotificationCallback(notifier);
            }
            Publish(EngineState.Starting, "Starting");
            src = DeviceCatalog.Resolve(en, srcRef);
            dst = DeviceCatalog.Resolve(en, outRef);
            if (src == null) { Publish(EngineState.Waiting, $"Waiting for {srcRef.Display}"); return; }
            if (dst == null) { Publish(EngineState.Waiting, $"Waiting for {outRef.Display}"); return; }
            if (src.ID == dst.ID) { Publish(EngineState.Error, "Source and speaker output are the same device."); return; }

            var p = new Pipeline(src, dst, Params, _initialDriftPpm, ExclusiveOutput, () => _wake.Set());
            try { p.Start(); }
            catch { p.Dispose(); throw; }
            _pipeline = p;
            p.AttachRelay(_relay);
            Publish(EngineState.Running, "Running", p.Stats);
        }
        catch (Exception ex)
        {
            lastError = Describe(ex);
            Publish(EngineState.Waiting, $"Retrying: {lastError}");
            // A dead enumerator (audio service restarted) is rebuilt on the next attempt.
            if (ex is COMException && en != null)
            {
                try { if (notifier != null) en.UnregisterEndpointNotificationCallback(notifier); } catch { }
                try { en.Dispose(); } catch { }
                en = null;
            }
        }
        finally
        {
            src?.Dispose();
            dst?.Dispose();
        }
    }

    private static string Describe(Exception ex) => ex is COMException c
        ? (uint)c.HResult switch
        {
            0x88890004 => "device removed or format changed",
            0x8889000A => "device in use (exclusive mode)",
            0x88890026 => "audio resources invalidated",
            0x88890010 => "audio service not running",
            0x88890008 => "format not supported",
            _ => $"0x{(uint)c.HResult:X8} {c.Message}",
        }
        : ex.Message;

    // ---------- app relay (keeps Discord in the headphones, off the speakers) ----------

    public enum RelayState { Off = 0, AppNotRunning = 1, Running = 2, PlaysDirect = 3, Error = 4, NoSource = 5 }

    private volatile string? _relayApp;
    private AppRelay? _relay;
    private long _nextRelayCheck, _relayRetryAt;

    /// <summary>Exe name of the app to keep off the speakers ("Discord.exe"), or null for none.</summary>
    public string? RelayApp
    {
        get => _relayApp;
        set { if (_relayApp == value) return; _relayApp = value; _nextRelayCheck = 0; _wake.Set(); }
    }

    public RelayState Relay { get; private set; }
    public string RelayMessage { get; private set; } = "";
    /// <summary>The running relay (stats, extra latency), if any. Read-only use from other threads.</summary>
    internal AppRelay? CurrentRelay => _relay;

    private void SetRelayState(RelayState s, string message)
    {
        if (Relay == s && RelayMessage == message) return;
        Relay = s;
        RelayMessage = message;
        Log($"relay {s}: {message}");
    }

    private void DropRelay(string? why)
    {
        var r = _relay;
        _detector?.Dispose();
        _detector = null;
        if (_relaySrcDev != null)
        {
            try { _relaySrcDev.AudioEndpointVolume.OnVolumeNotification -= _onSourceVolume; } catch { }
            _relaySrcDev.Dispose();
            _relaySrcDev = null;
        }
        if (r == null) { _relayCapDev?.Dispose(); _relayCapDev = null; return; }
        _relay = null;
        _pipeline?.AttachRelay(null);
        r.Dispose();
        _relayCapDev?.Dispose(); // after the relay: its capture used this device
        _relayCapDev = null;
        if (why != null) Log($"relay stopped: {why}");
    }

    /// <summary>
    /// Tells the relay what the source device's volume does to the loopback (see <see cref="AppRelay.LoopbackGainL"/>).
    /// Only a device WITHOUT hardware volume (the K7) scales its loopback; with hardware volume the loopback is
    /// the plain mix. Read-only on the device; every tick, plus at once when Windows reports a volume change.
    /// </summary>
    private void UpdateSourceGain()
    {
        if (_relay == null || _relaySrcDev == null) return;
        var v = _relaySrcDev.AudioEndpointVolume;
        bool softwareVolume = (v.HardwareSupport & EEndpointHardwareSupport.Volume) == 0;
        bool softwareMute = (v.HardwareSupport & EEndpointHardwareSupport.Mute) == 0;
        float dbL = 0, dbR = 0;
        if (softwareVolume)
        {
            if (v.Channels.Count >= 2) { dbL = v.Channels[0].VolumeLevel; dbR = v.Channels[1].VolumeLevel; }
            else dbL = dbR = v.MasterVolumeLevel;
        }
        bool muted = softwareMute && v.Mute;
        if (dbL != _srcDbL || dbR != _srcDbR)
        {
            _srcDbL = dbL; _srcDbR = dbR;
            _relay.LoopbackGainL = (float)Math.Pow(10, dbL / 20.0);
            _relay.LoopbackGainR = (float)Math.Pow(10, dbR / 20.0);
        }
        if (muted != _relay.SourceMuted) _relay.SourceMuted = muted;
    }

    private MMDevice? _relayCapDev, _relaySrcDev;
    private float _srcDbL = float.NaN, _srcDbR = float.NaN;
    private readonly AudioEndpointVolumeNotificationDelegate _onSourceVolume;
    private string? _relaySrcId;
    private DirectPlayDetector? _detector;
    private long _nextDeviceScan;
    // Allocation-free helpers for the periodic checks below (the engine process must not create garbage
    // while audio runs: see ManageRelay).
    private readonly ProcessSnapshot _procs = new();
    private SessionScanner? _scanner;
    private string? _namesFor;
    private string _relayName = "", _msgRunning = "", _msgDirect = "", _msgSomeDirect = "", _msgNotRunning = "";

    /// <summary>Test switch: BASSSPLIT_RELAY_CAPTURE=process forces process loopback (for A/B measurements).</summary>
    private static readonly bool ForceProcessCapture =
        string.Equals(Environment.GetEnvironmentVariable("BASSSPLIT_RELAY_CAPTURE"), "process", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Supervisor thread, every tick (250-500 ms): direct-playback check while the relay runs. Once a second:
    /// is the app running, did it restart, which device does it play to, start/stop the relay.
    ///
    /// The steady state must not allocate. It used to (NAudio session lists, process lists, status strings:
    /// 20 KB/s with the app closed, 45 KB/s with the relay running, measured 2026-11-28), on the assumption that
    /// a collection of this tiny heap is cheap. It is not: .NET lets 48 MB of garbage pile up on this CPU
    /// before collecting, and walking that took ~5 ms: one dropped speaker buffer every ~19 minutes. Hence
    /// <see cref="ProcessSnapshot"/>, <see cref="SessionScanner"/> and the cached messages. Starting, stopping
    /// and switching the relay may allocate (rare).
    /// </summary>
    private void ManageRelay(MMDeviceEnumerator? en)
    {
        long now = Environment.TickCount64;
        if (_relay is { Fault: { } fault })
        {
            DropRelay($"error: {Describe(fault)}");
            _relayRetryAt = now + 2000;
            SetRelayState(RelayState.Error, Describe(fault));
        }

        string? app = _relayApp;
        if (!ReferenceEquals(app, _namesFor))
        {
            _namesFor = app;
            string name = _relayName = app == null ? "" : Path.GetFileNameWithoutExtension(app);
            _msgRunning = $"{name} plays in the headphones only";
            _msgDirect = $"{name} is still playing straight to your headphones. Set its Output Device to a device you can't hear.";
            _msgSomeDirect = $"{name} is playing some sound straight to your headphones, so the speakers get it too. Check its Output Device.";
            _msgNotRunning = $"{name} isn't running";
        }

        if (_relay != null && _detector != null)
        {
            try
            {
                // With device capture the relay only carries what plays on the silent device, so direct playback
                // is never doubled: report it, don't silence the relay. With process capture it would be doubled.
                UpdateSourceGain();
                bool deviceCapture = _relay.CaptureDeviceId != null;
                if (!deviceCapture) _detector.TickSessions(_procs, _relay.TakeAppPeak(), _relay.Suppressed);
                else if (_relay.HasAppLevel) _detector.TickDevice(_relay.TakeAppPeak(), _relay.TakeInputPeak());
                bool direct = _detector.PlaysDirect;
                bool silence = direct && !deviceCapture;
                if (silence != _relay.Suppressed)
                {
                    _relay.Suppressed = silence;
                    Log(silence ? $"relay silenced: {_relayName} also plays straight to the headphones" : "relay resumed");
                }
                if (direct) SetRelayState(RelayState.PlaysDirect, deviceCapture ? _msgSomeDirect : _msgDirect);
                else SetRelayState(RelayState.Running, _msgRunning);
            }
            catch (Exception ex) { Log($"relay check failed: {ex.Message}"); }
        }

        if (now < _nextRelayCheck) return;
        _nextRelayCheck = now + 1000;

        if (app == null) { DropRelay(null); SetRelayState(RelayState.Off, ""); return; }
        int pid = _procs.Take(app) ? _procs.FindRoot() : 0;
        if (pid == 0) { DropRelay(null); SetRelayState(RelayState.AppNotRunning, _msgNotRunning); return; }
        _procs.BuildTree(pid);
        if (_relay != null && _relay.TargetPid != pid) DropRelay($"{_relayName} restarted");

        DeviceRef? srcRef, outRef;
        lock (_lock) { srcRef = _source; outRef = _output; }

        if (_relay != null)
        {
            // Follow the app's output device: switch to (faster) device capture as soon as it is known, or to
            // the new device when the user picks another silent one. Scanned every 1 s on process capture, else 3 s.
            if (ForceProcessCapture || now < _nextDeviceScan) return;
            _nextDeviceScan = now + (_relay.CaptureDeviceId == null ? 1000 : 3000);
            string? found = ScanAppDevice(_relaySrcId, outRef?.Id, _relay.CaptureDeviceId);
            if (found == null || found == _relay.CaptureDeviceId) return;
            DropRelay($"{_relayName} plays to another device; switching the relay input to it");
        }
        if (now < _relayRetryAt) return;
        if (srcRef == null) return; // devices not chosen yet (the UI sends them right after startup)

        try
        {
            var src = en != null ? DeviceCatalog.Resolve(en, srcRef) : null;
            if (src == null) { SetRelayState(RelayState.NoSource, "Waiting for the headphone device"); return; }
            _relaySrcDev = src; // kept for its volume (DropRelay disposes it)
            string srcId = _relaySrcId = src.ID;
            int rate;
            using (var probe = src.AudioClient) rate = probe.MixFormat.SampleRate;
            AppRelay? r = null;
            if (!ForceProcessCapture && ScanAppDevice(srcId, outRef?.Id, null) is { } capId)
            {
                try
                {
                    _relayCapDev = en!.GetDevice(capId);
                    r = new AppRelay(srcId, rate, pid, _relayCapDev, _ => _wake.Set());
                    r.Start();
                }
                catch (Exception ex)
                {
                    Log($"relay: capture from the app's device failed ({Describe(ex)}); using process capture");
                    r?.Dispose(); r = null;
                    _relayCapDev?.Dispose(); _relayCapDev = null;
                }
            }
            if (r == null)
            {
                r = new AppRelay(srcId, rate, pid, null, _ => _wake.Set());
                try { r.Start(); }
                catch { r.Dispose(); throw; }
            }
            _relay = r;
            _srcDbL = _srcDbR = float.NaN;
            try { src.AudioEndpointVolume.OnVolumeNotification += _onSourceVolume; UpdateSourceGain(); }
            catch (Exception ex) { Log($"relay: could not read the headphone volume ({Describe(ex)})"); }
            // Only process capture needs the source's sessions (see DirectPlayDetector).
            try { _detector = r.CaptureDeviceId == null && _scanner != null ? new DirectPlayDetector(_scanner, srcId) : new DirectPlayDetector(); }
            catch (Exception ex) { Log($"relay: direct-playback check unavailable ({Describe(ex)})"); _detector = new DirectPlayDetector(); }
            _nextDeviceScan = now + 1000;
            _pipeline?.AttachRelay(r);
            Log($"relay started for {_relayName} (pid {pid}) via {r.CaptureName}");
            SetRelayState(RelayState.Running, _msgRunning);
        }
        catch (Exception ex)
        {
            DropRelay(null);
            _relayRetryAt = now + 5000;
            SetRelayState(RelayState.Error, Describe(ex));
        }
    }

    /// <summary>
    /// The device the app plays to (see <see cref="SessionScanner.FindAppDevice"/>); null if unknown or the
    /// scan failed. A dead scanner (audio service restarted) is rebuilt on the next call.
    /// </summary>
    private string? ScanAppDevice(string? sourceId, string? outputId, string? current)
    {
        try
        {
            _scanner ??= new SessionScanner();
            return _scanner.FindAppDevice(_procs, sourceId, outputId, current);
        }
        catch (Exception ex)
        {
            Log($"relay device scan failed: {Describe(ex)}");
            _scanner?.Dispose();
            _scanner = null;
            return null;
        }
    }

    private bool IsRelevant(string? id)
    {
        lock (_lock)
        {
            if (_pipeline == null) return true; // anything might make a waiting start possible
            return id == null || id == _source?.Id || id == _output?.Id;
        }
    }

    public void Dispose()
    {
        _shutdown = true;
        _wake.Set();
        _thread.Join(3000);
        _wake.Dispose();
    }

    /// <summary>IMMNotificationClient callbacks arrive on system threads; only set flags here.</summary>
    private sealed class Notifier : IMMNotificationClient
    {
        private readonly AudioEngine _e;
        public Notifier(AudioEngine e) => _e = e;

        private static string Short(string? id) => id == null ? "?" : id.Length > 12 ? "…" + id[^10..] : id;

        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            if (_e.IsRelevant(deviceId)) _e.RequestRestart(300, $"device {Short(deviceId)} state -> {newState}");
        }
        public void OnDeviceAdded(string pwstrDeviceId)
        {
            if (_e._pipeline == null) _e.RequestRestart(300, $"device {Short(pwstrDeviceId)} added");
        }
        public void OnDeviceRemoved(string deviceId)
        {
            if (_e.IsRelevant(deviceId)) _e.RequestRestart(300, $"device {Short(deviceId)} removed");
        }
        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
            // We follow the chosen device, not the default; only a waiting engine cares.
            if (flow != DataFlow.Render || role != Role.Multimedia) return;
            if (_e._pipeline == null) _e.RequestRestart(300, $"default output -> {Short(defaultDeviceId)}");
            else _e.Log($"default output -> {Short(defaultDeviceId)} (ignored: following the chosen source)");
        }
        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
            if (key.formatId == DeviceFormatKey && _e.IsRelevant(pwstrDeviceId)) _e.RequestRestart(300, $"device {Short(pwstrDeviceId)} format changed");
        }
    }
}
