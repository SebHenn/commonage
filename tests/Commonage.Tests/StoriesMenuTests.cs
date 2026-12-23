using Commonage.Web.Domain;
using Microsoft.EntityFrameworkCore;

namespace Commonage.Tests;

/// <summary>The main menu names Stories only once visitors can read one, so a draft story leaves no trace on the public pages.</summary>
[Collection(nameof(AppCollection))]
public class StoriesMenuTests(CommonageAppFactory app)
{
    [Fact]
    public async Task The_menu_links_to_stories_only_when_a_story_is_published()
    {
        await using var archive = await app.NewArchiveAsync();
        using var visitor = archive.CreateClient();
        var id = await archive.WithDbAsync(async db =>
        {
            var story = new Story { Title = "Menu test story", Summary = "Summary", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
            story.Blocks.Add(new StoryBlock { Position = 0, Kind = StoryBlockKind.Text, Text = "Some text" });
            db.Stories.Add(story);
            await db.SaveChangesAsync();
            return story.Id;
        });

        Assert.DoesNotContain("href=\"/stories\"", await visitor.GetStringAsync("/search"));

        await archive.WithDbAsync(async db =>
        {
            var story = await db.Stories.SingleAsync(s => s.Id == id);
            story.Publish(DateTime.UtcNow);
            return await db.SaveChangesAsync();
        });

        Assert.Contains("href=\"/stories\"", await visitor.GetStringAsync("/search"));
    }
}
