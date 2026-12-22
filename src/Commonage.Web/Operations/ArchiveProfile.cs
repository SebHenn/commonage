using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Commonage.Web.Data;
using Commonage.Web.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace Commonage.Web.Operations;

/// <summary>What a group has set up about its archive, as every page needs it.</summary>
public sealed class ArchiveIdentity(ArchiveSettings settings, IReadOnlyList<ArchiveText> texts)
{
    public const string SoftwareName = "Commonage";

    public string DefaultLanguage => settings.DefaultLanguage;
    public string? ContentLanguage => settings.ContentLanguage;
    public IReadOnlyList<string> OtherContentLanguages =>
        settings.OtherContentLanguages?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    /// <summary>
    /// What the archive's own material is written in, for the lang attribute: its main language, or else the language of
    /// its own texts. Null if it is in several languages without a main one, so that no wrong language is claimed.
    /// </summary>
    public string? MaterialLanguage => settings.ContentLanguage switch
    {
        DateLanguages.Several => null,
        { } language => language,
        null => settings.DefaultLanguage,
    };

    private static readonly HashSet<string> RightToLeftLanguages = ["ar", "he", "fa", "ur", "yi", "ps", "sd", "ug", "dv", "ckb"];

    /// <summary>
    /// The language to claim for one text of the archive's material, for the lang attribute. The archive's main language, except
    /// for a text in Arabic or Hebrew script in an archive that is not written in such a language: it would be read out in the
    /// wrong voice, so no language is claimed for it. The page marks its direction with dir="auto".
    /// </summary>
    public string? LanguageOf(string? text)
    {
        var language = MaterialLanguage;
        if (language is null || text is null || RightToLeftLanguages.Contains(language.Split('-')[0].ToLowerInvariant()))
            return language;
        return text.Any(c => c is >= '֐' and <= 'ࣿ' or >= 'יִ' and <= '﷿' or >= 'ﹰ' and <= '﻿') ? null : language;
    }

    /// <summary>Dates are read in the material's languages and in the language of whoever types them.</summary>
    public DateLanguages DateLanguagesFor(string interfaceLanguage) =>
        DateLanguages.For(settings.ContentLanguage, OtherContentLanguages, interfaceLanguage);

    public string? AccentColor => settings.AccentColor;
    public Guid? LogoId => settings.LogoId;
    public string? TimeZoneId => settings.TimeZone;
    public string? DefaultRightsUri => settings.DefaultRightsUri;
    public bool AllowSearchEngines => settings.AllowSearchEngines;
    public bool RequireTwoFactor => settings.RequireTwoFactor;
    public bool LargePhotos => settings.LargePhotos;
    public bool OfferIiif => settings.OfferIiif;
    public bool OfferOai => settings.OfferOai;
    public string? OaiContactAddress => settings.OaiContactAddress;
    public string? PublicAddress => settings.PublicAddress;
    public bool PrivacyReviewed => settings.PrivacyReviewed;
    public bool ImprintNotNeeded => settings.ImprintNotNeeded;
    public DateTime? RestoreTestedAt => settings.RestoreTestedAt;
    public int? RejectedKeptMonths => settings.RejectedKeptMonths;
    public bool AcceptVisitorNotes => settings.AcceptVisitorNotes;

    public string Name => Text(ArchiveTextKind.Name) ?? SoftwareName;

    public bool NameIsSet => Text(ArchiveTextKind.Name) is not null;

    /// <summary>The text in the reader's language, or else the archive's own, or else whatever there is.</summary>
    public string? Text(ArchiveTextKind kind)
    {
        var matching = texts.Where(t => t.Kind == kind).ToList();
        var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
        return (matching.FirstOrDefault(t => t.Language == language)
            ?? matching.FirstOrDefault(t => t.Language == settings.DefaultLanguage)
            ?? matching.FirstOrDefault())?.Text;
    }

    /// <summary>
    /// The text in every language it was written in, for an answer that is the same for every reader and may be cached.
    /// </summary>
    public IReadOnlyList<(string Language, string Text)> AllTexts(ArchiveTextKind kind) =>
        texts.Where(t => t.Kind == kind).OrderBy(t => t.Language, StringComparer.Ordinal).Select(t => (t.Language, t.Text)).ToList();

    /// <summary>Changes when the colours change, so browsers fetch the stylesheet again.</summary>
    public string BrandingVersion => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(AccentColor ?? "")))[..12];
}

/// <summary>Keeps the archive's settings at hand, because every page needs them. Saving them clears this.</summary>
public class ArchiveProfile(IServiceScopeFactory scopeFactory, IMemoryCache cache, ILogger<ArchiveProfile> logger)
{
    private const string CacheKey = "archive-identity";

    public async Task<ArchiveIdentity> GetAsync()
    {
        try
        {
            return (await cache.GetOrCreateAsync(CacheKey, async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<CommonageDbContext>();
                var settings = await db.ArchiveSettings.AsNoTracking().FirstOrDefaultAsync() ?? new ArchiveSettings();
                var texts = await db.ArchiveTexts.AsNoTracking().ToListAsync();
                return new ArchiveIdentity(settings, texts);
            }))!;
        }
        catch (Exception exception) when (exception is NpgsqlException or TimeoutException or InvalidOperationException)
        {
            // With the database gone, the health check and the error page must still answer, not fail here as well.
            logger.LogWarning(exception, "Could not read the archive's settings.");
            return new ArchiveIdentity(new ArchiveSettings(), []);
        }
    }

    public void Forget() => cache.Remove(CacheKey);
}

/// <summary>The colour a group chose for its buttons and links. White text on it, and it on white, must stay readable.</summary>
public static class AccentColor
{
    /// <summary>WCAG AA for normal text.</summary>
    public const double MinimumContrast = 4.5;

    public static bool TryParse(string? text, out (int R, int G, int B) color)
    {
        color = default;
        if (text is not { Length: 7 } || text[0] != '#' || !int.TryParse(text.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
            return false;
        color = ((value >> 16) & 255, (value >> 8) & 255, value & 255);
        return true;
    }

    public static double ContrastWithWhite((int R, int G, int B) color) => 1.05 / (Luminance(color) + 0.05);

    /// <summary>The nearest darker shade that is readable.</summary>
    public static string SuggestReadable((int R, int G, int B) color)
    {
        while (ContrastWithWhite(color) < MinimumContrast)
            color = Scale(color, 0.95);
        return Hex(color);
    }

    /// <summary>
    /// A stylesheet with the colour. Bootstrap writes its colours into each component, so changing --bs-primary alone
    /// would leave buttons and links as they are. Rules for each of them are needed.
    /// </summary>
    public static string Stylesheet(string accent)
    {
        if (!TryParse(accent, out var color))
            return "";
        var (hover, active) = (Scale(color, 0.85), Scale(color, 0.7));
        var (main, darker, darkest) = (Hex(color), Hex(hover), Hex(active));
        var light = ReadableOnDark(color);
        var lighter = ReadableOnDark(Mix(light, 0.85));
        return $$"""
            :root {
              --bs-primary: {{main}};
              --bs-primary-rgb: {{Rgb(color)}};
              --bs-link-color: {{main}};
              --bs-link-color-rgb: {{Rgb(color)}};
              --bs-link-hover-color: {{darker}};
              --bs-link-hover-color-rgb: {{Rgb(hover)}};
              --commonage-focus-color: {{main}};
            }
            .btn-primary {
              --bs-btn-bg: {{main}};
              --bs-btn-border-color: {{main}};
              --bs-btn-hover-bg: {{darker}};
              --bs-btn-hover-border-color: {{darker}};
              --bs-btn-active-bg: {{darkest}};
              --bs-btn-active-border-color: {{darkest}};
              --bs-btn-disabled-bg: {{main}};
              --bs-btn-disabled-border-color: {{main}};
              --bs-btn-focus-shadow-rgb: {{Rgb(color)}};
            }
            .btn-outline-primary {
              --bs-btn-color: {{main}};
              --bs-btn-border-color: {{main}};
              --bs-btn-hover-bg: {{main}};
              --bs-btn-hover-border-color: {{main}};
              --bs-btn-active-bg: {{darker}};
              --bs-btn-active-border-color: {{darker}};
              --bs-btn-disabled-color: {{main}};
              --bs-btn-disabled-border-color: {{main}};
              --bs-btn-focus-shadow-rgb: {{Rgb(color)}};
            }
            .nav {
              --bs-nav-link-color: {{main}};
              --bs-nav-link-hover-color: {{darker}};
            }
            .nav-pills {
              --bs-nav-pills-link-active-bg: {{main}};
            }
            .pagination {
              --bs-pagination-color: {{main}};
              --bs-pagination-hover-color: {{darker}};
              --bs-pagination-focus-color: {{darker}};
              --bs-pagination-active-bg: {{main}};
              --bs-pagination-active-border-color: {{main}};
            }
            .form-check-input:checked {
              background-color: {{main}};
              border-color: {{main}};
            }
            /* On a dark page the colour itself is too dark to read as text, so links and outlines use a lighter shade of it. */
            @media (prefers-color-scheme: dark) {
              :root {
                --bs-primary-rgb: {{Rgb(light)}};
                --bs-link-color: {{Hex(light)}};
                --bs-link-color-rgb: {{Rgb(light)}};
                --bs-link-hover-color: {{Hex(lighter)}};
                --bs-link-hover-color-rgb: {{Rgb(lighter)}};
                --commonage-focus-color: {{Hex(light)}};
              }
              .btn-outline-primary {
                --bs-btn-color: {{Hex(light)}};
                --bs-btn-border-color: {{Hex(light)}};
                --bs-btn-disabled-color: {{Hex(light)}};
                --bs-btn-disabled-border-color: {{Hex(light)}};
              }
              .nav {
                --bs-nav-link-color: {{Hex(light)}};
                --bs-nav-link-hover-color: {{Hex(lighter)}};
              }
              .pagination {
                --bs-pagination-color: {{Hex(light)}};
                --bs-pagination-hover-color: {{Hex(lighter)}};
                --bs-pagination-focus-color: {{Hex(lighter)}};
              }
            }
            """;
    }

    /// <summary>The page behind text in dark mode (surface-base of the dark roles in docs/DESIGN.md).</summary>
    private const string DarkSurface = "#161a1f";

    /// <summary>The colour mixed with white until it reads on the dark page as text (4.5:1).</summary>
    public static (int R, int G, int B) ReadableOnDark((int R, int G, int B) color)
    {
        var surface = Luminance(TryParse(DarkSurface, out var dark) ? dark : (22, 26, 31));
        while ((Luminance(color) + 0.05) / (surface + 0.05) < MinimumContrast && color != (255, 255, 255))
            color = (color.R + (255 - color.R) / 8 + 1 > 255 ? 255 : color.R + (255 - color.R) / 8 + 1,
                     color.G + (255 - color.G) / 8 + 1 > 255 ? 255 : color.G + (255 - color.G) / 8 + 1,
                     color.B + (255 - color.B) / 8 + 1 > 255 ? 255 : color.B + (255 - color.B) / 8 + 1);
        return color;
    }

    private static (int R, int G, int B) Mix((int R, int G, int B) c, double toWhite) =>
        ((int)(c.R + (255 - c.R) * (1 - toWhite)), (int)(c.G + (255 - c.G) * (1 - toWhite)), (int)(c.B + (255 - c.B) * (1 - toWhite)));

    private static string Hex((int R, int G, int B) c) => $"#{c.R:x2}{c.G:x2}{c.B:x2}";

    private static string Rgb((int R, int G, int B) c) => $"{c.R}, {c.G}, {c.B}";

    private static (int R, int G, int B) Scale((int R, int G, int B) c, double factor) =>
        ((int)(c.R * factor), (int)(c.G * factor), (int)(c.B * factor));

    private static double Luminance((int R, int G, int B) c)
    {
        static double Channel(int value)
        {
            var share = value / 255.0;
            return share <= 0.03928 ? share / 12.92 : Math.Pow((share + 0.055) / 1.055, 2.4);
        }
        return (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
    }
}
