using System.Security.Cryptography;
using Urlog.Core.Detection;
using Urlog.Core.Intake;
using Urlog.Core.Metadata;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Urlog.Metadata.Tests;

/// <summary>
/// The listing of stored zone texts names an offset an earlier version misread and the parsed files it reaches,
/// and reading it changes no byte: not of the metadata file, not of the two files SQLite keeps beside it.
/// </summary>
public sealed class ZoneTextReportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryStoredTextIsListedWithWhatItIsReadAsAndWhatItReaches()
    {
        await using var temp = await TempDb.CreateAsync();
        await SeedAsync(temp);

        var report = await ZoneTextReport.ReadAsync(temp.Path, Ct);

        var byText = report.Entries.ToDictionary(e => e.Text ?? "(none)", StringComparer.Ordinal);
        Assert.Equal(["(none)", "+02:00", "+15:00", "+2", "+530", "Mars/Olympus", "UTC"], byText.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(ZoneTextKind.MisreadOffset, byText["+2"].Kind);
        Assert.Equal(ZoneTextKind.MisreadOffset, byText["+530"].Kind);
        Assert.Equal(ZoneTextKind.Offset, byText["+02:00"].Kind);
        Assert.Equal(ZoneTextKind.StoredOnly, byText["+15:00"].Kind);
        Assert.Equal((ZoneTextKind.Named, false), (byText["Mars/Olympus"].Kind, byText["Mars/Olympus"].Known));
        Assert.Equal(2, report.Misread);

        // The host under +2: one nginx file with rejected lines, one syslog file. The received file is not counted.
        Assert.Equal((1L, 0L), (byText["+2"].Hosts, byText["+2"].OwnFiles));
        Assert.Equal([new ZoneTextReach("nginx", 1, 1), new ZoneTextReach("syslog", 1, 0)], byText["+2"].Parsed.ToArray());
        // A file's own text decides before its host's.
        Assert.Equal((0L, 1L), (byText["+530"].Hosts, byText["+530"].OwnFiles));
        Assert.Equal([new ZoneTextReach("generic", 1, 0)], byText["+530"].Parsed.ToArray());
        Assert.Equal([new ZoneTextReach("syslog", 1, 0)], byText["(none)"].Parsed.ToArray());

        var lines = report.ToLines().ToList();
        Assert.Contains(lines, l => l.StartsWith("+2 ", StringComparison.Ordinal) && l.Contains("MISREAD BEFORE: was read as +48 hours, is read as +02:00", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("+530 ", StringComparison.Ordinal) && l.Contains("was read as +12720 hours, is read as +05:30", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("+15:00 ", StringComparison.Ordinal) && l.Contains("still read as 15 hours, refused as a new zone", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.Contains("nginx 1 (1 with rejected lines), syslog 1", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("2 stored offset(s) were misread", StringComparison.Ordinal));
        Assert.Contains("one change per file", lines[^1], StringComparison.Ordinal);
        // Texts, kinds and counts: no name of a file or a host.
        Assert.DoesNotContain(lines, l => l.Contains("web-", StringComparison.Ordinal) || l.Contains(".log", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReadingTheListingChangesNoByteOfTheFileOrOfTheFilesBesideIt()
    {
        await using var temp = await TempDb.CreateAsync();
        await SeedAsync(temp);
        SqliteConnection.ClearAllPools();

        // No other connection: whatever SQLite keeps beside the file is as the last writer left it.
        var closed = Snapshot(temp.Path);
        var alone = await ZoneTextReport.ReadAsync(temp.Path, Ct);
        SqliteConnection.ClearAllPools();
        Assert.Equal(closed, Snapshot(temp.Path));

        // A second connection holds the file open with rows not yet in the main file, as a running backend does.
        await using var held = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = temp.Path, Pooling = false }.ToString());
        await held.OpenAsync(Ct);
        await using (var write = held.CreateCommand())
        {
            write.CommandText = "PRAGMA wal_autocheckpoint=0; UPDATE hosts SET timezone = '-5' WHERE timezone = '+15:00'";
            await write.ExecuteNonQueryAsync(Ct);
        }

        // The -shm file is the lock table the connections of a file share: a reader marks its place in it, as
        // every reader of a file in this mode does, so only its presence and size are compared. The data is in
        // the other two files.
        var open = Snapshot(temp.Path, hashShared: false);
        Assert.DoesNotContain("absent", open, StringComparison.Ordinal);
        var beside = await ZoneTextReport.ReadAsync(temp.Path, Ct);
        Assert.Equal(open, Snapshot(temp.Path, hashShared: false));

        // A rollback journal beside the file is read past, too.
        await held.DisposeAsync();
        SqliteConnection.ClearAllPools();
        await File.WriteAllBytesAsync(temp.Path + "-journal", [], Ct);
        Assert.Equal(beside.Entries.Count, (await ZoneTextReport.ReadAsync(temp.Path, Ct)).Entries.Count);

        Assert.Contains(alone.Entries, e => e.Text == "+15:00");
        Assert.Contains(beside.Entries, e => e.Text == "-5" && e.Kind == ZoneTextKind.MisreadOffset);
        Assert.DoesNotContain(beside.Entries, e => e.Text == "+15:00");
    }

    [Fact]
    public async Task AFileWithoutZoneColumnsIsRefusedAndOneFromBeforeTheSourceWasRecordedIsCountedWithoutIt()
    {
        var directory = Directory.CreateTempSubdirectory("urlog-zones-");
        try
        {
            var none = Path.Combine(directory.FullName, "other.db");
            await ExecuteAsync(none, "CREATE TABLE hosts (id INTEGER PRIMARY KEY, name TEXT); CREATE TABLE files (id INTEGER PRIMARY KEY)");
            var refused = await Assert.ThrowsAsync<InvalidDataException>(() => ZoneTextReport.ReadAsync(none, Ct));
            Assert.Contains("no zone columns", refused.Message, StringComparison.Ordinal);

            var early = Path.Combine(directory.FullName, "early.db");
            await ExecuteAsync(early,
                "CREATE TABLE hosts (id INTEGER PRIMARY KEY, timezone TEXT NOT NULL); CREATE TABLE files (id INTEGER PRIMARY KEY, host_id INTEGER, timezone TEXT, state TEXT NOT NULL);" +
                "INSERT INTO hosts VALUES (1, '+0200'); INSERT INTO files VALUES (1, 1, NULL, 'parsed'), (2, 1, NULL, 'received')");
            var report = await ZoneTextReport.ReadAsync(early, Ct);
            var entry = Assert.Single(report.Entries);
            Assert.Equal(("+0200", ZoneTextKind.MisreadOffset, 1L), (entry.Text, entry.Kind, entry.Hosts));
            Assert.Equal([new ZoneTextReach("source not recorded", 1, 0)], entry.Parsed.ToArray());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            directory.Delete(recursive: true);
        }
    }

    private static async Task SeedAsync(TempDb temp)
    {
        await using var db = temp.Open();
        var owner = await TempDb.AddUserAsync(db);
        var @case = await TempDb.AddCaseAsync(db, owner);
        var now = DateTime.UtcNow;
        Host Host(string name, string zone) => new() { CaseId = @case.Id, Name = name, Timezone = zone, TimezoneAssumed = false, CreatedAt = now };
        var misread = Host("web-01", "+2");
        var full = Host("web-02", "+02:00");
        var kept = Host("web-03", "+15:00");
        var unknown = Host("web-04", "Mars/Olympus");
        var utc = Host("web-05", "UTC");
        db.Hosts.AddRange(misread, full, kept, unknown, utc);
        await db.SaveChangesAsync(Ct);

        var n = 0;
        EvidenceFile File(string name, string source, long? hostId, FileState state, long rejects = 0, string? zone = null)
        {
            var file = TempDb.NewFile(@case.Id, "content " + n++, name);
            file.HostId = hostId;
            file.DetectedKind = FileKind.Log;
            file.DetectedSource = source;
            file.ParsedSource = state == FileState.Parsed ? source : null;
            file.State = state;
            file.RejectCount = rejects;
            file.Timezone = zone;
            return file;
        }

        db.Files.AddRange(
            File("access.log", "nginx", misread.Id, FileState.Parsed, rejects: 3),
            File("messages.log", "syslog", misread.Id, FileState.Parsed),
            File("waiting.log", "syslog", misread.Id, FileState.Received),
            File("app.log", "generic", full.Id, FileState.Parsed, zone: "+530"),
            File("secure.log", "syslog", null, FileState.Parsed));
        await db.SaveChangesAsync(Ct);
    }

    /// <summary>The metadata file and the two files SQLite keeps beside it: which exist, and a hash of each.</summary>
    private static string Snapshot(string path, bool hashShared = true) =>
        string.Join("; ", new[] { string.Empty, "-wal", "-shm" }.Select(suffix =>
        {
            var file = path + suffix;
            if (!File.Exists(file))
            {
                return $"{suffix}: absent";
            }

            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return suffix == "-shm" && !hashShared ? $"{suffix}: {stream.Length} bytes" : $"{suffix}: {stream.Length} bytes {Convert.ToHexStringLower(SHA256.HashData(stream))}";
        }));

    private static async Task ExecuteAsync(string path, string sql)
    {
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }
}
