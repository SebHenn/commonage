using Commonage.Web.Domain;
using FsCheck;
using FsCheck.Xunit;

namespace Commonage.Tests;

/// <summary>Dates are read in the archive's languages and in the reader's, and what people were told they can write means the same everywhere.</summary>
public class DateLanguageTests
{
    private static string Read(string text, DateLanguages languages) =>
        DateRange.TryParse(text, languages, out var range) ? range.ToString() : "not understood";

    /// <summary>What an archive reads before and after an admin saves the settings without changing them.</summary>
    private static readonly string[] Archives = ["no setting, English reader", "no setting, German reader", "saved in English", "saved in German"];

    public static readonly TheoryData<string> AsBefore = new(Archives);

    private static DateLanguages Languages(string archive) => archive switch
    {
        "no setting, English reader" => DateLanguages.For(null, [], "en"),
        "no setting, German reader" => DateLanguages.For(null, [], "de"),
        "saved in English" => DateLanguages.For("en", ["de"], "en"),
        _ => DateLanguages.For("de", ["en"], "de"),
    };

    /// <summary>What people were told they can write, and what it means: the same in every archive, whatever its languages.</summary>
    private static readonly (string Text, string Meaning)[] Examples =
    [
        ("1953", "1953"), ("12.03.1953", "1953-03-12"), ("1953-03-12", "1953-03-12"), ("12. März 1953", "1953-03-12"),
        ("March 12, 1953", "1953-03-12"), ("March 1953", "1953-03-01 – 1953-03-31"), ("Sept. 1953", "1953-09-01 – 1953-09-30"),
        ("03/1953", "1953-03-01 – 1953-03-31"), ("Sommer 1962", "1962"), ("1950s", "1950–1959"), ("1950er Jahre", "1950–1959"),
        ("in den 1950ern", "1950–1959"), ("circa 1950", "1945–1955"), ("ca. 1950", "1945–1955"), ("um 1950", "1945–1955"),
        ("ca. März 1953", "1952-03-01 – 1954-03-31"), ("1950–1955", "1950–1955"), ("1950-1955", "1950–1955"),
        ("zwischen 1950 und 1955", "1950–1955"), ("before 1945", "–1944"), ("vor 1945", "–1944"), ("bis 1950", "–1950"),
        ("after 1950", "1951–"), ("seit 1950", "1950–"), ("19. Jahrhundert", "1800–1899"), ("19th century", "1800–1899"),
        ("Jänner 1950", "1950-01-01 – 1950-01-31"), ("approx. 1950", "1945–1955"), ("~1950", "1945–1955"), ("c. 1900", "1895–1905"),
        ("around 1960", "1955–1965"), ("etwa 1930", "1925–1935"), ("ungefähr 1930", "1925–1935"), ("until 1950", "–1950"),
        ("since 1950", "1950–"), ("ab 1950", "1950–"), ("nach 1950", "1951–"), ("12 Dec 1953", "1953-12-12"),
        ("Dez. 1953", "1953-12-01 – 1953-12-31"), ("1950's", "1950–1959"), ("1953-03", "1953-03-01 – 1953-03-31"),
        // Two ends inside one year, in each written form.
        ("Mai bis Juni 1953", "1953-05-01 – 1953-06-30"), ("June-August 1953", "1953-06-01 – 1953-08-31"),
        ("12.-14. März 1953", "1953-03-12 – 1953-03-14"), ("1.3.1953 - 5.3.1953", "1953-03-01 – 1953-03-05"),
        ("1950er bis 1960er", "1950–1969"), ("1950s to 1960s", "1950–1969"), ("1950/51", "1950–1951"), ("Winter 1946/47", "1946–1947"),
        ("1953–1950", "1950–1953"),
    ];

    [Theory]
    [MemberData(nameof(AsBefore))]
    public void The_examples_people_were_given_mean_the_same(string archive)
    {
        foreach (var (text, meaning) in Examples)
            Assert.Equal(meaning, Read(text, Languages(archive)));
    }

    [Property(MaxTest = 500)]
    public void Two_years_with_any_separator_mean_the_span_between_them_and_what_is_shown_reads_back(int first, int length, int separatorIndex)
    {
        var from = 1000 + (first & int.MaxValue) % 1900;
        var to = Math.Min(from + (length & int.MaxValue) % 60, 2999);
        var separator = new[] { "-", "–", " - ", "/", " bis ", " to " }[(separatorIndex & int.MaxValue) % 6];
        // "1950/51" is a short second year; the properties below use whole years, which every separator takes.
        var text = $"{from}{separator}{to}";

        Assert.True(DateRange.TryParse(text, out var range), text);
        Assert.Equal((new DateOnly(from, 1, 1), new DateOnly(to, 12, 31)), (range.From!.Value, range.To!.Value));
        Assert.True(DateRange.TryParse(range.ToString(), out var again), range.ToString());
        Assert.Equal(range, again);
    }

    [Fact]
    public void Month_names_come_in_every_language_also_as_they_are_written_after_a_day()
    {
        var polish = DateLanguages.For("pl", [], "pl");
        var french = DateLanguages.For("fr", [], "fr");

        Assert.Equal("1953-03-12", Read("12 marca 1953", polish));
        Assert.Equal("1953-03-01 – 1953-03-31", Read("marzec 1953", polish));
        Assert.Equal("1953-10-12", Read("12 października 1953", polish));
        Assert.Equal("1953-02-12", Read("12 février 1953", french));
        Assert.Equal("1953-08-01 – 1953-08-31", Read("août 1953", french));
    }

    [Fact]
    public void Accents_can_be_left_out()
    {
        Assert.Equal("1953-03-01 – 1953-03-31", Read("Marz 1953", DateLanguages.Default));
        Assert.Equal("1945–1955", Read("ungefahr 1950", DateLanguages.Default));
        Assert.Equal("1953-10-12", Read("12 pazdziernika 1953", DateLanguages.For("pl", [], "pl")));
        Assert.Equal("1953-02-01 – 1953-02-28", Read("fevrier 1953", DateLanguages.For("fr", [], "fr")));
    }

    [Fact]
    public void A_month_name_with_two_meanings_is_read_in_the_archive_language_first()
    {
        // November in Polish, October in Croatian.
        Assert.Equal("1953-11-01 – 1953-11-30", Read("listopad 1953", DateLanguages.For("pl", [], "hr")));
        Assert.Equal("1953-10-01 – 1953-10-31", Read("listopad 1953", DateLanguages.For("hr", [], "pl")));
        Assert.Equal("1953-11-01 – 1953-11-30", Read("listopad 1953", DateLanguages.For(DateLanguages.Several, ["pl", "hr"], "en")));
    }

    [Fact]
    public void Words_of_languages_the_archive_does_not_use_are_not_read()
    {
        var polish = DateLanguages.For("pl", [], "pl");

        // "um" is German. In a Polish archive it is just a word, and the year is read on its own.
        Assert.Equal("1950", Read("um 1950", polish));
        Assert.Equal("1953", Read("12. März 1953", DateLanguages.For("ja", [], "ja")));
        // Understood everywhere.
        Assert.Equal("1945–1955", Read("ca. 1950", polish));
        Assert.Equal("1945–1955", Read("~1950", polish));
        Assert.Equal("1953-03-12", Read("12.03.1953", polish));
        Assert.Equal("1950–1955", Read("1950–1955", polish));
    }

    [Fact]
    public void Whoever_types_the_date_is_understood_in_their_own_language()
    {
        Assert.Equal("1945–1955", Read("um 1950", DateLanguages.For("pl", [], "de")));
        Assert.Equal("1950–1959", Read("1950s", DateLanguages.For("pl", [], "en")));
    }

    [Fact]
    public void Several_languages_without_a_main_one_and_unknown_codes()
    {
        Assert.Equal(["de", "en"], DateLanguages.For(DateLanguages.Several, ["de"], "en").Codes);
        Assert.Equal(["en", "de"], DateLanguages.For(null, [], "en").Codes);
        Assert.Equal(["pl", "de"], DateLanguages.For("pl", ["", "not a language!"], "de").Codes);
    }

    [Fact]
    public void A_request_reads_dates_in_its_own_languages()
    {
        var before = DateLanguages.Current;
        try
        {
            DateLanguages.Current = DateLanguages.For("pl", [], "pl");
            Assert.True(DateRange.TryParse("12 marca 1953", out var range));
            Assert.Equal(new DateOnly(1953, 3, 12), range.From);
            var item = new ArchiveItem { Title = "List" };
            Assert.True(item.TrySetDate("12 marca 1953"));
            Assert.Equal(new DateOnly(1953, 3, 12), item.DateTo);
        }
        finally
        {
            DateLanguages.Current = before;
        }
    }
}
