using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Commonage.Web.Data;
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
/// The zoom pictures and manifests other archives' viewers read (IIIF, docs/plan-m31-iiif.md): nothing that <c>/media</c> does not
/// show, contributors' photos not offered to others, and one "not found" for everything else.
/// </summary>
[Collection(nameof(AppCollection))]
public class IiifTests(CommonageAppFactory app) : IDisposable
{
    private static readonly DateTimeOffset Now = new(2031, 5, 10, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2031, 5, 10);
    private const string Missing = "/iiif/3/items/999999/manifest";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "commonage-iiif", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <param name="processor">Without it nothing runs in the background, so a test decides which tiles there are.</param>
    private async Task<WebApplicationFactory<Program>> ArchiveAsync(bool processor = false, bool large = false, Action<ArchiveSettings>? settings = null)
    {
        var archive = await app.NewArchiveAsync(b => b
            .UseSetting("Storage:RootPath", _root)
            .ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(new FixedClock());
                if (!processor)
                    services.Remove(services.Single(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(MediaProcessor)));
            }));
        await SettingsAsync(archive, s =>
        {
            s.OfferIiif = true;
            s.LargePhotos = large;
            settings?.Invoke(s);
        });
        return archive;
    }

    private static async Task SettingsAsync(WebApplicationFactory<Program> archive, Action<ArchiveSettings> change)
    {
        await archive.WithDbAsync(async db =>
        {
            var settings = await db.ArchiveSettings.FirstOrDefaultAsync();
            if (settings is null)
                db.ArchiveSettings.Add(settings = new ArchiveSettings());
            change(settings);
            return await db.SaveChangesAsync();
        });
        archive.Services.GetRequiredService<ArchiveProfile>().Forget();
    }

    private static byte[] Jpeg(int width, int height)
    {
        using var image = Image.Black(width, height, bands: 3).Copy(interpretation: Enums.Interpretation.Srgb);
        return image.JpegsaveBuffer();
    }

    private static ArchiveItem Item(Action<ArchiveItem>? change = null)
    {
        var item = new ArchiveItem
        {
            Title = TestData.Unique("Mill"),
            CreatedAt = Now.UtcDateTime,
            UpdatedAt = Now.UtcDateTime,
            Status = ItemStatus.Published,
            PublishedAt = Now.UtcDateTime,
            Collection = new Collection { Title = TestData.Unique("Photos"), CreatedAt = Now.UtcDateTime },
        };
        change?.Invoke(item);
        return item;
    }

    private static Contribution Contributor(bool sharing) =>
        new() { ContributorName = "Erika Muster", ConsentText = "I agree", Rights = RightsStatement.PermissionFromRightsHolder, ConsentCoversSharing = sharing };

    /// <summary>A photo with its files on disk, and by default with tiles as the cutting step leaves them.</summary>
    private async Task<MediaFile> PhotoAsync(
        WebApplicationFactory<Program> archive, ArchiveItem item, bool large = false, bool cut = true, Action<MediaFile>? change = null)
    {
        var storage = archive.Services.GetRequiredService<IFileStorage>();
        var file = new MediaFile
        {
            ArchiveItem = item, OriginalFileName = "mill.jpg", ContentType = "image/jpeg", Sha256 = new string('0', 64), StorageId = Guid.NewGuid(),
            UploadedAt = Now.UtcDateTime, Status = ProcessingStatus.Ready, DerivativeVersion = MediaFile.CurrentDerivativeVersion,
            PreviewWidth = 1600, PreviewHeight = 1200, HasLarge = large,
        };
        await storage.SaveAsync(file.OriginalKey, new MemoryStream(Jpeg(2400, 1800)));
        await storage.SaveAsync(file.PreviewKey, new MemoryStream(Jpeg(1600, 1200)));
        await storage.SaveAsync(file.ThumbnailKey, new MemoryStream(Jpeg(400, 300)));
        if (large)
            await storage.SaveAsync(file.LargeKey, new MemoryStream(Jpeg(2400, 1800)));
        if (cut)
        {
            await using var source = storage.OpenRead(large ? file.LargeKey : file.PreviewKey);
            var layout = await TileCutter.CutAsync(source, storage, file.TileFolder(1), large ? (1600, 1200) : null, default);
            (file.TileGeneration, file.TilesPresent, file.TileSource, file.TileWidth, file.TileHeight, file.TileSourceVersion, file.TilesStamp) =
                (1, true, large ? TileSource.Large : TileSource.Preview, layout.Width, layout.Height, MediaFile.CurrentTileSourceVersion, Guid.NewGuid());
        }
        change?.Invoke(file);
        await archive.WithDbAsync(async db =>
        {
            // The item may have been saved with an earlier photo.
            if (item.Id != 0)
                db.Attach(item);
            db.MediaFiles.Add(file);
            return await db.SaveChangesAsync();
        });
        return file;
    }

    private static string Service(MediaFile file, int generation = 1) => $"/iiif/3/images/{file.Id}-{generation}";

    private static string Manifest(MediaFile file) => $"/iiif/3/items/{file.ArchiveItemId}/manifest";

    /// <summary>The info, one tile of each level of a 1600 × 1200 photo, and the whole picture.</summary>
    private static string[] Pictures(MediaFile file) =>
    [
        $"{Service(file)}/info.json", $"{Service(file)}/0,0,512,512/512,512/0/default.jpg", $"{Service(file)}/1024,1024,576,176/288,88/0/default.jpg",
        $"{Service(file)}/0,0,1600,1200/400,300/0/default.jpg", $"{Service(file)}/full/max/0/default.jpg",
    ];

    private static string? Cors(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Access-Control-Allow-Origin", out var values) ? string.Join(',', values) : null;

    /// <summary>Everything that could tell one "not found" from another, without what differs between any two requests.</summary>
    private static async Task<string> FingerprintAsync(HttpResponseMessage response)
    {
        var headers = response.Headers.Concat(response.Content.Headers)
            .Where(h => h.Key != "Date")
            .OrderBy(h => h.Key, StringComparer.Ordinal)
            .Select(h => h.Key == "Set-Cookie" ? "Set-Cookie: " + string.Join(',', h.Value.Select(v => v.Split('=')[0])) : $"{h.Key}: {string.Join(',', h.Value)}");
        var body = Regex.Replace(await response.Content.ReadAsStringAsync(), "value=\"[^\"]{40,}\"", "value=\"\"");
        return $"{(int)response.StatusCode}\n{string.Join('\n', headers)}\n{body}";
    }

    private static async Task<string> NotFoundAsync(WebApplicationFactory<Program> archive)
    {
        using var visitor = archive.CreateClient();
        var missing = await visitor.GetAsync(Missing);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("noindex", Assert.Single(missing.Headers.GetValues("X-Robots-Tag")));
        Assert.Null(Cors(missing));
        using var first = archive.CreateClient();
        return await FingerprintAsync(await first.GetAsync(Missing));
    }

    private static async Task AssertNotFoundAsync(WebApplicationFactory<Program> archive, string expected, string what, params string[] addresses)
    {
        foreach (var address in addresses)
        {
            // A client of its own each time: a visitor who has the form cookie already is not sent it again.
            using var visitor = archive.CreateClient();
            var actual = await FingerprintAsync(await visitor.GetAsync(address));
            Assert.True(expected == actual, $"{what}: {address}\n{actual}");
        }
    }

    [Fact]
    public async Task Only_what_visitors_may_see_is_served_and_everything_else_is_the_same_not_found()
    {
        await using var archive = await ArchiveAsync();
        var hidden = new Dictionary<string, MediaFile>();
        async Task HideAsync(string what, Action<ArchiveItem>? item = null, Action<MediaFile>? file = null) =>
            hidden[what] = await PhotoAsync(archive, Item(item), change: file);

        var curated = await PhotoAsync(archive, Item());
        var fromToday = await PhotoAsync(archive, Item(i => i.PublicFrom = Today));
        await HideAsync("draft", i => i.Status = ItemStatus.Draft);
        await HideAsync("submitted", i => i.Status = ItemStatus.Submitted);
        await HideAsync("rejected", i => i.Status = ItemStatus.Rejected);
        await HideAsync("withdrawn", i => i.Status = ItemStatus.Withdrawn);
        await HideAsync("embargoed", i => i.PublicFrom = Today.AddDays(1));
        await HideAsync("item in the bin", i => i.MoveToBin(Now.UtcDateTime));
        await HideAsync("record only", i => i.MediaLevel = MediaLevel.RecordOnly);
        await HideAsync("photo in the bin", file: f => f.DeletedAt = Now.UtcDateTime);
        await HideAsync("failed", file: f => f.Status = ProcessingStatus.Failed);
        await HideAsync("pending", file: f => f.Status = ProcessingStatus.Pending);
        await HideAsync("being turned", file: f => f.Rotation = 90);
        await HideAsync("turned since the cut", file: f => (f.Rotation, f.RenderedRotation) = (90, 90));
        await HideAsync("cut from an older preview", file: f => f.TileSourceVersion = 0);
        await HideAsync("no tiles", file: f => f.TilesPresent = false);
        await HideAsync("recording", file: f => f.ContentType = "audio/mpeg");
        await HideAsync("document", file: f => f.ContentType = MediaFile.PdfContentType);
        var notFound = await NotFoundAsync(archive);
        using var visitor = archive.CreateClient();

        foreach (var file in new[] { curated, fromToday })
            foreach (var address in Pictures(file).Append(Manifest(file)))
            {
                var response = await visitor.GetAsync(address);
                Assert.True(response.StatusCode == HttpStatusCode.OK, address);
                Assert.Equal("*", Cors(response));
                Assert.Equal("public, max-age=600", response.Headers.CacheControl?.ToString());
                Assert.Equal("noindex", Assert.Single(response.Headers.GetValues("X-Robots-Tag")));
                Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
                Assert.StartsWith("default-src 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
                Assert.False(response.Headers.Contains("Set-Cookie"), address);
            }

        foreach (var (what, file) in hidden)
            await AssertNotFoundAsync(archive, notFound, what, [.. Pictures(file), Service(file), Manifest(file)]);

        var service = Service(curated);
        await AssertNotFoundAsync(archive, notFound, "not an address",
            "/iiif/3/images/999999-1/info.json", "/iiif/3/images/999999-1", Service(curated, 0) + "/info.json", Service(curated, 2) + "/full/max/0/default.jpg",
            "/iiif/3/images/x-1/info.json", "/iiif/3/items/abc/manifest", "/iiif/3/items/99999999999/manifest", "/iiif/nothing", $"{service}/info.xml",
            $"{service}/0,0,511,512/511,512/0/default.jpg", $"{service}/0,0,512,512/256,256/0/default.jpg", $"{service}/00,0,512,512/512,512/0/default.jpg",
            $"{service}/pct:0,0,50,50/512,/0/default.jpg", $"{service}/full/800,600/0/default.jpg", $"{service}/full/max/90/default.jpg",
            $"{service}/full/max/0/gray.jpg", $"{service}/full/max/0/default.png", $"{service}/full/%5Emax/0/default.jpg");

        // Switched off, everything that was there is gone at once.
        await SettingsAsync(archive, s => s.OfferIiif = false);
        await AssertNotFoundAsync(archive, notFound, "switched off", [.. Pictures(curated), service, Manifest(curated)]);
    }

    [Fact]
    public async Task The_item_page_offers_zoom_to_photos_with_tiles_and_the_manifest_only_for_items_curators_made()
    {
        await using var archive = await ArchiveAsync();
        var curated = await PhotoAsync(archive, Item());
        var sentIn = await PhotoAsync(archive, Item(i => i.Contribution = Contributor(sharing: true)));
        var recordOnly = await PhotoAsync(archive, Item(i => i.MediaLevel = MediaLevel.RecordOnly));
        var untiled = await PhotoAsync(archive, Item(), cut: false);
        using var visitor = archive.CreateClient();

        async Task<string> PageAsync(MediaFile file) => await visitor.GetStringAsync($"/items/{file.ArchiveItemId}");
        string Zoom(MediaFile file) => $"data-zoom=\"{Service(file)}/info.json\"";

        var curatedPage = await PageAsync(curated);
        Assert.Contains(Zoom(curated), curatedPage);
        Assert.Contains($"/iiif/3/items/{curated.ArchiveItemId}/manifest", curatedPage);

        // What a contributor sent in zooms here, and is not offered to other viewers.
        var sentInPage = await PageAsync(sentIn);
        Assert.Contains(Zoom(sentIn), sentInPage);
        Assert.DoesNotContain("/manifest", sentInPage);

        Assert.DoesNotContain("data-zoom", await PageAsync(recordOnly));
        Assert.DoesNotContain("data-zoom", await PageAsync(untiled));
        Assert.DoesNotContain("/manifest", await PageAsync(untiled));

        await SettingsAsync(archive, s => s.OfferIiif = false);
        var off = await PageAsync(curated);
        Assert.DoesNotContain("data-zoom", off);
        Assert.DoesNotContain("/manifest", off);
    }

    [Fact]
    public async Task Photos_sent_in_by_visitors_zoom_on_this_site_but_are_not_offered_to_others()
    {
        await using var archive = await ArchiveAsync();
        var websiteOnly = await PhotoAsync(archive, Item(i => i.Contribution = Contributor(sharing: false)));
        var shareable = await PhotoAsync(archive, Item(i => i.Contribution = Contributor(sharing: true)));
        var curated = await PhotoAsync(archive, Item());
        var notFound = await NotFoundAsync(archive);
        using var visitor = archive.CreateClient();

        foreach (var file in new[] { websiteOnly, shareable })
        {
            await AssertNotFoundAsync(archive, notFound, "a contributor's manifest", Manifest(file));
            foreach (var address in Pictures(file))
            {
                var response = await visitor.GetAsync(address);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Null(Cors(response));
                using var again = new HttpRequestMessage(HttpMethod.Get, address);
                again.Headers.IfNoneMatch.Add(response.Headers.ETag!);
                var unchanged = await visitor.SendAsync(again);
                Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
                Assert.Null(Cors(unchanged));
            }
        }

        // "Not changed" has to carry the header too, or a viewer elsewhere cannot use what it has kept.
        foreach (var address in Pictures(curated))
        {
            var response = await visitor.GetAsync(address);
            using var again = new HttpRequestMessage(HttpMethod.Get, address);
            again.Headers.IfNoneMatch.Add(response.Headers.ETag!);
            var unchanged = await visitor.SendAsync(again);
            Assert.Equal(HttpStatusCode.NotModified, unchanged.StatusCode);
            Assert.Equal("*", Cors(unchanged));
        }

        // The tag changes with a new cut: after a database restore the same generation can come round again with another picture.
        var info = $"{Service(curated)}/info.json";
        var tag = (await visitor.GetAsync(info)).Headers.ETag!;
        await archive.WithDbAsync(db => db.MediaFiles.Where(f => f.Id == curated.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(f => f.TilesStamp, Guid.NewGuid())));
        Assert.NotEqual(tag, (await visitor.GetAsync(info)).Headers.ETag);

        // No preflight is granted: whatever answers it says nothing about CORS, so a browser does not send the request.
        using var preflight = new HttpRequestMessage(HttpMethod.Options, $"{Service(curated)}/info.json");
        preflight.Headers.Add("Origin", "https://elsewhere.example");
        preflight.Headers.Add("Access-Control-Request-Method", "GET");
        var refused = await visitor.SendAsync(preflight);
        Assert.DoesNotContain(refused.Headers, h => h.Key.StartsWith("Access-Control", StringComparison.OrdinalIgnoreCase));

        Assert.Contains("Disallow: /iiif\n", await visitor.GetStringAsync("/robots.txt"));

        // The bare service leads to its description, wherever a relative address would have led.
        using var still = archive.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        foreach (var address in new[] { Service(curated), Service(curated) + "/" })
        {
            var redirect = await still.GetAsync(address);
            Assert.Equal(HttpStatusCode.SeeOther, redirect.StatusCode);
            Assert.Equal($"{Service(curated)}/info.json", new Uri(new Uri(still.BaseAddress!, address), redirect.Headers.Location!).AbsolutePath);
            Assert.False(redirect.Headers.Location!.IsAbsoluteUri);
        }
    }

    [Fact]
    public async Task A_contributors_photo_stays_one_after_moving_to_another_archive()
    {
        await using var from = await app.NewArchiveAsync();
        using var source = await ExportImportTests.CuratorAsync(from);
        var sent = await from.CreateContributionAsync(ItemStatus.Published);
        await Browser.UploadAsync(source, $"/Admin/Items/Edit/{sent.Id}", "Upload", "mill.jpg", Jpeg(1600, 1200));
        await from.WithDbAsync(db => db.Contributions.ExecuteUpdateAsync(set => set.SetProperty(c => c.ConsentCoversSharing, true)));
        var export = await ExportAsync(source);

        await using var into = await ArchiveAsync(processor: true);
        using var curator = await ExportImportTests.CuratorAsync(into);
        await ExportImportTests.ImportAsync(curator, await ExportImportTests.DryRunAsync(curator, export));
        var file = await into.WithDbAsync(async db =>
        {
            var item = await db.ArchiveItems.Include(i => i.Contribution).SingleAsync();
            item.Publish(Now.UtcDateTime);
            await db.SaveChangesAsync();
            return await db.MediaFiles.SingleAsync();
        });
        into.Services.GetRequiredService<MediaProcessingQueue>().LookThroughOlderFilesAgain();
        await UntilAsync(into, file, f => f.Status == ProcessingStatus.Ready && f.TilesPresent);

        var notFound = await NotFoundAsync(into);
        await AssertNotFoundAsync(into, notFound, "an imported contribution's manifest", $"/iiif/3/items/{file.ArchiveItemId}/manifest");
        using var visitor = into.CreateClient();
        var tile = await visitor.GetAsync($"{Service(file)}/0,0,512,512/512,512/0/default.jpg");
        Assert.Equal(HttpStatusCode.OK, tile.StatusCode);
        Assert.Null(Cors(tile));

        // And it says so again when it moves on.
        using var again = new ZipArchive(new MemoryStream(await ExportAsync(curator)), ZipArchiveMode.Read);
        using var json = await JsonDocument.ParseAsync(again.GetEntry("archive.json")!.Open());
        var contribution = json.RootElement.GetProperty("items")[0].GetProperty("contribution");
        Assert.True(contribution.GetProperty("consentCoversSharing").GetBoolean());

        static async Task<byte[]> ExportAsync(HttpClient client) =>
            await (await Browser.PostFormAsync(client, "/Admin/Export", new() { ["IncludePersonalData"] = "true" })).Content.ReadAsByteArrayAsync();
    }

    [Fact]
    public async Task Zoom_shows_nothing_larger_than_the_media_address_does_and_follows_large_photos_at_once()
    {
        await using var archive = await ArchiveAsync(processor: true, large: true);
        var file = await PhotoAsync(archive, Item(), large: true, cut: false);
        archive.Services.GetRequiredService<MediaProcessingQueue>().LookThroughOlderFilesAgain();
        await UntilAsync(archive, file, f => f.TilesPresent);
        using var visitor = archive.CreateClient();

        async Task<(int, int)> SizeAsync(string address)
        {
            using var image = Image.NewFromBuffer(await visitor.GetByteArrayAsync(address));
            return (image.Width, image.Height);
        }

        using var info = JsonDocument.Parse(await visitor.GetStringAsync($"{Service(file)}/info.json"));
        var largest = await SizeAsync($"/media/{file.Id}/large");
        Assert.Equal(largest, (info.RootElement.GetProperty("width").GetInt32(), info.RootElement.GetProperty("height").GetInt32()));
        Assert.Equal([(300, 225), (1600, 1200), (2400, 1800)],
            info.RootElement.GetProperty("sizes").EnumerateArray().Select(s => (s.GetProperty("width").GetInt32(), s.GetProperty("height").GetInt32())));
        Assert.EndsWith(Service(file), info.RootElement.GetProperty("id").GetString());

        // What a viewer asks for: edge tiles at their own size, also by width only, and each listed size whole.
        Assert.Equal((352, 264), await SizeAsync($"{Service(file)}/2048,1536,352,264/352,264/0/default.jpg"));
        Assert.Equal((88, 450), await SizeAsync($"{Service(file)}/2048,0,352,1800/88,/0/default.jpg"));
        Assert.Equal((300, 225), await SizeAsync($"{Service(file)}/full/300,225/0/default.jpg"));
        Assert.Equal((1600, 1200), await SizeAsync($"{Service(file)}/full/1600,1200/0/default.jpg"));
        Assert.Equal((2400, 1800), await SizeAsync($"{Service(file)}/full/max/0/default.jpg"));

        var notFound = await NotFoundAsync(archive);
        await SettingsAsync(archive, s => s.LargePhotos = false);
        await AssertNotFoundAsync(archive, notFound, "large photos off", $"{Service(file)}/info.json",
            $"{Service(file)}/full/max/0/default.jpg", $"{Service(file)}/2048,1536,352,264/352,264/0/default.jpg");

        archive.Services.GetRequiredService<MediaProcessingQueue>().LookThroughOlderFilesAgain();
        await UntilAsync(archive, file, f => f.TileGeneration == 2);
        using var smaller = JsonDocument.Parse(await visitor.GetStringAsync($"{Service(file, 2)}/info.json"));
        Assert.Equal((1600, 1200), (smaller.RootElement.GetProperty("width").GetInt32(), smaller.RootElement.GetProperty("height").GetInt32()));
    }

    [Fact]
    public async Task A_turned_photo_has_new_addresses_and_the_old_ones_are_gone()
    {
        await using var archive = await ArchiveAsync(processor: true);
        var file = await PhotoAsync(archive, Item(), cut: false);
        archive.Services.GetRequiredService<MediaProcessingQueue>().LookThroughOlderFilesAgain();
        await UntilAsync(archive, file, f => f.TilesPresent);
        using var curator = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(curator);
        var tag = (await curator.GetAsync($"{Service(file)}/info.json")).Headers.ETag;

        var page = $"/Admin/Items/Edit/{file.ArchiveItemId}";
        await Browser.PostFormAsync(curator, $"{page}?handler=TurnPhoto&mediaFileId={file.Id}", new(), page);
        await UntilAsync(archive, file, f => f.TileGeneration == 2 && f.TilesPresent);

        var notFound = await NotFoundAsync(archive);
        await AssertNotFoundAsync(archive, notFound, "before the turn", $"{Service(file)}/info.json", $"{Service(file)}/full/max/0/default.jpg");
        using var visitor = archive.CreateClient();
        var turned = await visitor.GetAsync($"{Service(file, 2)}/info.json");
        Assert.NotEqual(tag, turned.Headers.ETag);
        using var info = JsonDocument.Parse(await turned.Content.ReadAsStringAsync());
        Assert.Equal(1200, info.RootElement.GetProperty("width").GetInt32());
    }

    private static async Task UntilAsync(WebApplicationFactory<Program> archive, MediaFile file, Func<MediaFile, bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (!done(await archive.WithDbAsync(db => db.MediaFiles.AsNoTracking().SingleAsync(f => f.Id == file.Id))))
        {
            Assert.True(DateTime.UtcNow < deadline, "The zoom pictures were not made in time.");
            await Task.Delay(150);
        }
    }

    [Fact]
    public async Task Moving_a_photo_reorders_the_manifest_without_new_tiles_and_the_bin_hides_it_until_restored()
    {
        await using var archive = await ArchiveAsync();
        var item = Item();
        var first = await PhotoAsync(archive, item);
        var second = await PhotoAsync(archive, item, change: f => f.Position = 1);
        var notFound = await NotFoundAsync(archive);
        using var curator = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(curator);
        async Task<List<string>> PaintedAsync()
        {
            using var manifest = JsonDocument.Parse(await curator.GetStringAsync(Manifest(first)));
            return manifest.RootElement.GetProperty("items").EnumerateArray()
                .Select(c => new Uri(c.GetProperty("items")[0].GetProperty("items")[0].GetProperty("body").GetProperty("id").GetString()!).AbsolutePath)
                .ToList();
        }
        Assert.Equal([$"{Service(first)}/full/max/0/default.jpg", $"{Service(second)}/full/max/0/default.jpg"], await PaintedAsync());

        var page = $"/Admin/Items/Edit/{item.Id}";
        await Browser.PostFormAsync(curator, $"{page}?handler=MovePhoto&mediaFileId={second.Id}&direction=first", new(), page);

        Assert.Equal([$"{Service(second)}/full/max/0/default.jpg", $"{Service(first)}/full/max/0/default.jpg"], await PaintedAsync());
        var saved = await archive.WithDbAsync(db => db.ArchiveItems.AsNoTracking().SingleAsync(i => i.Id == item.Id));
        Assert.Equal(Now.UtcDateTime, saved.UpdatedAt);

        Task BinAsync(DateTime? at) => archive.WithDbAsync(db =>
            db.ArchiveItems.IgnoreQueryFilters().Where(i => i.Id == item.Id).ExecuteUpdateAsync(set => set.SetProperty(i => i.DeletedAt, at)));
        await BinAsync(Now.UtcDateTime);
        await AssertNotFoundAsync(archive, notFound, "in the bin", [.. Pictures(first), Manifest(first)]);
        await BinAsync(null);
        foreach (var address in Pictures(first))
            Assert.Equal(HttpStatusCode.OK, (await curator.GetAsync(address)).StatusCode);
    }

    [Fact]
    public async Task The_manifest_says_what_the_page_says_in_every_language_and_nothing_that_is_private()
    {
        await using var archive = await ArchiveAsync(settings: s => (s.DefaultRightsUri, s.ContentLanguage) = (RightsOptions.CcBySa, "pl"));
        await archive.WithDbAsync(async db =>
        {
            db.ArchiveTexts.Add(new ArchiveText { Language = "de", Kind = ArchiveTextKind.Name, Text = "Dorfarchiv" });
            return await db.SaveChangesAsync();
        });
        archive.Services.GetRequiredService<ArchiveProfile>().Forget();
        var item = Item(i =>
        {
            (i.Title, i.Description, i.Credit, i.RightsUri) = ("Młyn przy rzece", "Zdjęcie młyna", "Zbiory Kowalskich", RightsOptions.CcBy);
            (i.RightsHolder, i.ReferenceNumber, i.OriginalLocation, i.ReceivedFrom, i.ReceivedOn, i.InternalNotes) =
                ("SecretHolder", "SecretReference", "SecretAttic", "SecretGiver", "SecretDay", "SecretNotes");
            i.SetTags([new Tag { Name = "Wieś", NormalizedName = "wies", Kind = TagKind.Place }]);
        });
        var photo = await PhotoAsync(archive, item, change: f => (f.AltText, f.Caption, f.OriginalFileName) = ("Drewniany młyn", "Od północy", "SecretName.jpg"));
        var unnamed = await PhotoAsync(archive, item, change: f => f.Position = 1);
        var plain = await PhotoAsync(archive, Item(i => i.Description = "Tylko domyślne prawa"));
        await archive.WithDbAsync(async db =>
        {
            foreach (var (name, disclosure) in new[] { ("Zmarła Osoba", PersonDisclosure.Deceased), ("Żyjąca Osoba", PersonDisclosure.MayBeShown) })
            {
                var person = db.AddHiddenPerson(name, Now.UtcDateTime);
                person.SetDisclosure(disclosure, Now.UtcDateTime);
                db.ItemPeople.Add(new ItemPerson { ArchiveItemId = item.Id, Person = person, CreatedAt = Now.UtcDateTime });
            }
            return await db.SaveChangesAsync();
        });
        using var visitor = archive.CreateClient();
        visitor.DefaultRequestHeaders.AcceptLanguage.ParseAdd("de");

        var response = await visitor.GetAsync(Manifest(photo));
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal("application/ld+json; profile=\"http://iiif.io/api/presentation/3/context.json\"",
            response.Content.Headers.ContentType?.ToString());
        Assert.Null(response.Headers.ETag);
        Assert.Null(response.Content.Headers.LastModified);
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        static string One(JsonElement map, string language) => map.GetProperty(language)[0].GetString()!;
        Assert.Equal("http://iiif.io/api/presentation/3/context.json", root.GetProperty("@context").GetString());
        Assert.EndsWith(Manifest(photo), root.GetProperty("id").GetString());
        Assert.Equal("Manifest", root.GetProperty("type").GetString());
        Assert.Equal("Młyn przy rzece", One(root.GetProperty("label"), "pl"));
        Assert.Equal("Zdjęcie młyna", One(root.GetProperty("summary"), "pl"));
        Assert.Equal("http://creativecommons.org/licenses/by/4.0/", root.GetProperty("rights").GetString());
        Assert.Equal("Zbiory Kowalskich", One(root.GetProperty("requiredStatement").GetProperty("value"), "pl"));
        Assert.Equal("Dorfarchiv", One(root.GetProperty("provider")[0].GetProperty("label"), "de"));

        var rows = root.GetProperty("metadata").EnumerateArray()
            .ToDictionary(m => One(m.GetProperty("label"), "de"), m => m.GetProperty("value"));
        Assert.Equal("Wieś", One(rows["Schlagwörter"], "pl"));
        Assert.Equal(["Zmarła Osoba"], rows["Personen"].GetProperty("pl").EnumerateArray().Select(n => n.GetString()));
        Assert.Contains("(CC BY)", One(rows["Darf ich das weiterverwenden?"], "en"));

        var canvases = root.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, canvases.Count);
        Assert.Equal("Od północy", One(canvases[0].GetProperty("label"), "pl"));
        Assert.Equal("Drewniany młyn", One(canvases[0].GetProperty("summary"), "pl"));
        Assert.Equal("Photo 2 of 2", One(canvases[1].GetProperty("label"), "en"));
        Assert.Equal("Foto 2 von 2", One(canvases[1].GetProperty("label"), "de"));
        Assert.Equal((1600, 1200), (canvases[0].GetProperty("width").GetInt32(), canvases[0].GetProperty("height").GetInt32()));
        var painting = canvases[1].GetProperty("items")[0].GetProperty("items")[0];
        Assert.Equal("painting", painting.GetProperty("motivation").GetString());
        Assert.Equal(canvases[1].GetProperty("id").GetString(), painting.GetProperty("target").GetString());
        var service = painting.GetProperty("body").GetProperty("service")[0];
        Assert.Equal(("ImageService3", "level0"), (service.GetProperty("type").GetString(), service.GetProperty("profile").GetString()));
        Assert.EndsWith(Service(unnamed), service.GetProperty("id").GetString());

        var storageIds = new[] { photo.StorageId.ToString("N"), unnamed.StorageId.ToString("N") };
        foreach (var private_ in new[] { "Secret", "Żyjąca", "navDate", new string('0', 64), RightsOptions.CcBySa }.Concat(storageIds))
            Assert.DoesNotContain(private_, body, StringComparison.OrdinalIgnoreCase);

        // The archive's default is what applies, but not something claimed for this item in a form machines act on.
        using var other = JsonDocument.Parse(await visitor.GetStringAsync(Manifest(plain)));
        Assert.False(other.RootElement.TryGetProperty("rights", out _));
        Assert.Equal("Source", One(other.RootElement.GetProperty("requiredStatement").GetProperty("label"), "en"));
        Assert.Equal("Dorfarchiv", One(other.RootElement.GetProperty("requiredStatement").GetProperty("value"), "de"));
    }
}
