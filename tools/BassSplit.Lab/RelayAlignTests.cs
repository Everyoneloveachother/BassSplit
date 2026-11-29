using BassSplit.Audio;

namespace BassSplit.Lab;

/// <summary>
/// Self-tests for the Discord relay's alignment on virtual packets. Real fault of 2026-11-28: the relay started while
/// the K7 was idle, the first loopback packets carried timestamps from before the silence, and the old code aligned on
/// them (0.36, 1.16 and 3.02 s off) until its third 3 s re-check: Discord on the speakers for 9 s.
/// </summary>
internal static class RelayAlignTests
{
    private const int Rate = 48000, Frames = 480;
    private const long TrueK = -2 * Frames;   // the relay clock already runs at the first packet, as in the real fault

    /// <summary>Feeds <paramref name="packets"/> packets; returns the packet of the first lock (-1 = none) and whether any lock was wrong.</summary>
    private static (int Lock, bool Wrong, int Moves, long K) Run(RelayAligner a, int packets, Func<int, double> staleSeconds, Func<int, long> trueK, int seed, double clockError = 50)
    {
        var rnd = new Random(seed);
        int locked = -1, moves = 0; bool wrong = false;
        for (int i = 0; i < packets; i++)
        {
            long index = (long)i * Frames;
            double t = 10 + i * (double)Frames / Rate;                      // when the packet's first frame was mixed
            double now = t + 0.010 + rnd.NextDouble() * 0.015;              // when we read the relay's clock
            double played = (now - 10) * Rate - trueK(i) + (rnd.NextDouble() * 2 - 1) * clockError;
            long qpc = (long)((t - staleSeconds(i)) * 1e7), clock = (long)(now * 1e7);
            if (!a.Due()) continue;
            switch (a.Update(index, Frames, qpc, played, clock, Rate))
            {
                case RelayAligner.Step.Aligned: if (locked < 0) locked = i; if (a.K != trueK(i)) wrong = true; break;
                case RelayAligner.Step.Moved: moves++; break;
            }
        }
        return (locked, wrong, moves, a.K);
    }

    public static void RunAll(Action<bool, string> check)
    {
        Console.WriteLine("Discord relay alignment (virtual packets)");
        var n = Run(new RelayAligner(), 3000, _ => 0, _ => TrueK, 1);
        check(n is { Wrong: false, Moves: 0 } && n.K == TrueK && n.Lock is > 0 and < 20, $"normal start: locked after {n.Lock + 1} packets, offset right, {n.Moves} moves in 30 s");
        foreach (double gap in new[] { 0.15, 0.36, 1.16, 3.02 })
            foreach (int stale in new[] { 1, 2, 20 })
            {
                var r = Run(new RelayAligner(), 1500, i => i < stale ? gap : 0, _ => TrueK, 2);
                check(!r.Wrong && r.Moves == 0 && r.K == TrueK && r.Lock >= stale && r.Lock < stale + 20, $"idle start, {stale,2} packets {gap:F2} s old: never locked wrong, locked at packet {r.Lock}");
            }
        // Too short for the age check (60 ms), long enough to be confirmed: must be corrected within half a second.
        var s = Run(new RelayAligner(), 60, i => i < 12 ? 0.06 : 0, _ => TrueK, 3);
        check(s.K == TrueK, $"12 packets 0.06 s old: offset right after 0.6 s ({s.Moves} moves)");
        // A real offset change (a stream glitched unseen) is followed at the next re-check, a single bad packet is not.
        var m = Run(new RelayAligner(), 1500, _ => 0, i => i < 500 ? TrueK : TrueK + 3 * Frames, 4);
        check(m.K == TrueK + 3 * Frames && m.Moves == 1, $"offset moved by 3 packets: followed, {m.Moves} move");
        var b = Run(new RelayAligner(), 3000, i => i % 331 == 330 ? 0.03 : 0, _ => TrueK, 5);
        check(b.K == TrueK && b.Moves == 0, "single odd timestamps: offset kept");
    }
}
