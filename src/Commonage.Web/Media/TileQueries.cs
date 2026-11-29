using System.Linq.Expressions;
using Commonage.Web.Domain;

namespace Commonage.Web.Media;

/// <summary>
/// Which photos get zoom pictures, and which of them have current ones. Cutting is a different question from what is offered to
/// others: it covers photos of published or embargoed items that show their media, contributor items included, so that their own
/// page can zoom. Nothing here serves a file.
/// </summary>
public static class TileQueries
{
    /// <summary>The largest side a source may have. Larger than the large copy, which is 3000, so only a wrong file reaches it.</summary>
    public const int MaxSourceSide = 4000;

    /// <summary>
    /// Photos that are to have zoom pictures: ready, a picture and more than one tile big, and of an item that is published (or
    /// waits for its day) and shows its media. Drafts, items waiting for review, rejected and withdrawn ones, and items that show
    /// no media get none. The bin is left out by the query filter.
    /// FOR CUTTING ONLY. Embargoed items (a PublicFrom in the future) are included on purpose, so their tiles are ready on the
    /// day. Serving must never start from this: it goes through <c>db.VisibleMedia</c> / <c>Visibility.Media</c>.
    /// </summary>
    public static readonly Expression<Func<MediaFile, bool>> ToHaveTiles = f =>
        f.Status == ProcessingStatus.Ready
        && !f.ContentType.StartsWith("audio/") && f.ContentType != MediaFile.PdfContentType
        && (f.PreviewWidth > TileLayout.TileSize || f.PreviewHeight > TileLayout.TileSize)
        && f.ArchiveItem.Status == ItemStatus.Published && f.ArchiveItem.MediaLevel == MediaLevel.Everything;

    /// <summary>
    /// The tiles belong to what visitors get today: cut from the copy they are given, upright, and under the current version of
    /// how that copy is made. <paramref name="large"/> is <see cref="ArchiveSettings.LargePhotos"/>.
    /// </summary>
    public static Expression<Func<MediaFile, bool>> HaveCurrentTiles(bool large) => f =>
        f.TilesPresent && f.Rotation == f.RenderedRotation && f.TileRotation == f.RenderedRotation
        && f.TileSourceVersion == MediaFile.CurrentTileSourceVersion
        && f.TileSource == (large && f.HasLarge ? TileSource.Large : TileSource.Preview);

    /// <summary>The photos <see cref="HaveCurrentTiles"/> does not hold for.</summary>
    public static Expression<Func<MediaFile, bool>> LackCurrentTiles(bool large)
    {
        var have = HaveCurrentTiles(large);
        return Expression.Lambda<Func<MediaFile, bool>>(Expression.Not(have.Body), have.Parameters);
    }
}
