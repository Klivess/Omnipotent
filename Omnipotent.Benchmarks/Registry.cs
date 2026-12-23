namespace Omnipotent.Benchmarks;

/// <summary>Every benchmark, in the order it runs. Names are "area/store/operation".</summary>
public static class Registry
{
    public static readonly IReadOnlyList<Func<IBenchmark>> All =
    [
        () => new FileReadBenchmark(4 * 1024),
        () => new FileReadBenchmark(1024 * 1024),
        () => new FileWriteBenchmark(),
        () => new FileWriteBurstBenchmark(),
        () => new CodebaseIndexRefreshBenchmark(),
        () => new VectorIndexDueBenchmark(),
        () => new VectorReassignBenchmark(),
    ];
}
