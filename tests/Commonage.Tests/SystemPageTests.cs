using System.Net;
using Commonage.Web;
using Commonage.Web.Domain;
using Commonage.Web.Media;
using Commonage.Web.Operations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;

namespace Commonage.Tests;

/// <summary>The System page, in an archive of its own, so that only its own photos are counted and retried.</summary>
[Collection(nameof(AppCollection))]
public class SystemPageTests(CommonageAppFactory app)
{
    private static async Task<int> UploadAndWaitAsync(WebApplicationFactory<Program> archive, HttpClient admin, string fileName)
    {
        var item = await archive.CreateContributionAsync(ItemStatus.Submitted);
        await Browser.UploadAsync(admin, $"/Admin/Items/Edit/{item.Id}", "Upload", fileName, TestData.Photo);
        return await WaitUntilReadyAsync(archive, item.Id);
    }

    private static async Task<int> WaitUntilReadyAsync(WebApplicationFactory<Program> archive, int itemId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var file = await archive.WithDbAsync(db => db.MediaFiles.AsNoTracking().SingleAsync(f => f.ArchiveItemId == itemId));
            if (file.Status == ProcessingStatus.Ready)
                return file.Id;
            Assert.True(DateTime.UtcNow < deadline, $"The preview was not made in time: {file.Status} {file.ProcessingError}");
            await Task.Delay(100);
        }
    }

    private static Task FailAsync(WebApplicationFactory<Program> archive, int fileId) =>
        archive.WithDbAsync(db => db.MediaFiles.Where(f => f.Id == fileId).ExecuteUpdateAsync(s => s
            .SetProperty(f => f.Status, ProcessingStatus.Failed)
            .SetProperty(f => f.ProcessingError, "VipsJpeg: Premature end of input file")));

    [Fact]
    public async Task An_admin_sees_the_version_the_checks_the_disk_and_the_database()
    {
        await using var archive = await app.NewArchiveAsync();
        using var admin = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(admin);
        await UploadAndWaitAsync(archive, admin, "harbour.jpg");

        var page = await admin.GetStringAsync("/Admin/System");

        Assert.Contains($"Commonage {AppVersion.Current}", page);
        Assert.Contains("/health answers:", page);
        Assert.Contains("Media folder", page);
        Assert.Contains("in 1 file.", page);
        Assert.Contains("PostgreSQL", page);
        // The newest migration, whichever it is.
        Assert.Contains(await archive.WithDbAsync(db => Task.FromResult(db.Database.GetMigrations().Last())), page);
        Assert.True(page.Contains("The PostgreSQL extension unaccent") || page.Contains("A built-in folding"), "The page says how search ignores accents.");
        Assert.Contains("No previews have failed.", page);
        Assert.Matches(@"aria-current=""page""[^>]*>System</a>", page);
    }

    [Fact]
    public async Task A_failed_preview_is_listed_and_made_again()
    {
        await using var archive = await app.NewArchiveAsync();
        using var admin = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(admin);
        var fileId = await UploadAndWaitAsync(archive, admin, "torn-letter.jpg");
        var itemId = await archive.WithDbAsync(db => db.MediaFiles.Where(f => f.Id == fileId).Select(f => f.ArchiveItemId).SingleAsync());
        await FailAsync(archive, fileId);

        var listed = await admin.GetStringAsync("/Admin/System");
        var retried = await Browser.PostFormAsync(admin, $"/Admin/System?handler=Retry&id={fileId}", new(), "/Admin/System");
        await WaitUntilReadyAsync(archive, itemId);

        Assert.Contains("torn-letter.jpg", listed);
        Assert.Contains("Premature end of input file", listed);
        Assert.Contains("For one photo, no preview could be made.", listed);
        Assert.Contains("The preview is being made again.", await retried.Content.ReadAsStringAsync());
        Assert.Equal(1, await archive.WithDbAsync(db => db.AuditEntries.CountAsync(e => e.Action == AuditAction.PreviewRetried && e.ArchiveItemId == itemId)));
        Assert.Contains("No previews have failed.", await admin.GetStringAsync("/Admin/System"));
    }

    [Fact]
    public async Task All_failed_previews_can_be_tried_again_at_once()
    {
        await using var archive = await app.NewArchiveAsync();
        using var admin = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(admin);
        var first = await UploadAndWaitAsync(archive, admin, "one.jpg");
        var second = await UploadAndWaitAsync(archive, admin, "two.jpg");
        await FailAsync(archive, first);
        await FailAsync(archive, second);

        var retried = await Browser.PostFormAsync(admin, "/Admin/System?handler=Retry", new(), "/Admin/System");

        Assert.Contains("2 previews are being made again.", await retried.Content.ReadAsStringAsync());
        var statuses = await archive.WithDbAsync(db => db.MediaFiles.Select(f => f.Status).ToListAsync());
        Assert.DoesNotContain(ProcessingStatus.Failed, statuses);
    }

    [Fact]
    public async Task Retrying_a_preview_that_has_not_failed_finds_nothing()
    {
        await using var archive = await app.NewArchiveAsync();
        using var admin = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(admin);
        var fileId = await UploadAndWaitAsync(archive, admin, "fine.jpg");

        var response = await Browser.SendFormAsync(admin, $"/Admin/System?handler=Retry&id={fileId}", new(), "/Admin/System");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(ProcessingStatus.Ready, await archive.WithDbAsync(db => db.MediaFiles.Where(f => f.Id == fileId).Select(f => f.Status).SingleAsync()));
    }

    [Fact]
    public async Task A_stored_file_no_photo_owns_is_listed_and_goes_only_after_confirmation()
    {
        await using var archive = await app.NewArchiveAsync();
        using var admin = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(admin);
        var fileId = await UploadAndWaitAsync(archive, admin, "kept.jpg");
        var binnedId = await UploadAndWaitAsync(archive, admin, "binned.jpg");
        await archive.WithDbAsync(db => db.MediaFiles.Where(f => f.Id == binnedId).ExecuteUpdateAsync(s => s.SetProperty(f => f.DeletedAt, DateTime.UtcNow)));
        var owned = await archive.WithDbAsync(db => db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(f => f.Id == fileId || f.Id == binnedId).ToListAsync());
        Assert.DoesNotContain("Files no photo owns", await admin.GetStringAsync("/Admin/System"));
        var storage = archive.Services.GetRequiredService<IFileStorage>();
        var root = archive.Services.GetRequiredService<IConfiguration>()["Storage:RootPath"]!;
        var leftOver = $"originals/{Guid.NewGuid():N}";
        var recent = $"originals/{Guid.NewGuid():N}";
        foreach (var key in new[] { leftOver, recent })
            await storage.SaveAsync(key, new MemoryStream([1, 2, 3]));
        // Old enough to count, so only who owns them keeps the live and the binned photo's originals safe.
        foreach (var key in owned.Select(f => f.OriginalKey).Append(leftOver))
            File.SetLastWriteTimeUtc(Path.Combine(root, key), DateTime.UtcNow.AddDays(-8));
        archive.Services.GetRequiredService<IMemoryCache>().Remove("system:unclaimed-files");

        Assert.Contains("1 stored file belongs to no photo", await admin.GetStringAsync("/Admin/System"));

        var url = "/Admin/System?handler=DeleteUnclaimed";
        await Browser.PostFormAsync(admin, url, new() { ["confirm-question"] = "Delete?" }, "/Admin/System");
        Assert.True(storage.Exists(leftOver));

        await Browser.PostFormAsync(admin, url, new() { ["confirm-question"] = "Delete?", ["confirmed"] = "true" }, "/Admin/System");
        Assert.False(storage.Exists(leftOver));
        Assert.True(storage.Exists(recent), "A file from the last week may belong to an upload still being saved.");
        Assert.All(owned, f => Assert.True(storage.Exists(f.OriginalKey)));
    }

    [Fact]
    public async Task An_item_whose_stored_days_differ_from_its_date_text_is_listed_until_it_is_saved()
    {
        await using var archive = await app.NewArchiveAsync();
        using var admin = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(admin);
        var item = await archive.CreateContributionAsync(ItemStatus.Submitted);
        var binned = await archive.CreateContributionAsync(ItemStatus.Submitted);
        var matching = await archive.CreateContributionAsync(ItemStatus.Submitted);
        await archive.WithDbAsync(db => db.ArchiveItems.Where(i => i.Id == item.Id || i.Id == binned.Id).ExecuteUpdateAsync(s => s
            .SetProperty(i => i.DateText, "1953")
            .SetProperty(i => i.DateFrom, new DateOnly(1900, 1, 1))
            .SetProperty(i => i.DateTo, new DateOnly(1900, 12, 31))));
        await archive.WithDbAsync(db => db.ArchiveItems.Where(i => i.Id == matching.Id).ExecuteUpdateAsync(s => s
            .SetProperty(i => i.DateText, "1953")
            .SetProperty(i => i.DateFrom, new DateOnly(1953, 1, 1))
            .SetProperty(i => i.DateTo, new DateOnly(1953, 12, 31))));
        await archive.WithDbAsync(async db =>
        {
            (await db.ArchiveItems.SingleAsync(i => i.Id == binned.Id)).MoveToBin(DateTime.UtcNow);
            await db.SaveChangesAsync();
            return true;
        });

        var before = await admin.GetStringAsync("/Admin/System");
        Assert.Contains("1900-01-01 – 1900-12-31", before);
        Assert.Contains("1953-01-01 – 1953-12-31", before);
        Assert.Contains($"/Admin/Items/Edit/{item.Id}", before);
        Assert.DoesNotContain($"/Admin/Items/Edit/{binned.Id}\"", before);
        Assert.DoesNotContain($"/Admin/Items/Edit/{matching.Id}\"", before);

        await Browser.PostFormAsync(admin, $"/Admin/Items/Edit/{item.Id}", new()
        {
            ["Input.Title"] = item.Title,
            ["Input.CollectionId"] = item.CollectionId.ToString(),
            ["Input.Date"] = "1953",
            ["command"] = "save",
        });

        Assert.DoesNotContain("Dates to look at", await admin.GetStringAsync("/Admin/System"));
    }

    [Fact]
    public async Task A_stored_original_that_changed_is_found_by_the_check_and_cleared_when_it_is_restored()
    {
        await using var archive = await app.NewArchiveAsync();
        using var admin = archive.CreateClient();
        await Browser.LogInAsCuratorAsync(admin);
        var intactId = await UploadAndWaitAsync(archive, admin, "intact.jpg");
        var damagedId = await UploadAndWaitAsync(archive, admin, "damaged.jpg");
        var damaged = await archive.WithDbAsync(db => db.MediaFiles.AsNoTracking().SingleAsync(f => f.Id == damagedId));
        var path = Path.Combine(archive.Services.GetRequiredService<IConfiguration>()["Storage:RootPath"]!, damaged.OriginalKey);
        var original = await File.ReadAllBytesAsync(path);
        var rotted = (byte[])original.Clone();
        rotted[rotted.Length / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(path, rotted);

        async Task<int> CheckAsync()
        {
            using var scope = archive.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<OriginalsFixity>().CheckAsync(long.MaxValue, CancellationToken.None);
        }

        async Task<HealthStatus> OriginalsHealthAsync() =>
            (await archive.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(r => r.Name == ArchiveHealthChecks.Originals)).Status;

        Assert.Equal(2, await CheckAsync());
        var page = await admin.GetStringAsync("/Admin/System");
        Assert.Contains("One original is missing or no longer what was uploaded", page);
        Assert.Contains("damaged.jpg", page);
        Assert.DoesNotContain("intact.jpg", page);
        Assert.Equal(HealthStatus.Degraded, await OriginalsHealthAsync());
        Assert.False(await archive.WithDbAsync(db => db.MediaFiles.Where(f => f.Id == intactId).Select(f => f.ChecksumFailed).SingleAsync()));

        // Put the good file back; a failed file is looked at again after a day.
        await File.WriteAllBytesAsync(path, original);
        Assert.Equal(0, await CheckAsync());
        await archive.WithDbAsync(db => db.MediaFiles.ExecuteUpdateAsync(s => s.SetProperty(f => f.ChecksumCheckedAt, DateTime.UtcNow.AddDays(-2))));
        Assert.Equal(1, await CheckAsync());
        Assert.Equal(HealthStatus.Healthy, await OriginalsHealthAsync());
        Assert.Contains("No original has been found missing or damaged.", await admin.GetStringAsync("/Admin/System"));

        // A file that is gone is flagged too.
        File.Delete(path);
        await archive.WithDbAsync(db => db.MediaFiles.ExecuteUpdateAsync(s => s.SetProperty(f => f.ChecksumCheckedAt, DateTime.UtcNow.AddDays(-40))));
        await CheckAsync();
        Assert.Equal(HealthStatus.Degraded, await OriginalsHealthAsync());
        Assert.False(await archive.WithDbAsync(db => db.MediaFiles.Where(f => f.Id == intactId).Select(f => f.ChecksumFailed).SingleAsync()));
    }
}
