using System.Text.RegularExpressions;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Commonage.Web.Pages.Contribute;

/// <summary>
/// What a contributor sees after sending. The reference is in the address, so a reload, a bookmark and a screenshot keep it.
/// With it, and the link it was sent through, the page names the title and the number of photos: nothing else, never the name,
/// the email address or the status. A reference that is not found looks like any other, so a made-up one tells nothing.
/// </summary>
public partial class ThanksModel(CommonageDbContext db, TimeProvider time) : PageModel
{
    public string Token { get; private set; } = "";

    /// <summary>The reference in the address, if it has the form of one. Only echoed, so it says nothing about whether it exists.</summary>
    public string? Reference { get; private set; }

    /// <summary>The title and the photos of what was sent, if the reference and the link belong together.</summary>
    public string? Title { get; private set; }
    public int PhotoCount { get; private set; }

    /// <summary>How long after sending the page still names what was sent: long enough for a reload, not for looking things up later.</summary>
    private static readonly TimeSpan NamesWhatWasSentFor = TimeSpan.FromHours(1);

    public async Task<IActionResult> OnGetAsync(string token)
    {
        // From the address only: the same name in the query string must not reach it, as the rate limit looks at the address.
        var reference = RouteData.Values["reference"] as string;
        var typed = ContributionLink.AsTyped(token);
        if (!await db.ContributionLinks.AnyAsync(l => (l.Token == token || l.Token == typed) && l.IsActive))
            return NotFound();

        Token = token;
        // The address holds a reference that is as good as a password for its title: never cached, never for search engines.
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Robots-Tag"] = "noindex";

        reference = reference?.Trim().ToUpperInvariant();
        if (reference is null || !ReferenceForm().IsMatch(reference))
            return Page();

        Reference = reference;
        var since = time.GetUtcNow().UtcDateTime - NamesWhatWasSentFor;
        // Only while it waits for a curator: once it is decided, or after the hour, the page is like one for an unknown reference.
        var found = await db.Contributions
            .Where(c => c.ReferenceCode == reference && (c.ContributionLink!.Token == token || c.ContributionLink.Token == typed)
                && c.SubmittedAt > since && c.ArchiveItem.Status == ItemStatus.Submitted)
            .Select(c => new { c.ArchiveItem.Title, Photos = c.ArchiveItem.MediaFiles.Count })
            .FirstOrDefaultAsync();
        if (found is not null)
        {
            Title = found.Title;
            PhotoCount = found.Photos;
        }
        return Page();
    }

    [GeneratedRegex("^[2-9A-Z]{4}-[2-9A-Z]{4}$")]
    private static partial Regex ReferenceForm();
}
