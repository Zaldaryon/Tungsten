using Newtonsoft.Json;

namespace Tungsten;

public class TungstenConfig
{
    // Optimization toggles
    public bool EnableEntityListReuse { get; set; } = true;
    public bool EnableBlockListReuse { get; set; } = true;
    public bool EnableGetDropsListReuse { get; set; } = true;
    public bool EnableEventManagerListReuse { get; set; } = true;
    public bool EnableChunkLoadingOptimization { get; set; } = true;
    public bool EnableChunkUnloadingOptimization { get; set; } = true;
    public bool EnableEntitySimulationOptimization { get; set; } = true;
    public bool EnableCookingContainerOptimization { get; set; } = true;
    public bool EnableContainerOptimization { get; set; } = true;
    public bool EnableGridRecipeOptimization { get; set; } = true;
    public bool EnablePropickReadingOptimization { get; set; } = true;

    // Migration: old config field name → new field
    [JsonProperty("EnableDepositGeneratorOptimization")]
    private bool? _legacyDepositGenerator { set { if (value.HasValue) EnablePropickReadingOptimization = value.Value; } }

    public bool EnableSendPlayerEntityDeathsOptimization { get; set; } = true;
    public bool EnablePlaceholderOptimization { get; set; } = true;
    public bool EnableWildcardFastMatchOptimization { get; set; } = true;

    // New optimizations (v1.3.0)
    public bool EnableEntityDespawnPacketOptimization { get; set; } = true;
    public bool EnableRecipeBaseLinqOptimization { get; set; } = true;

    // New optimizations (v1.4.0)
    public bool EnableBroadcastLinqOptimization { get; set; } = true;
    public bool EnableBulkEntityAttributesPacketOptimization { get; set; } = true;
    public bool EnableClassRegistryFrozenOptimization { get; set; } = true;
    public bool EnableGetPlayersAroundOptimization { get; set; } = true;

    // WorldGen optimizations (v1.4.0)
    public bool EnableGenTerraZeroAllocOptimization { get; set; } = true;
    public bool EnableGenTerraBitArrayOptimization { get; set; } = true;
    public bool EnableGenTerraNativeNoiseOptimization { get; set; } = true;

    // Advanced GC Optimizations (v1.9.2) - Prioritize GC performance over RAM
    public bool EnablePhysicsManagerListOptimization { get; set; } = true;
    public bool EnablePhysicsManagerMethodListOptimization { get; set; } = true;
    public bool EnableServerMainLinqOptimization { get; set; } = true;

    // Memory Management (v1.10.0)

    public bool EnableAdvancedMonitoring { get; set; } = false;
    public bool EnableCapacityTrimming { get; set; } = true;

    public bool EnableThreadLocalLifecycleReset { get; set; } = true;

    public bool EnableReusableCollectionPoolConcurrentOptimization { get; set; } = true;

    public bool EnableReusableCollectionPoolConstructorCacheOptimization { get; set; } = true;

    public bool EnableUnifiedRuntimeCircuitBreaker { get; set; } = true;

    public bool EnableIlSignatureManifestValidation { get; set; } = true;

    public bool EnableBenchmarkHarness { get; set; } = false;

    public string BenchmarkProfile { get; set; } = "default";

    public string BenchmarkVariant { get; set; } = "A";

    public int BenchmarkSessionDurationSeconds { get; set; } = 600;

    public int BenchmarkSampleIntervalMs { get; set; } = 5000;

    public int ObjectPoolMaxSize { get; set; } = 32;

    public int ObjectPoolShrinkIntervalSeconds { get; set; } = 60;

    public int TargetCollectionCapacity { get; set; } = 200;

    public int TrimCheckInterval { get; set; } = 5000;

    public bool EnableFrameProfiler { get; set; } = false;

    public int FrameProfilerSlowTickThreshold { get; set; } = 40;
}
