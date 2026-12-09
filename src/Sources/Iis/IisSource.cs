using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;
using Urlog.Core.Sources;
using Urlog.Sources.Common;

namespace Urlog.Sources.Iis;

/// <summary>
/// IIS logs in the W3C extended format (design record, "IIS W3C source"). A line that starts with <c>#</c> is a
/// directive; <c>#Fields:</c> names the columns of the lines after it, separated by one space, with <c>-</c> for
/// an empty value. Each <c>#Fields:</c> compiles a layout (an index per known field, the rest by name into
/// extras) and a later one replaces it, so the source is <see cref="SourceInfo.Stateful"/>: one parser thread,
/// chunks in file order.
/// <para>
/// The times of a W3C record are UTC whatever the server's zone is, so <see cref="ParseContext.TimeZoneHint"/> is
/// not read and <see cref="SourceInfo.UtcTimestamps"/> is set. A layout without <c>date</c> takes the date of the
/// last <c>#Date:</c> and moves it a day on when the time wraps; a layout without <c>time</c> writes undated rows.
/// </para>
/// <para>
/// A directive line is a row too (<c>extras['iis.directive']</c> = its name in lower case): a repeated header is a
/// service start. The directive lines that stand together are one block and all take the time of the block's
/// <c>#Date:</c>. The framing never ends a chunk inside a block, so a block is always read whole and its rows do
/// not depend on where the file was cut.
/// </para>
/// <para>
/// Rejected, with the time read by core: a line before the first <c>#Fields:</c> (<c>no fields header</c>), a line
/// with another number of fields than the header names (<c>field count</c>), a date or time that is none
/// (<c>bad timestamp</c>), lines under a header whose names are not separated by spaces (<c>separator</c>) or that
/// names more than <see cref="MaxFields"/> fields (<c>too many fields</c>), and lines after a
/// <c>#Time Format: Local</c> directive (<c>local time</c>), which another program wrote in the server's own zone.
/// </para>
/// </summary>
[LogSource("iis", Aliases = ["w3c", "iis-w3c"])]
public sealed class IisSource : ILogSource
{
    /// <summary>The most fields one <c>#Fields:</c> line may name.</summary>
    public const int MaxFields = 64;

    private const int SniffHeadLines = 200;
    private const int SniffTailLines = 200; // the tail is 4 KB: every line of it
    private const int MaxKeyBytes = 128;
    private const int ScratchBytes = 64;
    private const long MillisecondsPerDay = 86_400_000;
    private const int HalfDayMilliseconds = 43_200_000;

    /// <summary>What a file scores when its start has no header, its lines have the field count of a header near its end.</summary>
    private const float CutAtTheTopScore = 0.6f;

    private static readonly byte[] DirectiveKey = "iis.directive"u8.ToArray();
    private static readonly byte[] TimestampSourceKey = "timestamp.source"u8.ToArray();

    // Keys core or this source writes by itself: a field of that name in a header is not stored under it.
    private static readonly string[] ReservedKeys =
    [
        "reject_reason", "timestamp.source", "line.first_offset", "line.part", "iis.directive", "source.address",
        "http.request.bytes", "event.duration", "url.domain", "server.port", "iis.substatus", "iis.win32_status",
        "iis.site", "http.request.cookie", "network.forwarded_ip",
    ];

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    public SourceInfo Info { get; } = new("iis", ["w3c", "iis-w3c"], "IIS W3C extended log", 1, Stateful: true, UtcTimestamps: true);

    /// <summary>Lines, cut so that the directive lines of one header stay in one chunk.</summary>
    public Framing Framing { get; } = Framing.Binary(new HeaderBlockSplitter());

    public FieldSchema Schema { get; } = new(1,
    [
        EventColumn.Ts, EventColumn.Host, EventColumn.Program, EventColumn.EventCode, EventColumn.EventOutcome, EventColumn.UserName,
        EventColumn.SourceIp, EventColumn.DestinationIp, EventColumn.UrlPath, EventColumn.HttpStatus, EventColumn.MsgOff, EventColumn.MsgLen,
        EventColumn.Raw, EventColumn.Extras, EventColumn.HttpMethod, EventColumn.HttpVersion, EventColumn.HttpResponseBodyBytes,
        EventColumn.HttpReferrer, EventColumn.UserAgent, EventColumn.UrlQuery,
    ]);

    public float Sniff(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, SniffContext ctx)
    {
        var headLength = head.Length;
        if (head.StartsWith(Utf8Bom))
        {
            head = head[3..]; // core strips it before Parse; the sniffer sees the file as it is
        }

        var tally = default(SniffTally);
        if (!Count(head, SniffHeadLines, ref tally))
        {
            return 0f;
        }

        var headLines = tally.Lines;
        var headHadFields = tally.FieldCount > 0;
        var headShape = tally.FirstShape;
        var headSameShape = tally.SameShape;

        // The tail is a different part of the file only when the head did not cover it; its first line is partial.
        if (ctx.FileLength > headLength && !tail.IsEmpty)
        {
            var firstNewline = tail.IndexOf((byte)'\n');
            var complete = firstNewline < 0 ? default : tail[(firstNewline + 1)..];
            if (!headHadFields)
            {
                tally = default; // the head's lines are judged by the header the tail shows, if it shows one
            }

            if (!Count(complete, SniffTailLines, ref tally))
            {
                return 0f;
            }

            if (!headHadFields)
            {
                // A file cut at the top: no header where the file starts, one further on. It is taken as probable
                // when the lines of the start have the number of fields that header names.
                return tally.FieldCount > 0 && headLines > 0 && headShape == tally.FieldCount && headSameShape * 10 >= headLines * 9 ? CutAtTheTopScore : 0f;
            }
        }

        return tally.FieldCount == 0 || tally.Lines == 0 ? 0f : (float)tally.Matching / tally.Lines;
    }

    /// <summary>
    /// Counts the lines of a sample: a directive counts for the format, a data line counts when it has as many
    /// fields as the last <c>#Fields:</c> named. False when the sample shows what this source does not read: times
    /// in the server's own zone, or a header whose names are not separated by spaces.
    /// </summary>
    private static bool Count(ReadOnlySpan<byte> sample, int maxLines, ref SniffTally tally)
    {
        var seen = 0;
        foreach (var record in new RecordEnumerator(sample, Framing.Line, 0))
        {
            if (seen >= maxLines)
            {
                break;
            }

            var line = record.Bytes;
            if (line.IsEmpty)
            {
                continue; // a blank line is not evidence either way
            }

            seen++;
            tally.Lines++;
            if (line[0] == (byte)'#')
            {
                Directive(line, out var name, out var value);
                if (Is(name, "fields"u8))
                {
                    var fields = CountNames(value, out var spaced);
                    if (!spaced)
                    {
                        return false;
                    }

                    tally.FieldCount = fields is > 0 and <= MaxFields ? fields : 0;
                }
                else if (Is(name, "time format"u8) && Is(value, "local"u8))
                {
                    return false;
                }

                tally.Matching++;
                continue;
            }

            var tokens = CountTokens(line);
            if (tally.FirstShape == 0)
            {
                tally.FirstShape = tokens;
            }

            if (tokens == tally.FirstShape)
            {
                tally.SameShape++;
            }

            if (tally.FieldCount > 0 && tokens == tally.FieldCount)
            {
                tally.Matching++;
            }
        }

        return true;
    }

    public void Parse(ReadOnlySequence<byte> framedChunk, ParseContext ctx, IBatchWriter batch)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(batch);
        if (!framedChunk.IsSingleSegment)
        {
            throw new ArgumentException("a framed chunk is always a single segment", nameof(framedChunk));
        }

        var state = ctx.Scratch as FileState ?? NewState(ctx);
        var chunk = framedChunk.FirstSpan;
        Span<int> starts = stackalloc int[MaxFields + 1];
        Span<byte> scratch = stackalloc byte[ScratchBytes];
        Span<byte> address = stackalloc byte[16];
        var position = 0;
        var inBlock = false;
        while (position < chunk.Length)
        {
            var length = NextLine(chunk[position..], out var consumed);
            var line = chunk.Slice(position, length);
            var at = position;
            var offset = ctx.ChunkFileOffset + position;
            position += consumed;
            if (line.IsEmpty)
            {
                inBlock = false;
                continue; // a blank line is neither an event nor an error
            }

            if (line[0] == (byte)'#')
            {
                if (!inBlock)
                {
                    inBlock = true;
                    ReadBlock(chunk[at..], state);
                }

                WriteDirective(line, offset, state, batch, scratch);
                continue;
            }

            inBlock = false;
            if (state.LocalTime)
            {
                ctx.Reject(line, offset, "local time"u8);
                continue;
            }

            var layout = state.Layout;
            if (layout is null)
            {
                ctx.Reject(line, offset, "no fields header"u8);
                continue;
            }

            if (layout.Problem != LayoutProblem.None)
            {
                ctx.Reject(line, offset, layout.Problem == LayoutProblem.Separator ? "separator"u8 : "too many fields"u8);
                continue;
            }

            if (!Split(line, starts, layout.Count))
            {
                ctx.Reject(line, offset, "field count"u8);
                continue;
            }

            long time = 0;
            var hasTime = false;
            var fromHeader = false;
            if (layout.Time >= 0)
            {
                if (!TryTimeOfDay(Token(line, starts, layout.Time), out var timeOfDay))
                {
                    ctx.Reject(line, offset, "bad timestamp"u8);
                    continue;
                }

                if (layout.Date >= 0)
                {
                    if (!TryDays(Token(line, starts, layout.Date), out var days))
                    {
                        ctx.Reject(line, offset, "bad timestamp"u8);
                        continue;
                    }

                    time = (days * MillisecondsPerDay) + timeOfDay;
                    hasTime = true;
                }
                else if (state.HasHeaderDate)
                {
                    time = (state.DayFor(timeOfDay) * MillisecondsPerDay) + timeOfDay;
                    hasTime = true;
                    fromHeader = true;
                }
            }

            batch.AppendUInt64(EventColumn.FileOffset, (ulong)offset);
            if (hasTime)
            {
                batch.AppendTimestamp(time);
                state.LastTime = time;
                state.HasLastTime = true;
                if (fromHeader)
                {
                    batch.AppendExtra(TimestampSourceKey, "header"u8);
                }
            }

            batch.AppendString(EventColumn.Program, "iis"u8);
            WriteTyped(line, starts, layout, batch, address);
            WriteExtras(line, starts, layout, batch, scratch);

            if (layout.MessageFrom >= 0)
            {
                // method, path and query stand together: the message is that slice of the line
                var from = starts[layout.MessageFrom];
                batch.AppendMessage(from, starts[layout.MessageFrom + 3] - 1 - from);
            }
            else
            {
                batch.AppendMessage(0, line.Length);
            }

            batch.AppendString(EventColumn.Raw, line); // byte for byte, always
            batch.CommitRow();
        }
    }

    private static void WriteTyped(ReadOnlySpan<byte> line, ReadOnlySpan<int> starts, Layout layout, IBatchWriter batch, Span<byte> address)
    {
        if (layout.ClientIp >= 0)
        {
            var value = Token(line, starts, layout.ClientIp);
            if (!Absent(value))
            {
                var zone = value.IndexOf((byte)'%');
                var written = IpText.TryParse(zone < 0 ? value : value[..zone], address);
                if (written > 0)
                {
                    batch.AppendIp(EventColumn.SourceIp, address[..written]);
                }

                if (written == 0 || zone >= 0)
                {
                    batch.AppendExtra("source.address"u8, value); // not an address, or one with a zone id: as logged
                }
            }
        }

        if (layout.ServerIp >= 0)
        {
            var value = Token(line, starts, layout.ServerIp);
            if (!Absent(value))
            {
                var zone = value.IndexOf((byte)'%');
                var written = IpText.TryParse(zone < 0 ? value : value[..zone], address);
                if (written > 0)
                {
                    batch.AppendIp(EventColumn.DestinationIp, address[..written]);
                }
            }
        }

        if (layout.Status >= 0)
        {
            var value = Token(line, starts, layout.Status);
            if (TryNumber(value, out var status) && status <= ushort.MaxValue)
            {
                batch.AppendUInt16(EventColumn.HttpStatus, (ushort)status);
                batch.AppendUInt32(EventColumn.EventCode, (uint)status);
                batch.AppendString(EventColumn.EventOutcome, status < 400 ? "success"u8 : "failure"u8);
            }
        }

        if (layout.ResponseBytes >= 0 && TryNumber(Token(line, starts, layout.ResponseBytes), out var bytes))
        {
            batch.AppendUInt64(EventColumn.HttpResponseBodyBytes, bytes);
        }

        Text(line, starts, layout.Method, EventColumn.HttpMethod, batch);
        Text(line, starts, layout.Path, EventColumn.UrlPath, batch);
        Text(line, starts, layout.Query, EventColumn.UrlQuery, batch);
        Text(line, starts, layout.User, EventColumn.UserName, batch);
        Text(line, starts, layout.UserAgent, EventColumn.UserAgent, batch);
        Text(line, starts, layout.Referrer, EventColumn.HttpReferrer, batch);
        Text(line, starts, layout.Computer, EventColumn.Host, batch);
        if (layout.Version >= 0)
        {
            var value = Token(line, starts, layout.Version);
            if (!Absent(value))
            {
                batch.AppendString(EventColumn.HttpVersion, value.StartsWith("HTTP/"u8) ? value[5..] : value);
            }
        }
    }

    private static void Text(ReadOnlySpan<byte> line, ReadOnlySpan<int> starts, int field, EventColumn column, IBatchWriter batch)
    {
        if (field < 0)
        {
            return;
        }

        var value = Token(line, starts, field);
        if (!Absent(value))
        {
            batch.AppendString(column, value);
        }
    }

    private static void WriteExtras(ReadOnlySpan<byte> line, ReadOnlySpan<int> starts, Layout layout, IBatchWriter batch, Span<byte> scratch)
    {
        foreach (var extra in layout.Extras)
        {
            var value = Token(line, starts, extra.Field);
            if (Absent(value))
            {
                continue;
            }

            if (!extra.Milliseconds)
            {
                batch.AppendExtra(extra.Key, value);
                continue;
            }

            // time-taken is milliseconds; event.duration is nanoseconds, as text
            if (!TryNumber(value, out _))
            {
                continue;
            }

            var digits = value.TrimStart((byte)'0');
            if (digits.IsEmpty)
            {
                batch.AppendExtra(extra.Key, "0"u8);
            }
            else if (digits.Length + 6 <= scratch.Length)
            {
                digits.CopyTo(scratch);
                "000000"u8.CopyTo(scratch[digits.Length..]);
                batch.AppendExtra(extra.Key, scratch[..(digits.Length + 6)]);
            }
        }
    }

    /// <summary>
    /// Reads the block of directive lines at the start of <paramref name="from"/>: the time of its <c>#Date:</c>,
    /// which every line of the block is written with, and whether its times are the server's own.
    /// </summary>
    private static void ReadBlock(ReadOnlySpan<byte> from, FileState state)
    {
        state.BlockHasTime = false;
        var position = 0;
        var software = false;
        var timeFormat = false;
        var local = false;
        while (position < from.Length)
        {
            var length = NextLine(from[position..], out var consumed);
            var line = from.Slice(position, length);
            position += consumed;
            if (line.IsEmpty || line[0] != (byte)'#')
            {
                break;
            }

            Directive(line, out var name, out var value);
            if (Is(name, "date"u8))
            {
                if (!state.BlockHasTime && TryDateTime(value, out var time))
                {
                    state.BlockTime = time;
                    state.BlockHasTime = true;
                }
            }
            else if (Is(name, "time format"u8))
            {
                timeFormat = true;
                local = Is(value, "local"u8);
            }
            else if (Is(name, "software"u8))
            {
                software = true;
            }
        }

        // A header that names its time format decides; one that names its program without it is a W3C writer in UTC.
        if (timeFormat)
        {
            state.LocalTime = local;
        }
        else if (software)
        {
            state.LocalTime = false;
        }
    }

    private static void WriteDirective(ReadOnlySpan<byte> line, long offset, FileState state, IBatchWriter batch, Span<byte> scratch)
    {
        Directive(line, out var name, out var value);
        var isDate = Is(name, "date"u8);
        if (Is(name, "fields"u8))
        {
            if (state.Layout is null || !value.SequenceEqual(state.Layout.Names))
            {
                // Per header, never per row. A header that names nothing is no header.
                state.Layout = value.IsEmpty ? null : Layout.Compile(value);
            }
        }
        else if (isDate && TryDateTime(value, out var date))
        {
            state.SetHeaderDate(date);
        }

        batch.AppendUInt64(EventColumn.FileOffset, (ulong)offset);
        if (state.BlockHasTime)
        {
            batch.AppendTimestamp(state.BlockTime);
            state.LastTime = state.BlockTime;
            state.HasLastTime = true;
            if (!isDate)
            {
                batch.AppendExtra(TimestampSourceKey, "header"u8);
            }
        }
        else if (state.HasLastTime)
        {
            batch.AppendTimestamp(state.LastTime);
            batch.AppendExtra(TimestampSourceKey, "previous"u8);
        }

        batch.AppendString(EventColumn.Program, "iis"u8);
        if (name.Length <= scratch.Length)
        {
            var lower = scratch[..name.Length];
            for (var i = 0; i < name.Length; i++)
            {
                lower[i] = Lower(name[i]);
            }

            batch.AppendExtra(DirectiveKey, lower);
        }
        else
        {
            batch.AppendExtra(DirectiveKey, name);
        }

        batch.AppendMessage(0, line.Length);
        batch.AppendString(EventColumn.Raw, line);
        batch.CommitRow();
    }

    /// <summary>
    /// The name of a directive line (between <c>#</c> and the first colon) and what follows the colon, both without
    /// the spaces around them. Without a colon the name is the first word.
    /// </summary>
    private static void Directive(ReadOnlySpan<byte> line, out ReadOnlySpan<byte> name, out ReadOnlySpan<byte> value)
    {
        var body = line[1..];
        var colon = body.IndexOf((byte)':');
        if (colon < 0)
        {
            body = body.Trim((byte)' ');
            var space = body.IndexOf((byte)' ');
            name = space < 0 ? body : body[..space];
            value = space < 0 ? default : body[space..].Trim((byte)' ');
            return;
        }

        name = body[..colon].Trim((byte)' ');
        value = body[(colon + 1)..].Trim((byte)' ');
    }

    /// <summary>ASCII comparison without case; <paramref name="lower"/> is in lower case.</summary>
    private static bool Is(ReadOnlySpan<byte> text, ReadOnlySpan<byte> lower)
    {
        if (text.Length != lower.Length)
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (Lower(text[i]) != lower[i])
            {
                return false;
            }
        }

        return true;
    }

    private static byte Lower(byte b) => (uint)(b - 'A') <= 'Z' - 'A' ? (byte)(b | 0x20) : b;

    /// <summary>Payload length of the line at the start of <paramref name="data"/> (no <c>\n</c>, no <c>\r</c> before it) and the bytes to advance by.</summary>
    private static int NextLine(ReadOnlySpan<byte> data, out int consumed)
    {
        var newline = data.IndexOf((byte)'\n');
        if (newline < 0)
        {
            consumed = data.Length;
            return data.Length > 0 && data[^1] == (byte)'\r' ? data.Length - 1 : data.Length;
        }

        consumed = newline + 1;
        return newline > 0 && data[newline - 1] == (byte)'\r' ? newline - 1 : newline;
    }

    /// <summary>
    /// Finds the fields of a data line: <paramref name="starts"/>[i] is where field i begins and
    /// <paramref name="starts"/>[<paramref name="count"/>] one past the end of the line plus its separator. False
    /// when the line has another number of fields; one space at the very end is not a field.
    /// </summary>
    private static bool Split(ReadOnlySpan<byte> line, Span<int> starts, int count)
    {
        // Every space of the line in one pass, 32 bytes at a time: a line has 15 to 17 fields and a search per
        // field costs more than the fields do.
        starts[0] = 0;
        var found = 1;
        var at = 0;
        if (Vector256.IsHardwareAccelerated && line.Length >= Vector256<byte>.Count)
        {
            ref var first = ref MemoryMarshal.GetReference(line);
            var space = Vector256.Create((byte)' ');
            var last = line.Length - Vector256<byte>.Count;
            for (; at <= last; at += Vector256<byte>.Count)
            {
                var mask = Vector256.Equals(Vector256.LoadUnsafe(ref first, (nuint)at), space).ExtractMostSignificantBits();
                while (mask != 0)
                {
                    if (found > count)
                    {
                        return false;
                    }

                    starts[found++] = at + BitOperations.TrailingZeroCount(mask) + 1;
                    mask &= mask - 1;
                }
            }
        }

        for (; at < line.Length; at++)
        {
            if (line[at] == (byte)' ')
            {
                if (found > count)
                {
                    return false;
                }

                starts[found++] = at + 1;
            }
        }

        if (found == count)
        {
            starts[count] = line.Length + 1;
            return true;
        }

        // One space more than the fields need: it is not a field when it ends the line.
        return found == count + 1 && starts[count] == line.Length;
    }

    private static ReadOnlySpan<byte> Token(ReadOnlySpan<byte> line, ReadOnlySpan<int> starts, int field) =>
        line[starts[field]..(starts[field + 1] - 1)];

    private static bool Absent(ReadOnlySpan<byte> value) => value.IsEmpty || (value.Length == 1 && value[0] == (byte)'-');

    /// <summary>Fields of a data line as <see cref="Split"/> counts them.</summary>
    private static int CountTokens(ReadOnlySpan<byte> line)
    {
        if (line[^1] == (byte)' ')
        {
            line = line[..^1];
        }

        return line.Count((byte)' ') + 1;
    }

    /// <summary>Names in the value of a <c>#Fields:</c> directive; <paramref name="spaced"/> is false when a comma or a tab stands in it.</summary>
    private static int CountNames(ReadOnlySpan<byte> value, out bool spaced)
    {
        spaced = value.IndexOfAny((byte)',', (byte)'\t') < 0;
        var names = 0;
        var inName = false;
        foreach (var b in value)
        {
            if (b == (byte)' ')
            {
                inName = false;
            }
            else if (!inName)
            {
                inName = true;
                names++;
            }
        }

        return names;
    }

    /// <summary>All digits, at most 19 of them.</summary>
    private static bool TryNumber(ReadOnlySpan<byte> text, out ulong value)
    {
        value = 0;
        if (text.Length is 0 or > 19)
        {
            return false;
        }

        foreach (var b in text)
        {
            var digit = (uint)(b - '0');
            if (digit > 9)
            {
                return false;
            }

            value = (value * 10) + digit;
        }

        return true;
    }

    private static int Digits(ReadOnlySpan<byte> text, int at, int count)
    {
        var value = 0;
        for (var i = at; i < at + count; i++)
        {
            var digit = text[i] - '0';
            if ((uint)digit > 9)
            {
                return -1;
            }

            value = (value * 10) + digit;
        }

        return value;
    }

    /// <summary><c>yyyy-MM-dd</c> to days since 1970-01-01. Years the time column cannot hold are refused.</summary>
    private static bool TryDays(ReadOnlySpan<byte> text, out long days)
    {
        days = 0;
        if (text.Length != 10 || text[4] != (byte)'-' || text[7] != (byte)'-')
        {
            return false;
        }

        var year = Digits(text, 0, 4);
        var month = Digits(text, 5, 2);
        var day = Digits(text, 8, 2);
        if (year is < 1970 or > 2299 || month is < 1 or > 12 || day < 1 || day > DaysIn(year, month))
        {
            return false;
        }

        days = ClfTimestamp.DaysFromCivil(year, month, day);
        return true;
    }

    /// <summary><c>HH:mm:ss</c> with an optional fraction to milliseconds of the day. Second 60 runs into the next minute.</summary>
    private static bool TryTimeOfDay(ReadOnlySpan<byte> text, out int milliseconds)
    {
        milliseconds = 0;
        if (text.Length < 8 || text[2] != (byte)':' || text[5] != (byte)':')
        {
            return false;
        }

        var hour = Digits(text, 0, 2);
        var minute = Digits(text, 3, 2);
        var second = Digits(text, 6, 2);
        if (hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 60)
        {
            return false;
        }

        var fraction = 0;
        if (text.Length > 8)
        {
            if (text[8] != (byte)'.' || text.Length == 9)
            {
                return false;
            }

            var scale = 100;
            for (var i = 9; i < text.Length; i++)
            {
                var digit = text[i] - '0';
                if ((uint)digit > 9)
                {
                    return false;
                }

                fraction += digit * scale;
                scale /= 10;
            }
        }

        milliseconds = (((hour * 3600) + (minute * 60) + second) * 1000) + fraction;
        return true;
    }

    /// <summary>The value of a <c>#Date:</c> directive: <c>yyyy-MM-dd HH:mm:ss</c>.</summary>
    private static bool TryDateTime(ReadOnlySpan<byte> text, out long unixMilliseconds)
    {
        unixMilliseconds = 0;
        if (text.Length < 19 || text[10] != (byte)' ' || !TryDays(text[..10], out var days) || !TryTimeOfDay(text[11..], out var timeOfDay))
        {
            return false;
        }

        unixMilliseconds = (days * MillisecondsPerDay) + timeOfDay;
        return true;
    }

    private static int DaysIn(int year, int month) => month switch
    {
        2 => year % 4 == 0 && (year % 100 != 0 || year % 400 == 0) ? 29 : 28,
        4 or 6 or 9 or 11 => 30,
        _ => 31,
    };

    private static FileState NewState(ParseContext ctx)
    {
        var state = new FileState();
        ctx.Scratch = state;
        return state;
    }

    private struct SniffTally
    {
        public int Lines;
        public int Matching;
        public int FieldCount;
        public int FirstShape;
        public int SameShape;
    }

    private enum LayoutProblem : byte
    {
        None,
        Separator,
        TooManyFields,
    }

    private readonly record struct ExtraField(int Field, byte[] Key, bool Milliseconds);

    /// <summary>What one <c>#Fields:</c> line says: where each known field stands, and the key of every other one.</summary>
    private sealed class Layout
    {
        public byte[] Names = [];
        public LayoutProblem Problem;
        public int Count;
        public int Date = -1;
        public int Time = -1;
        public int ClientIp = -1;
        public int ServerIp = -1;
        public int Method = -1;
        public int Path = -1;
        public int Query = -1;
        public int User = -1;
        public int UserAgent = -1;
        public int Referrer = -1;
        public int Version = -1;
        public int Status = -1;
        public int ResponseBytes = -1;
        public int Computer = -1;
        public int MessageFrom = -1;
        public ExtraField[] Extras = [];

        public static Layout Compile(ReadOnlySpan<byte> value)
        {
            var layout = new Layout { Names = value.ToArray() };
            var count = CountNames(value, out var spaced);
            if (!spaced)
            {
                layout.Problem = LayoutProblem.Separator;
                return layout;
            }

            if (count > MaxFields)
            {
                layout.Problem = LayoutProblem.TooManyFields;
                return layout;
            }

            var extras = new List<ExtraField>();
            var keys = new HashSet<string>(ReservedKeys, StringComparer.Ordinal);
            var field = 0;
            var rest = value;
            while (!rest.IsEmpty)
            {
                var space = rest.IndexOf((byte)' ');
                var name = space < 0 ? rest : rest[..space];
                rest = space < 0 ? default : rest[(space + 1)..];
                if (name.IsEmpty)
                {
                    continue;
                }

                layout.Add(field++, name, extras, keys);
            }

            layout.Count = field;
            layout.Extras = [.. extras];
            if (layout.Method >= 0 && layout.Path == layout.Method + 1 && layout.Query == layout.Method + 2)
            {
                layout.MessageFrom = layout.Method;
            }

            return layout;
        }

        private void Add(int field, ReadOnlySpan<byte> name, List<ExtraField> extras, HashSet<string> keys)
        {
            var logged = Encoding.UTF8.GetString(name);
            var lower = logged.ToLowerInvariant();
            switch (lower)
            {
                case "date":
                    Set(ref Date, field);
                    return;
                case "time":
                    Set(ref Time, field);
                    return;
                case "c-ip":
                    Set(ref ClientIp, field);
                    return;
                case "s-ip":
                    Set(ref ServerIp, field);
                    return;
                case "cs-method":
                    Set(ref Method, field);
                    return;
                case "cs-uri-stem":
                    Set(ref Path, field);
                    return;
                case "cs-uri-query":
                    Set(ref Query, field);
                    return;
                case "cs-username":
                    Set(ref User, field);
                    return;
                case "cs(user-agent)":
                    Set(ref UserAgent, field);
                    return;
                case "cs(referer)":
                    Set(ref Referrer, field);
                    return;
                case "cs-version":
                    Set(ref Version, field);
                    return;
                case "sc-status":
                    Set(ref Status, field);
                    return;
                case "sc-bytes":
                    Set(ref ResponseBytes, field);
                    return;
                case "s-computername":
                    Set(ref Computer, field);
                    return;
                default:
                    break;
            }

            var header = lower.Length > 4 && lower[^1] == ')' && (lower.StartsWith("cs(", StringComparison.Ordinal) || lower.StartsWith("sc(", StringComparison.Ordinal))
                ? lower[3..^1]
                : null;
            var known = lower switch
            {
                "cs-bytes" => "http.request.bytes",
                "time-taken" => "event.duration",
                "cs-host" => "url.domain",
                "s-port" => "server.port",
                "sc-substatus" => "iis.substatus",
                "sc-win32-status" => "iis.win32_status",
                "s-sitename" => "iis.site",
                "cs(cookie)" => "http.request.cookie",
                _ => (header ?? lower).Replace('_', '-') == "x-forwarded-for" ? "network.forwarded_ip" : null,
            };

            // A request or response header keeps its prefix and loses the parentheses, which a search cannot type.
            var key = known ?? (header is null ? logged : string.Concat(lower.AsSpan(0, 2), "-", header));
            var taken = known is null ? !keys.Add(key) : !keys.Add("field:" + key);
            if (taken || Encoding.UTF8.GetByteCount(key) > MaxKeyBytes)
            {
                return; // a name given twice, a name core writes itself, or one too long for a key: the value stays in raw
            }

            extras.Add(new ExtraField(field, Encoding.UTF8.GetBytes(key), lower == "time-taken"));
        }

        private static void Set(ref int slot, int field)
        {
            if (slot < 0)
            {
                slot = field; // the first of a name given twice
            }
        }
    }

    /// <summary>Per-file state: the layout in force, the dates the header gave, and the time of the row before.</summary>
    private sealed class FileState
    {
        private long _headerDays;
        private int _lastTimeOfDay = -1;

        public Layout? Layout;
        public bool LocalTime;
        public bool HasHeaderDate;
        public bool HasLastTime;
        public long LastTime;
        public bool BlockHasTime;
        public long BlockTime;

        public void SetHeaderDate(long unixMilliseconds)
        {
            _headerDays = unixMilliseconds / MillisecondsPerDay;
            _lastTimeOfDay = (int)(unixMilliseconds % MillisecondsPerDay);
            HasHeaderDate = true;
        }

        /// <summary>
        /// The day of a row whose line has a time and no date. A time more than half a day behind the one before
        /// it is the next day; a smaller step back is a line written a little late and stays on its day.
        /// </summary>
        public long DayFor(int timeOfDay)
        {
            if (_lastTimeOfDay >= 0 && timeOfDay + HalfDayMilliseconds < _lastTimeOfDay)
            {
                _headerDays++;
            }

            _lastTimeOfDay = timeOfDay;
            return _headerDays;
        }
    }

    /// <summary>
    /// Line boundaries, with one difference from plain lines: a chunk never ends on a directive line, so the
    /// directive lines of a header reach the parser together. At the end of the file core hands over what is left.
    /// </summary>
    private sealed class HeaderBlockSplitter : IChunkSplitter
    {
        public int LastRecordEnd(ReadOnlySpan<byte> data)
        {
            var end = data.LastIndexOf((byte)'\n') + 1;
            while (end > 0)
            {
                var start = data[..(end - 1)].LastIndexOf((byte)'\n') + 1;
                if (data[start] != (byte)'#')
                {
                    break;
                }

                end = start;
            }

            return end;
        }

        public int NextRecord(ReadOnlySpan<byte> data, out int consumed) => NextLine(data, out consumed);
    }
}
