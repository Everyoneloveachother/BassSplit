using System.Diagnostics;
using BassSplit.Audio;

namespace BassSplit.Lab;

/// <summary>
/// "meter [seconds]": speaker output peak next to the Discord relay's input peak, from the running app's shared memory.
/// With nothing but Discord playing, the output must stay at silence while the input moves: anything else is a leak.
/// Takes the meter the panel shows, so keep the panel closed meanwhile.
/// </summary>
internal static class Meter
{
    public static int Run(string[] args)
    {
        int seconds = args.Length > 1 && int.TryParse(args[1], out var s) ? s : 20;
        EngineLink? link = null;
        foreach (var p in Process.GetProcessesByName("BassSplit"))
            try { link = EngineLink.Open($"BassSplit.Engine.{p.Id}"); break; } catch (FileNotFoundException) { }
        if (link == null) { Console.WriteLine("BassSplit is not running."); return 1; }
        using (link)
        {
            link.MeterTake();
            float worstOut = 0, maxIn = 0; int talking = 0, leaking = 0;
            for (int i = 0; i < seconds * 4; i++)
            {
                Thread.Sleep(250);
                var (l, r, _) = link.MeterTake();
                if (!link.TryReadStatus(out var st)) continue;
                float o = Math.Max(l, r), n = st.RelayInPeak;
                if (n > 0.001f) { talking++; if (o > 1e-5f) leaking++; worstOut = Math.Max(worstOut, o); maxIn = Math.Max(maxIn, n); }
                if (i % 4 == 0) Console.WriteLine($"{DateTime.Now:HH:mm:ss.f} relay in {Db(n),7:F1} dB{(st.RelayMuted != 0 ? " (muted)" : "")}, speakers {Db(o),7:F1} dB");
            }
            Console.WriteLine($"Discord audible in {talking} of {seconds * 4} windows (up to {Db(maxIn):F1} dB); speakers then at most {Db(worstOut):F1} dB, above -100 dB in {leaking}");
        }
        return 0;
    }

    private static double Db(float v) => v <= 1e-9f ? -180 : 20 * Math.Log10(v);
}
