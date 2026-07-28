using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace FakeFullscreen.Services;

public class OverlaySnapshot
{
    public string ProcessName { get; set; } = "";
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool ClickThrough { get; set; }
    public int Opacity { get; set; } = 100;
}

public class GameProfile
{
    public string RatioName { get; set; } = "";
    public double RatioW { get; set; }
    public double RatioH { get; set; }
    public bool Backdrop { get; set; } = true;
    public string Alignment { get; set; } = "Center";
    public bool AutoApply { get; set; }
    public List<OverlaySnapshot> Overlays { get; set; } = new();
}

public class AppSettings
{
    public uint HotkeyModifiers { get; set; } = 0x0002 | 0x0001; // Ctrl+Alt
    public uint HotkeyVk { get; set; } = 0x46;                   // F
    public string HotkeyDisplay { get; set; } = "Ctrl+Alt+F";

    // Panic hotkey — restores the game and every overlay at once
    public uint PanicModifiers { get; set; } = 0x0002 | 0x0001 | 0x0004; // Ctrl+Alt+Shift
    public uint PanicVk { get; set; } = 0x52;                            // R
    public string PanicDisplay { get; set; } = "Ctrl+Alt+Shift+R";

    public bool StartMinimized { get; set; }

    // Last-used UI selections, restored at startup
    public string LastRatioName { get; set; } = "21:9";
    public string LastCustomW { get; set; } = "2560";
    public string LastCustomH { get; set; } = "1080";
    public string LastAlignment { get; set; } = "Center";
    public bool LastBackdrop { get; set; } = true;
    public bool LastKeepApplied { get; set; } = true;
    public int LastMonitorIndex { get; set; }

    // Position of the floating click-through toggle pill (WPF DIP coordinates)
    public double CtButtonLeft { get; set; } = 16;
    public double CtButtonTop { get; set; } = 16;
    public Dictionary<string, GameProfile> Profiles { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

public static class SettingsService
{
    private static readonly string Dir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FakeFullscreen");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "FakeFullscreen";
    private const string TaskName = "FakeFullscreen";

    private static string BackupPath => FilePath + ".bak";

    public static AppSettings Load()
    {
        // Try the live file, then the backup — a truncated write must never silently
        // wipe every profile.
        foreach (var path in new[] { FilePath, BackupPath })
        {
            try
            {
                if (!File.Exists(path)) continue;
                var parsed = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
                if (parsed != null) return parsed;
            }
            catch { }
        }
        return new AppSettings();
    }

    /// <summary>Write atomically: a full temp file that replaces the original, keeping the
    /// previous version as a backup. A crash mid-write can never truncate the real file.</summary>
    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, json);

            if (File.Exists(FilePath))
                File.Replace(tmp, FilePath, BackupPath, ignoreMetadataErrors: true);
            else
                File.Move(tmp, FilePath);
        }
        catch { }
    }

    // The app runs elevated (requireAdministrator manifest); HKCU Run entries cannot elevate,
    // so autostart uses a scheduled task with highest run level instead.

    public static bool IsRunAtStartupEnabled()
    {
        try
        {
            return RunSchtasks($"/Query /TN \"{TaskName}\"") == 0;
        }
        catch { return false; }
    }

    public static void SetRunAtStartup(bool enable)
    {
        try
        {
            // Clean up the legacy Run-key entry from pre-admin builds either way
            using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                key.DeleteValue(RunValue, throwOnMissingValue: false);

            if (enable && Environment.ProcessPath is { } exe)
                RunSchtasks($"/Create /TN \"{TaskName}\" /TR \"\\\"{exe}\\\"\" /SC ONLOGON /RL HIGHEST /F");
            else
                RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
        }
        catch { }
    }

    private static int RunSchtasks(string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("schtasks.exe", args)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var p = System.Diagnostics.Process.Start(psi);
        if (p == null) return -1;
        p.WaitForExit(10000);
        return p.HasExited ? p.ExitCode : -1;
    }
}
