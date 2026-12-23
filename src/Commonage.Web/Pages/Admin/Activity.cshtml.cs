using Commonage.Web.Audit;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Search;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Commonage.Web.Pages.Admin;

/// <summary>The activity log: who changed what in the archive, newest first, narrowed down by who, what and a title.</summary>
public class ActivityModel(CommonageDbContext db) : PageModel
{
    private const int PageSize = 100;

    /// <summary>Values of the "who" filter that are not accounts. Account names are email addresses, so they never look like these.</summary>
    public const string Contributors = "contributors", Automatic = "automatic";

    public PagedList<AuditEntry> Entries { get; private set; } = PagedList<AuditEntry>.Empty;

    /// <summary>Everyone the log names, including deleted accounts, whose names it keeps.</summary>
    public IReadOnlyList<string> People { get; private set; } = [];

    [BindProperty(SupportsGet = true, Name = QueryUrls.PageKey)]
    public int PageNumber { get; set; } = 1;

    [BindProperty(SupportsGet = true, Name = "who")]
    public string? Who { get; set; }

    [BindProperty(SupportsGet = true, Name = "what")]
    public AuditKind? What { get; set; }

    [BindProperty(SupportsGet = true, Name = "q")]
    public string? Text { get; set; }

    /// <summary>The first and the last day to show, both included, as days of the archive's time zone. A browser sends a date input as yyyy-MM-dd, and nothing when it is empty.</summary>
    [BindProperty(SupportsGet = true, Name = "from")]
    public DateOnly? From { get; set; }

    [BindProperty(SupportsGet = true, Name = "to")]
    public DateOnly? To { get; set; }

    public bool IsFiltered => !string.IsNullOrEmpty(Who) || What is not null || !string.IsNullOrWhiteSpace(Text) || From is not null || To is not null;

    public async Task OnGetAsync(CancellationToken cancellationToken)
    {
        People = await db.AuditEntries.AsNoTracking()
            .Where(e => e.UserName != null)
            .Select(e => e.UserName!)
            .Distinct()
            .OrderBy(n => n)
            .ToListAsync(cancellationToken);

        var entries = db.AuditEntries.AsNoTracking();
        entries = Who switch
        {
            null or "" => entries,
            Contributors => entries.Where(e => e.UserName == null && e.Action == AuditAction.ContributionReceived),
            Automatic => entries.Where(e => e.UserName == null && e.Action != AuditAction.ContributionReceived),
            var name => entries.Where(e => e.UserName == name),
        };
        if (What is { } kind)
        {
            var actions = Enum.GetValues<AuditAction>().Where(a => AuditText.KindOf(a) == kind).ToList();
            entries = entries.Where(e => actions.Contains(e.Action));
        }
        if (From is { } from)
        {
            var start = Dates.StartOfDayUtc(from);
            entries = entries.Where(e => e.At >= start);
        }
        if (To is { } to)
        {
            var end = Dates.StartOfDayUtc(to.AddDays(1));
            entries = entries.Where(e => e.At < end);
        }
        if (Text?.Trim() is { Length: > 0 } text)
        {
            var pattern = LikePattern.Containing(text);
            entries = entries.Where(e => EF.Functions.ILike(e.Subject!, pattern));
        }

        Entries = await entries
            .OrderByDescending(e => e.At)
            .ThenByDescending(e => e.Id)
            .ToPagedListAsync(PageNumber, PageSize, cancellationToken);

        // The log keeps a person's id and never their name; the line shows the name as it is now, also for a person in the bin.
        var personIds = Entries.Items.Where(e => e.PersonId != null).Select(e => e.PersonId!.Value).Distinct().ToList();
        var people = personIds.Count == 0
            ? []
            : await db.People.IgnoreQueryFilters().AsNoTracking().Where(p => personIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Name, Binned = p.DeletedAt != null })
                .ToListAsync(cancellationToken);
        PersonNames = people.ToDictionary(p => p.Id, p => p.Name);
        BinnedPeople = people.Where(p => p.Binned).Select(p => p.Id).ToHashSet();

        // What is in the bin has no page of its own until it is restored, so its lines lead to the bin.
        var itemIds = Entries.Items.Where(e => e.ArchiveItemId != null).Select(e => e.ArchiveItemId!.Value).Distinct().ToList();
        BinnedItems = (await db.ArchiveItems.IgnoreQueryFilters().Where(i => itemIds.Contains(i.Id) && i.DeletedAt != null)
            .Select(i => i.Id).ToListAsync(cancellationToken)).ToHashSet();
        var storyIds = Entries.Items.Where(e => e.StoryId != null).Select(e => e.StoryId!.Value).Distinct().ToList();
        BinnedStories = (await db.Stories.IgnoreQueryFilters().Where(s => storyIds.Contains(s.Id) && s.DeletedAt != null)
            .Select(s => s.Id).ToListAsync(cancellationToken)).ToHashSet();
    }

    public IReadOnlySet<int> BinnedPeople { get; private set; } = new HashSet<int>();
    public IReadOnlySet<int> BinnedItems { get; private set; } = new HashSet<int>();
    public IReadOnlySet<int> BinnedStories { get; private set; } = new HashSet<int>();

    /// <summary>The current names of the people the shown lines are about.</summary>
    public IReadOnlyDictionary<int, string> PersonNames { get; private set; } = new Dictionary<int, string>();
}
