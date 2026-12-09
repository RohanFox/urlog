using System.Globalization;
using System.Text;

namespace Urlog.Sources.Tests.Detection;

/// <summary>
/// <c>fixtures/detection/iis/</c>: W3C extended logs in the shapes IIS writes, and beside them the files that carry
/// a <c>#Fields:</c> line and are not for the IIS source: times in the server's own zone, values separated by
/// commas, a file cut at the top with no header left. Its own clock and random stream, so every older fixture
/// keeps its bytes.
/// </summary>
internal static class IisSamples
{
    private const string Software = "#Software: Microsoft Internet Information Services 10.0";
    private const string Fields15 = "#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) sc-status sc-substatus sc-win32-status time-taken";
    private const string Fields17 = "#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) sc-status sc-substatus sc-win32-status sc-bytes cs-bytes time-taken";
    private const string FieldsCustom = "#Fields: date time cs-method cs-uri-stem cs-uri-query c-ip cs-version cs-host s-computername s-sitename sc-status cs(Cookie) X-Forwarded-For x-edge-location";
    private const string FieldsNoDate = "#Fields: time c-ip cs-method cs-uri-stem sc-status time-taken";
    private const string FieldsHttpErr = "#Fields: date time c-ip c-port s-ip s-port cs-version cs-method cs-uri sc-status s-siteid s-reason s-queuename";

    private static readonly string[] Paths = ["/", "/default.htm", "/login.aspx", "/api/v1/items", "/images/logo.png", "/owa/auth/logon.aspx", "/aspnet_client/x.aspx", "/favicon.ico", "/reports/q1.pdf"];
    private static readonly string[] Queries = ["-", "-", "-", "id=7", "ReturnUrl=%2Fadmin", "q=caf%C3%A9&page=2"];
    private static readonly string[] Users = ["-", "-", "-", "EXAMPLE\\alice", "EXAMPLE\\bob", "carol@example.com"];
    private static readonly string[] Agents =
    [
        "Mozilla/5.0+(Windows+NT+10.0;+Win64;+x64)+AppleWebKit/537.36+(KHTML,+like+Gecko)+Chrome/131.0.0.0+Safari/537.36", "curl/8.11.0", "-",
        "Mozilla/5.0+(compatible;+examplebot/1.0)", "python-requests/2.32.3",
    ];

    private static readonly string[] Referrers = ["-", "-", "https://www.example.com/", "https://www.example.com/default.htm"];
    private static readonly int[] Statuses = [200, 200, 200, 302, 304, 401, 404, 500];

    public static List<FixtureWriter.Sample> Build()
    {
        var w = new Lines(new FixtureWriter.Rng(20261206));
        static FixtureWriter.Sample I(string file, byte[] bytes, string band = "confident", string encoding = "utf8", string containers = "-") =>
            new(file, bytes, "log", "iis", band, "-", encoding, containers, "-", "-");
        static FixtureWriter.Sample G(string file, byte[] bytes, string containers = "-") =>
            new(file, bytes, "log", "generic", "fallback", "-", "utf8", containers, "-", "-");

        var big = Crlf(w.File(Fields15, 520));
        var cutWithHeader = Crlf([.. w.File(Fields15, 520)[4..], .. w.File(Fields15, 8)]);
        var cutWithout = Crlf(w.File(Fields15, 520)[4..]);
        if (big.Length <= 70_000 || cutWithout.Length <= 70_000)
        {
            throw new InvalidOperationException("the large IIS samples must exceed the 64 KB head");
        }

        return
        [
            I("u_ex260301.log", Crlf(w.File(Fields15, 20))),
            I("u_ex260302.log", Crlf(w.File(Fields17, 20))),
            I("u_ex260303-lf.log", FixtureWriter.Writer.Text(w.File(Fields15, 20))),
            I("u_ex260304-bom.log", [0xEF, 0xBB, 0xBF, .. Crlf(w.File(Fields15, 20))]),
            I("u_ex260305-header-only.log", Crlf(w.File(Fields17, 0))),
            I("u_ex260306-one-request.log", Crlf(w.File(Fields15, 1))),
            I("u_ex260307-no-final-newline.log", Crlf(w.File(Fields15, 20))[..^2]),
            I("u_ex260308-restarted.log", Crlf([.. w.File(Fields15, 8), .. w.File(Fields15, 8), .. w.File(Fields15, 8)])),
            I("u_ex260309-fields-changed.log", Crlf([.. w.File(Fields15, 10), .. w.File(Fields17, 10)])),
            I("u_ex260310-custom-fields.log", Crlf(w.File(FieldsCustom, 20))),
            I("u_ex260311-no-date-field.log", Crlf(w.File(FieldsNoDate, 20))),
            I("u_ex260312-ipv6.log", Crlf(w.File(Fields15, 20, ipv6: true))),
            I("u_ex260313-larger-than-head.log", big),
            I("u_ex260314.log.gz", FixtureContainers.Gzip(Crlf(w.File(Fields17, 20))), containers: "gzip"),
            I("u_ex260315.log.bz2", FixtureContainers.Bzip2(Crlf(w.File(Fields17, 20))), containers: "bzip2"),
            I("u_ex260316.log.xz", FixtureContainers.Xz(Crlf(w.File(Fields17, 20))), containers: "xz"),
            I("u_ex260317-utf16le.log", [0xFF, 0xFE, .. FixtureWriter.Writer.Text(w.File(Fields15, 20), "\r\n", encoding: Encoding.Unicode)], encoding: "utf16_little_endian"),
            I("u_ex260318-utf16le-no-bom.log", FixtureWriter.Writer.Text(w.File(Fields15, 20), "\r\n", encoding: Encoding.Unicode), encoding: "utf16_little_endian"),
            I("u_ex260319", Crlf(w.File(Fields15, 20))),
            I("u_ex260320-two-rejected-lines.log", Crlf([.. w.File(Fields15, 20), "2026-03-20 10:00:00 cut short", "not a request line at all"])),
            I("httperr1.log", Crlf(w.HttpErr(20))),
            I("u_ex260321-cut-at-the-top-header-near-the-end.log", cutWithHeader, band: "probable"),
            G("u_ex260322-cut-at-the-top-no-header.log", cutWithout),
            G("u_ex260323-cut-at-the-top.log.gz", FixtureContainers.Gzip(cutWithHeader), containers: "gzip"),
            G("pfirewall.log", Crlf(w.Firewall(24))),
            G("exchange-message-tracking.log", Crlf(w.Exchange(24))),
        ];
    }

    private static byte[] Crlf(IEnumerable<string> lines) => FixtureWriter.Writer.Text(lines, "\r\n");

    private sealed class Lines(FixtureWriter.Rng r)
    {
        private DateTime _clock = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);

        /// <summary>The four directive lines IIS writes at a service start, then <paramref name="count"/> requests.</summary>
        public List<string> File(string fields, int count, bool ipv6 = false)
        {
            var lines = new List<string> { Software, "#Version: 1.0", "#Date: " + Stamp(Tick()), fields };
            for (var i = 0; i < count; i++)
            {
                lines.Add(Request(fields, ipv6));
            }

            return lines;
        }

        public List<string> HttpErr(int count)
        {
            var lines = new List<string> { "#Software: Microsoft HTTP API 2.0", "#Version: 1.0", "#Date: " + Stamp(Tick()), FieldsHttpErr };
            for (var i = 0; i < count; i++)
            {
                lines.Add($"{Stamp(Tick())} {Client(false)} {r.Int(1024, 65535)} 192.0.2.10 443 HTTP/1.1 GET {r.Pick(Paths)} {r.Pick(["400", "-", "503"])} {r.Pick(["1", "-"])} {r.Pick(["BadRequest", "Timer_ConnectionIdle", "QueueFull"])} {r.Pick(["DefaultAppPool", "-"])}");
            }

            return lines;
        }

        /// <summary>The header of the Windows Firewall log: W3C directives, times in the server's own zone.</summary>
        public List<string> Firewall(int count)
        {
            var lines = new List<string>
            {
                "#Version: 1.5", "#Software: Microsoft Windows Firewall", "#Time Format: Local",
                "#Fields: date time action protocol src-ip dst-ip src-port dst-port size tcpflags tcpsyn tcpack tcpwin icmptype icmpcode info path pid",
                string.Empty,
            };
            for (var i = 0; i < count; i++)
            {
                lines.Add($"{Stamp(Tick())} {r.Pick(["ALLOW", "DROP"])} {r.Pick(["TCP", "UDP"])} {Client(false)} 192.0.2.10 {r.Int(1024, 65535)} {r.Pick([80, 443, 3389, 445])} {r.Int(40, 1500)} S {r.Int(1, 999999)} 0 {r.Int(1024, 65535)} - - - {r.Pick(["RECEIVE", "SEND"])} {r.Int(4, 9000)}");
            }

            return lines;
        }

        /// <summary>A message tracking log in the Exchange shape: W3C directives, values separated by commas.</summary>
        public List<string> Exchange(int count)
        {
            var lines = new List<string>
            {
                "#Software: Microsoft Exchange Server", "#Version: 15.02.1544.004", "#Log-type: Message Tracking Log", "#Date: " + Iso(Tick()),
                "#Fields: date-time,client-ip,client-hostname,server-ip,server-hostname,event-id,message-id,recipient-address,total-bytes,sender-address",
            };
            for (var i = 0; i < count; i++)
            {
                lines.Add($"{Iso(Tick())},{Client(false)},mail-{r.Int(1, 4)}.example.com,192.0.2.25,MAIL-01,{r.Pick(["RECEIVE", "SEND", "DELIVER"])},<{r.Next():x16}@example.com>,{r.Pick(["alice", "bob", "carol"])}@example.com,{r.Int(900, 90000)},{r.Pick(["dave", "erin"])}@example.net");
            }

            return lines;
        }

        private string Request(string fields, bool ipv6)
        {
            var t = Tick();
            var date = t.ToString("yyyy'-'MM'-'dd", CultureInfo.InvariantCulture);
            var time = t.ToString("HH':'mm':'ss", CultureInfo.InvariantCulture);
            var method = r.Pick(["GET", "GET", "GET", "POST", "HEAD"]);
            var status = r.Pick(Statuses);
            return fields switch
            {
                Fields15 => $"{date} {time} 192.0.2.10 {method} {r.Pick(Paths)} {r.Pick(Queries)} {r.Pick([80, 443])} {r.Pick(Users)} {Client(ipv6)} {r.Pick(Agents)} {r.Pick(Referrers)} {status} 0 {r.Pick([0, 0, 2, 64])} {r.Int(0, 4000)}",
                Fields17 => $"{date} {time} 192.0.2.10 {method} {r.Pick(Paths)} {r.Pick(Queries)} {r.Pick([80, 443])} {r.Pick(Users)} {Client(ipv6)} {r.Pick(Agents)} {r.Pick(Referrers)} {status} 0 {r.Pick([0, 0, 2, 64])} {r.Int(200, 90000)} {r.Int(200, 2000)} {r.Int(0, 4000)}",
                FieldsCustom => $"{date} {time} {method} {r.Pick(Paths)} {r.Pick(Queries)} {Client(ipv6)} HTTP/1.1 www.example.com WEB-0{r.Int(1, 3)} W3SVC{r.Int(1, 3)} {status} {r.Pick(["-", "session=abc123;+theme=dark"])} {r.Pick(["-", "203.0.113.9,+10.0.0.1"])} {r.Pick(["ams", "fra"])}",
                _ => $"{time} {Client(ipv6)} {method} {r.Pick(Paths)} {status} {r.Int(0, 4000)}",
            };
        }

        private string Client(bool ipv6) => ipv6
            ? "2001:db8::" + r.Int(1, 4000).ToString("x", CultureInfo.InvariantCulture)
            : r.Pick(["198.51.100.", "203.0.113."]) + r.Int(1, 250).ToString(CultureInfo.InvariantCulture);

        private DateTime Tick() => _clock = _clock.AddSeconds(r.Int(0, 40));

        private static string Stamp(DateTime t) => t.ToString("yyyy'-'MM'-'dd HH':'mm':'ss", CultureInfo.InvariantCulture);

        private static string Iso(DateTime t) => t.ToString("yyyy'-'MM'-'dd'T'HH':'mm':'ss'.000Z'", CultureInfo.InvariantCulture);
    }
}
