using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Search;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Commonage.Web.Pages.Admin;

/// <summary>
/// Finds everything a person has sent in or is named as the photographer or author of, by name or email address, for
/// when they ask what the archive holds about them, or ask for it to be corrected or deleted.
/// </summary>
public class ContributorsModel(CommonageDbContext db) : PageModel
{
    private const int MaxResults = 200;

    [BindProperty(SupportsGet = true, Name = "q")]
    public string? Text { get; set; }

    public IReadOnlyList<Contribution> Results { get; private set; } = [];

    /// <summary>Items that name the person in what curators wrote, which is not always a contribution.</summary>
    public IReadOnlyList<ArchiveItem> NamedInItems { get; private set; } = [];

    /// <summary>Notes from visitors with this name or email address.</summary>
    public IReadOnlyList<VisitorNote> Notes { get; private set; } = [];

    /// <summary>People whose name, other names or note for curators contain the text.</summary>
    public IReadOnlyList<PersonHit> People { get; private set; } = [];

    /// <summary>Stories with the text in their title, summary, parts or captions.</summary>
    public IReadOnlyList<StoryHit> Stories { get; private set; } = [];

    public record PersonHit(int Id, string Name, bool InBin);

    public record StoryHit(int Id, string Title, bool InBin);

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        var text = Text?.Trim();
        if (string.IsNullOrEmpty(text))
            return;

        var pattern = LikePattern.Containing(text);
        // Items in the bin included: until they are gone for good, the archive still holds this person's data.
        Results = await db.Contributions
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(c => c.ArchiveItem)
            .Where(c => EF.Functions.ILike(c.ContributorName!, pattern)
                || EF.Functions.ILike(c.ContributorEmail!, pattern)
                || EF.Functions.ILike(c.RightsHolder!, pattern)
                || EF.Functions.ILike(c.ReferenceCode!, pattern))
            .OrderBy(c => c.ContributorName).ThenByDescending(c => c.SubmittedAt)
            .Take(MaxResults)
            .ToListAsync(cancellationToken);

        Notes = await db.VisitorNotes
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Include(n => n.ArchiveItem)
            .Where(n => EF.Functions.ILike(n.Name!, pattern) || EF.Functions.ILike(n.Email!, pattern) || EF.Functions.ILike(n.Message, pattern))
            .OrderByDescending(n => n.ReceivedAt)
            .Take(MaxResults)
            .ToListAsync(cancellationToken);

        // People in the bin included, for the same reason.
        People = await db.People
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(p => EF.Functions.ILike(p.Name, pattern)
                || EF.Functions.ILike(p.CuratorNote!, pattern)
                || EF.Functions.ILike(p.Biography!, pattern)
                || db.PersonNames.IgnoreQueryFilters().Any(n => n.PersonId == p.Id && EF.Functions.ILike(n.Name, pattern)))
            .OrderBy(p => p.SortName ?? p.Name).ThenBy(p => p.Id)
            .Take(MaxResults)
            .Select(p => new PersonHit(p.Id, p.Name, p.DeletedAt != null))
            .ToListAsync(cancellationToken);

        NamedInItems = await db.ArchiveItems
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(i => EF.Functions.ILike(i.RightsHolder!, pattern)
                || EF.Functions.ILike(i.Credit!, pattern)
                || EF.Functions.ILike(i.ReceivedFrom!, pattern)
                || EF.Functions.ILike(i.InternalNotes!, pattern)
                || EF.Functions.ILike(i.Title, pattern)
                || EF.Functions.ILike(i.Description!, pattern)
                // Photos in the bin included, and what a field said before it was changed.
                || db.MediaFiles.IgnoreQueryFilters().Any(f => f.ArchiveItemId == i.Id
                    && (EF.Functions.ILike(f.Caption!, pattern) || EF.Functions.ILike(f.AltText!, pattern)))
                || db.ItemRevisions.Any(r => r.ArchiveItemId == i.Id && EF.Functions.ILike(r.OldValue!, pattern)))
            .OrderByDescending(i => i.UpdatedAt)
            .Take(MaxResults)
            .ToListAsync(cancellationToken);

        Stories = await db.Stories
            .IgnoreQueryFilters()
            .AsNoTracking()
            .Where(s => EF.Functions.ILike(s.Title, pattern)
                || EF.Functions.ILike(s.Summary!, pattern)
                || db.StoryBlocks.Any(b => b.StoryId == s.Id && (EF.Functions.ILike(b.Text!, pattern) || EF.Functions.ILike(b.Caption!, pattern))))
            .OrderByDescending(s => s.UpdatedAt)
            .Take(MaxResults)
            .Select(s => new StoryHit(s.Id, s.Title, s.DeletedAt != null))
            .ToListAsync(cancellationToken);
    }
}
