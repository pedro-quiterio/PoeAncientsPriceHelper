using PoeAncientsPriceHelper;

namespace PoeAncientsPriceHelper.Tests;

public class PriceOverlayNameTests
{
    private static PriceRow Row(bool hasPrice = true, MemeKind meme = MemeKind.None, string displayName = "Saqawal's Rune of Memory") =>
        new(100, "lx Saqawals Rune of Memory", 0.1m, 4.9m, hasPrice, 1, "saqawal s rune of memory", true, meme, DisplayName: displayName);

    [Fact]
    public void NameLabel_UsesTheMatchedItemName_NotTheOcrText() =>
        Assert.Equal("Saqawal's Rune of Memory", Row().NameLabel);

    [Fact]
    public void NameLabel_FallsBackToTheKey_WhenThereIsNoDisplayName() =>
        Assert.Equal("saqawal s rune of memory", Row(displayName: "").NameLabel);

    [Fact]
    public void NameLabel_ShownForKnownItemsWithoutMarketData() =>
        Assert.Equal("Saqawal's Rune of Memory", Row(meme: MemeKind.NoInfo).NameLabel);

    [Theory]
    [InlineData(false, 0)]   // unmatched row: nothing to name
    [InlineData(true, 1)]    // Mirror easter egg: has its own caption
    [InlineData(true, 2)]    // Headhunter easter egg
    public void NameLabel_EmptyWhenThereIsNothingToName(bool hasPrice, int meme) =>
        Assert.Equal("", Row(hasPrice, (MemeKind)meme).NameLabel);

    [Fact]
    public void MergeReads_KeepsTheDisplayName_OnALockedRow()
    {
        var slots = new List<ScanEngine.RowSlot>();
        var display = ScanEngine.MergeReads(slots, [Row()], DateTime.UtcNow);
        Assert.Equal("Saqawal's Rune of Memory", Assert.Single(display).NameLabel);
    }
}
