using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Parameters;
using Urlog.Bench.Fixtures;
using Urlog.Bench.Reporting;
using Urlog.Bench.Stub;
using Urlog.Core.Pipeline;
using Urlog.Core.Sources;
using Urlog.Sources.Nginx;

namespace Urlog.Bench.Benches;

/// <summary>
/// Same shape as <see cref="TokeniseNginx"/> on the fixture whose lines carry a token behind the time, where
/// no layout has a field: the real <see cref="NginxSource"/> rejects every one, and <see cref="ParseContext.Reject(ReadOnlySpan{byte}, long, ReadOnlySpan{byte})"/>
/// reads its time with the fallback timestamp finder. The cost of a file a source does not understand. The reject
/// path is outside the throughput SLO: this entry is reported and listed as ungated in the baseline, never compared.
/// </summary>
public class TokeniseRejected
{
    private byte[] _data = [];
    private NginxSource _source = new();
    private NullBatchWriter _writer = new();
    private ParseContext _ctx = new();

    [GlobalSetup]
    public void Setup()
    {
        _data = File.ReadAllBytes(FixtureStore.NginxUnread1G().Path);
        _source = new NginxSource();
        _writer = new NullBatchWriter();
        _ctx = InMemoryChunks.Context("web-01", _writer);
    }

    [Benchmark]
    public long Parse()
    {
        var before = _writer.Rows;
        InMemoryChunks.Parse(_source, _data, _ctx, _writer);
        _writer.Flush();
        return _writer.Rows - before;
    }

    public static Workload WorkloadFor(ParameterInstances parameters)
    {
        var meta = FixtureStore.NginxUnread1G();
        return new Workload(meta.Bytes, meta.Lines);
    }
}
