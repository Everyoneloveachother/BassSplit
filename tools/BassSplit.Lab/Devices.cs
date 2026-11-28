using BassSplit.Audio;
using NAudio.CoreAudioApi;

namespace BassSplit.Lab;

internal static class Devices
{
    public static string? Opt(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    /// <summary>Source/output from --src/--out (substring match) or the same first-run guess the app uses.</summary>
    public static (DeviceRef? src, DeviceRef? dst) Pick(string[] args)
    {
        var (gs, gd) = DeviceCatalog.Guess();
        var all = DeviceCatalog.ListRender();
        DeviceRef? Find(string? n, DeviceRef? fallback) => n == null ? fallback
            : all.FirstOrDefault(d => d.Display.Contains(n, StringComparison.OrdinalIgnoreCase)) ?? throw new ArgumentException($"no render device matching '{n}'");
        return (Find(Opt(args, "--src"), gs), Find(Opt(args, "--out"), gd));
    }

    public static MMDevice Open(MMDeviceEnumerator en, DataFlow flow, string? nameContains, bool defaultIfNull = true)
    {
        if (nameContains == null && defaultIfNull) return en.GetDefaultAudioEndpoint(flow, Role.Multimedia);
        foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            if (d.FriendlyName.Contains(nameContains!, StringComparison.OrdinalIgnoreCase)) return d;
            d.Dispose();
        }
        throw new ArgumentException($"no active {flow} device matching '{nameContains}'");
    }
}
