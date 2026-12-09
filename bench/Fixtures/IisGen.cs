namespace Urlog.Bench.Fixtures;

/// <summary>
/// IIS W3C extended log, the 17 fields of a default site with the two byte counts, about 230 B per line, CRLF,
/// fixed seed. The four directive lines of a header open the file and come again every 250,000 requests, as a
/// service start writes them. 5 % of lines carry an oddity: an IPv6 client, a 1 to 2 KB query, or a signed-in user
/// with a referrer.
/// </summary>
public sealed class IisGen : LineGenerator
{
    private const double OddityRate = 0.05;
    private const int RequestsPerHeader = 250_000;

    private static readonly byte[][] Methods = Pools.Render(["GET", "POST", "HEAD", "PUT", "OPTIONS"]);
    private static readonly int[] MethodWeights = [860, 100, 30, 5, 5];
    private static readonly byte[][] Statuses = Pools.Render(["200", "304", "302", "404", "401", "403", "500", "503"]);
    private static readonly int[] StatusWeights = [760, 80, 40, 70, 20, 10, 15, 5];
    private static readonly byte[][] Win32 = Pools.Render(["0", "0", "0", "2", "64", "5", "1236", "995"]);
    private static readonly byte[][] Ports = Pools.Render(["443", "443", "443", "80"]);
    private static readonly byte[][] Users = Pools.Render(Pools.Users.Select(u => "EXAMPLE\\" + u));
    private static readonly byte[][] UserAgents = Pools.Render(Pools.UserAgents.Select(a => a.Replace(' ', '+')));
    private static readonly byte[][] Referers = Pools.Render(Pools.Referers.Where(r => r != "-"));
    private static readonly byte[] LongQueryToken = "item=deadbeefcafebabe0123456789abcdef&"u8.ToArray();
    private static readonly byte[] Fields = "#Fields: date time s-ip cs-method cs-uri-stem cs-uri-query s-port cs-username c-ip cs(User-Agent) cs(Referer) sc-status sc-substatus sc-win32-status sc-bytes cs-bytes time-taken\r\n"u8.ToArray();

    private readonly Xoshiro256 _rng;
    private readonly byte[][] _ipv4;
    private readonly byte[][] _ipv6;
    private readonly byte[][] _paths;
    private DateTime _ts = new(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc);
    private int _headerLine;
    private long _requests;

    public IisGen(ulong seed)
    {
        Seed = seed;
        _rng = new Xoshiro256(seed);
        _ipv4 = Pools.Ipv4Pool(_rng, 20_000);
        _ipv6 = Pools.Ipv6Pool(_rng, 2_000);
        _paths = Pools.PathPool(_rng, 5_000);
    }

    public override string Name => "iis-w3c";

    public override int Version => 1;

    public override ulong Seed { get; }

    /// <summary>Directive lines written so far.</summary>
    public long DirectiveLines { get; private set; }

    public override IReadOnlyDictionary<string, long> Counts => new Dictionary<string, long>(StringComparer.Ordinal)
    {
        ["directive"] = DirectiveLines,
        ["request"] = _requests,
    };

    public override void WriteLine(ByteSink sink)
    {
        if (_headerLine < 4)
        {
            WriteDirective(sink, _headerLine++);
            DirectiveLines++;
            Lines++;
            return;
        }

        var oddity = _rng.Chance(OddityRate) ? _rng.Next(3) : -1;
        if (oddity >= 0)
        {
            OddityLines++;
        }

        if (!_rng.Chance(0.6))
        {
            _ts = _ts.AddSeconds(1 + _rng.Next(3));
        }

        WriteStamp(sink);
        sink.Write(" 192.0.2.10 "u8);
        sink.Write(Methods[_rng.NextWeighted(MethodWeights)]);
        sink.WriteByte((byte)' ');
        sink.Write(_paths[_rng.NextSkewed(_paths.Length)]);
        sink.WriteByte((byte)' ');
        if (oddity == 1)
        {
            sink.WriteRepeated(LongQueryToken, _rng.Next(1024, 2049));
        }
        else if (_rng.Chance(0.2))
        {
            sink.Write("id="u8);
            sink.WriteUInt((ulong)_rng.Next(1, 100000));
        }
        else
        {
            sink.WriteByte((byte)'-');
        }

        sink.WriteByte((byte)' ');
        sink.Write(Ports[_rng.Next(Ports.Length)]);
        sink.WriteByte((byte)' ');
        if (oddity == 2 || _rng.Chance(0.03))
        {
            sink.Write(Users[_rng.Next(Users.Length)]);
        }
        else
        {
            sink.WriteByte((byte)'-');
        }

        sink.WriteByte((byte)' ');
        sink.Write(oddity == 0 ? _ipv6[_rng.Next(_ipv6.Length)] : _ipv4[_rng.NextSkewed(_ipv4.Length)]);
        sink.WriteByte((byte)' ');
        sink.Write(UserAgents[_rng.NextSkewed(UserAgents.Length)]);
        sink.WriteByte((byte)' ');
        if (oddity == 2 || _rng.Chance(0.3))
        {
            sink.Write(Referers[_rng.Next(Referers.Length)]);
        }
        else
        {
            sink.WriteByte((byte)'-');
        }

        sink.WriteByte((byte)' ');
        var status = _rng.NextWeighted(StatusWeights);
        sink.Write(Statuses[status]);
        sink.Write(" 0 "u8);
        sink.Write(status == 0 ? "0"u8 : Win32[_rng.Next(Win32.Length)]);
        sink.WriteByte((byte)' ');
        sink.WriteUInt((ulong)Math.Exp(_rng.NextDouble() * 12.0));
        sink.WriteByte((byte)' ');
        sink.WriteUInt((ulong)_rng.Next(180, 2400));
        sink.WriteByte((byte)' ');
        sink.WriteUInt((ulong)Math.Exp(_rng.NextDouble() * 8.0));
        sink.Write("\r\n"u8);
        Lines++;
        if (++_requests % RequestsPerHeader == 0)
        {
            _headerLine = 0; // a service start: the header again
        }
    }

    private void WriteDirective(ByteSink sink, int line)
    {
        switch (line)
        {
            case 0:
                sink.Write("#Software: Microsoft Internet Information Services 10.0\r\n"u8);
                break;
            case 1:
                sink.Write("#Version: 1.0\r\n"u8);
                break;
            case 2:
                sink.Write("#Date: "u8);
                WriteStamp(sink);
                sink.Write("\r\n"u8);
                break;
            default:
                sink.Write(Fields);
                break;
        }
    }

    private void WriteStamp(ByteSink sink)
    {
        sink.WritePadded(_ts.Year, 4);
        sink.WriteByte((byte)'-');
        sink.WritePadded(_ts.Month, 2);
        sink.WriteByte((byte)'-');
        sink.WritePadded(_ts.Day, 2);
        sink.WriteByte((byte)' ');
        sink.WritePadded(_ts.Hour, 2);
        sink.WriteByte((byte)':');
        sink.WritePadded(_ts.Minute, 2);
        sink.WriteByte((byte)':');
        sink.WritePadded(_ts.Second, 2);
    }
}
