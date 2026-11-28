using Commonage.Web.Media;

namespace Commonage.Tests;

/// <summary>Removing a folder of zoom pictures is the one place the app deletes more than a single file, so it is strict.</summary>
public class TileStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "commonage-tile-storage-tests", Guid.NewGuid().ToString("N"));
    private const string Photo = "0123456789abcdef0123456789abcdef";

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private async Task<LocalFileStorage> StorageWithTilesAsync()
    {
        var storage = new LocalFileStorage(_root);
        await storage.SaveAsync($"tiles/{Photo}/1/1-0-0.jpg", new MemoryStream([1]));
        await storage.SaveAsync($"tiles/{Photo}/2/1-0-0.jpg", new MemoryStream([2]));
        await storage.SaveAsync("originals/abc", new MemoryStream([3]));
        return storage;
    }

    [Fact]
    public async Task One_generation_or_all_of_a_photos_zoom_pictures_can_be_removed_and_nothing_else()
    {
        var storage = await StorageWithTilesAsync();

        storage.DeleteFolder($"tiles/{Photo}/1/");
        Assert.False(storage.Exists($"tiles/{Photo}/1/1-0-0.jpg"));
        Assert.True(storage.Exists($"tiles/{Photo}/2/1-0-0.jpg"));

        storage.DeleteFolder($"tiles/{Photo}/");
        Assert.False(storage.Exists($"tiles/{Photo}/2/1-0-0.jpg"));
        Assert.Empty(storage.ListTileFolders());
        Assert.True(storage.Exists("originals/abc"));
    }

    [Fact]
    public async Task A_folder_that_does_not_exist_is_nothing_to_remove()
    {
        var storage = await StorageWithTilesAsync();

        storage.DeleteFolder("tiles/ffffffffffffffffffffffffffffffff/");

        Assert.True(storage.Exists($"tiles/{Photo}/1/1-0-0.jpg"));
    }

    [Theory]
    [InlineData("tiles")]
    [InlineData("tiles/")]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("originals/")]
    [InlineData("originals/abc")]
    [InlineData("tiles/../originals/")]
    [InlineData("tiles/0123456789abcdef0123456789abcdef/../../originals")]
    [InlineData("tiles/0123456789ABCDEF0123456789ABCDEF/")]
    [InlineData("tiles/0123456789abcdef0123456789abcde/")]
    [InlineData("tiles/0123456789abcdef0123456789abcdef/x/")]
    [InlineData("tiles/0123456789abcdef0123456789abcdef/1/1-0-0.jpg")]
    [InlineData("tiles/0123456789abcdef0123456789abcdef/1/\n")]
    [InlineData("tiles/0123456789abcdef0123456789abcdef\n")]
    [InlineData("tiles\\0123456789abcdef0123456789abcdef")]
    public async Task Anything_but_the_shape_of_a_zoom_picture_folder_is_refused(string prefix)
    {
        var storage = await StorageWithTilesAsync();

        Assert.Throws<ArgumentException>(() => storage.DeleteFolder(prefix));

        Assert.True(storage.Exists($"tiles/{Photo}/1/1-0-0.jpg"));
        Assert.True(storage.Exists("originals/abc"));
    }

    [Fact]
    public async Task A_link_in_the_way_is_not_followed()
    {
        var storage = await StorageWithTilesAsync();
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        var other = "fedcba9876543210fedcba9876543210";
        try
        {
            Directory.CreateSymbolicLink(Path.Combine(_root, "tiles", other), outside);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // Windows lets only some accounts make links. Where it does not, there is nothing to follow either.
            return;
        }

        Assert.Throws<ArgumentException>(() => storage.DeleteFolder($"tiles/{other}/"));

        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }
}
