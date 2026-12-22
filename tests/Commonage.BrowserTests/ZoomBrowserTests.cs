using Microsoft.Playwright;

namespace Commonage.BrowserTests;

/// <summary>Zoom (M31): the button, the viewer in its dialog, and what is offered to other tools. The setting is off for every other test.</summary>
[Collection(nameof(BrowserCollection))]
public class ZoomBrowserTests(BrowserFixture app)
{
    private const string Item = "/items/1";

    [Fact]
    public async Task A_photo_zooms_in_a_dialog_that_closes_with_escape_and_gives_the_focus_back()
    {
        await app.SetZoomAsync(true, itemId: 1);
        try
        {
            var page = await app.NewPageAsync();
            var refused = new List<string>();
            page.Console += (_, message) =>
            {
                if (message.Type == "error" && !message.Text.Contains("404"))
                    refused.Add(message.Text);
            };
            await page.GotoAsync(Item);
            var button = page.Locator("button[data-zoom]").First;
            Assert.True(await button.IsVisibleAsync());

            await button.ClickAsync();
            await page.WaitForSelectorAsync("dialog[open] .openseadragon-canvas canvas");
            Assert.True(await page.Locator("dialog[open] [data-zoom-area]").IsVisibleAsync());
            Assert.False(string.IsNullOrEmpty(await page.GetAttributeAsync("[data-zoom-area]", "aria-label")));

            await page.Keyboard.PressAsync("Escape");
            Assert.Equal(0, await page.Locator("dialog[open]").CountAsync());
            Assert.True(await button.EvaluateAsync<bool>("e => document.activeElement === e"));
            // Nothing the content security policy refuses: OpenSeadragon sets styles through the script, which it allows.
            Assert.True(refused.Count == 0, string.Join("\n", refused));
        }
        finally
        {
            await app.SetZoomAsync(false);
        }
    }

    [Fact]
    public async Task Without_javascript_there_is_no_zoom_button_and_with_zoom_off_there_is_none_at_all()
    {
        await app.SetZoomAsync(true, itemId: 1);
        try
        {
            var plain = await app.NewPageAsync(javaScript: false);
            await plain.GotoAsync(Item);
            Assert.False(await plain.Locator("button[data-zoom]").First.IsVisibleAsync());
            Assert.True(await plain.Locator("img.media-preview").First.IsVisibleAsync());
        }
        finally
        {
            await app.SetZoomAsync(false);
        }

        var off = await app.NewPageAsync();
        await off.GotoAsync(Item);
        Assert.Equal(0, await off.Locator("button[data-zoom]").CountAsync());
        Assert.Equal(0, await off.Locator("a[href$='/manifest']").CountAsync());
    }

    [Fact]
    public async Task The_manifest_is_linked_and_opens_for_other_websites()
    {
        await app.SetZoomAsync(true, itemId: 1);
        try
        {
            var page = await app.NewPageAsync();
            await page.GotoAsync(Item);
            var href = await page.Locator("a[href$='/manifest']").GetAttributeAsync("href");
            Assert.Equal("/iiif/3/items/1/manifest", href);

            var response = await page.APIRequest.GetAsync(href!);
            Assert.Equal(200, response.Status);
            Assert.Equal("*", response.Headers["access-control-allow-origin"]);
        }
        finally
        {
            await app.SetZoomAsync(false);
        }
    }
}
