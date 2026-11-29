using Cortex.Contained.Agent.Host.Evaluation.Sanitising;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Sanitising;

public sealed class TextSanitiserTests
{
    private static readonly byte[] Secret = Enumerable.Range(1, PseudonymMap.SecretBytes).Select(i => (byte)i).ToArray();

    private static SanitiserLexicon Dictionary(params string[] lines) => SanitiserLexicon.Parse(lines);

    private static TextSanitiser Sanitiser(SanitiserLexicon? dictionary = null, byte[]? secret = null) =>
        new(dictionary ?? Dictionary(
            """{"term":"Alvenia","kind":"person"}""",
            """{"term":"Vena","kind":"person","entity":"alvenia"}""",
            """{"term":"Krøllvik","kind":"place"}""",
            """{"term":"example.org","kind":"public-host"}"""),
            new PseudonymMap(secret ?? Secret));

    [Fact]
    public void Sanitise_NamesAndVariants_OneConsistentPseudonymWithInflectionKept()
    {
        var sanitiser = Sanitiser();

        var first = sanitiser.Sanitise("Alvenia and Vena met in Krøllvik; Alvenias bike");
        var second = sanitiser.Sanitise("ALVENIA lives in Krollvik");

        var person = sanitiser.Sanitise("Alvenia");
        Assert.StartsWith("Person", person, StringComparison.Ordinal);
        Assert.Equal($"{person} and {person} met in {sanitiser.Sanitise("Krøllvik")}; {person}s bike", first);
        Assert.Equal($"{person} lives in {sanitiser.Sanitise("Krøllvik")}", second);
        Assert.DoesNotContain("lvenia", first + second, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Sanitise_Identifiers_ReplacedByStablePseudonymsDatesAndPricesKept()
    {
        var sanitiser = Sanitiser();
        const string text = "On 2026-05-04 at 14:30 I paid 129.95 to DK5000400440116243, mail a.person@example.com, call +45 12 34 56 78, cpr 010203-1234, <@123456789012345678>";

        var output = sanitiser.Sanitise(text);

        Assert.Contains("On 2026-05-04 at 14:30 I paid 129.95 to iban", output, StringComparison.Ordinal);
        Assert.Contains("@example.invalid", output, StringComparison.Ordinal);
        Assert.DoesNotContain("a.person", output, StringComparison.Ordinal);
        Assert.DoesNotContain("12 34 56 78", output, StringComparison.Ordinal);
        Assert.DoesNotContain("010203", output, StringComparison.Ordinal);
        Assert.DoesNotContain("123456789012345678", output, StringComparison.Ordinal);
        Assert.Matches(@"<@[1-9]\d{17}>", output);
        Assert.Equal(output, sanitiser.Sanitise(text));
    }

    [Fact]
    public void Sanitise_Urls_PublicHostKeptPrivateHostAndPathsPseudonymised()
    {
        var sanitiser = Sanitiser();

        var output = sanitiser.Sanitise("see https://example.org/users/alvenia?id=7 and http://family-blog.test/2026/trip");

        Assert.StartsWith("see https://example.org/p", output, StringComparison.Ordinal);
        Assert.Contains("http://host", output, StringComparison.Ordinal);
        Assert.Contains(".example/p", output, StringComparison.Ordinal);
        Assert.DoesNotContain("alvenia", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("family-blog", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_UrlsWithOtherSchemesOrNonAsciiHosts_HostsPseudonymisedPublicHostKept()
    {
        var sanitiser = Sanitiser();

        var output = sanitiser.Sanitise("wss://chat.family-blog.test/socket and ftp://files.test and sftp://bjørnebo.test/a and ssh://example.org/repo");

        Assert.Matches(@"^wss://host[a-z2-9]{8}\.example/p[a-z2-9]{8} and ftp://host[a-z2-9]{8}\.example and sftp://host[a-z2-9]{8}\.example/p[a-z2-9]{8} and ssh://example\.org/p[a-z2-9]{8}$", output);
        var scanner = new LeakageScanner(Dictionary("""{"term":"example.org","kind":"public-host"}"""), sanitiser.Pseudonyms);
        scanner.Scan("messages.Content", output);
        Assert.True(scanner.Passed, string.Join("; ", scanner.Findings.Select(f => f.Describe())));
    }

    [Fact]
    public void Sanitise_EscapedDigitsGluedToAGuid_ReplacedAndTheGuidKept()
    {
        var sanitiser = Sanitiser(ScanLexicon);
        const string guid = "82849550-6543-4648-8446-069e39666777";

        var output = sanitiser.Sanitise(guid + @"\u0031\u0032\u0033\u0034\u0035\u0036\u0037\u0038 ok");

        Assert.StartsWith(guid + " ", output, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\u0031", output, StringComparison.Ordinal);
        AssertNoResidual(sanitiser, output);
    }

    [Theory]
    [InlineData("ftp://Alvenia:pw@files.test/a")]
    [InlineData("see Alveniaxy://mette@blog.test/x")]
    [InlineData(@"x\nwkhmcydnqr://Alvenia.test:6486")]
    [InlineData(@"\nAlvenia55.7968, 12.1341196")]
    public void Sanitise_UserinfoGluedSchemesAndSuffixesIntoPseudonyms_LeakageCheckFindsNothing(string text)
    {
        var lexicon = Dictionary("""{"term":"Alvenia","kind":"person"}""", """{"term":"Mette","kind":"person"}""");
        var sanitiser = Sanitiser(lexicon);

        var output = sanitiser.Sanitise(text);

        var scanner = new LeakageScanner(lexicon, sanitiser.Pseudonyms);
        scanner.Scan("messages.Content", output);
        Assert.True(scanner.Passed, output + " : " + string.Join("; ", scanner.Findings.Select(f => f.Describe())));
        Assert.DoesNotContain(TextSanitiser.Redacted, output, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_HandlesAndZeroWidthObfuscation_Caught()
    {
        var sanitiser = Sanitiser();

        var output = sanitiser.Sanitise("ping @night_owl and Alve\u200Bnia");

        Assert.DoesNotContain("night_owl", output, StringComparison.Ordinal);
        Assert.Contains("@user", output, StringComparison.Ordinal);
        Assert.Equal(sanitiser.Sanitise("Alvenia"), output[(output.LastIndexOf(' ') + 1)..]);
    }

    [Fact]
    public void Sanitise_AnotherSecret_UnlinkablePseudonyms()
    {
        var other = Enumerable.Range(2, PseudonymMap.SecretBytes).Select(i => (byte)i).ToArray();

        Assert.NotEqual(Sanitiser().Sanitise("Alvenia"), Sanitiser(secret: other).Sanitise("Alvenia"));
    }

    private static readonly string[] InflectionLexicon =
    [
        """{"term":"Анна","kind":"person"}""",
        """{"term":"Маша","kind":"person"}""",
        """{"term":"Павел","kind":"person"}""",
        """{"term":"Дмитрий","kind":"person"}""",
        """{"term":"Ida","kind":"person"}""",
        """{"term":"Ole","kind":"person"}""",
        """{"term":"Bo","kind":"person"}""",
        """{"term":"Mette","kind":"person"}""",
    ];

    [Theory]
    [InlineData("Анна", "Анну")]
    [InlineData("Анна", "Анны")]
    [InlineData("Анна", "Анной")]
    [InlineData("Маша", "Маши")]
    [InlineData("Маша", "Машей")]
    [InlineData("Павел", "Павла")]
    [InlineData("Павел", "Павлу")]
    [InlineData("Павел", "Павлом")]
    [InlineData("Дмитрий", "Дмитрия")]
    [InlineData("Дмитрий", "Дмитрием")]
    public void Sanitise_RussianInflectedForms_SamePseudonymAsTheBaseForm(string baseForm, string inflected)
    {
        var sanitiser = Sanitiser(Dictionary(InflectionLexicon));

        var output = sanitiser.Sanitise("видел " + inflected + " вчера");

        var person = sanitiser.Sanitise(baseForm);
        Assert.StartsWith("видел " + person, output, StringComparison.Ordinal);
        Assert.DoesNotContain(inflected[..3], output, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Ida", "Idas bike")]
    [InlineData("Ole", "Oles bike")]
    [InlineData("Bo", "Bos bike")]
    [InlineData("Mette", "mette_notes.md")]
    [InlineData("Mette", "Mette2024")]
    [InlineData("Mette", "2024_mette.txt")]
    [InlineData("Anna", "anna_cv.pdf")]
    public void Sanitise_DanishGenitiveAndNamesGluedToUnderscoreOrDigits_Replaced(string name, string text)
    {
        var sanitiser = Sanitiser(Dictionary(InflectionLexicon.Append("""{"term":"Anna","kind":"person"}""").ToArray()));

        var output = sanitiser.Sanitise(text);

        Assert.Contains(sanitiser.Sanitise(name), output, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_OrdinaryWordsThatLookLikeShortNamesOrStems_Untouched()
    {
        var sanitiser = Sanitiser(Dictionary(InflectionLexicon));
        const string text = "The idea of an olive boat, Bobby, Oleander, boss and bold bonus; машина, Аннотация, Павловск, Дмитриевка, Metteborg";

        Assert.Equal(text, sanitiser.Sanitise(text));
    }

    [Fact]
    public void Sanitise_SamePhoneNumberInDifferentNotations_OnePseudonym()
    {
        var sanitiser = Sanitiser();

        var spaced = sanitiser.Sanitise("+45 12 34 56 78");
        var plain = sanitiser.Sanitise("12345678");

        Assert.StartsWith("phone", plain, StringComparison.Ordinal);
        Assert.Equal(plain, spaced);
        Assert.Equal(plain, sanitiser.Sanitise("0045 1234 5678"));
        Assert.Equal(plain, sanitiser.Sanitise("+4512345678"));
        Assert.NotEqual(plain, sanitiser.Sanitise("12345679"));
    }

    [Fact]
    public void Sanitise_EntityNotWrittenLikeTheCanonicalTerm_StillGroupsVariants()
    {
        var sanitiser = Sanitiser(Dictionary(
            """{"term":"PersonA","kind":"person","entity":"PersonA"}""",
            """{"term":"Alias","kind":"person","entity":"PERSONA"}""",
            """{"term":"Alvenia","kind":"person"}""",
            """{"term":"Vena","kind":"person","entity":"ALVENIA"}"""));

        Assert.Equal(sanitiser.Sanitise("PersonA"), sanitiser.Sanitise("Alias"));
        Assert.Equal(sanitiser.Sanitise("Alvenia"), sanitiser.Sanitise("Vena"));
        Assert.NotEqual(sanitiser.Sanitise("Alvenia"), sanitiser.Sanitise("PersonA"));
    }

    [Fact]
    public void Parse_BadLines_NamedInTheError()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Dictionary(
            """{"term":"Alvenia","kind":"person"}""", """{"term":"A","kind":"person"}""", """{"term":"Bo","kind":"pet"}""", "not json"));

        Assert.Contains("lines 2, 3, 4", error.Message, StringComparison.Ordinal);
    }

    private static readonly SanitiserLexicon ScanLexicon = Dictionary(
        """{"term":"Alvenia","kind":"person"}""",
        """{"term":"example.org","kind":"public-host"}""");

    private static void AssertNoResidual(TextSanitiser sanitiser, params string[] outputs)
    {
        var scanner = new LeakageScanner(ScanLexicon, sanitiser.Pseudonyms);
        foreach (var output in outputs)
        {
            scanner.Scan("messages.Content", output);
        }

        Assert.True(scanner.Passed, string.Join("; ", scanner.Findings.Select(f => f.Describe())));
    }

    [Fact]
    public void Sanitise_PhoneInsideACoordinatePairThatStartsInAUrl_ReplacedOnTheRecheck()
    {
        // The pair 55.676, 12.12345678 starts inside the URL (skipped), and the phone 12345678 lost to the pair.
        var sanitiser = Sanitiser(ScanLexicon);

        var output = sanitiser.Sanitise("map https://maps.test/?ll=55.676, 12.12345678 ok");

        Assert.DoesNotContain("12345678", output, StringComparison.Ordinal);
        AssertNoResidual(sanitiser, output);
    }

    [Fact]
    public void Sanitise_PseudonymEndingInDigitsGluedToDigits_NoPhoneLeft()
    {
        // A token may end in two digits (2-9); glued to the six digits after the name they made an eight-digit phone.
        var probe = new PseudonymMap(Secret);
        var name = Enumerable.Range(0, 2000).Select(i => "Navn" + new string((char)('a' + (i % 26)), 1) + new string((char)('a' + (i / 26 % 26)), 1) + "ia")
            .First(n => probe.For("person", SanitiserLexicon.Canonical(n)) is var p && char.IsAsciiDigit(p[^1]) && char.IsAsciiDigit(p[^2]) && !char.IsAsciiDigit(p[^3]));
        var sanitiser = Sanitiser(Dictionary($$"""{"term":"{{name}}","kind":"person"}"""));

        var output = sanitiser.Sanitise(name + "123456 ok");

        Assert.StartsWith(sanitiser.Sanitise(name), output, StringComparison.Ordinal);
        Assert.DoesNotContain("123456", output, StringComparison.Ordinal);
        AssertNoResidual(sanitiser, output);
    }

    [Fact]
    public void Sanitise_LiteralEscapedDigits_ReplacedLikeTheDigits()
    {
        var sanitiser = Sanitiser(ScanLexicon);

        var output = sanitiser.Sanitise(@"ring \u0031\u0032\u0033\u0034\u0035\u0036\u0037\u0038 or a\n123456789");

        AssertNoResidual(sanitiser, output);
        Assert.StartsWith("ring phone", output, StringComparison.Ordinal);
    }

    [Fact]
    public void Sanitise_EscapedNumberOrPhone_SamePseudonymAsThePlainValue()
    {
        var sanitiser = Sanitiser(ScanLexicon);

        var number = sanitiser.Sanitise(@"id \u0031\u0032\u0033\u0034\u0035\u0036\u0037\u0038\u0039");
        var phone = sanitiser.Sanitise(@"ring +\u0034\u0035\u0031\u0032\u0033\u0034\u0035\u0036\u0037\u0038");

        Assert.Equal("id " + sanitiser.Sanitise("123456789"), number);
        Assert.Equal("ring +" + sanitiser.Sanitise("12345678"), phone);
    }

    [Fact]
    public void Sanitise_Guids_UnchangedAndAPhoneNextToOneStillReplaced()
    {
        var sanitiser = Sanitiser(Dictionary("""{"term":"Ada","kind":"person"}"""));
        const string guids = "ids 12345678-1234-4567-8901-234567890123, a1b2c3d4-e5f6-4a7b-8c9d-0e12345678fa and ADA1B2C3-4D5E-4F60-8172-ADA123456789";

        var output = sanitiser.Sanitise(guids + " call 87 65 43 21, Ada");

        Assert.Equal($"{guids} call {sanitiser.Sanitise("87654321")}, {sanitiser.Sanitise("Ada")}", output);
    }

    private static readonly string[] TermForms =
    [
        """{"term":"Alvenia","kind":"person"}""",
        """{"term":"X. Søren Ølsen","kind":"person"}""",
        """{"term":"Krøllvik","kind":"place"}""",
        """{"term":"Анна","kind":"person"}""",
        """{"term":"Strauß","kind":"person"}""",
        """{"term":"Mette","kind":"person"}""",
        """{"term":"Ida","kind":"person"}""",
        """{"term":"Bjørnebo Café","kind":"org"}""",
        """{"term":"example.org","kind":"public-host"}""",
    ];

    // Spellings the leakage check folds to the term: case, diacritics added, removed or swapped (ø/o, é/e, ß/ss).
    private static IEnumerable<string> Spellings(string term, Random random)
    {
        var folded = SanitiserLexicon.Canonical(term);
        yield return term;
        yield return folded;
        yield return term.ToUpperInvariant();
        yield return term.ToLowerInvariant();
        for (var n = 0; n < 6; n++)
        {
            var mixed = new System.Text.StringBuilder();
            foreach (var c in term)
            {
                var plain = SanitiserLexicon.Canonical(c.ToString());
                var pick = random.Next(4);
                mixed.Append(pick switch
                {
                    0 when plain.Length > 0 => plain,
                    1 when plain == "e" => "é",
                    1 when plain == "o" => "ö",
                    1 when plain == "a" => "á",
                    2 => char.ToUpperInvariant(c).ToString(),
                    _ => c.ToString(),
                });
            }

            yield return mixed.ToString();
        }
    }

    [Fact]
    public void Sanitise_EveryDictionaryForm_LeakageCheckFindsNoTerm()
    {
        var lexicon = Dictionary(TermForms);
        var sanitiser = Sanitiser(lexicon);
        var random = new Random(4242);
        var outputs = new List<(string Input, string Output)>();
        foreach (var term in lexicon.Entries.Where(e => e.Kind != "public-host").Select(e => e.Term))
        {
            foreach (var form in Spellings(term, random).ToList())
            {
                string[] texts =
                [
                    $"see wss://{form}2024.test/x", $"ftp://{form}.dk/ab", $"https://{form}.example.org/p", $"sftp://files.{form}.net",
                    $"met {form} today", $"{form}2024 and 2024{form}", $"{form}_notes.md", $"({form}), \"{form}\"",
                    System.Text.Json.JsonSerializer.Serialize(new { q = $"to {form}" }, System.Text.Json.JsonSerializerOptions.Web),
                ];
                outputs.AddRange(texts.Select(t => (t, sanitiser.Sanitise(t))));
            }
        }

        var failures = new List<string>();
        foreach (var (input, output) in outputs)
        {
            var scanner = new LeakageScanner(lexicon, sanitiser.Pseudonyms);
            scanner.Scan("messages.Content", output);
            if (!scanner.Passed)
            {
                failures.Add(input + " => " + output + " : " + string.Join("; ", scanner.Findings.Select(f => f.Describe())));
            }
        }

        Assert.True(failures.Count == 0, failures.Count + " leaks:\n" + string.Join("\n", failures.Take(15)));
    }

    private static readonly string[] UrlLexicon =
    [
        """{"term":"Alvenia","kind":"person"}""",
        """{"term":"Mette","kind":"person"}""",
        """{"term":"Krøllvik","kind":"place"}""",
        """{"term":"Bjørnebo","kind":"org"}""",
        """{"term":"mette2024.dk","kind":"public-host"}""",
        """{"term":"krøllvik.dk","kind":"public-host"}""",
        """{"term":"blog.alvenia.org","kind":"public-host"}""",
        """{"term":"bjørnebo.example.org","kind":"public-host"}""",
        """{"term":"example.org","kind":"public-host"}""",
    ];

    // Terms in every part of a URL: public and private hosts (glued to digits, before the TLD, in subdomains), any
    // scheme of 2-10 letters, userinfo, port, path, query, trailing punctuation; plain, quoted and inside JSON.
    private static IEnumerable<string> UrlTexts(Random random)
    {
        string[] hosts = ["mette2024.dk", "krøllvik.dk", "blog.alvenia.org", "bjørnebo.example.org", "example.org", "Mette2024.dk", "KRØLLVIK.DK", "alvenia.test", "mette.example.org", "files.krollvik.net", "bjørnebo2.dk"];
        string[] users = ["", "alvenia@", "mette:pw@", "x@"];
        string[] ports = ["", ":8080", ":21"];
        string[] paths = ["", "/", "/Alvenia/x", "/a?q=Mette&b=1", "/#krøllvik", "/files/Bjørnebo2024.pdf"];
        string[] tails = ["", ".", ",", ")", "\"", " ok"];
        for (var i = 0; i < 600; i++)
        {
            var scheme = new string(Enumerable.Range(0, random.Next(2, 11)).Select(_ => (char)('a' + random.Next(26))).ToArray());
            var url = scheme + "://" + users[random.Next(users.Length)] + hosts[random.Next(hosts.Length)] + ports[random.Next(ports.Length)] + paths[random.Next(paths.Length)];
            var text = "see " + url + tails[random.Next(tails.Length)];
            yield return text;
            yield return "(" + url + ")";
            yield return System.Text.Json.JsonSerializer.Serialize(new { q = text }, System.Text.Json.JsonSerializerOptions.Web);
        }
    }

    [Fact]
    public void Sanitise_TermsAnywhereInUrls_LeakageCheckFindsNoTerm()
    {
        var lexicon = Dictionary(UrlLexicon);
        var sanitiser = Sanitiser(lexicon);
        var failures = new List<string>();
        foreach (var text in UrlTexts(new Random(9001)))
        {
            var output = sanitiser.Sanitise(text);
            var scanner = new LeakageScanner(lexicon, sanitiser.Pseudonyms);
            scanner.Scan("messages.Content", output);
            if (scanner.Findings.Any(f => f.Kind == "dictionary-term"))
            {
                failures.Add(text + " => " + output);
            }
        }

        Assert.True(failures.Count == 0, failures.Count + " leaks:\n" + string.Join("\n", failures.Take(15)));
    }

    // Fragments of everything the leakage check looks for, glued, spaced and escaped in random combinations.
    private static string CombinedText(Random random)
    {
        string Digits(int n) => new(Enumerable.Range(0, n).Select(_ => (char)('0' + random.Next(10))).ToArray());
        string Hex(int n) => new(Enumerable.Range(0, n).Select(_ => "0123456789abcdef"[random.Next(16)]).ToArray());
        string Term() => random.Next(6) switch
        {
            0 => "Alvenia",
            1 => "MÉTTE",
            2 => "krollvik",
            3 => "Bjørnebo",
            4 => "Alvéniá",
            _ => "mette",
        };
        string Url() => new string(Enumerable.Range(0, random.Next(2, 11)).Select(_ => (char)('a' + random.Next(26))).ToArray()) + "://"
            + (random.Next(4) == 0 ? Term() + "@" : string.Empty)
            + (random.Next(3) switch { 0 => "mette2024.dk", 1 => "example.org", _ => Term() + Digits(random.Next(0, 5)) + ".test" })
            + (random.Next(3) == 0 ? ":" + Digits(4) : string.Empty)
            + (random.Next(2) == 0 ? "/" + Term() + "/" + Digits(random.Next(0, 10)) : string.Empty);
        string[] fragments =
        [
            Term(), Term() + Digits(random.Next(1, 9)), Digits(random.Next(1, 9)) + Term(), Url(),
            Digits(8), Digits(2) + " " + Digits(2) + " " + Digits(2) + " " + Digits(2), "+45 " + Digits(8), "0045" + Digits(8), Digits(random.Next(9, 20)),
            "010203-" + Digits(4), Term().ToLowerInvariant() + "@x" + Digits(2) + ".dk", "@" + Term().ToLowerInvariant() + "_" + Digits(2),
            "55." + Digits(4) + ", 12." + Digits(random.Next(3, 10)), "DK50" + "0040" + "0440" + "116243",
            Hex(8) + "-" + Hex(4) + "-4" + Hex(3) + "-8" + Hex(3) + "-" + Hex(12), Digits(8) + "-" + Digits(4) + "-4" + Digits(3) + "-8" + Digits(3) + "-" + Hex(4) + Digits(8),
            "\\u0022", "\\n", "\\u0031\\u0032\\u0033\\u0034\\u0035\\u0036\\u0037\\u0038", "\"", "'", " ", " ", ", ", ".", "(", ")", "_", "-", "é", "и",
        ];
        var builder = new System.Text.StringBuilder();
        var count = random.Next(1, 8);
        for (var i = 0; i < count; i++)
        {
            builder.Append(fragments[random.Next(fragments.Length)]);
            if (random.Next(3) > 0)
            {
                builder.Append(random.Next(4) == 0 ? "\n" : " ");
            }
        }

        return builder.ToString();
    }

    [Fact]
    public void Sanitise_CombinedGeneratedTexts_LeakageCheckFindsNothingPlainOrInJson()
    {
        var lexicon = Dictionary(
            """{"term":"Alvenia","kind":"person"}""",
            """{"term":"Mette","kind":"person"}""",
            """{"term":"Krøllvik","kind":"place"}""",
            """{"term":"Bjørnebo","kind":"org"}""",
            """{"term":"mette2024.dk","kind":"public-host"}""",
            """{"term":"example.org","kind":"public-host"}""");
        var sanitiser = Sanitiser(lexicon);
        var random = new Random(int.Parse(Environment.GetEnvironmentVariable("SANITISER_SEED") ?? "777", System.Globalization.CultureInfo.InvariantCulture));
        var cases = int.Parse(Environment.GetEnvironmentVariable("SANITISER_CASES") ?? "3000", System.Globalization.CultureInfo.InvariantCulture);
        var outputs = new List<(string Input, string Output)>();
        for (var i = 0; i < cases; i++)
        {
            var text = CombinedText(random);
            outputs.Add((text, sanitiser.Sanitise(text)));
        }

        var failures = new List<string>();
        foreach (var (input, output) in outputs)
        {
            var scanner = new LeakageScanner(lexicon, sanitiser.Pseudonyms);
            scanner.Scan("messages.Content", output);
            scanner.Scan("messages.ToolCalls", System.Text.Json.JsonSerializer.Serialize(
                new[] { new Cortex.Contained.Agent.Host.Storage.ToolCallSummaryEntry("tool", output, true, "before") }, System.Text.Json.JsonSerializerOptions.Web));
            scanner.Scan("memories.jsonl", System.Text.Json.JsonSerializer.Serialize(new { content = output }, System.Text.Json.JsonSerializerOptions.Web));
            if (!scanner.Passed)
            {
                failures.Add(input.Replace("\n", "⏎", StringComparison.Ordinal) + " => " + output.Replace("\n", "⏎", StringComparison.Ordinal) + " : " + string.Join("; ", scanner.Findings.Select(f => f.Describe())));
            }
        }

        Assert.True(failures.Count == 0, failures.Count + " leaks:\n" + string.Join("\n", failures.Take(12)));

        // The inert marker is the last resort for values glued beyond what the passes untangle, not the usual outcome.
        var redacted = outputs.Count(o => o.Output.Contains(TextSanitiser.Redacted, StringComparison.Ordinal));
        Assert.True(redacted * 100 <= cases, $"{redacted} of {cases} outputs needed the redaction marker");
    }

    [Fact]
    public void Sanitise_CleanText_Unchanged()
    {
        var sanitiser = Sanitiser();
        const string text = "On 2026-05-04 at 14:30 (\"ok\") I paid 129.95 for 3 tickets, see https://example.org; ref 12345, \\n done.";

        Assert.Equal(text, sanitiser.Sanitise(text));
    }

    [Fact]
    public void Sanitise_OutputTheCheckAlreadyPasses_NotChangedByTheRecheck()
    {
        var sanitiser = Sanitiser();

        var output = sanitiser.Sanitise("Alvenia in Krøllvik, call +45 12 34 56 78 or @night_owl");

        Assert.Equal($"{sanitiser.Sanitise("Alvenia")} in {sanitiser.Sanitise("Krøllvik")}, call {sanitiser.Sanitise("12345678")} or @{sanitiser.Sanitise("@night_owl")[1..]}", output);
    }

    [Fact]
    public void Sanitise_GeneratedDigitAndPunctuationStrings_LeakageCheckFindsNothing()
    {
        const string alphabet = "0123456789000045      +-.,:;/\\\"'()@_xé\nи";
        string[] fragments = ["Alvenia", "https://a.test/", "https://example.org/", "@", "+45 ", "0045", "\\u0022", "\\n", "mail@x.dk", "55.676, ", "Alvenia12", "…"];
        var random = new Random(20261129);
        var sanitiser = Sanitiser(ScanLexicon);
        var outputs = new List<string>();
        for (var i = 0; i < 2000; i++)
        {
            var builder = new System.Text.StringBuilder();
            var length = random.Next(4, 60);
            while (builder.Length < length)
            {
                builder.Append(random.Next(8) == 0 ? fragments[random.Next(fragments.Length)] : alphabet[random.Next(alphabet.Length)].ToString());
            }

            var output = sanitiser.Sanitise(builder.ToString());
            Assert.Equal(output, sanitiser.Sanitise(builder.ToString()));
            outputs.Add(output);
            outputs.Add(System.Text.Json.JsonSerializer.Serialize(
                new[] { new Cortex.Contained.Agent.Host.Storage.ToolCallSummaryEntry("tool", output, true, "before") },
                System.Text.Json.JsonSerializerOptions.Web));
        }

        var check = new LeakageScanner(ScanLexicon, sanitiser.Pseudonyms);
        foreach (var output in outputs)
        {
            check.Scan("messages.Content", output);
        }

        var residual = check.Findings.Where(f => f.Kind != "dictionary-term").ToList();
        Assert.True(residual.Count == 0, string.Join("; ", residual.Select(f => f.Describe())));
    }
}
