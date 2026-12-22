using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Media;
using Commonage.Web.Operations;
using Commonage.Web.Search;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Commonage.Web.Pages.Items;

public class DetailsModel(CommonageDbContext db, ArchiveProfile profile, IStringLocalizer<SharedResource> localizer) : PageModel
{
    public string Address { get; private set; } = "";

    public string Citation { get; private set; } = "";

    public LinkPreview Preview { get; private set; } = null!;

    public PublicItemRecord Record { get; private set; } = null!;

    public ArchiveItem Item { get; private set; } = null!;

    /// <summary>The people of the item that visitors may see, from <c>VisiblePeople</c>: the line on the page. Nobody else is counted or hinted at.</summary>
    public IReadOnlyList<PersonCard> NamedPeople { get; private set; } = [];

    public ItemSurroundings Surroundings { get; private set; } = null!;

    /// <summary>The photos of this item that can be zoomed, by file id: the address of each one's <c>info.json</c>. Empty while zoom is off.</summary>
    public IReadOnlyDictionary<int, string> ZoomInfo { get; private set; } = new Dictionary<int, string>();

    /// <summary>Whether the item has a manifest for other viewers: only items curators made, see <see cref="IiifManifest"/>.</summary>
    public bool HasManifest { get; private set; }

    public async Task<IActionResult> OnGetAsync(int id, CancellationToken cancellationToken)
    {
        var item = await db.VisibleItems
            .Include(i => i.Collection)
            .Include(i => i.Contribution)
            .Include(i => i.Tags.OrderBy(t => t.Name))
            .Include(i => i.MediaFiles.Where(f => f.Status == ProcessingStatus.Ready && f.ArchiveItem.MediaLevel == MediaLevel.Everything).OrderBy(f => f.Position).ThenBy(f => f.Id))
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (item is null)
            return NotFound();

        Item = item;
        NamedPeople = await VisiblePeople.OfItemAsync(db, item.Id, cancellationToken);
        Record = PublicItemRecord.From(item, item.MediaFiles, await profile.GetAsync(), Request.BaseAddress(),
            await VisiblePeople.DeceasedOfItemAsync(db, item.Id, cancellationToken));
        Surroundings = await db.LoadSurroundingsAsync(item, cancellationToken);
        var zoom = await profile.GetAsync();
        if (zoom.OfferIiif && item.MediaLevel == MediaLevel.Everything)
        {
            // The same rule as the addresses themselves, so a button never leads to a 404.
            var served = await IiifTiles.Served(db, zoom).Where(f => f.ArchiveItemId == item.Id).AsNoTracking()
                .Select(f => new { f.Id, f.TileGeneration }).ToListAsync(cancellationToken);
            ZoomInfo = served.ToDictionary(f => f.Id, f => $"{IiifTiles.ServiceAddress("", f.Id, f.TileGeneration)}/info.json");
            HasManifest = served.Count > 0 && item.Contribution is null;
        }

        Address = $"{Request.BaseAddress()}/items/{item.Id}";
        var identity = await profile.GetAsync();
        // Whoever made it, what it is, when it is from and who keeps it, then where to find it and when someone looked.
        Citation = string.Join(". ", new[] { item.Credit, item.Title, item.DateText, identity.Name }.Where(part => !string.IsNullOrWhiteSpace(part)))
            + $". {Address} ({localizer["accessed {0}", Dates.Day(DateTime.UtcNow)]})";
        // A title is what the link itself says already. The rest depends on what the contributor agreed to.
        var photo = item.MayTravel ? item.MediaFiles.FirstOrDefault(f => !f.IsAudio) : null;
        Preview = new LinkPreview(
            item.Title,
            item.MayTravel ? LinkPreview.Shorten(item.Description) : null,
            Address,
            photo is null ? null : $"{Request.BaseAddress()}/media/{photo.Id}/card",
            photo?.AltText ?? (photo is null ? null : item.Title),
            "article");
        return Page();
    }
}
