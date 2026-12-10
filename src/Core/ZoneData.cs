using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using NodaTime;
using NodaTime.TimeZones;

namespace Urlog.Core;

/// <summary>
/// The zone data the project reads: one release of the IANA time zone database, compiled into the file
/// <c>src/Core/Zones/tzdb.nzd</c> and carried inside the assembly. Every zone id, older name and Windows zone name
/// the project knows comes from this file and from nowhere else, so the set does not move when a package is
/// upgraded or a system's own zone data changes: it moves when the file is replaced, which is a reviewed change
/// (docs/adr/0006-pinned-zone-data.md). The file is read once.
/// <para>
/// The file is the one the NodaTime 3.2.3 package carries (its resource <c>NodaTime.TimeZones.Tzdb.nzd</c>),
/// copied byte for byte; a test holds its size and SHA-256. Its contents and their licences are named in
/// <c>THIRD-PARTY-NOTICES.txt</c>.
/// </para>
/// </summary>
public static class ZoneData
{
    /// <summary>The release of the time zone database in the file. A test fails when the file says another.</summary>
    public const string Version = "2025c";

    internal const string ResourceName = "zones/tzdb.nzd";

    // The rules of a zone are written out over these years; a log is not older than the first, and from the last
    // on a zone is taken at its standard offset.
    private static readonly Instant RulesFrom = Instant.FromUtc(1970, 1, 1, 0, 0);
    private static readonly Instant RulesTo = Instant.FromUtc(2100, 1, 1, 0, 0);

    private static readonly Lazy<TzdbDateTimeZoneSource> Loaded = new(Load);
    private static readonly Lazy<FrozenSet<string>> Known = new(() => Loaded.Value.GetIds().ToFrozenSet(StringComparer.Ordinal));

    /// <summary>
    /// Zone ids of the file that the event store's own zone data lacks: such an id could be stored and parsed
    /// with, and then not be used to cut a search into days. A new zone under one of them is refused. A test asks
    /// the pinned server for its zones and fails when the difference is anything but this list.
    /// </summary>
    public static FrozenSet<string> MissingInStore { get; } = FrozenSet<string>.Empty;

    /// <summary>Every zone id of the file, older names included.</summary>
    public static IReadOnlyCollection<string> Ids => Known.Value;

    internal static TzdbDateTimeZoneSource Source => Loaded.Value;

    /// <summary>True for a zone id of the file, by its present or an older name. Ids are compared as written.</summary>
    public static bool Knows(string id) => Known.Value.Contains(id);

    /// <summary>The name a zone has in this release (<c>Europe/Kiev</c> is <c>Europe/Kyiv</c>); the id itself when it is that name or no id at all.</summary>
    public static string CurrentName(string id) => Loaded.Value.CanonicalIdMap.TryGetValue(id, out var name) ? name : id;

    /// <summary>The zone id the file names first for a Windows zone name (<c>W. Europe Standard Time</c>); null for a text that is none.</summary>
    public static string? IdForWindowsName(string name) => Loaded.Value.WindowsMapping.PrimaryMapping.TryGetValue(name, out var id) ? id : null;

    /// <summary>The Windows zone name the file gives for a zone id; null where it gives none.</summary>
    public static string? WindowsNameFor(string id) => Loaded.Value.TzdbToWindowsIds.TryGetValue(id, out var name) ? name : null;

    /// <summary>The bytes of the file as the assembly carries them.</summary>
    public static byte[] ReadFile()
    {
        using var stream = Open();
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    /// <summary>
    /// The rules of a zone in one fixed form, which does not depend on how they are held in memory: the offset
    /// from UTC in force at the start of 1970, then for every change of that offset before 2100 the instant of
    /// the change and the offset after it, then the standard offset the zone has at the start of 2100. Offsets are
    /// seconds as four bytes, instants are seconds since 1970 as eight, most significant byte first. Where two
    /// releases of the data give the same bytes for a zone, they convert every time between those years alike.
    /// The reverse does not hold: the bytes also differ when only the closing standard offset does.
    /// </summary>
    /// <exception cref="ArgumentException">The file has no zone of that id.</exception>
    public static byte[] Rules(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        if (!Knows(id))
        {
            throw new ArgumentException($"no zone '{id}' in zone data {Version}", nameof(id));
        }

        var zone = Loaded.Value.ForId(id);
        var bytes = new List<byte>(256);
        Span<byte> number = stackalloc byte[8];
        var offset = int.MinValue;
        foreach (var interval in zone.GetZoneIntervals(RulesFrom, RulesTo))
        {
            var seconds = interval.WallOffset.Seconds;
            if (offset == int.MinValue)
            {
                BinaryPrimitives.WriteInt32BigEndian(number, seconds);
                bytes.AddRange(number[..4]);
            }
            else if (seconds != offset)
            {
                BinaryPrimitives.WriteInt64BigEndian(number, interval.Start.ToUnixTimeSeconds());
                bytes.AddRange(number);
                BinaryPrimitives.WriteInt32BigEndian(number, seconds);
                bytes.AddRange(number[..4]);
            }

            offset = seconds;
        }

        BinaryPrimitives.WriteInt32BigEndian(number, zone.GetZoneInterval(RulesTo).StandardOffset.Seconds);
        bytes.AddRange(number[..4]);
        return [.. bytes];
    }

    /// <summary>The first sixteen hex digits of the SHA-256 of <see cref="Rules"/>: what tells one set of rules of a zone from another.</summary>
    public static string RulesHash(string id) => Convert.ToHexStringLower(SHA256.HashData(Rules(id)))[..16];

    /// <summary>
    /// One SHA-256 over every zone of the file in the order of its ids: for each the id and its
    /// <see cref="Rules"/>, each with its length before it. It moves when the file changes a rule and also when
    /// the code that reads the file reads it differently, which the hash of the file alone would not show.
    /// </summary>
    public static string AllRulesHash()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var id in Known.Value.Order(StringComparer.Ordinal))
        {
            var name = Encoding.UTF8.GetBytes(id);
            var rules = Rules(id);
            BinaryPrimitives.WriteInt32BigEndian(length, name.Length);
            hash.AppendData(length);
            hash.AppendData(name);
            BinaryPrimitives.WriteInt32BigEndian(length, rules.Length);
            hash.AppendData(length);
            hash.AppendData(rules);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static TzdbDateTimeZoneSource Load()
    {
        using var stream = Open();
        var source = TzdbDateTimeZoneSource.FromStream(stream);
        return source.TzdbVersion == Version
            ? source
            : throw new InvalidDataException($"the zone data file holds release {source.TzdbVersion}, the code expects {Version}");
    }

    private static Stream Open() =>
        typeof(ZoneData).Assembly.GetManifestResourceStream(ResourceName) ?? throw new InvalidDataException($"the assembly carries no {ResourceName}");
}
