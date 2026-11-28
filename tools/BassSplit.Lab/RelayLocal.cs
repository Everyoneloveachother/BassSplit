using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit.Lab;

/// <summary>
/// "relaylocal [--seconds 5]": runs AppRelay inside this process against a child process that plays known
/// noise into the dummy device, records exactly what the relay renders (process capture of this process)
/// and compares it with the noise. Isolates the relay from the engine/UI.
/// "playnoise &lt;device&gt; &lt;seconds&gt; &lt;seed&gt;": helper child.
/// </summary>
internal static class RelayLocal
{
    public static float[] Noise(int rate, int seconds, int seed, float amp = 0.1f)
    {
        var rnd = new Random(seed);
        var s = new float[rate * seconds];
        for (int i = 0; i < s.Length; i++) s[i] = (float)((rnd.NextDouble() * 2 - 1) * amp);
        return s;
    }

    public static int PlayNoise(string[] args)
    {
        using var en = new MMDeviceEnumerator();
        using var d = Devices.Open(en, DataFlow.Render, args[1]);
        int seconds = int.Parse(args[2]), seed = int.Parse(args[3]);
        // Optional: also record the source loopback, like Discord's echo cancellation does.
        using var rec = args.Contains("--record-k7") ? new TimedCapture(Devices.Open(en, DataFlow.Render, "K7"), loopback: true) : null;
        Thread.Sleep(1500);
        // "--level 0.001": quiet noise, for long relay runs that only need an active session.
        float amp = float.TryParse(Devices.Opt(args, "--level"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var lv) ? lv : 0.1f;
        using var p = new SignalPlayer(d, r => Noise(r, seconds, seed, amp));
        p.PlayBlocking();
        return 0;
    }

    public static int Run(string[] args)
    {
        int seconds = int.TryParse(Devices.Opt(args, "--seconds"), out var s) ? s : 5;
        using var en = new MMDeviceEnumerator();
        using var src = Devices.Open(en, DataFlow.Render, "K7");
        int rate = src.AudioClient.MixFormat.SampleRate;
        var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!, $"playnoise AMD {seconds + 6} 9" + (args.Contains("--child-records") ? " --record-k7" : "")) { UseShellExecute = false });
        Thread.Sleep(300);
        var outBuf = new List<float>(rate * (seconds + 8));
        using var self = new ProcessLoopbackCapture(Environment.ProcessId, rate, new PipelineStats(), _ => { }, includeInstead: true);
        self.Tap = (st, _) => { lock (outBuf) for (int i = 0; i < st.Length; i += 2) outBuf.Add(st[i]); };
        self.Start();
        using var relay = new AppRelay(src.ID, rate, child!.Id, null, ex => Console.WriteLine("relay fault: " + ex.Message));
        relay.Start();
        Thread.Sleep((seconds + 6) * 1000);
        self.Tap = null;
        child.WaitForExit(3000);
        Console.WriteLine($"relay events: {string.Join(" | ", relay.Stats.Events)}");
        Console.WriteLine($"relay level {relay.Stats.LevelMs:F1} ms target {relay.Stats.TargetLevelMs:F1}, drift {relay.Stats.DriftPpm:F1} ppm, corr {relay.Stats.CorrectionPpm:F1} ppm, underruns {relay.Stats.Underruns}");
        float[] x; lock (outBuf) x = outBuf.ToArray();
        var sig = Noise(rate, seconds + 6, 9);
        double rms = Math.Sqrt(x.Select(v => (double)v * v).Average());
        Console.WriteLine($"relay output RMS {20 * Math.Log10(rms + 1e-12):F1} dBFS (noise RMS {20 * Math.Log10(0.1 / Math.Sqrt(3)):F1})");
        var m = typeof(RelayTest).GetMethod("ReportFree", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        m.Invoke(null, new object[] { "relay output vs noise", x, sig.Skip(rate * 3).ToArray(), rate });
        return 0;
    }
}
