using System.Text.Json;
using System.Text.Json.Serialization;
using BassSplit.Audio;

namespace BassSplit;

/// <summary>User settings, stored as JSON in %APPDATA%\BassSplit\settings.json.</summary>
public sealed class AppSettings
{
    public int SchemaVersion { get; set; } = 1;
    public DeviceRef? Source { get; set; }
    public DeviceRef? Output { get; set; }
    public SplitMode Mode { get; set; } = SplitMode.Bass;
    /// <summary>Mode to return to when the hotkey/tray leaves Off.</summary>
    public SplitMode LastActiveMode { get; set; } = SplitMode.Bass;
    public double CrossoverHz { get; set; } = 100;
    public double GainDb { get; set; } = 0;
    public bool Mute { get; set; }
    public bool MonoSum { get; set; } = true;
    public string Hotkey { get; set; } = "Ctrl+Alt+B";
    /// <summary>Speaker alignment delay (ms). Measured 2026-11-27: speakers 7.2 ms ahead of the K7 at the mic in exclusive mode; minus 5.8 ms for 2 m of air = 1.5 ms.</summary>
    public double AlignDelayMs { get; set; } = 1.5;
    public const double MaxAlignDelayMs = 30;
    /// <summary>Speaker device in exclusive mode: ~15 ms less latency; other apps can't use that device meanwhile.</summary>
    public bool ExclusiveOutput { get; set; } = true;
    /// <summary>Keep Discord off the speakers: Discord outputs to a silent device, BassSplit relays it to the headphones and subtracts it from the speaker feed.</summary>
    public bool KeepDiscordOffSpeakers { get; set; }
    /// <summary>Show a small pop-up above the tray when the mode or mute is changed without the window (shortcut, tray middle-click).</summary>
    public bool ShowModePopup { get; set; } = true;
    /// <summary>"Dark" (default), "Light" or "System".</summary>
    public string Theme { get; set; } = "Dark";
    /// <summary>
    /// Where the panel sits once the user has dragged it: its left and bottom edge (DIPs); null = above the tray.
    /// The bottom edge, because the panel grows upward: a position stored by the top edge moved the panel
    /// whenever its height changed.
    /// </summary>
    public double? PanelLeft { get; set; }
    public double? PanelBottom { get; set; }
    /// <summary>Height of the panel while it shows the Settings page, once the user has dragged its edge (DIPs); null = default.</summary>
    public double? SettingsHeight { get; set; }
    /// <summary>Room correction on the speakers: cut-only bell filters (see PeakingEq). Off keeps the bands.</summary>
    public bool RoomEqEnabled { get; set; } = true;
    public List<EqBand> RoomEq { get; set; } = new();
    /// <summary>Last room measurement (speakers + room only), drawn on the Room correction page.</summary>
    public RoomCurve? RoomMeasurement { get; set; }
    /// <summary>Microphone for the room measurement; null = Windows default.</summary>
    public DeviceRef? Mic { get; set; }
    /// <summary>Learned clock offset between the two devices; lets the drift loop start already locked.</summary>
    public double LearnedDriftPpm { get; set; }

    public const double MinCrossover = 60, MaxCrossover = 200;
    public const double MinGainDb = -40, MaxGainDb = 12;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "BassSplit");
    public static string FilePath => Path.Combine(Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json);
                if (s != null) return s.Sanitized();
            }
        }
        catch
        {
            // Corrupt file: keep a copy for inspection and start from defaults.
            try { File.Copy(FilePath, FilePath + ".bad", true); } catch { }
        }
        return new AppSettings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Folder);
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }

    public AppSettings Sanitized()
    {
        CrossoverHz = Math.Clamp(double.IsFinite(CrossoverHz) ? CrossoverHz : 100, MinCrossover, MaxCrossover);
        GainDb = Math.Clamp(double.IsFinite(GainDb) ? GainDb : 0, MinGainDb, MaxGainDb);
        AlignDelayMs = Math.Clamp(double.IsFinite(AlignDelayMs) ? AlignDelayMs : 0, 0, MaxAlignDelayMs);
        if (!Enum.IsDefined(Mode)) Mode = SplitMode.Bass;
        if (!Enum.IsDefined(LastActiveMode) || LastActiveMode == SplitMode.Off) LastActiveMode = SplitMode.Bass;
        if (!double.IsFinite(LearnedDriftPpm) || Math.Abs(LearnedDriftPpm) > 1000) LearnedDriftPpm = 0;
        Hotkey ??= "";
        if (Theme is not ("Dark" or "Light" or "System")) Theme = "Dark";
        if (PanelLeft is { } pl && !double.IsFinite(pl)) PanelLeft = null;
        if (PanelBottom is { } pb && !double.IsFinite(pb)) PanelBottom = null;
        if (PanelLeft is null || PanelBottom is null) PanelLeft = PanelBottom = null;
        if (SettingsHeight is { } sh && !(sh >= 200 && sh <= 4000)) SettingsHeight = null; // the window clamps it to the screen
        // In place: the Room correction page holds on to the band objects.
        RoomEq ??= new();
        RoomEq.RemoveAll(b => b == null || !double.IsFinite(b.Hz) || !double.IsFinite(b.Db) || !double.IsFinite(b.Q) || b.Hz <= 0);
        if (RoomEq.Count > PeakingEq.MaxBands) RoomEq.RemoveRange(PeakingEq.MaxBands, RoomEq.Count - PeakingEq.MaxBands);
        foreach (var b in RoomEq)
        {
            b.Hz = Math.Clamp(b.Hz, PeakingEq.MinHz, PeakingEq.MaxHz);
            b.Db = Math.Clamp(b.Db, PeakingEq.MinDb, PeakingEq.MaxDb);
            b.Q = Math.Clamp(b.Q, PeakingEq.MinQ, PeakingEq.MaxQ);
        }
        if (RoomMeasurement is { } rm && (rm.Hz == null || rm.Db == null || rm.Valid == null || rm.Hz.Length != rm.Db.Length || rm.Hz.Length != rm.Valid.Length)) RoomMeasurement = null;
        return this;
    }
}
