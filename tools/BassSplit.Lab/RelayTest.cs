using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit.Lab;

/// <summary>
/// "relaytest [--dummy name] [--src name] [--out name] [--seconds 6]": end-to-end check of the app relay.
/// Needs the app running with BASSSPLIT_RELAY_APP=BassSplit.Lab.exe, "discord on", shared speaker output
/// and Full mode. This process plays noise into the dummy (silent) device, records the source loopback
/// (noise must be there: relayed) and the speaker loopback (noise must be gone: subtracted).
/// </summary>
internal static class RelayTest
{
    public static int Run(string[] args)
    {
        int seconds = int.TryParse(Devices.Opt(args, "--seconds"), out var s) ? s : 6;
        using var en = new MMDeviceEnumerator();
        using var dummy = Devices.Open(en, DataFlow.Render, args.Contains("--direct") ? (Devices.Opt(args, "--src") ?? "K7") : (Devices.Opt(args, "--dummy") ?? "AMD"));
        using var src = Devices.Open(en, DataFlow.Render, Devices.Opt(args, "--src") ?? "K7");
        using var spk = Devices.Open(en, DataFlow.Render, Devices.Opt(args, "--out") ?? "Realtek");
        Console.WriteLine($"dummy: {dummy.FriendlyName}\nsource: {src.FriendlyName}\nspeakers: {spk.FriendlyName}");
        using var capSrc = new TimedCapture(src, loopback: true);
        using var capSpk = new TimedCapture(spk, loopback: true);
        Thread.Sleep(1500); // let the engine notice this process and start the relay

        var rnd = new Random(5);
        int rate = dummy.AudioClient.MixFormat.SampleRate;
        float[] sig = new float[rate * seconds];
        for (int i = 0; i < sig.Length; i++) sig[i] = (float)((rnd.NextDouble() * 2 - 1) * 0.1);
        // Optional: record exactly what the engine process renders (with speakers Off that is only the relay).
        var engOut = new List<float>(rate * (seconds + 2));
        ProcessLoopbackCapture? engCap = null;
        if (args.Contains("--engine-capture"))
        {
            var eng = System.Diagnostics.Process.GetProcessesByName("BassSplit").FirstOrDefault(p => { try { return p.MainWindowHandle == IntPtr.Zero && p.Threads.Count > 0 && GetCmd(p).Contains("--engine"); } catch { return false; } });
            if (eng != null)
            {
                engCap = new ProcessLoopbackCapture(eng.Id, rate, new PipelineStats(), _ => { }, includeInstead: true);
                engCap.Tap = (st, _) => { lock (engOut) for (int i = 0; i < st.Length; i += 2) engOut.Add(st[i]); };
                engCap.Start();
                Console.WriteLine("recording the engine process output (pid " + eng.Id + ")");
            }
        }
        var selfOut = new List<float>(rate * (seconds + 2));
        ProcessLoopbackCapture? selfCap = null;
        if (args.Contains("--self-capture"))
        {
            selfCap = new ProcessLoopbackCapture(Environment.ProcessId, rate, new PipelineStats(), _ => { }, includeInstead: true);
            selfCap.Tap = (st, _) => { lock (selfOut) for (int i = 0; i < st.Length; i += 2) selfOut.Add(st[i]); };
            selfCap.Start();
        }
        long t0 = Native.Now100ns();
        var poll = new Thread(() =>
        {
            for (int i = 0; i < seconds; i++)
            {
                Thread.Sleep(1000);
                string? st = BassSplit.ControlPipe.Send("status");
                int at = st?.IndexOf("\"relay\"") ?? -1;
                Console.WriteLine("  t+" + (i + 1) + "s " + (at >= 0 ? st![at..Math.Min(st.Length, at + 220)] : "(no status)"));
                try
                {
                    using var en2 = new MMDeviceEnumerator();
                    using var d2 = Devices.Open(en2, DataFlow.Render, Devices.Opt(args, "--src") ?? "K7");
                    var m2 = d2.AudioSessionManager; m2.RefreshSessions();
                    for (int k = 0; k < m2.Sessions.Count; k++)
                    {
                        var ss = m2.Sessions[k];
                        if (ss.State != NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive) continue;
                        string pn = ""; try { pn = System.Diagnostics.Process.GetProcessById((int)ss.GetProcessID).ProcessName; } catch { }
                        Console.WriteLine($"      K7 session pid {ss.GetProcessID} {pn}: peak {ss.AudioMeterInformation.MasterPeakValue:F3} vol {ss.SimpleAudioVolume.Volume:F2} mute {ss.SimpleAudioVolume.Mute}");
                    }
                }
                catch (Exception ex) { Console.WriteLine("      sessions: " + ex.Message); }
            }
        }) { IsBackground = true };
        poll.Start();
        // 5 s lead-in of other noise keeps the relay streaming, so it is settled (startup cushion drained, input
        // switched from process to device capture) when the test noise starts. It is loud enough (-30 dB) that the
        // engine's direct-playback check sees this process's loopback recorders on the K7, wrongly silences the
        // relay for one tick and learns they are recorders, all before the measurement instead of during it.
        const int leadSec = 5;
        var lead = new Random(99);
        float[] full = new float[rate * leadSec + sig.Length];
        for (int i = 0; i < rate * leadSec; i++) full[i] = (float)((lead.NextDouble() * 2 - 1) * 0.03);
        Array.Copy(sig, 0, full, rate * leadSec, sig.Length);
        t0 += leadSec * 10_000_000L;
        using (var player = new SignalPlayer(dummy, _ => full)) player.PlayBlocking();
        Thread.Sleep(400);
        BassSplit.ControlPipe.Send("relaydump");
        Thread.Sleep(400);
        string dumpIn = Path.Combine(Path.GetTempPath(), "relay-in.f32"), dumpOut = Path.Combine(Path.GetTempPath(), "relay-out.f32");
        if (File.Exists(dumpOut) && File.GetLastWriteTime(dumpOut) > DateTime.Now.AddSeconds(-5))
        {
            static float[] Load(string p) { var b = File.ReadAllBytes(p); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; }
            ReportFree("engine relay INPUT (dump)", Load(dumpIn), sig, rate);
            ReportFree("engine relay OUTPUT (dump)", Load(dumpOut), sig, rate);
        }
        string? evs = BassSplit.ControlPipe.Send("events");
        if (evs != null) foreach (var l in evs.Split(" | ").Where(l => l.Contains("relay")).TakeLast(12)) Console.WriteLine("  ev " + l);
        float[] a = capSrc.Snapshot(), b = capSpk.Snapshot();
        if (selfCap != null)
        {
            selfCap.Tap = null; selfCap.Dispose();
            float[] e; lock (selfOut) e = selfOut.ToArray();
            ReportFree("process capture of this process (what the relay receives)", e, sig, rate);
        }
        if (engCap != null)
        {
            engCap.Tap = null; engCap.Dispose();
            float[] e; lock (engOut) e = engOut.ToArray();
            // No timestamps needed: search the whole recording for each window.
            ReportFree("engine output (relay only)", e, sig, rate);
        }

        Report("headphones (source loopback)", a, capSrc.ArrivalT0, sig, rate, t0);
        Report("speaker feed (speaker loopback)", b, capSpk.ArrivalT0, sig, rate, t0);
        return 0;
    }

    private static string GetCmd(System.Diagnostics.Process p)
    {
        using var s = new System.Management.ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId={p.Id}");
        foreach (var o in s.Get()) return o["CommandLine"]?.ToString() ?? "";
        return "";
    }

    private static void ReportFree(string what, float[] x, float[] sig, int rate)
    {
        int win = rate / 50;
        var offs = new List<(int From, int At)>();
        var gains = new List<double>();
        int prev = -1;
        for (int from = rate / 2; from + win < sig.Length - rate / 10; from += win)
        {
            int lo = prev < 0 ? 0 : prev - rate / 200, hi = prev < 0 ? x.Length - win : prev + rate / 200;
            int best = 0; double bc = double.MinValue;
            for (int j0 = Math.Max(0, lo); j0 < Math.Min(hi, x.Length - win); j0++)
            {
                double c = 0; for (int i = 0; i < win; i += 4) c += sig[from + i] * x[j0 + i];
                if (c > bc) { bc = c; best = j0; }
            }
            double sn = 0, nn = 0;
            for (int i = 0; i < win; i++) { sn += sig[from + i] * (double)x[best + i]; nn += sig[from + i] * (double)sig[from + i]; }
            gains.Add(sn / nn);
            offs.Add((from, best));
            prev = best + win;
        }
        if (offs.Count > 4)
        {
            var d = offs.Select(o => o.At - o.From).ToList();
            Console.WriteLine($"  offset (output index - input index) first {d[0]}, last {d[^1]}, min {d.Min()}, max {d.Max()}; per-window steps: {string.Join(",", d.Zip(d.Skip(1), (p, q) => q - p).Take(40))}");
        }
        gains.Sort();
        Console.WriteLine($"{what}: median gain {(gains.Count > 0 ? gains[gains.Count / 2] : 0):F4} over {gains.Count} windows; quartiles {(gains.Count > 3 ? gains[gains.Count / 4] : 0):F3}..{(gains.Count > 3 ? gains[gains.Count * 3 / 4] : 0):F3}");
    }

    private static void Report(string what, float[] x, double arrivalT0, float[] sig, int rate, long t0)
    {
        // The relay resamples with drift correction (up to 0.5 % at startup), so the noise is slightly
        // time-stretched: analyse 100 ms windows, each with its own lag (searched near the previous one).
        int start = (int)((t0 / 1e7 - arrivalT0) * rate);
        int win = rate / 10;
        var gains = new List<double>();
        var lags = new List<int>();
        int prevLag = -1;
        for (int from = rate / 2; from + win < sig.Length - rate / 10; from += win)
        {
            int lo = prevLag < 0 ? 0 : prevLag - rate / 200, hi = prevLag < 0 ? rate : prevLag + rate / 200;
            int bestLag = 0; double best = double.MinValue;
            for (int lag = Math.Max(0, lo); lag < hi; lag++)
            {
                int j0 = start + from + lag;
                if (j0 < 0 || j0 + win >= x.Length) continue;
                double c = 0;
                for (int i = 0; i < win; i += 2) c += sig[from + i] * x[j0 + i];
                if (c > best) { best = c; bestLag = lag; }
            }
            double sn = 0, nn = 0;
            for (int i = 0; i < win; i++)
            {
                int j = start + from + bestLag + i;
                if (j < 0 || j >= x.Length) break;
                sn += sig[from + i] * (double)x[j]; nn += sig[from + i] * (double)sig[from + i];
            }
            gains.Add(sn / Math.Max(nn, 1e-30));
            lags.Add(bestLag);
            prevLag = bestLag;
        }
        gains.Sort();
        double med = gains.Count > 0 ? gains[gains.Count / 2] : 0;
        var sortedLags = lags.OrderBy(v => v).ToList();
        double lagMed = sortedLags.Count > 0 ? sortedLags[sortedLags.Count / 2] * 1000.0 / rate : 0;
        Console.WriteLine($"{what}: median gain {med:F4} ({20 * Math.Log10(Math.Max(Math.Abs(med), 1e-9)):F1} dB) over {gains.Count} windows, " +
                          $"delay {lagMed:F1} ms (range {sortedLags.FirstOrDefault() * 1000.0 / rate:F1}-{sortedLags.LastOrDefault() * 1000.0 / rate:F1})");
    }
}

internal static partial class RelayTestExt { }
