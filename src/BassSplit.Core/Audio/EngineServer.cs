using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace BassSplit.Audio;

/// <summary>
/// Body of the engine process (BassSplit.exe --engine ...): runs <see cref="AudioEngine"/> and mirrors
/// it through <see cref="EngineLink"/>. The 10 ms loop allocates nothing unless text changed, so this
/// process does not garbage-collect while audio runs.
/// </summary>
public static class EngineServer
{
    [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    private const uint SYNCHRONIZE = 0x00100000;

    public sealed record Devices(DeviceRef? Source, DeviceRef? Output);

    /// <summary>App the relay keeps off the speakers. Read once: this loop must not allocate.</summary>
    private static readonly string RelayAppName = Environment.GetEnvironmentVariable("BASSSPLIT_RELAY_APP") ?? "Discord.exe";

    public static int Run(string linkName, int parentPid, double initialDriftPpm)
    {
        GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
        using var link = EngineLink.Open(linkName);
        IntPtr parent = OpenProcess(SYNCHRONIZE, false, parentPid);
        using var engine = new AudioEngine(initialDriftPpm, SplitMode.Off); // mode arrives with the devices
        // Settle startup garbage before any audio runs; afterwards the loop allocates only when text changes.
        GC.Collect(2, GCCollectionMode.Forced, true, true);

        ref var ctl = ref link.Ctl;
        var p = engine.Params;
        int lastDevSeq = -1, lastMode = -1, lastExclusive = -1;
        EngineStatus? lastStatus = null;
        PipelineStats? lastStats = null;
        long generation = 0, lastEvents = -1, lastHistory = -1;
        long nextParentCheck = 0;
        int lastRelayState = -1;
        long lastGc0 = -1;
        float relayIn = 0, relayOut = 0;
        var st = new EngineLink.Status();

        while (Volatile.Read(ref ctl.Shutdown) == 0)
        {
            long now = Environment.TickCount64;
            if (parent != IntPtr.Zero && now >= nextParentCheck)
            {
                nextParentCheck = now + 500;
                if (WaitForSingleObject(parent, 0) == 0) break; // UI process is gone
            }

            // UI -> engine
            p.CrossoverHz = ctl.CrossoverHz;
            p.GainDb = ctl.GainDb;
            p.AlignDelayMs = ctl.AlignDelayMs;
            p.EqEnabled = ctl.EqEnabled != 0;
            for (int b = 0; b < PeakingEq.MaxBands; b++) { p.EqHz[b] = ctl.Eq[3 * b]; p.EqDb[b] = ctl.Eq[3 * b + 1]; p.EqQ[b] = ctl.Eq[3 * b + 2]; }
            p.TestSeq = ctl.TestSeq;
            p.Mute = ctl.Mute != 0;
            p.MonoSum = ctl.MonoSum != 0;
            // BASSSPLIT_RELAY_APP: test override (the Lab relaytest uses itself as the "Discord").
            string? wantRelay = ctl.RelayEnabled != 0 ? RelayAppName : null;
            if (engine.RelayApp != wantRelay) engine.RelayApp = wantRelay;
            if (Volatile.Read(ref ctl.DumpRelay) != 0) { ctl.DumpRelay = 0; try { engine.CurrentRelay?.DumpDebug(Path.GetTempPath()); } catch (Exception ex) { Log(ex); } }
            if (ctl.Exclusive != lastExclusive) { lastExclusive = ctl.Exclusive; engine.ExclusiveOutput = lastExclusive != 0; }
            int devSeq = link.DevicesSeq;
            if (devSeq != lastDevSeq && (devSeq & 1) == 0)
            {
                string? json = link.ReadDevices();
                if (json != null)
                {
                    lastDevSeq = devSeq;
                    try
                    {
                        var d = JsonSerializer.Deserialize<Devices>(json);
                        engine.SetDevices(d?.Source, d?.Output);
                    }
                    catch (Exception ex) { Log(ex); }
                }
            }
            // Mode after devices, so the first start already knows both devices.
            if (lastDevSeq >= 0 && ctl.Mode != lastMode) { lastMode = ctl.Mode; engine.SetMode((SplitMode)lastMode); }

            // engine -> UI
            var status = engine.Status;
            var stats = status.Stats;
            if (!ReferenceEquals(stats, lastStats)) { lastStats = stats; generation++; lastEvents = -1; }
            st.State = (int)status.State;
            st.Generation = generation;
            st.Heartbeat = now;
            st.LearnedDriftPpm = engine.LearnedDriftPpm;
            st.Gc0 = GC.CollectionCount(0); st.Gc1 = GC.CollectionCount(1); st.Gc2 = GC.CollectionCount(2);
            st.GcPauseMs = GC.GetTotalPauseDuration().TotalMilliseconds;
            st.AllocBytes = GC.GetTotalAllocatedBytes(false);
            if (st.Gc0 != lastGc0)
            {
                // Once per collection (this call allocates, so never every loop).
                lastGc0 = st.Gc0;
                double ms = 0;
                foreach (var d in GC.GetGCMemoryInfo(GCKind.Any).PauseDurations) ms += d.TotalMilliseconds;
                st.LastGcPauseMs = ms;
            }
            var relay = engine.CurrentRelay;
            st.RelayState = (int)engine.Relay;
            st.RelayMuted = relay is { Muted: true } ? 1 : 0;
            st.RelayExtraLatencyMs = relay?.ExtraLatencyMs ?? 0;
            st.RelayGlitches = relay == null ? 0 : relay.Stats.OutputGlitches + relay.Stats.Underruns;
            if (relay != null)
            {
                var (ol, or, _) = relay.Stats.Meter.Take();
                relayOut = Math.Max(relayOut * 0.98f, Math.Max(ol, or));
                relayIn = Math.Max(relayIn * 0.98f, relay.PeekInPeak());
            }
            else { relayIn = relayOut = 0; }
            st.RelayInPeak = relayIn; st.RelayOutPeak = relayOut;
            st.HasStats = stats != null ? 1 : 0;
            st.TestRunning = stats is { TestRunning: true } ? 1 : 0;
            st.TestDoneSeq = stats?.TestDoneSeq ?? 0;
            if (stats != null)
            {
                st.Playing = stats.Playing ? 1 : 0;
                st.OutputExclusive = stats.OutputExclusive ? 1 : 0;
                st.CapturePacketMs = stats.CapturePacketMs; st.RenderPeriodMs = stats.RenderPeriodMs;
                st.RenderBufferMs = stats.RenderBufferMs; st.RenderStreamLatencyMs = stats.RenderStreamLatencyMs;
                st.TargetLevelMs = stats.TargetLevelMs; st.LevelMs = stats.LevelMs;
                st.DriftPpm = stats.DriftPpm; st.CorrectionPpm = stats.CorrectionPpm;
                st.ResamplerDelayMs = stats.ResamplerDelayMs; st.DelayMs = stats.DelayMs;
                st.MarginMs = stats.MarginMs; st.MaxPacketGapMs = stats.MaxPacketGapMs;
                st.Underruns = stats.Underruns; st.OutputGlitches = stats.OutputGlitches; st.Resyncs = stats.Resyncs;
                st.IdleResumes = stats.IdleResumes; st.Discontinuities = stats.Discontinuities;
                var (l, r, lim) = stats.Meter.Take();
                link.MeterAdd(l, r, lim);
            }
            link.WriteStatus(st);

            long ev = (stats?.EventCount ?? 0) + (relay?.Stats.EventCount ?? 0) * 1_000_003, hist = engine.HistoryCount;
            if (!ReferenceEquals(status, lastStatus) || ev != lastEvents || hist != lastHistory || (int)engine.Relay != lastRelayState)
            {
                lastStatus = status; lastEvents = ev; lastHistory = hist; lastRelayState = (int)engine.Relay;
                var events = engine.History.Concat(stats?.Events ?? Array.Empty<string>())
                    .Concat((relay?.Stats.Events ?? Array.Empty<string>()).Select(e => e.Insert(Math.Min(EventStamp.Length + 1, e.Length), "[relay] "))).OrderBy(x => x);
                link.WriteEngineText(EngineLink.PackText(status.Message, status.SourceName, status.OutputName,
                    stats?.SourceFormat ?? "", stats?.OutputFormat ?? "", engine.RelayMessage, events));
            }

            Thread.Sleep(10);
        }

        if (parent != IntPtr.Zero) CloseHandle(parent);
        return 0;
    }

    private static void Log(Exception ex)
    {
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BassSplit");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "error.log"), $"{DateTime.Now:O} [engine] {ex}\n");
        }
        catch { }
    }
}
