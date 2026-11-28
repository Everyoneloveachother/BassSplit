using System.Runtime.InteropServices;

namespace BassSplit.Audio;

/// <summary>Small Win32 helpers: MMCSS thread registration and QPC time.</summary>
public static class Native
{
    [DllImport("avrt.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceCounter(out long value);

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceFrequency(out long value);

    private static readonly long QpcFreq = GetFreq();

    private static long GetFreq() { QueryPerformanceFrequency(out var f); return f; }

    /// <summary>Joins the "Pro Audio" MMCSS class. Returns a handle for <see cref="LeaveMmcss"/>.</summary>
    public static IntPtr EnterMmcss()
    {
        uint idx = 0;
        try { return AvSetMmThreadCharacteristicsW("Pro Audio", ref idx); }
        catch { return IntPtr.Zero; }
    }

    public static void LeaveMmcss(IntPtr h)
    {
        if (h != IntPtr.Zero) { try { AvRevertMmThreadCharacteristics(h); } catch { } }
    }

    /// <summary>Current time in 100 ns units on the same clock WASAPI uses for qpcPosition.</summary>
    public static long Now100ns()
    {
        QueryPerformanceCounter(out var c);
        return (long)((double)c * 10_000_000.0 / QpcFreq);
    }
}
