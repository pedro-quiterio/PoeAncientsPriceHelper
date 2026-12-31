using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace PoeAncientsPriceHelper;

internal sealed record OcrRow(string NormalizedName, string RawText, int CenterY,
                              int Multiplier = 1, bool MultiplierExplicit = false);

// A single OCR'd line with its bounding box, in the supplied bitmap's pixel coordinates. Used by the
// rumour helper, which needs raw lines + positions across a whole frame rather than the price-panel
// row extraction Scan performs.
internal sealed record OcrTextLine(string Text, System.Drawing.Rectangle Bounds);

internal sealed class OcrScanner
{
    private readonly OcrEngine _engine;
    private readonly Action<string>? _log;
    private readonly bool _debug;
    private const int UpscaleFactor = 3;
    private const int MinNameLength = 4;
    // A real row must contain a word at least this long. 4 (not 5) so two-short-word names
    // like "Void Flux" survive; OCR fragments are still mostly 1–3 char tokens. Both gates run on
    // CJK-WEIGHTED lengths (see EffectiveLength): one zh-TW ideograph carries about a whole Latin
    // word of meaning, so 3-char currency names like "混沌石" (Chaos Orb) must pass what a
    // 3-letter Latin fragment cannot.
    private const int MinWordLength = 4;

    // Pre-compiled regexes for StripLeadingNoise / ExtractMultiplier — these run on every OCR'd
    // line (~every 100ms while a panel is open), so avoiding the per-call recompile is a meaningful
    // saving on the hot path. (NormalizeName's regexes live in NameNormalizer.)
    // The 'x' may be glued straight onto the name when OCR drops the space ("6xArcanist's Etcher"),
    // so the marker is allowed to be followed by a letter — only a trailing DIGIT is rejected (that
    // would be an ambiguous "6x5", not a stack marker). The marker class is [xх×]: Latin x, Cyrillic х
    // (a localized client writes "14х"), and the "×" sign; the lookbehind is \p{L} (any letter, not just
    // a–z) so a Cyrillic letter before the digit doesn't slip past as a false marker boundary.
    private static readonly Regex MultiplierPattern = new(@"(?<![\p{L}0-9])(\d{1,3})\s*[xх×](?![0-9])", RegexOptions.Compiled);
    // Leading noise = short (1–2 char) tokens and digit-bearing junk tokens ("l8", "l38", cost-rune
    // glyph misreads). The short-token alternative EXCLUDES CJK ideographs — a zh-TW name is never
    // junk, and (although Normalize folds CJK↔CJK gaps away before this runs) a mixed token like
    // "石e" or a residual single ideograph must never be eaten. The digit alternative is guarded by
    // (?!\S*\p{L}{3}) so it does NOT eat a real first word whose letters OCR misread as digits
    // ("Olroth's" → "01roth's"): such a token still holds a 3+ letter run ("roth"), so it is kept
    // and left for the digit-fold resolver (#43). Pure junk ("l8", "l38") has no letter run and is
    // still stripped.
    private static readonly Regex LeadingNoise = new(@"^(?:[^\s\u4E00-\u9FFF]{1,2}\s+|(?!\S*\p{L}{3})\S*\d\S*\s+)+", RegexOptions.Compiled);
    private static readonly Regex QuantityMarker = new(@"(?<!\w)\d+\s*[xх×]\s+", RegexOptions.Compiled);
    // A stack marker at the very start, possibly glued to the name ("6xarcanist s etcher"). Stripped
    // BEFORE LeadingNoise, whose digit-token rule would otherwise swallow "6xarcanist" whole and
    // destroy the item name. Mirrors MultiplierPattern's "letter ok, trailing digit not" boundary.
    private static readonly Regex LeadingQuantity = new(@"^\s*\d{1,3}\s*[xх×](?![0-9])", RegexOptions.Compiled);
    // The same marker at the start of a row, with digits OCR read as look-alike letters: "IOX Divine Orb"
    // is "10x Divine Orb" (#87). Only the first token of the row counts, it can't start with a zero, and
    // it must be followed by a space, so letters inside a name are never read as a count.
    private static readonly Regex LookalikeQuantity = new(@"^([1-9il][0-9iloо]{0,2})\s*[xх×](?=\s)", RegexOptions.Compiled);
    // \p{L} (any-script letter), not [a-z]: an ASCII-only class would treat every Cyrillic/Greek
    // char as "non-alpha" and strip a whole non-Latin name to "" → REJ:short (#39). Leading
    // punctuation is removed; a leading accented Latin letter survives too. Digits are KEPT (\p{N} is
    // excluded): by this point LeadingNoise has already dropped any standalone leading digit token, so
    // a digit that survives here is glued to a real first word whose letters OCR read as digits
    // ("01roth's"), which the digit-fold resolver recovers (#43) — stripping it would delete the word.
    private static readonly Regex LeadingNonAlpha = new(@"^[^\p{L}\p{N}]+", RegexOptions.Compiled);
    // The exchange panel appends a stack-count marker in brackets after the item name
    // ("Perfect Chaos Orb (3)"). Left on, it corrupts the name for matching: Normalize drops the
    // brackets but keeps the bare count ("perfect chaos orb 3"), which breaks the EXACT localized→
    // English translation lookup — a Cyrillic client then never matches its ru.json entry (#40), and
    // the count digit is itself often OCR-misread as a letter (Cyrillic "З" for 3, so \p{L} not just
    // \p{N}). English rows only survive today because the fuzzy matcher happens to absorb the stray
    // token. The count is 1–3 letters/digits in brackets at the very END; a gem's earlier "(Level 19)"
    // group is longer (and holds a space) so it never matches, leaving gem-level detection intact.
    // Bracket variants ([ { are allowed since OCR sometimes reads ( as one of them — and the
    // FULL-WIDTH forms（【〔 are included because a zh-TW client writes "混沌石（3）", which
    // Normalize would otherwise turn into "混沌石 3" and break the zh-TW.json exact lookup.
    private static readonly Regex TrailingStackCount = new(@"\s*[(\[{（【〔]\s*[\p{L}\p{N}]{1,3}\s*[)\]}）】〕]\s*$", RegexOptions.Compiled);
    // Some panels (the rune-shape-combination screen, issue #48) show the stack count as a BARE,
    // un-bracketed "xN" after the name — "Saqawal's Rune of Erosion x1" — with no brackets to key on
    // like the exchange panel's "(3)". OCR usually reads the count digit as its look-alike letter
    // ("x1" → "xl"), so we match a trailing "x" (spaced off the name) glued to a 1–3 char run of digits
    // or the letters Windows OCR substitutes for them in this font (l/I→1, o/O→0, S→5, B→8). Left on,
    // the "xl" token breaks the exact localized→English translation and the row is a permanent MISS.
    // (Only the "x1" single-stack case appears on that panel; the exchange panel's real multi-stacks use
    // a LEADING "Nx", handled by MultiplierPattern, which this deliberately does not touch.)
    private static readonly Regex TrailingBareStackCount = new(@"\s+[xх×]\s*[\dlioOSBзЗоОвВ]{1,3}\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // debug gates the diagnostic debug_ocr.png dump (see Scan) and CLI OCR-test raw-line logging.
    // App.DebugMode additionally enables raw-line logging for the live overlay when toggled at runtime.
    // gameLanguage is the app's Settings → Game language code (en/de/fr/pt/ru/sp/zh-TW); when
    // non-English it pins the OCR recognizer to that language so a non-English client is read in
    // its own script (#41).
    public OcrScanner(Action<string>? log = null, bool debug = false, string? gameLanguage = null)
    {
        _engine = CreateEngine(gameLanguage, log);
        _log = log;
        _debug = debug;
    }

    // Build the Windows OCR engine, pinning the recognizer to the selected game language when it isn't
    // English. TryCreateFromUserProfileLanguages() — the old sole path — keys off the WINDOWS profile
    // language list, NOT the installed recognizers or the app's setting, so a Russian client on an
    // English Windows got the Latin recognizer and every Cyrillic name came back transliterated
    // ("Сфера хаоса" → "@epa xaoca"), a guaranteed MISS (#41). Selecting the recognizer that matches
    // the game language fixes it; if that recognizer isn't installed we fall back to the profile/English
    // engine and log the genuine "install the OCR pack" case with the recognizers that ARE available.
    private static OcrEngine CreateEngine(string? gameLanguage, Action<string>? log) =>
        TryCreateEngine(gameLanguage, log)
        ?? throw new InvalidOperationException("Windows OCR is not available. Install an English OCR language pack in Windows language settings.");

    // False when Windows has no recognizer the app can use for this game language (#72, #75). Callers
    // check this before constructing a scanner, because the constructor throws in that case.
    public static bool IsAvailable(string? gameLanguage = null) => TryCreateEngine(gameLanguage, null) is not null;

    // True when the game language uses the Latin alphabet but the only recognizer the app can use doesn't.
    // Many names still get a price, but others come back in the wrong alphabet ("соигаде", #84).
    public static bool ReadsWrongAlphabet(string? gameLanguage) =>
        TryCreateEngine(gameLanguage, null) is { } engine
        && IsAlphabetMismatch(gameLanguage, engine.RecognizerLanguage.LanguageTag);

    internal static bool IsAlphabetMismatch(string? gameLanguage, string recognizerTag) =>
        IsLatin(OcrPackHelp.PackTag(gameLanguage)) && !IsLatin(recognizerTag);

    private static bool IsLatin(string tag) => new Language(tag).Script == "Latn";

    private static OcrEngine? TryCreateEngine(string? gameLanguage, Action<string>? log)
    {
        // Test seam: behave as if no OCR pack were installed. Never set in production.
        if (Environment.GetEnvironmentVariable("POEPRICE_TEST_NO_OCR") == "1") return null;

        var tag = OcrLanguageTag(gameLanguage);
        if (tag is not null)
        {
            try
            {
                var forLanguage = OcrEngine.TryCreateFromLanguage(new Language(tag));
                if (forLanguage is not null)
                {
                    log?.Invoke($"OCR recognizer '{forLanguage.RecognizerLanguage.LanguageTag}' selected for game language '{gameLanguage}'");
                    return forLanguage;
                }
                var available = string.Join(", ", OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag));
                log?.Invoke($"OCR recognizer for '{tag}' is not installed — falling back to the Windows profile/English recognizer, " +
                            $"so '{gameLanguage}' text will be misread. Install the '{tag}' OCR language feature in Windows. " +
                            $"Available recognizers: [{available}]");
            }
            catch (Exception ex)
            {
                // A malformed config code (hand-edited) must never crash startup — fall back.
                log?.Invoke($"OCR recognizer selection for '{tag}' failed ({ex.Message}); using the profile/English recognizer");
            }
        }

        OcrEngine? engine;
        try
        {
            // English client: ask for an English recognizer by name. The profile default is the first
            // Windows language with an OCR pack, and a Russian one reads English words in Cyrillic (#84:
            // "Courage" came back as "соигаде").
            var english = tag is null ? EnglishRecognizerTag(OcrEngine.AvailableRecognizerLanguages.Select(l => l.LanguageTag)) : null;
            engine = (english is not null ? OcrEngine.TryCreateFromLanguage(new Language(english)) : null)
                ?? OcrEngine.TryCreateFromUserProfileLanguages()
                ?? OcrEngine.TryCreateFromLanguage(new Language("en-US"));
        }
        catch (Exception ex)
        {
            // Windows editions without the OCR component can throw here instead of returning null.
            log?.Invoke($"Windows OCR is unavailable: {ex.Message}");
            return null;
        }
        if (engine is not null)
            log?.Invoke($"OCR using recognizer '{engine.RecognizerLanguage.LanguageTag}'");
        return engine;
    }

    // The installed English recognizer to use, preferring en-US, or null when there is none.
    internal static string? EnglishRecognizerTag(IEnumerable<string> installed)
    {
        var english = installed.Where(t => t.Equals("en", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("en-", StringComparison.OrdinalIgnoreCase)).ToList();
        return english.FirstOrDefault(t => t.Equals("en-US", StringComparison.OrdinalIgnoreCase)) ?? english.FirstOrDefault();
    }

    // Map the app's Game-language code to the BCP-47 tag Windows OCR expects, or null when no override
    // is wanted (English is picked in TryCreateEngine). Mostly identity — de/fr/pt/ru pass straight through —
    // but the app spells Spanish "sp" while Windows/BCP-47 uses "es". new Language(tag) resolves the tag
    // to the best installed regional recognizer (e.g. "ru" → ru-RU).
    internal static string? OcrLanguageTag(string? gameLanguage)
    {
        if (string.IsNullOrWhiteSpace(gameLanguage)) return null;
        return gameLanguage.Trim().ToLowerInvariant() switch
        {
            "en" => null,     // see EnglishRecognizerTag
            "ru" => "ru-RU",  // pin the regional Russian recognizer (matches MainWindow's OCR-availability check)
            "sp" => "es",     // the app's Spanish code is "sp"; Windows uses "es"
            var code => code,
        };
    }

    // Each row starts with ~3 cost-rune glyphs on the left, then "Nx ItemName". Cropping the
    // left IconColumnFraction removes the glyphs (which produce leading OCR garbage) while
    // keeping the quantity marker and the name. RightTrimFraction shaves the panel's right
    // border, which otherwise tacks stray characters onto the last word.
    // (internal so the overlay can draw a box matching exactly what is OCR'd.)
    internal const double IconColumnFraction = 0.30;
    internal const double RightTrimFraction = 0.02;

    public IReadOnlyList<OcrRow> Scan(Bitmap regionBitmap)
    {
        int leftCut = Math.Max(1, (int)(regionBitmap.Width * IconColumnFraction));
        int rightCut = (int)(regionBitmap.Width * RightTrimFraction);
        int cropW = Math.Max(1, regionBitmap.Width - leftCut - rightCut);
        using var cropped = CropBitmap(regionBitmap, leftCut, 0, cropW, regionBitmap.Height);
        using var preprocessed = Preprocess(cropped);
        int scale = GetSafeUpscaleFactor(preprocessed);
        using var upscaled = Upscale(preprocessed, scale);
        using var softwareBitmap = ToSoftwareBitmap(upscaled);
        int height = regionBitmap.Height;

        var result = _engine.RecognizeAsync(softwareBitmap).AsTask().GetAwaiter().GetResult();
        var rows = ExtractRows(result, height, scale);

        // When OCR catches few rows, dump the exact image fed to Windows OCR for inspection. Debug-only:
        // for end users this would be needless disk churn (~every 100ms while a panel mis-detects).
        if (_debug && rows.Count <= 2)
        {
            try { upscaled.Save(Path.Combine(AppPaths.DataDir, "debug_ocr.png"), System.Drawing.Imaging.ImageFormat.Png); }
            catch { /* best-effort diagnostic */ }
        }
        return rows;
    }

    // General full-frame OCR for the rumour helper: returns every recognised line with its bounding
    // box (in the supplied bitmap's pixel coords), instead of the price-panel row extraction Scan does.
    // Optionally inverts first (light-on-dark game text → dark-on-light reads more reliably), and
    // downscales when the frame exceeds the engine's MaxImageDimension, mapping the boxes back to
    // original coordinates so callers can position an overlay against them.
    public IReadOnlyList<OcrTextLine> RecognizeLines(Bitmap bmp, bool invert = true, int upscale = 1)
    {
        // Small regions (e.g. the Atlas "WORLD" gate band at low/windowed resolutions) carry text only
        // ~20px tall, which the OCR engine returns nothing for; upscaling first makes it readable (#45).
        using var enlarged = upscale > 1 ? Upscale(bmp, upscale) : null;
        var source = enlarged ?? bmp;

        using var prepared = invert ? Preprocess(source) : null;
        var working = prepared ?? source;

        int maxDim = (int)OcrEngine.MaxImageDimension;
        double scale = 1.0;
        if (maxDim > 0 && Math.Max(working.Width, working.Height) > maxDim)
            scale = (double)maxDim / Math.Max(working.Width, working.Height);

        using var scaled = scale < 1.0 ? Resize(working, scale) : null;
        using var softwareBitmap = ToSoftwareBitmap(scaled ?? working);

        var result = _engine.RecognizeAsync(softwareBitmap).AsTask().GetAwaiter().GetResult();
        var lines = new List<OcrTextLine>(result.Lines.Count);
        foreach (var line in result.Lines)
        {
            if (string.IsNullOrWhiteSpace(line.Text) || line.Words.Count == 0) continue;
            // Map boxes back through BOTH the upscale and any max-dimension downscale to source coords.
            var bounds = UnionBounds(line, scale * upscale);
            if (!bounds.IsEmpty) lines.Add(new OcrTextLine(line.Text.Trim(), bounds));
        }
        return lines;
    }

    // Union of a line's word bounding rects, scaled back to the original (pre-downscale) coordinates.
    private static Rectangle UnionBounds(OcrLine line, double scale)
    {
        double l = double.MaxValue, t = double.MaxValue, r = double.MinValue, b = double.MinValue;
        foreach (var w in line.Words)
        {
            var box = w.BoundingRect;
            l = Math.Min(l, box.X); t = Math.Min(t, box.Y);
            r = Math.Max(r, box.X + box.Width); b = Math.Max(b, box.Y + box.Height);
        }
        if (l > r || t > b) return Rectangle.Empty;
        return Rectangle.FromLTRB(
            (int)Math.Floor(l / scale), (int)Math.Floor(t / scale),
            (int)Math.Ceiling(r / scale), (int)Math.Ceiling(b / scale));
    }

    // Fractional downscale (Upscale only does integer factors), used to fit a full frame under
    // OcrEngine.MaxImageDimension.
    private static Bitmap Resize(Bitmap src, double scale)
    {
        int w = Math.Max(1, (int)Math.Round(src.Width * scale));
        int h = Math.Max(1, (int)Math.Round(src.Height * scale));
        var dst = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(src, 0, 0, w, h);
        return dst;
    }

    private static int GetSafeUpscaleFactor(Bitmap bitmap)
    {
        int maxDim = (int)OcrEngine.MaxImageDimension;
        if (maxDim <= 0) return UpscaleFactor;
        int byWidth = maxDim / Math.Max(1, bitmap.Width);
        int byHeight = maxDim / Math.Max(1, bitmap.Height);
        return Math.Max(1, Math.Min(UpscaleFactor, Math.Min(byWidth, byHeight)));
    }

    private static Bitmap CropBitmap(Bitmap src, int x, int y, int w, int h)
    {
        var dst = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dst);
        g.DrawImage(src, new Rectangle(0, 0, w, h), new Rectangle(x, y, w, h), GraphicsUnit.Pixel);
        return dst;
    }

    private IReadOnlyList<OcrRow> ExtractRows(OcrResult result, int bitmapHeight, int scale = 1)
    {
        var rows = new List<OcrRow>();
        List<string>? diag = ShouldLogOcrDiagnostics ? [] : null;

        foreach (var line in result.Lines)
        {
            var text = line.Text;
            string? reject = null;
            string normalized = "";
            int multiplier = 1;
            bool multiplierExplicit = false;
            int centerY = 0;

            if (string.IsNullOrWhiteSpace(text))
            {
                reject = "empty";
            }
            else if (line.Words.Count == 0)
            {
                reject = "nowords";
            }
            else
            {
                centerY = GetLineCenterY(line, bitmapHeight, scale);
                var normalizedRaw = NameNormalizer.Normalize(StripTrailingStackCount(text));
                (multiplier, multiplierExplicit) = ReadQuantity(text);
                normalized = StripLeadingNoise(normalizedRaw);
                reject = NameGateRejectReason(normalized);
            }

            if (reject is null)
                rows.Add(new OcrRow(normalized, text.Trim(), centerY, multiplier, multiplierExplicit));
            diag?.Add($"y={centerY} words={line.Words.Count} '{(text ?? "").Trim()}'{(reject is null ? "" : $" REJ:{reject}")}");
        }

        rows.Sort((x, y) => x.CenterY.CompareTo(y.CenterY));

        // Diagnostic: when few rows survive, show every line Windows OCR actually produced so we
        // can tell "OCR only saw 1 line" from "saw 5 but the filters dropped 4".
        if (rows.Count <= 2 && diag is { Count: > 0 })
            _log?.Invoke($"OCR raw {diag.Count} lines → " + string.Join(" | ", diag));

        return rows;
    }

    private static int GetLineCenterY(OcrLine line, int bitmapHeight, int scale)
    {
        double top = double.MaxValue;
        double bottom = double.MinValue;
        foreach (var word in line.Words)
        {
            var box = word.BoundingRect;
            top = Math.Min(top, box.Y);
            bottom = Math.Max(bottom, box.Y + box.Height);
        }
        if (top == double.MaxValue || bottom == double.MinValue) return 0;
        return Math.Clamp((int)Math.Round((top + bottom) / 2.0 / scale), 0, bitmapHeight - 1);
    }

    private static Bitmap Upscale(Bitmap src, int factor)
    {
        var dst = new Bitmap(src.Width * factor, src.Height * factor, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(src, 0, 0, dst.Width, dst.Height);
        return dst;
    }

    // The list shows a stack quantity as "Nx" before the item name ("1x", "2x", "14x").
    // Capture it so the price can be multiplied by the stack size. Read from the raw
    // normalized string BEFORE StripLeadingNoise removes the marker. Returns 1 when absent.
    internal static int ExtractMultiplier(string normalized) =>
        ExtractMultiplierWithConfidence(normalized).Multiplier;

    // Same parse, but also reports whether an explicit "Nx" marker was actually read (Explicit=true)
    // versus the absent-marker fallback to 1 (Explicit=false). The caller uses that to tell a real
    // stack from an assumed single, so a pass where OCR drops the marker doesn't flip a known stack
    // back to a unit price. (See ScanEngine quantity memory.)
    internal static (int Multiplier, bool Explicit) ExtractMultiplierWithConfidence(string normalized)
    {
        normalized = RestoreLeadingDigits(normalized);
        var m = MultiplierPattern.Match(normalized);
        // Fall back to a TRAILING marker ("Сфера хаоса х14", "… ×14") when there is no leading "Nx".
        // A localized client can render the stack quantity after the name; the marker is [xх×] here too.
        if (!m.Success) m = TrailingMultiplier.Match(normalized);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var n) && n >= 1)
            return (Math.Min(n, 999), true);
        return (1, false);
    }

    // Turn a look-alike count at the start of a normalized row back into digits: "iox divine orb" →
    // "10x divine orb". Any other row is returned unchanged.
    internal static string RestoreLeadingDigits(string normalized)
    {
        var m = LookalikeQuantity.Match(normalized);
        if (!m.Success) return normalized;
        var digits = m.Groups[1].Value.Replace('i', '1').Replace('l', '1').Replace('o', '0').Replace('о', '0');
        return digits + "x" + normalized[m.Length..];
    }

    // The quantity of a RAW OCR line. An "Nx" / "xN" marker is read from the FULL normalized text (the
    // name path strips it); failing that, the bracketed count a Russian or zh-TW client puts after the
    // name, "Большая сфера царей (3)" (#80). That one needs the raw text: the brackets are what mark it
    // as a count, and Normalize drops them.
    internal static (int Multiplier, bool Explicit) ReadQuantity(string raw)
    {
        var marker = ExtractMultiplierWithConfidence(NameNormalizer.Normalize(raw));
        if (marker.Explicit) return marker;
        var m = BracketedCount.Match(raw);
        if (!m.Success) return (1, false);
        // OCR often reads the count as a look-alike letter, "(З)" for "(3)" (#40).
        var digits = string.Concat(m.Groups[1].Value.Select(c => c switch
        {
            'l' or 'I' => '1',
            'O' or 'o' or 'О' or 'о' => '0',
            'З' or 'з' => '3',
            _ => c,
        }));
        return int.TryParse(digits, out var n) && n >= 1 ? (n, true) : (1, false);
    }

    // Same brackets as TrailingStackCount, but only characters that can stand for a digit.
    private static readonly Regex BracketedCount = new(@"[(\[{（【〔]\s*([0-9lIOoОоЗз]{1,3})\s*[)\]}）】〕]\s*$", RegexOptions.Compiled);

    // Trailing stack marker "<name> x14" / "х14" / "×14" — the after-the-name form some localized panels
    // use. Only read when no leading "Nx" was found (see ExtractMultiplierWithConfidence).
    private static readonly Regex TrailingMultiplier = new(@"\s+[xх×]\s*([0-9]{1,3})$", RegexOptions.Compiled);

    // Remove a trailing stack-count marker, both the exchange panel's bracketed form ("Perfect Chaos
    // Orb (3)" → "Perfect Chaos Orb") and the rune-panel's bare "xN" form ("Saqawal's Rune x1" →
    // "Saqawal's Rune", #48). Runs on the RAW OCR line before normalization — the brackets / the "x"
    // boundary are the reliable signal and are gone after Normalize. Only the last, short bracketed
    // group goes; a gem's "(Level 19)" is left in place.
    internal static string StripTrailingStackCount(string raw)
    {
        var s = TrailingStackCount.Replace(raw, "").TrimEnd();
        return TrailingBareStackCount.Replace(s, "").TrimEnd();
    }

    // Strip leading noise: a glued stack marker ("6xarcanist…"), then short/numeric tokens ("e",
    // "l8"), then anything before the first quantity marker ("1x", "11x"), then remaining leading
    // non-alpha chars.
    // e.g. "6x arcanist s etcher" / "6xarcanist s etcher" → "arcanist s etcher"
    // e.g. "krogin 1x ancient rune of decay"             → "ancient rune of decay"
    // e.g. "e l8 n 1x the greatwolf"                      → "the greatwolf"
    internal static string StripLeadingNoise(string normalized)
    {
        // Remove a leading "Nx" first — even when OCR glued it to the name. LeadingNoise's digit-token
        // rule would otherwise eat the whole "6xarcanist" token and leave only "s etcher".
        var s = LeadingQuantity.Replace(RestoreLeadingDigits(normalized), "");
        s = LeadingNoise.Replace(s, "");
        // If a quantity marker still exists, drop everything before (and including) it
        var qm = QuantityMarker.Match(s);
        if (qm.Success) s = s.Substring(qm.Index + qm.Length);
        s = LeadingNonAlpha.Replace(s, "");
        return s.Trim();
    }

    // The row-admission length gates, in one place so the reject reason (shown in the OCR diag
    // line) and the checks can't drift apart. Both gates compare CJK-WEIGHTED lengths: a zh-TW
    // ideograph encodes roughly a Latin word of meaning, so it counts as 2 (see EffectiveLength) —
    // without the weighting every 3-char zh-TW currency name ("混沌石", "神聖石", "崇高石"…)
    // died as REJ:short before the translation lookup ever ran, and any OCR-per-character spacing
    // turned into REJ:noword on top. Latin/Cyrillic behaviour is byte-identical to the old
    // raw-Length checks (their chars all weigh 1).
    internal static string? NameGateRejectReason(string normalized)
    {
        if (EffectiveLength(normalized) < MinNameLength) return "short";
        if (!HasLongWord(normalized, MinWordLength)) return "noword";
        return null;
    }

    // Name length with each CJK ideograph weighing 2 Latin characters. A 3-char zh-TW name scores
    // 6 (passes MinNameLength); a lone ideograph ("石", stray OCR debris) scores 2 and stays out.
    internal static int EffectiveLength(string normalized)
    {
        int len = 0;
        foreach (char c in normalized)
            len += NameNormalizer.IsCjkIdeograph(c) ? 2 : 1;
        return len;
    }

    private static bool HasLongWord(string normalized, int minLen)
    {
        int run = 0;
        foreach (char c in normalized)
        {
            if (char.IsLetter(c))
            {
                // CJK-weighted run: two adjacent ideographs reach minLen (a 2-char CJK run is a
                // word), while a single ideograph among Latin junk does not — so "石 e" is still
                // rejected as fragment noise.
                run += NameNormalizer.IsCjkIdeograph(c) ? 2 : 1;
                if (run >= minLen) return true;
            }
            else run = 0;
        }
        return false;
    }

    // PoE list panel has light text on a textured dark background. Feed Windows OCR dark text on
    // a light background, which is the shape most OCR engines handle more consistently.
    private static Bitmap Preprocess(Bitmap src)
    {
        var dst = new Bitmap(src.Width, src.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dst);
        g.DrawImage(src, 0, 0);
        InvertBitmap(dst);
        return dst;
    }

    private static void InvertBitmap(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height),
            ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            int len = data.Stride * bmp.Height;
            var buf = new byte[len];
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0, buf, 0, len);
            for (int i = 0; i < buf.Length; i++) buf[i] = (byte)(255 - buf[i]);
            System.Runtime.InteropServices.Marshal.Copy(buf, 0, data.Scan0, len);
        }
        finally { bmp.UnlockBits(data); }
    }

    private static SoftwareBitmap ToSoftwareBitmap(Bitmap bmp)
    {
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Bmp);
        ms.Position = 0;
        using var stream = ms.AsRandomAccessStream();
        var decoder = BitmapDecoder.CreateAsync(stream).AsTask().GetAwaiter().GetResult();
        return decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
            .AsTask().GetAwaiter().GetResult();
    }

    private bool ShouldLogOcrDiagnostics => _log is not null && (_debug || App.DebugMode);
}
