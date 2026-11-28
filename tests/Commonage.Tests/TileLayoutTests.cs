using Commonage.Web.Media;

namespace Commonage.Tests;

/// <summary>The arithmetic of zoom pictures and the strict reading of the addresses that ask for them. Needs no database.</summary>
public class TileLayoutTests
{
    [Theory]
    [InlineData(3000, 2250, 44)]
    [InlineData(1600, 1200, 17)]
    [InlineData(513, 513, 5)]
    public void A_photo_is_cut_into_the_tiles_of_every_power_of_two_level(int width, int height, int count)
    {
        var layout = new TileLayout(width, height);

        Assert.Equal(count, layout.TileCount);
        Assert.Equal(count, layout.Tiles().Count());
    }

    [Fact]
    public void Levels_are_rounded_up_and_the_last_level_fits_into_one_tile()
    {
        var layout = new TileLayout(3000, 2250);

        Assert.Equal([1, 2, 4, 8], layout.ScaleFactors);
        Assert.Equal((375, 282), layout.Level(8));
        Assert.Equal((1, 1), layout.Grid(8));
        Assert.Equal((6, 5), layout.Grid(1));
    }

    [Fact]
    public void Tiles_at_the_edge_are_cut_smaller_and_cover_the_photo_exactly()
    {
        var layout = new TileLayout(3000, 2250);

        var corner = layout.Box(1, 5, 4);

        Assert.Equal((2560, 2048, 440, 202), (corner.X, corner.Y, corner.Width, corner.Height));
        Assert.Equal((440, 202), (corner.PictureWidth, corner.PictureHeight));
        Assert.Equal(3000L * 2250, layout.Tiles().Where(t => t.Scale == 1).Sum(t => (long)t.Width * t.Height));
    }

    [Theory]
    [InlineData(512, 512, false)]
    [InlineData(512, 300, false)]
    [InlineData(513, 100, true)]
    public void A_photo_that_fits_into_one_tile_needs_none(int width, int height, bool needed) =>
        Assert.Equal(needed, TileLayout.NeedsTiles(width, height));

    [Theory]
    [InlineData("0,0,512,512", "512,512", true)]
    [InlineData("0,0,512,512", "512,", true)]
    [InlineData("2560,2048,440,202", "440,202", true)]
    [InlineData("0,0,1024,1024", "512,512", true)]
    // Not on the grid, wrong size for the region, or a size that was never cut.
    [InlineData("1,0,512,512", "512,512", false)]
    [InlineData("0,0,500,500", "500,500", false)]
    [InlineData("0,0,512,512", "256,256", false)]
    [InlineData("3000,0,512,512", "512,512", false)]
    // Numbers are written the one plain way.
    [InlineData("00,0,512,512", "512,512", false)]
    [InlineData("0,0,0512,512", "512,512", false)]
    [InlineData("0,0,512,512", "+512,512", false)]
    [InlineData("0,0,512,512", "512,0512", false)]
    [InlineData("0,0,512,512", "٥١٢,٥١٢", false)]
    [InlineData("0,0,512,512", "512,512 ", false)]
    [InlineData("0,0,512,512", "512,-1", false)]
    [InlineData("0,0,512,512", "512,512,1", false)]
    [InlineData("0,0,512,512", "", false)]
    [InlineData("0,0,512,512", "max", false)]
    public void Only_a_tile_that_was_cut_can_be_asked_for(string region, string size, bool found)
    {
        var layout = new TileLayout(3000, 2250);

        Assert.Equal(found, layout.Resolve(region, size, "0", "default.jpg") is not null);
    }

    [Theory]
    [InlineData("0,0,123456,512")]
    [InlineData("99999999999,0,512,512")]
    [InlineData("0,0,-512,512")]
    public void A_number_with_too_many_digits_or_a_sign_is_refused(string region) =>
        Assert.Null(new TileLayout(3000, 2250).Resolve(region, "512,512", "0", "default.jpg"));

    [Theory]
    [InlineData("90", "default.jpg")]
    [InlineData("!0", "default.jpg")]
    [InlineData("0", "color.jpg")]
    [InlineData("0", "default.png")]
    [InlineData("0", "default.JPG")]
    public void Rotation_other_quality_and_other_formats_are_not_offered(string rotation, string file) =>
        Assert.Null(new TileLayout(3000, 2250).Resolve("0,0,512,512", "512,512", rotation, file));

    [Fact]
    public void The_whole_picture_can_be_asked_for_at_the_sizes_there_are_files_for()
    {
        var layout = new TileLayout(3000, 2250, preview: (1600, 1200));

        Assert.Equal(TileRequestKind.Source, layout.Resolve("full", "max", "0", "default.jpg")?.Kind);
        Assert.Equal(TileRequestKind.Source, layout.Resolve("full", "3000,", "0", "default.jpg")?.Kind);
        Assert.Equal(TileRequestKind.Preview, layout.Resolve("full", "1600,1200", "0", "default.jpg")?.Kind);
        Assert.Equal(new TileRequest(TileRequestKind.Tile, 8), layout.Resolve("full", "375,", "0", "default.jpg"));
        Assert.Null(layout.Resolve("full", "1000,", "0", "default.jpg"));
    }
}
