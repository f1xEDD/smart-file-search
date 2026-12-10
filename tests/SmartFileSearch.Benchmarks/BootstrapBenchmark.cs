using BenchmarkDotNet.Attributes;

namespace SmartFileSearch.Benchmarks;

public class BootstrapBenchmark
{
    private readonly Version _runtimeVersion = Environment.Version;

    [Benchmark]
    public int ReadRuntimeMajorVersion() => _runtimeVersion.Major;
}
