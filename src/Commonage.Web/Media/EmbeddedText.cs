using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Commonage.Web.Media;

/// <summary>A title and a caption that someone wrote into a picture file with their photo software.</summary>
public record EmbeddedText(string? Title, string? Caption);

/// <summary>
/// Reads the title and caption that photo software writes into a file (IPTC, and XMP's dc:title and dc:description), so a draft
/// made from a scan starts with what its owner already wrote. Only suggestions for a curator to review: never published by
/// itself. The file is from a stranger or an old shoebox, so the reading is bounded and takes nothing but text. Dates are not
/// read: a scanner stamps the day of scanning.
/// </summary>
public static class EmbeddedTexts
{
    public const int MaxTitleLength = 300;
    public const int MaxCaptionLength = 4000;

    /// <summary>What is saved of one field of the file: more than this is not a title or a caption.</summary>
    private const int MaxFieldBytes = 64 * 1024;

    private const int MaxXmpBytes = 1024 * 1024;

    /// <summary>Null if the file carries neither.</summary>
    public static EmbeddedText? Read(Stream image)
    {
        byte[]? iptc = null, xmp = null;
        try
        {
            using var picture = NetVips.Image.NewFromStream(image, access: NetVips.Enums.Access.Sequential);
            iptc = Blob(picture, "iptc-data");
            xmp = Blob(picture, "xmp-data");
        }
        catch (NetVips.VipsException)
        {
            return null;
        }

        var (iptcTitle, iptcCaption) = ReadIptc(iptc);
        var (xmpTitle, xmpCaption) = ReadXmp(xmp);
        var title = Clean(xmpTitle ?? iptcTitle, MaxTitleLength, singleLine: true);
        var caption = Clean(xmpCaption ?? iptcCaption, MaxCaptionLength, singleLine: false);
        return title is null && caption is null ? null : new EmbeddedText(title, caption);
    }

    private static byte[]? Blob(NetVips.Image picture, string field)
    {
        try
        {
            return picture.Contains(field) && picture.Get(field) is byte[] bytes && bytes.Length <= MaxXmpBytes ? bytes : null;
        }
        catch (NetVips.VipsException)
        {
            return null;
        }
    }

    /// <summary>IPTC-IIM: records of 0x1C, record number, dataset number and a two-byte length. 2:5 is the object name, 2:120 the caption.</summary>
    internal static (string? Title, string? Caption) ReadIptc(byte[]? data)
    {
        data = PhotoshopIptc(data);
        if (data is null)
            return (null, null);
        string? title = null, caption = null;
        var utf8 = false;
        var position = 0;
        while (position + 5 <= data.Length && data[position] == 0x1C)
        {
            int record = data[position + 1], dataset = data[position + 2];
            int length = (data[position + 3] << 8) | data[position + 4];
            position += 5;
            // An extended length (high bit set) is far beyond a title or a caption.
            if ((length & 0x8000) != 0 || position + length > data.Length)
                break;
            var value = data.AsSpan(position, length);
            position += length;
            if (record == 1 && dataset == 90)
                utf8 = value.SequenceEqual("\u001b%G"u8);
            else if (record == 2 && length <= MaxFieldBytes)
            {
                if (dataset == 5)
                    title ??= Decode(value, utf8);
                else if (dataset == 120)
                    caption ??= Decode(value, utf8);
            }
        }

        return (title, caption);
    }

    /// <summary>
    /// The IPTC records out of the Photoshop block that JPEG files keep them in ("Photoshop 3.0", then 8BIM resources, the one
    /// numbered 0x0404 holding the records). Data that is not wrapped that way is taken as the records themselves.
    /// </summary>
    internal static byte[]? PhotoshopIptc(byte[]? data)
    {
        if (data is null || !data.AsSpan().StartsWith("Photoshop 3.0\0"u8))
            return data;
        var position = "Photoshop 3.0\0"u8.Length;
        while (position + 12 <= data.Length && data.AsSpan(position, 4).SequenceEqual("8BIM"u8))
        {
            var id = (data[position + 4] << 8) | data[position + 5];
            // A name as one length byte and its text, the whole padded to an even number of bytes.
            var nameLength = data[position + 6];
            var afterName = position + 6 + ((1 + nameLength + 1) & ~1);
            if (afterName + 4 > data.Length)
                return null;
            var size = (long)((uint)data[afterName] << 24 | (uint)data[afterName + 1] << 16 | (uint)data[afterName + 2] << 8 | data[afterName + 3]);
            var start = afterName + 4;
            if (size < 0 || start + size > data.Length)
                return null;
            if (id == 0x0404)
                return data.AsSpan(start, (int)size).ToArray();
            position = (int)(start + size + (size & 1));
        }

        return null;
    }

    private static string Decode(ReadOnlySpan<byte> bytes, bool utf8)
    {
        if (utf8 || IsValidUtf8(bytes))
            return Encoding.UTF8.GetString(bytes);
        // Older software wrote its own code page; Latin-1 keeps every byte as a letter rather than losing the text.
        return Encoding.Latin1.GetString(bytes);
    }

    private static bool IsValidUtf8(ReadOnlySpan<byte> bytes) =>
        System.Text.Unicode.Utf8.IsValid(bytes);

    /// <summary>The text of dc:title and dc:description, the language-neutral one when there are several.</summary>
    internal static (string? Title, string? Caption) ReadXmp(byte[]? data)
    {
        if (data is null)
            return (null, null);
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaxXmpBytes,
            };
            // Anything before the first tag is skipped.
            var start = Math.Max(Array.IndexOf(data, (byte)'<'), 0);
            using var stream = new MemoryStream(data, start, data.Length - start);
            using var reader = XmlReader.Create(stream, settings);
            var document = XDocument.Load(reader);
            XNamespace dc = "http://purl.org/dc/elements/1.1/", rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
            return (First(document, dc + "title"), First(document, dc + "description"));

            string? First(XDocument xml, XName name)
            {
                var property = xml.Descendants(name).FirstOrDefault();
                if (property is null)
                    return null;
                var items = property.Descendants(rdf + "li").ToList();
                var chosen = items.FirstOrDefault(li => (string?)li.Attribute(XNamespace.Xml + "lang") == "x-default") ?? items.FirstOrDefault();
                return chosen?.Value ?? (property.HasElements ? null : property.Value);
            }
        }
        catch (Exception exception) when (exception is XmlException or InvalidOperationException or ArgumentException)
        {
            return (null, null);
        }
    }

    /// <summary>Control characters removed, white space tidied, cut at the limit without splitting a character; null when nothing is left.</summary>
    public static string? Clean(string? text, int maxLength, bool singleLine)
    {
        if (text is null)
            return null;
        var builder = new StringBuilder(Math.Min(text.Length, maxLength + 2));
        foreach (var rune in text.EnumerateRunes())
        {
            // Never past the limit, not even by the second half of a pair.
            if (builder.Length + rune.Utf16SequenceLength > maxLength)
                break;
            if (singleLine && (rune.Value is '\n' or '\r' or '\t'))
                builder.Append(' ');
            // Controls go, and so do the characters that turn text around (a title must not read backwards in a list).
            else if ((!Rune.IsControl(rune) || rune.Value is '\n' or '\r' or '\t') && rune.Value is not (>= 0x202A and <= 0x202E) and not (>= 0x2066 and <= 0x2069))
                builder.Append(rune.ToString());
        }

        var result = builder.ToString().Trim();
        if (singleLine)
            result = string.Join(' ', result.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        // A cut can never leave half of a surrogate pair, because whole runes were appended.
        return result.Length == 0 ? null : result;
    }
}
