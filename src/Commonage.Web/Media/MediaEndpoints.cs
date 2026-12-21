using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Identity;
using Commonage.Web.Operations;
using Commonage.Web.Search;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Net.Http.Headers;

namespace Commonage.Web.Media;

/// <summary>
/// Every file goes through these endpoints; the storage directory is never exposed as static files.
/// Visitors get previews of published items only. Curators get everything, including originals.
/// </summary>
public static class MediaEndpoints
{
    private const int MaxStatusQuestions = 200;
    private const string VariantPattern = "{variant:regex(^(preview|thumbnail|card|large)$)}";

    public static void MapMediaEndpoints(this WebApplication app)
    {
        app.MapGet($"/media/{{id:int}}/{VariantPattern}", ServePublicDerivativeAsync);
        app.MapGet("/media/{id:int}/page/{page:int}", ServePublicPageAsync);
        app.MapGet("/media/{id:int}/audio", ServePublicAudioAsync);

        // Pictures made for the screen and the state of their making are for everyone who may describe items. The original, which
        // may hold what the pictures do not, is for curators.
        var describers = app.MapGroup("/admin/media").RequireAuthorization(Policies.Describe);
        describers.MapGet($"/{{id:int}}/{VariantPattern}", ServeDerivativeAsync);
        describers.MapGet("/{id:int}/page/{page:int}", ServePageAsync);
        describers.MapGet("/{id:int}/audio", ServeAudioAsync);
        describers.MapGet("/status", PreviewStatusAsync);
        app.MapGroup("/admin/media").RequireAuthorization(Policies.ManageArchive).MapGet("/{id:int}/original", ServeOriginalAsync);
    }

    private const string IiifImage = "/iiif/3/images/{id:int}-{gen:int}";
    private const string ImageInfoType = "application/ld+json;profile=\"http://iiif.io/api/image/3/context.json\"";

    /// <summary>
    /// The zoom pictures (IIIF Image API 3.0, level 0), see docs/plan-m31-iiif.md. They show nothing <c>/media</c> does not: every
    /// answer asks <see cref="IiifTiles.Served"/> again, and everything that is not served is the same "not found".
    /// </summary>
    public static void MapIiifImages(this WebApplication app)
    {
        app.MapGet(IiifImage, ServeImageServiceAsync);
        app.MapGet(IiifImage + "/info.json", ServeImageInfoAsync);
        app.MapGet(IiifImage + "/{region}/{size}/0/default.jpg", ServeTileAsync);
    }

    private sealed record ZoomPhoto(MediaFile File, bool Curated, TileLayout Layout)
    {
        /// <summary>
        /// Changes with every cut and with what the tiles were cut from, so one address never stands for two bodies. A hash, because
        /// the time of the cut could be one during an embargo: tiles are cut before their day.
        /// </summary>
        public EntityTagHeaderValue Tag(string part)
        {
            var made = $"{File.Id}-{File.TileGeneration}-{(int)File.TileSource}-{File.TileSourceVersion}-{File.TilesCutAt}-{part}";
            return new($"\"{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(made)), 0, 16)}\"");
        }
    }

    private static async Task<ZoomPhoto?> FindZoomPhotoAsync(int id, int generation, CommonageDbContext db, ArchiveProfile profile, CancellationToken cancellationToken)
    {
        var identity = await profile.GetAsync();
        if (!identity.OfferIiif)
            return null;
        // Whether a contributor sent it in is asked in the query: an entity whose contribution was not loaded would say "no".
        var found = await IiifTiles.Served(db, identity)
            .Where(f => f.Id == id && f.TileGeneration == generation)
            .Select(f => new { File = f, Curated = f.ArchiveItem.Contribution == null })
            .AsNoTracking()
            .FirstOrDefaultAsync(cancellationToken);
        if (found is null)
            return null;
        var file = found.File;
        (int, int)? preview = file.TileSource == TileSource.Large && file.PreviewWidth is { } width && file.PreviewHeight is { } height
            ? (width, height) : null;
        return new ZoomPhoto(file, found.Curated, new TileLayout(file.TileWidth!.Value, file.TileHeight!.Value, preview));
    }

    /// <summary>The headers of an answer that is served. Before the entity tag is compared, so that "not changed" has them too.</summary>
    private static void Offer(HttpContext context, bool curated)
    {
        context.Response.Headers.CacheControl = "public, max-age=600";
        // Only what curators made is offered to other sites' viewers. A contributor agreed to this website, not to that.
        if (curated)
            context.Response.Headers.AccessControlAllowOrigin = "*";
    }

    private static async Task<IResult> ServeImageServiceAsync(
        int id, int gen, CommonageDbContext db, ArchiveProfile profile, HttpContext context, CancellationToken cancellationToken)
    {
        if (await FindZoomPhotoAsync(id, gen, db, profile, cancellationToken) is not { } photo)
            return Results.NotFound();

        Offer(context, photo.Curated);
        // A path without the host: it holds behind any proxy, with or without a slash at the end of the request.
        context.Response.Headers.Location = $"{context.Request.PathBase}/iiif/3/images/{id}-{gen}/info.json";
        return Results.StatusCode(StatusCodes.Status303SeeOther);
    }

    private static async Task<IResult> ServeImageInfoAsync(
        int id, int gen, CommonageDbContext db, ArchiveProfile profile, HttpContext context, CancellationToken cancellationToken)
    {
        if (await FindZoomPhotoAsync(id, gen, db, profile, cancellationToken) is not { } photo)
            return Results.NotFound();

        var info = new Dictionary<string, object>
        {
            ["@context"] = "http://iiif.io/api/image/3/context.json",
            ["id"] = IiifTiles.ServiceAddress(context.Request.BaseAddress(), id, gen),
            ["type"] = "ImageService3",
            ["protocol"] = "http://iiif.io/api/image",
            ["profile"] = "level0",
            ["width"] = photo.Layout.Width,
            ["height"] = photo.Layout.Height,
            ["sizes"] = photo.Layout.Sizes().Select(s => new { width = s.Width, height = s.Height }),
            ["tiles"] = new[] { new { width = TileLayout.TileSize, scaleFactors = photo.Layout.ScaleFactors } },
            ["preferredFormats"] = new[] { "jpg" },
        };
        Offer(context, photo.Curated);
        return Results.Bytes(JsonSerializer.SerializeToUtf8Bytes(info), ImageInfoType, entityTag: photo.Tag("info"));
    }

    private static async Task<IResult> ServeTileAsync(
        int id, int gen, string region, string size, CommonageDbContext db, IFileStorage storage, ArchiveProfile profile,
        HttpContext context, CancellationToken cancellationToken)
    {
        if (await FindZoomPhotoAsync(id, gen, db, profile, cancellationToken) is not { } photo
            || photo.Layout.Resolve(region, size, "0", "default.jpg") is not { } request)
            return Results.NotFound();

        var file = photo.File;
        var (key, part) = request.Kind switch
        {
            TileRequestKind.Tile => (file.TileFolder(gen) + TileLayout.TileName(request.Scale, request.Column, request.Row),
                $"{request.Scale}-{request.Column}-{request.Row}"),
            TileRequestKind.Preview => (file.PreviewKey, "preview"),
            _ => (file.TileSource == TileSource.Large ? file.LargeKey : file.PreviewKey, "full"),
        };
        Stream picture;
        try
        {
            picture = storage.OpenRead(key);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return Results.NotFound();
        }

        Offer(context, photo.Curated);
        return Results.Stream(picture, "image/jpeg", entityTag: photo.Tag(part));
    }

    /// <summary>Which previews are done, so a page can show them without a reload, and how many the archive still has to make.</summary>
    private static async Task<IResult> PreviewStatusAsync(string? ids, CommonageDbContext db, IStringLocalizer<SharedResource> localizer)
    {
        var wanted = (ids ?? "").Split(',').Take(MaxStatusQuestions).Select(id => int.TryParse(id, out var number) ? number : 0).Where(id => id > 0).ToList();
        var files = await db.MediaFiles
            .Where(f => wanted.Contains(f.Id))
            .Select(f => new { f.Id, f.Status, Turning = f.Rotation != f.RenderedRotation, Audio = f.ContentType.StartsWith("audio/") })
            .ToListAsync();
        var waiting = await db.MediaFiles.CountAsync(f => f.Status == ProcessingStatus.Pending || (f.Status == ProcessingStatus.Ready && f.Rotation != f.RenderedRotation));
        return Results.Json(new
        {
            ready = files.Where(f => f.Status == ProcessingStatus.Ready && !f.Turning).Select(f => f.Id),
            audio = files.Where(f => f.Audio).Select(f => f.Id),
            failed = files.Where(f => f.Status == ProcessingStatus.Failed).Select(f => f.Id),
            waiting = files.Where(f => f.Status == ProcessingStatus.Pending || (f.Status == ProcessingStatus.Ready && f.Turning)).Select(f => f.Id),
            message = waiting == 0 ? "" : localizer["Previews still to be created: {0}", waiting].Value,
        });
    }

    private static async Task<IResult> ServePublicDerivativeAsync(
        int id, string variant, CommonageDbContext db, IFileStorage storage, ArchiveProfile profile, HttpContext context)
    {
        var file = await db.VisibleMedia
            .FirstOrDefaultAsync(f => f.Id == id && f.Status == ProcessingStatus.Ready);
        if (file is null || file.IsAudio)
            return Results.NotFound();
        if (variant == "large" && !(file.HasLarge && (await profile.GetAsync()).LargePhotos))
            return Results.NotFound();

        // Short lifetime so an unpublished item disappears from browser caches soon. After that, browsers ask again and
        // get "not changed" without the picture being sent, but only while the item is still public, as checked above.
        context.Response.Headers.CacheControl = "public, max-age=600";
        return Results.Stream(storage.OpenRead(KeyFor(file, variant)), "image/jpeg",
            lastModified: file.UploadedAt,
            entityTag: new EntityTagHeaderValue($"\"{file.StorageId:N}-{variant}-{file.DerivativeVersion}-{file.RenderedRotation}\""));
    }

    /// <summary>
    /// The copy of a published recording without its tags, in parts if the player asks, so that it can jump about. The original is
    /// never served here.
    /// </summary>
    private static async Task<IResult> ServePublicAudioAsync(int id, CommonageDbContext db, IFileStorage storage, HttpContext context)
    {
        var file = await db.VisibleMedia
            .FirstOrDefaultAsync(f => f.Id == id && f.Status == ProcessingStatus.Ready && f.ContentType.StartsWith("audio/"));
        if (file is null || !storage.Exists(file.AudioKey))
            return Results.NotFound();

        context.Response.Headers.CacheControl = "public, max-age=600";
        return Results.Stream(storage.OpenRead(file.AudioKey), file.ContentType, lastModified: file.UploadedAt,
            entityTag: new EntityTagHeaderValue($"\"{file.StorageId:N}-audio\""), enableRangeProcessing: true);
    }

    private static async Task<IResult> ServeAudioAsync(int id, CommonageDbContext db, IFileStorage storage, HttpContext context)
    {
        var file = await FindForStaffAsync(db, id, context.User);
        if (file is null || !file.IsAudio || !storage.Exists(file.AudioKey))
            return Results.NotFound();

        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Stream(storage.OpenRead(file.AudioKey), file.ContentType, enableRangeProcessing: true);
    }

    /// <summary>One page of a published PDF, drawn as a picture. The PDF itself is never served to visitors.</summary>
    private static async Task<IResult> ServePublicPageAsync(int id, int page, CommonageDbContext db, IFileStorage storage, HttpContext context)
    {
        var file = await db.VisibleMedia
            .FirstOrDefaultAsync(f => f.Id == id && f.Status == ProcessingStatus.Ready);
        if (file is null || page < 1 || page > (file.PageCount ?? 0))
            return Results.NotFound();

        context.Response.Headers.CacheControl = "public, max-age=600";
        return Results.Stream(storage.OpenRead(file.PageKey(page)), "image/jpeg",
            lastModified: file.UploadedAt,
            entityTag: new EntityTagHeaderValue($"\"{file.StorageId:N}-page{page}\""));
    }

    /// <summary>
    /// A file that is ready. Curators also see what is in the bin, to decide whether to restore it. A helper only sees the files of
    /// drafts and published items that are not in the bin: contributions nobody has reviewed yet are not theirs to look at.
    /// </summary>
    private static async Task<MediaFile?> FindForStaffAsync(CommonageDbContext db, int id, System.Security.Claims.ClaimsPrincipal user)
    {
        var files = db.MediaFiles.IgnoreQueryFilters().Where(f => f.Id == id && f.Status == ProcessingStatus.Ready);
        if (!user.MayManage())
            files = files.Where(f => f.DeletedAt == null && f.ArchiveItem.DeletedAt == null
                && f.ArchiveItem.Status == ItemStatus.Draft);
        return await files.FirstOrDefaultAsync();
    }

    private static async Task<IResult> ServePageAsync(int id, int page, CommonageDbContext db, IFileStorage storage, HttpContext context)
    {
        var file = await FindForStaffAsync(db, id, context.User);
        if (file is null || page < 1 || page > (file.PageCount ?? 0))
            return Results.NotFound();

        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Stream(storage.OpenRead(file.PageKey(page)), "image/jpeg");
    }

    private static async Task<IResult> ServeDerivativeAsync(
        int id, string variant, CommonageDbContext db, IFileStorage storage, HttpContext context)
    {
        // Curators also see what is in the bin, to decide whether to restore it.
        var file = await FindForStaffAsync(db, id, context.User);
        if (file is null || file.IsAudio)
            return Results.NotFound();

        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Stream(storage.OpenRead(KeyFor(file, variant)), "image/jpeg");
    }

    private static async Task<IResult> ServeOriginalAsync(int id, CommonageDbContext db, IFileStorage storage, HttpContext context)
    {
        var file = await db.MediaFiles.IgnoreQueryFilters().FirstOrDefaultAsync(f => f.Id == id);
        if (file is null)
            return Results.NotFound();

        context.Response.Headers.CacheControl = "private, no-store";
        return Results.Stream(storage.OpenRead(file.OriginalKey), file.ContentType, fileDownloadName: file.OriginalFileName);
    }

    private static string KeyFor(MediaFile file, string variant) => variant switch
    {
        "thumbnail" => file.ThumbnailKey,
        // Until the archive has made the larger size for an older file, the smaller one has to do.
        "card" => file.DerivativeVersion >= 2 ? file.CardKey : file.ThumbnailKey,
        // A curator looking at what visitors will see, of a file that has no larger size.
        "large" => file.HasLarge ? file.LargeKey : file.PreviewKey,
        _ => file.PreviewKey,
    };
}
