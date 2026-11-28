namespace BassSplit.Audio;

/// <summary>
/// Tells whether the relayed app (Discord) is playing straight to the source device (the headphones), i.e.
/// its output device was not switched to a silent one. That sound reaches the speakers, and the status says so.
///
/// Two modes, fixed per relay:
///
/// Device capture (the normal case, <see cref="TickDevice"/>): the relay only carries what plays on the silent
/// device, so direct playback can never be heard twice and the relay is never silenced for it. Direct playback
/// shows as "the app makes sound, the silent device has none". Status only.
///   (Until 2026-11-28 this mode also used the session check below and silenced the relay on a hit. Every new
///   loopback recorder in Discord's tree, e.g. each time its mic pipeline restarts, looked like direct playback
///   while friends were talking and cut their voices for 0.25-1 s: 14 times in 3.5 h of real use.)
///
/// Process capture (fallback while the app's device is unknown, <see cref="TickSessions"/>): the relay captures
/// the app wherever it plays, so direct playback WOULD be heard twice and the relay goes quiet. Here the
/// source device's sessions are checked. Session state alone can't tell: an app that RECORDS the source
/// (loopback, e.g. Discord's echo cancellation) also has an active session there, and its meter shows the
/// whole mix. A real playback session's meter follows the app's own sound. So a session that shows sound
/// while the app is silent is a recorder and is ignored for its lifetime; a session that shows sound only
/// together with the app's sound is direct playback.
///
/// Supervisor thread only. Allocation-free except when a new session of the app appears.
/// </summary>
internal sealed unsafe class DirectPlayDetector : IDisposable
{
    private const float On = 1e-3f;      // -60 dBFS: "there is sound"
    private const float Off = 1e-4f;     // -80 dBFS: "silent"
    private const int Window = 12;       // ticks of evidence kept (~3-6 s)

    private sealed class Tracked
    {
        public IntPtr Control, Meter;    // IAudioSessionControl2, IAudioMeterInformation
        public string Id = "";
        public bool Recorder, Seen;
        public readonly bool[] Follows = new bool[Window];
        public int Pos;
    }

    private readonly List<Tracked> _sessions = new();
    private IntPtr _manager;             // source device's IAudioSessionManager2 (process-capture mode only)
    private long _nextRefresh;
    private readonly bool[] _elsewhere = new bool[Window];
    private int _elsewherePos;
    private float _prevInputPeak = 1f;

    /// <param name="scanner">With <paramref name="sourceDeviceId"/>: enables <see cref="TickSessions"/>.</param>
    public DirectPlayDetector(SessionScanner? scanner = null, string? sourceDeviceId = null)
    {
        if (scanner != null && sourceDeviceId != null) _manager = scanner.OpenSessionManager(sourceDeviceId);
    }

    public bool PlaysDirect { get; private set; }

    /// <summary>Device-capture mode, every supervisor tick.</summary>
    /// <param name="appPeak">The app's own peak since the last tick, wherever it plays (process loopback, ~40 ms late).</param>
    /// <param name="inputPeak">Peak on the silent device since the last tick (the relay's input).</param>
    public void TickDevice(float appPeak, float inputPeak)
    {
        // The app's level arrives later than the device's, so sound that ended just before the previous tick
        // can still show in appPeak now: require the device to have been silent for two ticks.
        _elsewhere[_elsewherePos] = appPeak > On && inputPeak < Off && _prevInputPeak < Off;
        _elsewherePos = (_elsewherePos + 1) % Window;
        _prevInputPeak = inputPeak;
        int n = 0;
        foreach (bool e in _elsewhere) if (e) n++;
        PlaysDirect = n >= 3;
    }

    /// <summary>Process-capture mode, every supervisor tick.</summary>
    /// <param name="procs">Snapshot whose tree is the app's processes.</param>
    /// <param name="appPeak">The app's own peak since the last tick (from the relay's process capture).</param>
    /// <param name="suppressed">Whether the relay is currently silent (then it is not part of the mix).</param>
    public void TickSessions(ProcessSnapshot procs, float appPeak, bool suppressed)
    {
        if (_manager == IntPtr.Zero) { PlaysDirect = false; return; }
        long now = Environment.TickCount64;
        if (now >= _nextRefresh) { _nextRefresh = now + 1000; Refresh(procs); }

        bool any = false;
        foreach (var t in _sessions)
        {
            if (t.Recorder || SessionScanner.State(t.Control) != SessionScanner.StateActive) continue;
            float peak = t.Meter != IntPtr.Zero ? SessionScanner.Peak(t.Meter) : 0;

            if (peak > On && appPeak < Off)
            {
                // Sound in this session while the app itself is silent: it is recording the mix.
                t.Recorder = true;
                continue;
            }
            if (suppressed && appPeak > On && peak < Off)
            {
                // The relay is silent and the app is making sound, yet this session shows nothing:
                // it was following our relayed copy in the mix, i.e. it is a recorder.
                t.Recorder = true;
                continue;
            }
            t.Follows[t.Pos] = peak > On && appPeak > On;
            t.Pos = (t.Pos + 1) % Window;
            int n = 0;
            foreach (bool f in t.Follows) if (f) n++;
            if (n >= 3) any = true;
        }
        PlaysDirect = any;
    }

    /// <summary>Syncs the tracked list with the app's current (non-expired) sessions on the source device.</summary>
    private void Refresh(ProcessSnapshot procs)
    {
        foreach (var t in _sessions) t.Seen = false;
        IntPtr sessions = SessionScanner.Sessions(_manager);
        if (sessions == IntPtr.Zero) return;
        int n = SessionScanner.Count(sessions);
        for (int i = 0; i < n; i++)
        {
            IntPtr c = SessionScanner.Control2(sessions, i);
            if (c == IntPtr.Zero) continue;
            bool keep = false;
            if (procs.InTree(SessionScanner.ProcessId(c)) && SessionScanner.State(c) != SessionScanner.StateExpired)
            {
                char* id = SessionScanner.InstanceId(c);
                if (id != null)
                {
                    Tracked? known = null;
                    foreach (var t in _sessions) if (SessionScanner.Same(id, t.Id)) { known = t; break; }
                    if (known != null) known.Seen = true;
                    else
                    {
                        _sessions.Add(new Tracked { Control = c, Meter = SessionScanner.Meter(c), Id = new string(id), Seen = true });
                        keep = true;
                    }
                    SessionScanner.Free(id);
                }
            }
            if (!keep) SessionScanner.Release(c);
        }
        SessionScanner.Release(sessions);
        for (int i = _sessions.Count - 1; i >= 0; i--)
        {
            if (_sessions[i].Seen) continue;
            Drop(_sessions[i]);
            _sessions.RemoveAt(i);
        }
    }

    private static void Drop(Tracked t)
    {
        SessionScanner.Release(t.Meter);
        SessionScanner.Release(t.Control);
        t.Meter = t.Control = IntPtr.Zero;
    }

    public void Dispose()
    {
        foreach (var s in _sessions) Drop(s);
        _sessions.Clear();
        SessionScanner.Release(_manager);
        _manager = IntPtr.Zero;
        PlaysDirect = false;
    }
}
