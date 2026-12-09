using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Parameters;
using Urlog.Bench.Fixtures;
using Urlog.Bench.Reporting;
using Urlog.Bench.Stub;
using Urlog.Core.Pipeline;
using Urlog.Core.Sources;
using Urlog.Sources.Iis;

namespace Urlog.Bench.Benches;

/// <summary>
/// Same shape as <see cref="TokeniseNginx"/> on the IIS W3C fixture: the whole 1 GiB in memory, 64 MB chunks cut by
/// the source's own framing, single thread, through the real <c>IBatchWriter</c> contract into a
/// <see cref="NullBatchWriter"/>. The real <see cref="IisSource"/>: the 50 MB/s/core gate for IIS. Must stay at
/// 0 B/row. Reported and listed as ungated until a baseline is taken for it.
/// </summary>
public class TokeniseIis
{
    private byte[] _data = [];
    private IisSource _source = new();
    private NullBatchWriter _writer = new();
    private ParseContext _ctx = new();

    [GlobalSetup]
    public void Setup()
    {
        _data = File.ReadAllBytes(FixtureStore.Iis1G().Path);
        _source = new IisSource();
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
        var meta = FixtureStore.Iis1G();
        return new Workload(meta.Bytes, meta.Lines);
    }
}
