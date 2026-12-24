using Commonage.Web.Audit;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Media;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Commonage.Web.Pages.Admin;

/// <summary>Deleted items, photos, stories and people: restore them, or delete them for good before their time is up.</summary>
public class BinModel(
    CommonageDbContext db,
    ArchiveBin bin,
    AuditLog audit,
    TimeProvider clock,
    IStringLocalizer<SharedResource> localizer) : PageModel
{
    public const int MaxShown = 200;

    public IReadOnlyList<ArchiveItem> Items { get; private set; } = [];
    public IReadOnlyList<MediaFile> Photos { get; private set; } = [];
    public IReadOnlyList<StoryRow> Stories { get; private set; } = [];

    public IReadOnlyList<PersonRow> People { get; private set; } = [];

    /// <summary>A person in the bin. The count is of their links, the items in the bin included, which a restore brings back.</summary>
    public record PersonRow(int Id, string Name, PersonDisclosure Disclosure, DateTime DeletedAt, int ItemCount, int OtherNames);

    /// <summary>What a bulk delete is about to remove, shown for confirmation before anything is deleted.</summary>
    public record PendingDelete(string Kind, IReadOnlyList<int> Ids, IReadOnlyList<string> Names, int Count);

    public const int NamesShown = 5;

    public const string ItemsKind = "items", PhotosKind = "photos", StoriesKind = "stories", PeopleKind = "people";

    public PendingDelete? Pending { get; private set; }

    public record StoryRow(int Id, string Title, StoryStatus Status, DateTime DeletedAt, int BlockCount);

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        Items = await db.BinnedItems
            .AsNoTracking()
            .Include(i => i.Collection)
            .Include(i => i.MediaFiles.Where(f => f.Status == ProcessingStatus.Ready && f.DeletedAt == null && !f.ContentType.StartsWith("audio/")).OrderBy(f => f.Position).ThenBy(f => f.Id).Take(1))
            .OrderByDescending(i => i.DeletedAt)
            .Take(MaxShown)
            .ToListAsync(cancellationToken);
        Photos = await db.BinnedPhotos
            .AsNoTracking()
            .Include(f => f.ArchiveItem)
            .OrderByDescending(f => f.DeletedAt)
            .Take(MaxShown)
            .ToListAsync(cancellationToken);
        // The parts of a story in the bin are hidden by the query filter, so they are counted past it.
        Stories = await db.BinnedStories
            .AsNoTracking()
            .OrderByDescending(s => s.DeletedAt)
            .Take(MaxShown)
            .Select(s => new StoryRow(s.Id, s.Title, s.Status, s.DeletedAt!.Value, db.StoryBlocks.IgnoreQueryFilters().Count(b => b.StoryId == s.Id)))
            .ToListAsync(cancellationToken);
        // Links and other names of a person in the bin are hidden by the query filters, so they are counted past them.
        People = await db.BinnedPeople
            .AsNoTracking()
            .OrderByDescending(p => p.DeletedAt)
            .Take(MaxShown)
            .Select(p => new PersonRow(p.Id, p.Name, p.Disclosure, p.DeletedAt!.Value,
                db.ItemPeople.IgnoreQueryFilters().Count(l => l.PersonId == p.Id),
                db.PersonNames.IgnoreQueryFilters().Count(n => n.PersonId == p.Id)))
            .ToListAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostRestoreItemAsync(int id, CancellationToken cancellationToken)
    {
        var item = await db.BinnedItems.FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (item is null)
            return NotFound();

        item.RestoreFromBin(clock.GetUtcNow().UtcDateTime);
        audit.Record(AuditAction.ItemRestored, item.Title, item);
        await db.SaveChangesAsync(cancellationToken);
        // A PDF that was read while the item was in the bin has its text left out of the search until now.
        await FileTextIndex.RebuildAsync(db, item.Id, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        TempData["Message"] = item.Status == ItemStatus.Published
            ? localizer["The item is restored and public again."].Value
            : localizer["The item is restored."].Value;
        return RedirectToPage("/Admin/Items/Edit", new { id });
    }

    public async Task<IActionResult> OnPostDeleteItemAsync(int id, CancellationToken cancellationToken)
    {
        var item = await db.BinnedItems.Include(i => i.MediaFiles).FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (item is null)
            return NotFound();

        await bin.DeleteItemAsync(item, AuditAction.ItemDeleted, cancellationToken);
        TempData["Message"] = localizer["The item is deleted for good."].Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRestorePhotoAsync(int id, CancellationToken cancellationToken)
    {
        var file = await db.BinnedPhotos.Include(f => f.ArchiveItem).FirstOrDefaultAsync(f => f.Id == id, cancellationToken);
        if (file is null)
            return NotFound();

        file.DeletedAt = null;
        audit.Record(AuditAction.PhotoRestored, file.ArchiveItem.Title, file.ArchiveItem);
        await db.SaveChangesAsync(cancellationToken);
        if (file.IsPdf)
        {
            await FileTextIndex.RebuildAsync(db, file.ArchiveItemId, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        TempData["Message"] = localizer["The photo is restored."].Value;
        return RedirectToPage("/Admin/Items/Edit", new { id = file.ArchiveItemId });
    }

    public async Task<IActionResult> OnPostDeletePhotoAsync(int id, CancellationToken cancellationToken)
    {
        var file = await db.BinnedPhotos.Include(f => f.ArchiveItem).FirstOrDefaultAsync(f => f.Id == id, cancellationToken);
        if (file is null)
            return NotFound();

        await bin.DeletePhotoAsync(file, AuditAction.PhotoDeleted, cancellationToken);
        TempData["Message"] = localizer["The photo is deleted for good."].Value;
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostRestoreStoryAsync(int id, CancellationToken cancellationToken)
    {
        var story = await db.BinnedStories.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (story is null)
            return NotFound();

        story.RestoreFromBin(clock.GetUtcNow().UtcDateTime);
        audit.Record(AuditAction.StoryRestored, story.Title, story: story);
        await db.SaveChangesAsync(cancellationToken);

        TempData["Message"] = story.Status == StoryStatus.Published
            ? localizer["The story is restored and public again."].Value
            : localizer["The story is restored."].Value;
        return RedirectToPage("/Admin/Stories/Edit", new { id });
    }

    public async Task<IActionResult> OnPostDeleteStoryAsync(int id, CancellationToken cancellationToken)
    {
        var story = await db.BinnedStories.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (story is null)
            return NotFound();

        await bin.DeleteStoryAsync(story, AuditAction.StoryDeleted, cancellationToken);
        TempData["Message"] = localizer["The story is deleted for good."].Value;
        return RedirectToPage();
    }

    /// <summary>
    /// A restored person is as they were. Someone who was shown to visitors is shown again at once, because the choice was made
    /// before, so the message says so.
    /// </summary>
    public async Task<IActionResult> OnPostRestorePersonAsync(int id, CancellationToken cancellationToken)
    {
        var person = await db.BinnedPeople.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (person is null)
            return NotFound();

        person.RestoreFromBin(clock.GetUtcNow().UtcDateTime);
        audit.Record(AuditAction.PersonRestored, null, person: person);
        await db.SaveChangesAsync(cancellationToken);

        TempData["Message"] = person.IsHidden
            ? localizer["The person is restored."].Value
            : localizer["The person is restored and visible to visitors again, where an item of theirs is public."].Value;
        return RedirectToPage("/Admin/People/Edit", new { id });
    }

    /// <summary>Also available at once, before the 30 days are over: a removal request is not made to wait.</summary>
    public async Task<IActionResult> OnPostDeletePersonAsync(int id, CancellationToken cancellationToken)
    {
        var person = await db.BinnedPeople.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (person is null)
            return NotFound();

        await bin.DeletePersonAsync(person, AuditAction.PersonDeleted, cancellationToken);
        TempData["Message"] = localizer["The person is deleted for good."].Value;
        return RedirectToPage();
    }

    private static int[] Chosen(int[]? ids) => (ids ?? []).Distinct().Take(MaxShown).ToArray();

    private IActionResult NothingChosen()
    {
        TempData["Error"] = localizer["Choose at least one first."].Value;
        return RedirectToPage();
    }

    /// <summary>
    /// Restores everything ticked in one section. A restore can be undone by deleting again, so it asks nothing; the message says
    /// how many came back, and how many of them are public again.
    /// </summary>
    public async Task<IActionResult> OnPostRestoreSelectedAsync(string kind, int[]? ids, CancellationToken cancellationToken)
    {
        var chosen = Chosen(ids);
        if (chosen.Length == 0)
            return NothingChosen();
        var now = clock.GetUtcNow().UtcDateTime;
        var restored = 0;
        var visible = 0;
        switch (kind)
        {
            case ItemsKind:
                var restoredItems = new List<int>();
                foreach (var item in await db.BinnedItems.Where(i => chosen.Contains(i.Id)).ToListAsync(cancellationToken))
                {
                    item.RestoreFromBin(now);
                    audit.Record(AuditAction.ItemRestored, item.Title, item);
                    restored++;
                    restoredItems.Add(item.Id);
                    visible += item.Status == ItemStatus.Published ? 1 : 0;
                }
                // Saved first, because the text of an item in the bin is not looked at.
                await db.SaveChangesAsync(cancellationToken);
                foreach (var itemId in restoredItems)
                    await FileTextIndex.RebuildAsync(db, itemId, cancellationToken);
                break;
            case PhotosKind:
                var pdfOf = new HashSet<int>();
                foreach (var file in await db.BinnedPhotos.Include(f => f.ArchiveItem).Where(f => chosen.Contains(f.Id)).ToListAsync(cancellationToken))
                {
                    file.DeletedAt = null;
                    audit.Record(AuditAction.PhotoRestored, file.ArchiveItem.Title, file.ArchiveItem);
                    restored++;
                    if (file.IsPdf)
                        pdfOf.Add(file.ArchiveItemId);
                }
                await db.SaveChangesAsync(cancellationToken);
                foreach (var itemId in pdfOf)
                    await FileTextIndex.RebuildAsync(db, itemId, cancellationToken);
                break;
            case StoriesKind:
                foreach (var story in await db.BinnedStories.Where(s => chosen.Contains(s.Id)).ToListAsync(cancellationToken))
                {
                    story.RestoreFromBin(now);
                    audit.Record(AuditAction.StoryRestored, story.Title, story: story);
                    restored++;
                    visible += story.Status == StoryStatus.Published ? 1 : 0;
                }
                break;
            case PeopleKind:
                foreach (var person in await db.BinnedPeople.Where(p => chosen.Contains(p.Id)).ToListAsync(cancellationToken))
                {
                    person.RestoreFromBin(now);
                    audit.Record(AuditAction.PersonRestored, null, person: person);
                    restored++;
                    visible += person.IsHidden ? 0 : 1;
                }
                break;
            default:
                return NotFound();
        }
        await db.SaveChangesAsync(cancellationToken);
        if (restored == 0)
            return NotFound();

        TempData["Message"] = (kind, visible > 0) switch
        {
            (ItemsKind, false) => localizer.Plural("{0, plural, one {# item is restored.} other {# items are restored.}}", restored),
            (ItemsKind, true) => localizer.Plural("{0, plural, one {# item is restored and public again.} other {# items are restored. Those that were published are public again.}}", restored),
            (PhotosKind, _) => localizer.Plural("{0, plural, one {# photo is restored.} other {# photos are restored.}}", restored),
            (StoriesKind, false) => localizer.Plural("{0, plural, one {# story is restored.} other {# stories are restored.}}", restored),
            (StoriesKind, true) => localizer.Plural("{0, plural, one {# story is restored and public again.} other {# stories are restored. Those that were published are public again.}}", restored),
            (_, false) => localizer.Plural("{0, plural, one {# person is restored.} other {# people are restored.}}", restored),
            _ => localizer.Plural("{0, plural, one {# person is restored and visible to visitors again, where an item of theirs is public.} other {# people are restored. Those who were visible to visitors are visible again, where an item of theirs is public.}}", restored),
        };
        return RedirectToPage();
    }

    /// <summary>
    /// Deleting for good cannot be undone, so the first post only shows what it would remove, with the count and the first names, and
    /// a button that sends the same choice again with <c>confirmed</c>. That works without JavaScript, and says more than a dialog can.
    /// </summary>
    public async Task<IActionResult> OnPostDeleteSelectedAsync(string kind, int[]? ids, bool confirmed, CancellationToken cancellationToken)
    {
        var chosen = Chosen(ids);
        if (chosen.Length == 0)
            return NothingChosen();

        switch (kind)
        {
            case ItemsKind:
                var items = await db.BinnedItems.Include(i => i.MediaFiles).Where(i => chosen.Contains(i.Id)).OrderBy(i => i.Id).ToListAsync(cancellationToken);
                if (items.Count == 0)
                    return NotFound();
                if (!confirmed)
                    return await AskAsync(kind, items.Select(i => i.Id), items.Select(i => ArchiveItem.ShownTitle(localizer, i.Title)), cancellationToken);
                var deleted = 0;
                foreach (var item in items)
                {
                    try
                    {
                        await bin.DeleteItemAsync(item, AuditAction.ItemDeleted, cancellationToken);
                        deleted++;
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        // Restored or changed by someone else meanwhile: it stays, and the others go on.
                        db.ChangeTracker.Clear();
                    }
                }

                TempData["Message"] = localizer.Plural("{0, plural, one {# item is deleted for good.} other {# items are deleted for good.}}", deleted);
                break;
            case PhotosKind:
                var photos = await db.BinnedPhotos.Include(f => f.ArchiveItem).Where(f => chosen.Contains(f.Id)).OrderBy(f => f.Id).ToListAsync(cancellationToken);
                if (photos.Count == 0)
                    return NotFound();
                if (!confirmed)
                    return await AskAsync(kind, photos.Select(f => f.Id), photos.Select(f => f.OriginalFileName), cancellationToken);
                foreach (var file in photos)
                    await bin.DeletePhotoAsync(file, AuditAction.PhotoDeleted, cancellationToken);
                TempData["Message"] = localizer.Plural("{0, plural, one {# photo is deleted for good.} other {# photos are deleted for good.}}", photos.Count);
                break;
            case StoriesKind:
                var stories = await db.BinnedStories.Where(s => chosen.Contains(s.Id)).OrderBy(s => s.Id).ToListAsync(cancellationToken);
                if (stories.Count == 0)
                    return NotFound();
                if (!confirmed)
                    return await AskAsync(kind, stories.Select(s => s.Id), stories.Select(s => s.Title), cancellationToken);
                foreach (var story in stories)
                    await bin.DeleteStoryAsync(story, AuditAction.StoryDeleted, cancellationToken);
                TempData["Message"] = localizer.Plural("{0, plural, one {# story is deleted for good.} other {# stories are deleted for good.}}", stories.Count);
                break;
            case PeopleKind:
                var people = await db.BinnedPeople.Where(p => chosen.Contains(p.Id)).OrderBy(p => p.Id).ToListAsync(cancellationToken);
                if (people.Count == 0)
                    return NotFound();
                if (!confirmed)
                    return await AskAsync(kind, people.Select(p => p.Id), people.Select(p => p.Name), cancellationToken);
                foreach (var person in people)
                    await bin.DeletePersonAsync(person, AuditAction.PersonDeleted, cancellationToken);
                TempData["Message"] = localizer.Plural("{0, plural, one {# person is deleted for good.} other {# people are deleted for good.}}", people.Count);
                break;
            default:
                return NotFound();
        }
        return RedirectToPage();
    }

    private async Task<IActionResult> AskAsync(string kind, IEnumerable<int> ids, IEnumerable<string> names, CancellationToken cancellationToken)
    {
        var idList = ids.ToList();
        Pending = new PendingDelete(kind, idList, names.Take(NamesShown).ToList(), idList.Count);
        await OnGetAsync(cancellationToken);
        return Page();
    }
}
