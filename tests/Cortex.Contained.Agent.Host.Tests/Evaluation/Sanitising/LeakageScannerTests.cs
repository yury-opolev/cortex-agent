using Cortex.Contained.Agent.Host.Evaluation.Sanitising;

namespace Cortex.Contained.Agent.Host.Tests.Evaluation.Sanitising;

public sealed class LeakageScannerTests
{
    private static readonly byte[] Secret = Enumerable.Range(1, PseudonymMap.SecretBytes).Select(i => (byte)i).ToArray();

    private static readonly SanitiserLexicon Lexicon = SanitiserLexicon.Parse(
    [
        """{"term":"Krøllvik","kind":"place"}""",
        """{"term":"Alvenia","kind":"person"}""",
        """{"term":"example.org","kind":"public-host"}""",
    ]);

    [Fact]
    public void Scan_SanitisedText_Passes()
    {
        var sanitiser = new TextSanitiser(Lexicon, new PseudonymMap(Secret));
        var output = sanitiser.Sanitise(
            "Alvenia (a.person@example.com, +45 12 34 56 78, cpr 010203-1234) posted https://example.org/x and http://blog.test/y from Krøllvik, id 123456789012345678, @night_owl");
        var scanner = new LeakageScanner(Lexicon, sanitiser.Pseudonyms);

        scanner.Scan("messages.Content", output);

        Assert.True(scanner.Passed, string.Join("; ", scanner.Findings));
    }

    [Theory]
    [InlineData("we drove to Krollvik", "dictionary-term")]
    [InlineData("ALVENIAS bike", "dictionary-term")]
    [InlineData("mail a.person@example.com", "email")]
    [InlineData("cpr 010203-1234", "cpr")]
    [InlineData("id 123456789012345678", "number")]
    [InlineData("ping @night_owl", "handle")]
    [InlineData("see http://blog.test/y", "url-host")]
    [InlineData("see ftp://blog.test/y", "url-host")]
    [InlineData("see wss://bjørnebo.test", "url-host")]
    [InlineData("we drove to Krø\u200Bllvik", "dictionary-term")]
    public void Scan_ResidualPersonalValue_FoundByKindWithoutText(string text, string kind)
    {
        var scanner = new LeakageScanner(Lexicon, []);

        scanner.Scan("history.dataset.text", text);

        Assert.False(scanner.Passed);
        var finding = Assert.Single(scanner.Findings);
        Assert.Equal(("history.dataset.text", kind, 1), (finding.Location, finding.Kind, finding.Count));
    }

    [Fact]
    public void Scan_Finding_RecordsTheShapeWithoutDigitsOrLetters()
    {
        var scanner = new LeakageScanner(Lexicon, []);

        scanner.Scan("messages.Content", "please call 12 34 56 78 now");

        var finding = Assert.Single(scanner.Findings);
        Assert.Equal([" aaaa ⟦dd dd dd dd⟧ aaa"], finding.Shapes);
        Assert.Contains("(shapes: « aaaa ⟦dd dd dd dd⟧ aaa»)", finding.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_NamesInOtherScripts_ShapesHoldOnlyMasksMarkersAndAsciiPunctuation()
    {
        string[] names = ["राहुल", "สมศักดิ์", "مُحَمَّد", "שָׁלוֹם", "Анна", "王小明"];
        var lexicon = SanitiserLexicon.Parse(names.Select(n => $$"""{"term":"{{n}}","kind":"person"}""").ToArray());
        var scanner = new LeakageScanner(lexicon, []);

        foreach (var name in names)
        {
            scanner.Scan("messages.Content", $"{name} {name}: 12 34 56 78 «{name}» ‹x› ½ {new string('7', 50)} ¶{name}");
        }

        var shapes = scanner.Findings.SelectMany(f => f.Shapes).ToList();
        Assert.Contains(scanner.Findings, f => f.Kind == "dictionary-term");
        Assert.All(shapes, s => Assert.Matches(@"^[ad?⟦⟧ !-/:-@\[-`{-~]+$", s));
    }

    [Fact]
    public void Scan_ManyFindings_AtMostFiveShapesWithoutDigitsOrLetters()
    {
        var scanner = new LeakageScanner(Lexicon, []);
        var random = new Random(7);
        for (var i = 0; i < 50; i++)
        {
            scanner.Scan("messages.Content", $"Øre{i} ✓ \"{random.Next(10_000_000, 99_999_999)}\" Ωx ⟨{new string('9', 9 + (i % 40))}⟩ @nick{i} Krollvik ﬁ");
        }

        Assert.NotEmpty(scanner.Findings);
        foreach (var finding in scanner.Findings)
        {
            Assert.InRange(finding.Shapes.Count, 1, 5);
            Assert.All(finding.Shapes, s => Assert.DoesNotContain(s, c => char.IsNumber(c) || (char.IsLetter(c) && c is not ('a' or 'd'))));
            Assert.All(finding.Shapes, s => Assert.True(s.Length <= 6 + 1 + 40 + 3 + 1 + 6, s));
        }
    }

    [Fact]
    public void Scan_SanitisedToolCallsWithAQuotedDateInTheArguments_Passes()
    {
        // The default JSON encoder writes the quote as \u0022: "\u00222026-05-04" once looked like the phone 00222026.
        var sanitiser = new TextSanitiser(Lexicon, new PseudonymMap(Secret));
        var entries = new[]
        {
            new Cortex.Contained.Agent.Host.Storage.ToolCallSummaryEntry("history_search", sanitiser.Sanitise("""{"from":"2026-05-04","to":"20…"""), true, "before"),
            new Cortex.Contained.Agent.Host.Storage.ToolCallSummaryEntry("send", sanitiser.Sanitise("""{"text":"+12345678 и 10 30 'ок'"}"""), true, "after"),
        };
        var json = System.Text.Json.JsonSerializer.Serialize(entries, System.Text.Json.JsonSerializerOptions.Web);
        var scanner = new LeakageScanner(Lexicon, sanitiser.Pseudonyms);

        scanner.Scan("messages.ToolCalls", json);

        Assert.True(scanner.Passed, string.Join("; ", scanner.Findings.Select(f => f.Describe())));
    }

    private static readonly SanitiserLexicon EscapeLexicon = SanitiserLexicon.Parse(
    [
        """{"term":"Søren","kind":"person"}""",
        """{"term":"Анна","kind":"person"}""",
    ]);

    [Fact]
    public void Scan_JsonEscapedDanishAndCyrillicNames_FoundInToolCallsMemoriesAndPastedJson()
    {
        var scanner = new LeakageScanner(EscapeLexicon, []);
        var toolCalls = System.Text.Json.JsonSerializer.Serialize(
            new[] { new Cortex.Contained.Agent.Host.Storage.ToolCallSummaryEntry("send", "til Søren", true, "after") },
            System.Text.Json.JsonSerializerOptions.Web);
        var memory = System.Text.Json.JsonSerializer.Serialize(new { content = "встретил Анна" }, System.Text.Json.JsonSerializerOptions.Web);
        Assert.Contains(@"\u00F8", toolCalls, StringComparison.Ordinal);

        scanner.Scan("messages.ToolCalls", toolCalls);
        scanner.Scan("memories.jsonl", memory);
        scanner.Scan("messages.Content", """pasted {"to":"S\u00F8ren","cc":"\u0410\u043D\u043D\u0430"}""");

        Assert.Equal(
            [("memories.jsonl", "dictionary-term", 1), ("messages.Content", "dictionary-term", 2), ("messages.ToolCalls", "dictionary-term", 1)],
            scanner.Findings.Select(f => (f.Location, f.Kind, f.Count)).ToList());
    }

    [Fact]
    public void Sanitise_PastedJsonWithEscapedNames_ReplacedAndPasses()
    {
        var sanitiser = new TextSanitiser(EscapeLexicon, new PseudonymMap(Secret));

        var output = sanitiser.Sanitise("""pasted {"to":"S\u00F8ren","cc":"\u0410\u043D\u043D\u0430"}""");

        Assert.Equal($$"""pasted {"to":"{{sanitiser.Sanitise("Søren")}}","cc":"{{sanitiser.Sanitise("Анна")}}"}""", output);
        var scanner = new LeakageScanner(EscapeLexicon, sanitiser.Pseudonyms);
        scanner.Scan("messages.Content", output);
        Assert.True(scanner.Passed, string.Join("; ", scanner.Findings.Select(f => f.Describe())));
    }

    // Memory ids whose hex holds eight digits in a row: in the first group, or in the last one between letters.
    private const string Guids = """{"memoryId":"12345678-1234-4567-8901-234567890123"},{"memoryId":"a1b2c3d4-e5f6-4a7b-8c9d-0e12345678fa"},{"id":"ADA1B2C3-4D5E-4F60-8172-ADA123456789"}""";

    [Fact]
    public void Scan_GuidsWithDigitRunsOrHexTerms_NotFlagged()
    {
        var scanner = new LeakageScanner(SanitiserLexicon.Parse(["""{"term":"Ada","kind":"person"}"""]), []);

        scanner.Scan("memory/dataset.jsonl", Guids);

        Assert.True(scanner.Passed, string.Join("; ", scanner.Findings.Select(f => f.Describe())));
    }

    [Fact]
    public void Scan_TwoGuidsSideBySideReadAsACardNumber_NotFlagged()
    {
        var scanner = new LeakageScanner(Lexicon, []);

        scanner.Scan("messages.Content", "12345678-1234-4567-8901-234567890123 23456789-1234-4567-8901-234567890123");

        Assert.True(scanner.Passed, string.Join("; ", scanner.Findings.Select(f => f.Describe())));
    }

    [Fact]
    public void Scan_PhonePseudonymWithAnAllDigitTokenInsideJson_NotFlagged()
    {
        var scanner = new LeakageScanner(Lexicon, ["phone33533359"]);

        scanner.Scan("messages.ToolCalls", """[{"name":"tool","args":"phone33533359","ok":true}]""");

        Assert.True(scanner.Passed, string.Join("; ", scanner.Findings.Select(f => f.Describe())));
    }

    [Fact]
    public void Scan_PhoneNextToAGuid_Found()
    {
        var scanner = new LeakageScanner(Lexicon, []);

        scanner.Scan("messages.Content", "id a1b2c3d4-e5f6-4a7b-8c9d-0e12345678fa 87 65 43 21");

        Assert.Equal(("phone", 1), (Assert.Single(scanner.Findings).Kind, scanner.Findings[0].Count));
    }

    [Fact]
    public void Scan_EscapedDigitsInAJsonString_Found()
    {
        var scanner = new LeakageScanner(Lexicon, []);

        scanner.Scan("memories.jsonl", """{"content":"ring \u0031\u0032\u0033\u0034\u0035\u0036\u0037\u0038"}""");

        Assert.Equal("phone", Assert.Single(scanner.Findings).Kind);
    }

    private static readonly SanitiserLexicon InflectionLexicon = SanitiserLexicon.Parse(
    [
        """{"term":"Анна","kind":"person"}""",
        """{"term":"Маша","kind":"person"}""",
        """{"term":"Павел","kind":"person"}""",
        """{"term":"Дмитрий","kind":"person"}""",
        """{"term":"Ida","kind":"person"}""",
        """{"term":"Ole","kind":"person"}""",
        """{"term":"Bo","kind":"person"}""",
        """{"term":"Mette","kind":"person"}""",
        """{"term":"Ab","kind":"other"}""",
    ]);

    [Theory]
    [InlineData("видел Анну")]
    [InlineData("видел Анны")]
    [InlineData("с Машей")]
    [InlineData("Маши нет")]
    [InlineData("у Павла")]
    [InlineData("с Павлом")]
    [InlineData("Дмитрия")]
    [InlineData("Дмитрием")]
    [InlineData("Idas bike")]
    [InlineData("Oles bike")]
    [InlineData("Bos bike")]
    [InlineData("anna_cv.pdf Mette")]
    [InlineData("mette_notes.md")]
    [InlineData("Mette2024")]
    [InlineData("2024_ida.txt")]
    public void Scan_InflectedGluedOrGenitiveTerms_Found(string text)
    {
        var scanner = new LeakageScanner(InflectionLexicon, []);

        scanner.Scan("messages.Content", text);

        Assert.False(scanner.Passed, text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Scan_TermBetweenDigitsInsideAPseudonym_NotFlagged(bool termsOnly)
    {
        var scanner = new LeakageScanner(InflectionLexicon, ["Persond4ab7xqz", "maild4ab7xqz@example.invalid"], termsOnly);

        scanner.Scan("messages.Content", "met Persond4ab7xqz and Persond4ab7xqzs, mail maild4ab7xqz@example.invalid");

        Assert.True(scanner.Passed, string.Join("; ", scanner.Findings));
    }

    [Fact]
    public void Scan_TermNextToADigitOutsideAPseudonym_Found()
    {
        var scanner = new LeakageScanner(InflectionLexicon, ["Persond4ab7xqz"]);

        scanner.Scan("messages.Content", "file 4ab7xqz and ab7xqz_ab");

        Assert.False(scanner.Passed);
    }

    [Fact]
    public void Scan_SanitisedInflectedAndGluedNames_Passes()
    {
        var sanitiser = new TextSanitiser(InflectionLexicon, new PseudonymMap(Secret));
        var output = sanitiser.Sanitise("видел Анну и Павла, Idas bike, anna_cv.pdf, mette_notes.md, Mette2024, Ab7 2024_ab");
        var scanner = new LeakageScanner(InflectionLexicon, sanitiser.Pseudonyms);

        scanner.Scan("messages.Content", output);

        Assert.True(scanner.Passed, output + " " + string.Join("; ", scanner.Findings));
    }

    [Fact]
    public void Scan_WordThatOnlyStartsLikeATerm_NotFlagged()
    {
        var scanner = new LeakageScanner(Lexicon, []);

        scanner.Scan("messages.Content", "alvenianisation of the krollvikskyline");

        Assert.True(scanner.Passed);
    }
}
