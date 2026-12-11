using System.Security.Cryptography;

namespace Commonage.Web.Domain;

/// <summary>
/// An invitation to contribute, such as "Share your photos of the Mill Street flood". Anyone with its address can
/// submit material to <see cref="Collection"/>. The address contains a random token, so the form cannot be found
/// without the link. Curators switch a link off instead of deleting it, so contributions keep their origin.
/// </summary>
public class ContributionLink
{
    public const int TitleMaxLength = 200;
    public const int IntroductionMaxLength = 4000;

    public int Id { get; set; }
    public required string Title { get; set; }
    public string? Introduction { get; set; }

    public int CollectionId { get; set; }
    public Collection Collection { get; set; } = null!;

    /// <summary>Random, URL-safe and part of the link's address. See <see cref="NewToken"/>.</summary>
    public required string Token { get; init; }

    public bool IsActive { get; set; } = true;

    /// <summary>
    /// A curator chose to invite visitors to this link from the collection's public page. Off by default, because a link
    /// is otherwise only known to the people it was given to, and showing it gives that up.
    /// </summary>
    public bool InviteOnCollectionPage { get; set; }
    public DateTime CreatedAt { get; set; }

    public List<Contribution> Contributions { get; set; } = [];

    /// <summary>Small letters and digits without i, l, o and u, which are easy to mistake for others (Crockford's base 32).</summary>
    private const string TokenAlphabet = "0123456789abcdefghjkmnpqrstvwxyz"; // gitleaks:allow (the alphabet tokens are drawn from, not a secret)

    /// <summary>
    /// 80 random bits as four groups of four, such as "7k3m-q9xd-2hfa-vn4c": a poster is typed by hand, on a phone.
    /// Links made before this have 128 bits with capitals and small letters, and keep working as they are written.
    /// </summary>
    public static string NewToken() => Grouped(RandomNumberGenerator.GetString(TokenAlphabet, 16));

    /// <summary>
    /// What was probably meant by a typed token: capitals, left out hyphens, "o" for zero and "i" or "l" for one do not
    /// matter. Anything that cannot be such a token comes back unchanged.
    /// </summary>
    public static string AsTyped(string token)
    {
        var letters = token.Replace("-", "").ToLowerInvariant().Replace('o', '0').Replace('i', '1').Replace('l', '1');
        return letters.Length == 16 && letters.All(TokenAlphabet.Contains) ? Grouped(letters) : token;
    }

    private static string Grouped(string letters) => $"{letters[..4]}-{letters[4..8]}-{letters[8..12]}-{letters[12..]}";
}
