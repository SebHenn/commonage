using System.Text.RegularExpressions;

namespace Commonage.Web.Domain;

/// <summary>
/// The earliest and latest day an uncertain date can stand for. Either end can be open, as in "before 1945".
/// <see cref="TryParse(string?, out DateRange)"/> reads dates the way people write them, for example "1953", "12.03.1953",
/// "March 1953", "circa 1950", "1950s", "1950er Jahre", "1950–1955" or "vor 1945", in the languages of
/// <see cref="DateLanguages.Current"/>. Only the days stay stored, so other languages never change what is stored.
/// </summary>
public readonly partial record struct DateRange(DateOnly? From, DateOnly? To)
{
    /// <summary>How many years "circa" adds on each side of a year, decade or century.</summary>
    public const int ApproximateYears = 5;

    public const int MaxTextLength = 100;

    public static bool TryParse(string? text, out DateRange range) => TryParse(text, DateLanguages.Current, out range);

    public static bool TryParse(string? text, DateLanguages languages, out DateRange range)
    {
        range = default;
        var words = languages.Words;
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength)
            return false;

        // "1950 (ca.)" and "[1950]" read like "1950 ca." and "1950": a bracket only sets the word off.
        var s = DateLanguages.Fold(text.Trim()).Replace('–', '-').Replace('—', '-').Replace('(', ' ').Replace(')', ' ').Replace('[', ' ').Replace(']', ' ');
        // "3/12/1953" is the 3rd of December in much of Europe and the 12th of March in the United States: neither is guessed, because
        // a wrong guess is a date a curator never sees as wrong.
        if (SlashedDate().IsMatch(s))
            return false;
        var years = Year().Matches(s).Select(m => int.Parse(m.Value)).Distinct().ToList();

        DateOnly from, to;
        bool dayOrMonth;
        bool twoEndpoints = false;
        if (TrySplit(s, words) is { } parts)
        {
            // "May to June 1953", "12.-14. March 1953", "1.3.1953 - 5.3.1953", "1950s to 1960s": from the start of the first
            // to the end of the second. Two dates that cannot be put together are rejected, not read as one of them.
            if (!TryEnds(parts.Left, parts.Right, words, out from, out to, out dayOrMonth))
                return false;
            twoEndpoints = true;
        }
        else if (years.Count >= 2)
        {
            // "1950-1955", "between 1950 and 1955", "zwischen 1950 und 1955"
            from = new DateOnly(years.Min(), 1, 1);
            to = new DateOnly(years.Max(), 12, 31);
            dayOrMonth = false;
        }
        else if (!TryPoint(s, years, words, out from, out to, out dayOrMonth))
        {
            return false;
        }

        if (words.Approximately.IsMatch(s))
        {
            var margin = dayOrMonth ? 1 : ApproximateYears;
            (from, to) = (from.AddYears(-margin), to.AddYears(margin));
        }

        // Open-ended forms only make sense with a single point in time, not with a range of years.
        range = twoEndpoints || years.Count >= 2 ? new(from, to)
            : words.Before.IsMatch(s) ? new(null, from.AddDays(-1))
            : words.Until.IsMatch(s) ? new(null, to)
            : words.After.IsMatch(s) ? new(to.AddDays(1), null)
            : words.Since.IsMatch(s) ? new(from, null)
            : new(from, to);
        return true;
    }

    /// <summary>One date that is not a range: a day, a month, a decade, a year or a century.</summary>
    private static bool TryPoint(string s, List<int> years, DateLanguages.DateWords words, out DateOnly from, out DateOnly to, out bool dayOrMonth)
    {
        from = to = default;
        dayOrMonth = false;
        // A day or month that does not exist, such as 31.02.1953, is a typo. It is rejected rather than read as a year.
        if (FindDay(s, words) is { } d)
        {
            if (!TryCreate(d.Year, d.Month, d.Day, out var day))
                return false;
            (from, to, dayOrMonth) = (day, day, true);
        }
        else if (FindMonth(s, words) is { } m)
        {
            if (!TryCreate(m.Year, m.Month, "1", out var month))
                return false;
            (from, to, dayOrMonth) = (month, month.AddMonths(1).AddDays(-1), true);
        }
        else if (words.Decade.Match(s) is { Success: true } decade)
        {
            var start = int.Parse(decade.Groups[1].Value) * 10;
            (from, to) = (new DateOnly(start, 1, 1), new DateOnly(start + 9, 12, 31));
        }
        else if (years.Count == 1)
        {
            (from, to) = (new DateOnly(years[0], 1, 1), new DateOnly(years[0], 12, 31));
        }
        else if (words.Century.Match(s) is { Success: true } century && int.Parse(century.Groups[1].Value) is >= 11 and <= 21 and var c)
        {
            // "19th century" and "19. Jahrhundert" mean the 1800s, as most people use them.
            (from, to) = (new DateOnly((c - 1) * 100, 1, 1), new DateOnly((c - 1) * 100 + 99, 12, 31));
        }
        else
        {
            return false;
        }

        return true;
    }

    private static bool TryPoint(string s, DateLanguages.DateWords words, out DateOnly from, out DateOnly to, out bool dayOrMonth) =>
        TryPoint(s, Year().Matches(s).Select(m => int.Parse(m.Value)).Distinct().ToList(), words, out from, out to, out dayOrMonth);

    /// <summary>
    /// Two dates joined by "-", "/", "to", "bis", "and" or "und", when both sides hold something that looks like a date. Text with a
    /// day or month in ISO form (1953-03-12, 1910-12) is one date, and so is "1950-51" and "1946/47": two years, the second shortened.
    /// </summary>
    private static (string Left, string Right)? TrySplit(string s, DateLanguages.DateWords words)
    {
        // "1950/51", "1950-51", "Winter 1946/47": the second year written short. A 1 to 12 after "-" is a month (1910-12 is December 1910,
        // see above), so only 13 and up, or any number after "/", is read as a year.
        if (ShortYear().Match(s) is { Success: true } shortYear)
        {
            var first = int.Parse(shortYear.Groups[1].Value);
            var second = int.Parse(shortYear.Groups[3].Value);
            var century = first / 100 * 100;
            // The second year must come after the first: 1950-51 and 1999/00 do, 1953-13 does not (and is no month either).
            var full = second > first % 100 ? century + second : first % 100 >= 95 && second <= 5 && shortYear.Groups[2].Value == "/" ? century + 100 + second : 0;
            if (full > 0 && (shortYear.Groups[2].Value == "/" || second > 12))
                return (s[..shortYear.Index] + first, full + s[(shortYear.Index + shortYear.Length)..]);
        }

        if (IsoDate().IsMatch(s) || IsoMonth().IsMatch(s) || NumericMonth().IsMatch(s))
            return null;

        foreach (Match separator in RangeSeparator().Matches(s))
        {
            var (left, right) = (s[..separator.Index].Trim(), s[(separator.Index + separator.Length)..].Trim());
            if (LooksLikeDate(left, words) && LooksLikeDate(right, words))
                return (left, right);
        }

        return null;
    }

    private static bool LooksLikeDate(string part, DateLanguages.DateWords words) =>
        part.Any(char.IsDigit) || MonthWord().Matches(part).Any(w => words.MonthNumber(w.Value) is not null);

    /// <summary>The earliest day of the two and the latest, with what the first leaves out taken from the second.</summary>
    private static bool TryEnds(string left, string right, DateLanguages.DateWords words, out DateOnly from, out DateOnly to, out bool dayOrMonth)
    {
        from = to = default;
        dayOrMonth = false;
        var leftYear = Year().Match(left);
        var rightYear = Year().Match(right);

        // "12.-14. March 1953": the day alone takes its month and year from the end.
        if (DayOnly().IsMatch(left) && FindDay(right, words) is { } end)
            left = $"{end.Year}-{end.Month}-{DayOnly().Match(left).Groups[1].Value}";
        // "May to June 1953", "March 1953 to June": the year of the one that has it.
        else if (!leftYear.Success && rightYear.Success)
            left = $"{left} {rightYear.Value}";
        else if (leftYear.Success && !rightYear.Success)
            right = $"{right} {leftYear.Value}";

        if (!TryPoint(left, words, out var leftFrom, out var leftTo, out var leftDay) || !TryPoint(right, words, out var rightFrom, out var rightTo, out var rightDay))
            return false;
        // Written the wrong way round ("1953-1950") it still means the span between them, as it always has.
        (from, to, dayOrMonth) = (leftFrom < rightFrom ? leftFrom : rightFrom, leftTo > rightTo ? leftTo : rightTo, leftDay && rightDay);
        return true;
    }

    /// <summary>A short, language-neutral description such as "1945–1955", "1953-03-12" or "–1944".</summary>
    public override string ToString() => (From, To) switch
    {
        ({ } f, { } t) when f == t => f.ToString("yyyy-MM-dd"),
        ({ } f, { } t) when IsWholeYears(f, t) => f.Year == t.Year ? $"{f.Year}" : $"{f.Year}–{t.Year}",
        ({ } f, { } t) => $"{f:yyyy-MM-dd} – {t:yyyy-MM-dd}",
        ({ } f, null) => f is { Month: 1, Day: 1 } ? $"{f.Year}–" : $"{f:yyyy-MM-dd} –",
        (null, { } t) => t is { Month: 12, Day: 31 } ? $"–{t.Year}" : $"– {t:yyyy-MM-dd}",
        _ => "",
    };

    private static bool IsWholeYears(DateOnly from, DateOnly to) => from is { Month: 1, Day: 1 } && to is { Month: 12, Day: 31 };

    private static (string Year, string Month, string Day)? FindDay(string s, DateLanguages.DateWords words)
    {
        if (IsoDate().Match(s) is { Success: true } iso)
            return (iso.Groups[1].Value, iso.Groups[2].Value, iso.Groups[3].Value);
        if (GermanDate().Match(s) is { Success: true } german)
            return (german.Groups[3].Value, german.Groups[2].Value, german.Groups[1].Value);
        if (DayMonthNameYear().Match(s) is { Success: true } dayFirst && words.MonthNumber(dayFirst.Groups[2].Value) is { } m1)
            return (dayFirst.Groups[3].Value, m1.ToString(), dayFirst.Groups[1].Value);
        if (MonthNameDayYear().Match(s) is { Success: true } monthFirst && words.MonthNumber(monthFirst.Groups[1].Value) is { } m2)
            return (monthFirst.Groups[3].Value, m2.ToString(), monthFirst.Groups[2].Value);
        return null;
    }

    private static (string Year, string Month)? FindMonth(string s, DateLanguages.DateWords words)
    {
        if (MonthNameYear().Match(s) is { Success: true } named && words.MonthNumber(named.Groups[1].Value) is { } m)
            return (named.Groups[2].Value, m.ToString());
        if (IsoMonth().Match(s) is { Success: true } iso)
            return (iso.Groups[1].Value, iso.Groups[2].Value);
        if (NumericMonth().Match(s) is { Success: true } numeric)
            return (numeric.Groups[2].Value, numeric.Groups[1].Value);
        return null;
    }

    private static bool TryCreate(string year, string month, string day, out DateOnly date)
    {
        date = default;
        int y = int.Parse(year), m = int.Parse(month), d = int.Parse(day);
        if (m is < 1 or > 12 || d < 1 || d > DateTime.DaysInMonth(y, m))
            return false;
        date = new DateOnly(y, m, d);
        return true;
    }

    [GeneratedRegex(@"(?<![\d/])\d{1,2}/\d{1,2}/[12]\d{3}(?!\d)")]
    private static partial Regex SlashedDate();

    // Four-digit years from 1000 to 2999. Other numbers (days, months, house numbers) are not years.
    [GeneratedRegex(@"(?<!\d)[12]\d{3}(?!\d)")]
    private static partial Regex Year();

    [GeneratedRegex(@"(?<!\d)([12]\d{3})-(\d{1,2})-(\d{1,2})(?!\d)")]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})\.\s*(\d{1,2})\.\s*([12]\d{3})(?!\d)")]
    private static partial Regex GermanDate();

    [GeneratedRegex(@"(?<!\d)(\d{1,2})\.?\s+(\p{L}+)\.?\s+([12]\d{3})(?!\d)")]
    private static partial Regex DayMonthNameYear();

    [GeneratedRegex(@"(\p{L}+)\.?\s+(\d{1,2}),?\s+([12]\d{3})(?!\d)")]
    private static partial Regex MonthNameDayYear();

    [GeneratedRegex(@"(\p{L}+)\.?\s+([12]\d{3})(?!\d)")]
    private static partial Regex MonthNameYear();

    [GeneratedRegex(@"(?<!\d)([12]\d{3})-(\d{1,2})(?![\d-])")]
    private static partial Regex IsoMonth();

    [GeneratedRegex(@"(?<![\d.])(\d{1,2})[./]([12]\d{3})(?!\d)")]
    private static partial Regex NumericMonth();

    // Two dates with "-", "/" or a word between them. "bis" and "to" are also "until", which only counts with a date on both sides.
    [GeneratedRegex(@"\s*[-/]\s*|\s+(?:bis|to|und|and)\s+")]
    private static partial Regex RangeSeparator();

    [GeneratedRegex(@"(?<!\d)([12]\d{3})\s*([-/])\s*(\d{2})(?!\d)")]
    private static partial Regex ShortYear();

    [GeneratedRegex(@"^\s*(\d{1,2})\.?\s*$")]
    private static partial Regex DayOnly();

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex MonthWord();
}
