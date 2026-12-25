using PoeAncientsPriceHelper;

namespace PoeAncientsPriceHelper.Tests;

// Thaumaturgic Flux is priced per level, and one level can cost several times another (#84, #81).
public class ItemLevelTests
{
    [Theory]
    [InlineData("thaumaturgic flux level 18", "18")]
    [InlineData("thaumaturgic flux", null)]
    [InlineData("skill level 20 fragments of the past", null)]
    public void LevelOf_ReadsTheLevelAtTheEnd(string name, string? expected) =>
        Assert.Equal(expected, ScanEngine.LevelOf(name));

    [Theory]
    [InlineData("thaumaturgc flux level 13", "thaumaturgic flux level 13")]   // misread name, clean level
    [InlineData("thaumaturgic flux level 18", null)]                          // that level isn't priced
    [InlineData("thaumaturgic flux level 1b", null)]                          // unreadable level
    [InlineData("chiling flux", "chilling flux")]                             // no level: as before
    public void FuzzyMatchNeverCrossesLevels(string read, string? expected)
    {
        var prices = new[] { "thaumaturgic flux level 13", "thaumaturgic flux level 16", "chilling flux" }
            .ToDictionary(k => k, k => new PriceEntry(1m, 1m, true, k));
        var byLength = prices.Keys.GroupBy(k => k.Length).ToDictionary(g => g.Key, g => g.ToList());
        Assert.Equal(expected, ScanEngine.BestFuzzy(prices, byLength, read)?.Key);
    }

    [Theory]
    [InlineData("Чародейский расплав (Уровень 18) (1)", "thaumaturgic flux level 18")]
    [InlineData("Чародейскии расплав (Уровень 13) (2)", "thaumaturgic flux level 13")]
    [InlineData("Чародейский расплав (Уровень ??)", "thaumaturgic flux")]
    public void RussianFluxKeepsItsLevel(string raw, string expected) =>
        Assert.Equal(expected, NameTranslator.ForLanguage("ru").Translate(
            OcrScanner.StripLeadingNoise(NameNormalizer.Normalize(OcrScanner.StripTrailingStackCount(raw)))));

    [Theory]
    [InlineData("ru-RU,en-US", "en-US")]
    [InlineData("en-GB,en-US", "en-US")]
    [InlineData("ru-RU,en-GB", "en-GB")]
    [InlineData("ru-RU,pt-PT", null)]
    [InlineData("", null)]
    public void EnglishClientPicksAnEnglishRecognizer(string installed, string? expected) =>
        Assert.Equal(expected, OcrScanner.EnglishRecognizerTag(installed.Split(',', StringSplitOptions.RemoveEmptyEntries)));
}

// OCR sometimes loses the first word of a long name, which can leave another real item's name (#81).
public class CutShortReadTests
{
    private const string Full = "perfect orb of transmutation", Cut = "orb of transmutation";

    private static PriceRow Row(string name, int y = 100) => new(y, name, 1m, 1m, true, 1, name, true);

    private static string[] Read(List<ScanEngine.RowSlot> slots, params PriceRow[] reads) =>
        ScanEngine.MergeReads(slots, reads, DateTime.UtcNow).Select(r => r.Name).ToArray();

    [Fact]
    public void FullNameSurvivesLaterCutReads()
    {
        var slots = new List<ScanEngine.RowSlot>();
        Read(slots, Row(Full));
        for (int i = 0; i < 10; i++) Assert.Equal([Full], Read(slots, Row(Cut)));
    }

    [Fact]
    public void FullNameReplacesAnEarlierCutRead()
    {
        var slots = new List<ScanEngine.RowSlot>();
        Assert.Equal([Cut], Read(slots, Row(Cut)));
        Assert.Equal([Full], Read(slots, Row(Full)));
    }

    [Fact]
    public void TwoCutReadsAreNotAPanelSwitch()
    {
        var slots = new List<ScanEngine.RowSlot>();
        Read(slots, Row(Full), Row("greater chaos orb", 150));
        Assert.Equal([Full, "greater chaos orb"], Read(slots, Row(Cut), Row("chaos orb", 150)));
    }

    // A real normal orb in the same spot, on another panel, still gets its own price.
    [Fact]
    public void ShorterItemIsShownWhenThePanelChanged()
    {
        var slots = new List<ScanEngine.RowSlot>();
        Read(slots, Row(Full), Row("void flux", 150));
        Assert.Equal([Cut, "chaos orb"], Read(slots, Row(Cut), Row("chaos orb", 150)));
    }

    [Fact]
    public void DifferentItemStillReplacesTheRow()
    {
        var slots = new List<ScanEngine.RowSlot>();
        Read(slots, Row(Full));
        Assert.Equal(["chaos orb"], Read(slots, Row("chaos orb")));
    }
}
