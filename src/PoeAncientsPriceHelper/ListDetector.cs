using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace PoeAncientsPriceHelper;

internal sealed class ListDetector
{
    private const int Cols = 12;
    // Sample the RIGHT portion only — the left ~25% icon column has dark gaps that pull the
    // average down on an open panel. Skipping it raises panel readings well above the dark
    // game world, widening the gap against bright-but-patchy outdoor backgrounds.
    private const double LeftFraction = 0.40;
    private const double RightFraction = 0.98;
    private static readonly double[] RowFractions = [0.20, 0.35, 0.50, 0.65, 0.80];

    // Heights near the top, for HasRewardRowNearTop.
    private static readonly double[] TopRowFractions = [0.02, 0.03, 0.06, 0.08, 0.10, 0.12];
    private const int RowBrightness = 110;
    private const int MinBrightCols = 10;    // of Cols; letters cover the others
    private const int MinBrightHeights = 2;

    // True when a reward row's light paper strip crosses the top of the region. The list fills from the
    // top, so a panel with one or two rewards leaves every SampleAverage height on the darker empty paper
    // and reads as closed (#85: 94, where opening needs more than 100). A strip is bright all the way
    // across; on the screenshots checked, bright game ground reached 2 of the 12 columns at these heights.
    public bool HasRewardRowNearTop(Bitmap regionBitmap)
    {
        int x0 = (int)(regionBitmap.Width * LeftFraction);
        int span = Math.Max(1, (int)(regionBitmap.Width * RightFraction) - x0);
        int brightHeights = 0;
        foreach (var yf in TopRowFractions)
        {
            int cy = Math.Clamp((int)(regionBitmap.Height * yf), 0, regionBitmap.Height - 1);
            int bright = 0;
            for (int i = 0; i < Cols; i++)
            {
                var c = regionBitmap.GetPixel(Math.Clamp(x0 + (int)((i + 0.5) * span / Cols), 0, regionBitmap.Width - 1), cy);
                if ((c.R + c.G + c.B) / 3 > RowBrightness) bright++;
            }
            if (bright >= MinBrightCols) brightHeights++;
        }
        return brightHeights >= MinBrightHeights;
    }

    // Averages a grid of pixels across the right portion of the region at several heights.
    // ScanEngine applies its own hysteresis thresholds to the sampled brightness.
    public Color SampleAverage(Bitmap regionBitmap)
    {
        int x0 = (int)(regionBitmap.Width * LeftFraction);
        int x1 = (int)(regionBitmap.Width * RightFraction);
        int span = Math.Max(1, x1 - x0);

        // Pre-compute sample coordinates
        var samplePoints = new List<(int x, int y)>();
        foreach (var yf in RowFractions)
        {
            int cy = Math.Clamp((int)(regionBitmap.Height * yf), 0, regionBitmap.Height - 1);
            for (int i = 0; i < Cols; i++)
            {
                int cx = Math.Clamp(x0 + (int)((i + 0.5) * span / Cols), 0, regionBitmap.Width - 1);
                samplePoints.Add((cx, cy));
            }
        }

        long r = 0, g = 0, b = 0;
        int bpp = System.Drawing.Image.GetPixelFormatSize(regionBitmap.PixelFormat) / 8;
        var data = regionBitmap.LockBits(
            new Rectangle(0, 0, regionBitmap.Width, regionBitmap.Height),
            ImageLockMode.ReadOnly, regionBitmap.PixelFormat);
        try
        {
            int stride = data.Stride;
            var scan0 = data.Scan0;
            foreach (var (cx, cy) in samplePoints)
            {
                int offset = cy * stride + cx * bpp;
                // Format24bppRgb is BGR; Format32bppRgb/Argb is BGRA
                byte blue = Marshal.ReadByte(scan0, offset);
                byte green = Marshal.ReadByte(scan0, offset + 1);
                byte red = Marshal.ReadByte(scan0, offset + 2);
                r += red; g += green; b += blue;
            }
        }
        finally { regionBitmap.UnlockBits(data); }

        int count = samplePoints.Count;
        return Color.FromArgb((int)(r / count), (int)(g / count), (int)(b / count));
    }
}
