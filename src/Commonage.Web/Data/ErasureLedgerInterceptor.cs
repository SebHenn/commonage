using System.Runtime.CompilerServices;
using Commonage.Web.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Commonage.Web.Data;

/// <summary>
/// Writes to the <see cref="ErasureLedger"/> whatever a save removes: an item, photo, story or person deleted for good, moved to the
/// bin or taken out of it, and a contribution withdrawn. One place for all of them, so that a new way to remove something is
/// noted too. It writes after the save has gone through; a ledger that cannot be written is logged and does not stop a curator.
/// </summary>
public sealed class ErasureLedgerInterceptor(ErasureLedger ledger, TimeProvider clock, ILogger<ErasureLedgerInterceptor> logger) : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, List<LedgerEntry>> pending = new();

    /// <summary>Set while <see cref="ErasureReplay"/> does what the ledger says, which must not be written down a second time.</summary>
    public static readonly AsyncLocal<bool> Replaying = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        Write(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        Write(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData) => Forget(eventData.Context);

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Forget(eventData.Context);
        return Task.CompletedTask;
    }

    private void Forget(DbContext? context)
    {
        if (context is not null)
            pending.Remove(context);
    }

    private void Collect(DbContext? context)
    {
        if (context is null || Replaying.Value)
            return;
        var now = clock.GetUtcNow().UtcDateTime;
        var entries = new List<LedgerEntry>();
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Deleted or EntityState.Modified) || entry.Entity is not (ArchiveItem or Story or Person or MediaFile))
                continue;
            var (kind, reference) = Identify(entry);
            if (kind is null || reference is null)
                continue;
            if (entry.State == EntityState.Deleted)
            {
                entries.Add(new(kind, reference, LedgerEvent.Gone, now));
            }
            else if (entry.State == EntityState.Modified)
            {
                var deletedAt = entry.Property("DeletedAt");
                if (deletedAt.IsModified && !Equals(deletedAt.OriginalValue, deletedAt.CurrentValue))
                    entries.Add(new(kind, reference, deletedAt.CurrentValue is null ? LedgerEvent.Back : LedgerEvent.Binned, now));
                if (entry.Entity is ArchiveItem item && entry.Property(nameof(ArchiveItem.Status)).IsModified
                    && item.Status == ItemStatus.Withdrawn && !Equals(entry.Property(nameof(ArchiveItem.Status)).OriginalValue, ItemStatus.Withdrawn))
                    entries.Add(new(kind, reference, LedgerEvent.Withdrawn, now));
            }
        }

        if (entries.Count > 0)
            pending.AddOrUpdate(context, entries);
    }

    private static (string? Kind, string? Ref) Identify(Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry entry)
    {
        // The key and creation time as they were in the database, so that a deleted row is named by what it was.
        string Hash() => ErasureLedger.RefOf((int)entry.Property("Id").OriginalValue!, (DateTime)entry.Property("CreatedAt").OriginalValue!);
        return entry.Entity switch
        {
            ArchiveItem => (ErasureLedger.Item, Hash()),
            Story => (ErasureLedger.Story, Hash()),
            Person => (ErasureLedger.Person, Hash()),
            MediaFile => (ErasureLedger.Photo, ErasureLedger.RefOf((Guid)entry.Property("StorageId").OriginalValue!)),
            _ => (null, null),
        };
    }

    private void Write(DbContext? context)
    {
        if (context is null || !pending.TryGetValue(context, out var entries))
            return;
        pending.Remove(context);
        try
        {
            ledger.Append(entries);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(exception, "The erasure ledger could not be written; a restore of an older backup would not know about these removals.");
        }
    }
}
