using System.IO;
using PoeAncientsPriceHelper;

namespace PoeAncientsPriceHelper.Tests;

// Regression coverage for the Russian OCR matching fixes (#66): Cyrillic and "×" stack markers,
// composed vs decomposed "ё", mixed Latin/Cyrillic lookalikes, and a localized uncut-gem name whose
// exact level must be pinned separately from its base name. Contributed by @Zatyp-Tema.
public class RussianOcrRegressionTests
{
    private static NameTranslator Russian() => NameTranslator.FromPairs(
    [
        ("Chaos Orb", "Сфера хаоса"),
        ("Chilling Flux", "Студёный расплав"),
        ("Uncut Spirit Gem", "Неогранённый камень духа"),
    ]);

    private static string Resolve(string raw) => Russian().Translate(
        OcrScanner.StripLeadingNoise(NameNormalizer.Normalize(OcrScanner.StripTrailingStackCount(raw))));

    [Theory]
    [InlineData("Студеный расплав", "chilling flux")]          // е read for ё
    [InlineData("Студёный расплав", "chilling flux")]    // decomposed ё (е + combining diaeresis)
    [InlineData("Cфера xаоcа", "chaos orb")]                   // Latin C/x/c read for Cyrillic С/х/с
    [InlineData("14хСфера хаоса", "chaos orb")]                // glued Cyrillic marker
    [InlineData("14× Сфера хаоса (З)", "chaos orb")]           // × marker + bracketed stack count
    [InlineData("Сфера хаоса х1", "chaos orb")]                // trailing Cyrillic marker
    [InlineData("Сфера хаоса хЗ", "chaos orb")]                // trailing marker, count digit read as З
    public void LocalizedOcrVariantsResolve(string raw, string expected) => Assert.Equal(expected, Resolve(raw));

    [Theory]
    [InlineData("14x Сфера хаоса")]
    [InlineData("14х Сфера хаоса")]
    [InlineData("14× Сфера хаоса")]
    [InlineData("Сфера хаоса х14")]
    [InlineData("Сфера хаоса ×14")]
    public void QuantityVariantsPreserveCount(string raw) =>
        Assert.Equal((14, true), OcrScanner.ExtractMultiplierWithConfidence(NameNormalizer.Normalize(raw)));

    [Theory]
    [InlineData("(Уровень 19)")]
    [InlineData("(Ур. 19)")]
    [InlineData("19 уровня")]
    [InlineData("(Level 19)")]
    public void LocalizedGemLevelIsPreserved(string suffix)
    {
        var translated = Resolve($"2х Неограненный камень духа {suffix} (1)");
        Assert.True(ScanEngine.TryResolveGemKey(translated, out var key));
        Assert.Equal("uncut spirit gem level 19", key);
    }

    [Fact]
    public void UnreadableGemLevelIsNotGuessed()
    {
        Assert.True(ScanEngine.TryResolveGemKey(Resolve("Неограненный камень духа (Уровень l9)"), out var key));
        Assert.Null(key);
    }

    // Misreads from #81, against the real ru.json.
    [Theory]
    [InlineData("Руна >кивучести (1)", "rune of vitality")]
    [InlineData("Раду>кный сплав (1)", "prismatic alloy")]
    [InlineData("овершенная сфера превращения (1)", "perfect orb of transmutation")]
    [InlineData("Неогранённый камень утаения (Уровень 19) (1)", "uncut skill gem level 19")]
    [InlineData("Неогранённый камень утаения (Уровень l9) (1)", "uncut skill gem")]   // level never guessed
    [InlineData("Руна освобождения (1)", "rune of liberation")]
    [InlineData("Древняя руна механизма (1)", "ancient rune of mechanism")]
    public void Issue81RowsResolve(string raw, string expected) => Assert.Equal(expected, ResolveBundled(raw));

    // Text that is not close to exactly one item stays untranslated.
    [Theory]
    [InlineData("Большая руна")]
    [InlineData("Древняя руна")]
    [InlineData("Валютный обмен")]
    [InlineData("Рунотворческие комбинации")]
    public void UnrelatedCyrillicIsNotGuessed(string raw) =>
        Assert.Equal(NameNormalizer.Normalize(raw), ResolveBundled(raw));

    // Dropping any one letter of any Russian name gives that item or nothing, never another item.
    [Fact]
    public void OneMissingLetterNeverBecomesAnotherItem()
    {
        using var doc = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "locales", "ru.json")));
        var ru = NameTranslator.ForLanguage("ru");
        int tried = 0, rescued = 0;
        foreach (var e in doc.RootElement.GetProperty("entries").EnumerateObject())
        {
            var english = NameNormalizer.Normalize(e.Name);
            var name = NameNormalizer.Normalize(e.Value.GetString()!);
            for (int i = 0; i < name.Length; i++)
            {
                var damaged = name.Remove(i, 1).Trim();
                var result = ru.Translate(damaged);
                Assert.True(result == damaged || result == english, $"'{damaged}' became '{result}', not '{english}'");
                tried++;
                if (result == english) rescued++;
            }
        }
        Assert.True(rescued > tried * 0.8, $"only {rescued} of {tried} rescued");
    }

    private static string ResolveBundled(string raw) => NameTranslator.ForLanguage("ru").Translate(
        OcrScanner.StripLeadingNoise(NameNormalizer.Normalize(OcrScanner.StripTrailingStackCount(raw))));

    [Fact]
    public void AmbiguousFoldedNameIsNotGuessed()
    {
        var translator = NameTranslator.FromPairs([("Item A", "лёд"), ("Item B", "лед")]);
        Assert.Equal("лeд", translator.Translate("лeд"));
    }
}
