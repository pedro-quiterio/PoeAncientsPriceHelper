using System.Windows;
using System.Windows.Controls;
using SharpHook.Data;
// WinForms is referenced (tray icon), so Button is ambiguous — pin it to the WPF control.
using Button = System.Windows.Controls.Button;

namespace PoeAncientsPriceHelper;

// Modal settings dialog opened from the gear button on MainWindow. Holds the controls that used to
// clutter the main window (the three hotkey rebinds and the theme picker) plus two new options:
// the capture backend and auto-start. It mutates the SAME AppConfig instance the main window holds
// (passed in), so changes are visible there immediately; every change persists on the spot via
// ConfigStore.Save — there is no OK/Cancel, just close. Hotkey changes also re-arm the live global
// hook through App; theme changes apply app-wide via ThemePresets so both windows update live.
public partial class SettingsWindow : Window
{
    private readonly AppConfig _config;
    private readonly Func<Task<RumourRefreshResult>>? _refreshRumours;
    private bool _loading;
    // Lazily-created chime player for the "Test" button, so the user can preview the current selection
    // without staging a real ritual. Disposed when the window closes.
    private RitualChime? _testChime;

    // internal: takes the internal AppConfig and is only ever constructed from MainWindow. The optional
    // callback performs a rumour-sheet refresh (owned by MainWindow, which holds the scanner).
    internal SettingsWindow(AppConfig config, Func<Task<RumourRefreshResult>>? refreshRumours = null)
    {
        _config = config;
        _refreshRumours = refreshRumours;
        InitializeComponent();
        Populate();
    }

    private void Populate()
    {
        _loading = true;

        DebugHotkeyLabel.Text = HotkeyBinding.Display(HotkeyBinding.ParseChord(_config.DebugHotkey, HotkeyBinding.DefaultDebug));
        CalibrateHotkeyLabel.Text = HotkeyBinding.Display(HotkeyBinding.ParseChord(_config.CalibrateHotkey, HotkeyBinding.DefaultCalibrate));
        RitualHotkeyLabel.Text = HotkeyBinding.Display(HotkeyBinding.ParseChord(_config.RitualCalibrateHotkey, HotkeyBinding.DefaultRitualCalibrate));

        ThemeBox.ItemsSource = ThemePresets.Names;
        ThemeBox.SelectedItem = ThemePresets.Resolve(_config.Theme);

        // Two backends: "GDI" forces legacy BitBlt; anything else is WGC (GPU) with GDI fallback.
        // Tag carries the value persisted to config.CaptureBackend.
        CaptureBox.Items.Clear();
        CaptureBox.Items.Add(new ComboBoxItem { Content = "Auto (GPU + fallback)", Tag = "Auto" });
        CaptureBox.Items.Add(new ComboBoxItem { Content = "Legacy (GDI)", Tag = "GDI" });
        CaptureBox.SelectedIndex = _config.CaptureBackend == "GDI" ? 1 : 0;

        // Game language (#29): English (no translation) first, then every locale file the app found.
        // Tag carries the code persisted to config.GameLanguage; the engine builds its translator from
        // it on next start. Unknown saved code (e.g. a removed file) falls back to English for display.
        LanguageBox.Items.Clear();
        LanguageBox.Items.Add(new ComboBoxItem { Content = "English (default)", Tag = "en" });
        foreach (var loc in NameTranslator.AvailableLocales())
            LanguageBox.Items.Add(new ComboBoxItem { Content = loc.DisplayName, Tag = loc.Code });
        var langItems = LanguageBox.Items.Cast<ComboBoxItem>().ToList();
        LanguageBox.SelectedItem =
            langItems.FirstOrDefault(i => string.Equals((string)i.Tag!, _config.GameLanguage, StringComparison.OrdinalIgnoreCase))
            ?? langItems[0];

        AutoStartBox.IsChecked = _config.AutoStart;
        AutoScanBox.IsChecked = _config.AutoScan;
        UpdateStartStopKeyUi();
        PauseWhenUnfocusedBox.IsChecked = _config.PauseWhenGameNotFocused;
        ShowItemNamesBox.IsChecked = _config.ShowItemNames;
        ScrollTrackingBox.IsChecked = _config.ScrollTrackingEnabled;

        // Rumour helper (#36): on/off + scan rate presets. Tag carries the interval in ms persisted to
        // config.RumourScanIntervalMs. If the saved value isn't a preset, fall back to Normal for display
        // (the stored value is left untouched until the user picks one).
        RumourEnabledBox.IsChecked = _config.RumourHelperEnabled;
        RumourIntervalBox.Items.Clear();
        RumourIntervalBox.Items.Add(new ComboBoxItem { Content = "Fast (1.2s)", Tag = 1200 });
        RumourIntervalBox.Items.Add(new ComboBoxItem { Content = "Normal (1.8s)", Tag = 1800 });
        RumourIntervalBox.Items.Add(new ComboBoxItem { Content = "Relaxed (3s)", Tag = 3000 });
        var items = RumourIntervalBox.Items.Cast<ComboBoxItem>().ToList();
        RumourIntervalBox.SelectedItem =
            items.FirstOrDefault(i => (int)i.Tag! == _config.RumourScanIntervalMs)
            ?? items.First(i => (int)i.Tag! == 1800);

        // Atlas gate (#45): auto-detect on/off + the hand-drawn WORLD region for manual mode.
        RumourAutoWorldBox.IsChecked = _config.RumourWorldAutoDetect;
        UpdateWorldRegionUi();

        // Ritual chime helper (test branch).
        RitualEnabledBox.IsChecked = _config.RitualHelperEnabled;
        UpdateRitualUi();

        _loading = false;
    }

    // Reflect the calibrated ritual region and the chosen chime file (bundled default when unset).
    private void UpdateRitualUi()
    {
        RitualRegionLabel.Text = _config.IsRitualCalibrated
            ? $"Region: x={_config.RitualRegionX} y={_config.RitualRegionY} {_config.RitualRegionWidth}×{_config.RitualRegionHeight}"
            : "No region set yet — click “Set ritual area…” and drag a box over the counter.";
        RitualChimeLabel.Text = string.IsNullOrWhiteSpace(_config.RitualChimePath)
            ? "Using the bundled default chime."
            : $"Custom: {_config.RitualChimePath}";
    }

    // Reflect the current auto-detect / manual-region state: the "Set WORLD region" button is only
    // relevant when auto-detect is off, and the label shows the saved box (or a prompt to set one).
    private void UpdateWorldRegionUi()
    {
        bool manual = _config.RumourWorldAutoDetect == false;
        SetWorldRegionButton.IsEnabled = manual;
        WorldRegionLabel.Visibility = manual ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        WorldRegionLabel.Text = !manual
            ? ""
            : _config.HasManualWorldRegion
                ? $"WORLD region: x={_config.RumourWorldX} y={_config.RumourWorldY} {_config.RumourWorldWidth}×{_config.RumourWorldHeight}"
                : "No region set yet — open the Atlas in-game, then click “Set WORLD region…”.";
    }

    protected override void OnKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        // Esc closes — but not while a rebind capture is listening (Esc cancels that instead, handled
        // on the global hook), so don't steal it mid-rebind.
        if (e.Key == System.Windows.Input.Key.Escape && _rebindButton is null) Close();
        base.OnKeyDown(e);
    }

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeBox.SelectedItem is not string theme) return;
        _config.Theme = theme;
        ConfigStore.Save(_config);
        ThemePresets.Apply(theme);   // app-wide, so the main window updates live too
    }

    private void CaptureBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || CaptureBox.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        _config.CaptureBackend = value;
        ConfigStore.Save(_config);   // MainWindow restarts the scanner with it when Settings closes
    }

    private void LanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LanguageBox.SelectedItem is not ComboBoxItem { Tag: string code }) return;
        _config.GameLanguage = code;
        ConfigStore.Save(_config);   // MainWindow restarts the scanner with it when Settings closes
    }

    private void AutoStartBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.AutoStart = AutoStartBox.IsChecked == true;
        ConfigStore.Save(_config);
    }

    // Automatic or manual scanning (#78). MainWindow applies the change when Settings closes.
    private void AutoScanBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.AutoScan = AutoScanBox.IsChecked == true;
        ConfigStore.Save(_config);
        UpdateStartStopKeyUi();
    }

    // The Start/Stop key only means something in manual mode, so its row is hidden otherwise.
    private void UpdateStartStopKeyUi()
    {
        StartStopKeyRow.Visibility = _config.AutoScan ? Visibility.Collapsed : Visibility.Visible;
        var chord = HotkeyBinding.ParseOptionalChord(_config.StartStopKey);
        StartStopHotkeyLabel.Text = chord is { } c ? HotkeyBinding.Display(c) : "None";
        ClearStartStopButton.Visibility = chord is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ClearStartStopButton_Click(object sender, RoutedEventArgs e)
    {
        _config.StartStopKey = "";
        App.SetStartStopChord(null);
        ConfigStore.Save(_config);
        UpdateStartStopKeyUi();
    }

    // Foreground gate (#49). The scan loop reads _config live each tick, so toggling this pauses or
    // resumes pricing within a cycle — no restart needed.
    private void PauseWhenUnfocusedBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.PauseWhenGameNotFocused = PauseWhenUnfocusedBox.IsChecked == true;
        ConfigStore.Save(_config);
    }

    // Matched item names on the overlay (#76). Read live by the scan loop, so no restart is needed.
    private void ShowItemNamesBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.ShowItemNames = ShowItemNamesBox.IsChecked == true;
        ConfigStore.Save(_config);
    }

    // The scanner reads ScrollTrackingEnabled once at start (it picks a whole code path), so the change
    // is persisted here and MainWindow bounces an already-running scanner when Settings closes.
    private void ScrollTrackingBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.ScrollTrackingEnabled = ScrollTrackingBox.IsChecked == true;
        ConfigStore.Save(_config);
    }

    // The rumour engine reads these straight off _config each loop tick, so toggling on/off or changing
    // the scan rate takes effect within a tick — no restart needed.
    private void RumourEnabledBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.RumourHelperEnabled = RumourEnabledBox.IsChecked == true;
        ConfigStore.Save(_config);
    }

    private void RumourIntervalBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || RumourIntervalBox.SelectedItem is not ComboBoxItem { Tag: int ms }) return;
        _config.RumourScanIntervalMs = RumourScanEngine.ClampInterval(ms);
        ConfigStore.Save(_config);
    }

    // Atlas auto-detect toggle (#45). Read live by the running loop, so no restart needed.
    private void RumourAutoWorldBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.RumourWorldAutoDetect = RumourAutoWorldBox.IsChecked == true;
        ConfigStore.Save(_config);
        UpdateWorldRegionUi();
    }

    // Manual WORLD-region picker (#45): drag a box over the atlas "WORLD" label. Reuses the price
    // calibration overlay (full-desktop snapshot, absolute-pixel result). The settings window is hidden
    // during the pick so it can't cover the label; the running loop reads the saved region live.
    private void SetWorldRegionButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        System.Drawing.Rectangle? rect;
        try
        {
            rect = CalibrationOverlay.RunOnStaThread(
                "Open the Atlas in-game, then drag a box around the \"WORLD\" label at the top. ENTER to confirm, ESC to cancel.");
        }
        finally
        {
            Show();
            Activate();
        }
        if (rect is null) return;
        _config.RumourWorldRect = rect.Value;
        ConfigStore.Save(_config);
        UpdateWorldRegionUi();
    }

    // The community spreadsheet the rumour ratings come from (public read-only view).
    private const string RumourSheetUrl =
        "https://docs.google.com/spreadsheets/d/16YU8mSS7TdLPdmOunVjiPn_NrKVGfcnMkuMQDy8jgZA/htmlview";

    private void RumourSourceButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(RumourSheetUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Settings] open data source failed: {ex.Message}");
        }
    }

    // Pull the latest rumour data from the sheet on demand; the callback caches it and swaps it into
    // the running scanner. Any failure falls back to the current data and is surfaced in the status line.
    private async void RefreshRumoursButton_Click(object sender, RoutedEventArgs e)
    {
        if (_refreshRumours is null) return;
        RefreshRumoursButton.IsEnabled = false;
        RumourRefreshStatus.Text = "Refreshing from sheet…";
        try
        {
            var result = await _refreshRumours();
            RumourRefreshStatus.Text = result.Message;
        }
        catch (Exception ex)
        {
            RumourRefreshStatus.Text = $"Refresh failed: {ex.Message}";
        }
        finally
        {
            RefreshRumoursButton.IsEnabled = true;
        }
    }

    // ---- Ritual chime helper (test branch) ----

    // Read live by the running loop, so toggling takes effect within a tick — no restart.
    private void RitualEnabledBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _config.RitualHelperEnabled = RitualEnabledBox.IsChecked == true;
        ConfigStore.Save(_config);
    }

    // Drag a box over the ritual counter. Reuses the price calibration overlay (full-desktop snapshot,
    // absolute-pixel result). The settings window is hidden during the pick so it can't cover the game;
    // the running loop reads the saved region live.
    private void SetRitualRegionButton_Click(object sender, RoutedEventArgs e)
    {
        Hide();
        System.Drawing.Rectangle? rect;
        try
        {
            rect = CalibrationOverlay.RunOnStaThread(
                "Drag a box around the ritual counter (e.g. \"4/4\"), then press ENTER to confirm. ESC to cancel.");
        }
        finally
        {
            Show();
            Activate();
        }
        if (rect is null) return;
        _config.RitualRegionRect = rect.Value;
        ConfigStore.Save(_config);
        UpdateRitualUi();
    }

    private void BrowseChimeButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a ritual chime sound",
            Filter = "Audio files (*.wav;*.mp3;*.wma)|*.wav;*.mp3;*.wma|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return;
        _config.RitualChimePath = dlg.FileName;
        ConfigStore.Save(_config);
        UpdateRitualUi();
    }

    private void ResetChimeButton_Click(object sender, RoutedEventArgs e)
    {
        _config.RitualChimePath = "";
        ConfigStore.Save(_config);
        UpdateRitualUi();
    }

    // Preview the current selection (custom file, or the bundled default when unset). Falls back to the
    // bundled chime if the custom file is missing — the same resolution the live loop uses.
    private void TestChimeButton_Click(object sender, RoutedEventArgs e)
    {
        _testChime ??= new RitualChime(() => _config.RitualChimePath);
        _testChime.Play();
    }

    protected override void OnClosed(EventArgs e)
    {
        _testChime?.Dispose();
        base.OnClosed(e);
    }

    // ---- Hotkey rebinding (moved verbatim from MainWindow; one capture at a time) ----

    private HotkeyBinding.Action _rebindAction;
    private Button? _rebindButton;
    private TextBlock? _rebindLabel;

    private void RebindDebugButton_Click(object sender, RoutedEventArgs e) =>
        BeginRebind(HotkeyBinding.Action.Debug, RebindDebugButton, DebugHotkeyLabel);

    private void RebindCalibrateButton_Click(object sender, RoutedEventArgs e) =>
        BeginRebind(HotkeyBinding.Action.Calibrate, RebindCalibrateButton, CalibrateHotkeyLabel);

    private void RebindRitualButton_Click(object sender, RoutedEventArgs e) =>
        BeginRebind(HotkeyBinding.Action.RitualCalibrate, RebindRitualButton, RitualHotkeyLabel);

    private void RebindStartStopButton_Click(object sender, RoutedEventArgs e) =>
        BeginRebind(HotkeyBinding.Action.StartStop, RebindStartStopButton, StartStopHotkeyLabel);

    private void BeginRebind(HotkeyBinding.Action action, Button button, TextBlock label)
    {
        _rebindAction = action;
        _rebindButton = button;
        _rebindLabel = label;
        SetRebindButtonsEnabled(false);
        button.Content = "Press a key or chord… (Esc to cancel)";
        App.BeginHotkeyCapture(action, OnHotkeyCaptured);   // outcome arrives on the UI thread
    }

    private void OnHotkeyCaptured(App.CaptureOutcome outcome, Chord chord)
    {
        switch (outcome)
        {
            case App.CaptureOutcome.Captured:
                switch (_rebindAction)
                {
                    case HotkeyBinding.Action.Debug:
                        _config.DebugHotkey = HotkeyBinding.ToStorage(chord);
                        App.SetDebugChord(chord);
                        break;
                    case HotkeyBinding.Action.Calibrate:
                        _config.CalibrateHotkey = HotkeyBinding.ToStorage(chord);
                        App.SetCalibrateChord(chord);
                        break;
                    case HotkeyBinding.Action.RitualCalibrate:
                        _config.RitualCalibrateHotkey = HotkeyBinding.ToStorage(chord);
                        App.SetRitualCalibrateChord(chord);
                        break;
                    case HotkeyBinding.Action.StartStop:
                        _config.StartStopKey = HotkeyBinding.ToStorage(chord);
                        App.SetStartStopChord(chord);
                        UpdateStartStopKeyUi();
                        break;
                }
                ConfigStore.Save(_config);
                if (_rebindLabel is not null) _rebindLabel.Text = HotkeyBinding.Display(chord);
                EndRebind();
                break;
            case App.CaptureOutcome.Reserved:
                if (_rebindButton is not null)
                    _rebindButton.Content = $"{HotkeyBinding.Display(chord)} is in use — try another";
                break;
            case App.CaptureOutcome.Cancelled:
                EndRebind();
                break;
        }
    }

    private void EndRebind()
    {
        if (_rebindButton is not null) _rebindButton.Content = "Rebind";
        _rebindButton = null;
        _rebindLabel = null;
        SetRebindButtonsEnabled(true);
    }

    private void SetRebindButtonsEnabled(bool enabled)
    {
        RebindDebugButton.IsEnabled = enabled;
        RebindCalibrateButton.IsEnabled = enabled;
        RebindRitualButton.IsEnabled = enabled;
        RebindStartStopButton.IsEnabled = enabled;
        ClearStartStopButton.IsEnabled = enabled;
        AutoScanBox.IsEnabled = enabled;   // unticking it would hide the row that is listening
    }
}
