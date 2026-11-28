using Microsoft.Win32;

namespace BassSplit;

/// <summary>"Start with Windows" via the per-user Run key (no admin needed).</summary>
internal static class StartupRegistration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "BassSplit";

    private static string Command => $"\"{Environment.ProcessPath}\" --tray";

    public static bool IsEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) is string s && s.Length > 0;
        }
    }

    /// <summary>True if enabled and pointing at this exe (a moved exe leaves a stale entry).</summary>
    public static bool PointsHere
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(ValueName) is string s && string.Equals(s, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool enable)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (enable) k.SetValue(ValueName, Command);
        else k.DeleteValue(ValueName, false);
    }
}
