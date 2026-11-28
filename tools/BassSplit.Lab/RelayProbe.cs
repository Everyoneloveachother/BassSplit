using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit.Lab;

/// <summary>
/// "relayprobe [--src name] [--runs 3]": can the sample offset between a stream we render into the source
/// device and the source loopback be predicted from WASAPI timestamps alone? Plays quiet noise (our
/// "relay") into the source in shared mode, records the loopback with device positions + QPC stamps,
/// finds the true offset by correlation, and compares candidate predictions.
/// </summary>
internal static class RelayProbe
{
    public static int Run(string[] args)
    {
        int runs = int.TryParse(Devices.Opt(args, "--runs"), out var r) ? r : 3;
        for (int run = 0; run < runs; run++) { Once(args); Thread.Sleep(500); }
        return 0;
    }

    private static void Once(string[] args)
    {
        using var en = new MMDeviceEnumerator();
        using var dev = Devices.Open(en, DataFlow.Render, Devices.Opt(args, "--src") ?? "K7");
        int rate = dev.AudioClient.MixFormat.SampleRate;
        // Music reference: everything except this process (its 40 ms lag does not matter offline).
        var mus = new List<float>(rate * 5);
        using var others = new ProcessLoopbackCapture(Environment.ProcessId, rate, new PipelineStats(), _ => { });
        others.Tap = (st, _) => { lock (mus) for (int i = 0; i < st.Length; i += 2) mus.Add(st[i]); };
        others.Start();
        Thread.Sleep(100);

        // Loopback with per-packet device position and QPC.
        var lbClient = dev.AudioClient;
        var fmt = new SampleFormat(lbClient.MixFormat);
        var lbEv = new AutoResetEvent(false);
        lbClient.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback, 1_000_000, 0, lbClient.MixFormat, Guid.Empty);
        lbClient.SetEventHandle(lbEv.SafeWaitHandle.DangerousGetHandle());
        var lbCap = lbClient.AudioCaptureClient;
        var lb = new List<float>(rate * 4);
        var lbPk = new List<(int Index, long DevPos, long Qpc, long Arrival, int Frames)>();
        bool stop = false;
        var scratch = new float[rate * 2];
        var lbThread = new Thread(() =>
        {
            var h = Native.EnterMmcss();
            while (!stop)
            {
                lbEv.WaitOne(5);
                while (lbCap.GetNextPacketSize() > 0)
                {
                    IntPtr p = lbCap.GetBuffer(out int n, out var fl, out long devPos, out long qpc);
                    var s = scratch.AsSpan(0, n * 2);
                    if ((fl & AudioClientBufferFlags.Silent) != 0) s.Clear(); else fmt.ToStereo(p, s, n);
                    lbCap.ReleaseBuffer(n);
                    long now = Native.Now100ns();
                    lock (lb) { lbPk.Add((lb.Count, devPos, qpc, now, n)); for (int i = 0; i < n; i++) lb.Add(s[i * 2]); }
                }
            }
            Native.LeaveMmcss(h);
        }) { IsBackground = true, Priority = ThreadPriority.Highest };
        lbClient.Start();
        lbThread.Start();
        Thread.Sleep(300);

        // Relay: shared render stream with known noise; log write positions, padding and clock readings.
        var rc = dev.AudioClient;
        var rEv = new AutoResetEvent(false);
        rc.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.EventCallback, 0, 0, rc.MixFormat, Guid.Empty);
        rc.SetEventHandle(rEv.SafeWaitHandle.DangerousGetHandle());
        var render = rc.AudioRenderClient;
        var clock = rc.AudioClockClient;
        double freq = clock.Frequency;
        var rnd = new Random(11);
        float[] sig = new float[rate * 2];
        for (int i = 0; i < sig.Length; i++) sig[i] = (float)((rnd.NextDouble() * 2 - 1) * 0.03);
        long written = 0;
        var rLog = new List<(long Written, int Padding, long Arrival, double ClockFrames, long ClockQpc)>();
        var buf = new float[rc.BufferSize * 2];
        void Fill()
        {
            int pad = rc.CurrentPadding, space = rc.BufferSize - pad;
            if (space > 0)
            {
                for (int i = 0; i < space; i++) { float v = written + i < sig.Length ? sig[written + i] : 0; buf[i * 2] = buf[i * 2 + 1] = v; }
                IntPtr p = render.GetBuffer(space);
                fmt.FromStereo(buf.AsSpan(0, space * 2), p, space);
                render.ReleaseBuffer(space, AudioClientBufferFlags.None);
                written += space;
            }
            clock.GetPosition(out ulong pos, out ulong qpcPos);
            rLog.Add((written, pad, Native.Now100ns(), (double)pos * rate / freq, (long)qpcPos));
        }
        Fill();
        rc.Start();
        while (written < sig.Length + rate / 2) { rEv.WaitOne(50); Fill(); }
        Thread.Sleep(200);
        stop = true; lbThread.Join();
        rc.Stop(); lbClient.Stop();

        others.Tap = null;
        float[] x; lock (lb) x = lb.ToArray();
        float[] m; lock (mus) m = mus.ToArray();
        {
            // Align the music reference on loopback samples before the relay started, then remove it.
            int at = rate / 20, seg = rate / 5, bestM = 0; double bc = double.MinValue;
            for (int o = -rate / 2; o < rate / 2; o++)
            {
                double c = 0; for (int i = 0; i < seg; i += 4) { int j = at + i + o; if (j >= 0 && j < m.Length) c += x[at + i] * m[j]; }
                if (c > bc) { bc = c; bestM = o; }
            }
            for (int i = 0; i < x.Length; i++) { int j = i + bestM; if (j >= 0 && j < m.Length) x[i] -= m[j]; }
        }
        // True offset K: loopback index c holds relay position c - K.
        int trueK = int.MinValue; double best = double.MinValue;
        for (int k = 0; k < x.Length - rate; k++)
        {
            double c = 0;
            for (int i = rate / 4; i < rate / 4 + 4800; i += 2) { int j = k + i; if (j < x.Length) c += x[j] * sig[i]; }
            if (c > best) { best = c; trueK = k; }
        }
        // Verify exactness at trueK.
        double e0 = 0, e1 = 0;
        for (int i = rate / 4; i < rate + rate / 4; i++) { int j = trueK + i; if (j >= x.Length) break; e0 += x[j] * (double)x[j]; double d = x[j] - sig[i]; e1 += d * d; }

        // Prediction A: from the render clock (QPC of a played position) vs loopback packet QPC stamps.
        // loopback index at time t: c(t) = pk.Index + (t - pk.Qpc) * rate ; relay pos at time t: p(t) = ClockFrames + (t - ClockQpc) * rate
        var pk0 = lbPk.Where(p => p.Qpc > 0).Skip(lbPk.Count / 2).First();
        var rl = rLog[rLog.Count / 2];
        double tRef = rl.ClockQpc / 1e7;
        double cAt = pk0.Index + (tRef - pk0.Qpc / 1e7) * rate;
        double kA = cAt - rl.ClockFrames;
        // Both streams start on an engine-pass boundary, so the offset is a whole number of passes:
        // round the clock estimate (which is ~1 ms early) to whole 480-frame passes.
        int quantum = lbPk[lbPk.Count / 2].Frames;
        int kPred = (int)Math.Round(kA / quantum) * quantum;
        double n0 = 0, n1 = 0;
        for (int i = rate / 10; i < sig.Length - rate / 10; i++) { int j = kPred + i; if (j >= x.Length) break; n0 += sig[i] * (double)sig[i]; double d = x[j] - sig[i]; n1 += d * d; }
        string verdict = kPred == trueK ? "matches" : "WRONG";
        Console.WriteLine($"true K {trueK} (cancels {10 * Math.Log10(e0 / Math.Max(e1, 1e-30)):F0} dB) | clock estimate {kA:F1} -> whole passes of {quantum}: {kPred} {verdict} | " +
                          $"cancellation using only the prediction: {10 * Math.Log10(n0 / Math.Max(n1, 1e-30)):F0} dB");
        lbCap.Dispose(); lbClient.Dispose(); render.Dispose(); clock.Dispose(); rc.Dispose();
    }
}
