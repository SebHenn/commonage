using System.Net;
using System.Xml.Linq;
using Commonage.Web.Domain;
using Commonage.Web.Operations;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Commonage.Tests;

/// <summary>
/// OAI-PMH (docs/plan-m33-oai-pmh.md): a second door onto what the feed already shows, and one "not found" for everything else.
/// </summary>
[Collection(nameof(AppCollection))]
public class OaiPmhTests(CommonageAppFactory app)
{
    private static readonly XNamespace Oai = "http://www.openarchives.org/OAI/2.0/";
    private const string Published = "https://archive.example.org";

    private static async Task SettingsAsync(WebApplicationFactory<Program> archive, Action<ArchiveSettings> change)
    {
        await archive.WithDbAsync(async db =>
        {
            var settings = await db.ArchiveSettings.FirstOrDefaultAsync();
            if (settings is null)
                db.ArchiveSettings.Add(settings = new ArchiveSettings());
            change(settings);
            return await db.SaveChangesAsync();
        });
        archive.Services.GetRequiredService<ArchiveProfile>().Forget();
    }

    private static Task OnAsync(WebApplicationFactory<Program> archive) => SettingsAsync(archive, s =>
    {
        s.OfferOai = true;
        s.PublicAddress = Published;
        s.OaiContactAddress = "archive@example.org";
    });

    private static async Task<XDocument> AskAsync(HttpClient client, string query)
    {
        var response = await client.GetAsync("/oai" + query);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return XDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private static string? Error(XDocument reply) => reply.Descendants(Oai + "error").SingleOrDefault()?.Attribute("code")?.Value;

    [Fact]
    public async Task The_address_is_an_ordinary_404_until_an_admin_switches_it_on_with_both_addresses()
    {
        await using var archive = await app.NewArchiveAsync();
        using var visitor = archive.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/oai?verb=Identify")).StatusCode);

        await SettingsAsync(archive, s => { s.OfferOai = true; s.PublicAddress = Published; });
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/oai?verb=Identify")).StatusCode);

        await OnAsync(archive);
        var identify = await AskAsync(visitor, "?verb=Identify");
        Assert.Equal("archive@example.org", identify.Descendants(Oai + "adminEmail").Single().Value);
        Assert.Equal("no", identify.Descendants(Oai + "deletedRecord").Single().Value);
        Assert.Equal($"{Published}/oai", identify.Descendants(Oai + "baseURL").Single().Value);

        await SettingsAsync(archive, s => s.AllowSearchEngines = false);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync("/oai?verb=Identify")).StatusCode);
    }

    [Fact]
    public async Task A_record_exists_for_exactly_the_items_the_feed_shows_and_names_nothing_a_visitor_may_not_see()
    {
        await using var archive = await app.NewArchiveAsync();
        await OnAsync(archive);
        var now = DateTime.UtcNow;

        ArchiveItem Make(string title, Action<ArchiveItem>? change = null)
        {
            var item = new ArchiveItem
            {
                Title = TestData.Unique(title), CreatedAt = now, UpdatedAt = now, Status = ItemStatus.Published, PublishedAt = now,
                Collection = new Collection { Title = TestData.Unique(title + " collection"), CreatedAt = now },
            };
            change?.Invoke(item);
            return item;
        }
        Contribution Sender(bool sharing) => new()
        {
            ContributorName = "Erika Muster", ContributorEmail = "erika@example.org", ConsentText = "I agree",
            Rights = RightsStatement.PermissionFromRightsHolder, ConsentCoversSharing = sharing,
        };

        var shown = Make("Shown");
        var shared = Make("Shared by a contributor", i => i.Contribution = Sender(true));
        var draft = Make("Draft", i => i.Status = ItemStatus.Draft);
        var embargoed = Make("Embargoed", i => i.PublicFrom = DateOnly.FromDateTime(now).AddDays(10));
        var binned = Make("Binned", i => i.MoveToBin(now));
        var website = Make("Website only", i => i.Contribution = Sender(false));
        var items = new[] { shown, shared, draft, embargoed, binned, website };
        await archive.WithDbAsync(async db => { db.ArchiveItems.AddRange(items); return await db.SaveChangesAsync(); });

        using var visitor = archive.CreateClient();
        var feed = await visitor.GetStringAsync("/feed.xml");
        var records = new Dictionary<ArchiveItem, XDocument>();
        foreach (var item in items)
        {
            var reply = await AskAsync(visitor, $"?verb=GetRecord&metadataPrefix=oai_dc&identifier=oai:archive.example.org:{item.Id}");
            var inFeed = feed.Contains($"/items/{item.Id}<", StringComparison.Ordinal);
            if (inFeed)
                records[item] = reply;
            else
                Assert.Equal("idDoesNotExist", Error(reply));
            Assert.Equal(inFeed, Error(reply) is null);
        }

        Assert.Equal([shown, shared], records.Keys.OrderBy(i => i.Id));
        foreach (var reply in records.Values)
        {
            var text = reply.ToString();
            Assert.DoesNotContain("Erika", text);
            Assert.DoesNotContain("erika@example.org", text);
            // The identifiers follow the address an admin chose, not the one the request came with.
            Assert.Contains($"{Published}/items/", text);
        }
        Assert.Contains(shown.Title, records[shown].ToString());

        var sets = (await AskAsync(visitor, "?verb=ListSets")).ToString();
        Assert.Contains(shown.Collection.Title, sets);
        Assert.Contains(shared.Collection.Title, sets);
        foreach (var hidden in new[] { draft, embargoed, binned, website })
            Assert.DoesNotContain(hidden.Collection.Title, sets);
    }

    private static ArchiveItem Published_(string title, DateTime stamp, Collection? collection = null, Action<ArchiveItem>? change = null)
    {
        var item = new ArchiveItem
        {
            Title = title, CreatedAt = stamp, UpdatedAt = stamp, Status = ItemStatus.Published, PublishedAt = stamp,
            Collection = collection ?? new Collection { Title = TestData.Unique("Collection"), CreatedAt = stamp },
        };
        change?.Invoke(item);
        return item;
    }

    [Fact]
    public async Task A_list_in_pieces_returns_every_eligible_record_once_and_a_changed_token_is_refused()
    {
        await using var archive = await app.NewArchiveAsync();
        await OnAsync(archive);
        var start = new DateTime(2030, 1, 1, 8, 0, 0, DateTimeKind.Utc);
        var shared = new Collection { Title = TestData.Unique("Shared"), CreatedAt = start };
        // More than one page, several with the same stamp, and some that are not records at all.
        var eligible = Enumerable.Range(0, 230).Select(n => Published_($"Item {n}", start.AddHours(n / 7), shared)).ToList();
        var left = new[]
        {
            Published_("Draft", start, shared, i => i.Status = ItemStatus.Draft),
            Published_("Website only", start, shared, i => i.Contribution = new Contribution { ContributorName = "Erika", ConsentText = "I agree", Rights = RightsStatement.PermissionFromRightsHolder, ConsentCoversSharing = false }),
        };
        await archive.WithDbAsync(async db => { db.ArchiveItems.AddRange(eligible.Concat(left)); return await db.SaveChangesAsync(); });
        using var visitor = archive.CreateClient();

        var seen = new List<string>();
        var reply = await AskAsync(visitor, "?verb=ListRecords&metadataPrefix=oai_dc");
        var firstToken = reply.Descendants(Oai + "resumptionToken").Single().Value;
        while (true)
        {
            seen.AddRange(reply.Descendants(Oai + "header").Select(h => h.Element(Oai + "identifier")!.Value));
            var token = reply.Descendants(Oai + "resumptionToken").SingleOrDefault()?.Value;
            if (string.IsNullOrEmpty(token))
                break;
            reply = await AskAsync(visitor, "?verb=ListRecords&resumptionToken=" + Uri.EscapeDataString(token));
        }

        Assert.Equal(eligible.Select(i => $"oai:archive.example.org:{i.Id}").Order(), seen.Order());
        Assert.Equal(seen.Count, seen.Distinct().Count());
        // Oldest change first, so a harvester that comes back with from= misses nothing.
        Assert.Equal(eligible.OrderBy(i => i.PublishedAt).ThenBy(i => i.Id).Select(i => $"oai:archive.example.org:{i.Id}"), seen);

        Assert.Equal("badResumptionToken", Error(await AskAsync(visitor, "?verb=ListRecords&resumptionToken=" + Uri.EscapeDataString(firstToken[..^2] + "AA"))));
        Assert.Equal("badResumptionToken", Error(await AskAsync(visitor, "?verb=ListIdentifiers&resumptionToken=" + Uri.EscapeDataString(firstToken))));
        Assert.Equal("badArgument", Error(await AskAsync(visitor, "?verb=ListRecords&metadataPrefix=oai_dc&resumptionToken=" + Uri.EscapeDataString(firstToken))));
    }

    [Fact]
    public async Task Dates_and_sets_narrow_a_list_and_a_set_with_nothing_to_harvest_answers_like_one_that_does_not_exist()
    {
        await using var archive = await app.NewArchiveAsync();
        await OnAsync(archive);
        var early = new DateTime(2030, 3, 10, 8, 0, 0, DateTimeKind.Utc);
        var late = new DateTime(2030, 6, 20, 8, 0, 0, DateTimeKind.Utc);
        var photos = new Collection { Title = TestData.Unique("Photos"), CreatedAt = early };
        var letters = new Collection { Title = TestData.Unique("Letters"), CreatedAt = early };
        var secret = new Collection { Title = TestData.Unique("Only drafts"), CreatedAt = early };
        var a = Published_("Early photo", early, photos);
        var b = Published_("Late photo", late, photos);
        var c = Published_("Late letter", late, letters);
        var d = Published_("Draft", late, secret, i => i.Status = ItemStatus.Draft);
        await archive.WithDbAsync(async db => { db.ArchiveItems.AddRange(a, b, c, d); return await db.SaveChangesAsync(); });
        using var visitor = archive.CreateClient();

        async Task<string[]> Ids(string query) => (await AskAsync(visitor, "?verb=ListIdentifiers&metadataPrefix=oai_dc" + query))
            .Descendants(Oai + "identifier").Where(e => e.Parent!.Name == Oai + "header").Select(e => e.Value.Split(':')[^1]).Order().ToArray();
        string[] Expect(params ArchiveItem[] items) => items.Select(i => i.Id.ToString()).Order().ToArray();

        Assert.Equal(Expect(a, b, c), await Ids(""));
        Assert.Equal(Expect(b, c), await Ids("&from=2030-06-20"));
        Assert.Equal(Expect(a), await Ids("&until=2030-03-10"));
        Assert.Equal(Expect(a, b, c), await Ids("&until=9999-12-31"));
        Assert.Equal(Expect(b, c), await Ids("&from=2030-06-01&until=2030-06-20"));
        Assert.Equal(Expect(a, b), await Ids($"&set={photos.Id}"));

        var unknown = await AskAsync(visitor, "?verb=ListIdentifiers&metadataPrefix=oai_dc&set=999999");
        var onlyDrafts = await AskAsync(visitor, $"?verb=ListIdentifiers&metadataPrefix=oai_dc&set={secret.Id}");
        Assert.Equal("noRecordsMatch", Error(unknown));
        Assert.Equal(unknown.Descendants(Oai + "error").Single().ToString(), onlyDrafts.Descendants(Oai + "error").Single().ToString());
        Assert.Equal("badArgument", Error(await AskAsync(visitor, "?verb=ListIdentifiers&metadataPrefix=oai_dc&from=2030-06-20&until=2030-01-01")));
        Assert.Equal("badArgument", Error(await AskAsync(visitor, "?verb=ListIdentifiers&metadataPrefix=oai_dc&from=2030-06-20T10:00:00Z")));
        Assert.Equal("badArgument", Error(await AskAsync(visitor, "?verb=ListRecords")));
    }

    [Fact]
    public async Task Repeated_unknown_or_wrong_arguments_and_other_verbs_get_a_protocol_error()
    {
        await using var archive = await app.NewArchiveAsync();
        await OnAsync(archive);
        using var visitor = archive.CreateClient();

        Assert.Equal("badArgument", Error(await AskAsync(visitor, "?verb=Identify&verb=ListSets")));
        Assert.Equal("badArgument", Error(await AskAsync(visitor, "?verb=Identify&from=2020-01-01")));
        Assert.Equal("badVerb", Error(await AskAsync(visitor, "?verb=Delete")));
        Assert.Equal("cannotDisseminateFormat", Error(await AskAsync(visitor, "?verb=GetRecord&metadataPrefix=marc&identifier=oai:archive.example.org:1")));
        // A value XML cannot hold is not echoed back, and does not break the answer.
        Assert.Equal("idDoesNotExist", Error(await AskAsync(visitor, "?verb=GetRecord&metadataPrefix=oai_dc&identifier=%01oai")));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await visitor.PostAsync("/oai?verb=Identify", null)).StatusCode);
    }
}
