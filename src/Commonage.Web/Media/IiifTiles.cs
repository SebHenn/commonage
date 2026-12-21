using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Operations;

namespace Commonage.Web.Media;

/// <summary>
/// Which photos zoom pictures may be served of, see docs/plan-m31-iiif.md. The image addresses and the manifest both start here,
/// so there is one rule: a file visitors may have anyway (<see cref="CommonageDbContext.VisibleMedia"/>), ready, a picture, and with
/// tiles that belong to what <c>/media</c> would give today. It is asked of the database on every request, never read from a folder.
/// Whether the archive offers zoom at all (<see cref="ArchiveIdentity.OfferIiif"/>) is for the caller to check first.
/// </summary>
public static class IiifTiles
{
    public static IQueryable<MediaFile> Served(CommonageDbContext db, ArchiveIdentity identity) =>
        db.VisibleMedia
            .Where(TileQueries.HaveCurrentTiles(identity.LargePhotos))
            .Where(f => f.Status == ProcessingStatus.Ready && !f.ContentType.StartsWith("audio/") && f.ContentType != MediaFile.PdfContentType
                && f.TileWidth != null && f.TileHeight != null);

    /// <summary>The addresses a photo's tiles have, for one generation: a new cut has new ones.</summary>
    public static string ServiceAddress(string baseAddress, int mediaId, int generation) => $"{baseAddress}/iiif/3/images/{mediaId}-{generation}";
}
