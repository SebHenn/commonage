using System.Text;
using Commonage.Web.Media;

namespace Commonage.Tests;

/// <summary>What photo software wrote into a file becomes the starting point of a draft, and nothing else is trusted. Needs no Docker.</summary>
public class EmbeddedTextTests
{
    private const string Xmp = """
        <?xpacket begin="" id="W5M0MpCehiHzreSzNTczkc9d"?>
        <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
        <rdf:Description xmlns:dc="http://purl.org/dc/elements/1.1/">
        <dc:title><rdf:Alt><rdf:li xml:lang="en">Mill</rdf:li><rdf:li xml:lang="x-default">Mühle im Frühling</rdf:li></rdf:Alt></dc:title>
        <dc:description><rdf:Alt><rdf:li xml:lang="x-default">Die alte Mühle, 1953.
        Links der Müller.</rdf:li></rdf:Alt></dc:description>
        </rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end="w"?>
        """;

    private static byte[] Iptc(params (int Dataset, string Text)[] fields)
    {
        var bytes = new List<byte>();
        foreach (var (dataset, text) in fields)
        {
            var value = Encoding.Latin1.GetBytes(text);
            bytes.AddRange([0x1C, 2, (byte)dataset, (byte)(value.Length >> 8), (byte)value.Length]);
            bytes.AddRange(value);
        }

        // JPEG files keep the records in a Photoshop block: a signature, then an 8BIM resource numbered 0x0404.
        var records = bytes.ToArray();
        var block = new List<byte>(Encoding.ASCII.GetBytes("Photoshop 3.0\0"));
        block.AddRange("8BIM"u8.ToArray());
        block.AddRange([0x04, 0x04, 0x00, 0x00, (byte)(records.Length >> 24), (byte)(records.Length >> 16), (byte)(records.Length >> 8), (byte)records.Length]);
        block.AddRange(records);
        if (records.Length % 2 == 1)
            block.Add(0);
        return [.. block];
    }

    private static MemoryStream PictureWith(string field, byte[] blob)
    {
        using var picture = NetVips.Image.NewFromBuffer(TestData.Photo);
        using var copy = picture.Mutate(image => image.Set(NetVips.GValue.BlobType, field, blob));
        return new MemoryStream(copy.JpegsaveBuffer());
    }

    [Fact]
    public void A_title_and_a_caption_written_with_photo_software_are_read_from_the_file()
    {
        var fromXmp = EmbeddedTexts.Read(PictureWith("xmp-data", Encoding.UTF8.GetBytes(Xmp)));

        Assert.Equal("Mühle im Frühling", fromXmp?.Title);
        Assert.Equal("Die alte Mühle, 1953.\nLinks der Müller.", fromXmp?.Caption?.Replace("\r\n", "\n").Replace("        ", ""));

        var fromIptc = EmbeddedTexts.Read(PictureWith("iptc-data", Iptc((5, "Scheune"), (120, "Die Scheune nach dem Sturm"))));
        Assert.Equal("Scheune", fromIptc?.Title);
        Assert.Equal("Die Scheune nach dem Sturm", fromIptc?.Caption);
    }

    [Fact]
    public void A_file_without_text_or_with_a_broken_packet_gives_nothing_and_no_error()
    {
        Assert.Null(EmbeddedTexts.Read(new MemoryStream(TestData.Photo)));
        Assert.Null(EmbeddedTexts.Read(PictureWith("xmp-data", "<x:xmpmeta><unclosed".Select(c => (byte)c).ToArray())));
        // An external entity must not be fetched, whatever the packet asks for.
        var hostile = """<?xml version="1.0"?><!DOCTYPE x [<!ENTITY e SYSTEM "file:///etc/passwd">]><x>&e;</x>""";
        Assert.Null(EmbeddedTexts.Read(PictureWith("xmp-data", Encoding.UTF8.GetBytes(hostile))));
    }

    [Fact]
    public void Control_characters_go_and_a_long_text_is_cut_without_splitting_a_character()
    {
        Assert.Equal("Two lines", EmbeddedTexts.Clean("Two\u0000\r\nlines", 100, singleLine: true));
        var cut = EmbeddedTexts.Clean(new string('a', 298) + "𠮷田", 300, singleLine: true)!;
        Assert.True(cut.Length <= 300);
        Assert.DoesNotContain('\uFFFD', cut);
        Assert.True(string.IsNullOrEmpty(cut) || !char.IsHighSurrogate(cut[^1]));
        // A pair that would end one past the limit is left out, which the database column would refuse.
        Assert.True(EmbeddedTexts.Clean(new string('a', 299) + "𠮷", 300, singleLine: true)!.Length <= 300);
        Assert.Equal("Abc", EmbeddedTexts.Clean("A\u202Ebc", 100, singleLine: true));
    }
}
