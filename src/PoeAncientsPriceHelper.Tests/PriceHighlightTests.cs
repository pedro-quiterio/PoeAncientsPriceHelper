using PoeAncientsPriceHelper;

namespace PoeAncientsPriceHelper.Tests;

public class PriceHighlightTests
{
    private static PriceRow Row(string name, decimal divine, int multiplier = 1, MemeKind meme = MemeKind.None, bool hasPrice = true) =>
        new(100, name, divine, divine * 100, hasPrice, multiplier, name, true, meme);

    private static string? Top(params PriceRow[] rows) => PriceOverlayForm.MostValuable(rows)?.Name;

    private static readonly PriceRow Mirrors = Row("random currency", 0m, 5, MemeKind.Mirror);
    private static readonly PriceRow Headhunter = Row("unique belt", 0m, 1, MemeKind.Headhunter);

    [Fact]
    public void MemeRowsAreSkipped() =>
        Assert.Equal("best", Top(Mirrors, Row("cheap", 0.1m), Row("best", 0.5m), Headhunter));

    [Fact]
    public void StackTotalDecides() =>
        Assert.Equal("stack", Top(Row("single", 0.5m), Row("stack", 0.2m, 3)));

    [Fact]
    public void ASingleRealPriceIsNotHighlighted() =>
        Assert.Null(Top(Mirrors, Row("only", 0.5m), Row("no data", 0m, meme: MemeKind.NoInfo), Row("unread", 0m, hasPrice: false)));
}
