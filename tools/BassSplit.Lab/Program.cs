using System.Diagnostics;
using BassSplit.Audio;
using BassSplit.Lab;
using NAudio.CoreAudioApi;

// BassSplit.Lab — offline self-tests and on-device measurements. See CLAUDE.md "Testing".
string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
try
{
    return cmd switch
    {
        "selftest" => SelfTest.Run(),
        "devices" => Probe.Devices(),
        "probe" => Probe.LoopbackEvents(Arg(1)),
        "sessions" => Probe.Sessions(Arg(1)),
        "app" => AppCmd(string.Join(" ", args.Skip(1))),
        "run" => RunEngine(args),
        "pathdelay" => Measure.PathDelay(args),
        "acoustic" => Measure.Acoustic(args),
        "plcycle" => PlCycle.Run(args),
        "relaytest" => RelayTest.Run(args),
        "relaylocal" => RelayLocal.Run(args),
        "playnoise" => RelayLocal.PlayNoise(args),
        "dumpanalyze" => DumpAnalyze.Run(args),
        "meter" => Meter.Run(args),
        "roomfile" => RoomFile.Run(args),
        "roomdiff" => RoomDiff.Run(args),
        _ => Help(),
    };
}
catch (Exception ex)
{
    Console.Error.WriteLine($"FAILED: {ex}");
    return 2;
}

string? Arg(int i) => args.Length > i ? args[i] : null;

static int Help()
{
    Console.WriteLine("""
        BassSplit.Lab <command>
          selftest                         offline DSP / resampler / drift-control tests
          devices                          list render + capture endpoints, mix formats, periods
          probe [sourceName]               check that loopback capture events fire on the source device
          run <bass|full|off> <seconds> [--src name] [--out name]
                                           run the engine headless and print stats every second
          pathdelay [--mode bass|full] [--fc 100] [--src name] [--out name] [--count 10]
                                           play test pulses into the source device and measure the
                                           software path delay source-mix -> speaker-mix via loopback
                                           of both devices (BassSplit must be running)
          acoustic <label> [--mic name] [--src name] [--count 10] [--toggle-mute | --alternate]
                                           play clicks into the source device, record the mic,
                                           report click->mic delay relative to the source mix point
          app <command>                    send a command to the running app over its control pipe (status, events, report, ...)
          sessions [name]                  which apps hold an output device
          meter [seconds]                  speaker output vs Discord level of the running app (leak check, panel closed)
          roomfile [wav] [--mode bass] [--fc 86] [--csv out.csv]
                                           analyse a room recording (default: room-last.wav in %APPDATA%\BassSplit);
                                           prints every 4th point, --csv writes all of them
          roomdiff <a.wav> <b.wav>         response difference b - a
          relaytest / relaylocal           Discord relay end to end / inside this process
          playnoise <device> <seconds> <seed> [--level 0.001]
          plcycle [n]                      start/stop a process loopback n times (must never fail)
          dumpanalyze                      relay debug dump (app relaydump, BASSSPLIT_RELAY_DEBUG=1)
        """);
    return 1;
}

static int RunEngine(string[] args)
{
    var mode = args.Length > 1 ? Enum.Parse<SplitMode>(args[1], true) : SplitMode.Full;
    int seconds = args.Length > 2 ? int.Parse(args[2]) : 10;
    var (src, dst) = Devices.Pick(args);
    Console.WriteLine($"source: {src?.Display}\noutput: {dst?.Display}\nmode: {mode}");
    using var eng = new AudioEngine();
    eng.StatusChanged += s => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] state {s.State}: {s.Message}");
    eng.SetMode(mode);
    eng.SetDevices(src, dst);
    var sw = Stopwatch.StartNew();
    while (sw.Elapsed.TotalSeconds < seconds)
    {
        Thread.Sleep(1000);
        var st = eng.Status.Stats;
        if (st == null) continue;
        Console.WriteLine(
            $"t={sw.Elapsed.TotalSeconds,5:F0}s play={(st.Playing ? 1 : 0)} level={st.LevelMs,6:F2}ms target={st.TargetLevelMs,6:F2}ms " +
            $"outbuf={st.RenderBufferMs:F1}ms streamlat={st.RenderStreamLatencyMs:F1}ms est={st.EstimatedLatencyMs,6:F2}ms " +
            $"drift={st.DriftPpm,7:F1}ppm corr={st.CorrectionPpm,7:F1}ppm under={st.Underruns} outglitch={st.OutputGlitches} " +
            $"idle={st.IdleResumes} resync={st.Resyncs} disc={st.Discontinuities}");
    }
    var f = eng.Status.Stats;
    if (f != null) Console.WriteLine($"formats: source {f.SourceFormat} (packet {f.CapturePacketMs} ms), output {f.OutputFormat} (period {f.RenderPeriodMs} ms)");
    return 0;
}

static int AppCmd(string cmd)
{
    // Console-side client for the tray app's control pipe (the GUI exe can't print reliably when piped).
    string? r = BassSplit.ControlPipe.Send(cmd);
    if (r == null) { Console.WriteLine("BassSplit is not running."); return 1; }
    Console.WriteLine(cmd == "events" ? r.Replace(" | ", Environment.NewLine) : r);
    return 0;
}
