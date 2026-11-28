using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit.Lab;

/// <summary>
/// "cancel [--src name] [--seconds 6]": feasibility test for removing a stream we play ourselves from the
/// source loopback. Plays known noise into the source device (shared mode), records the source loopback,
/// finds the sample offset, subtracts the noise, and reports how deeply it cancels and whether the offset
/// stays constant. Exact digital mixing should give a gain of 1.0000 and deep cancellation.
/// </summary>
internal static class Cancel
{
    public static int Run(string[] args)
    {
        int seconds = int.TryParse(Devices.Opt(args, "--seconds"), out var s) ? s : 6;
        using var en = new MMDeviceEnumerator();
        using var dev = Devices.Open(en, DataFlow.Render, Devices.Opt(args, "--src") ?? "K7");
        using var cap = new TimedCapture(dev, loopback: true);
        // Everything except this process = the music; lets the analysis remove it (its 40 ms lag is irrelevant offline).
        var others = new List<float>(cap.Rate * (seconds + 3));
        using var proc = new ProcessLoopbackCapture(Environment.ProcessId, cap.Rate, new PipelineStats(), _ => { });
        proc.Tap = (st, _) => { lock (others) for (int i = 0; i < st.Length; i += 2) others.Add(st[i]); };
        proc.Start();
        Thread.Sleep(300);

        int rate = cap.Rate;
        var rnd = new Random(7);
        float[] sig = new float[rate * seconds];
        for (int i = 0; i < sig.Length; i++) sig[i] = (float)((rnd.NextDouble() * 2 - 1) * 0.05);
        int startIndex;
        lock (cap.Samples) startIndex = cap.Samples.Count;
        using (var player = new SignalPlayer(dev, _ => sig)) player.PlayBlocking();
        Thread.Sleep(300);
        float[] lb = cap.Snapshot();
        proc.Tap = null;
        float[] mus; lock (others) mus = others.ToArray();
        // Remove the music: find where the music capture lines up with the loopback (outside the noise first).
        {
            int seg = rate, at = Math.Max(0, startIndex - rate - seg); if (at + seg > lb.Length) at = 0;
            int bestM = 0; double bc = double.MinValue;
            for (int m = -(int)(rate * 1.5); m < (int)(rate * 1.5); m++)
            {
                double c = 0; for (int i = 0; i < seg; i += 8) { int j = at - m + i; if (j >= 0 && j < mus.Length) c += lb[at + i] * mus[j]; }
                if (c > bc) { bc = c; bestM = m; }
            }
            // refine gain: the per-app capture might be scaled differently
            double s1 = 0, s2 = 0; for (int i = 0; i < seg; i++) { int j = at - bestM + i; if (j >= 0 && j < mus.Length) { s1 += lb[at + i] * (double)mus[j]; s2 += mus[j] * (double)mus[j]; } }
            Console.WriteLine($"music path gain {s1 / Math.Max(s2, 1e-30):F5}");
            // lb[x] contains mus[x - bestM]
            double before = 0, after = 0; int cnt = 0;
            float[] clean = new float[lb.Length];
            for (int x = 0; x < lb.Length; x++) { int j = x - bestM; clean[x] = lb[x] - (j >= 0 && j < mus.Length ? mus[j] : 0); }
            for (int x = at; x < at + seg; x++) { before += lb[x] * (double)lb[x]; after += clean[x] * (double)clean[x]; cnt++; }
            Console.WriteLine($"music removed using the per-app capture (offset {bestM}): {10 * Math.Log10(before / cnt + 1e-30):F1} dBFS -> {10 * Math.Log10(after / cnt + 1e-30):F1} dBFS before the noise");
            lb = clean;
        }
        Console.WriteLine($"recorded {lb.Length / (double)rate:F1} s of loopback, played {seconds} s of noise at -26 dBFS");

        int Offset(int sigFrom, int len)
        {
            // Where does sig[sigFrom..] sit in the loopback? Search 0..1 s after the recording index at play start.
            int best = -1; double bestC = double.MinValue;
            for (int k = startIndex - rate / 10; k < startIndex + rate; k++)
            {
                if (k + sigFrom < 0 || k + sigFrom + len >= lb.Length) continue;
                double c = 0;
                for (int i = 0; i < len; i += 4) c += sig[sigFrom + i] * lb[k + sigFrom + i];
                if (c > bestC) { bestC = c; best = k; }
            }
            return best;
        }
        int win = rate / 2;
        int kA = Offset(rate / 2, win), kB = Offset(sig.Length - rate - win, win);
        Console.WriteLine($"offset at start {kA}, near end {kB} -> {(kA == kB ? "constant (same clock, no drift)" : "MOVED")}");
        int k0 = kA;

        // Least-squares gain and residual over the middle of the noise.
        int from = rate / 2, to = sig.Length - rate / 2;
        double sn = 0, nn = 0, ll = 0;
        for (int i = from; i < to; i++) { double n = sig[i], l = lb[k0 + i]; sn += n * l; nn += n * n; ll += l * l; }
        double g = sn / nn;
        double rr = 0, rrUnit = 0;
        for (int i = from; i < to; i++) { double l = lb[k0 + i]; double r = l - g * sig[i]; rr += r * r; double u = l - sig[i]; rrUnit += u * u; }
        // What is left of the noise in the residual (music, if any, is uncorrelated and shows up as the floor).
        double leftNoise = 0;
        for (int lag = -2; lag <= 2; lag++)
        {
            double c = 0;
            for (int i = from + 4; i < to - 4; i++) c += (lb[k0 + i] - sig[i]) * sig[i + lag];
            leftNoise += c * c / nn;
        }
        Console.WriteLine($"gain {g:F5} (1.00000 = untouched sum); noise {10 * Math.Log10(nn / (to - from)):F1} dBFS, " +
                          $"loopback {10 * Math.Log10(ll / (to - from)):F1} dBFS, after subtracting {10 * Math.Log10(Math.Max(rrUnit, 1e-30) / (to - from)):F1} dBFS");
        Console.WriteLine($"noise left in the residual: {10 * Math.Log10(Math.Max(leftNoise, 1e-30) / nn):F1} dB relative to the noise (cancellation depth)");
        return 0;
    }
}
