using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using SharpHook.Data;
using Velopack;
using Velopack.Sources;

namespace PoeAncientsPriceHelper;

public partial class MainWindow : Window
{
    private AppConfig _config = new();
    private PriceRepository? _repo;
    private IconCache? _icons;
    private ScanEngine? _engine;
    // Rumour helper: bundled data + a dedicated capture backend, plus the WORLD-gated auto-detect loop
    // (#35). Created once on load; the loop runs in the background (idle off the Atlas map).
    private RumourRepository? _rumours;
    private RumourScanner? _rumourScanner;
    private IScreenCaptureBackend? _rumourCapture;
    private RumourScanEngine? _rumourEngine;
    // Ritual chime helper (test branch): a dedicated capture backend + scanner, the always-watching
    // counter loop, and the chime player. Created once on load, independent of the price repo/icons.
    private RitualScanner? _ritualScanner;
    private IScreenCaptureBackend? _ritualCapture;
    private RitualScanEngine? _ritualEngine;
    private RitualChime? _ritualChime;
    // 15s cap so a stalled poe.ninja/poecdn connection can't hang a whole fetch cycle for the
    // default 100s. Per-fetch cancellation (shutdown) is handled inside PriceRepository.
    // HTTP/2 + compression enabled for faster parallel fetches (5 concurrent requests multiplexed
    // over a single connection instead of 5 separate TCP handshakes).
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = System.Net.DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 4,
        // Happy Eyeballs (#16): race IPv4/IPv6 connects so a dead IPv6 path (Starlink/CGNAT) falls
        // back to IPv4 in a fraction of a second instead of stalling out the 15s timeout below.
        ConnectCallback = static (context, ct) => HappyEyeballs.ConnectAsync(context.DnsEndPoint, ct)
    })
    {
        Timeout = TimeSpan.FromSeconds(15),
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };
    private bool _loading;
    // Reentrancy guard for LeagueBox_SelectionChanged → StartupAsync (rapid league changes could
    // otherwise overlap and dispose repo/icons mid-fetch).
    private bool _startingUp;
    private bool _pricesReady;   // false while StartupAsync replaces the repo/icons the scanner depends on

    // Whether the user has scanning started. Only matters when AutoScan is off; never saved, so a manual
    // user always launches stopped.
    private bool _startedByUser;

    // Minimize-to-tray (#2). The window hides to a tray icon on minimize and restores from it; the X
    // button still fully exits. Scanning is independent of this window, so it keeps running in the tray.
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private System.Windows.Forms.ToolStripItem? _trayStartStop;
    private bool _trayBalloonShown;

    // The hotkeys (Debug, Calibrate, Ritual area, Start/Stop) live on the App-level SharpHook hook and are
    // user-configurable — no Win32 RegisterHotKey here anymore.

    public MainWindow()
    {
        InitializeComponent();
        var v = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
        if (v is not null) VersionLabel.Text = $"v{v.Major}.{v.Minor}.{v.Build}";
        Loaded += OnLoaded;
        StateChanged += OnStateChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _config = ConfigStore.Load();
        AppPaths.LogActivity($"app started {VersionLabel.Text} debug={App.DebugMode} calibrated={_config.IsCalibrated} autoScan={_config.AutoScan}");
        PopulateFields();
        // When already running in debug mode the relaunch is pointless — repurpose the link to open the
        // folder the logs land in. App.DebugMode is settled by now (it's set in App.OnStartup, before the
        // window's Loaded fires).
        if (App.DebugMode)
        {
            DiagnosticsLink.Text = "Open logs";
            DiagnosticsLink.ToolTip = "Open the folder with scan_log.txt and debug_ocr.png";
        }
        await StartupAsync();
        InitRumourHelper();
        InitRitualHelper();
        // With a calibrated region and the option enabled, drop straight to the tray, so the user just
        // opens the app and it runs. Skipped under --debug (keep the window and console visible for troubleshooting) and
        // when not calibrated (the user has to calibrate first, so the window must stay up for input).
        // Also skipped when Windows has no usable OCR pack: the window stays up with the instructions.
        // The same goes for a pack that can't read the game's alphabet.
        bool ocrReady = IsOcrReady();
        bool wrongAlphabet = ocrReady && OcrScanner.ReadsWrongAlphabet(_config.GameLanguage);
        if (_config.AutoStart && _config.IsCalibrated && !App.DebugMode && ocrReady && !wrongAlphabet)
            WindowState = WindowState.Minimized;   // OnStateChanged hides to tray + shows the balloon once
        // Fire-and-forget, once per launch (not inside StartupAsync, which re-runs on league change).
        // A slow/hung GitHub response must never delay the price fetch.
        _ = CheckForUpdatesAsync();
        // Last, because the dialog is modal and must not hold up the update check.
        if (!ocrReady || wrongAlphabet) ShowOcrMissingMessage(wrongAlphabet);
    }

    // Check GitHub Releases for a newer build via Velopack on startup AND on every 30-min price
    // refresh (see OnPricesUpdated), so a release published while the app is left running gets picked
    // up without a restart. If one is found, eagerly download/stage it in the background so both
    // "Update now" (the link below) and the silent apply-on-exit (#14) are instant. Only works from an
    // installed build — in a dev/unpacked run UpdateManager.IsInstalled is false and this no-ops. Any
    // failure (offline, rate-limited, not installed) is swallowed: the link just stays hidden, exactly
    // as the old check did. Stable only (prerelease: false). The manager + staged UpdateInfo are
    // retained for the on-exit apply (#14).
    private UpdateManager? _updateManager;
    private UpdateInfo? _stagedUpdate;
    // 0/1 reentrancy flag (via Interlocked): the startup check can overlap the first timer tick, and a
    // slow GitHub response can outlast the 30-min interval — either way only one check runs at a time.
    private int _updateCheckInFlight;

    // Update feed: GitHub Releases in production. If POEPRICE_UPDATE_FEED names a local folder (a
    // `vpk pack` output dir), read from it via SimpleFileSource instead — that lets the full
    // check → download → apply → restart cycle (and the on-exit apply) be tested from disk on one
    // machine, with no public release. Run the *installed* app (Setup.exe) with the var set and a
    // newer-versioned package in the folder. See .claude/issues/15.
    private const string GithubRepoUrl = "https://github.com/pedro-quiterio/PoeAncientsPriceHelper";

    private static IUpdateSource ResolveUpdateSource()
    {
        var localFeed = Environment.GetEnvironmentVariable("POEPRICE_UPDATE_FEED");
        if (!string.IsNullOrWhiteSpace(localFeed))
            return new SimpleFileSource(new DirectoryInfo(localFeed));
        return new GithubSource(GithubRepoUrl, null, prerelease: false);
    }

    private async Task CheckForUpdatesAsync()
    {
        // A build is already staged and waiting to apply (on "Update now" or on exit) — re-checking
        // every 30 min would just re-download the same release. Stop once we've found one.
        if (_stagedUpdate is not null) return;
        // Drop this check if one is already running (startup overlapping the first tick, or a slow
        // check spanning a tick). Exchange returns the prior value: 1 means a check is already in flight.
        if (Interlocked.Exchange(ref _updateCheckInFlight, 1) == 1) return;
        try
        {
            // Disable deltas (MaximumDeltasBeforeFallback < 0 → download the full package). Reconstructing
            // a full release from a delta during the otherwise-silent background DownloadUpdatesAsync
            // spawns Velopack's Update.exe, which flashes a visible window — seen on the first delta
            // update (3.0.0 → 3.1.0). The full package is a larger download but keeps the background
            // stage truly silent; the user only ever sees the "Update now" link.
            var mgr = new UpdateManager(ResolveUpdateSource(),
                new UpdateOptions { MaximumDeltasBeforeFallback = -1 });
            AppPaths.LogUpdate($"check start; IsInstalled={mgr.IsInstalled}");
            if (!mgr.IsInstalled) return;   // dev / unpacked run — nothing to update

            var info = await mgr.CheckForUpdatesAsync();
            if (info is null) { AppPaths.LogUpdate("no update available"); return; }

            AppPaths.LogUpdate($"found v{info.TargetFullRelease.Version}; downloading…");
            await mgr.DownloadUpdatesAsync(info);   // stage now so applying is instant
            _updateManager = mgr;
            _stagedUpdate = info;
            App.PendingUpdateManager = mgr;   // App.OnExit reads these — MainWindow is already gone by then
            App.PendingUpdate = info;
            AppPaths.LogUpdate($"staged v{info.TargetFullRelease.Version} — ready to apply");

            var version = info.TargetFullRelease.Version;
            _ = Dispatcher.BeginInvoke(() =>
            {
                UpdateLink.Text = $"⬆ Update now: v{version} — click to install & restart";
                UpdateLink.Visibility = Visibility.Visible;
                // Test seam (parallels POEPRICE_UPDATE_FEED): drive the real "Update now" relaunch path
                // without a synthetic mouse click. Never set in production.
                if (Environment.GetEnvironmentVariable("POEPRICE_TEST_UPDATE_NOW") == "1")
                {
                    AppPaths.LogUpdate("test seam: auto-invoking Update now");
                    ApplyUpdateNow();
                }
            });
        }
        catch (Exception ex) { AppPaths.LogUpdate($"check failed: {ex.GetType().Name}: {ex.Message}"); }
        finally { Interlocked.Exchange(ref _updateCheckInFlight, 0); }
    }

    private void CreditsLink_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        new CreditsWindow { Owner = this }.ShowDialog();
    }

    private void UpdateLink_Click(object sender, System.Windows.Input.MouseButtonEventArgs e) => ApplyUpdateNow();

    // "Diagnostics" link. In a normal run it offers to restart with --debug so the user can capture
    // scan_log.txt / debug_ocr.png for a bug report (the old debug.cmd no longer ships with the Velopack
    // build). When already running in debug mode it instead opens the folder those files land in.
    private void DiagnosticsLink_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (App.DebugMode) { OpenDataFolder(); return; }

        var choice = System.Windows.MessageBox.Show(this,
            "Restart with diagnostics logging enabled?\n\n" +
            "A console window will open and detailed logs (scan_log.txt and debug_ocr.png) will be " +
            "written to your data folder so you can attach them to a bug report.\n\n" +
            "The app will close and reopen now.",
            "Diagnostics", System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Question);
        if (choice != System.Windows.MessageBoxResult.OK) return;

        if (App.RelaunchWithDebug())
            Close();   // routes through Window_Closing for a clean shutdown; the new --debug copy takes over
        else
            System.Windows.MessageBox.Show(this,
                "Couldn't restart in diagnostics mode. You can launch the app from a terminal with the " +
                "--debug switch instead.",
                "Diagnostics", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
    }

    private void OpenDataFolder()
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(AppPaths.DataDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Diagnostics] open data folder failed: {ex.Message}");
        }
    }

    // Apply the already-staged update and relaunch into the new version. Invoked by the "Update now"
    // link, and by the POEPRICE_TEST_UPDATE_NOW test seam so the relaunch path is exercised directly.
    internal void ApplyUpdateNow()
    {
        if (_updateManager is null || _stagedUpdate is null) return;
        try
        {
            AppPaths.LogUpdate($"applying v{_stagedUpdate.TargetFullRelease.Version} + restart (Update now)");
            _updateManager.ApplyUpdatesAndRestart(_stagedUpdate);   // instant — already staged
        }
        catch (Exception ex)
        {
            AppPaths.LogUpdate($"apply-now failed: {ex.GetType().Name}: {ex.Message}");
            Console.Error.WriteLine($"[Update] apply failed: {ex.Message}");
        }
    }

    private void PopulateFields()
    {
        _loading = true;
        LeagueBox.ItemsSource = _config.AvailableLeagues;
        LeagueBox.SelectedItem = _config.AvailableLeagues.Contains(_config.LeagueName)
            ? _config.LeagueName
            : _config.AvailableLeagues.FirstOrDefault();
        // Arm the global hook with the persisted bindings. The keybind UI lives in the Settings
        // window now, but the hook must be armed at startup so the hotkeys work before it's ever opened.
        App.SetDebugChord(HotkeyBinding.ParseChord(_config.DebugHotkey, HotkeyBinding.DefaultDebug));
        App.SetCalibrateChord(HotkeyBinding.ParseChord(_config.CalibrateHotkey, HotkeyBinding.DefaultCalibrate));
        App.SetRitualCalibrateChord(HotkeyBinding.ParseChord(_config.RitualCalibrateHotkey, HotkeyBinding.DefaultRitualCalibrate));
        App.SetStartStopChord(HotkeyBinding.ParseOptionalChord(_config.StartStopKey));
        UpdateRegionLabel();
        ThemePresets.Apply(ThemePresets.Resolve(_config.Theme));
        _loading = false;
    }

    // Opens the modal Settings window. It edits the same _config instance and persists each change, so
    // little needs syncing back here: theme is applied app-wide live and hotkey rebinds re-arm the hook.
    // The capture mode, OCR recognizer/translator and scroll tracking are chosen once when the scanner
    // starts, so a change to any of them restarts it.
    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var before = (_config.GameLanguage, _config.ScrollTrackingEnabled, _config.CaptureBackend);
        bool wasAuto = _config.AutoScan;
        new SettingsWindow(_config, RefreshRumourDataAsync) { Owner = this }.ShowDialog();
        if (wasAuto != _config.AutoScan)
        {
            // Turning automatic off leaves the scanner as it is; turning it on starts it.
            _startedByUser = !_config.AutoScan && _engine is not null;
            AppPaths.LogActivity($"automatic scanning turned {(_config.AutoScan ? "on" : "off")}");
            EnsureScanning(explainOcr: true);
        }
        if (before != (_config.GameLanguage, _config.ScrollTrackingEnabled, _config.CaptureBackend))
            RestartScanning("settings changed");
        if (before.GameLanguage != _config.GameLanguage && IsOcrReady() && OcrScanner.ReadsWrongAlphabet(_config.GameLanguage))
            ShowOcrMissingMessage(wrongAlphabet: true);
    }

    // Opens the bundled HTML guide (docs\README.html, shipped next to the exe) in the default browser.
    // Falls back to the online README if the local copy is somehow missing.
    private void HelpButton_Click(object sender, RoutedEventArgs e)
    {
        var local = System.IO.Path.Combine(AppContext.BaseDirectory, "docs", "README.html");
        var target = System.IO.File.Exists(local)
            ? local
            : "https://github.com/pedro-quiterio/PoeAncientsPriceHelper#readme";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Help] failed to open guide: {ex.Message}");
        }
    }

    // "Refresh from sheet" (#37): pull the latest rumour CSV, cache it, and swap it into the running
    // scanner so it applies live. On failure the existing data is kept; the result message is shown in
    // Settings.
    internal async Task<RumourRefreshResult> RefreshRumourDataAsync()
    {
        InitRumourHelper();
        var result = await RumourRefresher.RefreshAsync(_http);
        if (result is { Success: true, Repository: not null })
            _rumourScanner?.UseData(result.Repository);   // null without an OCR pack; the cached data loads next launch
        return result;
    }

    private void UpdateRegionLabel()
    {
        RegionLabel.Text = _config.IsCalibrated
            ? $"x={_config.RegionX} y={_config.RegionY} {_config.RegionWidth}×{_config.RegionHeight}"
            : "Not calibrated";
    }

    private async Task StartupAsync()
    {
        StatusLabel.Text = "Fetching prices from poe.ninja…";
        _pricesReady = false;

        // Stop the scanner before disposing the repo/icons it depends on (league change, initial load).
        // Otherwise a running ScanEngine keeps referencing the OLD repo (stale prices) and icons
        // (disposed IconCache → crashes/stale icons).
        StopScanning();

        _repo?.Dispose();
        _icons?.Dispose();

        _repo = new PriceRepository(_http);
        _repo.PricesUpdated += OnPricesUpdated;   // keep the "last fetch" label live on each refresh
        _repo.FetchFailed += OnFetchFailed;       // flag a failed fetch (red/amber) in the status label
        _icons = new IconCache(_http);

        await Task.WhenAll(
            _repo.InitialFetchAsync(_config),
            _icons.LoadAsync());

        _repo.StartAutoRefresh(_config);

        UpdateStatusLabel();
        _pricesReady = true;
        EnsureScanning(explainOcr: false);   // OnLoaded explains a missing OCR pack once at launch
    }

    // The 30-min background refresh fires on a thread-pool thread — marshal to the UI thread
    // before touching the label. (Previously the label was set once at startup and never updated,
    // so it stayed frozen at the launch-time fetch even though prices kept refreshing.)
    private void OnPricesUpdated()
    {
        Dispatcher.BeginInvoke(UpdateStatusLabel);
        // Piggyback the update check on the 30-min price refresh: a build released while the app is
        // left running (common, since it lives in the tray during a play session) is now picked up
        // without a restart. No-ops once something is staged, and is reentrancy-guarded. (#27 follow-up)
        _ = CheckForUpdatesAsync();
    }

    // Status-label colors: normal (matches the XAML default), amber when a refresh failed but prices
    // from an earlier fetch are still showing, red when no prices have ever loaded.
    private static readonly System.Windows.Media.Brush StatusNormalBrush = FrozenBrush(0x66, 0x66, 0x66);
    private static readonly System.Windows.Media.Brush StatusStaleBrush = FrozenBrush(0xE0, 0xB0, 0x60);
    private static readonly System.Windows.Media.Brush StatusFailBrush = FrozenBrush(0xFF, 0x55, 0x55);

    private static System.Windows.Media.Brush FrozenBrush(byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void UpdateStatusLabel()
    {
        if (_repo is null) return;
        // Called after a fetch completes (initial load + each successful refresh). If we still have no
        // prices, the fetch failed — show the red state (the repo is retrying every 30s) rather than a
        // misleading "0 items loaded". This also avoids a successful-path call clobbering the failure.
        if (_repo.ItemCount == 0)
        {
            StatusLabel.Foreground = StatusFailBrush;
            StatusLabel.Text = "Failed to get prices from poe.ninja — retrying…";
            return;
        }
        string fetched = _repo.LastFetchedAt is { } t ? t.ToString("MMM d HH:mm") : "never";
        StatusLabel.Foreground = StatusNormalBrush;
        StatusLabel.Text = $"{_repo.ItemCount} items loaded  ·  last fetch {fetched}";
    }

    // A fetch failed (network error or 0 items). Prices already loaded from a prior fetch are kept, so
    // distinguish "couldn't refresh, still showing the last set" (amber) from "never got any" (red).
    // The repository retries every 30s until it succeeds, when OnPricesUpdated restores the normal label.
    private void OnFetchFailed()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_repo is null) return;
            if (_repo.ItemCount > 0)
            {
                string t = _repo.LastFetchedAt is { } at ? at.ToString("MMM d HH:mm") : "earlier";
                StatusLabel.Foreground = StatusStaleBrush;
                StatusLabel.Text = $"Couldn't refresh — retrying (showing last fetch {t})";
            }
            else
            {
                StatusLabel.Foreground = StatusFailBrush;
                StatusLabel.Text = "Failed to get prices from poe.ninja — retrying…";
            }
        });
    }

    private void DonateButton_Click(object sender, RoutedEventArgs e)
    {
        const string url = "https://www.paypal.com/donate/?business=pedro.levi.magic%40gmail.com&currency_code=USD&item_name=PoeAncientsPriceHelper";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Donate] failed to open browser: {ex.Message}");
        }
    }

    // internal so the App-level hook (configurable Calibrate key) can trigger it too.
    internal void RunCalibration()
    {
        // The scan loop pauses itself while the picker is open and resumes on its own if it is cancelled.
        var rect = CalibrationOverlay.RunOnStaThread();
        if (rect is null) return;
        _config.RegionRect = rect.Value;
        ConfigStore.Save(_config);
        UpdateRegionLabel();
        // Restart rather than just resume: the overlay window is created for one region (and one monitor),
        // so without this prices would keep being drawn next to the old area.
        RestartScanning("area calibrated");
    }

    private void CalibrateButton_Click(object sender, RoutedEventArgs e) => RunCalibration();

    // Ritual region calibration (test branch). Drag a box over the ritual "N/M" tribute counter; the
    // rect is saved in absolute physical px (like RegionRect) and the always-watching loop reads it live.
    // internal so the F6 App hook can trigger it too. Instruction text points the user at the counter.
    internal void RunRitualCalibration()
    {
        var rect = CalibrationOverlay.RunOnStaThread(
            "Drag a box around the ritual counter (e.g. \"4/4\"), then press ENTER to confirm. ESC to cancel.");
        if (rect is null) return;
        _config.RitualRegionRect = rect.Value;
        ConfigStore.Save(_config);
    }

    // The OCR reader for the two helpers: the Windows profile/English recognizer, or the game language's
    // when that is the only pack installed. Null when there is none at all, in which case the helpers
    // stay off instead of taking the whole app down at launch (#72, #75).
    private OcrScanner? CreateHelperOcr() =>
        OcrScanner.IsAvailable() ? new OcrScanner()
        : OcrScanner.IsAvailable(_config.GameLanguage) ? new OcrScanner(gameLanguage: _config.GameLanguage)
        : null;

    // Creates the ritual helper (dedicated capture backend + scanner + chime) and starts the counter
    // loop. Idempotent and independent of the price repo/icons, so it's created once on load and never
    // torn down on a league change. The loop reads config live each tick (enabled + region), so toggling
    // the feature or re-calibrating the region in Settings takes effect without a restart.
    private void InitRitualHelper()
    {
        if (_ritualScanner is not null || CreateHelperOcr() is not { } ocr) return;
        _ritualCapture = CreateCaptureBackend();
        _ritualScanner = new RitualScanner(_ritualCapture, ocr);
        _ritualChime = new RitualChime(() => _config.RitualChimePath, RitualDiag.Log);
        _ritualEngine = new RitualScanEngine(
            _ritualScanner, _ritualChime,
            () => _config.RitualHelperEnabled,
            () => _config.IsRitualCalibrated ? _config.RitualRegionRect : (System.Drawing.Rectangle?)null);
        _ritualEngine.Start();
    }

    // Creates the rumour helper (bundled data + dedicated capture backend + scanner) and starts the
    // WORLD-gated auto-detect loop (#35). Idempotent and independent of the price repo/icons, so it is
    // created once on load and not torn down on a league change.
    private void InitRumourHelper()
    {
        if (_rumourScanner is not null || CreateHelperOcr() is not { } ocr) return;
        _rumours = RumourRepository.Load();   // refreshed cache if present, else bundled snapshot
        _rumourCapture = CreateCaptureBackend();
        _rumourScanner = new RumourScanner(_rumourCapture, ocr, _rumours);
        _rumourEngine = new RumourScanEngine(_rumourScanner, RumourScreen,
            () => _config.RumourHelperEnabled, () => _config.RumourScanIntervalMs, ManualWorldRegion);
        _rumourEngine.Start();
    }

    // The screen the rumour loop watches: the monitor PoE runs on (derived from the calibrated price
    // region when available), else the primary monitor.
    // The manual WORLD gate region (#45), or null to let the loop auto-detect it. Read live each gate
    // tick, so toggling auto-detect or re-marking the region in Settings takes effect without a restart.
    private System.Drawing.Rectangle? ManualWorldRegion() =>
        !_config.RumourWorldAutoDetect && _config.HasManualWorldRegion ? _config.RumourWorldRect : null;

    private System.Drawing.Rectangle RumourScreen() =>
        _config.IsCalibrated
            ? System.Windows.Forms.Screen.FromRectangle(_config.RegionRect).Bounds
            : (System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080));

    // Debug-only one-shot rumour read (#34 spine): detect the Island Rumours panel now and show the
    // ratings next to it. Wired to F8 via the App hook under --debug; the auto-detect loop (#35) is the
    // real interaction. Capture + OCR run off the UI thread.
    internal void RunRumourScanOnce()
    {
        InitRumourHelper();
        if (_rumourScanner is not { } scanner) return;   // no OCR pack installed
        var screen = RumourScreen();
        Task.Run(() =>
        {
            try
            {
                var result = scanner.ReadOnce(screen);
                if (result is { Rows.Count: > 0 })
                    RumourOverlayManager.Show(result.Rows, result.PanelBounds);
                else
                    RumourOverlayManager.HideNow();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Rumour] scan failed: {ex.Message}");
            }
        });
    }

    // Selects the screen-capture backend based on config. "GDI" forces legacy BitBlt;
    // "Auto"/"WGC" use Windows Graphics Capture (GPU) with built-in GDI fallback per call.
    private IScreenCaptureBackend CreateCaptureBackend() =>
        _config.CaptureBackend == "GDI"
            ? new GdiScreenCaptureBackend()
            : new WgcScreenCaptureBackend();

    private bool IsRussianClient => _config.GameLanguage is "ru" or "ru-RU";

    // Any usable recognizer will do, except for a Russian client: without the Russian one every row is
    // misread, so there it has to be that one.
    private bool IsOcrReady()
    {
        if (!OcrScanner.IsAvailable(_config.GameLanguage)) return false;
        if (!IsRussianClient) return true;
        try { return Windows.Media.Ocr.OcrEngine.IsLanguageSupported(new Windows.Globalization.Language("ru-RU")); }
        catch { return false; }
    }

    // `wrongAlphabet`: scanning works, but with a pack for another alphabet.
    private void ShowOcrMissingMessage(bool wrongAlphabet = false)
    {
        if (!IsRussianClient)
        {
            var command = OcrPackHelp.InstallCommand(_config.GameLanguage);
            AppPaths.LogActivity($"OCR pack missing for language={_config.GameLanguage} (another alphabet in use: {wrongAlphabet})");
            var choice = System.Windows.MessageBox.Show(this,
                wrongAlphabet ? OcrPackHelp.WrongAlphabetMessage(command) : OcrPackHelp.Message(command),
                "Windows OCR is missing", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (choice != MessageBoxResult.OK) return;
            // Another program can hold the clipboard open; the command is also readable in the message.
            try { System.Windows.Clipboard.SetText(command); }
            catch (Exception ex) { Console.Error.WriteLine($"[OCR] copy failed: {ex.Message}"); }
            return;
        }
        System.Windows.MessageBox.Show(
            "В Windows не установлен русский модуль распознавания текста (OCR).\n\n" +
            "Откройте PowerShell от имени администратора и выполните:\n" +
            "Add-WindowsCapability -Online -Name Language.OCR~~~ru-RU~0.0.1.0\n\n" +
            "После установки перезапустите программу. Язык самой Windows менять не нужно.",
            "Нужен русский OCR", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private bool WantsScanning => _config.AutoScan || _startedByUser;

    // Scanning runs whenever it is wanted (always, unless the user turned automatic scanning off) and it can
    // (region calibrated, prices loaded, OCR pack present). The loop pauses itself while the game isn't in
    // front or a region is being picked. This starts it if it isn't running yet, and is a no-op otherwise.
    // UI thread only.
    private void EnsureScanning(bool explainOcr)
    {
        bool ocrMissing = false;
        if (WantsScanning && _engine is null && _pricesReady && _config.IsCalibrated && _repo is not null && _icons is not null)
        {
            ocrMissing = !IsOcrReady();
            if (ocrMissing)
            {
                // Never start a scanner that can't read anything.
                AppPaths.LogActivity($"scan not started: no OCR pack for language={_config.GameLanguage}");
            }
            else
            {
                _engine = new ScanEngine(_config, _repo, _icons, CreateCaptureBackend());
                _engine.PausedForChanged += () => Dispatcher.BeginInvoke(UpdateScanStatus);
                _engine.Start();
            }
        }
        UpdateScanStatus();
        if (ocrMissing && explainOcr) ShowOcrMissingMessage();
    }

    private void StopScanning()
    {
        if (_engine is null) return;
        _engine.StopAndWait(TimeSpan.FromSeconds(2));
        _engine.Dispose();
        _engine = null;
        UpdateScanStatus();
    }

    private void StartStopButton_Click(object sender, RoutedEventArgs e) => ToggleScanning();

    // Start/Stop from the button, the tray menu or the App-level hook. Does nothing while scanning is
    // automatic, so a key left over from manual mode can't switch it off.
    internal void ToggleScanning()
    {
        if (_config.AutoScan || !_config.IsCalibrated || !_pricesReady) return;
        if (_engine is not null)
        {
            _startedByUser = false;
            AppPaths.LogActivity("stopped by the user");
            StopScanning();
            return;
        }
        _startedByUser = true;
        AppPaths.LogActivity("started by the user");
        EnsureScanning(explainOcr: true);
        if (_engine is null) _startedByUser = false;   // no OCR pack: still stopped
    }

    private void RestartScanning(string why)
    {
        if (WantsScanning) AppPaths.LogActivity($"scan restarting: {why}");
        StopScanning();
        EnsureScanning(explainOcr: true);
    }

    private void UpdateScanStatus()
    {
        bool running = _engine is not null;
        StartStopButton.Visibility = _config.AutoScan ? Visibility.Collapsed : Visibility.Visible;
        StartStopButton.IsEnabled = _config.IsCalibrated && _pricesReady;
        StartStopButton.Content = running ? "Stop" : "Start";
        (StartStopButton.Background, StartStopButton.Foreground, StartStopButton.BorderBrush) =
            running ? StopColors : StartColors;
        UpdateTrayStartStop();

        ScanStatusLabel.Text = _engine switch
        {
            { PausedFor: ScanEngine.PauseReason.Calibrating } => "Paused while you calibrate",
            { PausedFor: ScanEngine.PauseReason.GameNotInFront } => "Paused until Path of Exile is in front",
            not null => "Scanning. Open a list panel in game to see prices.",
            _ when !_config.IsCalibrated => "Calibrate the region to begin",
            _ when !_pricesReady => "Starting…",
            _ when !WantsScanning => "Stopped. Press Start to show prices.",
            _ => "Not scanning: the Windows OCR language pack is missing",
        };
    }

    private static readonly (System.Windows.Media.Brush, System.Windows.Media.Brush, System.Windows.Media.Brush)
        StartColors = (FrozenBrush(0x1A, 0x3A, 0x1A), FrozenBrush(0x66, 0xFF, 0x66), FrozenBrush(0x33, 0x77, 0x33)),
        StopColors = (FrozenBrush(0x3A, 0x1A, 0x1A), FrozenBrush(0xFF, 0x77, 0x77), FrozenBrush(0x77, 0x33, 0x33));

    private void UpdateTrayStartStop()
    {
        if (_trayStartStop is null) return;
        _trayStartStop.Visible = !_config.AutoScan;
        _trayStartStop.Enabled = _config.IsCalibrated && _pricesReady;
        _trayStartStop.Text = _engine is null ? "Start scanning" : "Stop scanning";
    }

    // Minimize → hide the window and drop to the tray (scanning keeps running). Restore/Exit live on
    // the tray icon. The X button is unaffected and still quits via Window_Closing.
    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState != WindowState.Minimized) return;
        EnsureTrayIcon();
        _trayIcon!.Visible = true;
        Hide();   // remove the taskbar button; the tray icon is now the way back
        if (!_trayBalloonShown)
        {
            _trayIcon.ShowBalloonTip(3000, "Poe Ancients Price Helper",
                "Still running — double-click the tray icon to restore.",
                System.Windows.Forms.ToolTipIcon.Info);
            _trayBalloonShown = true;
        }
    }

    private void EnsureTrayIcon()
    {
        if (_trayIcon is not null) return;
        var exe = Environment.ProcessPath;
        var icon = exe is not null
            ? System.Drawing.Icon.ExtractAssociatedIcon(exe)
            : System.Drawing.SystemIcons.Application;
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = icon,
            Text = "Poe Ancients Price Helper",
            Visible = false,
        };
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Show", null, (_, _) => RestoreFromTray());
        _trayStartStop = menu.Items.Add("Start scanning", null, (_, _) => ToggleScanning());
        UpdateTrayStartStop();
        menu.Items.Add("Exit", null, (_, _) => ExitFromTray());
        _trayIcon.ContextMenuStrip = menu;
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
        if (_trayIcon is not null) _trayIcon.Visible = false;
    }

    private void ExitFromTray()
    {
        if (_trayIcon is not null) _trayIcon.Visible = false;
        Close();   // routes through Window_Closing for the normal shutdown/cleanup
    }

    private void Window_Closing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        _trayIcon?.Dispose();
        _engine?.StopAndWait(TimeSpan.FromSeconds(2));
        _engine?.Dispose();
        _rumourEngine?.Dispose();
        RumourOverlayManager.Close();
        _rumourCapture?.Dispose();
        _ritualEngine?.Dispose();
        _ritualChime?.Dispose();
        _ritualCapture?.Dispose();
        _repo?.Dispose();
        _icons?.Dispose();
        _http.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private async void LeagueBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading || LeagueBox.SelectedItem is not string league || league == _config.LeagueName) return;
        if (_startingUp) return;  // prevent overlapping StartupAsync calls (rapid league changes)
        _startingUp = true;
        try
        {
            LeagueBox.IsEnabled = false;  // disable during reload
            _config.LeagueName = league;
            ConfigStore.Save(_config);
            await StartupAsync();   // re-fetch prices for the newly selected league
        }
        finally
        {
            LeagueBox.IsEnabled = true;
            _startingUp = false;
        }
    }

}
