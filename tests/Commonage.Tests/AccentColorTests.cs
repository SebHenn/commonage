using Commonage.Web.Operations;

namespace Commonage.Tests;

public class AccentColorTests
{
    [Theory]
    [InlineData("#1a5f7a")]
    [InlineData("#7a1a5f")]
    [InlineData("#000000")]
    public void A_dark_accent_gets_a_lighter_shade_that_reads_on_the_dark_page(string accent)
    {
        Assert.True(AccentColor.TryParse(accent, out var color));
        Assert.True(AccentColor.TryParse("#161a1f", out var page)); // the page behind text in dark mode
        Assert.Contains("prefers-color-scheme: dark", AccentColor.Stylesheet(accent));

        var light = AccentColor.ReadableOnDark(color);

        double Lum((int R, int G, int B) c)
        {
            static double Ch(int v) { var s = v / 255.0; return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4); }
            return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
        }
        Assert.True((Lum(light) + 0.05) / (Lum(page) + 0.05) >= AccentColor.MinimumContrast);
    }
}
