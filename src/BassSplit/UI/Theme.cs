using System.Windows;
using Microsoft.Win32;

namespace BassSplit.UI;

/// <summary>Swaps the palette dictionary (Dark / Light) live; "System" follows the Windows app theme.</summary>
internal static class Theme
{
    private static string _setting = "Dark";
    private static ResourceDictionary? _palette;
    private static bool _watching;

    public static bool IsDark { get; private set; } = true;
    public static event Action? Changed;

    public static void Init(Application app)
    {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = Uri("Dark") });
        app.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = Uri("Controls") });
        _palette = app.Resources.MergedDictionaries[0];
    }

    public static void Apply(string setting)
    {
        _setting = setting;
        bool dark = setting switch { "Light" => false, "System" => SystemIsDark(), _ => true };
        if (setting == "System" && !_watching)
        {
            _watching = true;
            SystemEvents.UserPreferenceChanged += (_, e) =>
            {
                if (e.Category == UserPreferenceCategory.General && _setting == "System")
                    Application.Current?.Dispatcher.BeginInvoke(() => Apply("System"));
            };
        }
        if (dark == IsDark && _palette != null && _palette.Source == Uri(dark ? "Dark" : "Light")) return;
        IsDark = dark;
        var dicts = Application.Current.Resources.MergedDictionaries;
        var next = new ResourceDictionary { Source = Uri(dark ? "Dark" : "Light") };
        int i = _palette != null ? dicts.IndexOf(_palette) : -1;
        if (i >= 0) dicts[i] = next; else dicts.Insert(0, next);
        _palette = next;
        Changed?.Invoke();
    }

    private static Uri Uri(string name) => new($"pack://application:,,,/BassSplit;component/Themes/{name}.xaml", UriKind.Absolute);

    private static bool SystemIsDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is not int v || v == 0;
        }
        catch { return true; }
    }
}
