using System.Net;
using Commonage.Web.Audit;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Media;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Commonage.Tests;

[Collection(nameof(AppCollection))]
public class BinTests(CommonageAppFactory app)
{
    private async Task<(ArchiveItem Item, MediaFile File, HttpClient Curator)> PublishedItemWithPhotoAsync()
    {
        var item = await app.CreateContributionAsync(ItemStatus.Published);
        var curator = app.CreateClient();
        await Browser.LogInAsCuratorAsync(curator);
        await Browser.UploadAsync(curator, $"/Admin/Items/Edit/{item.Id}", "Upload", "flood.jpg", TestData.Photo);
        var file = await app.WithDbAsync(db => db.MediaFiles.SingleAsync(f => f.ArchiveItemId == item.Id));
        return (item, file, curator);
    }

    private static string ItemPage(ArchiveItem item) => $"/Admin/Items/Edit/{item.Id}";

    private Task<ArchiveItem?> FindEvenInBinAsync(int id) =>
        app.WithDbAsync(db => db.ArchiveItems.IgnoreQueryFilters().FirstOrDefaultAsync(i => i.Id == id));

    [Fact]
    public async Task An_item_in_the_bin_is_gone_from_everywhere_until_it_is_restored()
    {
        var (item, _, curator) = await PublishedItemWithPhotoAsync();
        using (curator)
        using (var visitor = app.CreateClient())
        {
            await Browser.PostFormAsync(curator, $"{ItemPage(item)}?handler=Delete", new(), ItemPage(item));

            Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/items/{item.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/collections/{item.CollectionId}")).StatusCode);
            Assert.DoesNotContain(item.Title, await curator.GetStringAsync("/Admin"));
            Assert.Contains(item.Title, await curator.GetStringAsync("/Admin/Bin"));
            var opened = await curator.GetAsync(ItemPage(item));
            Assert.EndsWith("/Admin/Bin", opened.RequestMessage!.RequestUri!.AbsolutePath);

            await Browser.PostFormAsync(curator, $"/Admin/Bin?handler=RestoreItem&id={item.Id}", new(), "/Admin/Bin");

            Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"/items/{item.Id}")).StatusCode);
            Assert.DoesNotContain(item.Title, await curator.GetStringAsync("/Admin/Bin"));
        }
    }

    [Fact]
    public async Task The_photos_of_an_item_in_the_bin_are_not_public_but_their_files_stay()
    {
        var (item, file, curator) = await PublishedItemWithPhotoAsync();
        using (curator)
        using (var visitor = app.CreateClient())
        {
            await Browser.PostFormAsync(curator, $"{ItemPage(item)}?handler=Delete", new(), ItemPage(item));

            Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync($"/media/{file.Id}/preview")).StatusCode);
            using var original = await curator.GetAsync($"/admin/media/{file.Id}/original");
            Assert.Equal(TestData.Photo, await original.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task Deleting_from_the_bin_removes_the_item_and_its_files_for_good()
    {
        var (item, file, curator) = await PublishedItemWithPhotoAsync();
        using (curator)
        {
            await Browser.PostFormAsync(curator, $"{ItemPage(item)}?handler=Delete", new(), ItemPage(item));
            await Browser.PostFormAsync(curator, $"/Admin/Bin?handler=DeleteItem&id={item.Id}", new(), "/Admin/Bin");
        }

        Assert.Null(await FindEvenInBinAsync(item.Id));
        Assert.False(await app.WithDbAsync(db => db.Contributions.IgnoreQueryFilters().AnyAsync(c => c.ArchiveItemId == item.Id)));
        var storage = app.Services.GetRequiredService<IFileStorage>();
        Assert.Throws<FileNotFoundException>(() => storage.OpenRead(file.OriginalKey));
    }

    [Fact]
    public async Task Without_JavaScript_a_form_that_asks_first_deletes_nothing_until_it_is_confirmed()
    {
        var (item, _, curator) = await PublishedItemWithPhotoAsync();
        using (curator)
        {
            await Browser.PostFormAsync(curator, $"{ItemPage(item)}?handler=Delete", new(), ItemPage(item));
            var url = $"/Admin/Bin?handler=DeleteItem&id={item.Id}";
            Assert.Contains("name=\"confirm-question\"", await curator.GetStringAsync("/Admin/Bin"));

            var asked = await Browser.PostFormAsync(curator, url, new() { ["confirm-question"] = "Delete for good?" }, "/Admin/Bin");
            Assert.Contains("Delete for good?", await asked.Content.ReadAsStringAsync());
            Assert.NotNull(await FindEvenInBinAsync(item.Id));

            await Browser.PostFormAsync(curator, url, new() { ["confirm-question"] = "Delete for good?", ["confirmed"] = "true" }, "/Admin/Bin");
            Assert.Null(await FindEvenInBinAsync(item.Id));
        }
    }

    [Fact]
    public async Task A_photo_in_the_bin_leaves_the_public_page_and_can_come_back()
    {
        var (item, file, curator) = await PublishedItemWithPhotoAsync();
        using (curator)
        {
            await Browser.PostFormAsync(curator, $"{ItemPage(item)}?handler=DeleteMedia&mediaFileId={file.Id}", new(), ItemPage(item));

            Assert.Null(await app.WithDbAsync(db => db.MediaFiles.FirstOrDefaultAsync(f => f.Id == file.Id)));
            Assert.Contains(file.OriginalFileName, await curator.GetStringAsync("/Admin/Bin"));
            Assert.DoesNotContain("flood.jpg", await curator.GetStringAsync(ItemPage(item)));

            await Browser.PostFormAsync(curator, $"/Admin/Bin?handler=RestorePhoto&id={file.Id}", new(), "/Admin/Bin");

            Assert.NotNull(await app.WithDbAsync(db => db.MediaFiles.FirstOrDefaultAsync(f => f.Id == file.Id)));
            Assert.Contains("flood.jpg", await curator.GetStringAsync(ItemPage(item)));
        }
    }

    [Fact]
    public async Task Only_what_has_been_in_the_bin_long_enough_is_deleted_by_itself()
    {
        var (expired, expiredFile, curator) = await PublishedItemWithPhotoAsync();
        curator.Dispose();
        var recent = await app.CreateContributionAsync(ItemStatus.Draft);
        await app.WithDbAsync(async db =>
        {
            var now = DateTime.UtcNow;
            (await db.ArchiveItems.SingleAsync(i => i.Id == expired.Id)).MoveToBin(now.AddDays(-ArchiveBin.RetentionDays - 1));
            (await db.ArchiveItems.SingleAsync(i => i.Id == recent.Id)).MoveToBin(now.AddDays(-ArchiveBin.RetentionDays + 1));
            return await db.SaveChangesAsync();
        });

        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ArchiveBin>().PurgeExpiredAsync();

        Assert.Null(await FindEvenInBinAsync(expired.Id));
        Assert.NotNull(await FindEvenInBinAsync(recent.Id));
        var storage = app.Services.GetRequiredService<IFileStorage>();
        Assert.Throws<FileNotFoundException>(() => storage.OpenRead(expiredFile.OriginalKey));
        var entry = await app.WithDbAsync(db => db.AuditEntries.SingleAsync(e => e.Subject == expired.Title && e.Action == AuditAction.ItemPurged));
        Assert.Null(entry.UserName);

        using var admin = app.CreateClient();
        await Browser.LogInAsCuratorAsync(admin);
        var log = await admin.GetStringAsync("/Admin/Activity?p=1");
        Assert.Contains("Automatic", log);
    }

    [Fact]
    public async Task A_personal_data_search_also_finds_items_in_the_bin()
    {
        var name = TestData.Unique("Binned Person");
        var item = await app.CreateContributionAsync(ItemStatus.Draft, name: name);
        using var curator = app.CreateClient();
        await Browser.LogInAsCuratorAsync(curator);
        await Browser.PostFormAsync(curator, $"{ItemPage(item)}?handler=Delete", new(), ItemPage(item));

        var found = await curator.GetStringAsync($"/Admin/Contributors?q={Uri.EscapeDataString(name)}");

        Assert.Contains(item.Title, found);
        Assert.Contains("In the bin", found);
    }

    [Fact]
    public async Task A_personal_data_search_finds_photographers_and_authors()
    {
        var item = await app.CreateContributionAsync(ItemStatus.Draft);
        var holder = TestData.Unique("Photographer");
        await app.WithDbAsync(async db =>
        {
            (await db.Contributions.SingleAsync(c => c.ArchiveItemId == item.Id)).RightsHolder = holder;
            return await db.SaveChangesAsync();
        });
        using var curator = app.CreateClient();
        await Browser.LogInAsCuratorAsync(curator);

        var found = await curator.GetStringAsync($"/Admin/Contributors?q={Uri.EscapeDataString(holder)}");

        Assert.Contains(item.Title, found);
    }

    [Fact]
    public async Task A_personal_data_search_also_finds_a_name_in_texts_captions_stories_biographies_notes_and_earlier_versions()
    {
        var name = TestData.Unique("Aunt Margarete");
        var (captioned, file, curator) = await PublishedItemWithPhotoAsync();
        using (curator)
        {
            var now = DateTime.UtcNow;
            var edited = await app.CreateContributionAsync(ItemStatus.Draft);
            var noted = await app.CreateContributionAsync(ItemStatus.Draft);
            var storyTitle = TestData.Unique("Story about people");
            var personName = TestData.Unique("Someone else");
            await app.WithDbAsync(async db =>
            {
                (await db.MediaFiles.IgnoreQueryFilters().SingleAsync(f => f.Id == file.Id)).Caption = $"Our {name} at the mill";
                db.ItemRevisions.Add(new ItemRevision { ArchiveItemId = edited.Id, At = now, Field = RevisionField.Description, OldValue = $"Taken by {name}" });
                db.VisitorNotes.Add(new VisitorNote { ArchiveItemId = noted.Id, Message = $"That is {name}, I am sure", ReceivedAt = now });
                var story = new Story { Title = storyTitle };
                story.MoveToBin(now);
                story.Blocks.Add(new StoryBlock { Kind = StoryBlockKind.Text, Text = $"{name} came in 1950" });
                db.Stories.Add(story);
                db.People.Add(new Person { Name = personName, Biography = $"Sister of {name}", CreatedAt = now, UpdatedAt = now });
                return await db.SaveChangesAsync();
            });

            var found = await curator.GetStringAsync($"/Admin/Contributors?q={Uri.EscapeDataString(name)}");

            Assert.Contains(captioned.Title, found);
            Assert.Contains(edited.Title, found);
            Assert.Contains(noted.Title, found);
            Assert.Contains(storyTitle, found);
            Assert.Contains(personName, found);
        }
    }

    [Fact]
    public async Task An_item_restored_while_the_purge_was_about_to_delete_it_keeps_its_files()
    {
        var (item, file, curator) = await PublishedItemWithPhotoAsync();
        using (curator)
        {
            await Browser.PostFormAsync(curator, $"{ItemPage(item)}?handler=Delete", new(), ItemPage(item));
            using var purgeScope = app.Services.CreateScope();
            var db = purgeScope.ServiceProvider.GetRequiredService<CommonageDbContext>();
            var loaded = await db.BinnedItems.Include(i => i.MediaFiles).SingleAsync(i => i.Id == item.Id);
            // A curator restores it after the purge has loaded it and before it deletes it.
            await Browser.PostFormAsync(curator, $"/Admin/Bin?handler=RestoreItem&id={item.Id}", new(), "/Admin/Bin");

            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                purgeScope.ServiceProvider.GetRequiredService<ArchiveBin>().DeleteItemAsync(loaded, AuditAction.ItemPurged));

            var original = await curator.GetAsync($"/admin/media/{file.Id}/original");
            Assert.Equal(HttpStatusCode.OK, original.StatusCode);
            Assert.NotEmpty(await original.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public async Task A_pdf_read_while_its_item_was_in_the_bin_is_searchable_once_the_item_is_restored()
    {
        var (item, file, curator) = await PublishedItemWithPhotoAsync();
        using (curator)
        {
            await Browser.PostFormAsync(curator, $"{ItemPage(item)}?handler=Delete", new(), ItemPage(item));
            // The background reading finished meanwhile: its text is on the file, but the item's search text skipped it.
            await app.WithDbAsync(db => db.MediaFiles.IgnoreQueryFilters().Where(f => f.Id == file.Id).ExecuteUpdateAsync(set => set
                .SetProperty(f => f.ContentType, "application/pdf").SetProperty(f => f.Status, ProcessingStatus.Ready).SetProperty(f => f.ExtractedText, "minutes of the harbour meeting")));

            await Browser.PostFormAsync(curator, $"/Admin/Bin?handler=RestoreItem&id={item.Id}", new(), "/Admin/Bin");

            Assert.Equal("minutes of the harbour meeting", await app.WithDbAsync(db => db.ItemFileTexts.Where(t => t.ArchiveItemId == item.Id).Select(t => t.Text).SingleAsync()));
        }
    }

    [Fact]
    public async Task A_visitor_cannot_open_the_bin()
    {
        using var visitor = app.CreateClient();

        var response = await visitor.GetAsync("/Admin/Bin");

        Assert.Contains("/Account/Login", response.RequestMessage!.RequestUri!.AbsolutePath);
    }

    private static async Task<HttpResponseMessage> PostSelectedAsync(HttpClient curator, string handler, string kind, IEnumerable<int> ids, bool confirmed = false)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("__RequestVerificationToken", await Browser.GetAntiforgeryTokenAsync(curator, "/Admin/Bin")),
            new("kind", kind),
        };
        fields.AddRange(ids.Select(id => new KeyValuePair<string, string>("ids", id.ToString())));
        if (confirmed)
            fields.Add(new("confirmed", "true"));
        return await curator.PostAsync($"/Admin/Bin?handler={handler}", new FormUrlEncodedContent(fields));
    }

    [Fact]
    public async Task Several_items_are_restored_together_and_deleted_for_good_only_after_the_question()
    {
        var first = await app.CreateContributionAsync(ItemStatus.Published);
        var second = await app.CreateContributionAsync(ItemStatus.Published);
        var kept = await app.CreateContributionAsync(ItemStatus.Published);
        var live = await app.CreateContributionAsync(ItemStatus.Published);
        using var curator = app.CreateClient();
        await Browser.LogInAsCuratorAsync(curator);
        foreach (var item in new[] { first, second, kept })
            await Browser.PostFormAsync(curator, $"{ItemPage(item)}?handler=Delete", new(), ItemPage(item));

        var restored = await PostSelectedAsync(curator, "RestoreSelected", "items", [first.Id, second.Id]);

        Assert.Contains("2 items are restored", await restored.Content.ReadAsStringAsync());
        Assert.Null((await FindEvenInBinAsync(first.Id))!.DeletedAt);
        Assert.Null((await FindEvenInBinAsync(second.Id))!.DeletedAt);
        Assert.NotNull((await FindEvenInBinAsync(kept.Id))!.DeletedAt);

        await Browser.PostFormAsync(curator, $"{ItemPage(first)}?handler=Delete", new(), ItemPage(first));
        var asked = await PostSelectedAsync(curator, "DeleteSelected", "items", [first.Id, kept.Id]);

        var question = await asked.Content.ReadAsStringAsync();
        Assert.Contains("Delete 2 items for good?", question);
        Assert.Contains(kept.Title, question);
        Assert.NotNull(await FindEvenInBinAsync(first.Id));
        Assert.NotNull(await FindEvenInBinAsync(kept.Id));

        // A stale or forged list that names an item which is not in the bin must not touch it.
        await PostSelectedAsync(curator, "DeleteSelected", "items", [first.Id, kept.Id, live.Id], confirmed: true);

        Assert.Null(await FindEvenInBinAsync(first.Id));
        Assert.Null(await FindEvenInBinAsync(kept.Id));
        Assert.NotNull(await FindEvenInBinAsync(second.Id));
        Assert.Null((await FindEvenInBinAsync(live.Id))!.DeletedAt);
    }
}
