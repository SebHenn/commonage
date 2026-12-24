using System.Threading.Channels;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Operations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using NetVips;

namespace Commonage.Web.Media;

/// <summary>Ids of media files waiting for preview generation.</summary>
public class MediaProcessingQueue
{
    private readonly Channel<int> _channel = Channel.CreateUnbounded<int>();

    public void Enqueue(int mediaFileId) => _channel.Writer.TryWrite(mediaFileId);

    private int _lookAgain;

    /// <summary>Something changed about which sizes are wanted, so older files have to be looked at once more.</summary>
    public void LookThroughOlderFilesAgain()
    {
        Interlocked.Exchange(ref _lookAgain, 1);
        // Wakes the processor if it is waiting. It ignores an id that does not exist.
        _channel.Writer.TryWrite(0);
    }

    public bool ShouldLookAgain() => Interlocked.Exchange(ref _lookAgain, 0) == 1;

    public bool TryDequeue(out int mediaFileId) => _channel.Reader.TryRead(out mediaFileId);

    public ValueTask<bool> WaitAsync(CancellationToken cancellationToken) => _channel.Reader.WaitToReadAsync(cancellationToken);

    /// <summary>Waits for something to do, but not longer than the given time. Returns false if the time ran out.</summary>
    public async Task<bool> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            return await _channel.Reader.WaitToReadAsync(limit.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }
}

/// <summary>What the cutting of zoom pictures has run into, for the System page. Not saved: a restart starts afresh.</summary>
public class TilingState
{
    private volatile bool _writeFailed;

    /// <summary>The last cut or deletion failed with a disk or permission error, so cutting waits and tries again later.</summary>
    public bool WriteFailed
    {
        get => _writeFailed;
        set => _writeFailed = value;
    }
}

/// <summary>
/// Creates a preview and a thumbnail for each uploaded image, one file at a time so a small server
/// is never overloaded. Previews are rotated upright and carry no metadata: EXIF data such as GPS
/// coordinates and camera serial numbers stays in the private original only.
/// </summary>
public class MediaProcessor(
    MediaProcessingQueue queue,
    IServiceScopeFactory scopeFactory,
    IFileStorage storage,
    PdfTools pdf,
    ArchiveHealth health,
    TilingState tiling,
    TimeProvider clock,
    IOptions<UploadOptions> options,
    ILogger<MediaProcessor> logger) : BackgroundService
{
    /// <summary>About as large as a scan needs to be for reading handwriting, and far from the full original.</summary>
    private const int LargeSize = 3000;
    private const int PreviewSize = 1600;
    private const int ThumbnailSize = 400;
    private const int CardSize = 800;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RequeueUnfinishedAsync(stoppingToken);

        // New uploads first. Older files get new picture sizes whenever nothing else is waiting, so an archive with
        // many photos stays usable meanwhile. The last id remembers where this pass got to, so a file that cannot be
        // upgraded is tried again after the next start, not over and over. Zoom pictures come last of all, one photo at a time.
        var lastUpgraded = 0;
        var lastTiled = 0;
        var swept = false;
        var lookedForUnfinished = clock.GetUtcNow();
        while (!stoppingToken.IsCancellationRequested)
        {
            if (queue.ShouldLookAgain())
            {
                lastUpgraded = 0;
                lastTiled = 0;
            }

            try
            {
                if (queue.TryDequeue(out var mediaFileId))
                {
                    await ProcessAsync(mediaFileId, stoppingToken);
                    lastTiled = 0;
                }
                else if (await NextToUpgradeAsync(lastUpgraded, stoppingToken) is { } upgrade)
                {
                    lastUpgraded = upgrade;
                    await UpgradeAsync(upgrade, stoppingToken);
                    lastTiled = 0;
                }
                else if (!swept)
                {
                    // Inside the try, so that nothing it runs into can leave this method. Once per start.
                    swept = true;
                    await SweepTilesAsync(stoppingToken);
                }
                else
                {
                    var (step, id) = await TileNextAsync(lastTiled, stoppingToken);
                    switch (step)
                    {
                        case TileStep.Cut:
                            lastTiled = id;
                            break;
                        case TileStep.Paused:
                            lastTiled = id;
                            await queue.WaitAsync(PauseForTiles, stoppingToken);
                            break;
                        default:
                            // A file taken from the queue while the database was away would otherwise wait for the next start.
                            if (clock.GetUtcNow() - lookedForUnfinished >= LookAgainForTiles)
                            {
                                lookedForUnfinished = clock.GetUtcNow();
                                await RequeueUnfinishedAsync(stoppingToken);
                            }

                            // Nothing to do. Publishing an item does not wake this loop, so it looks again now and then.
                            if (!await queue.WaitAsync(LookAgainForTiles, stoppingToken))
                                lastTiled = 0;
                            break;
                    }
                }
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // An exception that leaves this method stops the whole app. No single file is worth that, and neither is
                // a database that is away for a moment: the files still waiting are picked up when nothing else is to do, and at the next start.
                logger.LogError(exception, "Making previews failed unexpectedly. The archive carries on with the next file.");
                await Task.Delay(RestAfterFailure, stoppingToken);
            }
        }
    }

    private static readonly TimeSpan RestAfterFailure = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PauseForTiles = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LookAgainForTiles = TimeSpan.FromMinutes(10);

    private enum TileStep
    {
        /// <summary>There is nothing to cut or to remove.</summary>
        Nothing,

        /// <summary>One photo was dealt with, successfully or not.</summary>
        Cut,

        /// <summary>Waiting for disk space or a disk that works again.</summary>
        Paused,
    }

    /// <summary>
    /// The lowest priority: one photo's zoom pictures, or while they are switched off, the removal of one photo's. Attempts are
    /// counted before the source is opened, as for previews. Only a source that breaks the image library counts against the photo;
    /// a full or unwritable disk pauses the cutting and costs the photo nothing.
    /// </summary>
    private async Task<(TileStep Step, int Id)> TileNextAsync(int after, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CommonageDbContext>();
        var settings = await db.ArchiveSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken) ?? new ArchiveSettings();

        if (!settings.OfferIiif)
        {
            var obsolete = await db.MediaFiles.IgnoreQueryFilters().Where(f => f.TilesPresent).OrderBy(f => f.Id).FirstOrDefaultAsync(cancellationToken);
            if (obsolete is null)
                return (TileStep.Nothing, 0);
            try
            {
                // Everything of the photo, every generation. The generation counter stays, so an old address is never served again.
                storage.DeleteFolder($"tiles/{obsolete.StorageId:N}/");
                obsolete.TilesPresent = false;
                await db.SaveChangesAsync(cancellationToken);
                tiling.WriteFailed = false;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(exception, "Could not remove the zoom pictures of media file {MediaFileId}", obsolete.Id);
                tiling.WriteFailed = true;
                return (TileStep.Paused, obsolete.Id);
            }
            catch (DbUpdateException)
            {
                // Purged meanwhile, and its folder with it.
            }
            return (TileStep.Cut, obsolete.Id);
        }

        // Tiles would otherwise push an archive towards the point where uploads are refused.
        if (health.IsLowOnSpace)
            return (TileStep.Paused, after);

        var large = settings.LargePhotos;
        var file = await db.MediaFiles
            .Where(TileQueries.ToHaveTiles)
            .Where(TileQueries.LackCurrentTiles(large))
            // A photo that is being turned waits for its new preview, so that the pictures of two turns are never mixed.
            .Where(f => f.Id > after && f.TileAttempts < MediaFile.MaxTileAttempts && f.Rotation == f.RenderedRotation)
            .OrderBy(f => f.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (file is null)
            return (TileStep.Nothing, 0);

        // Counted and saved before the file is opened: what takes the app down leaves nothing after this line but the count.
        file.TileAttempts++;
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            return (TileStep.Cut, file.Id);
        }

        var source = large && file.HasLarge ? TileSource.Large : TileSource.Preview;
        var generation = file.TileGeneration + 1;
        var folder = file.TileFolder(generation);
        var renderedRotation = file.RenderedRotation;
        TileLayout layout;
        try
        {
            await using var stream = storage.OpenRead(source == TileSource.Large ? file.LargeKey : file.PreviewKey);
            (int Width, int Height)? preview = source == TileSource.Large && file.PreviewWidth is { } w && file.PreviewHeight is { } h ? (w, h) : null;
            layout = await TileCutter.CutAsync(stream, storage, folder, preview, cancellationToken);
        }
        catch (Exception exception) when (exception is VipsException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException)
        {
            // A source that is gone or breaks the decoder is the photo's problem: the attempt stays counted, and no pause follows.
            logger.LogWarning(exception, "Could not cut zoom pictures for media file {MediaFileId}", file.Id);
            RemoveHalfWritten(folder);
            return (TileStep.Cut, file.Id);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // A disk problem is not the photo's fault, so the attempt is given back.
            logger.LogWarning(exception, "Zoom pictures for media file {MediaFileId} are paused: the disk gave an error", file.Id);
            tiling.WriteFailed = true;
            RemoveHalfWritten(folder);
            try
            {
                file.TileAttempts--;
                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (DbUpdateException)
            {
            }
            return (TileStep.Paused, file.Id);
        }
        catch
        {
            // The app stops, or something unforeseen: no half-written folder is left behind.
            RemoveHalfWritten(folder);
            throw;
        }

        var previous = file.TileGeneration;
        file.TileGeneration = generation;
        file.TilesPresent = true;
        file.TileSource = source;
        file.TileWidth = layout.Width;
        file.TileHeight = layout.Height;
        file.TileRotation = renderedRotation;
        file.TileSourceVersion = MediaFile.CurrentTileSourceVersion;
        file.TileAttempts = 0;
        file.TilesStamp = Guid.NewGuid();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The photo was purged while it was being cut. Nobody wants its new folder.
            RemoveHalfWritten(folder);
            return (TileStep.Cut, file.Id);
        }

        tiling.WriteFailed = false;
        if (previous > 0)
            RemoveHalfWritten(file.TileFolder(previous));
        return (TileStep.Cut, file.Id);
    }

    /// <summary>Removes a folder that is not wanted. Failing to is not worth stopping for; a purge or the next start sweeps it.</summary>
    private void RemoveHalfWritten(string folder)
    {
        try
        {
            storage.DeleteFolder(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not remove the zoom pictures in {Folder}", folder);
        }
    }

    /// <summary>
    /// Once at the start: folders of zoom pictures that belong to no photo (a photo purged during a cut leaves one) are removed,
    /// and photos whose top tile is missing, as after a restore without them, are marked as having none, so that they are cut again.
    /// </summary>
    private async Task SweepTilesAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CommonageDbContext>();

        // The bin included: a photo that may come back keeps its zoom pictures.
        var known = (await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Select(f => f.StorageId).ToListAsync(cancellationToken))
            .Select(id => id.ToString("N")).ToHashSet();
        try
        {
            foreach (var name in storage.ListTileFolders().ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (known.Contains(name))
                    continue;
                try
                {
                    storage.DeleteFolder($"tiles/{name}/");
                }
                catch (ArgumentException)
                {
                    // Not a folder this archive made, so not one it removes.
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    logger.LogWarning(exception, "Could not remove the stray zoom pictures of {Folder}", name);
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Could not list the zoom picture folders");
        }

        var present = await db.MediaFiles.IgnoreQueryFilters().AsNoTracking().Where(f => f.TilesPresent)
            .Select(f => new { f.Id, f.StorageId, f.TileGeneration, f.TileWidth, f.TileHeight }).ToListAsync(cancellationToken);
        var missing = present
            .Where(f => f.TileWidth is not { } w || f.TileHeight is not { } h
                || !storage.Exists($"tiles/{f.StorageId:N}/{f.TileGeneration}/{TileLayout.TileName(new TileLayout(w, h).ScaleFactors[^1], 0, 0)}"))
            .Select(f => f.Id).ToList();
        if (missing.Count > 0)
            await db.MediaFiles.IgnoreQueryFilters().Where(f => missing.Contains(f.Id))
                .ExecuteUpdateAsync(set => set.SetProperty(f => f.TilesPresent, false), cancellationToken);
    }

    private async Task<int?> NextToUpgradeAsync(int after, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CommonageDbContext>();
        var large = await LargeIsWantedAsync(db, cancellationToken);
        return await db.MediaFiles
            .IgnoreQueryFilters()
            .Where(f => f.Id > after && f.Status == ProcessingStatus.Ready
                && (f.DerivativeVersion < MediaFile.CurrentDerivativeVersion || f.Rotation != f.RenderedRotation
                    || (large && !f.HasLarge && (f.PreviewWidth >= PreviewSize || f.PreviewHeight >= PreviewSize))))
            .OrderBy(f => f.Id)
            .Select(f => (int?)f.Id)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Adds the sizes a file does not have yet. The file stays Ready and keeps being served throughout, because setting it
    /// back to Pending would make a published photo disappear until its turn came.
    /// </summary>
    private async Task UpgradeAsync(int mediaFileId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CommonageDbContext>();
        var file = await db.MediaFiles.IgnoreQueryFilters().FirstOrDefaultAsync(f => f.Id == mediaFileId, cancellationToken);
        if (file is null)
            return;

        var large = await LargeIsWantedAsync(db, cancellationToken);
        try
        {
            if (file.IsBeingTurned || file.DerivativeVersion < 2)
            {
                await RenderAllAsync(file, large, cancellationToken);
            }
            else if (large && !file.HasLarge && (file.PreviewWidth >= PreviewSize || file.PreviewHeight >= PreviewSize))
            {
                // Only the large size is missing, so the sizes people are looking at are left alone.
                await using var original = OpenSource(file, LargeSize);
                var picture = Resize(original, LargeSize, file.Rotation, out var width, out var height);
                if (Math.Max(width, height) > PreviewSize)
                {
                    await storage.SaveAsync(file.LargeKey, new MemoryStream(picture), cancellationToken);
                    file.HasLarge = true;
                }
            }

            file.DerivativeVersion = MediaFile.CurrentDerivativeVersion;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is VipsException or IOException or InvalidDataException)
        {
            // It keeps its old sizes, which is all a visitor would notice. A turn that cannot be done is given up, so that nobody waits for it.
            logger.LogWarning(exception, "Could not add new picture sizes for media file {MediaFileId}", mediaFileId);
            if (file.IsBeingTurned)
            {
                file.Rotation = file.RenderedRotation;
                await db.SaveChangesAsync(cancellationToken);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            DeleteDerivatives(file);
        }
    }

    /// <summary>Without the large size, an archive that does not use it saves the disk space and the work.</summary>
    private static async Task<bool> LargeIsWantedAsync(CommonageDbContext db, CancellationToken cancellationToken) =>
        (await db.ArchiveSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken) ?? new ArchiveSettings()).LargePhotos;

    private void DeleteDerivatives(MediaFile file)
    {
        foreach (var key in file.DerivativeKeys())
            storage.Delete(key);
    }

    /// <summary>
    /// What the sizes are made from: the file itself, or for a PDF its first page drawn at the given size. Drawing a
    /// page is a call of poppler, which has a time limit of its own.
    /// </summary>
    private Stream OpenSource(MediaFile file, int size)
    {
        var original = storage.OpenRead(file.OriginalKey);
        if (!file.IsPdf)
            return original;
        using (original)
        {
            using var copy = new PdfTools.Copy(original);
            return new MemoryStream(pdf.RenderPage(copy, 1, size));
        }
    }

    /// <summary>
    /// Draws each page of a PDF, up to the limit, as a preview of its own, and counts them. The file's own sizes (cover,
    /// thumbnail) are made afterwards from its first page like those of a photo. Pages already made are removed again if
    /// a later one fails, because the file is then given up and nothing would know about them.
    /// </summary>
    private async Task RenderPagesAsync(MediaFile file, CancellationToken cancellationToken)
    {
        if (!pdf.IsAvailable)
            throw new InvalidDataException("This archive was set up without the program that reads PDFs.");
        await using var original = storage.OpenRead(file.OriginalKey);
        using var copy = new PdfTools.Copy(original);
        var pages = Math.Min(pdf.PageCount(copy), MediaFile.MaxPdfPages);
        var written = new List<string>();
        try
        {
            for (var page = 1; page <= pages; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var drawn = pdf.RenderPage(copy, page, PreviewSize);
                var picture = Resize(new MemoryStream(drawn), PreviewSize, 0, out _, out _);
                await storage.SaveAsync(file.PageKey(page), new MemoryStream(picture), cancellationToken);
                written.Add(file.PageKey(page));
            }
        }
        catch
        {
            foreach (var key in written)
                storage.Delete(key);
            throw;
        }
        file.PageCount = pages;

        // The text is an extra: a file whose text cannot be read still has its pictures.
        try
        {
            file.ExtractedText = pdf.ExtractText(copy, pages, ItemFileText.MaxLength) is { Length: > 0 } text ? text : null;
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException)
        {
            logger.LogInformation("No text from media file {MediaFileId}: {Reason}", file.Id, exception.Message);
            file.ExtractedText = null;
        }
    }

    /// <summary>
    /// Makes every size from the original, turned as curators asked. Each is replaced at once when it is ready, so the
    /// file is served without a gap. The largest comes first and the others from it, which is far less work for a big scan.
    /// </summary>
    private async Task RenderAllAsync(MediaFile file, bool large, CancellationToken cancellationToken)
    {
        var turnedTo = file.Rotation;
        byte[]? largePicture = null;
        if (large)
        {
            await using var original = OpenSource(file, LargeSize);
            largePicture = Resize(original, LargeSize, turnedTo, out var width, out var height);
            if (Math.Max(width, height) <= PreviewSize)
                largePicture = null;
        }

        byte[] preview;
        int previewWidth, previewHeight;
        if (largePicture is not null)
        {
            preview = Resize(new MemoryStream(largePicture), PreviewSize, 0, out previewWidth, out previewHeight);
        }
        else
        {
            await using var original = OpenSource(file, PreviewSize);
            preview = Resize(original, PreviewSize, turnedTo, out previewWidth, out previewHeight);
        }

        var thumbnail = Resize(new MemoryStream(preview), ThumbnailSize, 0, out _, out _);
        var card = Resize(new MemoryStream(preview), CardSize, 0, out _, out _);

        if (largePicture is not null)
            await storage.SaveAsync(file.LargeKey, new MemoryStream(largePicture), cancellationToken);
        else
            storage.Delete(file.LargeKey);
        await storage.SaveAsync(file.PreviewKey, new MemoryStream(preview), cancellationToken);
        await storage.SaveAsync(file.ThumbnailKey, new MemoryStream(thumbnail), cancellationToken);
        await storage.SaveAsync(file.CardKey, new MemoryStream(card), cancellationToken);

        file.HasLarge = largePicture is not null;
        file.PreviewWidth = previewWidth;
        file.PreviewHeight = previewHeight;
        file.RenderedRotation = turnedTo;
        file.DerivativeVersion = MediaFile.CurrentDerivativeVersion;
    }

    /// <summary>Picks up files that were still waiting when the app last stopped.</summary>
    private async Task RequeueUnfinishedAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CommonageDbContext>();
        // Photos in the bin included: they may come back, and should then have their previews.
        var pending = await db.MediaFiles
            .IgnoreQueryFilters()
            .Where(f => f.Status == ProcessingStatus.Pending)
            .Select(f => f.Id)
            .ToListAsync(cancellationToken);
        pending.ForEach(queue.Enqueue);
    }

    private async Task ProcessAsync(int mediaFileId, CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CommonageDbContext>();
        var file = await db.MediaFiles.IgnoreQueryFilters().FirstOrDefaultAsync(f => f.Id == mediaFileId, cancellationToken);
        if (file is { Status: ProcessingStatus.Ready, IsBeingTurned: true })
        {
            await UpgradeAsync(mediaFileId, cancellationToken);
            return;
        }
        if (file is null || file.Status != ProcessingStatus.Pending)
            return;

        // Counted and saved before the file is opened. If the file takes the whole app down, by using up the memory or by
        // crashing the image library, nothing after this line runs, and the count is all the next start has to go by.
        if (file.ProcessingAttempts >= MediaFile.MaxProcessingAttempts)
        {
            logger.LogWarning("Gave up on previews for media file {MediaFileId}: the archive stopped each time it tried.", file.Id);
            file.Status = ProcessingStatus.Failed;
            file.ProcessingError = "The archive stopped each time it tried to read this file.";
        }
        else
        {
            file.ProcessingAttempts++;
        }
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Deleted meanwhile.
            return;
        }
        if (file.Status == ProcessingStatus.Failed)
            return;

        var incomplete = false;
        try
        {
            if (file.IsAudio)
            {
                await MakeAudioCopyAsync(file, cancellationToken);
                // Nothing to draw, and nothing for the later passes over older files to do.
                file.DerivativeVersion = MediaFile.CurrentDerivativeVersion;
            }
            else if (file.IsPdf)
            {
                // The size of what poppler draws is set by us, whatever size the pages claim to have.
                await RenderPagesAsync(file, cancellationToken);
            }
            else
            {
                await using var original = storage.OpenRead(file.OriginalKey);
                // Only the header is read here; libvips decodes pixels when they are needed.
                using var header = Image.NewFromStream(original, access: Enums.Access.Sequential);
                if ((long)header.Width * header.Height > options.Value.MaxPreviewMegapixels * 1_000_000L)
                    throw new VipsException($"The image has {header.Width} × {header.Height} pixels, more than the limit of {options.Value.MaxPreviewMegapixels} megapixels.");
            }

            if (!file.IsAudio)
                await RenderAllAsync(file, await LargeIsWantedAsync(db, cancellationToken), cancellationToken);
            if (!file.IsAudio && !file.IsPdf)
            {
                await using var whole = storage.OpenRead(file.OriginalKey);
                incomplete = file.ContentType is "image/jpeg" or "image/png" && IsCutShort(whole);
            }
            file.Status = ProcessingStatus.Ready;
            file.ProcessingError = incomplete ? MediaFile.IncompleteMarker : null;
        }
        // Whatever goes wrong with one file is that file's problem. Only the app stopping is let through.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Could not create previews for media file {MediaFileId}", file.Id);
            file.Status = ProcessingStatus.Failed;
            file.ProcessingError = exception.Message.Length <= 1000 ? exception.Message : exception.Message[..1000];
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // A curator deleted the file, or its whole contribution, while the previews were being made.
            // An exception here would stop the app, so the new previews are removed instead.
            DeleteDerivatives(file);
            return;
        }

        if (file is { IsPdf: true, Status: ProcessingStatus.Ready })
        {
            // After the save, because the index is made from what the database holds. Only the search suffers if it fails.
            try
            {
                await FileTextIndex.RebuildAsync(db, file.ArchiveItemId, cancellationToken);
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(exception, "Could not index the text of media file {MediaFileId}", file.Id);
            }
        }
    }

    /// <summary>
    /// Writes the copy of a recording that visitors hear, without its tags. It goes through a temporary file, because a recording
    /// can be hundreds of megabytes and the copy is only stored once it is whole.
    /// </summary>
    private async Task MakeAudioCopyAsync(MediaFile file, CancellationToken cancellationToken)
    {
        var temporary = Path.GetTempFileName();
        try
        {
            await using (var original = storage.OpenRead(file.OriginalKey))
            await using (var target = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                // The stripper jumps about, so the stream has to allow that. Files in the local storage do.
                if (!original.CanSeek)
                    throw new InvalidOperationException("The storage does not allow reading a recording in parts.");
                AudioTools.Strip(file.ContentType, original, target);
            }
            await using var done = File.OpenRead(temporary);
            await storage.SaveAsync(file.AudioKey, done, cancellationToken);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    /// <summary>
    /// Whether the file ends before its picture does. The previews are made all the same, with the missing part grey, so
    /// only reading every pixel strictly tells a curator that there is something to ask for again.
    /// </summary>
    public static bool IsCutShort(Stream source)
    {
        try
        {
            using var image = Image.NewFromStream(source, access: Enums.Access.Sequential,
                kwargs: new VOption { { "fail_on", Enums.FailOn.Truncated } });
            // Only formats that are read line by line are read to the end, and not beyond a size, so this never holds a big picture in memory.
            if ((long)image.Width * image.Height > MaxPixelsToReadThrough)
                return false;
            image.Avg();
            return false;
        }
        catch (VipsException exception) when (EndsEarly(exception.Message))
        {
            return true;
        }
        catch (VipsException)
        {
            // Not being able to read it for another reason (memory, a library limit) says nothing about the file.
            return false;
        }
    }

    private const long MaxPixelsToReadThrough = 40_000_000;

    private static bool EndsEarly(string message) =>
        message.Contains("premature end", StringComparison.OrdinalIgnoreCase)
        || message.Contains("unexpected end", StringComparison.OrdinalIgnoreCase)
        || message.Contains("truncated", StringComparison.OrdinalIgnoreCase)
        || message.Contains("not enough data", StringComparison.OrdinalIgnoreCase)
        || message.Contains("end of file", StringComparison.OrdinalIgnoreCase);

    /// <summary>Shrinks the image to fit a square of the given size, applying the EXIF rotation and then the given one, and drops all metadata.</summary>
    private static byte[] Resize(Stream source, int size, int rotation, out int width, out int height)
    {
        using var shrunk = Image.ThumbnailStream(source, size, height: size, size: Enums.Size.Down);
        // Turning reads the picture out of order, which a picture coming straight from a file cannot do. It is small by now.
        using var inMemory = rotation == 0 ? null : shrunk.CopyMemory();
        using var turned = rotation switch
        {
            90 => inMemory!.Rot90(),
            180 => inMemory!.Rot180(),
            270 => inMemory!.Rot270(),
            _ => null,
        };
        var image = turned ?? shrunk;
        width = image.Width;
        height = image.Height;
        using var output = new MemoryStream();
        image.JpegsaveStream(output, q: 85, keep: Enums.ForeignKeep.None);
        return output.ToArray();
    }
}
