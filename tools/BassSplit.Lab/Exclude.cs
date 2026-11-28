using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit.Lab;

/// <summary>
/// "exclude &lt;exe&gt; [--src name] [--seconds 8]": records the source endpoint loopback and a process
/// loopback that excludes &lt;exe&gt;'s process tree at the same time, then reports packet cadence, levels,
/// and how much earlier/later the same audio arrives in the process capture (needs audio playing
/// from some other app).
/// </summary>
internal static class Exclude
{
    public static int Compare(string[] args)
    {
        string exe = args.Length > 1 ? args[1] : "Discord.exe";
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe += ".exe";
        int seconds = int.TryParse(Devices.Opt(args, "--seconds"), out var s) ? s : 8;
        int pid = ProcessTree.FindRoot(exe);
        Console.WriteLine($"excluding {exe}: root pid {(pid == 0 ? "(not running; using a dummy pid)" : pid)}");
        if (pid == 0) pid = Environment.ProcessId; // exclude ourselves: harmless

        using var en = new MMDeviceEnumerator();
        using var srcDev = Devices.Open(en, DataFlow.Render, Devices.Opt(args, "--src") ?? "K7");
        using var endpoint = new TimedCapture(srcDev, loopback: true);

        var stats = new PipelineStats();
        var packets = new List<(long Arrival, int EndIndex, int Frames)>();
        var samples = new List<float>(48000 * (seconds + 2));
        bool self = args.Contains("--self");
        if (self) { pid = Environment.ProcessId; Console.WriteLine("INCLUDE mode on this process, playing quiet noise (-30 dBFS) into the source for the test"); }
        using var proc = new ProcessLoopbackCapture(pid, endpoint.Rate, stats, ex => Console.WriteLine("fault: " + ex.Message), includeInstead: self);
        Thread? noise = null;
        if (self)
        {
            var rnd = new Random(1);
            var noiseDev = Devices.Opt(args, "--noise-dev") is { } nd ? Devices.Open(en, DataFlow.Render, nd) : srcDev;
            Console.WriteLine("noise plays on: " + noiseDev.FriendlyName);
            var player = new SignalPlayer(noiseDev, r => Enumerable.Range(0, r * (seconds + 1)).Select(_ => (float)((rnd.NextDouble() * 2 - 1) * 0.055)).ToArray());
            noise = new Thread(() => { player.PlayBlocking(); player.Dispose(); }) { IsBackground = true };
            noise.Start();
        }
        proc.Tap = (stereo, t) =>
        {
            lock (samples)
            {
                for (int i = 0; i < stereo.Length; i += 2) samples.Add(stereo[i]);
                packets.Add((t, samples.Count, stereo.Length / 2));
            }
        };
        proc.Start();
        Thread.Sleep(seconds * 1000);
        proc.Tap = null;
        endpoint.Finish();

        // Cadence of the process capture
        var gaps = new List<double>();
        for (int i = 1; i < packets.Count; i++) gaps.Add((packets[i].Arrival - packets[i - 1].Arrival) / 10_000.0);
        gaps.Sort();
        var sizes = packets.Select(p => p.Frames).GroupBy(x => x).OrderByDescending(g => g.Count()).Take(3)
            .Select(g => $"{g.Key} frames x{g.Count()}");
        Console.WriteLine($"process capture: {packets.Count} packets, interval median {Pct(gaps, 0.5):F2} ms, p99 {Pct(gaps, 0.99):F2} ms, max {gaps.LastOrDefault():F2} ms; sizes {string.Join(", ", sizes)}");
        Console.WriteLine($"stats: discontinuities {stats.Discontinuities}, events: {string.Join(" | ", stats.Events)}");

        float[] a = endpoint.Samples.ToArray();
        float[] b;
        lock (samples) b = samples.ToArray();
        Console.WriteLine($"RMS: endpoint {Db(Rms(a)):F1} dBFS, process capture {Db(Rms(b)):F1} dBFS");

        // Arrival-time fit for the process capture: time of sample index i.
        int n = packets.Count;
        if (n < 20 || Rms(a) < 1e-4 || Rms(b) < 1e-4)
        {
            Console.WriteLine("not enough audio in one of the captures to compare timing (play music from another app).");
            return 0;
        }
        // Lower envelope of (arrival - endIndex/rate) is the earliest each packet could have been ready.
        double rate = endpoint.Rate;
        double off = packets.Min(p => p.Arrival / 1e7 - p.EndIndex / rate);

        // Cross-correlate a 2 s window of the process capture against the endpoint capture.
        int win = (int)(2 * rate), start = b.Length / 2 - win / 2;
        int maxLag = (int)(0.1 * rate);
        double tProc = off + (start) / rate;           // time sample b[start] became available
        int guess = (int)((tProc - endpoint.ArrivalT0) * rate);
        int bestLag = 0; double best = double.MinValue;
        var corr = new List<(int Lag, double C)>();
        for (int lag = -maxLag; lag <= maxLag; lag++)
        {
            int j0 = guess + lag;
            if (j0 < 0 || j0 + win >= a.Length) continue;
            double acc = 0;
            for (int i = 0; i < win; i += 2) acc += b[start + i] * a[j0 + i];
            corr.Add((lag, acc));
            if (acc > best) { best = acc; bestLag = lag; }
        }
        double ea = 0, eb = 0;
        for (int i = 0; i < win; i += 2) { eb += b[start + i] * b[start + i]; int j = guess + bestLag + i; if (j >= 0 && j < a.Length) ea += a[j] * a[j]; }
        double second = corr.Where(c => Math.Abs(c.Lag - bestLag) > rate * 0.002).Select(c => c.C).DefaultIfEmpty(0).Max();
        Console.WriteLine($"match quality: normalised peak {best / Math.Sqrt(ea * eb):F3}, next-best peak {second / best:F2} of best");
        // a[guess + bestLag] holds the same audio as b[start].
        double tEndpoint = endpoint.ArrivalT0 + (guess + bestLag) / rate;
        double ahead = (tEndpoint - tProc) * 1000;
        Console.WriteLine($"same audio is available {ahead:+0.00;-0.00} ms {(ahead >= 0 ? "EARLIER" : "LATER")} in the process capture than in the endpoint loopback (lag {bestLag} samples)");
        return 0;
    }

    private static double Pct(List<double> sorted, double q) => sorted.Count == 0 ? 0 : sorted[(int)Math.Min(sorted.Count - 1, q * sorted.Count)];
    private static double Rms(float[] x) { double s = 0; foreach (var v in x) s += v * v; return x.Length == 0 ? 0 : Math.Sqrt(s / x.Length); }
    private static double Db(double v) => 20 * Math.Log10(Math.Max(v, 1e-9));
}
