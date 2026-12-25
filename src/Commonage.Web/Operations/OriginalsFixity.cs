using System.Security.Cryptography;
using Commonage.Web.Data;
using Commonage.Web.Media;
using Microsoft.EntityFrameworkCore;

namespace Commonage.Web.Operations;

/// <summary>
/// Reads stored originals and compares each with the SHA-256 taken when it was uploaded. Checksums are otherwise compared
/// only when exporting or importing, so a file that rots on the disk would be copied into every backup unnoticed until the
/// good ones rotate out. The check does not change any file; it only records what it found.
/// </summary>
public class OriginalsFixity(CommonageDbContext db, IFileStorage storage, TimeProvider clock, ILogger<OriginalsFixity> logger)
{
    /// <summary>A file that was found right is looked at again after this long.</summary>
    public static readonly TimeSpan Recheck = TimeSpan.FromDays(30);

    /// <summary>A file that was found wrong is looked at again sooner, so a restored file clears it.</summary>
    public static readonly TimeSpan RecheckFailed = TimeSpan.FromDays(1);

    private const int Batch = 25;

    /// <summary>Checks the files that are longest unchecked, until about <paramref name="byteBudget"/> bytes have been read. Returns how many were checked.</summary>
    public async Task<int> CheckAsync(long byteBudget, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var recheck = now - Recheck;
        var recheckFailed = now - RecheckFailed;
        var checkedCount = 0;
        long read = 0;

        while (read < byteBudget)
        {
            // Never-checked files first, then the longest ago. The bin counts: its files are still on the disk and in the backups.
            var due = await db.MediaFiles.IgnoreQueryFilters().AsNoTracking()
                .Where(f => (f.ChecksumCheckedAt == null
                        || (!f.ChecksumFailed && f.ChecksumCheckedAt < recheck)
                        || (f.ChecksumFailed && f.ChecksumCheckedAt < recheckFailed)))
                .OrderBy(f => f.ChecksumCheckedAt != null).ThenBy(f => f.ChecksumCheckedAt).ThenBy(f => f.Id)
                .Select(f => new { f.Id, f.StorageId, f.Sha256, f.SizeBytes })
                .Take(Batch)
                .ToListAsync(cancellationToken);
            if (due.Count == 0)
                break;

            foreach (var file in due)
            {
                if (read >= byteBudget)
                    break;
                cancellationToken.ThrowIfCancellationRequested();
                var key = $"originals/{file.StorageId:N}";
                bool intact;
                try
                {
                    await using var stream = storage.OpenRead(key);
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken));
                    intact = string.Equals(hash, file.Sha256, StringComparison.OrdinalIgnoreCase);
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    intact = false;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // A file that cannot be read is not intact either. It is flagged, and looked at again after a day, so
                    // a moment's trouble clears itself and one bad file never holds up the ones behind it.
                    intact = false;
                }

                read += Math.Max(file.SizeBytes, 1);
                var failed = !intact;
                if (failed)
                    logger.LogWarning("The stored original of file {FileId} is missing, unreadable or differs from what was uploaded.", file.Id);
                // Without tracking, so a file whose photo was deleted meanwhile is simply not found.
                await db.MediaFiles.IgnoreQueryFilters().Where(f => f.Id == file.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(f => f.ChecksumCheckedAt, now).SetProperty(f => f.ChecksumFailed, failed), cancellationToken);
                checkedCount++;
            }
        }

        return checkedCount;
    }
}

/// <summary>A little every quarter of an hour, so a large archive is read through slowly and the disk is never busy with it for long.</summary>
public class OriginalsFixityService(IServiceScopeFactory scopeFactory, ILogger<OriginalsFixityService> logger, BackgroundJobs jobs) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);

    /// <summary>About a gigabyte per round.</summary>
    private const long RoundBytes = 1L << 30;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The first round waits, so starting the archive is not slowed by reading files.
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<OriginalsFixity>().CheckAsync(RoundBytes, stoppingToken);
                jobs.Succeeded(BackgroundJobs.OriginalsCheck);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                logger.LogError(exception, "Could not check the stored originals.");
                jobs.Failed(BackgroundJobs.OriginalsCheck);
            }
        }
    }
}
