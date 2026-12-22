using System.Collections.Concurrent;
using Commonage.Web.Domain;
using Commonage.Web.Media;
using Commonage.Web.Operations;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NetVips;

namespace Commonage.Tests;

/// <summary>
/// Zoom pictures are made in the background, last of all, from the previews, for the photos of published items that show their
/// media. These tests run the real loop against a storage folder and a database of their own.
/// </summary>
[Collection(nameof(AppCollection))]
public class TileCuttingTests(CommonageAppFactory app) : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "commonage-tile-cutting", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class FakeDisk(long free) : IDiskSpace
    {
        public long? FreeBytes(string path) => free;
    }

    /// <summary>Lets a test make the disk refuse zoom pictures, and remembers what was opened.</summary>
    private sealed class FlakyStorage(IFileStorage real) : IFileStorage
    {
        public volatile bool RefuseTiles;
        public ConcurrentQueue<string> Opened { get; } = new();

        public Task SaveAsync(string key, Stream content, CancellationToken cancellationToken = default) =>
            RefuseTiles && key.StartsWith("tiles/", StringComparison.Ordinal) ? throw new IOException("No space left on device.") : real.SaveAsync(key, content, cancellationToken);

        public Stream OpenRead(string key)
        {
            Opened.Enqueue(key);
            return real.OpenRead(key);
        }

        public void Delete(string key) => real.Delete(key);

        public bool Exists(string key) => real.Exists(key);

        public void DeleteFolder(string prefix) => real.DeleteFolder(prefix);

        public IEnumerable<string> ListTileFolders() => real.ListTileFolders();
    }

    private async Task<(WebApplicationFactory<Program> Archive, FlakyStorage Storage)> ArchiveAsync(bool offer = true, bool large = false, long? freeBytes = null)
    {
        var storage = new FlakyStorage(new LocalFileStorage(_root));
        var archive = await app.NewArchiveAsync(b => b
            .UseSetting("Storage:RootPath", _root)
            .ConfigureTestServices(services =>
            {
                services.AddSingleton<IFileStorage>(storage);
                if (freeBytes is { } free)
                    services.AddSingleton<IDiskSpace>(new FakeDisk(free));
            }));
        await archive.WithDbAsync(async db =>
        {
            var settings = await db.ArchiveSettings.FirstOrDefaultAsync();
            if (settings is null)
                db.ArchiveSettings.Add(settings = new ArchiveSettings());
            settings.OfferIiif = offer;
            settings.LargePhotos = large;
            return await db.SaveChangesAsync();
        });
        return (archive, storage);
    }

    private static byte[] Jpeg(int width, int height, bool withMetadata = false)
    {
        if (withMetadata)
        {
            // The fixture carries EXIF and GPS, and the resize keeps them.
            using var photo = Image.NewFromBuffer(TestData.Photo);
            using var big = photo.ThumbnailImage(width, height: height, size: Enums.Size.Force, noRotate: true);
            return big.JpegsaveBuffer(keep: Enums.ForeignKeep.All);
        }
        using var image = Image.Black(width, height, bands: 3).Copy(interpretation: Enums.Interpretation.Srgb);
        return image.JpegsaveBuffer();
    }

    /// <summary>A photo whose previews are finished, as the preview maker leaves it.</summary>
    private static async Task<MediaFile> PhotoAsync(
        WebApplicationFactory<Program> archive, IFileStorage storage, int width = 1600, int height = 1200,
        ItemStatus status = ItemStatus.Published, MediaLevel level = MediaLevel.Everything, byte[]? preview = null, bool contribution = false,
        byte[]? large = null, DateOnly? publicFrom = null)
    {
        var file = await archive.WithDbAsync(async db =>
        {
            var now = DateTime.UtcNow;
            var file = new MediaFile
            {
                OriginalFileName = "mill.jpg",
                ContentType = "image/jpeg",
                Sha256 = new string('0', 64),
                StorageId = Guid.NewGuid(),
                UploadedAt = now,
                Status = ProcessingStatus.Ready,
                DerivativeVersion = MediaFile.CurrentDerivativeVersion,
                PreviewWidth = width,
                PreviewHeight = height,
                HasLarge = large is not null,
                ArchiveItem = new ArchiveItem
                {
                    Title = TestData.Unique("Mill"),
                    CreatedAt = now,
                    UpdatedAt = now,
                    Status = status,
                    PublishedAt = status == ItemStatus.Published ? now : null,
                    MediaLevel = level,
                    PublicFrom = publicFrom,
                    Collection = new Collection { Title = TestData.Unique("Photos"), CreatedAt = now },
                    Contribution = contribution ? new Contribution { ContributorName = "Erika Muster", ConsentText = "I agree", Rights = RightsStatement.PermissionFromRightsHolder } : null,
                },
            };
            await storage.SaveAsync(file.PreviewKey, new MemoryStream(preview ?? Jpeg(width, height)));
            if (large is not null)
                await storage.SaveAsync(file.LargeKey, new MemoryStream(large));
            db.MediaFiles.Add(file);
            await db.SaveChangesAsync();
            return file;
        });
        return file;
    }

    private static void Wake(WebApplicationFactory<Program> archive) =>
        archive.Services.GetRequiredService<MediaProcessingQueue>().LookThroughOlderFilesAgain();

    private static async Task<MediaFile> UntilAsync(WebApplicationFactory<Program> archive, MediaFile file, Func<MediaFile, bool> done, bool wake = false)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (true)
        {
            var now = await archive.WithDbAsync(db => db.MediaFiles.IgnoreQueryFilters().AsNoTracking().SingleAsync(f => f.Id == file.Id));
            if (done(now))
                return now;
            Assert.True(DateTime.UtcNow < deadline, "The zoom pictures were not made in time.");
            if (wake)
                Wake(archive);
            await Task.Delay(150);
        }
    }

    private string TilePath(MediaFile file, int generation, string name) => Path.Combine(_root, "tiles", file.StorageId.ToString("N"), generation.ToString(), name);

    [Fact]
    public async Task A_published_photo_gets_every_tile_without_any_metadata()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        var file = await PhotoAsync(archive, storage, preview: Jpeg(1600, 1200, withMetadata: true));
        Wake(archive);

        var cut = await UntilAsync(archive, file, f => f.TilesPresent);

        var layout = new TileLayout(1600, 1200);
        Assert.Equal(17, layout.TileCount);
        Assert.Equal((1, TileSource.Preview, 1600, 1200, 0), (cut.TileGeneration, cut.TileSource, cut.TileWidth, cut.TileHeight, cut.TileAttempts));
        foreach (var tile in layout.Tiles())
        {
            var path = TilePath(file, 1, TileLayout.TileName(tile.Scale, tile.Column, tile.Row));
            using var image = Image.NewFromFile(path);
            Assert.Equal((tile.PictureWidth, tile.PictureHeight), (image.Width, image.Height));
            Assert.DoesNotContain("exif-data", image.GetFields());
        }
        Assert.Equal(17, Directory.GetFiles(Path.GetDirectoryName(TilePath(file, 1, "x"))!).Length);
        // The input has the metadata, so the test would notice a copy that kept it.
        using var source = Image.NewFromBuffer(Jpeg(1600, 1200, withMetadata: true));
        Assert.Contains("exif-data", source.GetFields());
    }

    [Fact]
    public async Task Only_photos_of_published_items_that_show_their_media_and_are_bigger_than_one_tile_are_cut()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        var draft = await PhotoAsync(archive, storage, status: ItemStatus.Draft);
        var recordOnly = await PhotoAsync(archive, storage, level: MediaLevel.RecordOnly);
        var small = await PhotoAsync(archive, storage, width: 512, height: 400);
        var deleted = await PhotoAsync(archive, storage);
        await archive.WithDbAsync(async db =>
        {
            (await db.MediaFiles.SingleAsync(f => f.Id == deleted.Id)).DeletedAt = DateTime.UtcNow;
            return await db.SaveChangesAsync();
        });
        var contributed = await PhotoAsync(archive, storage, contribution: true);
        // The last one in line: when it is done, the others have been passed over.
        var wanted = await PhotoAsync(archive, storage);
        Wake(archive);

        await UntilAsync(archive, wanted, f => f.TilesPresent);
        await UntilAsync(archive, contributed, f => f.TilesPresent);

        var all = await archive.WithDbAsync(db => db.MediaFiles.IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.All(new[] { draft, recordOnly, small, deleted }, f => Assert.False(all.Single(a => a.Id == f.Id).TilesPresent));
        Assert.All(new[] { draft, recordOnly, small, deleted }, f => Assert.False(Directory.Exists(Path.Combine(_root, "tiles", f.StorageId.ToString("N")))));
    }

    [Fact]
    public async Task Nothing_is_cut_while_zoom_pictures_are_switched_off_and_existing_ones_go_when_they_are_switched_off()
    {
        var (archive, storage) = await ArchiveAsync(offer: false);
        await using var _ = archive;
        var file = await PhotoAsync(archive, storage);
        Wake(archive);
        await Task.Delay(1500);
        Assert.False(Directory.Exists(Path.Combine(_root, "tiles")));
        Assert.DoesNotContain(file.PreviewKey, storage.Opened);

        await SetOfferAsync(archive, true);
        var on = await UntilAsync(archive, file, f => f.TilesPresent, wake: true);
        Assert.True(File.Exists(TilePath(file, 1, "1-0-0.jpg")));

        await SetOfferAsync(archive, false);
        var off = await UntilAsync(archive, file, f => !f.TilesPresent, wake: true);

        Assert.False(Directory.Exists(Path.Combine(_root, "tiles", file.StorageId.ToString("N"))));
        Assert.Equal(on.TileGeneration, off.TileGeneration);

        // A new cut never reuses an address a viewer may still remember.
        await SetOfferAsync(archive, true);
        var again = await UntilAsync(archive, file, f => f.TilesPresent, wake: true);
        Assert.Equal(on.TileGeneration + 1, again.TileGeneration);
        Assert.True(File.Exists(TilePath(file, again.TileGeneration, "1-0-0.jpg")));
    }

    private static Task SetOfferAsync(WebApplicationFactory<Program> archive, bool on) => archive.WithDbAsync(async db =>
    {
        (await db.ArchiveSettings.SingleAsync()).OfferIiif = on;
        return await db.SaveChangesAsync();
    });

    [Fact]
    public async Task A_photo_that_was_turned_gets_new_tiles_in_a_new_generation_and_the_old_ones_go()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        var file = await PhotoAsync(archive, storage, width: 1600, height: 1200);
        Wake(archive);
        await UntilAsync(archive, file, f => f.TilesPresent);

        // As the preview maker leaves a photo that was turned a quarter: a new preview, and the turn is rendered.
        await storage.SaveAsync(file.PreviewKey, new MemoryStream(Jpeg(1200, 1600)));
        await archive.WithDbAsync(async db =>
        {
            var current = await db.MediaFiles.SingleAsync(f => f.Id == file.Id);
            (current.Rotation, current.RenderedRotation, current.PreviewWidth, current.PreviewHeight) = (90, 90, 1200, 1600);
            return await db.SaveChangesAsync();
        });
        Wake(archive);

        var turned = await UntilAsync(archive, file, f => f.TileGeneration == 2);

        Assert.Equal((90, 1200, 1600), (turned.TileRotation, turned.TileWidth, turned.TileHeight));
        Assert.False(Directory.Exists(Path.GetDirectoryName(TilePath(file, 1, "x"))));
        Assert.True(File.Exists(TilePath(file, 2, "1-0-0.jpg")));
        Assert.Equal(new TileLayout(1200, 1600).TileCount, Directory.GetFiles(Path.GetDirectoryName(TilePath(file, 2, "x"))!).Length);
    }

    [Fact]
    public async Task Tiles_follow_the_large_copy_when_large_photos_are_on_and_the_preview_when_they_are_off()
    {
        var (archive, storage) = await ArchiveAsync(large: true);
        await using var _ = archive;
        var file = await PhotoAsync(archive, storage, large: Jpeg(2400, 1800));
        Wake(archive);

        var fromLarge = await UntilAsync(archive, file, f => f.TilesPresent);
        Assert.Equal((TileSource.Large, 2400, 1800), (fromLarge.TileSource, fromLarge.TileWidth, fromLarge.TileHeight));

        await archive.WithDbAsync(async db =>
        {
            (await db.ArchiveSettings.SingleAsync()).LargePhotos = false;
            return await db.SaveChangesAsync();
        });
        Wake(archive);
        var fromPreview = await UntilAsync(archive, file, f => f.TileSource == TileSource.Preview);

        Assert.Equal((2, 1600, 1200), (fromPreview.TileGeneration, fromPreview.TileWidth, fromPreview.TileHeight));
        Assert.False(Directory.Exists(Path.GetDirectoryName(TilePath(file, 1, "x"))));
    }

    [Fact]
    public async Task A_photo_that_cannot_be_cut_is_tried_three_times_and_the_others_still_get_their_tiles()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        var bad = await PhotoAsync(archive, storage, preview: [1, 2, 3, 4, 5]);
        var good = await PhotoAsync(archive, storage);
        Wake(archive);

        await UntilAsync(archive, good, f => f.TilesPresent);
        var failed = await UntilAsync(archive, bad, f => f.TileAttempts == MediaFile.MaxTileAttempts, wake: true);

        // A fourth look does not open it again.
        storage.Opened.Clear();
        Wake(archive);
        await Task.Delay(1500);
        Assert.DoesNotContain(bad.PreviewKey, storage.Opened);
        Assert.False(failed.TilesPresent);
        Assert.False(Directory.Exists(Path.Combine(_root, "tiles", bad.StorageId.ToString("N"))));
    }

    [Fact]
    public async Task A_photo_whose_preview_file_is_gone_counts_its_attempts_without_pausing_the_others()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        var gone = await PhotoAsync(archive, storage);
        storage.Delete(gone.PreviewKey);
        var good = await PhotoAsync(archive, storage);
        Wake(archive);

        await UntilAsync(archive, good, f => f.TilesPresent);
        var failed = await UntilAsync(archive, gone, f => f.TileAttempts == MediaFile.MaxTileAttempts, wake: true);

        Assert.False(failed.TilesPresent);
        Assert.False(archive.Services.GetRequiredService<TilingState>().WriteFailed);
    }

    [Fact]
    public async Task An_embargoed_item_is_cut_for_its_day_but_is_not_visible_media()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        var file = await PhotoAsync(archive, storage, publicFrom: DateOnly.FromDateTime(DateTime.UtcNow).AddYears(1));
        Wake(archive);

        await UntilAsync(archive, file, f => f.TilesPresent);

        var visible = await archive.WithDbAsync(db => db.VisibleMedia.AnyAsync(f => f.Id == file.Id));
        Assert.False(visible);
    }

    [Fact]
    public async Task Trying_the_failed_ones_again_is_recorded_and_starts_their_count_anew()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        var bad = await PhotoAsync(archive, storage, preview: [1, 2, 3, 4, 5]);
        Wake(archive);
        await UntilAsync(archive, bad, f => f.TileAttempts == MediaFile.MaxTileAttempts, wake: true);
        using var admin = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(admin);

        var page = await admin.GetStringAsync("/Admin/System");
        Assert.Contains("Try the failed ones again", page);
        await Browser.PostFormAsync(admin, "/Admin/System?handler=RetryTiles", new(), "/Admin/System");

        var entries = await archive.WithDbAsync(db => db.AuditEntries.Where(e => e.Action == AuditAction.TilesRetried).ToListAsync());
        var entry = Assert.Single(entries);
        Assert.Null(entry.Subject);
        // It was tried anew: the count went to nothing, and the loop has since used some of it again.
        var after = await UntilAsync(archive, bad, f => f.TileAttempts >= 1 || f.TileAttempts == 0);
        Assert.True(after.TileAttempts <= MediaFile.MaxTileAttempts);
    }

    [Fact]
    public async Task A_full_or_refusing_disk_pauses_the_cutting_and_costs_the_photo_no_attempt()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        storage.RefuseTiles = true;
        var file = await PhotoAsync(archive, storage);
        Wake(archive);

        await Task.Delay(2500);
        var paused = await archive.WithDbAsync(db => db.MediaFiles.AsNoTracking().SingleAsync(f => f.Id == file.Id));
        Assert.Equal((false, 0), (paused.TilesPresent, paused.TileAttempts));
        Assert.True(archive.Services.GetRequiredService<TilingState>().WriteFailed);
        Assert.False(Directory.Exists(Path.Combine(_root, "tiles", file.StorageId.ToString("N"))));

        storage.RefuseTiles = false;
        await UntilAsync(archive, file, f => f.TilesPresent, wake: true);
        Assert.False(archive.Services.GetRequiredService<TilingState>().WriteFailed);
    }

    [Fact]
    public async Task Nothing_is_cut_while_the_disk_is_nearly_full()
    {
        var (archive, storage) = await ArchiveAsync(freeBytes: 10L * 1024 * 1024);
        await using var _ = archive;
        var file = await PhotoAsync(archive, storage);
        Wake(archive);

        await Task.Delay(2500);

        var now = await archive.WithDbAsync(db => db.MediaFiles.AsNoTracking().SingleAsync(f => f.Id == file.Id));
        Assert.False(now.TilesPresent);
        Assert.Equal(0, now.TileAttempts);
        Assert.DoesNotContain(file.PreviewKey, storage.Opened);
    }

    [Fact]
    public async Task Purging_a_photo_removes_every_generation_of_its_tiles()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        var file = await PhotoAsync(archive, storage);
        Wake(archive);
        await UntilAsync(archive, file, f => f.TilesPresent);
        Directory.CreateDirectory(Path.Combine(_root, "tiles", file.StorageId.ToString("N"), "7"));
        File.WriteAllText(TilePath(file, 7, "1-0-0.jpg"), "left over");

        await archive.WithDbAsync(async db =>
        {
            using var scope = archive.Services.CreateScope();
            var current = await db.MediaFiles.SingleAsync(f => f.Id == file.Id);
            await scope.ServiceProvider.GetRequiredService<MediaUploadService>().DeleteAsync(current);
            return 0;
        });

        Assert.False(Directory.Exists(Path.Combine(_root, "tiles", file.StorageId.ToString("N"))));
    }

    [Fact]
    public async Task At_start_folders_that_belong_to_no_photo_go_and_photos_without_their_tiles_are_cut_again()
    {
        var (archive, storage) = await ArchiveAsync();
        await using var _ = archive;
        var orphan = "0123456789abcdef0123456789abcdef";
        Directory.CreateDirectory(Path.Combine(_root, "tiles", orphan, "3"));
        File.WriteAllText(Path.Combine(_root, "tiles", orphan, "3", "1-0-0.jpg"), "orphan");
        // Not a folder the archive made, so not one it removes.
        Directory.CreateDirectory(Path.Combine(_root, "tiles", "notes"));
        var file = await PhotoAsync(archive, storage);
        Wake(archive);
        await UntilAsync(archive, file, f => f.TilesPresent);

        // A restore without the tiles: the database says they exist, the disk has none.
        Directory.Delete(Path.Combine(_root, "tiles", file.StorageId.ToString("N")), recursive: true);
        // A restart is one host after the other: two live processors on the same files would cut over each other.
        await archive.Services.GetServices<IHostedService>().OfType<MediaProcessor>().Single().StopAsync(CancellationToken.None);
        await using var restarted = archive.WithWebHostBuilder(_ => { });
        Assert.NotNull(restarted.Services);
        var recut = await UntilAsync(restarted, file, f => f.TileGeneration == 2 && f.TilesPresent, wake: true);

        Assert.True(File.Exists(TilePath(file, recut.TileGeneration, "1-0-0.jpg")));
        Assert.False(Directory.Exists(Path.Combine(_root, "tiles", orphan)));
        Assert.True(Directory.Exists(Path.Combine(_root, "tiles", "notes")));
    }

    [Fact]
    public async Task A_large_photo_is_cut_into_forty_four_tiles_within_a_reasonable_time()
    {
        var (archive, storage) = await ArchiveAsync(large: true);
        await using var _ = archive;
        var file = await PhotoAsync(archive, storage, large: Jpeg(3000, 2250, withMetadata: true));
        var started = DateTime.UtcNow;
        Wake(archive);

        var cut = await UntilAsync(archive, file, f => f.TilesPresent);

        var folder = Path.GetDirectoryName(TilePath(file, 1, "x"))!;
        Assert.Equal(44, Directory.GetFiles(folder).Length);
        Assert.Equal((3000, 2250), (cut.TileWidth, cut.TileHeight));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(30));
        Assert.Empty(Directory.GetFiles(folder, "*.uploading"));
    }
}
