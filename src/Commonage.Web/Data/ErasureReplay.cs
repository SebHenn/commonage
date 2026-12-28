using Commonage.Web.Audit;
using Commonage.Web.Domain;
using Commonage.Web.Media;
using Microsoft.EntityFrameworkCore;

namespace Commonage.Web.Data;

/// <summary>
/// At every start: does again what the <see cref="ErasureLedger"/> says was removed and is back. That happens after restoring an
/// older backup, which brings back items withdrawn, binned or deleted for good since it was made, and with them possibly public
/// pages. It deletes again what was deleted for good, bins again what was binned and withdraws again what was withdrawn. It does
/// not touch what is already in that state, so on an archive that was not restored it finds nothing and reads the ledger only.
/// </summary>
public static class ErasureReplay
{
    public static async Task<int> RunAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        using var scope = services.CreateScope();
        var ledger = scope.ServiceProvider.GetRequiredService<ErasureLedger>();
        var states = ledger.Read();
        if (states.Count == 0)
            return 0;

        var db = scope.ServiceProvider.GetRequiredService<CommonageDbContext>();
        var bin = scope.ServiceProvider.GetRequiredService<ArchiveBin>();
        var audit = scope.ServiceProvider.GetRequiredService<AuditLog>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(ErasureReplay));
        ErasureLedgerInterceptor.Replaying.Value = true;
        var done = 0;
        try
        {
            // Items, one by one so that one that fails to go does not keep the others.
            var items = await db.ArchiveItems.IgnoreQueryFilters().AsNoTracking()
                .Select(i => new { i.Id, i.CreatedAt, i.Status, i.DeletedAt }).ToListAsync(cancellationToken);
            foreach (var found in items)
            {
                if (!states.TryGetValue((ErasureLedger.Item, ErasureLedger.RefOf(found.Id, found.CreatedAt)), out var state))
                    continue;
                if (!(state.Gone || (state.Withdrawn && found.Status != ItemStatus.Withdrawn) || (state.BinnedAt is not null && found.DeletedAt is null)))
                    continue;
                done += await Try(logger, db, async () =>
                {
                    var item = await db.ArchiveItems.IgnoreQueryFilters().Include(i => i.MediaFiles).FirstAsync(i => i.Id == found.Id, cancellationToken);
                    if (state.Gone)
                    {
                        try
                        {
                            await bin.DeleteItemAsync(item, AuditAction.ItemPurged, cancellationToken);
                        }
                        catch (Exception exception) when (exception is not OperationCanceledException)
                        {
                            // Deleting failed: at least it is no longer shown, and the bin's own clean-up will try again in 30 days.
                            logger.LogError(exception, "Could not delete again an item that had been deleted; it is in the bin instead.");
                            db.ChangeTracker.Clear();
                            item = await db.ArchiveItems.IgnoreQueryFilters().FirstAsync(i => i.Id == found.Id, cancellationToken);
                            item.MoveToBin(DateTime.UtcNow);
                            await db.SaveChangesAsync(cancellationToken);
                        }

                        return;
                    }

                    if (state.Withdrawn && item.Status != ItemStatus.Withdrawn)
                        item.Status = ItemStatus.Withdrawn;
                    if (state.BinnedAt is { } at && item.DeletedAt is null)
                        item.MoveToBin(at);
                    await db.SaveChangesAsync(cancellationToken);
                });
            }

            foreach (var found in await db.Stories.IgnoreQueryFilters().AsNoTracking().Select(s => new { s.Id, s.CreatedAt, s.DeletedAt }).ToListAsync(cancellationToken))
            {
                if (!states.TryGetValue((ErasureLedger.Story, ErasureLedger.RefOf(found.Id, found.CreatedAt)), out var state) || !(state.Gone || (state.BinnedAt is not null && found.DeletedAt is null)))
                    continue;
                done += await Try(logger, db, async () =>
                {
                    var story = await db.Stories.IgnoreQueryFilters().FirstAsync(s => s.Id == found.Id, cancellationToken);
                    if (state.Gone)
                        await bin.DeleteStoryAsync(story, AuditAction.StoryPurged, cancellationToken);
                    else
                    {
                        story.MoveToBin(state.BinnedAt!.Value);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                });
            }

            foreach (var found in await db.People.IgnoreQueryFilters().AsNoTracking().Select(p => new { p.Id, p.CreatedAt, p.DeletedAt }).ToListAsync(cancellationToken))
            {
                if (!states.TryGetValue((ErasureLedger.Person, ErasureLedger.RefOf(found.Id, found.CreatedAt)), out var state) || !(state.Gone || (state.BinnedAt is not null && found.DeletedAt is null)))
                    continue;
                done += await Try(logger, db, async () =>
                {
                    var person = await db.People.IgnoreQueryFilters().FirstAsync(p => p.Id == found.Id, cancellationToken);
                    if (state.Gone)
                        await bin.DeletePersonAsync(person, AuditAction.PersonPurged, cancellationToken);
                    else
                    {
                        person.MoveToBin(state.BinnedAt!.Value);
                        await db.SaveChangesAsync(cancellationToken);
                    }
                });
            }

            foreach (var found in await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Select(f => new { f.Id, f.StorageId, f.DeletedAt }).ToListAsync(cancellationToken))
            {
                if (!states.TryGetValue((ErasureLedger.Photo, ErasureLedger.RefOf(found.StorageId)), out var state) || !(state.Gone || (state.BinnedAt is not null && found.DeletedAt is null)))
                    continue;
                done += await Try(logger, db, async () =>
                {
                    var file = await db.MediaFiles.IgnoreQueryFilters().Include(f => f.ArchiveItem).FirstAsync(f => f.Id == found.Id, cancellationToken);
                    if (state.Gone)
                        await bin.DeletePhotoAsync(file, AuditAction.PhotoPurged, cancellationToken);
                    else
                    {
                        file.DeletedAt = state.BinnedAt;
                        await db.SaveChangesAsync(cancellationToken);
                    }
                });
            }

            if (done > 0)
            {
                audit.Record(AuditAction.ErasureRepeated, null);
                await db.SaveChangesAsync(cancellationToken);
                logger.LogWarning("{Count} things that had been removed were back after a restore and were removed again.", done);
            }
        }
        finally
        {
            ErasureLedgerInterceptor.Replaying.Value = false;
        }

        return done;
    }

    private static async Task<int> Try(ILogger logger, CommonageDbContext db, Func<Task> action)
    {
        try
        {
            await action();
            return 1;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogError(exception, "Could not remove again something the erasure ledger lists; the next start tries again.");
            db.ChangeTracker.Clear();
            return 0;
        }
    }
}
