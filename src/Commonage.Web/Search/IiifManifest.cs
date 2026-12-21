using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Media;
using Commonage.Web.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Commonage.Web.Search;

/// <summary>One photo as a manifest shows it. Built from a served file and holding nothing else of it.</summary>
public sealed record IiifCanvas(int MediaId, int Generation, int Width, int Height, string? AltText, string? Caption);

/// <summary>
/// <c>/iiif/3/items/{id}/manifest</c> (IIIF Presentation API 3.0), for other archives' and researchers' viewers, see
/// docs/plan-m31-iiif.md. Only for items curators made: what a contributor sent in is shown on this website, and their agreement
/// does not reach other viewers. Made per request from <see cref="PublicItemRecord"/> and <see cref="IiifCanvas"/>, never from an
/// entity, and the same for every reader, so it can be cached: interface texts come in every language of the interface.
/// </summary>
public static class IiifManifest
{
    private const string ContentType = "application/ld+json;profile=\"http://iiif.io/api/presentation/3/context.json\"";

    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    public static void MapIiifManifests(this WebApplication app) => app.MapGet("/iiif/3/items/{id:int}/manifest", ServeAsync);

    private static async Task<IResult> ServeAsync(
        int id, HttpContext context, CommonageDbContext db, ArchiveProfile profile, SupportedLanguages languages,
        IStringLocalizerFactory localizers, CancellationToken cancellationToken)
    {
        var identity = await profile.GetAsync();
        if (!identity.OfferIiif)
            return Results.NotFound();

        // "No contribution" is part of the query: MayTravel of an item whose contribution was not loaded would be true.
        var item = await db.VisibleItems
            .Where(i => i.MediaLevel == MediaLevel.Everything && i.Contribution == null)
            .Include(i => i.Collection)
            .Include(i => i.Tags)
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (item is null)
            return Results.NotFound();

        var files = await IiifTiles.Served(db, identity)
            .Where(f => f.ArchiveItemId == id)
            .OrderBy(f => f.Position).ThenBy(f => f.Id)
            .AsNoTracking()
            .ToListAsync(cancellationToken);
        if (files.Count == 0)
            return Results.NotFound();

        var baseAddress = context.Request.BaseAddress();
        var record = PublicItemRecord.From(item, files, identity, baseAddress, await VisiblePeople.DeceasedOfItemAsync(db, id, cancellationToken));
        var canvases = files.Select(f => new IiifCanvas(f.Id, f.TileGeneration, f.TileWidth!.Value, f.TileHeight!.Value, f.AltText, f.Caption)).ToList();
        var manifest = From($"{baseAddress}/iiif/3/items/{id}/manifest", record, item.RightsUri, canvases, identity, baseAddress,
            languages.Codes, localizers.Create(typeof(SharedResource)));

        context.Response.Headers.CacheControl = "public, max-age=600";
        context.Response.Headers.AccessControlAllowOrigin = "*";
        // No ETag or Last-Modified, as for the JSON: the time of an edit could be one made during an embargo.
        return Results.Bytes(JsonSerializer.SerializeToUtf8Bytes(manifest, Options), ContentType);
    }

    /// <param name="ownRights">The statement set on the item itself. The record's may be the archive's default, which is not claimed here.</param>
    private static JsonObject From(
        string address, PublicItemRecord record, string? ownRights, IReadOnlyList<IiifCanvas> canvases, ArchiveIdentity identity,
        string baseAddress, IReadOnlyList<string> languages, IStringLocalizer localizer)
    {
        var material = identity.MaterialLanguage ?? "none";

        JsonObject InEveryLanguage(Func<string> text)
        {
            var (culture, ui) = (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture);
            var map = new JsonObject();
            try
            {
                foreach (var language in languages)
                {
                    CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(language);
                    map[language] = new JsonArray(text());
                }
            }
            finally
            {
                (CultureInfo.CurrentCulture, CultureInfo.CurrentUICulture) = (culture, ui);
            }
            return map;
        }

        JsonObject Material(params IEnumerable<string> values) => new() { [material] = Strings(values) };

        // The archive's name in each language someone wrote it in, never the reader's: the answer is cached for everyone.
        JsonObject ArchiveName()
        {
            var names = identity.AllTexts(ArchiveTextKind.Name);
            if (names.Count == 0)
                return new JsonObject { ["none"] = new JsonArray(ArchiveIdentity.SoftwareName) };
            var map = new JsonObject();
            foreach (var (language, text) in names)
                map[language] = new JsonArray(text);
            return map;
        }

        var metadata = new JsonArray();
        void Row(Func<string> label, JsonObject value) => metadata.Add(new JsonObject { ["label"] = InEveryLanguage(label), ["value"] = value });
        if (record.DateText is not null)
            Row(() => localizer["Date"], Material(record.DateText));
        Row(() => localizer["Collection"], Material(record.Collection));
        if (record.Credit is not null)
            Row(() => localizer["Credit"], Material(record.Credit));
        if (record.Subjects.Count > 0)
            Row(() => localizer["Subjects"], Material(record.Subjects));
        if (record.DeceasedPeople.Count > 0)
            Row(() => localizer["People"], Material(record.DeceasedPeople));
        Row(() => localizer["May I reuse this?"], InEveryLanguage(() => RightsOptions.LabelOrAsk(localizer, record.Rights)));

        var home = $"{baseAddress}/";
        var homepage = new JsonObject
        {
            ["id"] = record.Identifier,
            ["type"] = "Text",
            ["label"] = Material(record.Title),
            ["format"] = "text/html",
        };
        if (identity.MaterialLanguage is { } spoken)
            homepage["language"] = new JsonArray(spoken);

        var manifest = new JsonObject
        {
            ["@context"] = "http://iiif.io/api/presentation/3/context.json",
            ["id"] = address,
            ["type"] = "Manifest",
            ["label"] = Material(record.Title),
        };
        if (record.Description is not null)
            manifest["summary"] = Material(record.Description);
        manifest["metadata"] = metadata;
        // IIIF names Creative Commons statements by their http addresses; rightsstatements.org ones are http already.
        if (ownRights is not null && RightsOptions.IsKnown(ownRights))
            manifest["rights"] = ownRights.Replace("https://creativecommons.org/", "http://creativecommons.org/", StringComparison.Ordinal);
        manifest["requiredStatement"] = record.Credit is not null
            ? new JsonObject { ["label"] = InEveryLanguage(() => localizer["Credit"]), ["value"] = Material(record.Credit) }
            : new JsonObject { ["label"] = InEveryLanguage(() => localizer["Source"]), ["value"] = ArchiveName() };
        manifest["provider"] = new JsonArray(new JsonObject
        {
            ["id"] = home,
            ["type"] = "Agent",
            ["label"] = ArchiveName(),
            ["homepage"] = new JsonArray(new JsonObject { ["id"] = home, ["type"] = "Text", ["label"] = ArchiveName(), ["format"] = "text/html" }),
        });
        manifest["homepage"] = new JsonArray(homepage);
        manifest["seeAlso"] = new JsonArray(new JsonObject { ["id"] = record.JsonAddress, ["type"] = "Dataset", ["format"] = "application/json" });
        manifest["thumbnail"] = Thumbnail(baseAddress, canvases[0].MediaId);

        var items = new JsonArray();
        for (var index = 0; index < canvases.Count; index++)
        {
            var photo = canvases[index];
            var number = index + 1;
            var canvas = $"{address}#canvas-{photo.MediaId}";
            var service = IiifTiles.ServiceAddress(baseAddress, photo.MediaId, photo.Generation);
            var page = new JsonObject
            {
                ["id"] = canvas,
                ["type"] = "Canvas",
                ["label"] = photo.Caption is not null ? Material(photo.Caption) : InEveryLanguage(() => localizer["Photo {0} of {1}", number, canvases.Count]),
            };
            if (photo.AltText is not null)
                page["summary"] = Material(photo.AltText);
            page["width"] = photo.Width;
            page["height"] = photo.Height;
            page["thumbnail"] = Thumbnail(baseAddress, photo.MediaId);
            page["items"] = new JsonArray(new JsonObject
            {
                ["id"] = $"{address}#page-{photo.MediaId}",
                ["type"] = "AnnotationPage",
                ["items"] = new JsonArray(new JsonObject
                {
                    ["id"] = $"{address}#image-{photo.MediaId}",
                    ["type"] = "Annotation",
                    ["motivation"] = "painting",
                    ["target"] = canvas,
                    ["body"] = new JsonObject
                    {
                        ["id"] = $"{service}/full/max/0/default.jpg",
                        ["type"] = "Image",
                        ["format"] = "image/jpeg",
                        ["width"] = photo.Width,
                        ["height"] = photo.Height,
                        ["service"] = new JsonArray(new JsonObject { ["id"] = service, ["type"] = "ImageService3", ["profile"] = "level0" }),
                    },
                }),
            });
            items.Add(page);
        }
        manifest["items"] = items;
        return manifest;
    }

    private static JsonArray Strings(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());

    private static JsonArray Thumbnail(string baseAddress, int mediaId) => new(new JsonObject
    {
        ["id"] = $"{baseAddress}/media/{mediaId}/thumbnail",
        ["type"] = "Image",
        ["format"] = "image/jpeg",
    });
}
