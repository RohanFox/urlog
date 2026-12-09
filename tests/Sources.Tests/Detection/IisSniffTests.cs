using System.Text;
using Urlog.Core.Sources;
using Urlog.Sources.Iis;
using Urlog.Sources.Nginx;
using Urlog.Sources.Syslog;

namespace Urlog.Sources.Tests.Detection;

/// <summary>
/// Sniff confidence of <see cref="IisSource"/>: at least 0.9 on its own sample, below 0.5 on every other source's,
/// and nothing for the files that carry a <c>#Fields:</c> line and are not written the way IIS writes.
/// </summary>
public sealed class IisSniffTests
{
    private const string Header =
        "#Software: Microsoft Internet Information Services 10.0\r\n#Version: 1.0\r\n#Date: 2026-03-01 00:00:00\r\n" +
        "#Fields: date time s-ip cs-method cs-uri-stem sc-status\r\n";

    private const string Line = "2026-03-01 00:00:01 192.0.2.10 GET /default.htm 200\r\n";

    private static readonly IisSource Source = new();

    [Fact]
    public void OwnSampleScoresAtLeastPoint9AndIsNotAPerfectMatch()
    {
        // Two lines of the sample have another number of fields than their header names.
        var confidence = Sniff(Fixtures.Bytes("iis", "sample.log"), "sample.log");
        Assert.InRange(confidence, 0.9f, 0.97f);
    }

    [Fact]
    public void BomDoesNotChangeTheScore()
    {
        var sample = Fixtures.Bytes("iis", "sample.log");
        Assert.Equal(Sniff(sample.AsSpan(3).ToArray(), "sample.log"), Sniff(sample, "sample.log"));
    }

    [Fact]
    public void AHeaderAndNothingElseIsAnIisLog()
    {
        Assert.Equal(1f, Sniff(Header, "u_ex260301.log"));
        Assert.Equal(1f, Sniff(Header + Line + Line, "u_ex260301.log"));
    }

    [Fact]
    public void EveryOtherSourceSampleScoresBelowPoint5AndTheOthersBelowPoint5OnOurs()
    {
        var fixtures = Path.Combine(Fixtures.Root, "fixtures");
        var checkedSamples = 0;
        foreach (var dir in Directory.GetDirectories(fixtures))
        {
            var sample = Path.Combine(dir, "sample.log");
            if (Path.GetFileName(dir) == "iis" || !File.Exists(sample))
            {
                continue;
            }

            var confidence = Sniff(File.ReadAllBytes(sample), "sample.log");
            Assert.True(confidence < 0.5f, $"{sample}: {confidence}");
            checkedSamples++;
        }

        Assert.True(checkedSamples >= 3, "nginx, syslog and generic at least");
        var own = Fixtures.Bytes("iis", "sample.log");
        Assert.InRange(Sniff(new NginxSource(), own, "sample.log"), 0f, 0.5f);
        Assert.InRange(Sniff(new SyslogSource(), own, "sample.log"), 0f, 0.5f);
    }

    [Theory]
    [InlineData("", "empty")]
    [InlineData("\n\n\n", "blank")]
    [InlineData("# a comment\n# another\nkey = value\n", "comments")]
    [InlineData("2026-03-01 00:00:01 192.0.2.10 GET /default.htm 200\n2026-03-01 00:00:02 192.0.2.10 GET /a 200\n", "no header")]
    [InlineData("#separator \\x09\n#fields\tts\tuid\tid.orig_h\n1772323200.000000\tCabc\t198.51.100.7\n", "tab separated, no colon")]
    public void TextWithoutAFieldsHeaderScoresZero(string text, string name)
    {
        Assert.Equal(0f, Sniff(text, name + ".log"));
    }

    [Fact]
    public void AHeaderThatSaysLocalTimeScoresZero()
    {
        const string firewall =
            "#Version: 1.5\r\n#Software: Microsoft Windows Firewall\r\n#Time Format: Local\r\n#Fields: date time action protocol src-ip\r\n\r\n" +
            "2026-03-01 12:00:00 DROP TCP 198.51.100.7\r\n2026-03-01 12:00:01 ALLOW UDP 198.51.100.8\r\n";
        Assert.Equal(0f, Sniff(firewall, "pfirewall.log"));
        Assert.Equal(1f, Sniff(firewall.Replace("#Time Format: Local\r\n", string.Empty, StringComparison.Ordinal), "pfirewall.log"));
    }

    [Fact]
    public void AHeaderWithCommaSeparatedNamesScoresZero()
    {
        const string tracking =
            "#Software: Microsoft Exchange Server\r\n#Version: 15.02.1544.004\r\n#Log-type: Message Tracking Log\r\n#Date: 2026-03-01T00:00:00.000Z\r\n" +
            "#Fields: date-time,client-ip,client-hostname,event-id\r\n2026-03-01T00:00:01.000Z,198.51.100.7,mail-1.example.com,RECEIVE\r\n";
        Assert.Equal(0f, Sniff(tracking, "MSGTRK.LOG"));
    }

    [Fact]
    public void DataLinesWithAnotherSeparatorThanTheHeaderPullTheScoreDown()
    {
        var text = new StringBuilder(Header);
        for (var i = 0; i < 20; i++)
        {
            text.Append("2026-03-01,00:00:01,192.0.2.10,GET,/default.htm,200\r\n");
        }

        Assert.InRange(Sniff(text.ToString(), "odd.log"), 0f, 0.2f); // the four directive lines of 24
    }

    [Fact]
    public void AFileCutAtTheTopIsProbableOnlyWithAHeaderNearItsEnd()
    {
        var body = new StringBuilder();
        while (body.Length < 100_000)
        {
            body.Append(Line);
        }

        Assert.Equal(0f, Sniff(body.ToString(), "u_ex.log"));
        Assert.InRange(Sniff(body + Header + Line + Line, "u_ex.log"), 0.5f, 0.79f);

        // The lines of the start must have the number of fields the header near the end names.
        var other = "#Fields: date time s-ip\r\n2026-03-01 00:00:01 192.0.2.10\r\n";
        Assert.Equal(0f, Sniff(body + other, "u_ex.log"));
        Assert.Equal(0f, Sniff(body + "#Time Format: Local\r\n" + Header + Line, "u_ex.log"));
    }

    [Fact]
    public void TheTailOfALargeFileCountsWhenItIsNotTheFormat()
    {
        var text = new StringBuilder(Header);
        while (text.Length < 100_000)
        {
            text.Append(Line);
        }

        Assert.Equal(1f, Sniff(text.ToString(), "u_ex.log"));
        for (var i = 0; i < 60; i++)
        {
            text.Append("203.0.113.7 - - [01/Mar/2026:00:00:00 +0000] \"GET / HTTP/1.1\" 200 612 \"-\" \"curl/8.11.0\"\n");
        }

        Assert.InRange(Sniff(text.ToString(), "u_ex.log"), 0.75f, 0.85f);
    }

    private static float Sniff(string text, string name) => Sniff(Source, Encoding.UTF8.GetBytes(text), name);

    private static float Sniff(byte[] file, string name) => Sniff(Source, file, name);

    private static float Sniff(ILogSource source, byte[] file, string name)
    {
        var head = file.AsSpan(0, Math.Min(file.Length, 64 << 10));
        var tail = file.AsSpan(Math.Max(0, file.Length - (4 << 10)));
        return source.Sniff(head, tail, new SniffContext(name, file.Length));
    }
}
