using System.Drawing;
using PoeAncientsPriceHelper;

namespace PoeAncientsPriceHelper.Tests;

public class ListDetectorTests
{
    // The panel from #85: light rows on darker empty paper, with dark letters on the right of each row.
    private static Bitmap Panel(int rows, Color paper, Color row)
    {
        var bmp = SolidBitmap(570, 615, paper);
        using var g = Graphics.FromImage(bmp);
        using var strip = new SolidBrush(row);
        for (int i = 0; i < rows; i++)
        {
            g.FillRectangle(strip, 5, 5 + i * 54, 560, 46);
            for (int x = 420; x < 560; x += 12) g.FillRectangle(Brushes.Black, x, 20 + i * 54, 3, 16);
        }
        return bmp;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(10)]
    public void ShortListIsFoundByItsTopRow(int rows)
    {
        using var bmp = Panel(rows, Color.FromArgb(106, 97, 79), Color.FromArgb(178, 170, 155));
        Assert.True(new ListDetector().HasRewardRowNearTop(bmp));
    }

    [Fact]
    public void EmptyPaperAndDarkGroundHaveNoTopRow()
    {
        using var paper = Panel(0, Color.FromArgb(106, 97, 79), Color.White);
        using var ground = SolidBitmap(570, 615, Color.FromArgb(40, 40, 40));
        Assert.False(new ListDetector().HasRewardRowNearTop(paper));
        Assert.False(new ListDetector().HasRewardRowNearTop(ground));
    }

    // Loot, snow or an effect that covers only part of the width is not a row.
    [Fact]
    public void BrightPatchIsNotATopRow()
    {
        using var bmp = SolidBitmap(570, 615, Color.FromArgb(40, 40, 40));
        using (var g = Graphics.FromImage(bmp)) g.FillRectangle(Brushes.White, 300, 0, 180, 300);
        Assert.False(new ListDetector().HasRewardRowNearTop(bmp));
    }

    private static Bitmap SolidBitmap(int w, int h, Color c)
    {
        var bmp = new Bitmap(w, h);
        using var g = Graphics.FromImage(bmp);
        g.Clear(c);
        return bmp;
    }

    [Fact]
    public void SampleAverage_ReturnsBrightStripAverage()
    {
        var detector = new ListDetector();
        using var bmp = SolidBitmap(100, 100, Color.FromArgb(187, 179, 162)); // #BBB3A2 — alloy panel
        var avg = detector.SampleAverage(bmp);
        Assert.Equal(187, avg.R);
        Assert.Equal(179, avg.G);
        Assert.Equal(162, avg.B);
    }

    [Fact]
    public void SampleAverage_ReturnsMediumBrightStripAverage()
    {
        var detector = new ListDetector();
        using var bmp = SolidBitmap(100, 100, Color.FromArgb(116, 103, 84)); // #746754 — rune panel, brightness 101
        var avg = detector.SampleAverage(bmp);
        Assert.Equal(116, avg.R);
        Assert.Equal(103, avg.G);
        Assert.Equal(84, avg.B);
    }

    [Fact]
    public void SampleAverage_ReturnsDarkStripAverage()
    {
        var detector = new ListDetector();
        using var bmp = SolidBitmap(100, 100, Color.FromArgb(6, 6, 6)); // game world terrain
        var avg = detector.SampleAverage(bmp);
        Assert.Equal(6, avg.R);
        Assert.Equal(6, avg.G);
        Assert.Equal(6, avg.B);
    }
}
