using System.Drawing;
using Newtonsoft.Json;

namespace PoeAncientsPriceHelper;

internal sealed class AppConfig
{
    public string LeagueName { get; set; } = "Conquerors of Wraeclast";
    // Leagues offered in the settings dropdown. Add more here as new leagues launch, and when
    // dropping an ended one, map it in EndedLeagues below so saved configs move to its successor.
    // The string is used verbatim as poe.ninja's API league param, so "HC Conquerors of
    // Wraeclast" is the Hardcore variant of "Conquerors of Wraeclast". "Standard" is the permanent league, added for players not
    // on a temp league (#59) — poe.ninja returns real exchange data for it. (Permanent "Hardcore" is
    // deliberately omitted: poe.ninja carries no exchange data for it, so it would only ever price
    // blank.) [JsonIgnore]: this is an app-defined constant, not user data — persisting it makes
    // Newtonsoft APPEND the saved list onto this default on load (ObjectCreationHandling.Auto),
    // duplicating every entry. Keep it code-only.
    [JsonIgnore]
    public List<string> AvailableLeagues { get; set; } =
        ["Conquerors of Wraeclast", "HC Conquerors of Wraeclast", "Standard"];

    // Ended league → its successor. A saved league missing from AvailableLeagues would otherwise leave
    // the dropdown showing the new league while prices were still fetched for the old one. Only known
    // ended leagues are mapped, so a hand-edited LeagueName is left alone.
    private static readonly Dictionary<string, string> EndedLeagues = new()
    {
        ["Runes of Aldur"] = "Conquerors of Wraeclast",
        ["HC Runes of Aldur"] = "HC Conquerors of Wraeclast",
        ["Forbidden Rites"] = "Conquerors of Wraeclast",
        ["HC Forbidden Rites"] = "HC Conquerors of Wraeclast",
    };

    public void MigrateEndedLeague()
    {
        if (LeagueName is not null && EndedLeagues.TryGetValue(LeagueName, out var successor))
            LeagueName = successor;
    }

    public int RegionX { get; set; } = 0;
    public int RegionY { get; set; } = 0;
    public int RegionWidth { get; set; } = 0;
    public int RegionHeight { get; set; } = 0;
    public int OverlayXOffset { get; set; } = 8;
    // Global hotkeys, each stored as a SharpHook KeyCode name (e.g. "VcF3"). Missing in older configs
    // → fall back to the historical defaults (F3 debug, F4 calibrate). They live on the same SharpHook
    // hook. See HotkeyBinding for parse/display.
    public string DebugHotkey { get; set; } = "VcF3";
    public string CalibrateHotkey { get; set; } = "VcF4";
    // When true (default) price scanning runs by itself whenever it can. When false the user starts and
    // stops it with a button, the tray menu or StartStopKey, and the app launches stopped (#78).
    public bool AutoScan { get; set; } = true;
    // Only used when AutoScan is off. Empty = no key, so it can't clash with another tool. Deliberately not
    // named "StartStopHotkey": configs from before v3.18.0 may still hold that one with the old default F5.
    public string StartStopKey { get; set; } = "";
    public string CustomPricesPath { get; set; } = "custom_prices.json";
    // "GDI" forces legacy BitBlt; any other value uses WGC (GPU capture) with GDI fallback.
    public string CaptureBackend { get; set; } = "Auto";
    // PoE 2 client language (#29). The locale code whose name map is loaded to translate OCR'd item
    // names into the English keys poe.ninja prices by. "en" (default) loads no map — English client,
    // identity pass-through. Other codes (de/pt/ru/sp, …) match a locales\<code>.json file.
    public string GameLanguage { get; set; } = "en";
    // UI theme preset name. Default "Toxic" (dark green gradient).
    public string Theme { get; set; } = "Toxic";
    // When true (and a region is calibrated), launching the app minimizes it to the tray. (The name dates
    // from when it also started the scanner; that is AutoScan now.) Missing in older configs → true (the new default behaviour).
    // Skipped under --debug so a troubleshooting session keeps the window and console visible.
    public bool AutoStart { get; set; } = true;

    // Foreground gate (#49). When true (default) the price scan pauses while the game isn't the active
    // window — no capture/OCR, overlay hidden — and resumes on return. Turn off to keep pricing running
    // regardless of what's in front (costs background CPU, but survives odd focus setups where the gate
    // wrongly reads the game as not-foreground). Missing in older configs → the default true, unchanged.
    public bool PauseWhenGameNotFocused { get; set; } = true;

    // Experimental scroll tracking (#68, contributed by @Zatyp-Tema). OFF by default. When on, the price
    // scan follows the reward panel's vertical scroll between OCR passes so priced rows move with the
    // list and offscreen rows are remembered without re-OCR, instead of the stable fixed-position slot
    // locking. It reshapes the core scan loop (30 Hz motion capture + background OCR), so it is opt-in
    // until proven on a range of hardware. Missing in older configs → the default false (stable path).
    public bool ScrollTrackingEnabled { get; set; } = false;

    // Draw the matched item name beside each price (#76), so a wrong match is visible at a glance. Read
    // live by the scan loop. Missing in older configs: the default false (prices only, as before).
    public bool ShowItemNames { get; set; } = false;

    // Island Rumour helper (#36). Enabled by default; when off, the WORLD-gated auto-detect loop is
    // fully idle (no gate check, no OCR). Missing in older configs → the initializer keeps these
    // defaults (Newtonsoft only overwrites keys present in the file), exactly like AutoStart above.
    public bool RumourHelperEnabled { get; set; } = true;
    // How often the full-screen rumour detect runs WHILE on the Atlas map (ms). Clamped on use.
    public int RumourScanIntervalMs { get; set; } = 1800;

    // Atlas gate (#45). When true (default) the loop finds the "WORLD" label automatically at the
    // top-centre of the game window. On windowed / custom-resolution setups where the stylised label
    // can't be read there, the user can turn this off and drag a box over the WORLD label themselves;
    // the region is then stored in absolute screen pixels and OCR'd verbatim as the gate.
    public bool RumourWorldAutoDetect { get; set; } = true;
    public int RumourWorldX { get; set; }
    public int RumourWorldY { get; set; }
    public int RumourWorldWidth { get; set; }
    public int RumourWorldHeight { get; set; }

    // Ritual helper (test branch). Watches a small user-calibrated region for the ritual tribute counter
    // ("N/M") and plays a one-shot chime when it fills (N==M). Enabled by default; when off the loop is
    // fully idle. Missing in older configs → the initializer keeps these defaults, exactly like the
    // Rumour keys above (Newtonsoft only overwrites keys present in the file).
    public bool RitualHelperEnabled { get; set; } = true;
    // Custom chime file (wav/mp3). Empty → the bundled default (assets\ritual_chime.wav). An invalid or
    // missing path falls back to the bundled chime at play time.
    public string RitualChimePath { get; set; } = "";
    // Calibrate-the-ritual-region hotkey, its own SharpHook binding (default F6). Same storage form as
    // the other three hotkeys; missing in older configs → F6.
    public string RitualCalibrateHotkey { get; set; } = "VcF6";
    // The user-drawn ritual counter region, absolute physical screen px (mirrors RegionRect).
    public int RitualRegionX { get; set; }
    public int RitualRegionY { get; set; }
    public int RitualRegionWidth { get; set; }
    public int RitualRegionHeight { get; set; }

    public Rectangle RegionRect
    {
        get => new(RegionX, RegionY, RegionWidth, RegionHeight);
        set { RegionX = value.X; RegionY = value.Y; RegionWidth = value.Width; RegionHeight = value.Height; }
    }

    public bool IsCalibrated => RegionWidth > 0 && RegionHeight > 0;

    public Rectangle RitualRegionRect
    {
        get => new(RitualRegionX, RitualRegionY, RitualRegionWidth, RitualRegionHeight);
        set { RitualRegionX = value.X; RitualRegionY = value.Y; RitualRegionWidth = value.Width; RitualRegionHeight = value.Height; }
    }

    [JsonIgnore]
    public bool IsRitualCalibrated => RitualRegionWidth > 0 && RitualRegionHeight > 0;

    public Rectangle RumourWorldRect
    {
        get => new(RumourWorldX, RumourWorldY, RumourWorldWidth, RumourWorldHeight);
        set { RumourWorldX = value.X; RumourWorldY = value.Y; RumourWorldWidth = value.Width; RumourWorldHeight = value.Height; }
    }

    [JsonIgnore]
    public bool HasManualWorldRegion => RumourWorldWidth > 0 && RumourWorldHeight > 0;
}
