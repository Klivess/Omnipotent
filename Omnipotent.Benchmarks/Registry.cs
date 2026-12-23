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
        () => new TokenUsageLastHourBenchmark(),
        () => new TokenUsageLastHourBenchmark(fresh: true),
        () => new TokenUsageLastHourBenchmark(fresh: true, all: true),
        () => new RuntimeStateGetBenchmark(),
        () => new ObservableListBenchmark(),
        () => new KliveRAGVectorBenchmark(),
        () => new KliveRAGVectorOneSourceBenchmark(),
        () => new KliveRAGLexicalBenchmark(),
        () => new KliveRAGLexicalExcludingBenchmark(),
        () => new KliveRAGLexicalOneSourceBenchmark(),
        () => new KliveRAGVectorRareSourceBenchmark(),
        () => new KliveRAGLexicalRareSourceBenchmark(),
        () => new EventLogRangeBenchmark(24),
        () => new EventLogRangeBenchmark(1000),
        () => new EventLogWakeRecoveryBenchmark(),
        () => new StewardFileListBenchmark(),
        () => new StewardFileWriteBenchmark(),
        () => new StewardFileConcurrentStatBenchmark(),
        () => new StewardArtifactDegradedLookupBenchmark(),
        () => new ExploreEnginePassBenchmark(),
        () => new OverviewPassBenchmark(),
        () => new MediaVisualSweepBenchmark(),
        () => new MediaVisualFewImagesSweepBenchmark(),
        () => new LinksScanBenchmark(),
        () => new LlmContentPruneBenchmark(),
        () => new RollupIdleDrainBenchmark(),
        () => new OmniBloxOverviewBenchmark(),
        () => new LogMessageBenchmark(),
        () => new RuntimeSamplerBenchmark(),
        () => new V3IdleKernelPassBenchmark(),
        () => new V3EmptyLeaseBenchmark(),
        () => new V3JobStartBenchmark(told: true),
        () => new V3JobStartBenchmark(told: false),
    ];
}
