using System.Drawing.Imaging;

namespace IPhoneLive;

/// <summary>Measures how far the content moved between two screenshots of a scrolling list,
/// from the pictures alone (no OCR). Each row is reduced to a grey profile; the vertical shift
/// with the smallest difference over textured rows wins. Fixed bars at the top and bottom
/// (navigation, tab bar) are left out by only comparing a middle band.</summary>
internal static class ScrollMatch
{
    private const int Cols = 48;

    public sealed record Result(int Shift, double Error, double ErrorAtZero, int OverlapRows, int BandRows, int TexturedRows)
    {
        /// <summary>Nothing moved (end of the list, or the scroll did not take).</summary>
        public bool NoMovement => ErrorAtZero < 2.0;
        /// <summary>The pages share content at the found shift.</summary>
        public bool Overlaps => !NoMovement && Error < 8.0 && OverlapRows >= 40 && TexturedRows >= 12;
        public double OverlapRatio => BandRows == 0 ? 0 : (double)OverlapRows / BandRows;
    }

    public static unsafe float[,] Profiles(Bitmap bmp)
    {
        int h = bmp.Height, w = bmp.Width;
        var p = new float[h, Cols];
        var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            for (int y = 0; y < h; y++)
            {
                byte* row = (byte*)d.Scan0 + (long)y * d.Stride;
                for (int c = 0; c < Cols; c++)
                {
                    // average a few pixels per column cell to tolerate video noise
                    int x0 = c * w / Cols, x1 = Math.Max(x0 + 1, (c + 1) * w / Cols), n = 0, s = 0;
                    for (int x = x0; x < x1; x += 2) { byte* px = row + x * 4; s += px[0] + 2 * px[1] + px[2]; n += 4; }
                    p[y, c] = (float)s / n;
                }
            }
        }
        finally
        {
            bmp.UnlockBits(d);
        }
        return p;
    }

    /// <summary>Scrolling DOWN moves content UP: row r of <paramref name="next"/> shows what row
    /// r + shift of <paramref name="prev"/> showed. For scrolling up, pass the pages swapped.</summary>
    public static Result Compare(float[,] prev, float[,] next, double bandTop = 0.12, double bandBottom = 0.90)
    {
        int h = Math.Min(prev.GetLength(0), next.GetLength(0));
        int top = (int)(h * bandTop), bottom = (int)(h * bandBottom), band = bottom - top;
        if (band < 50) return new Result(0, double.MaxValue, double.MaxValue, 0, band, 0);

        // textured rows of `next` (flat rows match any shift and carry no evidence)
        var textured = new bool[h];
        for (int y = top; y < bottom; y++)
        {
            float mean = 0, var = 0;
            for (int c = 0; c < Cols; c++) mean += next[y, c];
            mean /= Cols;
            for (int c = 0; c < Cols; c++) { float dlt = next[y, c] - mean; var += dlt * dlt; }
            textured[y] = var / Cols > 60;  // std > ~8 grey levels
        }

        double Err(int s, out int rows, out int tex)
        {
            rows = band - s; tex = 0;
            double sum = 0;
            for (int y = top; y < bottom - s; y++)
            {
                if (!textured[y]) continue;
                tex++;
                double e = 0;
                for (int c = 0; c < Cols; c++) e += Math.Abs(next[y, c] - prev[y + s, c]);
                sum += e / Cols;
            }
            return tex == 0 ? double.MaxValue : sum / tex;
        }

        double zero = Err(0, out _, out _);
        int best = 0, bestRows = band, bestTex = 0;
        double bestErr = double.MaxValue;
        for (int s = 1; s <= band - 40; s++)
        {
            double e = Err(s, out int rows, out int tex);
            if (tex < 12) continue;
            if (e < bestErr) { bestErr = e; best = s; bestRows = rows; bestTex = tex; }
        }
        return new Result(best, bestErr, zero, bestRows, band, bestTex);
    }
}
