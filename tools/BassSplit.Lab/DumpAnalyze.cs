namespace BassSplit.Lab;

/// <summary>"dumpanalyze": relay-out vs relay-in from the engine's debug dump (%TEMP%), 20 ms windows.</summary>
internal static class DumpAnalyze
{
    public static int Run(string[] args)
    {
        static float[] Load(string p) { var b = File.ReadAllBytes(p); var f = new float[b.Length / 4]; Buffer.BlockCopy(b, 0, f, 0, b.Length); return f; }
        var x = Load(Path.Combine(Path.GetTempPath(), "relay-in.f32"));
        var y = Load(Path.Combine(Path.GetTempPath(), "relay-out.f32"));
        int rate = 48000, win = rate / 50;
        int zeroWins = 0, total = 0;
        var line = new System.Text.StringBuilder();
        // Output window at t: find where in the input it came from (search +-3 s around the same index).
        int prev = int.MinValue;
        for (int t = rate; t + win < y.Length - rate; t += win * 5)
        {
            total++;
            double e = 0; for (int i = 0; i < win; i++) e += y[t + i] * (double)y[t + i];
            if (e < 1e-9) { zeroWins++; line.Append(" Z"); continue; }
            int lo = prev == int.MinValue ? -3 * rate : prev - 2000, hi = prev == int.MinValue ? 3 * rate : prev + 2000;
            int best = 0; double bc = double.MinValue, ee = 0;
            for (int lag = lo; lag < hi; lag++)
            {
                int j = t + lag; if (j < 0 || j + win >= x.Length) continue;
                double c = 0; for (int i = 0; i < win; i += 2) c += y[t + i] * x[j + i];
                if (c > bc) { bc = c; best = lag; }
            }
            double xx = 0; for (int i = 0; i < win; i += 2) { int j = t + best + i; xx += x[j] * (double)x[j]; }
            double corr = bc / Math.Sqrt(Math.Max(xx * (e / 2), 1e-30));
            line.Append($" {best}({corr:F2})");
            prev = best;
        }
        Console.WriteLine($"windows {total}, silent {zeroWins}");
        Console.WriteLine("lag(corr) per 100 ms:" + line);
        return 0;
    }
}
