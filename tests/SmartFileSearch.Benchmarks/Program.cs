using BenchmarkDotNet.Running;
using SmartFileSearch.Benchmarks;

BenchmarkSwitcher.FromTypes([typeof(BootstrapBenchmark)]).Run(args);
