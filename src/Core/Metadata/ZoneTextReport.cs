using System.Globalization;
using Microsoft.Data.Sqlite;
using Urlog.Core.Audit;
using Urlog.Core.Intake;

namespace Urlog.Core.Metadata;

/// <summary>One stored zone text: what it is read as and what it reaches. <paramref name="Text"/> is null for files with no zone on them or their host.</summary>
public sealed record ZoneTextEntry(string? Text, ZoneTextKind Kind, bool Known, long Hosts, long OwnFiles, IReadOnlyList<ZoneTextReach> Parsed);

/// <summary>Parsed files a zone text reaches (their own text, else their host's), for one source.</summary>
public sealed record ZoneTextReach(string Source, long Files, long WithRejects);

/// <summary>
/// Every distinct zone text stored on a host or a file of a metadata file, what it is read as, and how many
/// parsed files it reaches. It answers which files were parsed under an offset an earlier version misread
/// (<see cref="ZoneTextKind.MisreadOffset"/>): those rows are wrong until the zone is set again.
/// <para>
/// Reading it writes no row. The file is opened with a read-only connection of its own, never through
/// <see cref="MetadataStore"/>, which sets the journal mode on open and can migrate. A file on a local path
/// that no process has open is read without a file being created beside it; a file on a network share is not
/// (see <c>Open</c>). The listing is exact when the backend and the workers are stopped: beside a running one
/// it is the state of the moment it read. The report holds zone texts, kinds and counts: no file name and no
/// host name.
/// </para>
/// </summary>
public sealed record ZoneTextReport(IReadOnlyList<ZoneTextEntry> Entries)
{
    private const string FullReach =
        "SELECT coalesce(f.timezone, h.timezone), coalesce(f.parsed_source, f.override_source, f.detected_source, 'generic'), count(*), sum(CASE WHEN f.reject_count > 0 THEN 1 ELSE 0 END) " +
        "FROM files f LEFT JOIN hosts h ON h.id = f.host_id WHERE f.state = 'parsed' GROUP BY 1, 2 ORDER BY 1, 2";

    // A file from before a parse recorded its source: the counts without the split.
    private const string PlainReach =
        "SELECT coalesce(f.timezone, h.timezone), 'source not recorded', count(*), 0 " +
        "FROM files f LEFT JOIN hosts h ON h.id = f.host_id WHERE f.state = 'parsed' GROUP BY 1, 2 ORDER BY 1, 2";

    /// <summary>Stored offsets an earlier version misread.</summary>
    public int Misread => Entries.Count(e => e.Kind == ZoneTextKind.MisreadOffset);

    /// <exception cref="InvalidDataException">The file has no zone columns: not a metadata file, or one from before hosts and files carried a zone.</exception>
    /// <exception cref="SqliteException">The file cannot be read.</exception>
    public static async Task<ZoneTextReport> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        await using var connection = Open(path);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var files = await ColumnsAsync(connection, "SELECT name FROM pragma_table_info('files')", cancellationToken).ConfigureAwait(false);
        var hosts = await ColumnsAsync(connection, "SELECT name FROM pragma_table_info('hosts')", cancellationToken).ConfigureAwait(false);
        if (!hosts.Contains("timezone") || !files.IsSupersetOf(["timezone", "host_id", "state"]))
        {
            throw new InvalidDataException("no zone columns: this is not a metadata file, or one from before hosts and files carried a zone");
        }

        var texts = new SortedDictionary<string, Working>(StringComparer.Ordinal);
        Working Of(string? text) => texts.TryGetValue(text ?? string.Empty, out var entry) ? entry : texts[text ?? string.Empty] = new Working(text);

        await foreach (var row in RowsAsync(connection, "SELECT timezone, count(*) FROM hosts GROUP BY timezone", cancellationToken).ConfigureAwait(false))
        {
            Of(row.GetValue(0) as string).Hosts = row.GetInt64(1);
        }

        await foreach (var row in RowsAsync(connection, "SELECT timezone, count(*) FROM files WHERE timezone IS NOT NULL GROUP BY timezone", cancellationToken).ConfigureAwait(false))
        {
            Of(row.GetString(0)).OwnFiles = row.GetInt64(1);
        }

        var full = files.IsSupersetOf(["parsed_source", "override_source", "detected_source", "reject_count"]);
        await foreach (var row in RowsAsync(connection, full ? FullReach : PlainReach, cancellationToken).ConfigureAwait(false))
        {
            Of(row.GetValue(0) as string).Parsed.Add(new ZoneTextReach(row.GetString(1), row.GetInt64(2), row.GetInt64(3)));
        }

        return new ZoneTextReport([.. texts.Values.Select(w =>
        {
            var kind = IntakeHints.OffsetTextKind(w.Text, out _);
            return new ZoneTextEntry(w.Text, kind, kind != ZoneTextKind.Named || IntakeHints.IsKnownZone(w.Text), w.Hosts, w.OwnFiles, w.Parsed);
        })]);
    }

    /// <summary>
    /// A read-only connection to a file in WAL mode still creates the <c>-wal</c> and <c>-shm</c> files beside it
    /// when they are absent, and leaves them there. They are absent when no one has the file open, and then the
    /// main file holds everything, so it is opened as immutable: SQLite then reads the one file and creates
    /// nothing. Where one of them or a rollback journal exists, another connection has the file open or a
    /// write was cut short, and a plain read-only connection is used, which reads what is committed. A path on
    /// a network share takes the plain read-only route too, since the immutable form is not built for it here:
    /// that route does create the two files beside a closed metadata file.
    /// </summary>
    private static SqliteConnection Open(string path)
    {
        var full = Path.GetFullPath(path);
        var normal = full.Replace(Path.DirectorySeparatorChar, '/');
        if (File.Exists(full + "-wal") || File.Exists(full + "-shm") || File.Exists(full + "-journal") || normal.StartsWith("//", StringComparison.Ordinal))
        {
            return AuditVerifier.OpenReadOnly(full);
        }

        var uri = "file://" + string.Join('/', (normal.StartsWith('/') ? normal : "/" + normal).Split('/').Select(Uri.EscapeDataString)) + "?immutable=1";
        return new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = uri, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
    }

    /// <summary>The report as lines of text: one per zone text, one more for what it reaches, and a closing line.</summary>
    public IEnumerable<string> ToLines()
    {
        yield return string.Create(CultureInfo.InvariantCulture, $"zone texts  {Entries.Count}");
        foreach (var entry in Entries)
        {
            yield return string.Create(CultureInfo.InvariantCulture, $"{entry.Text ?? "(none)",-24} {Describe(entry)}; hosts {entry.Hosts}, files with it as their own {entry.OwnFiles}");
            if (entry.Parsed.Count > 0)
            {
                yield return "    parsed files it reaches: " + string.Join(", ", entry.Parsed.Select(p =>
                    string.Create(CultureInfo.InvariantCulture, $"{p.Source} {p.Files}") + (p.WithRejects > 0 ? string.Create(CultureInfo.InvariantCulture, $" ({p.WithRejects} with rejected lines)") : string.Empty)));
            }
        }

        if (Misread == 0)
        {
            yield return "no stored offset was misread";
            yield break;
        }

        yield return string.Create(CultureInfo.InvariantCulture, $"{Misread} stored offset(s) were misread by an earlier version: the parsed files they reach may hold wrong times until the zone is set again, written in full (+02:00); that parses them again");
        yield return "    on a host: one change of the host's zone reaches its files that have no zone of their own";
        yield return "    as a file's own (the members of an archive carry their own): one change per file";
    }

    private static string Describe(ZoneTextEntry entry)
    {
        if (entry.Text is not { } text)
        {
            return "no zone on the file or its host, read as UTC";
        }

        var kind = IntakeHints.OffsetTextKind(text, out var offset);
        switch (kind)
        {
            case ZoneTextKind.Utc:
                return "UTC";
            case ZoneTextKind.Offset:
                return "offset " + Full(offset);
            case ZoneTextKind.MisreadOffset:
                var earlier = TimeSpan.Parse(text.AsSpan(1), CultureInfo.InvariantCulture);
                return string.Create(CultureInfo.InvariantCulture, $"offset MISREAD BEFORE: was read as {(text[0] == '-' ? "-" : "+")}{earlier.TotalHours:0.##} hours, is read as {Full(offset)}");
            case ZoneTextKind.StoredOnly:
                return string.Create(CultureInfo.InvariantCulture, $"not an offset by the rule: still read as {offset.TotalHours:0.####} hours, refused as a new zone");
            default:
                return entry.Known ? "zone id" : "zone id this system does not know";
        }
    }

    private static string Full(TimeSpan offset)
    {
        var minutes = (int)Math.Abs(offset.TotalMinutes);
        return string.Create(CultureInfo.InvariantCulture, $"{(offset < TimeSpan.Zero ? '-' : '+')}{minutes / 60:00}:{minutes % 60:00}");
    }

    private static async Task<HashSet<string>> ColumnsAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await foreach (var row in RowsAsync(connection, sql, cancellationToken).ConfigureAwait(false))
        {
            names.Add(row.GetString(0));
        }

        return names;
    }

    // Every text handed in is one of the literals of this class.
    private static async IAsyncEnumerable<SqliteDataReader> RowsAsync(SqliteConnection connection, string sql, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            yield return reader;
        }
    }

    private sealed class Working(string? text)
    {
        public string? Text { get; } = text;

        public long Hosts { get; set; }

        public long OwnFiles { get; set; }

        public List<ZoneTextReach> Parsed { get; } = [];
    }
}
