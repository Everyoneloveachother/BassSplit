using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows.Threading;
using BassSplit.Audio;

namespace BassSplit;

/// <summary>
/// The UI's handle on the audio engine, which runs in its own process (BassSplit.exe --engine) so the
/// UI's garbage collections can never stall audio (see <see cref="EngineLink"/>). Same surface the UI
/// used with the in-process engine. Restarts the engine process if it exits or stops responding;
/// a job object kills it if this process dies.
/// </summary>
internal sealed class EngineHost : IDisposable
{
    private readonly EngineLink _link;
    private readonly string _name = $"BassSplit.Engine.{Environment.ProcessId}";
    private readonly DispatcherTimer _poll = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly IntPtr _job;
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _hostLog = new();
    private Process? _proc;
    private long _procStarted, _restartAt;
    private bool _exclusive = true, _disposed, _relayEnabled;
    private EngineStatus _status = new(EngineState.Starting, "Starting audio engine", null, null, null);
    private PipelineStats? _stats;
    private long _gen = -1;
    private int _textSeq = -1;
    private string[] _events = Array.Empty<string>();
    private string _message = "Starting audio engine";
    private string? _srcName, _outName;
    private double _learned;

    public EngineHost(double initialDriftPpm)
    {
        _learned = initialDriftPpm;
        _link = EngineLink.Create(_name);
        _job = CreateKillOnCloseJob();
        Push();
        StartProcess();
        _poll.Tick += (_, _) => Poll();
        _poll.Start();
    }

    public EngineParams Params { get; } = new();
    public EngineStatus Status => _status;
    public event Action<EngineStatus>? StatusChanged;
    public double LearnedDriftPpm => _learned;
    public (long Gen0, long Gen1, long Gen2) EngineGc { get; private set; }

    /// <summary>Engine history and pipeline events (newest last), plus this host's own notes.</summary>
    public string[] History => _events.Concat(_hostLog).OrderBy(x => x).ToArray();

    public bool ExclusiveOutput
    {
        get => _exclusive;
        set { _exclusive = value; Push(); }
    }

    /// <summary>Keep Discord in the headphones but off the speakers (relayed and subtracted by the engine).</summary>
    public bool RelayEnabled
    {
        get => _relayEnabled;
        set { _relayEnabled = value; Push(); }
    }

    public AudioEngine.RelayState RelayState { get; private set; }
    public string RelayMessage { get; private set; } = "";
    public double RelayExtraLatencyMs { get; private set; }
    public bool RelayMuted { get; private set; }
    public long RelayGlitches { get; private set; }
    public double EngineGcPauseMs { get; private set; }
    /// <summary>Managed bytes the engine process has allocated; flat in steady state (it must never collect while audio runs).</summary>
    public long EngineAllocBytes { get; private set; }
    public double EngineLastGcPauseMs { get; private set; }
    public float RelayInPeak { get; private set; }
    public float RelayOutPeak { get; private set; }

    public void SetMode(SplitMode mode) { Params.Mode = (int)mode; Push(); }

    /// <summary>Room measurement: play one sweep on the speakers. Returns its number; done when <see cref="TestDoneSeq"/> reaches it.</summary>
    public int StartSweep()
    {
        int seq = Params.TestSeq + 1;
        if (seq == 0) seq = 1;
        Params.TestSeq = seq;
        Volatile.Write(ref _link.Ctl.TestSeq, seq);
        return seq;
    }

    /// <summary>A measurement sweep is playing on the speakers (engine status, 50 ms poll).</summary>
    public bool TestRunning { get; private set; }
    public int TestDoneSeq { get; private set; }

    public void SetDevices(DeviceRef? source, DeviceRef? output) =>
        _link.WriteDevices(JsonSerializer.Serialize(new EngineServer.Devices(source, output)));

    /// <summary>Copies <see cref="Params"/> to the engine (it picks them up within 10 ms; all are smoothed there).</summary>
    public void Push()
    {
        ref var c = ref _link.Ctl;
        c.CrossoverHz = Params.CrossoverHz;
        c.GainDb = Params.GainDb;
        c.AlignDelayMs = Params.AlignDelayMs;
        c.EqEnabled = Params.EqEnabled ? 1 : 0;
        for (int b = 0; b < PeakingEq.MaxBands; b++) { c.Eq[3 * b] = Params.EqHz[b]; c.Eq[3 * b + 1] = Params.EqDb[b]; c.Eq[3 * b + 2] = Params.EqQ[b]; }
        c.Mute = Params.Mute ? 1 : 0;
        c.MonoSum = Params.MonoSum ? 1 : 0;
        c.Exclusive = _exclusive ? 1 : 0;
        c.RelayEnabled = _relayEnabled ? 1 : 0;
        Volatile.Write(ref c.Mode, Params.Mode);
    }

    public (float L, float R, float LimiterGain) TakeMeter() => _link.MeterTake();

    /// <summary>Debug: ask the engine to write the relay's last 10 s of input/output to %TEMP% (needs BASSSPLIT_RELAY_DEBUG=1).</summary>
    public void RequestRelayDump() => Volatile.Write(ref _link.Ctl.DumpRelay, 1);

    private void Note(string what)
    {
        _hostLog.Enqueue($"{EventStamp.Now()} host: {what}");
        while (_hostLog.Count > 20) _hostLog.TryDequeue(out _);
    }

    private void StartProcess()
    {
        try
        {
            var psi = new ProcessStartInfo(Environment.ProcessPath!,
                $"--engine {_name} {Environment.ProcessId} {_learned.ToString("R", CultureInfo.InvariantCulture)}")
            { UseShellExecute = false, CreateNoWindow = true };
            // Safety net for the engine's garbage collector. .NET sizes the youngest generation from the CPU
            // cache: 48 MB on this 7800X3D (96 MB L3). A collection walks all of it, which took ~5 ms here and
            // dropped a 3 ms speaker buffer. With a 1 MB budget a collection takes ~0.4 ms. The engine should
            // not allocate in steady state at all (status: engineGc.allocatedKb stays flat); this only bounds
            // the damage if something ever does.
            psi.Environment["DOTNET_GCgen0size"] = "0x100000";
            psi.Environment["DOTNET_GCgen0MaxBudget"] = "0x100000";
            _proc = Process.Start(psi);
            if (_proc != null && _job != IntPtr.Zero) AssignProcessToJobObject(_job, _proc.Handle);
            _procStarted = Environment.TickCount64;
            _textSeq = -1;
        }
        catch (Exception ex)
        {
            Note($"could not start the engine process: {ex.Message}");
            _proc = null;
            _restartAt = Environment.TickCount64 + 2000;
        }
    }

    private void Restart(string why)
    {
        Note(why);
        try { if (_proc is { HasExited: false }) _proc.Kill(); } catch { }
        _proc?.Dispose();
        _proc = null;
        _restartAt = Environment.TickCount64 + 1000;
        Publish(new EngineStatus(EngineState.Waiting, "Restarting the audio engine", _srcName, _outName, null));
    }

    private void Poll()
    {
        if (_disposed) return;
        long now = Environment.TickCount64;
        if (_proc == null)
        {
            if (now >= _restartAt) StartProcess();
            return;
        }
        if (_proc.HasExited)
        {
            Restart($"engine process exited (code {_proc.ExitCode}); restarting");
            return;
        }
        if (!_link.TryReadStatus(out var s)) return;
        if (now - _procStarted > 5000 && now - s.Heartbeat > 3000)
        {
            Restart("engine process stopped responding; restarting");
            return;
        }
        if (s.Heartbeat == 0) return; // not up yet

        if (s.LearnedDriftPpm != 0 && double.IsFinite(s.LearnedDriftPpm)) _learned = s.LearnedDriftPpm;
        EngineGc = (s.Gc0, s.Gc1, s.Gc2);
        EngineGcPauseMs = s.GcPauseMs;
        EngineAllocBytes = s.AllocBytes;
        EngineLastGcPauseMs = s.LastGcPauseMs;
        RelayState = (AudioEngine.RelayState)s.RelayState;
        RelayExtraLatencyMs = s.RelayExtraLatencyMs;
        RelayMuted = s.RelayMuted != 0;
        RelayGlitches = s.RelayGlitches;
        RelayInPeak = s.RelayInPeak;
        RelayOutPeak = s.RelayOutPeak;
        TestRunning = s.HasStats != 0 && s.TestRunning != 0;
        TestDoneSeq = s.HasStats != 0 ? s.TestDoneSeq : 0;

        PipelineStats? stats = null;
        if (s.HasStats != 0)
        {
            if (s.Generation != _gen || _stats == null) { _stats = new PipelineStats(); _gen = s.Generation; _textSeq = -1; }
            stats = _stats;
            stats.Playing = s.Playing != 0;
            stats.OutputExclusive = s.OutputExclusive != 0;
            stats.CapturePacketMs = s.CapturePacketMs; stats.RenderPeriodMs = s.RenderPeriodMs;
            stats.RenderBufferMs = s.RenderBufferMs; stats.RenderStreamLatencyMs = s.RenderStreamLatencyMs;
            stats.TargetLevelMs = s.TargetLevelMs; stats.LevelMs = s.LevelMs;
            stats.DriftPpm = s.DriftPpm; stats.CorrectionPpm = s.CorrectionPpm;
            stats.ResamplerDelayMs = s.ResamplerDelayMs; stats.DelayMs = s.DelayMs;
            stats.MarginMs = s.MarginMs; stats.MaxPacketGapMs = s.MaxPacketGapMs;
            stats.Underruns = s.Underruns; stats.OutputGlitches = s.OutputGlitches; stats.Resyncs = s.Resyncs;
            stats.IdleResumes = s.IdleResumes; stats.Discontinuities = s.Discontinuities;
        }
        else _stats = null;

        int ts = _link.TextSeq;
        if (ts != _textSeq && (ts & 1) == 0 && _link.ReadEngineText() is { } text)
        {
            _textSeq = ts;
            var f = text.Split('\u001F');
            if (f.Length >= 7)
            {
                _message = f[0];
                _srcName = f[1].Length > 0 ? f[1] : null;
                _outName = f[2].Length > 0 ? f[2] : null;
                if (stats != null) { stats.SourceFormat = f[3]; stats.OutputFormat = f[4]; }
                RelayMessage = f[5];
                _events = f[6].Length > 0 ? f[6].Split('\n') : Array.Empty<string>();
            }
        }

        var state = (EngineState)s.State;
        if (state != _status.State || _message != _status.Message || !ReferenceEquals(stats, _status.Stats)
            || _srcName != _status.SourceName || _outName != _status.OutputName)
            Publish(new EngineStatus(state, _message, _srcName, _outName, stats));
    }

    private void Publish(EngineStatus st)
    {
        _status = st;
        StatusChanged?.Invoke(st);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _poll.Stop();
        Volatile.Write(ref _link.Ctl.Shutdown, 1);
        try
        {
            // The engine fades out and releases the devices itself; give it a moment.
            if (_proc is { HasExited: false } && !_proc.WaitForExit(2500)) _proc.Kill();
        }
        catch { }
        _proc?.Dispose();
        _link.Dispose();
        if (_job != IntPtr.Zero) CloseHandle(_job);
    }

    // ---------- job object: the engine dies with us ----------

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters { public ulong R, W, O, RB, WB, OB; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimit
    {
        public BasicLimit Basic;
        public IoCounters Io;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateJobObject(IntPtr attr, string? name);
    [DllImport("kernel32.dll")] private static extern bool SetInformationJobObject(IntPtr job, int cls, ref ExtendedLimit info, int size);
    [DllImport("kernel32.dll")] private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    private static IntPtr CreateKillOnCloseJob()
    {
        IntPtr job = CreateJobObject(IntPtr.Zero, null);
        if (job == IntPtr.Zero) return IntPtr.Zero;
        var info = new ExtendedLimit { Basic = { LimitFlags = 0x2000 } }; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        if (!SetInformationJobObject(job, 9, ref info, Marshal.SizeOf<ExtendedLimit>())) { CloseHandle(job); return IntPtr.Zero; }
        return job;
    }
}
