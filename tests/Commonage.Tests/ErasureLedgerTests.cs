using System.Net;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

namespace Commonage.Tests;

/// <summary>Restoring an older backup must not bring back what was removed after it. See <see cref="ErasureLedger"/>.</summary>
[Collection(nameof(AppCollection))]
public class ErasureLedgerTests(CommonageAppFactory app)
{
    /// <summary>Puts the rows of a copy made before back, as a restore does: every column but the ones the database works out itself.</summary>
    private static async Task RestoreRowsAsync(CommonageDbContext db, string table, string copy)
    {
        var columns = await db.Database.SqlQuery<string>($"""
            SELECT '"' || column_name || '"' AS "Value" FROM information_schema.columns
            WHERE table_name = {table} AND table_schema = 'public' AND is_generated = 'NEVER' ORDER BY ordinal_position
            """).ToListAsync();
        var list = string.Join(", ", columns);
#pragma warning disable EF1002 // table names and column names come from this test and the schema
        await db.Database.ExecuteSqlRawAsync($"INSERT INTO \"{table}\" ({list}) SELECT {list} FROM {copy}");
#pragma warning restore EF1002
    }

    [Fact]
    public async Task What_was_binned_deleted_or_withdrawn_is_removed_again_after_an_older_backup_is_restored()
    {
        await using var archive = await app.NewArchiveAsync();
        using var visitor = archive.CreateClient();
        var now = DateTime.UtcNow;
        var collection = new Collection { Title = TestData.Unique("Box"), CreatedAt = now };
        var (kept, binned, deleted, withdrawn) = (PeopleSeed.NewItem(collection, "Kept", now, true), PeopleSeed.NewItem(collection, "Binned", now, true),
            PeopleSeed.NewItem(collection, "Deleted", now, true), PeopleSeed.NewItem(collection, "Withdrawn", now, true));
        await archive.WithDbAsync(async db =>
        {
            db.AddRange(collection, kept, binned, deleted, withdrawn);
            await db.SaveChangesAsync();
            // The backup: what the database held before anything was removed.
            await db.Database.ExecuteSqlRawAsync("""CREATE TABLE backup_items AS SELECT * FROM "ArchiveItems" """);
            return 0;
        });

        // Afterwards, the curators remove three of the four, in the ways the app has.
        await archive.WithDbAsync(async db =>
        {
            (await db.ArchiveItems.FindAsync(binned.Id))!.MoveToBin(now);
            (await db.ArchiveItems.FindAsync(withdrawn.Id))!.Status = ItemStatus.Withdrawn;
            var toDelete = (await db.ArchiveItems.FindAsync(deleted.Id))!;
            toDelete.MoveToBin(now);
            await db.SaveChangesAsync();
            db.ArchiveItems.Remove(toDelete);
            await db.SaveChangesAsync();
            return 0;
        });
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"/items/{kept.Id}")).StatusCode);
        foreach (var gone in new[] { binned, deleted, withdrawn })
            Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/items/{gone.Id}")).StatusCode);

        // The restore: the database goes back to the backup, the ledger (a file outside it) stays.
        await archive.WithDbAsync(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("""DELETE FROM "ArchiveItems" """);
            await RestoreRowsAsync(db, "ArchiveItems", "backup_items");
            return 0;
        });
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"/items/{withdrawn.Id}")).StatusCode);

        var repeated = await ErasureReplay.RunAsync(archive.Services);

        Assert.Equal(3, repeated);
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"/items/{kept.Id}")).StatusCode);
        foreach (var gone in new[] { binned, deleted, withdrawn })
            Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/items/{gone.Id}")).StatusCode);
        Assert.False(await archive.WithDbAsync(db => db.ArchiveItems.IgnoreQueryFilters().AnyAsync(i => i.Id == deleted.Id)));
        Assert.True(await archive.WithDbAsync(db => db.ArchiveItems.IgnoreQueryFilters().AnyAsync(i => i.Id == binned.Id && i.DeletedAt != null)));
        // Doing it twice finds nothing more.
        Assert.Equal(0, await ErasureReplay.RunAsync(archive.Services));
    }

    [Fact]
    public async Task A_person_and_a_photo_deleted_for_good_are_removed_again_and_an_item_taken_out_of_the_bin_stays()
    {
        await using var archive = await app.NewArchiveAsync();
        var now = DateTime.UtcNow;
        var collection = new Collection { Title = TestData.Unique("Box"), CreatedAt = now };
        var withPhoto = PeopleSeed.NewItem(collection, "With photo", now, true, withFile: true);
        var returned = PeopleSeed.NewItem(collection, "Returned from the bin", now, true);
        var person = PeopleSeed.NewPerson(PersonWords.New("e"), PersonDisclosure.Deceased, now);
        await archive.WithDbAsync(async db =>
        {
            db.AddRange(collection, withPhoto, returned, person);
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("""CREATE TABLE backup_people AS SELECT * FROM "People" """);
            await db.Database.ExecuteSqlRawAsync("""CREATE TABLE backup_media AS SELECT * FROM "MediaFiles" """);
            return 0;
        });

        await archive.WithDbAsync(async db =>
        {
            var file = await db.MediaFiles.SingleAsync(f => f.ArchiveItemId == withPhoto.Id);
            db.MediaFiles.Remove(file);
            var gonePerson = await db.People.SingleAsync(p => p.Id == person.Id);
            db.People.Remove(gonePerson);
            await db.SaveChangesAsync();
            // Binned and taken out again before the restore: it must not be binned again.
            var item = await db.ArchiveItems.SingleAsync(i => i.Id == returned.Id);
            item.MoveToBin(now);
            await db.SaveChangesAsync();
            item.RestoreFromBin(now);
            await db.SaveChangesAsync();
            return 0;
        });

        await archive.WithDbAsync(async db =>
        {
            await RestoreRowsAsync(db, "People", "backup_people");
            await RestoreRowsAsync(db, "MediaFiles", "backup_media");
            return 0;
        });

        Assert.Equal(2, await ErasureReplay.RunAsync(archive.Services));

        Assert.False(await archive.WithDbAsync(db => db.People.IgnoreQueryFilters().AnyAsync(p => p.Id == person.Id)));
        Assert.False(await archive.WithDbAsync(db => db.MediaFiles.IgnoreQueryFilters().AnyAsync(f => f.ArchiveItemId == withPhoto.Id)));
        Assert.True(await archive.WithDbAsync(db => db.ArchiveItems.AnyAsync(i => i.Id == returned.Id && i.DeletedAt == null)));
    }

    [Fact]
    public async Task A_new_item_that_got_the_number_of_a_removed_one_is_left_alone()
    {
        await using var archive = await app.NewArchiveAsync();
        var now = DateTime.UtcNow;
        var collection = new Collection { Title = TestData.Unique("Box"), CreatedAt = now };
        var removed = PeopleSeed.NewItem(collection, "Removed", now, true);
        await archive.WithDbAsync(async db =>
        {
            db.AddRange(collection, removed);
            await db.SaveChangesAsync();
            db.ArchiveItems.Remove(removed);
            await db.SaveChangesAsync();
            // After a restore the numbers are given out again, to something else made at another time.
            await db.Database.ExecuteSqlInterpolatedAsync($"""SELECT setval(pg_get_serial_sequence('"ArchiveItems"', 'Id'), {removed.Id}, false)""");
            return 0;
        });
        var newcomer = PeopleSeed.NewItem(new Collection { Title = TestData.Unique("Box"), CreatedAt = now }, "Newcomer", now.AddDays(3), true);
        await archive.WithDbAsync(async db =>
        {
            db.Add(newcomer);
            await db.SaveChangesAsync();
            return 0;
        });
        Assert.Equal(removed.Id, newcomer.Id);

        Assert.Equal(0, await ErasureReplay.RunAsync(archive.Services));

        Assert.True(await archive.WithDbAsync(db => db.ArchiveItems.AnyAsync(i => i.Id == newcomer.Id)));
    }
}
