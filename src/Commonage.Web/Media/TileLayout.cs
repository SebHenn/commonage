using System.Globalization;

namespace Commonage.Web.Media;

/// <summary>What a request for part of a zoom picture asks for, once it has been checked against the layout.</summary>
public enum TileRequestKind
{
    /// <summary>One tile of one level.</summary>
    Tile,

    /// <summary>The copy the tiles were cut from, whole.</summary>
    Source,

    /// <summary>The preview, when the tiles were cut from the large copy.</summary>
    Preview,
}

public readonly record struct TileRequest(TileRequestKind Kind, int Scale = 1, int Column = 0, int Row = 0);

/// <summary>One tile: where it lies in the source (<c>X</c>, <c>Y</c>, <c>Width</c>, <c>Height</c>) and how big it is as a picture.</summary>
public readonly record struct TileBox(int Scale, int Column, int Row, int X, int Y, int Width, int Height, int PictureWidth, int PictureHeight);

/// <summary>
/// The static tiles of one photo, as IIIF Image API 3.0 level 0 asks for them: 512 pixel squares, one level for each power of
/// two up to the first that fits the whole photo into one tile. Pure arithmetic and strict reading of addresses, with nothing
/// read from disk, so the same rules cut the tiles and decide what a request may ask for.
/// </summary>
public sealed class TileLayout
{
    public const int TileSize = 512;

    /// <summary>A number in an address has at most this many digits.</summary>
    public const int MaxDigits = 5;

    public int Width { get; }
    public int Height { get; }

    /// <summary>The preview's size when the tiles come from the large copy, so that a viewer can ask for the picture visitors already get.</summary>
    public (int Width, int Height)? Preview { get; }

    public IReadOnlyList<int> ScaleFactors { get; }

    public TileLayout(int width, int height, (int Width, int Height)? preview = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        Width = width;
        Height = height;
        Preview = preview is { } p && (p.Width < width || p.Height < height) ? p : null;
        var factors = new List<int> { 1 };
        while (Level(factors[^1]).Width > TileSize || Level(factors[^1]).Height > TileSize)
            factors.Add(factors[^1] * 2);
        ScaleFactors = factors;
    }

    /// <summary>Photos this small fit into one tile, so zooming has nothing to add.</summary>
    public static bool NeedsTiles(int width, int height) => Math.Max(width, height) > TileSize;

    public (int Width, int Height) Level(int scale) => (CeilingDivide(Width, scale), CeilingDivide(Height, scale));

    public (int Columns, int Rows) Grid(int scale)
    {
        var (width, height) = Level(scale);
        return (CeilingDivide(width, TileSize), CeilingDivide(height, TileSize));
    }

    public int TileCount => ScaleFactors.Sum(s => { var (columns, rows) = Grid(s); return columns * rows; });

    public TileBox Box(int scale, int column, int row)
    {
        var (levelWidth, levelHeight) = Level(scale);
        var x = column * TileSize * scale;
        var y = row * TileSize * scale;
        return new TileBox(scale, column, row, x, y,
            Math.Min(TileSize * scale, Width - x), Math.Min(TileSize * scale, Height - y),
            Math.Min(TileSize, levelWidth - column * TileSize), Math.Min(TileSize, levelHeight - row * TileSize));
    }

    public IEnumerable<TileBox> Tiles()
    {
        foreach (var scale in ScaleFactors)
        {
            var (columns, rows) = Grid(scale);
            for (var row = 0; row < rows; row++)
                for (var column = 0; column < columns; column++)
                    yield return Box(scale, column, row);
        }
    }

    /// <summary>The sizes a viewer may ask for whole: the top level, the preview and the source itself.</summary>
    public IReadOnlyList<(int Width, int Height)> Sizes()
    {
        var sizes = new List<(int, int)> { Level(ScaleFactors[^1]) };
        if (Preview is { } preview && !sizes.Contains(preview))
            sizes.Add(preview);
        if (!sizes.Contains((Width, Height)))
            sizes.Add((Width, Height));
        return sizes;
    }

    /// <summary>The storage name of a tile inside the folder of its generation.</summary>
    public static string TileName(int scale, int column, int row) => $"{scale}-{column}-{row}.jpg";

    /// <summary>
    /// Reads the parts of <c>{region}/{size}/{rotation}/{quality}.{format}</c>. Only what the stored files can answer is accepted:
    /// one tile of the grid at its own size, or a whole size from <see cref="Sizes"/>; no rotation, one quality, JPEG. Returns null
    /// for everything else, which is the same answer as for an address that does not exist.
    /// </summary>
    public TileRequest? Resolve(string region, string size, string rotation, string file)
    {
        if (rotation != "0" || file != "default.jpg")
            return null;

        if (region == "full")
        {
            if (size == "max")
                return new TileRequest(TileRequestKind.Source);
            return TrySize(size, out var width, out var height) ? WholeSize(width, height) : null;
        }

        if (!TryRegion(region, out var x, out var y, out var regionWidth, out var regionHeight)
            || !TrySize(size, out var pictureWidth, out var pictureHeight))
            return null;
        foreach (var scale in ScaleFactors)
        {
            var step = TileSize * scale;
            if (x % step != 0 || y % step != 0)
                continue;
            var column = x / step;
            var row = y / step;
            var (columns, rows) = Grid(scale);
            if (column >= columns || row >= rows)
                continue;
            var box = Box(scale, column, row);
            if (box.Width == regionWidth && box.Height == regionHeight
                && box.PictureWidth == pictureWidth && (pictureHeight is null || box.PictureHeight == pictureHeight))
                return new TileRequest(TileRequestKind.Tile, scale, column, row);
        }
        return null;
    }

    private TileRequest? WholeSize(int width, int? height)
    {
        var top = Level(ScaleFactors[^1]);
        if (width == top.Width && (height is null || height == top.Height))
            return new TileRequest(TileRequestKind.Tile, ScaleFactors[^1]);
        if (Preview is { } preview && width == preview.Width && (height is null || height == preview.Height))
            return new TileRequest(TileRequestKind.Preview);
        if (width == Width && (height is null || height == Height))
            return new TileRequest(TileRequestKind.Source);
        return null;
    }

    private static bool TryRegion(string region, out int x, out int y, out int width, out int height)
    {
        x = y = width = height = 0;
        var parts = region.Split(',');
        return parts.Length == 4 && TryNumber(parts[0], out x) && TryNumber(parts[1], out y)
            && TryNumber(parts[2], out width) && TryNumber(parts[3], out height) && width > 0 && height > 0;
    }

    /// <summary><c>w,h</c> or <c>w,</c>, which viewers differ in using. Neither number is 0.</summary>
    private static bool TrySize(string size, out int width, out int? height)
    {
        width = 0;
        height = null;
        var parts = size.Split(',');
        if (parts.Length != 2 || !TryNumber(parts[0], out width) || width == 0)
            return false;
        if (parts[1].Length == 0)
            return true;
        if (!TryNumber(parts[1], out var parsed) || parsed == 0)
            return false;
        height = parsed;
        return true;
    }

    /// <summary>
    /// ASCII digits only: no sign, no space, no digits of other scripts, no leading zero unless the number is exactly 0, and at
    /// most <see cref="MaxDigits"/> of them.
    /// </summary>
    public static bool TryNumber(string text, out int number)
    {
        number = 0;
        if (text.Length is 0 or > MaxDigits || (text.Length > 1 && text[0] == '0') || !text.All(char.IsAsciiDigit))
            return false;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    private static int CeilingDivide(int number, int by) => (number + by - 1) / by;
}
