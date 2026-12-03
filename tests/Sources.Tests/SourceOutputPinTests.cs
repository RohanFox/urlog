using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Urlog.Core.Sources;
using Urlog.Sources.Nginx;

namespace Urlog.Sources.Tests;

/// <summary>
/// A source's version says what wrote a file's rows, so it has to go up whenever the rows a source writes change.
/// <c>fixtures/source-outputs.tsv</c> records, for every fixture of every registered source, the version, a hash of
/// the fixture and a hash of the rows the source writes for it. A fixture that is the same bytes and gives other
/// rows under the same version fails here, and the explicit test that writes the record refuses it too: raise
/// <see cref="SourceInfo.Version"/> first, then write the record again
/// (<c>dotnet test tests/Sources.Tests -- --filter-method '*WriteTheRecordOfSourceOutputs' --explicit only</c>).
/// A line of the record is never edited by hand.
/// </summary>
public sealed class SourceOutputPinTests
{
    private const string RecordName = "source-outputs.tsv";
    private const string Header = "# source\tversion\tfixture\tfixture_sha256\toutput_sha256";

    // One context for every fixture: a +02:00 clock, the year 2026, a file last written on 2 March.
    private static readonly TimeSpan Zone = TimeSpan.FromHours(2);
    private const int Year = 2026;
    private static readonly DateTime FileTime = new(2026, 3, 2, 8, 0, 0, DateTimeKind.Utc);

    // A fixture with a file of this extension beside it is parsed with that file's text as the option.
    private static readonly Dictionary<string, (string Extension, string Option)> SiblingOptions = new(StringComparer.Ordinal)
    {
        ["nginx"] = (".format", NginxSource.LogFormatOption),
    };

    private static string RecordPath => Path.Combine(Fixtures.Root, "fixtures", RecordName);

    [Fact]
    public async Task EveryFixtureGivesTheRecordedOutputUnderTheRecordedVersion()
    {
        Assert.True(File.Exists(RecordPath), $"fixtures/{RecordName} is missing: write it with the explicit test of this class");
        var recorded = Read(File.ReadAllText(RecordPath, Encoding.UTF8));
        var current = await CurrentAsync();

        var problems = Compare(recorded, current);
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    [Fact]
    public void EveryRegisteredSourceHasAFixtureInTheRecord()
    {
        var recorded = Read(File.ReadAllText(RecordPath, Encoding.UTF8));
        foreach (var registration in LogSourceRegistry.Registrations)
        {
            Assert.Contains(recorded, r => r.Source == registration.Id);
        }
    }

    [Fact]
    public void AChangedOutputOfTheSameFixtureUnderTheSameVersionIsRefused()
    {
        var was = new Entry("nginx", 3, "nginx/sample.log", "aa", "11");

        Assert.Empty(Compare([was], [was]));

        var sameVersion = Assert.Single(Compare([was], [was with { Output = "22" }]));
        Assert.Contains("raise the version of nginx above 3", sameVersion, StringComparison.Ordinal);
        Assert.True(MustRaiseVersion([was], [was with { Output = "22" }]));

        // With the version raised the record is only out of date, and writing it again is allowed.
        var raised = Assert.Single(Compare([was], [was with { Output = "22", Version = 4 }]));
        Assert.Contains("write the record again", raised, StringComparison.Ordinal);
        Assert.False(MustRaiseVersion([was], [was with { Output = "22", Version = 4 }]));

        // A fixture that changed says nothing about the source: its rows may differ under the same version.
        Assert.False(MustRaiseVersion([was], [was with { Fixture = "bb", Output = "22" }]));
        Assert.Single(Compare([was], [was with { Fixture = "bb", Output = "22" }]));

        // A version never goes down, and a fixture never leaves or joins without the record saying so.
        Assert.Contains("below the recorded 3", Assert.Single(Compare([was], [was with { Version = 2 }])), StringComparison.Ordinal);
        Assert.Single(Compare([was], []));
        Assert.Single(Compare([], [was]));
    }

    [Fact(Explicit = true)]
    public async Task WriteTheRecordOfSourceOutputs()
    {
        var current = await CurrentAsync();
        if (File.Exists(RecordPath))
        {
            var recorded = Read(File.ReadAllText(RecordPath, Encoding.UTF8));
            Assert.False(MustRaiseVersion(recorded, current), "not written:\n" + string.Join('\n', Compare(recorded, current)));
        }

        var text = new StringBuilder(Header).Append('\n');
        foreach (var e in current)
        {
            text.Append(CultureInfo.InvariantCulture, $"{e.Source}\t{e.Version}\t{e.Path}\t{e.Fixture}\t{e.Output}\n");
        }

        File.WriteAllText(RecordPath, text.ToString(), new UTF8Encoding(false));
    }

    private static bool MustRaiseVersion(IReadOnlyList<Entry> recorded, IReadOnlyList<Entry> current)
    {
        var was = recorded.ToDictionary(e => e.Path, StringComparer.Ordinal);
        return current.Any(now => was.TryGetValue(now.Path, out var before)
            && (now.Version < before.Version || (now.Version == before.Version && now.Fixture == before.Fixture && now.Output != before.Output)));
    }

    private static List<string> Compare(IReadOnlyList<Entry> recorded, IReadOnlyList<Entry> current)
    {
        var problems = new List<string>();
        var was = recorded.ToDictionary(e => e.Path, StringComparer.Ordinal);
        foreach (var now in current)
        {
            if (!was.Remove(now.Path, out var before))
            {
                problems.Add($"fixtures/{now.Path} is not in fixtures/{RecordName}: write the record again");
            }
            else if (now.Version < before.Version)
            {
                problems.Add($"{now.Source} is at version {now.Version}, below the recorded {before.Version}: a version never goes down");
            }
            else if (now.Version == before.Version && now.Fixture == before.Fixture && now.Output != before.Output)
            {
                problems.Add($"{now.Source} writes other rows for fixtures/{now.Path} than version {before.Version} did: raise the version of {now.Source} above {before.Version} (SourceInfo.Version), then write the record again");
            }
            else if (now != before)
            {
                problems.Add($"fixtures/{now.Path} or the version of {now.Source} changed since fixtures/{RecordName} was written: write the record again");
            }
        }

        problems.AddRange(was.Keys.Order(StringComparer.Ordinal).Select(path => $"fixtures/{path} is in fixtures/{RecordName} and no longer a fixture: write the record again"));
        return problems;
    }

    private static async Task<List<Entry>> CurrentAsync()
    {
        var entries = new List<Entry>();
        foreach (var registration in LogSourceRegistry.Registrations.OrderBy(r => r.Id, StringComparer.Ordinal))
        {
            var directory = Path.Combine(Fixtures.Root, "fixtures", registration.Id);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            SiblingOptions.TryGetValue(registration.Id, out var sibling);
            foreach (var path in Directory.GetFiles(directory, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var extension = Path.GetExtension(path);
                if (extension is ".jsonl" or ".md" || (sibling.Extension is not null && extension == sibling.Extension))
                {
                    continue;
                }

                var fixture = await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken);
                Dictionary<string, string>? options = null;
                var optionFile = sibling.Extension is null ? null : Path.ChangeExtension(path, sibling.Extension);
                if (optionFile is not null && File.Exists(optionFile))
                {
                    var option = await File.ReadAllBytesAsync(optionFile, TestContext.Current.CancellationToken);
                    options = new Dictionary<string, string> { [sibling.Option] = Encoding.UTF8.GetString(option).Trim() };
                    fixture = [.. fixture, .. option];
                }

                var source = registration.Factory();
                var output = await Fixtures.OutputDigestAsync(source, path, options, Zone, Year, FileTime);
                var name = Path.GetRelativePath(Path.Combine(Fixtures.Root, "fixtures"), path).Replace(Path.DirectorySeparatorChar, '/');
                entries.Add(new Entry(registration.Id, source.Info.Version, name, Convert.ToHexStringLower(SHA256.HashData(fixture)), output));
            }
        }

        return entries;
    }

    private static List<Entry> Read(string text)
    {
        var entries = new List<Entry>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#'))
            {
                continue;
            }

            var cells = line.Split('\t');
            Assert.True(cells.Length == 5, $"fixtures/{RecordName}: not five cells: {line}");
            entries.Add(new Entry(cells[0], int.Parse(cells[1], CultureInfo.InvariantCulture), cells[2], cells[3], cells[4]));
        }

        return entries;
    }

    private sealed record Entry(string Source, int Version, string Path, string Fixture, string Output);
}
