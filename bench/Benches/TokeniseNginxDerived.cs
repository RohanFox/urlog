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
/// Same shape as <see cref="TokeniseNginx"/> on the site-layout fixture: <c>combined</c> with one token added
/// behind the address, which no built-in layout fits. The real <see cref="NginxSource"/> derives the layout per
/// chunk and reads every line with the table-driven walk, so this is the cost of a derived or a given layout
/// against the unrolled scan of <c>combined</c>. Must stay at 0 B/row. Reported and listed as ungated until a
/// baseline is taken for it.
/// </summary>
public class TokeniseNginxDerived
{
    private byte[] _data = [];
    private NginxSource _source = new();
    private NullBatchWriter _writer = new();
    private ParseContext _ctx = new();

    [GlobalSetup]
    public void Setup()
    {
        _data = File.ReadAllBytes(FixtureStore.NginxSite1G().Path);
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
        var meta = FixtureStore.NginxSite1G();
        return new Workload(meta.Bytes, meta.Lines);
    }
}
