using System.Text;
using System.Text.Json;

namespace Urlog.Core.Metadata;

/// <summary>
/// What the counts of a committed parse say about how well the file was read (design record, "A file that was
/// mostly rejected"). The three flags are derived on every read from the file record and are never stored, so a
/// change of a threshold reaches every file at once. They judge a parse; the file's state stays <c>parsed</c>.
/// </summary>
public static class ParseQuality
{
    /// <summary>From this share of rejected rows the source did not understand the file.</summary>
    public const int NotUnderstoodPercent = 50;

    /// <summary>From this share of rejected rows, below <see cref="NotUnderstoodPercent"/>, a file's rejects want a look.</summary>
    public const int RejectsHighPercent = 1;

    /// <summary>Rejected rows a file needs before <see cref="RejectsHighPercent"/> counts: 1 % of a short file is one odd line.</summary>
    public const long RejectsHighMinRows = 100;

    /// <summary>
    /// From this many rejected rows a file's rejects want a look whatever their share: under 1 % of a file of
    /// millions of lines is thousands of lines nobody was told about.
    /// </summary>
    public const long RejectsHighAlwaysRows = 1000;

    /// <summary>From this share of rows dated from the file's own time, the times of the file were not read from its lines.</summary>
    public const int TimeFromFilePercent = 50;

    public const string NotUnderstoodFlag = "not_understood";

    public const string RejectsHighFlag = "rejects_high";

    public const string TimeFromFileFlag = "time_from_file";

    public static bool NotUnderstood(long rows, long rejects) => rows > 0 && rejects * 100 >= rows * NotUnderstoodPercent;

    /// <summary>The lower of the two levels: a file carries one of them, never both.</summary>
    public static bool RejectsHigh(long rows, long rejects) =>
        (rejects >= RejectsHighAlwaysRows || (rejects >= RejectsHighMinRows && rejects * 100 >= rows * RejectsHighPercent)) && !NotUnderstood(rows, rejects);

    /// <param name="timeFromFileRows">Null for a parse committed before the count was kept: no statement either way.</param>
    public static bool TimeFromFile(long rows, long? timeFromFileRows) =>
        timeFromFileRows is { } n && rows > 0 && n * 100 >= rows * TimeFromFilePercent;

    /// <summary>The reasons as the file row keeps them: one JSON object, names in ordinal order, so equal counts give equal text.</summary>
    public static string ReasonsJson(IReadOnlyDictionary<string, long> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            json.WriteStartObject();
            foreach (var (reason, rows) in reasons.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                json.WriteNumber(reason, rows);
            }

            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>The stored reasons, names in ordinal order; null when the file row has none or its text is not what <see cref="ReasonsJson"/> writes.</summary>
    public static IReadOnlyDictionary<string, long>? Reasons(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var reasons = new SortedDictionary<string, long>(StringComparer.Ordinal);
            foreach (var member in document.RootElement.EnumerateObject())
            {
                if (member.Value.ValueKind != JsonValueKind.Number || !member.Value.TryGetInt64(out var rows))
                {
                    return null;
                }

                reasons[member.Name] = rows;
            }

            return reasons;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
