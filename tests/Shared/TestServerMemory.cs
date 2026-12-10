using System.Text;

namespace Urlog.Tests.Shared;

/// <summary>
/// The memory ceiling of every ClickHouse server a test fixture starts: a fixed 4 GiB, which the server reports
/// and keeps for as long as it runs.
/// <para>
/// A server has two ways to end up under a ceiling it was given. At start it takes the smaller of
/// <c>max_server_memory_usage</c> and <c>max_server_memory_usage_to_ram_ratio</c> of the machine's memory; the
/// deployment's ratio of 0.6 is replaced here by 0.9, so the fixed value is the smaller one on a machine with
/// more than 4.5 GiB. While it runs, its memory worker works the limit out again every 50 ms from what is free
/// on the whole machine at that moment (its own resident memory plus the available memory, times the ratio),
/// and a container without a memory limit of its own sees the memory of every other process. The test projects
/// start several servers at once and ingest beside them, and the free memory of a 12 GB machine falls under the
/// 4.5 GiB the ceiling needs for seconds at a time: servers then reported 3.7 to 4.0 GiB (measured, eight servers
/// started together), under a server that needs 3.1 GiB at its peak in the worker crash tests.
/// <c>memory_worker_dynamic_hard_limit</c> is therefore off for a test server, which leaves the value of the
/// start in force.
/// </para>
/// <para>
/// What this guarantees: the ceiling a test server enforces is <see cref="CeilingBytes"/> whatever else runs
/// beside it. What it does not: that the machine has that much memory free. A server that is allowed 4 GiB on
/// a machine that cannot give it is stopped by the system, not by its own limit.
/// </para>
/// A file of its own, read after the deployment's (the name sorts last), so nothing of the deployment's file
/// is repeated here and nothing in deploy/ changes.
/// </summary>
internal static class TestServerMemory
{
    /// <summary>4 GiB.</summary>
    public const long CeilingBytes = 4L << 30;

    /// <summary>Where the file goes in the server's configuration directory.</summary>
    public const string ContainerPath = "/etc/clickhouse-server/config.d/zz-test-memory.xml";

    public static string ConfigXml =>
        $"""
        <clickhouse>
            <max_server_memory_usage>{CeilingBytes}</max_server_memory_usage>
            <max_server_memory_usage_to_ram_ratio>0.9</max_server_memory_usage_to_ram_ratio>
            <memory_worker_dynamic_hard_limit>0</memory_worker_dynamic_hard_limit>
        </clickhouse>

        """;

    public static byte[] ConfigBytes => Encoding.UTF8.GetBytes(ConfigXml);
}
