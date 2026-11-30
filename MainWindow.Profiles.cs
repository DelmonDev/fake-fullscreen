using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FakeFullscreen.Models;
using FakeFullscreen.Services;

namespace FakeFullscreen;

/// <summary>Profile editor on the Profiles tab: create, rename, duplicate and edit every
/// field of a profile without the game running. Each change is saved straight away, like
/// the rest of the app; the running game picks it up the next time it is focused or applied.</summary>
public partial class MainWindow
{
    private const string FocusResOff = "Off";
    private const string RunningPlaceholder = "Pick a running game…";
    private static readonly string[] Alignments = { "Center", "Top", "Bottom" };

    private bool _loadingEditor;
    private List<string>? _displayModes;

    private ProfileVm? EditedProfile => ProfilesList.SelectedItem as ProfileVm;

    private void InitProfileEditor()
    {
        EdRatio.ItemsSource = RatioCombo.ItemsSource;
        EdAlign.ItemsSource = Alignments;
    }

    /// <summary>Resolutions the display offers, read once and again on Rescan.</summary>
    private List<string> DisplayModes(bool rescan = false)
    {
        if (rescan || _displayModes == null)
            _displayModes = FocusResolutionService.ListModes();
        return _displayModes;
    }

    private void FillFocusResOptions(string current)
    {
        var options = new List<string> { FocusResOff };
        options.AddRange(DisplayModes());
        // A saved mode the display no longer lists must still show as selected
        if (current.Length > 0 && !options.Contains(current)) options.Add(current);
        EdFocusRes.ItemsSource = options;
        EdFocusRes.SelectedItem = current.Length > 0 ? current : FocusResOff;
    }

    private void FillRunningGames()
    {
        var names = _allWindows
            .Select(w => w.ProcessName)
            .Where(n => n.Length > 0 && !n.Equals("FakeFullscreen", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
        EdRunning.ItemsSource = new[] { RunningPlaceholder }.Concat(names).ToList();
        EdRunning.SelectedIndex = 0;
    }

    /// <summary>Show the editor for <paramref name="vm"/>, or hide it when nothing is selected.</summary>
    private void LoadEditor(ProfileVm? vm)
    {
        ProfileEditor.Visibility = vm == null ? Visibility.Collapsed : Visibility.Visible;
        if (vm == null) return;

        _loadingEditor = true;
        try
        {
            var p = vm.Profile;
            EdName.Text = vm.Key;
            FillRunningGames();

            var ratios = (RatioItem[])EdRatio.ItemsSource;
            var ratio = ratios.FirstOrDefault(r => r.Name == p.RatioName) ?? ratios.First(r => r.IsCustom);
            EdRatio.SelectedItem = ratio;
            EdCustomW.Text = p.RatioW.ToString(CultureInfo.InvariantCulture);
            EdCustomH.Text = p.RatioH.ToString(CultureInfo.InvariantCulture);
            EdCustomPanel.Visibility = ratio.IsCustom ? Visibility.Visible : Visibility.Collapsed;

            EdAlign.SelectedItem = Alignments.Contains(p.Alignment) ? p.Alignment : "Center";
            EdBackdrop.IsChecked = p.Backdrop;
            EdStretch.IsChecked = p.Stretch;
            EdAuto.IsChecked = p.AutoApply;

            FillFocusResOptions(p.FocusRes);
            EdHold.IsChecked = p.FocusResHold;
            EdRefresh.IsChecked = p.FocusResRefresh;

            EdColorText.Text = p is { ColorEnabled: true, Color: { } c }
                ? $"On: saturation {c.Saturation}%, brightness {c.Brightness}, contrast {c.Contrast}"
                : "Off";
        }
        finally
        {
            _loadingEditor = false;
        }
    }

    /// <summary>Any editor field changed: write all fields back to the profile and save.</summary>
    private void EdField_Changed(object sender, RoutedEventArgs e)
    {
        if (_loadingEditor || EditedProfile is not { } vm) return;
        var p = vm.Profile;

        if (EdRatio.SelectedItem is RatioItem ratio)
        {
            EdCustomPanel.Visibility = ratio.IsCustom ? Visibility.Visible : Visibility.Collapsed;
            if (!ratio.IsCustom)
            {
                p.RatioName = ratio.Name;
                p.RatioW = ratio.W;
                p.RatioH = ratio.H;
            }
            else if (TryParsePositive(EdCustomW.Text, out var w) && TryParsePositive(EdCustomH.Text, out var h))
            {
                p.RatioName = ratio.Name;
                p.RatioW = w;
                p.RatioH = h;
            }
            // An unfinished custom ratio keeps the last valid one until both numbers parse
        }

        p.Alignment = EdAlign.SelectedItem as string ?? "Center";
        p.Backdrop = EdBackdrop.IsChecked == true;
        p.Stretch = EdStretch.IsChecked == true;
        p.AutoApply = EdAuto.IsChecked == true;
        p.FocusRes = EdFocusRes.SelectedItem is string mode && mode != FocusResOff ? mode : "";
        p.FocusResHold = EdHold.IsChecked == true;
        p.FocusResRefresh = EdRefresh.IsChecked == true;

        SettingsService.Save(_settings);
        vm.NotifySummary();
    }

    private static bool TryParsePositive(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value > 0;

    /// <summary>"Game.exe " → "Game": profiles are keyed by process name without the extension.</summary>
    private static string CleanProcessName(string text)
    {
        var name = text.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4].TrimEnd();
        return name;
    }

    private string UniqueProfileName(string baseName)
    {
        var name = baseName;
        for (int i = 2; _settings.Profiles.ContainsKey(name); i++) name = $"{baseName}-{i}";
        return name;
    }

    private void EdRunning_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingEditor || EdRunning.SelectedItem is not string name || name == RunningPlaceholder) return;
        EdName.Text = name;
        EdName.Focus();
        EdName.CaretIndex = EdName.Text.Length;
        Status($"Press Rename (or Enter) to match this profile to {name}.");
    }

    private void EdName_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        RenameEditedProfile();
        e.Handled = true;
    }

    private void EdRename_Click(object sender, RoutedEventArgs e) => RenameEditedProfile();

    private void RenameEditedProfile()
    {
        if (EditedProfile is not { } vm) return;
        var name = CleanProcessName(EdName.Text);
        if (name.Length == 0)
        {
            StatusError("Enter the game's process name, e.g. cod for cod.exe.");
            EdName.Text = vm.Key;
            return;
        }
        if (name == vm.Key) return;
        if (!name.Equals(vm.Key, StringComparison.OrdinalIgnoreCase) && _settings.Profiles.ContainsKey(name))
        {
            StatusError($"A profile for \"{name}\" already exists. Delete or rename that one first.");
            return;
        }

        _settings.Profiles.Remove(vm.Key);
        _settings.Profiles[name] = vm.Profile;
        SettingsService.Save(_settings);
        RefreshProfiles(select: name);
        Status($"Profile \"{vm.Key}\" renamed to \"{name}\".");
    }

    private void NewProfile_Click(object sender, RoutedEventArgs e)
    {
        // Named after the window selected in the list when it has no profile yet
        string? fromWindow = WindowList.SelectedItem is WindowEntry w && w.ProcessName.Length > 0
            ? w.ProcessName : null;
        if (fromWindow != null && _settings.Profiles.ContainsKey(fromWindow))
        {
            RefreshProfiles(select: fromWindow);
            Status($"{fromWindow} already has a profile. It is open in the editor.");
            return;
        }

        var name = fromWindow ?? UniqueProfileName("new-game");
        // Start from the Fullscreen tab's current choices
        var profile = CaptureUiSettings() ?? new GameProfile { RatioName = "21:9", RatioW = 2560, RatioH = 1080 };
        _settings.Profiles[name] = profile;
        SettingsService.Save(_settings);
        RefreshProfiles(select: name);
        ProfilesList.ScrollIntoView(ProfilesList.SelectedItem);

        if (fromWindow == null)
        {
            EdName.Focus();
            EdName.SelectAll();
            Status("New profile created. Type the game's process name and press Enter.");
        }
        else
        {
            Status($"New profile for {name}.");
        }
    }

    private void DuplicateProfile_Click(object sender, RoutedEventArgs e)
    {
        if (EditedProfile is not { } vm)
        {
            Status("Select a profile to duplicate.");
            return;
        }

        // Deep copy, overlays and colour included
        var copy = System.Text.Json.JsonSerializer.Deserialize<GameProfile>(
            System.Text.Json.JsonSerializer.Serialize(vm.Profile))!;
        var name = UniqueProfileName(vm.Key + "-copy");
        _settings.Profiles[name] = copy;
        SettingsService.Save(_settings);
        RefreshProfiles(select: name);
        ProfilesList.ScrollIntoView(ProfilesList.SelectedItem);
        EdName.Focus();
        EdName.SelectAll();
        Status($"Copied \"{vm.Key}\". Type the other game's process name and press Enter.");
    }

    private void EdRescanModes_Click(object sender, RoutedEventArgs e)
    {
        var current = EditedProfile?.Profile.FocusRes ?? "";
        int count = DisplayModes(rescan: true).Count;
        _loadingEditor = true;
        try { FillFocusResOptions(current); }
        finally { _loadingEditor = false; }
        Status($"The display offers {count} resolutions.");
    }

    private void EdEditColor_Click(object sender, RoutedEventArgs e)
    {
        if (EditedProfile is not { } vm) return;
        var key = vm.Key;
        MainTabs.SelectedItem = ColorTab;
        Dispatcher.BeginInvoke(() =>
        {
            if (ColorTargetCombo.ItemsSource is IEnumerable<ColorTargetItem> items)
                ColorTargetCombo.SelectedItem = items.FirstOrDefault(i =>
                    i.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        });
    }
}
