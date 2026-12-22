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
