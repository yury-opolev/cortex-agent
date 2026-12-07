using System.Globalization;
using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// Finds the concrete values of a text (spec §3; English and Danish): durations, clock times, dates, quantities,
/// percentages, bare numbers and names, with exact offsets. Pure and bounded: at most <c>maxChars</c> characters are
/// scanned, every pattern has a match timeout, numbers are read by a linear scanner. Code, URLs, e-mail addresses,
/// our ids, list markers and version strings are masked first.
/// </summary>
public static partial class ValueExtractor
{
    /// <summary>Characters of a message scanned at most.</summary>
    public const int MaxTextChars = 20_000;

    /// <summary>Values returned at most per text.</summary>
    public const int DefaultMaxValues = 500;

    /// <summary>
    /// Match timeout of every grounding pattern (also <see cref="JsonEvidenceExtractor"/>'s). A backstop against a
    /// pathological input only — the patterns are linear and the text is capped at <see cref="MaxTextChars"/>. The clock
    /// also runs while the first call JIT-compiles a generated matcher and while the thread is not scheduled, so a tight
    /// budget turns machine load into lost values (an observed 100 ms budget flaked under a full test run).
    /// </summary>
    internal const int RegexTimeoutMs = 1000;

    private const string Months =
        "jan(?:uary|uar)?|feb(?:ruary|ruar)?|mar(?:ch|ts)?|apr(?:il)?|may|maj|jun(?:e|i)?|jul(?:y|i)?|aug(?:ust)?|sep(?:t(?:ember)?)?|o[ck]t(?:ober)?|nov(?:ember)?|dec(?:ember)?";

    private const string Weekdays =
        "monday|tuesday|wednesday|thursday|friday|saturday|sunday|mandag|tirsdag|onsdag|torsdag|fredag|lørdag|søndag";

    private static readonly string[] HedgeWords = ["about", "around", "approximately", "approx.", "approx", "roughly", "ca.", "ca", "circa", "cirka", "omkring"];

    /// <summary>Extracts the values of <paramref name="text"/>.</summary>
    /// <param name="text">The text.</param>
    /// <param name="context">Owner zone and instant for relative dates and timestamps.</param>
    /// <param name="maxValues">Values returned at most (first ones in text order).</param>
    /// <param name="maxChars">Characters scanned at most.</param>
    public static ExtractionResult Extract(string text, ExtractionContext context, int maxValues = DefaultMaxValues, int maxChars = MaxTextChars)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(context);
        var truncated = text.Length > maxChars;
        var scan = new Scan(truncated ? text[..maxChars] : text, context);
        var timedOut = false;
        try
        {
            scan.Run();
        }
        catch (RegexMatchTimeoutException)
        {
            timedOut = true;
        }

        var values = scan.Values.OrderBy(v => v.Start).ToList();
        if (values.Count > maxValues)
        {
            values.RemoveRange(maxValues, values.Count - maxValues);
            truncated = true;
        }

        return new ExtractionResult(values, truncated, timedOut);
    }

    /// <summary>True when a hedge word (or <c>~</c>) ends right before <paramref name="start"/>.</summary>
    internal static bool IsHedged(string text, int start)
    {
        var from = Math.Max(0, start - 16);
        var window = text[from..start].TrimEnd();
        if (window.EndsWith('~'))
        {
            return true;
        }

        foreach (var word in HedgeWords)
        {
            if (window.EndsWith(word, StringComparison.OrdinalIgnoreCase))
            {
                var before = window.Length - word.Length - 1;
                if (before < 0 ? from == 0 : !char.IsLetter(window[before]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    [GeneratedRegex(@"(?s)```.*?```|`[^`\r\n]*`|(?<!\w)(?:https?://|www\.)\S+|(?<![\w.+-])[\w.+-]{1,64}@[\w-]+(?:\.[\w-]+)+|(?<!\w)(?:ev|ob|op|nq|mr|rp|run)_[0-9A-Za-z]+|(?<!\w)msg:\d+|(?m:^[ \t]*\d+[.)][ \t])|(?<!\w)v?\d+\.\d+\.\d+(?:\.\d+)?(?!\w)(?<!(?<![\d.])\d{1,2}\.\d{1,2}\.\d{4})", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MaskRegex();

    [GeneratedRegex(@"(?<![\w-])(?<y>\d{4})-(?<mo>\d{2})-(?<d>\d{2})(?:[T ](?<h>\d{2}):(?<mi>\d{2})(?::\d{2}(?:\.\d+)?)?(?<z>Z|[+-]\d{2}:?\d{2})?)?(?![\w-])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex IsoRegex();

    [GeneratedRegex(@"(?<![\w.,/])(?<d>[0-3]?\d)[./](?<mo>[01]?\d)[./](?<y>\d{4})(?![\w])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex NumericDateRegex();

    [GeneratedRegex(@"(?<![\w.,])(?<d>[0-3]?\d)(?:st|nd|rd|th|\.)?\s(?:of\s)?(?<mon>" + Months + @")(?!\w)\.?(?:,?\s(?<y>\d{4})(?!\w))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex DayMonthRegex();

    [GeneratedRegex(@"(?<!\w)(?<mon>" + Months + @")\.?\s(?<d>[0-3]?\d)(?:st|nd|rd|th)?(?!\w)(?:,?\s(?<y>\d{4})(?!\w))?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex MonthDayRegex();

    [GeneratedRegex(@"(?<!\w)(?:(?<rel>today|tonight|yesterday|tomorrow)|i\s(?<da>dag|går|gaar|morgen|morges|aftes))(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex RelativeDayRegex();

    [GeneratedRegex(@"(?<!\w)(?:(?<t>last|next|this|coming|sidste|næste|kommende|på)\s(?<wd>" + Weekdays + @")|i\s(?<past>mandag|tirsdag|onsdag|torsdag|fredag|lørdag|søndag)s)(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex WeekdayRegex();

    [GeneratedRegex(@"(?<![\w.,:])(?:(?<h>\d{1,3})[ht](?<m>[0-5]?\d)(?:m|min)?|(?<h>\d{1,3})\s?(?:h|t|hrs?|hours?|timer?)\s(?:(?:and|og)\s)?(?<m>[0-5]?\d)\s?(?:m|min|mins|minutes?|minutter?)|(?<h>\d{1,2}):(?<m>[0-5]\d)\s?(?:h|t|hrs?|hours?|timer))(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex CompoundDurationRegex();

    [GeneratedRegex(@"(?<![\w:.,])(?:(?<kl>kl\.?|klokken)\s?)?(?<h>[01]?\d|2[0-3])(?<sep>[:.])(?<m>[0-5]\d)(?:\s?(?<ap>[ap])\.?m\b\.?)?(?![\w:]|[.,]\d)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex ClockRegex();

    [GeneratedRegex(@"(?<![\w:.,])(?<h>1[0-2]|0?[1-9])\s?(?<ap>[ap])\.?m\b\.?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HourAmPmRegex();

    [GeneratedRegex(@"(?<!\w)(?<pre>at|kl\.?|klokken)\s(?<h>[01]?\d|2[0-3])(?![\w:]|[.,]\d|\s?(?:[ap]\.?m\b|h\b|hrs?\b|hours?\b|timer\b|t\b|min|%|°|kg\b|km\b|bpm\b|kcal\b|steps?\b|skridt\b|kr\b|dkk\b|eur\b|pct\b|procent\b|percent\b))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex HourOnlyRegex();

    [GeneratedRegex("\"(?<q>[^\"\\r\\n]{2,40})\"|“(?<q>[^”\\r\\n]{2,40})”|„(?<q>[^“”\\r\\n]{2,40})[“”]", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex QuotedRegex();

    [GeneratedRegex(@"(?<![\w-])[A-Z]{1,3}\d{1,5}[A-Z]?(?![\w-])", RegexOptions.CultureInvariant, RegexTimeoutMs)]
    private static partial Regex IdentifierRegex();

    private static int MonthNumber(string name) => name.ToLowerInvariant()[..3] switch
    {
        "jan" => 1,
        "feb" => 2,
        "mar" => 3,
        "apr" => 4,
        "may" or "maj" => 5,
        "jun" => 6,
        "jul" => 7,
        "aug" => 8,
        "sep" => 9,
        "oct" or "okt" => 10,
        "nov" => 11,
        _ => 12,
    };

    private static DayOfWeek WeekdayOf(string name) => name.ToLowerInvariant() switch
    {
        "monday" or "mandag" => DayOfWeek.Monday,
        "tuesday" or "tirsdag" => DayOfWeek.Tuesday,
        "wednesday" or "onsdag" => DayOfWeek.Wednesday,
        "thursday" or "torsdag" => DayOfWeek.Thursday,
        "friday" or "fredag" => DayOfWeek.Friday,
        "saturday" or "lørdag" => DayOfWeek.Saturday,
        _ => DayOfWeek.Sunday,
    };

    private static int Int(Group group) => int.Parse(group.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

    private sealed class Scan
    {
        private readonly string text;
        private readonly ExtractionContext context;
        private readonly bool[] taken;

        public Scan(string text, ExtractionContext context)
        {
            this.text = text;
            this.context = context;
            this.taken = new bool[text.Length];
        }

        public List<ExtractedValue> Values { get; } = [];

        public void Run()
        {
            foreach (Match match in MaskRegex().Matches(this.text))
            {
                this.Take(match.Index, match.Length);
            }

            this.IsoDates();
            this.NumericDates();
            this.MonthDates(DayMonthRegex());
            this.MonthDates(MonthDayRegex());
            this.RelativeDays();
            this.WeekdayDates();
            this.CompoundDurations();
            this.ClockTimes();
            this.Names();
            this.Numbers();
        }

        private bool Free(int start, int length)
        {
            for (var i = start; i < start + length; i++)
            {
                if (this.taken[i])
                {
                    return false;
                }
            }

            return true;
        }

        private void Take(int start, int length) => Array.Fill(this.taken, true, start, length);

        private void Add(int start, int length, GroundingValueKind kind, double value, double precision, string? unit = null, string? name = null)
        {
            this.Values.Add(new ExtractedValue(start, length, kind, value, unit, precision, IsHedged(this.text, start), name));
            this.Take(start, length);
        }

        private void AddDate(int start, int length, DateOnly date) => this.Add(start, length, GroundingValueKind.CalendarDate, date.DayNumber, 0);

        private void IsoDates()
        {
            foreach (Match match in IsoRegex().Matches(this.text))
            {
                if (!this.Free(match.Index, match.Length)
                    || !DateOnly.TryParseExact(match.Value.AsSpan(0, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    continue;
                }

                if (!match.Groups["h"].Success)
                {
                    this.AddDate(match.Index, 10, date);
                    continue;
                }

                var local = new DateTime(date, new TimeOnly(Math.Min(23, Int(match.Groups["h"])), Math.Min(59, Int(match.Groups["mi"]))));
                if (match.Groups["z"].Success)
                {
                    var offset = match.Groups["z"].Value == "Z" ? TimeSpan.Zero : ParseOffset(match.Groups["z"].Value);
                    local = TimeZoneInfo.ConvertTime(new DateTimeOffset(local, offset), this.context.Zone).DateTime;
                }

                this.AddDate(match.Index, 10, DateOnly.FromDateTime(local));
                this.Add(match.Index + 11, match.Length - 11, GroundingValueKind.ClockTime, (local.Hour * 60) + local.Minute, 0);
            }
        }

        private void NumericDates()
        {
            foreach (Match match in NumericDateRegex().Matches(this.text))
            {
                var day = Int(match.Groups["d"]);
                var month = Int(match.Groups["mo"]);
                if (month > 12 && day <= 12)
                {
                    (day, month) = (month, day);
                }

                if (this.Free(match.Index, match.Length) && TryDate(Int(match.Groups["y"]), month, day, out var date))
                {
                    this.AddDate(match.Index, match.Length, date);
                }
            }
        }

        private void MonthDates(Regex pattern)
        {
            foreach (Match match in pattern.Matches(this.text))
            {
                if (!this.Free(match.Index, match.Length))
                {
                    continue;
                }

                var month = MonthNumber(match.Groups["mon"].Value);
                var day = Int(match.Groups["d"]);
                if (match.Groups["y"].Success)
                {
                    if (TryDate(Int(match.Groups["y"]), month, day, out var dated))
                    {
                        this.AddDate(match.Index, match.Length, dated);
                    }

                    continue;
                }

                // No year: the nearest such date to today.
                var today = this.context.Today;
                DateOnly? best = null;
                for (var year = today.Year - 1; year <= today.Year + 1; year++)
                {
                    if (TryDate(year, month, day, out var candidate)
                        && (best is null || Math.Abs(candidate.DayNumber - today.DayNumber) < Math.Abs(best.Value.DayNumber - today.DayNumber)))
                    {
                        best = candidate;
                    }
                }

                if (best is { } nearest)
                {
                    this.AddDate(match.Index, match.Length, nearest);
                }
            }
        }

        private void RelativeDays()
        {
            foreach (Match match in RelativeDayRegex().Matches(this.text))
            {
                var word = (match.Groups["rel"].Success ? match.Groups["rel"].Value : match.Groups["da"].Value).ToLowerInvariant();
                var shift = word switch
                {
                    "yesterday" or "går" or "gaar" or "aftes" => -1,
                    "tomorrow" or "morgen" => 1,
                    _ => 0,
                };
                if (this.Free(match.Index, match.Length))
                {
                    this.AddDate(match.Index, match.Length, this.context.Today.AddDays(shift));
                }
            }
        }

        private void WeekdayDates()
        {
            foreach (Match match in WeekdayRegex().Matches(this.text))
            {
                if (!this.Free(match.Index, match.Length))
                {
                    continue;
                }

                var today = this.context.Today;
                var past = match.Groups["past"].Success;
                var target = WeekdayOf(past ? match.Groups["past"].Value : match.Groups["wd"].Value);
                var tense = past ? "last" : match.Groups["t"].Value.ToLowerInvariant();
                var ahead = ((int)target - (int)today.DayOfWeek + 7) % 7;
                var back = ((int)today.DayOfWeek - (int)target + 7) % 7;
                var days = tense switch
                {
                    "last" or "sidste" => back == 0 ? -7 : -back,
                    "this" => ahead,
                    _ => ahead == 0 ? 7 : ahead,
                };
                this.AddDate(match.Index, match.Length, today.AddDays(days));
            }
        }

        private void CompoundDurations()
        {
            foreach (Match match in CompoundDurationRegex().Matches(this.text))
            {
                if (this.Free(match.Index, match.Length))
                {
                    this.Add(match.Index, match.Length, GroundingValueKind.Duration, (Int(match.Groups["h"]) * 60) + Int(match.Groups["m"]), 1);
                }
            }
        }

        private bool AfterAt(int index) =>
            this.text.AsSpan(0, index).TrimEnd().EndsWith("at", StringComparison.OrdinalIgnoreCase)
            && (this.text.AsSpan(0, index).TrimEnd().Length == 2 || !char.IsLetter(this.text.AsSpan(0, index).TrimEnd()[^3]));

        private void ClockTimes()
        {
            foreach (Match match in ClockRegex().Matches(this.text))
            {
                var hasPrefix = match.Groups["kl"].Success;
                var amPm = match.Groups["ap"].Success;
                if (!this.Free(match.Index, match.Length) || (match.Groups["sep"].Value == "." && !hasPrefix && !amPm))
                {
                    continue;
                }

                var hour = Int(match.Groups["h"]);
                if (amPm)
                {
                    if (hour > 12)
                    {
                        continue;
                    }

                    hour = (hour % 12) + (char.ToLowerInvariant(match.Groups["ap"].Value[0]) == 'p' ? 12 : 0);
                }

                this.Add(match.Index, match.Length, GroundingValueKind.ClockTime, (hour * 60) + Int(match.Groups["m"]), 0, hasPrefix || amPm || this.AfterAt(match.Index) ? null : GroundingMatcher.BareClock);
            }

            foreach (Match match in HourAmPmRegex().Matches(this.text))
            {
                if (this.Free(match.Index, match.Length))
                {
                    var hour = (Int(match.Groups["h"]) % 12) + (char.ToLowerInvariant(match.Groups["ap"].Value[0]) == 'p' ? 12 : 0);
                    this.Add(match.Index, match.Length, GroundingValueKind.ClockTime, hour * 60, 0);
                }
            }

            foreach (Match match in HourOnlyRegex().Matches(this.text))
            {
                if (this.Free(match.Index, match.Length))
                {
                    var hour = Int(match.Groups["h"]);
                    var ambiguous = hour is >= 1 and <= 12 && match.Groups["pre"].Value.Equals("at", StringComparison.OrdinalIgnoreCase);
                    this.Add(match.Index, match.Length, GroundingValueKind.ClockTime, hour * 60, 0, ambiguous ? "12h" : null);
                }
            }
        }

        private void Names()
        {
            foreach (Match match in QuotedRegex().Matches(this.text))
            {
                var inner = match.Groups["q"];
                if (this.Free(inner.Index, inner.Length) && !string.IsNullOrWhiteSpace(inner.Value))
                {
                    this.Add(inner.Index, inner.Length, GroundingValueKind.Name, 0, 0, name: inner.Value.Trim().ToLowerInvariant());
                }
            }

            foreach (Match match in IdentifierRegex().Matches(this.text))
            {
                if (this.Free(match.Index, match.Length))
                {
                    this.Add(match.Index, match.Length, GroundingValueKind.Name, 0, 0, name: match.Value.ToLowerInvariant());
                }
            }
        }

        private void Numbers()
        {
            var text = this.text;
            for (var i = 0; i < text.Length; i++)
            {
                if (this.taken[i] || !char.IsAsciiDigit(text[i]) || (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or '.' or ',')))
                {
                    continue;
                }

                if (NumberText.Read(text, i, this.taken) is not { } token)
                {
                    continue;
                }

                var start = i;
                var value = token.Value;
                if (start > 0 && text[start - 1] is '-' or '−' && !this.taken[start - 1] && (start == 1 || !char.IsLetterOrDigit(text[start - 2])))
                {
                    start--;
                    value = -value;
                }

                i = token.End - 1;
                if (this.TryPrefix(start, out var prefixStart, out var currency))
                {
                    var end = this.TrySuffix(token.End, out var suffixEnd, out var suffix) && suffix == currency ? suffixEnd : token.End;
                    this.Add(prefixStart, end - prefixStart, GroundingValueKind.Quantity, value, token.Step, currency.BaseUnit);
                    i = end - 1;
                }
                else if (this.TrySuffix(token.End, out var unitEnd, out var unit))
                {
                    this.Add(start, unitEnd - start, unit.Kind, value * unit.Factor, token.Step * unit.Factor, unit.BaseUnit);
                    i = unitEnd - 1;
                }
                else if ((token.End >= text.Length || !char.IsLetter(text[token.End])) && (token.Step < 1 || Math.Abs(value) >= 10))
                {
                    this.Add(start, token.End - start, GroundingValueKind.Number, value, token.Step);
                }
            }
        }

        private bool TryPrefix(int start, out int prefixStart, out UnitInfo unit)
        {
            prefixStart = start;
            unit = default;
            var p = start;
            if (p > 0 && NumberText.IsGroupSpace(this.text[p - 1]))
            {
                p--;
            }

            if (p > 0 && this.text[p - 1] is '€' or '$' or '£' && !this.taken[p - 1])
            {
                prefixStart = p - 1;
                return UnitTable.TryPrefix(this.text[(p - 1)..p], out unit);
            }

            var wordEnd = p > 0 && this.text[p - 1] == '.' ? p - 1 : p;
            var wordStart = wordEnd;
            while (wordStart > 0 && char.IsLetter(this.text[wordStart - 1]) && wordEnd - wordStart < 3)
            {
                wordStart--;
            }

            if (wordStart == wordEnd || (wordStart > 0 && char.IsLetter(this.text[wordStart - 1])) || !this.Free(wordStart, p - wordStart))
            {
                return false;
            }

            prefixStart = wordStart;
            return UnitTable.TryPrefix(this.text[wordStart..wordEnd].ToLowerInvariant(), out unit);
        }

        private bool TrySuffix(int end, out int unitEnd, out UnitInfo unit)
        {
            unitEnd = end;
            unit = default;
            var i = end;
            if (i < this.text.Length && NumberText.IsGroupSpace(this.text[i]))
            {
                i++;
            }

            if (i >= this.text.Length || this.taken[i])
            {
                return false;
            }

            var c = this.text[i];
            if (c is '%' or '€')
            {
                unitEnd = i + 1;
                return UnitTable.TrySuffix(c.ToString(), out unit);
            }

            if (c == '°')
            {
                unitEnd = i + 1 < this.text.Length && this.text[i + 1] is 'C' or 'c' ? i + 2 : i + 1;
                return UnitTable.TrySuffix("°c", out unit);
            }

            var j = i;
            while (j < this.text.Length && char.IsLetter(this.text[j]) && !this.taken[j] && j - i < 12)
            {
                j++;
            }

            if (j == i || (j < this.text.Length && char.IsLetterOrDigit(this.text[j])))
            {
                return false;
            }

            var word = this.text[i..j].ToLowerInvariant();
            if (!UnitTable.TrySuffix(word, out unit))
            {
                return false;
            }

            unitEnd = j < this.text.Length && this.text[j] == '.' && word is "kr" or "pct" ? j + 1 : j;
            return true;
        }

        private static TimeSpan ParseOffset(string value)
        {
            var digits = value.Replace(":", string.Empty, StringComparison.Ordinal);
            var span = new TimeSpan(int.Parse(digits.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture), int.Parse(digits.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture), 0);
            return value[0] == '-' ? -span : span;
        }

        private static bool TryDate(int year, int month, int day, out DateOnly date)
        {
            date = default;
            if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
            {
                return false;
            }

            date = new DateOnly(year, month, day);
            return true;
        }
    }
}
