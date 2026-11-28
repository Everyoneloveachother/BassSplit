using System.Diagnostics;
using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit.Lab;

internal static class Probe
{
    public static int Devices()
    {
        using var en = new MMDeviceEnumerator();
        string def = en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
            ? en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia).ID : "";
        foreach (var flow in new[] { DataFlow.Render, DataFlow.Capture })
        {
            Console.WriteLine($"== {flow} ==");
            foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                try
                {
                    var c = d.AudioClient;
                    var f = new SampleFormat(c.MixFormat);
                    Console.WriteLine($"{(d.ID == def ? "*" : " ")} {d.FriendlyName}\n    {f}  default period {c.DefaultDevicePeriod / 1e4:F2} ms, min {c.MinimumDevicePeriod / 1e4:F2} ms\n    {d.ID}");
                    c.Dispose();
                    if (flow == DataFlow.Render)
                    {
                        using var ev = new AutoResetEvent(false);
                        using var rs = new RenderStream(d.ID, allowLowLatency: false, ev.SafeWaitHandle.DangerousGetHandle());
                        Console.WriteLine($"    shared-mode engine periods (IAudioClient3): min {rs.SharedMin} / fundamental {rs.SharedFundamental} / default {rs.SharedDefault} frames");
                    }
                }
                catch (Exception ex) { Console.WriteLine($"  {d.FriendlyName}: {ex.Message}"); }
                d.Dispose();
            }
        }
        return 0;
    }

    /// <summary>Lists audio sessions (apps) on a render device — who blocks exclusive mode.</summary>
    public static int Sessions(string? name)
    {
        using var en = new MMDeviceEnumerator();
        using var dev = Lab.Devices.Open(en, DataFlow.Render, name);
        Console.WriteLine($"sessions on {dev.FriendlyName}:");
        var mgr = dev.AudioSessionManager;
        mgr.RefreshSessions();
        var s = mgr.Sessions;
        for (int i = 0; i < s.Count; i++)
        {
            var c = s[i];
            string proc = "";
            try { proc = c.IsSystemSoundsSession ? "System sounds" : System.Diagnostics.Process.GetProcessById((int)c.GetProcessID).ProcessName; } catch { proc = $"pid {c.GetProcessID}"; }
            Console.WriteLine($"  {c.State,-22} {proc}  {c.DisplayName}");
        }
        return 0;
    }

    /// <summary>Opens an event-driven loopback stream on the source and counts events vs packets.</summary>
    public static int LoopbackEvents(string? name)
    {
        using var en = new MMDeviceEnumerator();
        using var dev = Lab.Devices.Open(en, DataFlow.Render, name);
        Console.WriteLine($"loopback on: {dev.FriendlyName}");
        var c = dev.AudioClient;
        var ev = new AutoResetEvent(false);
        c.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback, 1_000_000, 0, c.MixFormat, Guid.Empty);
        c.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle());
        var cap = c.AudioCaptureClient;
        c.Start();
        int events = 0, timeouts = 0, packets = 0, frames = 0, silent = 0;
        var sw = Stopwatch.StartNew();
        var gaps = new List<double>();
        double last = 0;
        while (sw.Elapsed.TotalSeconds < 3)
        {
            if (ev.WaitOne(100)) events++; else timeouts++;
            int n;
            while ((n = cap.GetNextPacketSize()) > 0)
            {
                cap.GetBuffer(out int fr, out var fl, out _, out _);
                cap.ReleaseBuffer(fr);
                packets++; frames += fr;
                if ((fl & AudioClientBufferFlags.Silent) != 0) silent++;
                double t = sw.Elapsed.TotalMilliseconds;
                if (last > 0) gaps.Add(t - last);
                last = t;
            }
        }
        c.Stop(); c.Dispose();
        Console.WriteLine($"3 s: events={events} timeouts={timeouts} packets={packets} (silent {silent}) frames={frames}");
        if (gaps.Count > 0)
        {
            gaps.Sort();
            Console.WriteLine($"packet interval ms: median {gaps[gaps.Count / 2]:F2}, p99 {gaps[(int)(gaps.Count * 0.99)]:F2}, max {gaps[^1]:F2}");
        }
        return 0;
    }
}
