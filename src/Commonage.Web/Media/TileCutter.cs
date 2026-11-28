using NetVips;

namespace Commonage.Web.Media;

/// <summary>Cuts a photo into the tiles of a <see cref="TileLayout"/> and stores them in one folder.</summary>
public static class TileCutter
{
    private const int Quality = 85;

    /// <summary>
    /// Reads the source once and writes every tile of every level through the storage. The source is one of our own pictures
    /// (preview or large), never an original. It is copied into memory first, so that cutting never seeks in the stream, and each
    /// level is made from the one above it by halving, as a viewer reads them.
    /// </summary>
    /// <param name="preview">The preview's size, when the tiles come from the large copy.</param>
    /// <returns>The layout that was cut.</returns>
    /// <exception cref="VipsException">The source breaks the image library.</exception>
    /// <exception cref="InvalidDataException">The source is larger than <see cref="TileQueries.MaxSourceSide"/>.</exception>
    public static async Task<TileLayout> CutAsync(
        Stream source, IFileStorage storage, string folder, (int Width, int Height)? preview, CancellationToken cancellationToken)
    {
        using var decoded = Image.NewFromStream(source);
        if (Math.Max(decoded.Width, decoded.Height) > TileQueries.MaxSourceSide)
            throw new InvalidDataException($"The picture is {decoded.Width} × {decoded.Height} pixels, larger than zoom pictures are cut from.");
        var layout = new TileLayout(decoded.Width, decoded.Height, preview);
        using var full = decoded.CopyMemory();

        Image level = full;
        var levelScale = 1;
        try
        {
            foreach (var scale in layout.ScaleFactors)
            {
                if (scale != levelScale)
                {
                    var (width, height) = layout.Level(scale);
                    var smaller = level.Resize(width / (double)level.Width, vscale: height / (double)level.Height);
                    var inMemory = smaller.CopyMemory();
                    smaller.Dispose();
                    if (!ReferenceEquals(level, full))
                        level.Dispose();
                    level = inMemory;
                    levelScale = scale;
                    if (level.Width != width || level.Height != height)
                        throw new VipsException($"A level came out as {level.Width} × {level.Height}, not {width} × {height}.");
                }

                var (columns, rows) = layout.Grid(scale);
                for (var row = 0; row < rows; row++)
                    for (var column = 0; column < columns; column++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var box = layout.Box(scale, column, row);
                        using var tile = level.Crop(column * TileLayout.TileSize, row * TileLayout.TileSize, box.PictureWidth, box.PictureHeight);
                        using var bytes = new MemoryStream();
                        tile.JpegsaveStream(bytes, q: Quality, keep: Enums.ForeignKeep.None);
                        bytes.Position = 0;
                        await storage.SaveAsync(folder + TileLayout.TileName(scale, column, row), bytes, cancellationToken);
                    }
            }
        }
        finally
        {
            if (!ReferenceEquals(level, full))
                level.Dispose();
        }
        return layout;
    }
}
