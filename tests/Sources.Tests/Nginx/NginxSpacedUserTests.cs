using System.Text;
using Urlog.Core.Sources;
using Urlog.Sources.Nginx;

namespace Urlog.Sources.Tests.Nginx;

/// <summary>
/// <c>fixtures/nginx/spaced-user/</c>: invented access lines whose user name holds spaces, in a plain
/// <c>combined</c> file and in a site's layout with one added token (<c>combined+1</c>). The names carry what a
/// client can put there: several words, two spaces in a row, backslashes, quotes escaped and raw, brackets,
/// control bytes escaped and raw, non-ASCII. Each file also holds the lines that must still be refused: a name
/// that would start with a dash, a value in the identity place, another count of added tokens, a cut line.
/// </summary>
public sealed class NginxSpacedUserTests
{
    private const string Core = " [01/Mar/2026:00:00:00 +0000] \"GET / HTTP/1.1\" 200 5 \"-\" \"curl/8.11.0\"";

    private static string Fixture(string file) => Path.Combine(Fixtures.Root, "fixtures", "nginx", "spaced-user", file);

    [Theory]
    [InlineData("combined", 80, 4)]
    [InlineData("site", 80, 4)]
    public async Task TheFixtureGivesItsExpectedRowsWhateverTheChunks(string name, int lines, int rejects)
    {
        var expected = Fixtures.ReadExpectedFile(Fixture(name + ".expected.jsonl"));
        var (rows, result) = await Fixtures.ParseFileWithResultAsync(new NginxSource(), Fixture(name + ".log"));
        var once = await Fixtures.ParseFileAsync(new NginxSource(), Fixture(name + ".log"), chunkBytes: 1 << 20, parallelism: 1);

        Assert.Equal(lines, expected.Count);
        Assert.Equal(expected.Count, rows.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.True(expected[i] == rows[i], $"{name} row {i} differs.\nexpected: {expected[i]}\nactual:   {rows[i]}");
            // The columns the row comparison leaves out.
            Assert.Equal((expected[i].HttpMethod, expected[i].HttpVersion, expected[i].HttpResponseBodyBytes, expected[i].UserAgent, expected[i].UrlQuery),
                (rows[i].HttpMethod, rows[i].HttpVersion, rows[i].HttpResponseBodyBytes, rows[i].UserAgent, rows[i].UrlQuery));
        }

        Assert.Equal(rows, once);
        Assert.Equal(((long)lines, (long)rejects), (result.Rows, result.Rejects));

        var file = await File.ReadAllBytesAsync(Fixture(name + ".log"), TestContext.Current.CancellationToken);
        foreach (var row in rows)
        {
            Assert.Equal(file.AsSpan((int)row.FileOffset, row.RawBytes.Length).ToArray(), row.RawBytes.ToArray());
        }
    }

    [Fact]
    public async Task EveryHostileNameIsStoredAsLoggedInBothLayouts()
    {
        var combined = await Fixtures.ParseFileAsync(new NginxSource(), Fixture("combined.log"));
        var site = await Fixtures.ParseFileAsync(new NginxSource(), Fixture("site.log"));

        string[] names =
        [
            "Ana Pop", "Maria Elena Ionescu", "Jean Luc de la Tour Rouge", "Ana  Pop", "first last ", "CORP\\jane doe",
            "jane \\x22the boss\\x22 doe", "joe \\\"jj\\\" bloggs", "eve \"raw quote\" x", "ops [night shift] lead", "a]b [c d",
            "esc\\x1b[0m man", "bell\u0007 ringer\u0001", "Ștefan cel Mare", "x -",
        ];
        foreach (var rows in new[] { combined, site })
        {
            var spaced = rows.Where(r => !r.IsReject && r.UserName.Contains(' ', StringComparison.Ordinal)).Select(r => r.UserName).ToList();
            Assert.Equal(names, spaced.Take(names.Length).ToArray());
        }

        // The site's token stays where it was, and a dash there is still no value.
        Assert.All(site.Where(r => !r.IsReject && r.Raw.Split(' ')[1] != "-"), r => Assert.Equal(r.Raw.Split(' ')[1], r.Extras["nginx.pre1"]));
        var absent = site.Last(r => !r.IsReject && r.UserName == "Ana Pop");
        Assert.DoesNotContain("nginx.pre1", absent.Extras.Keys);
        Assert.DoesNotContain("ident", absent.Extras.Keys);
    }

    [Fact]
    public async Task TheLinesThatAreSomethingElseAreStillRefused()
    {
        var combined = await Fixtures.ParseFileWithResultAsync(new NginxSource(), Fixture("combined.log"));
        var site = await Fixtures.ParseFileWithResultAsync(new NginxSource(), Fixture("site.log"));

        // combined: the layout is known, so the reason names where the line stopped fitting it.
        Assert.Equal(new Dictionary<string, long> { ["bad timestamp"] = 2, ["layout mismatch"] = 1, ["unterminated quote"] = 1 }, combined.Result.RejectReasons);
        // A derived layout: a line with another count that no name explains fits no layout; the cut line has a
        // name with spaces and is read up to the field that is cut.
        Assert.Equal(new Dictionary<string, long> { ["no layout fits"] = 3, ["unterminated quote"] = 1 }, site.Result.RejectReasons);
        Assert.All(combined.Rows.Concat(site.Rows).Where(r => r.IsReject), r => Assert.Equal("reject", r.Extras["timestamp.source"]));

        // One word behind an identity is read as it always was.
        var withIdentity = combined.Rows.Single(r => r.Extras.ContainsKey("ident"));
        Assert.Equal(("frank", "jsmith"), (withIdentity.Extras["ident"], withIdentity.UserName));
    }

    [Fact]
    public async Task DetectionNamesTheSameLayoutsAsWithoutSuchLines()
    {
        var combined = await File.ReadAllBytesAsync(Fixture("combined.log"), TestContext.Current.CancellationToken);
        var site = await File.ReadAllBytesAsync(Fixture("site.log"), TestContext.Current.CancellationToken);

        var plain = NginxSource.Detect(combined, default, new SniffContext("a.log", combined.Length), null);
        Assert.Equal(("combined", true), (plain.Layout, plain.LayoutKnown));
        // 76 of the 80 lines are read, the spaced names among them; the other four have the shape of an access line.
        Assert.Equal((76 + (4 * 0.6f)) / 80, plain.Confidence, 0.001f);

        var derived = NginxSource.Detect(site, default, new SniffContext("a.log", site.Length), null);
        Assert.Equal(("combined+1", true), (derived.Layout, derived.LayoutKnown));
        Assert.InRange(derived.Confidence, 0.5f, 0.7f);
    }

    [Theory]
    [InlineData("198.51.100.1 - Ana Pop", "combined", "Ana Pop")]
    [InlineData("198.51.100.1 - Ana Pop", "common", "Ana Pop")]
    [InlineData("198.51.100.1 RO - Ana Pop", "combined+1", "Ana Pop")]
    [InlineData("198.51.100.1 RO edge-2 - Ana Maria Pop", "combined+2", "Ana Maria Pop")]
    [InlineData("198.51.100.1 - Ana [x] Pop", "combined", "Ana [x] Pop")]
    [InlineData("198.51.100.1 - Ana [01/Mar/2026:00:00:00 +0000 Pop", "combined", "Ana [01/Mar/2026:00:00:00 +0000 Pop")]
    [InlineData("198.51.100.1 - Ana [31/Feb/2026:00:00:00 +0000] Pop", "combined", "Ana [31/Feb/2026:00:00:00 +0000] Pop")]
    public void TheNameRunsToTheBracketThatHasATimeBehindIt(string head, string layoutName, string user)
    {
        var layout = Layout(layoutName);
        var line = Encoding.UTF8.GetBytes(head + (layoutName == "common" ? Core[..Core.IndexOf(" \"-\"", StringComparison.Ordinal)] : Core));
        var starts = new int[NginxLayout.MaxFields];
        var lengths = new int[NginxLayout.MaxFields];

        Assert.NotEqual(NginxSource.Status.Ok, NginxSource.TokeniseGeneric(line, layout, starts, lengths, out _));
        Assert.Equal(NginxSource.Status.Ok, NginxSource.Tokenise(line, layout, starts, lengths, out var typed));
        Assert.True(typed.SpacedUser);
        Assert.Equal(line.Length, typed.End);
        Assert.Equal(1772323200000, typed.UnixMilliseconds);

        var u = Array.FindIndex(layout.Fields, f => f.Kind == NginxVariableKind.User);
        Assert.Equal(user, Encoding.UTF8.GetString(line, starts[u], lengths[u]));
    }

    [Theory]
    [InlineData("198.51.100.1 - - bob", "combined")]              // combined+1 with its token absent
    [InlineData("198.51.100.1 -  bob", "combined")]               // an empty first word
    [InlineData("198.51.100.1 RO - bob", "combined")]             // a token before the identity
    [InlineData("198.51.100.1 frank Ana Pop", "combined")]        // the identity place holds a value
    [InlineData("198.51.100.1 RO XX - bob", "combined+1")]        // two added tokens
    [InlineData("198.51.100.1 RO - - bob", "combined+1")]
    [InlineData("198.51.100.1 - Ana Pop [", "combined")]          // no time behind any bracket
    public void ALineWhoseExtraTokensAreSomethingElseIsNotReadThatWay(string head, string layoutName)
    {
        var layout = Layout(layoutName);
        var text = head.EndsWith('[') ? head + "01/Mar/2026 00:00:00] \"GET / HTTP/1.1\" 200 5 \"-\" \"-\"" : head + Core;
        var line = Encoding.UTF8.GetBytes(text);
        var starts = new int[NginxLayout.MaxFields];
        var lengths = new int[NginxLayout.MaxFields];

        var strict = NginxSource.TokeniseGeneric(line, layout, starts, lengths, out _);
        Assert.NotEqual(NginxSource.Status.Ok, strict);
        // The reason is the strict read's: the second read did not apply.
        Assert.Equal(strict, NginxSource.Tokenise(line, layout, starts, lengths, out var typed));
        Assert.False(typed.SpacedUser);
    }

    [Fact]
    public void ANameWithSpacesThatIsFollowedByADamagedLineKeepsTheReasonOfTheDamage()
    {
        var starts = new int[NginxLayout.MaxFields];
        var lengths = new int[NginxLayout.MaxFields];
        var badStatus = "198.51.100.1 - Ana Pop [01/Mar/2026:00:00:00 +0000] \"GET / HTTP/1.1\" 2x0 5 \"-\" \"-\""u8;
        var cut = "198.51.100.1 - Ana Pop [01/Mar/2026:00:00:00 +0000] \"GET / HT"u8;

        Assert.Equal(NginxSource.Status.BadStatus, NginxSource.Tokenise(badStatus, NginxLayout.Combined, starts, lengths, out var first));
        Assert.Equal(NginxSource.Status.UnterminatedQuote, NginxSource.Tokenise(cut, NginxLayout.Combined, starts, lengths, out var second));
        Assert.True(first.SpacedUser && second.SpacedUser);
    }

    [Fact]
    public void AGivenFormatReadsSuchANameOnlyWhereTheUserStandsBeforeABracketedTime()
    {
        var starts = new int[NginxLayout.MaxFields];
        var lengths = new int[NginxLayout.MaxFields];

        // No identity field: the format says where the name starts, and only a first word that is a dash refuses it.
        var bracketed = NginxLayout.Compile("$remote_addr $host $remote_user [$time_iso8601] \"$request\" $status");
        var line = "198.51.100.1 www.example.com Ana Pop [2026-03-01T00:00:00+00:00] \"GET / HTTP/1.1\" 200"u8;
        Assert.Equal(NginxSource.Status.Ok, NginxSource.Tokenise(line, bracketed, starts, lengths, out _));
        Assert.Equal("Ana Pop", Encoding.UTF8.GetString(line.Slice(starts[2], lengths[2])));

        var ingress = "198.51.100.1 - Ana Pop [01/Mar/2026:00:00:00 +0000] \"GET / HTTP/1.1\" 200 5 \"-\" \"curl\" 10 0.001 [up] [] 10.0.0.1:80 5 0.001 200 abc"u8;
        Assert.Equal(NginxSource.Status.Ok, NginxSource.Tokenise(ingress, NginxLayout.IngressNginx, starts, lengths, out _));
        Assert.Equal("Ana Pop", Encoding.UTF8.GetString(ingress.Slice(starts[1], lengths[1])));

        // A user that ends at a space, or stands in quotes, has nothing that could delimit a longer name.
        foreach (var format in new[] { "$remote_addr $remote_user $status [$time_local]", "$remote_addr \"$remote_user\" [$time_local]", "$remote_addr $remote_user \"$request\"" })
        {
            Assert.True(NginxLayout.Compile(format).SpacedUserIndex < 0, format);
        }

        Assert.All(NginxLayout.BuiltIns, l => Assert.True(l.SpacedUserIndex > 0, l.Name));
        Assert.Equal(3, NginxLayout.CombinedPlus(1).SpacedUserIndex);
    }

    [Fact]
    public void TheUnrolledScanRefusesSuchALineAndTheWalkBehindItReadsIt()
    {
        var line = Encoding.UTF8.GetBytes("198.51.100.1 - Ana Pop" + Core);
        var starts = new int[NginxLayout.MaxFields];
        var lengths = new int[NginxLayout.MaxFields];

        Assert.False(NginxSource.TryScanCombined(line, starts, lengths, out _));
        Assert.Equal(NginxSource.Status.Ok, NginxSource.Tokenise(line, NginxLayout.Combined, starts, lengths, out _));

        // Every field but the user stands where the same line with a one-word name has it, moved by the difference.
        var plain = Encoding.UTF8.GetBytes("198.51.100.1 - AnaXPop" + Core);
        var plainStarts = new int[NginxLayout.MaxFields];
        var plainLengths = new int[NginxLayout.MaxFields];
        Assert.True(NginxSource.TryScanCombined(plain, plainStarts, plainLengths, out _));
        Assert.Equal(plainStarts.AsSpan(0, 9).ToArray(), starts.AsSpan(0, 9).ToArray());
        Assert.Equal(plainLengths.AsSpan(0, 9).ToArray(), lengths.AsSpan(0, 9).ToArray());
    }

    [Fact]
    public async Task ANameThatHoldsAWholeTimeAndRequestEndsThere()
    {
        // Only a writer that escapes no quote (escape=none) can put this in a name. The line was read this way
        // before names with spaces were: the first bracket with a time behind it is the line's time.
        var forged = "198.51.100.1 - mallory [01/Jan/2020:00:00:00 +0000] \"GET /forged HTTP/1.1\" 200 1 \"-\" \"-\" x" + Core + "\n";
        var path = Path.Combine(Path.GetTempPath(), "urlog-spaced-user-" + Guid.NewGuid().ToString("n") + ".log");
        await File.WriteAllTextAsync(path, forged, TestContext.Current.CancellationToken);
        try
        {
            var row = Assert.Single(await Fixtures.ParseFileAsync(new NginxSource(), path, chunkBytes: 1 << 20, parallelism: 1));
            Assert.Equal(("mallory", "/forged", "2020-01-01T00:00:00.000Z"), (row.UserName, row.UrlPath, row.Ts));
            Assert.StartsWith("x [01/Mar/2026", row.Extras["trailing"], StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static NginxLayout Layout(string name) =>
        name.StartsWith("combined+", StringComparison.Ordinal) ? NginxLayout.CombinedPlus(name[^1] - '0') : NginxLayout.BuiltIn(name)!;
}
