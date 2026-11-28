using NAudio.CoreAudioApi;

namespace BassSplit.Audio;

/// <summary>A render endpoint as stored in settings: ID plus names to re-find it if the ID changes
/// (USB devices get a new endpoint ID when moved to another port).</summary>
public sealed record DeviceRef(string Id, string InterfaceName, string EndpointName)
{
    public string Display => string.IsNullOrEmpty(InterfaceName) ? EndpointName : $"{EndpointName} ({InterfaceName})";
}

public static class DeviceCatalog
{
    public static DeviceRef ToRef(MMDevice d)
    {
        string iface = "", ep = "";
        try { iface = d.DeviceFriendlyName ?? ""; } catch { }
        try { ep = TryGetString(d, PropertyKeys.PKEY_Device_DeviceDesc) ?? d.FriendlyName; } catch { }
        return new DeviceRef(d.ID, iface, ep);
    }

    private static string? TryGetString(MMDevice d, PropertyKey key)
    {
        var props = d.Properties;
        return props.Contains(key) ? props[key].Value as string : null;
    }

    public static List<DeviceRef> ListRender(MMDeviceEnumerator en) => List(en, DataFlow.Render);

    /// <summary>Active microphones (for the room measurement).</summary>
    public static List<DeviceRef> ListCapture()
    {
        using var en = new MMDeviceEnumerator();
        return List(en, DataFlow.Capture);
    }

    private static List<DeviceRef> List(MMDeviceEnumerator en, DataFlow flow)
    {
        var list = new List<DeviceRef>();
        foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            try { list.Add(ToRef(d)); } catch { }
            d.Dispose();
        }
        return list;
    }

    public static List<DeviceRef> ListRender()
    {
        using var en = new MMDeviceEnumerator();
        return ListRender(en);
    }

    /// <summary>Find an active render device: exact ID first, then same interface + endpoint name.</summary>
    public static MMDevice? Resolve(MMDeviceEnumerator en, DeviceRef? want, DataFlow flow = DataFlow.Render)
    {
        if (want == null) return null;
        MMDevice? byName = null;
        foreach (var d in en.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            if (d.ID == want.Id) { byName?.Dispose(); return d; }
            if (byName == null && !string.IsNullOrEmpty(want.InterfaceName))
            {
                var r = ToRef(d);
                if (SameName(r, want)) { byName = d; continue; }
            }
            d.Dispose();
        }
        return byName;
    }

    /// <summary>
    /// Same physical device by name. Windows prefixes a USB device's name with "2- ", "3- " ...
    /// depending on enumeration order / port, so that prefix is ignored.
    /// </summary>
    public static bool SameName(DeviceRef a, DeviceRef b) =>
        a.EndpointName == b.EndpointName && a.InterfaceName.Length > 0 &&
        StripInstance(a.InterfaceName) == StripInstance(b.InterfaceName);

    private static string StripInstance(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"^\d+-\s*", "");

    /// <summary>First-run guesses: source = current default output, speaker output = a different device whose name contains "Realtek".</summary>
    public static (DeviceRef? source, DeviceRef? output) Guess()
    {
        using var en = new MMDeviceEnumerator();
        DeviceRef? src = null;
        if (en.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
        {
            using var d = en.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            src = ToRef(d);
        }
        var output = ListRender(en).FirstOrDefault(r => r.Id != src?.Id &&
            (r.InterfaceName.Contains("Realtek", StringComparison.OrdinalIgnoreCase) || r.EndpointName.Contains("Realtek", StringComparison.OrdinalIgnoreCase)));
        return (src, output);
    }
}
