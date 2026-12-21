using Commonage.Web.Media;

namespace Commonage.Tests;

public class IncompletePhotoTests
{
    [Fact]
    public void A_photo_that_ends_early_is_noticed_and_a_whole_one_is_not()
    {
        var whole = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "photo-with-gps.jpg"));

        Assert.False(MediaProcessor.IsCutShort(new MemoryStream(whole)));
        Assert.True(MediaProcessor.IsCutShort(new MemoryStream(whole[..(whole.Length * 2 / 3)])));
    }
}
