using System.Globalization;
using Commonage.Web.Audit;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Media;
using Commonage.Web.Operations;
using Commonage.Web.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Localization;

namespace Commonage.Web.Pages.Admin;

/// <summary>An item whose stored days differ from what its date text means now: the stored range, and the one the text gives.</summary>
public record DateDrift(int ItemId, string Title, string Text, DateOnly? StoredFrom, DateOnly? StoredTo, DateOnly? NewFrom, DateOnly? NewTo);

/// <summary>An original that the slow check found missing or different from what was uploaded.</summary>
public record DamagedOriginal(int ItemId, string ItemTitle, string FileName, bool InBin);

public record FailedPreview(int Id, int ItemId, string ItemTitle, string FileName, string? Error, DateTime UploadedAt);

/// <summary>
/// What whoever looks after the archive needs to see in one place: the version, the checks behind /health, disk use and
/// how fast it grows, previews that could not be made, and the database.
/// </summary>
public class SystemModel(
    CommonageDbContext db,
    ArchiveHealth health,
    HealthCheckService healthChecks,
    MediaProcessingQueue previews,
    IFileStorage storage,
    TilingState tiling,
    LoginKeyStatus loginKeys,
    AuditLog audit,
    IMemoryCache cache,
    TimeProvider clock,
    IStringLocalizer<SharedResource> localizer) : PageModel
{
    public const int MaxFailedShown = 200;
    public const int MaxDriftShown = 100;
    public const int MaxDamagedShown = 100;

    /// <summary>How far back the pace of growth is measured, at most.</summary>
    public const int GrowthDays = 90;

    public string Version => AppVersion.Current;

    public IReadOnlyList<(string Name, HealthStatus Status)> Checks { get; private set; } = [];
    public HealthStatus Overall { get; private set; }

    public long? FreeBytes { get; private set; }
    public long StorageBytes { get; private set; }
    public long OriginalsBytes { get; private set; }
    public int OriginalsCount { get; private set; }
    public long AddedLast30DaysBytes { get; private set; }
    public int AddedLast30DaysCount { get; private set; }

    /// <summary>The days the pace was measured over, and how many months the free space lasts at that pace. Null without growth.</summary>
    public (int Days, double Months)? FreeSpaceLasts { get; private set; }

    public long DatabaseBytes { get; private set; }
    public string? PostgresVersion { get; private set; }
    public string? LastMigration { get; private set; }
    public DateTime? LastMigrationAt { get; private set; }
    public int PendingMigrations { get; private set; }
    public bool UsesUnaccent { get; private set; }

    public DateTime? LastBackupAt { get; private set; }
    public bool BackupIsOverdue { get; private set; }
    public DateTime? RestoreTestedAt { get; private set; }
    public bool LoginKeyEncrypted => loginKeys.Encrypted;

    /// <summary>How many originals were read and compared in the last 30 days, the oldest check among all, and those found wrong.</summary>
    public int OriginalsChecked { get; private set; }
    public IReadOnlyList<DamagedOriginal> Damaged { get; private set; } = [];
    public int DamagedCount { get; private set; }

    public IReadOnlyList<DateDrift> Drifted { get; private set; } = [];
    public int DriftedCount { get; private set; }

    public IReadOnlyList<FailedPreview> Failed { get; private set; } = [];
    public int FailedCount { get; private set; }
    public int WaitingCount { get; private set; }

    /// <summary>Files on the disk that no photo owns, and how much room they take. Originals among them are never removed by the app on its own.</summary>
    public int UnclaimedCount { get; private set; }
    public int UnclaimedOriginals { get; private set; }
    public long UnclaimedBytes { get; private set; }

    private const string UnclaimedCacheKey = "system:unclaimed-files";

    /// <summary>Zoom pictures: shown only while they are switched on or some exist.</summary>
    public bool ShowTiles { get; private set; }
    public int TilesWanted { get; private set; }
    public int TilesReady { get; private set; }
    public int TilesFailed { get; private set; }
    public long TileBytes { get; private set; }
    public bool TilesWaitForSpace { get; private set; }
    public bool TilesWriteFailed { get; private set; }

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        var report = await healthChecks.CheckHealthAsync(cancellationToken);
        Overall = report.Status;
        Checks = report.Entries.Select(e => (e.Key, e.Value.Status)).ToList();

        var now = clock.GetUtcNow().UtcDateTime;
        FreeBytes = health.FreeBytes;
        // Reading every file of a large archive takes a moment, so the answer is kept for a quarter of an hour.
        StorageBytes = await cache.GetOrCreateAsync("system:storage-bytes", entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
            return Task.Run(health.MeasureStorageBytes, cancellationToken);
        });

        // Files in the bin are still on the disk, so they count.
        var files = db.MediaFiles.IgnoreQueryFilters().AsNoTracking();
        OriginalsBytes = await files.SumAsync(f => f.SizeBytes, cancellationToken);
        OriginalsCount = await files.CountAsync(cancellationToken);
        var monthAgo = now.AddDays(-30);
        AddedLast30DaysBytes = await files.Where(f => f.UploadedAt >= monthAgo).SumAsync(f => f.SizeBytes, cancellationToken);
        AddedLast30DaysCount = await files.Where(f => f.UploadedAt >= monthAgo).CountAsync(cancellationToken);
        FreeSpaceLasts = await EstimateAsync(files, now, cancellationToken);

        var database = db.Database;
        DatabaseBytes = await database.SqlQuery<long>($"""SELECT pg_database_size(current_database()) AS "Value" """).SingleAsync(cancellationToken);
        PostgresVersion = await database.SqlQuery<string>($"""SELECT current_setting('server_version') AS "Value" """).SingleAsync(cancellationToken);
        LastMigration = (await database.GetAppliedMigrationsAsync(cancellationToken)).LastOrDefault();
        LastMigrationAt = LastMigration is { Length: > 14 } id
            && DateTime.TryParseExact(id[..14], "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at : null;
        PendingMigrations = (await database.GetPendingMigrationsAsync(cancellationToken)).Count();
        UsesUnaccent = await AccentFolding.UsesUnaccentAsync(db, cancellationToken);

        LastBackupAt = health.LastBackupAt;
        BackupIsOverdue = health.BackupIsOverdue;
        RestoreTestedAt = (await db.ArchiveSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken))?.RestoreTestedAt;

        var failed = db.MediaFiles.AsNoTracking().Where(f => f.Status == ProcessingStatus.Failed);
        FailedCount = await failed.CountAsync(cancellationToken);
        Failed = await failed
            .OrderByDescending(f => f.UploadedAt)
            .Take(MaxFailedShown)
            .Select(f => new FailedPreview(f.Id, f.ArchiveItemId, f.ArchiveItem.Title, f.OriginalFileName, f.ProcessingError, f.UploadedAt))
            .ToListAsync(cancellationToken);
        WaitingCount = await db.MediaFiles.AsNoTracking().CountAsync(f => f.Status == ProcessingStatus.Pending, cancellationToken);

        // Walking every folder takes a moment on a large archive, so the answer is kept for a quarter of an hour.
        var unclaimed = await cache.GetOrCreateAsync(UnclaimedCacheKey, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
            return UnclaimedFiles.FindAsync(db, storage, now, cancellationToken);
        }) ?? [];
        UnclaimedCount = unclaimed.Count;
        UnclaimedOriginals = unclaimed.Count(f => f.IsOriginal);
        UnclaimedBytes = unclaimed.Sum(f => f.Bytes);

        var recheckFrom = now - OriginalsFixity.Recheck;
        OriginalsChecked = await files.CountAsync(f => f.ChecksumCheckedAt >= recheckFrom, cancellationToken);
        var damaged = files.Where(f => f.ChecksumFailed);
        DamagedCount = await damaged.CountAsync(cancellationToken);
        Damaged = await damaged.OrderBy(f => f.Id).Take(MaxDamagedShown)
            .Select(f => new DamagedOriginal(f.ArchiveItemId, f.ArchiveItem.Title, f.OriginalFileName, f.ArchiveItem.DeletedAt != null)).ToListAsync(cancellationToken);

        // Saving an item reads its date text again, so opening and saving it settles the difference.
        // Only the date columns are read for the scan, and the titles only for the ones shown. Binned items are left out by the query filter.
        var dated = await db.ArchiveItems.AsNoTracking().Where(i => i.DateText != null).OrderBy(i => i.Id)
            .Select(i => new { i.Id, i.DateText, i.DateFrom, i.DateTo }).ToListAsync(cancellationToken);
        var drifted = new List<(int Id, string Text, DateOnly? From, DateOnly? To, DateRange Range)>();
        foreach (var item in dated)
            if (DateRange.TryParse(item.DateText, out var range) && (range.From, range.To) != (item.DateFrom, item.DateTo))
                drifted.Add((item.Id, item.DateText!, item.DateFrom, item.DateTo, range));
        DriftedCount = drifted.Count;
        var shown = drifted.Take(MaxDriftShown).ToList();
        var titles = await db.ArchiveItems.AsNoTracking().Where(i => shown.Select(d => d.Id).Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, i => i.Title, cancellationToken);
        Drifted = shown.Select(d => new DateDrift(d.Id, titles.GetValueOrDefault(d.Id, ""), d.Text, d.From, d.To, d.Range.From, d.Range.To)).ToList();

        var settings = await db.ArchiveSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken) ?? new ArchiveSettings();
        var offered = settings.OfferIiif;
        var anyTiles = await db.MediaFiles.IgnoreQueryFilters().AnyAsync(f => f.TilesPresent, cancellationToken);
        ShowTiles = offered || anyTiles;
        if (ShowTiles)
        {
            var wanted = db.MediaFiles.AsNoTracking().Where(TileQueries.ToHaveTiles);
            TilesWanted = offered ? await wanted.CountAsync(cancellationToken) : 0;
            TilesReady = offered ? await wanted.Where(TileQueries.HaveCurrentTiles(settings.LargePhotos)).CountAsync(cancellationToken) : 0;
            TilesFailed = offered
                ? await wanted.Where(TileQueries.LackCurrentTiles(settings.LargePhotos)).CountAsync(f => f.TileAttempts >= MediaFile.MaxTileAttempts, cancellationToken)
                : 0;
            TileBytes = await cache.GetOrCreateAsync("system:tile-bytes", entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15);
                return Task.Run(health.MeasureTileBytes, cancellationToken);
            });
            TilesWaitForSpace = offered && health.IsLowOnSpace;
            TilesWriteFailed = tiling.WriteFailed;
        }
    }

    /// <summary>
    /// How long the free space lasts if uploads go on as over the last <see cref="GrowthDays"/> days, or since the first
    /// upload if that is more recent. Each original also brings its picture sizes, in the same proportion as so far.
    /// </summary>
    private async Task<(int Days, double Months)?> EstimateAsync(IQueryable<MediaFile> files, DateTime now, CancellationToken cancellationToken)
    {
        if (FreeBytes is not { } free || OriginalsBytes == 0)
            return null;
        var first = await files.MinAsync(f => (DateTime?)f.UploadedAt, cancellationToken) ?? now;
        var days = (int)Math.Clamp(Math.Ceiling((now - first).TotalDays), 7, GrowthDays);
        var since = now.AddDays(-days);
        var added = await files.Where(f => f.UploadedAt >= since).SumAsync(f => f.SizeBytes, cancellationToken);
        if (added == 0)
            return null;
        var withPictures = added * Math.Max(1.0, (double)StorageBytes / OriginalsBytes);
        return (days, free / (withPictures / days) / 30.4);
    }

    public async Task<IActionResult> OnPostDeleteUnclaimedAsync(CancellationToken cancellationToken)
    {
        // Looked up again, never taken from the form: only what no photo owns right now can go.
        var unclaimed = await UnclaimedFiles.FindAsync(db, storage, clock.GetUtcNow().UtcDateTime, cancellationToken);
        var deleted = 0;
        foreach (var file in unclaimed)
        {
            try
            {
                storage.Delete(file.Key);
                deleted++;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Left for the next look; the page lists it again.
            }
        }
        cache.Remove(UnclaimedCacheKey);
        if (deleted > 0)
        {
            audit.Record(AuditAction.UnclaimedFilesDeleted, null);
            await db.SaveChangesAsync(cancellationToken);
        }

        TempData["Message"] = localizer.Plural("{0, plural, =0 {No files were deleted.} one {One file was deleted.} other {# files were deleted.}}", deleted);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRetryTilesAsync(CancellationToken cancellationToken)
    {
        var failed = await db.MediaFiles.Where(f => f.TileAttempts >= MediaFile.MaxTileAttempts).ToListAsync(cancellationToken);
        if (failed.Count == 0)
            return RedirectToPage();

        failed.ForEach(f => f.TileAttempts = 0);
        // One entry for the whole request, and no subject: it concerns no single item.
        audit.Record(AuditAction.TilesRetried, null);
        await db.SaveChangesAsync(cancellationToken);
        previews.LookThroughOlderFilesAgain();

        TempData["Message"] = localizer.Plural("{0, plural, one {The zoom picture is being made again.} other {# zoom pictures are being made again.}}", failed.Count);
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRetryAsync(int? id, CancellationToken cancellationToken)
    {
        var failed = await db.MediaFiles
            .Include(f => f.ArchiveItem)
            .Where(f => f.Status == ProcessingStatus.Failed && (id == null || f.Id == id))
            .ToListAsync(cancellationToken);
        if (failed.Count == 0)
            return id is null ? RedirectToPage() : NotFound();

        foreach (var file in failed)
        {
            file.Status = ProcessingStatus.Pending;
            file.ProcessingError = null;
            file.ProcessingAttempts = 0;
        }
        foreach (var item in failed.Select(f => f.ArchiveItem).DistinctBy(i => i.Id))
            audit.Record(AuditAction.PreviewRetried, item.Title, item);
        await db.SaveChangesAsync(cancellationToken);
        failed.ForEach(f => previews.Enqueue(f.Id));

        TempData["Message"] = localizer.Plural("{0, plural, one {The preview is being made again.} other {# previews are being made again.}}", failed.Count);
        return RedirectToPage();
    }
}
