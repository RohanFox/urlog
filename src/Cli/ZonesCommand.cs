using Microsoft.Data.Sqlite;
using Urlog.Core.Metadata;

namespace Urlog.Cli;

/// <summary>
/// <c>urlog zones --db &lt;metadata.db&gt;</c>: every distinct zone text stored on a host or a file, what it is read
/// as, and how many parsed files it reaches (<see cref="ZoneTextReport"/>). It only reads: the file is opened
/// read-only, no event store is contacted, and the command is not checked for a store identity. It prints zone
/// texts, kinds and counts, never a file name or a host name.
/// Exit 0, also when misread offsets are found; 2 when the file cannot be read.
/// </summary>
internal static class ZonesCommand
{
    public static async Task<int> RunAsync(CliArgs args, CancellationToken ct)
    {
        var path = VerifyAuditCommand.MetadataPath(args);
        ZoneTextReport report;
        try
        {
            report = await ZoneTextReport.ReadAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is SqliteException or InvalidDataException)
        {
            throw new CliException($"cannot read {path}: {e.Message}");
        }

        Console.WriteLine($"metadata  {path}");
        Console.WriteLine("read only: no event store was contacted and nothing was written");
        foreach (var line in report.ToLines())
        {
            Console.WriteLine(line);
        }

        return 0;
    }
}
