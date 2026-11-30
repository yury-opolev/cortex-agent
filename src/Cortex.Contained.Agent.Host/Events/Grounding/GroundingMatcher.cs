namespace Cortex.Contained.Agent.Host.Events.Grounding;

/// <summary>
/// Labels the values of a delivered text against owner-stated values and tool-result evidence (spec §4). Pure.
/// Owner values are checked first, then evidence newest first; names are only ever grounded or unchecked; with
/// incomplete evidence (<c>partial</c>) an unmatched value is unchecked, never ungrounded. Evidence is indexed once
/// per call (sorted per kind), so a check is O(values × log evidence).
/// </summary>
public static class GroundingMatcher
{
    /// <summary>Default spans kept per result.</summary>
    public const int DefaultMaxSpans = 40;

    /// <summary>Hedged clock times match within this many minutes.</summary>
    internal const double HedgedClockMinutes = 15;

    /// <summary>A unit-less evidence number must be at least this to match a unit-bearing message value.</summary>
    internal const double MinUnitlessMatch = 10;

    private const double Epsilon = 1e-9;

    /// <summary>Unit of a clock time written as bare <c>H:MM</c> (no <c>kl.</c>/<c>at</c>/am-pm): it may be a duration of the same minutes.</summary>
    internal const string BareClock = "hm";

    private const string AmbiguousHour = "12h";

    private static readonly GroundingValueKind[] NumericKinds =
        [GroundingValueKind.Number, GroundingValueKind.Quantity, GroundingValueKind.Percent, GroundingValueKind.Duration];

    /// <summary>Labels <paramref name="values"/> (extracted from <paramref name="text"/>).</summary>
    /// <param name="text">The checked text (hashed into <see cref="GroundingResult.TextSha"/>).</param>
    /// <param name="values">Its values in text order.</param>
    /// <param name="owner">Values the owner stated.</param>
    /// <param name="evidence">Tool-result evidence, newest first.</param>
    /// <param name="maxSpans">Spans kept; further values are counted as omitted.</param>
    /// <param name="partial">Some evidence of the scope was unavailable.</param>
    public static GroundingResult Match(string text, IReadOnlyList<ExtractedValue> values, IReadOnlyList<EvidenceValue> owner, IReadOnlyList<EvidenceItem> evidence, int maxSpans, bool partial)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(evidence);
        var index = new EvidenceIndex(evidence);
        var spans = new List<GroundingSpan>(Math.Min(values.Count, maxSpans));
        int grounded = 0, ownerCount = 0, ungrounded = 0, uncheckedCount = 0, omitted = 0;
        foreach (var value in values)
        {
            var (status, evidenceId) = Label(value, owner, index, partial);
            switch (status)
            {
                case GroundingStatus.Grounded:
                    grounded++;
                    break;
                case GroundingStatus.Owner:
                    ownerCount++;
                    break;
                case GroundingStatus.Ungrounded:
                    ungrounded++;
                    break;
                default:
                    uncheckedCount++;
                    break;
            }

            if (spans.Count < maxSpans)
            {
                spans.Add(new GroundingSpan(value.Start, value.Length, value.Kind, status, evidenceId));
            }
            else
            {
                omitted++;
            }
        }

        return new GroundingResult
        {
            Spans = spans,
            TextSha = GroundingResult.ShaOf(text),
            Grounded = grounded,
            Owner = ownerCount,
            Ungrounded = ungrounded,
            Unchecked = uncheckedCount,
            Omitted = omitted,
            Partial = partial,
        };
    }

    /// <summary>True when evidence value <paramref name="candidate"/> backs message value <paramref name="value"/>.</summary>
    public static bool Matches(ExtractedValue value, EvidenceValue candidate)
    {
        var tolerance = Tolerance(value);
        switch (value.Kind)
        {
            case GroundingValueKind.Name:
                return candidate.Kind == GroundingValueKind.Name && candidate.Text is { } haystack && value.Text is { } needle && ContainsToken(haystack, needle);
            case GroundingValueKind.CalendarDate:
                return candidate.Kind == GroundingValueKind.CalendarDate && Math.Abs(candidate.Value - value.Value) <= tolerance;
            case GroundingValueKind.ClockTime:
                return (candidate.Kind == GroundingValueKind.ClockTime
                    && (Math.Abs(candidate.Value - value.Value) <= tolerance
                        || (value.Unit == AmbiguousHour && Math.Abs(candidate.Value - (value.Value + 720)) <= tolerance)))
                    || (value.Unit == BareClock && candidate.Kind == GroundingValueKind.Duration && Math.Abs(candidate.Value - value.Value) <= tolerance);
            case GroundingValueKind.Number:
                return Array.IndexOf(NumericKinds, candidate.Kind) >= 0 && Math.Abs(candidate.Value - value.Value) <= tolerance;
            default:
                if (value.Kind == GroundingValueKind.Duration && candidate.Kind == GroundingValueKind.ClockTime && candidate.Unit == BareClock
                    && Math.Abs(candidate.Value - value.Value) <= tolerance)
                {
                    return true;
                }

                if (candidate.Kind == value.Kind && string.Equals(candidate.Unit, value.Unit, StringComparison.Ordinal))
                {
                    return Math.Abs(candidate.Value - value.Value) <= tolerance;
                }

                // A unit-less number matches when it is the message value expressed in one of the dimension's common units.
                if (candidate.Kind != GroundingValueKind.Number || candidate.Value < MinUnitlessMatch)
                {
                    return false;
                }

                var factors = UnitTable.CommonFactors(value.Kind, value.Unit);
                for (var i = 0; i < factors.Count; i++)
                {
                    if (UnitlessMatches(candidate.Value, factors[i], value.Value))
                    {
                        return true;
                    }
                }

                return false;
        }
    }

    /// <summary>
    /// How far a match may be from <paramref name="value"/>: half the displayed precision; hedged values also allow
    /// 5 % relative, hedged clock times 15 minutes; dates are exact.
    /// </summary>
    internal static double Tolerance(ExtractedValue value)
    {
        if (value.Kind == GroundingValueKind.CalendarDate)
        {
            return Epsilon;
        }

        if (value.Kind == GroundingValueKind.ClockTime)
        {
            return (value.Hedged ? HedgedClockMinutes : 0) + Epsilon;
        }

        var half = value.Precision / 2;
        return (value.Hedged ? Math.Max(half, Math.Abs(value.Value) * 0.05) : half) + Epsilon;
    }

    /// <summary>
    /// A unit-less number backs a message value only when it expresses it exactly: <c>number × factor</c> equals the
    /// value within half of the number's own last digit (not the message's rounding window).
    /// </summary>
    private static bool UnitlessMatches(double number, double factor, double target) =>
        Math.Abs((number * factor) - target) <= (HalfLastDigit(number) * factor) + Epsilon;

    /// <summary>Half of the last shown digit of <paramref name="number"/>: 0.5 for an integer, 0.05 for one decimal.</summary>
    private static double HalfLastDigit(double number)
    {
        var text = number.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
        var dot = text.IndexOf('.', StringComparison.Ordinal);
        return text.Contains('E', StringComparison.Ordinal) || dot < 0 ? 0.5 : 0.5 * Math.Pow(10, -(text.Length - dot - 1));
    }

    private static (GroundingStatus Status, string? EvidenceId) Label(ExtractedValue value, IReadOnlyList<EvidenceValue> owner, EvidenceIndex index, bool partial)
    {
        if (value.Kind != GroundingValueKind.Name)
        {
            for (var i = 0; i < owner.Count; i++)
            {
                if (Matches(value, owner[i]))
                {
                    return (GroundingStatus.Owner, null);
                }
            }
        }

        var item = index.Find(value);
        if (item >= 0)
        {
            return (GroundingStatus.Grounded, index.IdOf(item));
        }

        return value.Kind == GroundingValueKind.Name || partial || HasTimeReading(value) ? (GroundingStatus.Unchecked, null) : (GroundingStatus.Ungrounded, null);
    }

    /// <summary>
    /// A bare number written <c>H.MM</c> (Danish "7.47" for 7:47) may state a time or a duration rather than a decimal;
    /// the evidence may hold it as one, so a miss cannot be called ungrounded.
    /// </summary>
    private static bool HasTimeReading(ExtractedValue value)
    {
        if (value.Kind != GroundingValueKind.Number || Math.Abs(value.Precision - 0.01) > Epsilon)
        {
            return false;
        }

        var hours = Math.Floor(value.Value + Epsilon);
        var minutes = Math.Round((value.Value - hours) * 100);
        return hours <= 24 && minutes < 60;
    }

    private static bool ContainsToken(string haystack, string needle)
    {
        var index = haystack.IndexOf(needle, StringComparison.Ordinal);
        while (index >= 0)
        {
            var before = index == 0 || !char.IsLetterOrDigit(haystack[index - 1]);
            var end = index + needle.Length;
            var after = end == haystack.Length || !char.IsLetterOrDigit(haystack[end]);
            if (before && after)
            {
                return true;
            }

            index = haystack.IndexOf(needle, index + 1, StringComparison.Ordinal);
        }

        return false;
    }

    /// <summary>Evidence values sorted by value per kind; an entry remembers its item (0 = newest).</summary>
    private sealed class EvidenceIndex
    {
        private readonly IReadOnlyList<EvidenceItem> items;
        private readonly Dictionary<GroundingValueKind, Entry[]> buckets;

        public EvidenceIndex(IReadOnlyList<EvidenceItem> items)
        {
            this.items = items;
            var lists = new Dictionary<GroundingValueKind, List<Entry>>();
            for (var i = 0; i < items.Count; i++)
            {
                foreach (var value in items[i].Values)
                {
                    if (!lists.TryGetValue(value.Kind, out var list))
                    {
                        list = [];
                        lists[value.Kind] = list;
                    }

                    list.Add(new Entry(value.Value, i, value.Unit, value.Text));
                }
            }

            this.buckets = lists.ToDictionary(pair => pair.Key, pair => pair.Value.OrderBy(e => e.Value).ThenBy(e => e.Item).ToArray());
        }

        public string IdOf(int item) => this.items[item].EvidenceId;

        /// <summary>The newest item that backs <paramref name="value"/>, or -1 (same rules as <see cref="Matches"/>).</summary>
        public int Find(ExtractedValue value)
        {
            var tolerance = Tolerance(value);
            var lo = value.Value - tolerance;
            var hi = value.Value + tolerance;
            switch (value.Kind)
            {
                case GroundingValueKind.Name:
                    return this.FindName(value.Text);
                case GroundingValueKind.CalendarDate:
                    return this.Range(GroundingValueKind.CalendarDate, lo, hi, unit: null, anyUnit: true);
                case GroundingValueKind.ClockTime:
                    var clock = value.Unit == AmbiguousHour
                        ? Newest(this.Range(GroundingValueKind.ClockTime, lo, hi, null, true), this.Range(GroundingValueKind.ClockTime, lo + 720, hi + 720, null, true))
                        : this.Range(GroundingValueKind.ClockTime, lo, hi, null, true);
                    return value.Unit == BareClock ? Newest(clock, this.Range(GroundingValueKind.Duration, lo, hi, null, true)) : clock;
                case GroundingValueKind.Number:
                    var best = -1;
                    foreach (var kind in NumericKinds)
                    {
                        best = Newest(best, this.Range(kind, lo, hi, null, true));
                    }

                    return best;
                default:
                    var found = this.Range(value.Kind, lo, hi, value.Unit, anyUnit: false);
                    if (value.Kind == GroundingValueKind.Duration)
                    {
                        found = Newest(found, this.Range(GroundingValueKind.ClockTime, lo, hi, BareClock, anyUnit: false));
                    }

                    var factors = UnitTable.CommonFactors(value.Kind, value.Unit);
                    for (var i = 0; i < factors.Count; i++)
                    {
                        found = Newest(found, this.UnitlessRange(value.Value, factors[i]));
                    }

                    return found;
            }
        }

        private static int Newest(int a, int b) => a < 0 ? b : b < 0 ? a : Math.Min(a, b);

        private int Range(GroundingValueKind kind, double lo, double hi, string? unit, bool anyUnit)
        {
            if (lo > hi || !this.buckets.TryGetValue(kind, out var entries))
            {
                return -1;
            }

            int left = 0, right = entries.Length;
            while (left < right)
            {
                var mid = (left + right) / 2;
                if (entries[mid].Value < lo)
                {
                    left = mid + 1;
                }
                else
                {
                    right = mid;
                }
            }

            var best = -1;
            for (var i = left; i < entries.Length && entries[i].Value <= hi; i++)
            {
                if ((anyUnit || string.Equals(entries[i].Unit, unit, StringComparison.Ordinal)) && (best < 0 || entries[i].Item < best))
                {
                    best = entries[i].Item;
                }
            }

            return best;
        }

        // The newest unit-less number that expresses target exactly at the given factor (see UnitlessMatches).
        private int UnitlessRange(double target, double factor)
        {
            if (!this.buckets.TryGetValue(GroundingValueKind.Number, out var entries))
            {
                return -1;
            }

            var center = target / factor;
            double lo = center - 0.5 - Epsilon, hi = center + 0.5 + Epsilon;
            int left = 0, right = entries.Length;
            while (left < right)
            {
                var mid = (left + right) / 2;
                if (entries[mid].Value < lo)
                {
                    left = mid + 1;
                }
                else
                {
                    right = mid;
                }
            }

            var best = -1;
            for (var i = left; i < entries.Length && entries[i].Value <= hi; i++)
            {
                if (entries[i].Value >= MinUnitlessMatch && (best < 0 || entries[i].Item < best) && UnitlessMatches(entries[i].Value, factor, target))
                {
                    best = entries[i].Item;
                }
            }

            return best;
        }

        private int FindName(string? needle)
        {
            if (needle is null || !this.buckets.TryGetValue(GroundingValueKind.Name, out var entries))
            {
                return -1;
            }

            var best = -1;
            foreach (var entry in entries)
            {
                if (entry.Text is { } haystack && (best < 0 || entry.Item < best) && ContainsToken(haystack, needle))
                {
                    best = entry.Item;
                }
            }

            return best;
        }

        private readonly record struct Entry(double Value, int Item, string? Unit, string? Text);
    }
}
