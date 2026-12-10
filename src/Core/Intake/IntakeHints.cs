using System.Globalization;

namespace Urlog.Core.Intake;

/// <summary>The year a file's first record is taken to be in, and whether anything but the arrival date supports it.</summary>
public readonly record struct YearHint(int Year, bool Assumed);

/// <summary>What a zone text is when it is read as a fixed offset (<see cref="IntakeHints.OffsetTextKind"/>).</summary>
public enum ZoneTextKind
{
    /// <summary>No fixed offset: a zone id, or nothing known.</summary>
    Named,

    /// <summary>Empty, <c>UTC</c> or <c>Z</c>.</summary>
    Utc,

    /// <summary>An offset in one of the accepted forms, which every version read as that offset.</summary>
    Offset,

    /// <summary>
    /// An offset that an earlier version read as a number of days (<c>+2</c>, <c>+0200</c>, <c>+530</c>). It is read
    /// as the offset it says, and rows written under the earlier reading are wrong until their file is parsed again.
    /// </summary>
    MisreadOffset,

    /// <summary>
    /// No offset by the rule, yet stored when the check let it through (<c>+15:00</c>, <c>+02:00:30</c>). A stored
    /// one keeps the reading it had; a new one is refused.
    /// </summary>
    StoredOnly,
}

/// <summary>
/// The hints for formats with naive timestamps (design record, "Source timezone"): the zone's offset and the year.
/// Neither reads the clock, so the same record gives the same rows whenever it is parsed.
/// </summary>
public static class IntakeHints
{
    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    /// <summary>
    /// The offset of <paramref name="zone"/> (an IANA id, <c>UTC</c>, or <c>+02:00</c>) at <paramref name="atUtc"/>:
    /// the file's own time, so a file is read with the offset that held when it was written. One offset per file;
    /// a file that spans a transition is flagged by <see cref="SpansTransition"/>. The zone is a stored text, so
    /// every kind of <see cref="ZoneTextKind"/> is read.
    /// </summary>
    /// <exception cref="TimeZoneNotFoundException">The id is not an offset and no zone is known by it (<see cref="ZoneIds"/>).</exception>
    public static TimeSpan OffsetAt(string? zone, DateTime atUtc)
    {
        if (IsFixed(zone, out var offset))
        {
            return offset;
        }

        return ZoneIds.Find(zone).GetUtcOffset(DateTime.SpecifyKind(atUtc, DateTimeKind.Utc));
    }

    /// <summary>
    /// True for a zone a person may give: empty, <c>UTC</c>, an offset in one of the accepted forms, or a zone id.
    /// A text that only <see cref="OffsetAt"/> still reads for the files stored under it is not one.
    /// </summary>
    public static bool IsKnownZone(string? zone)
    {
        zone = zone?.Trim();
        return OffsetTextKind(zone, out _) switch
        {
            ZoneTextKind.Utc => true,
            ZoneTextKind.Offset or ZoneTextKind.MisreadOffset => IsOffsetForm(zone!),
            ZoneTextKind.StoredOnly => false,
            _ => ZoneIds.RefusalOfNew(zone!) is null,
        };
    }

    /// <summary>
    /// The text a zone is stored as: without space around it, and an offset in its full form (<c>+2</c> becomes
    /// <c>+02:00</c>). So a stored offset in a short form was stored before offsets were kept in full. Every text
    /// that reads as an offset is written in full, also one a new zone may not have (<c>+530</c>): the members of
    /// an archive stored under it, and a record sent back with it, then carry <c>+05:30</c>.
    /// </summary>
    public static string? StoredForm(string? zone)
    {
        if (zone is null)
        {
            return null;
        }

        var text = zone.Trim();
        if (OffsetTextKind(text, out var offset) is not (ZoneTextKind.Offset or ZoneTextKind.MisreadOffset))
        {
            return text;
        }

        var minutes = (int)Math.Abs(offset.TotalMinutes);
        return string.Create(CultureInfo.InvariantCulture, $"{(offset < TimeSpan.Zero ? '-' : '+')}{minutes / 60:00}:{minutes % 60:00}");
    }

    /// <summary>True when rows parsed under this stored text by an earlier version were dated days off (<see cref="ZoneTextKind.MisreadOffset"/>).</summary>
    public static bool WasMisread(string? zone) => OffsetTextKind(zone, out _) == ZoneTextKind.MisreadOffset;

    /// <summary>
    /// Why <see cref="IsKnownZone"/> refuses a text, where there is more to say than that it is unknown: three
    /// digits with the two ways to write them, a Windows zone name with the id to use, a zone the event store or
    /// this system lacks. Null for a text that is accepted and for one that is plainly no zone.
    /// </summary>
    /// <param name="named">False leaves the text out of the reason.</param>
    public static string? Refusal(string? zone, bool named = true)
    {
        if (zone is null || IsKnownZone(zone))
        {
            return null;
        }

        if (OffsetAdvice(zone) is { } advice)
        {
            return named ? $"'{zone.Trim()}' is not an offset; {advice}" : $"not an offset; {advice}";
        }

        if (OffsetTextKind(zone, out _) != ZoneTextKind.Named)
        {
            return null;
        }

        // A text that is no zone id and no Windows zone name: nothing to add to "unknown zone".
        var text = zone.Trim();
        return ZoneData.Knows(text) || ZoneData.IdForWindowsName(text) is not null ? ZoneIds.RefusalOfNew(text, named) : null;
    }

    /// <summary>What to write in place of a refused text that looks like an offset; null when there is nothing better to say.</summary>
    public static string? OffsetAdvice(string? zone)
    {
        zone = zone?.Trim();
        if (zone is { Length: 4 } && zone[0] is '+' or '-' && zone.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0 && TryReadOffset(zone, out var offset))
        {
            var minutes = (int)Math.Abs(offset.TotalMinutes);
            return string.Create(CultureInfo.InvariantCulture, $"write {zone[0]}{minutes / 60:00}:{minutes % 60:00} or {zone[0]}{minutes / 60:00}{minutes % 60:00}");
        }

        return null;
    }

    /// <summary>
    /// How a zone text reads as a fixed offset, and the offset. The reading an earlier version gave decides between
    /// <see cref="ZoneTextKind.Offset"/> and <see cref="ZoneTextKind.MisreadOffset"/>: that version took the digits
    /// after the sign for a time span, in which a bare number is a count of days.
    /// </summary>
    public static ZoneTextKind OffsetTextKind(string? zone, out TimeSpan offset)
    {
        offset = TimeSpan.Zero;
        // A text stored with space around it says the same offset.
        zone = zone?.Trim();
        if (string.IsNullOrWhiteSpace(zone) || zone.Equals("UTC", StringComparison.OrdinalIgnoreCase) || zone.Equals("Z", StringComparison.OrdinalIgnoreCase))
        {
            return ZoneTextKind.Utc;
        }

        if (zone[0] is not ('+' or '-'))
        {
            return ZoneTextKind.Named;
        }

        var earlier = TimeSpan.TryParse(zone.AsSpan(1), CultureInfo.InvariantCulture, out var span) ? (zone[0] == '-' ? -span : span) : (TimeSpan?)null;
        if (TryReadOffset(zone, out offset))
        {
            return earlier == offset ? ZoneTextKind.Offset : ZoneTextKind.MisreadOffset;
        }

        if (earlier is { } kept)
        {
            offset = kept;
            return ZoneTextKind.StoredOnly;
        }

        return ZoneTextKind.Named;
    }

    /// <summary>A sign, then <c>h</c>, <c>hh</c>, <c>hhmm</c>, <c>h:mm</c> or <c>hh:mm</c>: the forms a new offset may have.</summary>
    private static bool IsOffsetForm(string zone)
    {
        var body = zone.AsSpan(1);
        return body.Length != 3 || body.Contains(':') ? TryReadOffset(zone, out _) : false;
    }

    /// <summary>
    /// The offset a text says: the forms of <see cref="IsOffsetForm"/>, and <c>hmm</c>, which is read for a stored
    /// text only (<c>+530</c> is taken as <c>+05:30</c>). Minutes up to 59, nothing past 14 hours.
    /// </summary>
    private static bool TryReadOffset(string zone, out TimeSpan offset)
    {
        offset = TimeSpan.Zero;
        if (zone.Length < 2 || zone[0] is not ('+' or '-'))
        {
            return false;
        }

        var body = zone.AsSpan(1);
        int hours, minutes;
        var colon = body.IndexOf(':');
        if (colon >= 0)
        {
            if (colon is not (1 or 2) || body.Length != colon + 3 || !Digits(body[..colon], out hours) || !Digits(body[(colon + 1)..], out minutes))
            {
                return false;
            }
        }
        else
        {
            if (body.Length > 4 || !Digits(body, out var number))
            {
                return false;
            }

            (hours, minutes) = body.Length <= 2 ? (number, 0) : (number / 100, number % 100);
        }

        // One limit either way. Offsets in use run from -12:00 to +14:00, so -12:01 to -14:00 name no place;
        // they are accepted all the same, as the display zone of a query accepts them.
        if (minutes > 59 || hours > 14 || (hours == 14 && minutes > 0))
        {
            return false;
        }

        var value = new TimeSpan(hours, minutes, 0);
        offset = zone[0] == '-' ? -value : value;
        return true;
    }

    private static bool Digits(ReadOnlySpan<char> text, out int value)
    {
        value = 0;
        if (text.IsEmpty || text.IndexOfAnyExceptInRange('0', '9') >= 0)
        {
            return false;
        }

        foreach (var c in text)
        {
            value = (value * 10) + (c - '0');
        }

        return true;
    }

    /// <summary>
    /// True when the zone's offset changes between the two instants: a file parsed with one offset then has times
    /// one hour off on one side of the change. Always false for UTC and fixed offsets.
    /// </summary>
    public static bool SpansTransition(string? zone, DateTime fromUtc, DateTime toUtc)
    {
        if (IsFixed(zone, out _) || toUtc <= fromUtc)
        {
            return false;
        }

        if (!ZoneIds.TryFind(zone, out var info))
        {
            return false;
        }

        if (!info.SupportsDaylightSavingTime)
        {
            // Zones without DST can still have changed their base offset, which the day walk below would find, but
            // only across years; a log file that long is not read with one offset anyway.
            return info.GetUtcOffset(Utc(fromUtc)) != info.GetUtcOffset(Utc(toUtc));
        }

        if (toUtc - fromUtc > TimeSpan.FromDays(366))
        {
            return true;
        }

        // Two transitions are never less than a day apart, so a daily walk sees every change.
        var first = info.GetUtcOffset(Utc(fromUtc));
        for (var at = fromUtc.AddDays(1); at < toUtc; at = at.AddDays(1))
        {
            if (info.GetUtcOffset(Utc(at)) != first)
            {
                return true;
            }
        }

        return info.GetUtcOffset(Utc(toUtc)) != first;
    }

    /// <summary>
    /// The year of the file's first record. An explicit year wins. Otherwise the year of the file's own time, which
    /// is when its last line was written: one less when the first line's month is later than that month, since the
    /// file then began in the year before. With no file time, the arrival's year, marked assumed.
    /// </summary>
    /// <param name="head">The start of the decoded file; only its first line is looked at.</param>
    public static YearHint Year(int? given, DateTime? fileTimeUtc, ReadOnlySpan<byte> head, DateTime receivedAtUtc)
    {
        if (given is { } year)
        {
            return new YearHint(year, Assumed: false);
        }

        if (fileTimeUtc is not { } fileTime)
        {
            return new YearHint(receivedAtUtc.Year, Assumed: true);
        }

        var firstMonth = FirstMonth(head);
        return new YearHint(firstMonth > fileTime.Month ? fileTime.Year - 1 : fileTime.Year, Assumed: false);
    }

    /// <summary>The month (1 to 12) of a BSD syslog timestamp at the start of <paramref name="head"/>, after an optional <c>&lt;PRI&gt;</c>; 0 when there is none.</summary>
    public static int FirstMonth(ReadOnlySpan<byte> head)
    {
        // UTF-16 text has a NUL beside every ASCII byte; the first 64 bytes without them are enough for one timestamp.
        Span<byte> line = stackalloc byte[64];
        var length = 0;
        foreach (var b in head)
        {
            if (b is (byte)'\n' or (byte)'\r' || length == line.Length)
            {
                break;
            }

            if (b is 0 or 0xEF or 0xBB or 0xBF or 0xFF or 0xFE)
            {
                continue;
            }

            line[length++] = b;
        }

        line = line[..length];
        if (line.Length > 2 && line[0] == (byte)'<')
        {
            var close = line.IndexOf((byte)'>');
            if (close is < 2 or > 4)
            {
                return 0;
            }

            line = line[(close + 1)..];
        }

        if (line.Length < 4 || line[3] != (byte)' ')
        {
            return 0;
        }

        for (var m = 0; m < Months.Length; m++)
        {
            var name = Months[m];
            if (line[0] == name[0] && line[1] == name[1] && line[2] == name[2])
            {
                return m + 1;
            }
        }

        return 0;
    }

    // Every text a file may be stored under, so a parse of it never fails here: also one that is no offset by
    // the rule and keeps the reading it had.
    private static bool IsFixed(string? zone, out TimeSpan offset) => OffsetTextKind(zone, out offset) != ZoneTextKind.Named;

    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
