using System.Globalization;
using System.Net.Mail;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Commonage.Web.Operations;
using Microsoft.EntityFrameworkCore;

namespace Commonage.Web.Search;

/// <summary>What an admin may type for the address of the archive and the address for harvesters.</summary>
public static class OaiAddresses
{
    /// <summary>https://host or https://host:port, with no path, query, fragment or user name.</summary>
    public static bool IsPublicAddress(string text) =>
        text.Length <= 200
        && Uri.TryCreate(text, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && string.IsNullOrEmpty(uri.UserInfo) && uri.PathAndQuery == "/" && string.IsNullOrEmpty(uri.Fragment)
        && (uri.Host.Contains('.') || uri.IsLoopback)
        && !text.Any(char.IsWhiteSpace);

    public static bool IsEmailAddress(string text) =>
        text.Length <= 200 && !text.Any(char.IsWhiteSpace)
        && MailAddress.TryCreate(text, out var address) && address.Address == text && address.Host.Contains('.');
}

/// <summary>
/// <c>/oai</c>, the Open Archives Initiative protocol (OAI-PMH 2.0) with simple Dublin Core (<c>oai_dc</c>). It is a second door
/// onto what <see cref="PublicFeeds"/> already shows, to the same readers and nothing else: an item is a record only if it is
/// visible and either a curator's own or a contribution whose contributor agreed to sharing beyond the website. Every field comes
/// from <see cref="PublicItemRecord"/>, which is an allow-list. Anything else (unknown, unpublished, embargoed, in the bin, no
/// consent) answers as an item that never existed. With the setting off, or without the two addresses an admin must give, the
/// address is the same empty 404 as any other. docs/plan-m33-oai-pmh.md has the reasons.
/// </summary>
public static class OaiPmh
{
    public const string Path = "/oai";

    private static readonly XNamespace Oai = "http://www.openarchives.org/OAI/2.0/";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace OaiDc = "http://www.openarchives.org/OAI/2.0/oai_dc/";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    private const string CacheControl = "public, max-age=600";
    private const int MaxArguments = 6;
    private const int MaxArgumentLength = 300;

    public static void MapOaiPmh(this WebApplication app) => app.MapGet(Path, ServeAsync);

    /// <summary>The items that are records: exactly the ones the feed lists.</summary>
    public static IQueryable<ArchiveItem> Eligible(CommonageDbContext db) =>
        db.VisibleItems.Where(i => i.Contribution == null || i.Contribution.ConsentCoversSharing);

    /// <summary>
    /// The day of the last change a visitor could have seen. An item is public from <c>PublishedAt</c> (for an embargoed item, the
    /// day the embargo ends), so an edit made before that never counts.
    /// </summary>
    public static DateTime Stamp(ArchiveItem item) =>
        item.PublishedAt is { } published && published > item.UpdatedAt ? published : item.UpdatedAt;

    private static string Day(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static async Task<IResult> ServeAsync(
        HttpContext context, CommonageDbContext db, ArchiveProfile profile, TimeProvider clock, CancellationToken cancellationToken)
    {
        var identity = await profile.GetAsync();
        if (!identity.OfferOai || !identity.AllowSearchEngines || identity.PublicAddress is not { } address || identity.OaiContactAddress is not { } contact
            || !Uri.TryCreate(address, UriKind.Absolute, out var addressUri))
            return Results.NotFound();

        var arguments = new Dictionary<string, string>(StringComparer.Ordinal);
        var badArgument = context.Request.Query.Count > MaxArguments;
        foreach (var (key, values) in context.Request.Query)
        {
            // A repeated argument, or one that is long, is refused whole.
            if (values.Count != 1 || values[0]!.Length > MaxArgumentLength || key.Length > MaxArgumentLength)
                badArgument = true;
            else
                arguments[key] = values[0]!;
        }

        context.Response.Headers.CacheControl = CacheControl;
        var now = clock.GetUtcNow().UtcDateTime;
        var baseUrl = $"{address}{Path}";

        XElement Reply(XElement? content, string? verb = null, bool withArguments = false, string? errorCode = null, string? errorText = null)
        {
            var request = new XElement(Oai + "request", baseUrl);
            if (withArguments)
            {
                if (verb is not null)
                    request.SetAttributeValue("verb", verb);
                foreach (var (key, value) in arguments.Where(a => a.Key is "identifier" or "metadataPrefix").OrderBy(a => a.Key, StringComparer.Ordinal))
                    request.SetAttributeValue(key, Text(value));
            }
            return new XElement(Oai + "OAI-PMH",
                new XAttribute(XNamespace.Xmlns + "xsi", Xsi.NamespaceName),
                new XAttribute(Xsi + "schemaLocation", $"{Oai.NamespaceName} http://www.openarchives.org/OAI/2.0/OAI-PMH.xsd"),
                new XElement(Oai + "responseDate", now.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)),
                request,
                errorCode is null ? content : new XElement(Oai + "error", new XAttribute("code", errorCode), errorText));
        }

        IResult Xml(XElement root) => Results.Text(new XDeclaration("1.0", "utf-8", null) + "\n" + root.ToString(SaveOptions.DisableFormatting), "text/xml", Encoding.UTF8);
        IResult Error(string code, string text, string? verb = null) => Xml(Reply(null, verb, verb is not null, code, text));

        if (badArgument)
            return Error("badArgument", "The request has repeated, unknown or too many arguments.");
        if (!arguments.TryGetValue("verb", out var verb))
            return Error("badVerb", "The request has no verb.");

        bool Only(params string[] allowed) => arguments.Keys.All(k => k == "verb" || allowed.Contains(k));

        switch (verb)
        {
            case "Identify":
            {
                if (!Only())
                    return Error("badArgument", "Identify takes no arguments.", verb);
                var earliest = await Eligible(db).AsNoTracking()
                    .Select(i => i.PublishedAt != null && i.PublishedAt > i.UpdatedAt ? i.PublishedAt.Value : i.UpdatedAt)
                    .OrderBy(stamp => stamp).Take(1).ToListAsync(cancellationToken);
                var first = earliest.Count == 0 ? now : earliest[0];
                return Xml(Reply(new XElement(Oai + verb,
                    new XElement(Oai + "repositoryName", Text(identity.Name)),
                    new XElement(Oai + "baseURL", baseUrl),
                    new XElement(Oai + "protocolVersion", "2.0"),
                    new XElement(Oai + "adminEmail", Text(contact)),
                    new XElement(Oai + "earliestDatestamp", Day(first)),
                    new XElement(Oai + "deletedRecord", "no"),
                    new XElement(Oai + "granularity", "YYYY-MM-DD")), verb, true));
            }

            case "ListMetadataFormats":
            {
                if (!Only("identifier"))
                    return Error("badArgument", "ListMetadataFormats takes only an identifier.", verb);
                if (arguments.TryGetValue("identifier", out var named) && await FindAsync(db, addressUri, named, cancellationToken) is null)
                    return Error("idDoesNotExist", "There is no such record.", verb);
                return Xml(Reply(new XElement(Oai + verb,
                    new XElement(Oai + "metadataFormat",
                        new XElement(Oai + "metadataPrefix", "oai_dc"),
                        new XElement(Oai + "schema", "http://www.openarchives.org/OAI/2.0/oai_dc.xsd"),
                        new XElement(Oai + "metadataNamespace", OaiDc.NamespaceName))), verb, true));
            }

            case "ListSets":
            {
                if (!Only())
                    return Error("badArgument", "ListSets takes no arguments.", verb);
                // A collection counts only through its eligible items, so one with nothing to harvest is not listed.
                var sets = await db.Collections.AsNoTracking()
                    .Where(c => Eligible(db).Any(i => i.CollectionId == c.Id))
                    .OrderBy(c => c.Id)
                    .Select(c => new { c.Id, c.Title })
                    .ToListAsync(cancellationToken);
                if (sets.Count == 0)
                    return Error("noSetHierarchy", "This repository has no sets.", verb);
                return Xml(Reply(new XElement(Oai + verb, sets.Select(s => new XElement(Oai + "set",
                    new XElement(Oai + "setSpec", s.Id.ToString(CultureInfo.InvariantCulture)),
                    new XElement(Oai + "setName", Text(s.Title))))), verb, true));
            }

            case "GetRecord":
            {
                if (!Only("identifier", "metadataPrefix") || !arguments.ContainsKey("identifier") || !arguments.ContainsKey("metadataPrefix"))
                    return Error("badArgument", "GetRecord needs an identifier and a metadataPrefix, and nothing else.", verb);
                if (arguments["metadataPrefix"] != "oai_dc")
                    return Error("cannotDisseminateFormat", "Only oai_dc is offered.", verb);
                var id = await FindAsync(db, addressUri, arguments["identifier"], cancellationToken);
                if (id is null)
                    return Error("idDoesNotExist", "There is no such record.", verb);

                var item = await Eligible(db).Include(i => i.Collection).Include(i => i.Contribution).Include(i => i.Tags)
                    .AsNoTracking().FirstAsync(i => i.Id == id, cancellationToken);
                var files = await db.VisibleMedia.Where(f => f.ArchiveItemId == item.Id && f.Status == ProcessingStatus.Ready)
                    .OrderBy(f => f.Position).ThenBy(f => f.Id).AsNoTracking().ToListAsync(cancellationToken);
                var record = PublicItemRecord.From(item, files, identity, address, await VisiblePeople.DeceasedOfItemAsync(db, item.Id, cancellationToken));
                return Xml(Reply(new XElement(Oai + verb, new XElement(Oai + "record",
                    Header(item, addressUri), Metadata(record, identity))), verb, true));
            }

            default:
                // The lists come with the second part of M33.
                return Error("badVerb", "The verb is not supported.");
        }
    }

    private static XElement Header(ArchiveItem item, Uri address) =>
        new(Oai + "header",
            new XElement(Oai + "identifier", Identifier(address, item.Id)),
            new XElement(Oai + "datestamp", Day(Stamp(item))),
            new XElement(Oai + "setSpec", item.CollectionId.ToString(CultureInfo.InvariantCulture)));

    public static string Identifier(Uri address, int id) => $"oai:{address.Authority}:{id.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The id of an eligible item that the identifier names, or null for anything else.</summary>
    private static async Task<int?> FindAsync(CommonageDbContext db, Uri address, string identifier, CancellationToken cancellationToken)
    {
        var prefix = $"oai:{address.Authority}:";
        if (!identifier.StartsWith(prefix, StringComparison.Ordinal)
            || !int.TryParse(identifier.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            || Identifier(address, id) != identifier)
            return null;
        return await Eligible(db).AnyAsync(i => i.Id == id, cancellationToken) ? id : null;
    }

    private static XElement Metadata(PublicItemRecord record, ArchiveIdentity identity)
    {
        // What curators wrote is in the material's language, as in the feed.
        XAttribute? Language() => identity.MaterialLanguage is { } language ? new XAttribute(XNamespace.Xml + "lang", language) : null;
        XElement Element(string name, string? value) => new(Dc + name, Language(), Text(value!));

        var dc = new XElement(OaiDc + "dc",
            new XAttribute(XNamespace.Xmlns + "oai_dc", OaiDc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "dc", Dc.NamespaceName),
            new XAttribute(Xsi + "schemaLocation", $"{OaiDc.NamespaceName} http://www.openarchives.org/OAI/2.0/oai_dc.xsd"));
        dc.Add(Element("title", record.Title));
        if (record.Description is not null) dc.Add(Element("description", record.Description));
        if (record.DateText is not null) dc.Add(Element("date", record.DateText));
        if (record.Credit is not null) dc.Add(Element("creator", record.Credit));
        if (record.Rights is not null) dc.Add(new XElement(Dc + "rights", Text(record.Rights)));
        if (record.Language is not null) dc.Add(new XElement(Dc + "language", Text(record.Language)));
        foreach (var subject in record.Subjects.Concat(record.DeceasedPeople))
            dc.Add(Element("subject", subject));
        dc.Add(new XElement(Dc + "identifier", Text(record.Identifier)));
        if (record.Type is not null) dc.Add(new XElement(Dc + "type", Text(record.Type)));
        return new XElement(Oai + "metadata", dc);
    }

    /// <summary>A pasted text can hold control characters, and one of them makes XML unreadable as a whole.</summary>
    private static string Text(string text)
    {
        // By character, not by UTF-16 unit, so an emoji or a rare Han character stays whole.
        var written = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var value = rune.Value;
            if (value is 0x9 or 0xA or 0xD or (>= 0x20 and <= 0xD7FF) or (>= 0xE000 and <= 0xFFFD) or (>= 0x10000 and <= 0x10FFFF))
                written.Append(rune.ToString());
        }
        return written.ToString();
    }
}
