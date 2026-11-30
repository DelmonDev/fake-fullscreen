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

/// <summary>One set of AMD driver colour values. Units are the driver's own: saturation and
/// contrast 0–200 (100 = neutral), brightness −100–100, hue −30–30, temperature in kelvin.</summary>
public class ColorSettings
{
    public int Saturation { get; set; } = 100;
    public int Brightness { get; set; }
    public int Contrast { get; set; } = 100;
    public int Hue { get; set; }
    public int Temperature { get; set; } = 6500;

    public int Get(ColorKind kind) => kind switch
    {
        ColorKind.Saturation => Saturation,
        ColorKind.Brightness => Brightness,
        ColorKind.Contrast => Contrast,
        ColorKind.Hue => Hue,
        ColorKind.Temperature => Temperature,
        _ => 0
    };

    public void Set(ColorKind kind, int value)
    {
        switch (kind)
        {
            case ColorKind.Saturation: Saturation = value; break;
            case ColorKind.Brightness: Brightness = value; break;
            case ColorKind.Contrast: Contrast = value; break;
            case ColorKind.Hue: Hue = value; break;
            case ColorKind.Temperature: Temperature = value; break;
        }
    }

    public ColorSettings Clone() => (ColorSettings)MemberwiseClone();
}

public class GameProfile
{
    public string RatioName { get; set; } = "";
    public double RatioW { get; set; }
    public double RatioH { get; set; }
    public bool Backdrop { get; set; } = true;
    public string Alignment { get; set; } = "Center";
    public bool AutoApply { get; set; }

    /// <summary>Switch the display to a real mode of this ratio while applied, so the GPU
    /// stretches the game over the whole panel instead of letterboxing it.</summary>
    public bool Stretch { get; set; }

    /// <summary>"1920x1440" — display mode to switch to while this game holds focus; the
    /// display returns to its normal mode when focus leaves. Empty = off. Independent of
    /// Apply: works for a profiled game even when fake fullscreen is not applied.</summary>
    public string FocusRes { get; set; } = "";

    /// <summary>After a focus-resolution switch, send Alt+Enter twice to the game. Toggling
    /// fullscreen off and on makes engines that cache the desktop size (Unity borderless)
    /// re-read it, so the UI lays out for the new resolution.</summary>
    public bool FocusResRefresh { get; set; }

    /// <summary>Keep the focus resolution after the game loses focus, until its process exits,
    /// so Alt+Tab does not trigger a mode switch each way.</summary>
    public bool FocusResHold { get; set; }

    /// <summary>Apply <see cref="Color"/> through the AMD driver while this game holds focus.
    /// Like FocusRes, independent of Apply.</summary>
    public bool ColorEnabled { get; set; }
    public ColorSettings? Color { get; set; }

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
    public bool LastStretch { get; set; }
    public int LastMonitorIndex { get; set; }

    // Position of the floating click-through toggle pill (WPF DIP coordinates)
    public double CtButtonLeft { get; set; } = 16;
    public double CtButtonTop { get; set; } = 16;

    /// <summary>Set once the user drags the pill somewhere deliberately. Auto-parking then
    /// leaves it alone, so a chosen position survives every reappearance and restart.</summary>
    public bool CtButtonUserPlaced { get; set; }

    /// <summary>Colour restored whenever no colour-profiled game is focused. Captured from the
    /// driver on first run, so it starts out as whatever Adrenalin was set to.</summary>
    public ColorSettings? DesktopColor { get; set; }

    /// <summary>True while a game's colour is on the display. The driver keeps it after a
    /// crash, so a set flag at startup means the desktop colour must be put back.</summary>
    public bool ColorDirty { get; set; }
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
        // Full path: we run elevated, and a bare name searches the exe's own folder first,
        // where a planted schtasks.exe would run as admin.
        var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        var psi = new System.Diagnostics.ProcessStartInfo(schtasks, args)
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
