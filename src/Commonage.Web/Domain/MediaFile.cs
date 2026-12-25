namespace Commonage.Web.Domain;

public enum ProcessingStatus
{
    Pending = 0,
    Ready = 1,
    Failed = 2,
}

/// <summary>The copy of a photo that zoom pictures are cut from.</summary>
public enum TileSource
{
    None = 0,
    Preview = 1,
    Large = 2,
}

/// <summary>
/// An uploaded file attached to an archive item. The original is stored unchanged and only curators can
/// download it. Visitors see generated previews, and only while the item is published.
/// </summary>
public class MediaFile
{
    public int Id { get; set; }

    public int ArchiveItemId { get; set; }
    public ArchiveItem ArchiveItem { get; set; } = null!;

    /// <summary>The name the file had on the uploader's computer. Shown to curators, never used as a path.</summary>
    public required string OriginalFileName { get; set; }

    /// <summary>Detected from the file's content, not taken from the browser.</summary>
    public required string ContentType { get; set; }

    public long SizeBytes { get; set; }

    /// <summary>SHA-256 of the original, hex-encoded. Lets backups and exports verify the file is intact, and curators notice a file the archive already has.</summary>
    public required string Sha256 { get; set; }

    /// <summary>When the stored original was last read and compared with <see cref="Sha256"/> by the slow check in the background. Null if not yet.</summary>
    public DateTime? ChecksumCheckedAt { get; set; }

    /// <summary>The last check found the original missing, or different from what was uploaded.</summary>
    public bool ChecksumFailed { get; set; }

    /// <summary>Random name under which the original and its previews are stored.</summary>
    public Guid StorageId { get; set; }

    public ProcessingStatus Status { get; set; }
    public string? ProcessingError { get; set; }

    /// <summary>Kept in <see cref="ProcessingError"/> of a ready photo whose file ends before its picture does.</summary>
    public const string IncompleteMarker = "incomplete";

    /// <summary>Previews exist, but part of the picture is missing, as after a broken upload.</summary>
    public bool LooksIncomplete => Status == ProcessingStatus.Ready && ProcessingError == IncompleteMarker;

    /// <summary>
    /// How often making the previews was begun, counted before the file is opened. A file that stops the whole app, by
    /// using up the memory or by crashing the image library, would otherwise be the first thing the app tries after
    /// every restart.
    /// </summary>
    public int ProcessingAttempts { get; set; }

    public const int MaxProcessingAttempts = 3;

    /// <summary>For a PDF: how many pages have a preview. At most <see cref="MaxPdfPages"/>, though the file may have more.</summary>
    public int? PageCount { get; set; }

    public const int MaxPdfPages = 300;

    public const string PdfContentType = "application/pdf";

    public bool IsPdf => ContentType == PdfContentType;

    /// <summary>A recording. It has no pictures; visitors hear a copy without tags, and the original stays with curators.</summary>
    public bool IsAudio => ContentType.StartsWith("audio/", StringComparison.Ordinal);

    /// <summary>The text read from a PDF, for search only. Never shown. Null for pictures and for PDFs without text.</summary>
    public string? ExtractedText { get; set; }

    public int? PreviewWidth { get; set; }
    public int? PreviewHeight { get; set; }

    public DateTime UploadedAt { get; set; }

    /// <summary>What the photo shows, for people who cannot see it. Without it, the item's title stands in.</summary>
    public string? AltText { get; set; }

    public const int MaxCaptionLength = 1000;

    /// <summary>What visitors read under the photo, unlike <see cref="AltText"/>, which replaces it for those who cannot see it.</summary>
    public string? Caption { get; set; }

    /// <summary>Where it comes among the item's photos, lowest first. The first one is the item's cover.</summary>
    public int Position { get; set; }

    /// <summary>How far curators turned it, in degrees clockwise: 0, 90, 180 or 270. The original itself is never changed.</summary>
    public int Rotation { get; set; }

    /// <summary>How far the stored previews are turned. They follow <see cref="Rotation"/> in the background and go on being served meanwhile.</summary>
    public int RenderedRotation { get; set; }

    public bool IsBeingTurned => Rotation != RenderedRotation;

    /// <summary>Whether a size larger than the preview exists. Not for a file that is no larger than the preview, or while an archive does not use it.</summary>
    public bool HasLarge { get; set; }

    /// <summary>When the photo was moved to the bin on its own. Photos in the bin are hidden from everything but the bin page.</summary>
    public DateTime? DeletedAt { get; set; }

    public string OriginalKey => $"originals/{StorageId:N}";
    /// <summary>The copy of a recording without its tags, the only one visitors can reach.</summary>
    public string AudioKey => $"audio/{StorageId:N}";
    public string PreviewKey => $"previews/{StorageId:N}.jpg";
    public string ThumbnailKey => $"thumbnails/{StorageId:N}.jpg";
    public string CardKey => $"cards/{StorageId:N}.jpg";
    public string LargeKey => $"large/{StorageId:N}.jpg";

    /// <summary>The preview of one page of a PDF, from 1.</summary>
    public string PageKey(int page) => $"pages/{StorageId:N}-{page}.jpg";

    /// <summary>Everything stored for this file, the original included.</summary>
    public IEnumerable<string> StoredKeys() => new[] { OriginalKey }.Concat(DerivativeKeys());

    /// <summary>Everything made from the original: the sizes of the picture and the pages of a PDF.</summary>
    public IEnumerable<string> DerivativeKeys() =>
        IsAudio ? [AudioKey] : new[] { PreviewKey, ThumbnailKey, CardKey, LargeKey }.Concat(Enumerable.Range(1, PageCount ?? 0).Select(PageKey));

    /// <summary>Which picture sizes exist. Raising it makes the archive add the new ones in the background.</summary>
    public const int CurrentDerivativeVersion = 3;

    /// <summary>Files from before the larger card size have version 1 until the archive has made it, and version 2 until it has thought about the large size.</summary>
    public int DerivativeVersion { get; set; } = 1;

    /// <summary>
    /// Zoom pictures (tiles) cut from the preview or the large copy, see docs/plan-m31-iiif.md. Raised by one with every cut and
    /// never reset, not even when tiles are switched off or lost, so an address with a generation never serves two bodies.
    /// </summary>
    public int TileGeneration { get; set; }

    /// <summary>Whether the folder of <see cref="TileGeneration"/> holds a complete set.</summary>
    public bool TilesPresent { get; set; }

    /// <summary>Which copy the tiles were cut from.</summary>
    public TileSource TileSource { get; set; }

    /// <summary>The size in pixels of the copy the tiles were cut from.</summary>
    public int? TileWidth { get; set; }
    public int? TileHeight { get; set; }

    /// <summary>The <see cref="RenderedRotation"/> at the cut.</summary>
    public int TileRotation { get; set; }

    /// <summary>
    /// Which <see cref="CurrentTileSourceVersion"/> the tiles were cut under. Separate from <see cref="DerivativeVersion"/>, so that
    /// a new card size does not switch off every zoom picture.
    /// </summary>
    public int TileSourceVersion { get; set; }

    /// <summary>
    /// Random, new with every cut. Part of the tiles' entity tag: after a database restore a generation number can come round again,
    /// and a browser must not take the old picture for the new one. Not a time: tiles are cut before an embargo ends.
    /// </summary>
    public Guid TilesStamp { get; set; }

    /// <summary>How often cutting was begun, counted before the source is opened, as <see cref="ProcessingAttempts"/>.</summary>
    public int TileAttempts { get; set; }

    public const int MaxTileAttempts = 3;

    /// <summary>Raised only when preview or large are made in a way that changes their pixels.</summary>
    public const int CurrentTileSourceVersion = 1;

    /// <summary>Where the tiles of one generation are stored, with a slash at the end.</summary>
    public string TileFolder(int generation) => $"tiles/{StorageId:N}/{generation}/";
}
