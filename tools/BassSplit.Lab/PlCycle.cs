using BassSplit.Audio;

namespace BassSplit.Lab;

/// <summary>"plcycle [n]": start/stop a process loopback capture n times in one process (must never fail).</summary>
internal static class PlCycle
{
    public static int Run(string[] args)
    {
        int n = args.Length > 1 && int.TryParse(args[1], out var v) ? v : 10;
        int ok = 0;
        for (int i = 0; i < n; i++)
        {
            try
            {
                int packets = 0;
                using (var c = new ProcessLoopbackCapture(Environment.ProcessId, 48000, new PipelineStats(), _ => { }))
                {
                    c.Tap = (_, _) => packets++;
                    c.Start();
                    Thread.Sleep(150);
                }
                ok++;
                Console.WriteLine($"cycle {i + 1}: ok ({packets} packets)");
            }
            catch (Exception ex) { Console.WriteLine($"cycle {i + 1}: FAILED {ex.Message}"); }
        }
        Console.WriteLine($"{ok}/{n} cycles ok");
        return ok == n ? 0 : 1;
    }
}
