using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Threading;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Server;
using Tungsten.Optimizations;

namespace Tungsten
{
    public class TungstenMod : ModSystem
    {
        public static TungstenMod Instance { get; private set; }
        public ICoreServerAPI Api { get; private set; }
        public EntityListReuseOptimizer EntityListOptimizer { get; private set; }
        public BlockListReuseOptimizer BlockListOptimizer { get; private set; }
        private FrameProfilerController frameProfiler;
        private TungstenConfig config;
        private readonly Lock configLock = new();
        private Harmony harmony;
        private TungstenMonitor monitor;
        private TungstenBenchmarkHarness benchmarkHarness;
        private LeakWatchdog leakWatchdog;
        private List<string> patchConflicts;

        public override bool ShouldLoad(EnumAppSide forSide)
        {
            return forSide == EnumAppSide.Server;
        }

        public override void StartServerSide(ICoreServerAPI api)
        {
            Instance = this;
            Api = api;

            config = api.LoadModConfig<TungstenConfig>("tungsten.json") ?? new TungstenConfig();
            frameProfiler = new FrameProfilerController(api);
            
            api.StoreModConfig(config, "tungsten.json");

            // v1.10.0: Update cached config values in ThreadLocalHelper for optimal performance
            ThreadLocalHelper.UpdateConfig(
                config.TargetCollectionCapacity,
                config.TrimCheckInterval,
                config.EnableCapacityTrimming,
                config.EnableThreadLocalLifecycleReset
            );
            ReusableCollectionPool.UpdateConfig(
                config.EnableReusableCollectionPoolConcurrentOptimization,
                config.EnableReusableCollectionPoolConstructorCacheOptimization
            );
            OptimizationRuntimeCircuitBreaker.UpdateConfig(config.EnableUnifiedRuntimeCircuitBreaker);

            // P1 safety: reset lifecycle state on startup. If this fails, force vanilla allocation fallback.
            if (config.EnableThreadLocalLifecycleReset)
            {
                if (!ThreadLocalHelper.TryResetDisposing())
                {
                    ThreadLocalHelper.ForceVanillaFallback("startup lifecycle reset failed");
                    Api.Logger.Warning("[Tungsten] [ThreadLocalLifecycleReset] Disabled in memory after startup failure; vanilla fallback mode enabled");
                }
            }

            // P2 safety: reset reusable-collection runtime state. If this fails, force vanilla allocation fallback.
            if (config.EnableReusableCollectionPoolConcurrentOptimization)
            {
                if (!ReusableCollectionPool.TryResetRuntimeState())
                {
                    ReusableCollectionPool.ForceVanillaFallback("startup runtime reset failed");
                    Api.Logger.Warning("[Tungsten] [ReusableCollectionPool] Concurrent optimization disabled in memory after startup failure; vanilla fallback mode enabled");
                }
            }

            // P3 safety: reset constructor-cache runtime state. If this fails, force Activator fallback.
            if (config.EnableReusableCollectionPoolConstructorCacheOptimization)
            {
                if (!ReusableCollectionPool.TryResetConstructorCacheState())
                {
                    ReusableCollectionPool.ForceConstructorCacheFallback("startup constructor-cache reset failed");
                    Api.Logger.Warning("[Tungsten] [ReusableCollectionPoolCtorCache] Constructor-cache optimization disabled in memory after startup failure; Activator fallback mode enabled");
                }
            }

            // P4 safety: reset global runtime circuit-breaker state.
            if (config.EnableUnifiedRuntimeCircuitBreaker)
            {
                if (!OptimizationRuntimeCircuitBreaker.TryResetState())
                {
                    OptimizationRuntimeCircuitBreaker.UpdateConfig(false);
                    Api.Logger.Warning("[Tungsten] [RuntimeCircuitBreaker] Disabled in memory after startup failure");
                }
            }

            // P9 safety: validate canonical IL signatures before patching (in-memory disables only; never mutates tungsten.json).
            OptimizationIlSignatureManifestValidator.ResetState();
            var ilResult = config.EnableIlSignatureManifestValidation
                ? OptimizationIlSignatureManifestValidator.ValidateAndApply(api, config)
                : new OptimizationIlSignatureManifestValidator.ValidationResult();

            OptimizationStartupStatus.Reset();
            void ConfigureOptimizationStatus(bool enabled, string property, int targetCount, params string[] circuitKeys)
            {
                OptimizationStartupStatus.Configure(
                    property,
                    enabled,
                    enabled && ilResult.IsDisabled(property),
                    targetCount,
                    circuitKeys);
            }

            ConfigureOptimizationStatus(config.EnableEntityListReuse, nameof(TungstenConfig.EnableEntityListReuse), 2, "ThreadLocalCollectionReuseCore");
            ConfigureOptimizationStatus(config.EnableBlockListReuse, nameof(TungstenConfig.EnableBlockListReuse), 1, "ThreadLocalCollectionReuseCore");
            ConfigureOptimizationStatus(config.EnableEventManagerListReuse, nameof(TungstenConfig.EnableEventManagerListReuse), 2, "EventManagerListOptimization", "ThreadLocalCollectionReuseCore");
            ConfigureOptimizationStatus(config.EnableChunkLoadingOptimization, nameof(TungstenConfig.EnableChunkLoadingOptimization), 2, "ThreadLocalCollectionReuseCore", "ReusableCollectionPoolConcurrentOptimization");
            ConfigureOptimizationStatus(config.EnableEntitySimulationOptimization, nameof(TungstenConfig.EnableEntitySimulationOptimization), 1, "ThreadLocalCollectionReuseCore");
            ConfigureOptimizationStatus(config.EnableSendPlayerEntityDeathsOptimization, nameof(TungstenConfig.EnableSendPlayerEntityDeathsOptimization), 1, "SendPlayerEntityDeathsOptimization", "ReusableCollectionPoolConcurrentOptimization");
            ConfigureOptimizationStatus(config.EnablePhysicsManagerMethodListOptimization, nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), 2, "ReusableCollectionPoolConcurrentOptimization");
            ConfigureOptimizationStatus(config.EnableServerMainLinqOptimization, nameof(TungstenConfig.EnableServerMainLinqOptimization), 1, "ServerMainLinqOptimization");
            ConfigureOptimizationStatus(config.EnablePlaceholderOptimization, nameof(TungstenConfig.EnablePlaceholderOptimization), 1, "PlaceholderOptimization");
            ConfigureOptimizationStatus(config.EnableEntityDespawnPacketOptimization, nameof(TungstenConfig.EnableEntityDespawnPacketOptimization), 1, "EntityDespawnPacketOptimization");
            ConfigureOptimizationStatus(config.EnableRecipeBaseLinqOptimization, nameof(TungstenConfig.EnableRecipeBaseLinqOptimization), 2, "RecipeBaseLinqOptimization");
            ConfigureOptimizationStatus(config.EnableBroadcastLinqOptimization, nameof(TungstenConfig.EnableBroadcastLinqOptimization), 2, "BroadcastLinqOptimization");
            ConfigureOptimizationStatus(config.EnableBulkEntityAttributesPacketOptimization, nameof(TungstenConfig.EnableBulkEntityAttributesPacketOptimization), 1, "BulkEntityAttributesPacketOptimization");
            ConfigureOptimizationStatus(config.EnableClassRegistryFrozenOptimization, nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), 1, "ClassRegistryFrozenOptimization");
            ConfigureOptimizationStatus(config.EnableGenTerraZeroAllocOptimization, nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), 2, "GenTerraZeroAllocOptimization");
            ConfigureOptimizationStatus(config.EnableGenTerraBitArrayOptimization, nameof(TungstenConfig.EnableGenTerraBitArrayOptimization), 2);
            ConfigureOptimizationStatus(config.EnableDbPruneOptimization, nameof(TungstenConfig.EnableDbPruneOptimization), 1, "DbPruneOptimization");
            ConfigureOptimizationStatus(config.EnableServerAssetsPacketCacheOptimization, nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization), 1, "ServerAssetsPacketCacheOptimization");
            ConfigureOptimizationStatus(config.EnableBlockEntityPacketOptimization, nameof(TungstenConfig.EnableBlockEntityPacketOptimization), 3, "BlockEntityPacketOptimization");

            benchmarkHarness = new TungstenBenchmarkHarness(api, () => config, OnBenchmarkHarnessFailure);
            if (config.EnableBenchmarkHarness)
            {
                if (!benchmarkHarness.TryStart())
                {
                    Api.Logger.Warning("[Tungsten] [BenchmarkHarness] Failed to start at boot; leaving inactive for this session");
                }
            }

            harmony = new Harmony("com.tungsten.optimizations");

            TungstenProfiler.Init();

            // Initialize advanced monitoring if enabled (v1.10.0)
            if (config.EnableAdvancedMonitoring)
            {
                monitor = new TungstenMonitor(api);
                monitor.StartAdvancedMonitoring();
            }

            // Stability: leak watchdog (on-demand via /tungsten health; periodic game-thread checks when EnableAdvancedMonitoring is on)
            leakWatchdog = new LeakWatchdog(api, enablePeriodicChecks: config.EnableAdvancedMonitoring);

            // Stability: patch conflict detection (deferred to RunGame so all mods are loaded)
            api.Event.ServerRunPhase(EnumServerRunPhase.RunGame, () =>
            {
                patchConflicts = PatchConflictDetector.Run(api);
            });

            // Optional FrameProfiler integration (vanilla profiler)
            if (config.EnableFrameProfiler)
            {
                if (!frameProfiler.Enable(config.FrameProfilerSlowTickThreshold))
                {
                    Api.Logger.Warning("[Tungsten] FrameProfiler enable requested but unavailable; leaving disabled");
                }
                else
                {
                    Api.Logger.Notification($"[Tungsten] FrameProfiler slow-tick logging enabled (threshold {config.FrameProfilerSlowTickThreshold} ms)");
                }
            }

            bool ShouldEnable(bool configFlag, string configProperty) => configFlag && !ilResult.IsDisabled(configProperty);

            if (ShouldEnable(config.EnableEntityListReuse, nameof(TungstenConfig.EnableEntityListReuse)))
            {
                try
                {
                    EntityListOptimizer = new EntityListReuseOptimizer(api);
                    EntityListOptimizer.ApplyPatches(harmony);                }
                catch (Exception ex)
                {
                    EntityListOptimizer?.CleanupOnFailure();
                    EntityListOptimizer = null;
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableEntityListReuse), ex.Message);
                    Api.Logger.Error("[Tungsten] [EntityListReuse] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableBlockListReuse, nameof(TungstenConfig.EnableBlockListReuse)))
            {
                try
                {
                    BlockListOptimizer = new BlockListReuseOptimizer(api);
                    BlockListOptimizer.ApplyPatches(harmony);                }
                catch (Exception ex)
                {
                    BlockListOptimizer?.CleanupOnFailure();
                    BlockListOptimizer = null;
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableBlockListReuse), ex.Message);
                    Api.Logger.Error("[Tungsten] [BlockListReuse] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableEventManagerListReuse, nameof(TungstenConfig.EnableEventManagerListReuse)))
            {
                try
                {
                    EventManagerListOptimizer.ApplyPatches(harmony);                }
                catch (Exception ex)
                {
                    EventManagerListOptimizer.CleanupOnFailure();
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableEventManagerListReuse), ex.Message);
                    Api.Logger.Error("[Tungsten] [EventManagerListReuse] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableChunkLoadingOptimization, nameof(TungstenConfig.EnableChunkLoadingOptimization)))
            {
                ChunkLoadingOptimizer chunkLoadingOptimizer = null;
                try
                {
                    chunkLoadingOptimizer = new ChunkLoadingOptimizer(api);
                    chunkLoadingOptimizer.ApplyPatches(harmony);                }
                catch (Exception ex)
                {
                    chunkLoadingOptimizer?.CleanupOnFailure();
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableChunkLoadingOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [ChunkLoadingOptimization] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableEntitySimulationOptimization, nameof(TungstenConfig.EnableEntitySimulationOptimization)))
            {
                if (EntityListReuseOptimizer.TickEntitiesPatched)
                {
                    OptimizationStartupStatus.MarkSkipped(
                        nameof(TungstenConfig.EnableEntitySimulationOptimization),
                        "TickEntities already patched by EntityListReuseOptimizer");
                    Api.Logger.Notification("[Tungsten] [EntitySimulationOptimization] Skipped - TickEntities already patched by EntityListReuseOptimizer");
                }
                else
                {
                    EntitySimulationOptimizer entitySimulationOptimizer = null;
                    try
                    {
                        entitySimulationOptimizer = new EntitySimulationOptimizer(api);
                        entitySimulationOptimizer.ApplyPatches(harmony);                }
                    catch (Exception ex)
                    {
                        entitySimulationOptimizer?.CleanupOnFailure();
                        OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableEntitySimulationOptimization), ex.Message);
                        Api.Logger.Error("[Tungsten] [EntitySimulationOptimization] " + ex.Message);
                    }
                }
            }

            if (ShouldEnable(config.EnableSendPlayerEntityDeathsOptimization, nameof(TungstenConfig.EnableSendPlayerEntityDeathsOptimization)))
            {
                SendPlayerEntityDeathsOptimizer sendPlayerEntityDeathsOptimizer = null;
                try
                {
                    sendPlayerEntityDeathsOptimizer = new SendPlayerEntityDeathsOptimizer(api);
                    sendPlayerEntityDeathsOptimizer.ApplyPatches(harmony);                }
                catch (Exception ex)
                {
                    sendPlayerEntityDeathsOptimizer?.CleanupOnFailure();
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableSendPlayerEntityDeathsOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [SendPlayerEntityDeathsOptimization] " + ex.Message);
                }
            }
            // Advanced GC Optimizations (v1.11.0)
            if (ShouldEnable(config.EnablePhysicsManagerMethodListOptimization, nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization)))
            {
                try
                {
                    PhysicsManagerMethodListOptimizer.Initialize(api, harmony);                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [PhysicsManagerMethodListOptimization] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableServerMainLinqOptimization, nameof(TungstenConfig.EnableServerMainLinqOptimization)))
            {
                try
                {
                    ServerMainLinqOptimizer.Initialize(api, harmony);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableServerMainLinqOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [ServerMainLinqOptimization] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnablePlaceholderOptimization, nameof(TungstenConfig.EnablePlaceholderOptimization)))
            {
                try
                {
                    PlaceholderOptimization.Initialize(api, harmony);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnablePlaceholderOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [PlaceholderOptimization] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableEntityDespawnPacketOptimization, nameof(TungstenConfig.EnableEntityDespawnPacketOptimization)))
            {
                try
                {
                    EntityDespawnPacketOptimizer.Initialize(api, harmony);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableEntityDespawnPacketOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [EntityDespawnPacketOptimization] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableRecipeBaseLinqOptimization, nameof(TungstenConfig.EnableRecipeBaseLinqOptimization)))
            {
                try
                {
                    RecipeBaseLinqOptimizer.Initialize(api, harmony);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableRecipeBaseLinqOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [RecipeBaseLinqOptimization] " + ex.Message);
                }
            }

            // v1.4.0: New optimizations
            if (ShouldEnable(config.EnableBroadcastLinqOptimization, nameof(TungstenConfig.EnableBroadcastLinqOptimization)))
            {
                try
                {
                    BroadcastLinqOptimizer.Initialize(api, harmony);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableBroadcastLinqOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [BroadcastLinqOptimization] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableBulkEntityAttributesPacketOptimization, nameof(TungstenConfig.EnableBulkEntityAttributesPacketOptimization)))
            {
                try
                {
                    BulkEntityAttributesPacketOptimizer.Initialize(api, harmony);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableBulkEntityAttributesPacketOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [BulkEntityAttributesPacketOptimization] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableClassRegistryFrozenOptimization, nameof(TungstenConfig.EnableClassRegistryFrozenOptimization)))
            {
                try
                {
                    ClassRegistryFrozenOptimizer.Initialize(api, harmony);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [ClassRegistryFrozenOptimization] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableGenTerraZeroAllocOptimization, nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization)))
            {
                try
                {
                    var genTerraOptimizer = new GenTerraZeroAllocOptimizer(api);
                    genTerraOptimizer.ApplyPatches(harmony);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [GenTerraZeroAlloc] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableGenTerraBitArrayOptimization, nameof(TungstenConfig.EnableGenTerraBitArrayOptimization)))
            {
                try
                {
                    var bitArrayOptimizer = new GenTerraBitArrayOptimizer(api);
                    bitArrayOptimizer.ApplyPatches(harmony);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableGenTerraBitArrayOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [GenTerraBitArray] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableDbPruneOptimization, nameof(TungstenConfig.EnableDbPruneOptimization)))
            {
                try
                {
                    DbPruneOptimizer.ApplyPatches(harmony, api);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableDbPruneOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [DbPrune] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableServerAssetsPacketCacheOptimization, nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization)))
            {
                try
                {
                    ServerAssetsPacketCacheOptimizer.ApplyPatches(harmony, api);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [ServerAssetsPacketCache] " + ex.Message);
                }
            }

            if (ShouldEnable(config.EnableBlockEntityPacketOptimization, nameof(TungstenConfig.EnableBlockEntityPacketOptimization)))
            {
                try
                {
                    BlockEntityPacketOptimizer.ApplyPatches(harmony, api);
                }
                catch (Exception ex)
                {
                    OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), ex.Message);
                    Api.Logger.Error("[Tungsten] [BlockEntityPacket] " + ex.Message);
                }
            }

            var tungstenCommand = new TungstenCommand(this, config);

            // Pre-warm all ThreadLocal instances to eliminate cold-start allocation burst
            int warmed = ThreadLocalRegistry.PreWarmAll();
            Api.Logger.Notification($"[Tungsten] Pre-warmed {warmed} ThreadLocal instances on main thread");

            // Register diagnostic modules
            Diagnostics.DiagRegistry.SetApi(api);
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagEntityListReuse());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagBlockListReuse());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagEventManagerListReuse());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagChunkLoading());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagEntitySimulation());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagSendPlayerEntityDeaths());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagPhysicsManagerMethodList());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagServerMainLinq());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagPlaceholder());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagEntityDespawnPacket());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagRecipeBaseLinq());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagBroadcastLinq());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagBulkEntityAttributesPacket());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagClassRegistryFrozen());
            Diagnostics.DiagRegistry.Register(new Diagnostics.DiagGenTerraZeroAlloc());
            api.Logger.Notification($"[Tungsten] Diagnostic modules registered: {Diagnostics.DiagRegistry.Count}");

            var onOff = new string[] { "on", "off" };
            api.ChatCommands.Create("tungsten")
                .WithDescription("Tungsten performance optimization controls")
                .RequiresPrivilege(Privilege.controlserver)
                .BeginSubCommand("all")
                    .WithDescription("Toggle all optimizations on/off (restart required)")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("stats")
                    .WithDescription("Show/toggle advanced monitoring statistics")
                    .WithArgs(api.ChatCommands.Parsers.OptionalWordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("reload")
                    .WithDescription("Reload config and apply runtime-safe settings")
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("diag")
                    .WithDescription("Diagnostic modules control")
                    .WithArgs(api.ChatCommands.Parsers.OptionalWord("target"), api.ChatCommands.Parsers.OptionalWord("action"))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("entitylistreuse")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("blocklistreuse")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("eventmanagerlistreuse")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("chunkloadingoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("entitysimulationoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("sendplayerentitydeathsoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("physicsmanagermethodlistoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("servermainlinqoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("placeholderoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("threadlocallifecyclereset")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("reusablecollectionpoolconcurrentoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("reusablecollectionpoolconstructorcacheoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("unifiedruntimecircuitbreaker")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("ilsignaturemanifestvalidation")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("benchmarkharness")
                    .WithDescription("Control A/B benchmark harness")
                    .WithArgs(api.ChatCommands.Parsers.OptionalWordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("frameprofiler")
                    .WithDescription("Control vanilla frame profiler integration")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff), api.ChatCommands.Parsers.OptionalInt("thresholdMs"))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("entitydespawnpacketoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("recipebaselinqoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("broadcastlinqoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("bulkentityattributespacketoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("classregistryfrozenoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("health")
                    .WithDescription("Show multi-mod patch conflicts and event handler counts")
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("manifest")
                    .WithDescription("Dump IL signature hashes to server log")
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("genterrazeroallocoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("genterrabitarrayoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("dbpruneoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("serverassetspacketcacheoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("blockentitypacketoptimization")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .BeginSubCommand("capacitytrimming")
                    .WithDescription("Trim oversized reusable collections (applied immediately)")
                    .WithArgs(api.ChatCommands.Parsers.WordRange("action", onOff))
                    .HandleWith(args => tungstenCommand.Execute(args))
                .EndSubCommand()
                .HandleWith(args => tungstenCommand.Execute(args));
            OptimizationStartupStatus.CompleteStartup();
            Api.Logger.Notification("[Tungsten] " + OptimizationStartupStatus.BuildSummary());
        }

        public override void Dispose()
        {
            Diagnostics.DiagRegistry.Dispose();
            OptimizationIlSignatureManifestValidator.ResetState();
            EntityListReuseOptimizer.ResetState();
            monitor?.Dispose();
            leakWatchdog?.Dispose();
            benchmarkHarness?.Dispose();
            frameProfiler?.Dispose();
            harmony?.UnpatchAll("com.tungsten.optimizations");

            // Notify ThreadLocalHelper and ReusableCollectionPool BEFORE clearing/disposing pools
            // so worker threads fall back to fresh allocations instead of racing with disposal
            ThreadLocalHelper.NotifyDisposing();

            // v1.10.2: Dispose all static optimizers to prevent memory leaks on reload
            PhysicsManagerMethodListOptimizer.Dispose();
            SendPlayerEntityDeathsOptimizer.Dispose();
            EventManagerListOptimizer.Dispose();
            ServerMainLinqOptimizer.Dispose();
            PlaceholderOptimization.Dispose();
            EntityDespawnPacketOptimizer.Dispose();
            RecipeBaseLinqOptimizer.Dispose();
            BroadcastLinqOptimizer.Dispose();
            BulkEntityAttributesPacketOptimizer.Dispose();
            ClassRegistryFrozenOptimizer.Dispose();
            GenTerraZeroAllocOptimizer.Dispose();
            DbPruneOptimizer.Dispose();
            ServerAssetsPacketCacheOptimizer.Dispose();
            BlockEntityPacketOptimizer.Dispose();

            // Dispose all ThreadLocal instances to prevent resource leaks (v1.10.0)
            int threadLocalCount = ThreadLocalRegistry.DisposeAll();
            Api?.Logger.Debug($"[Tungsten] Disposed {threadLocalCount} ThreadLocal instances");

            Api?.Logger.Debug("[Tungsten] Mod disposed");
            Instance = null;
        }

        public TungstenConfig GetConfig()
        {
            lock (configLock)
            {
                return config;
            }
        }

        public void ForceMonitorReport()
        {
            monitor?.ForceReport();
        }

        public List<string> GetPatchConflicts() => patchConflicts;
        public LeakWatchdog GetLeakWatchdog() => leakWatchdog;

        public void StartAdvancedMonitoring()
        {
            monitor?.StartAdvancedMonitoring();
            leakWatchdog?.SetPeriodicChecksEnabled(true);
        }

        public void StopAdvancedMonitoring()
        {
            monitor?.StopAdvancedMonitoring();
            leakWatchdog?.SetPeriodicChecksEnabled(false);
        }

        public TextCommandResult ToggleBenchmarkHarness(bool enable)
        {
            if (enable)
            {
                bool previous = config.EnableBenchmarkHarness;
                config.EnableBenchmarkHarness = true;

                if (benchmarkHarness == null)
                {
                    benchmarkHarness = new TungstenBenchmarkHarness(Api, () => config, OnBenchmarkHarnessFailure);
                }

                if (!benchmarkHarness.TryStart())
                {
                    config.EnableBenchmarkHarness = previous;
                    return TextCommandResult.Error("BenchmarkHarness failed to start and remains inactive (vanilla behavior preserved).");
                }

                Api.StoreModConfig(config, "tungsten.json");
                return TextCommandResult.Success("BenchmarkHarness enabled (applied immediately).");
            }

            config.EnableBenchmarkHarness = false;
            benchmarkHarness?.Stop("disabled by command");
            Api.StoreModConfig(config, "tungsten.json");
            return TextCommandResult.Success("BenchmarkHarness disabled (applied immediately).");
        }

        public string GetBenchmarkHarnessStatus()
        {
            return benchmarkHarness?.GetStatus() ?? "BenchmarkHarness: OFF";
        }

        public TextCommandResult ToggleFrameProfiler(string action, int? thresholdMs)
        {
            if (frameProfiler == null || !frameProfiler.Available)
            {
                return TextCommandResult.Error("FrameProfiler unavailable on this server (vanilla profiler not present).");
            }

            if (action == "on")
            {
                if (thresholdMs.HasValue && thresholdMs.Value > 0)
                {
                    config.FrameProfilerSlowTickThreshold = thresholdMs.Value;
                }

                config.EnableFrameProfiler = true;
                frameProfiler.Enable(config.FrameProfilerSlowTickThreshold);
                Api.StoreModConfig(config, "tungsten.json");
                return TextCommandResult.Success($"FrameProfiler slow-tick logging enabled (threshold {config.FrameProfilerSlowTickThreshold} ms).");
            }

            if (action == "off")
            {
                config.EnableFrameProfiler = false;
                frameProfiler.Disable();
                Api.StoreModConfig(config, "tungsten.json");
                return TextCommandResult.Success("FrameProfiler slow-tick logging disabled (vanilla settings restored).");
            }

            return TextCommandResult.Error("Usage: /tungsten frameprofiler [on|off] [thresholdMs]");
        }

        public string GetFrameProfilerStatus()
        {
            if (frameProfiler == null || !frameProfiler.Available)
                return "FrameProfiler: unavailable";

            return "FrameProfiler: " + frameProfiler.Status();
        }

        /// <summary>
        /// Hot-reload configuration from disk (v1.10.0).
        /// Memory management settings can be changed at runtime.
        /// Optimization toggles require server restart to take effect.
        /// </summary>
        public void ReloadConfig()
        {
            lock (configLock)
            {
                var oldConfig = config;
                config = Api.LoadModConfig<TungstenConfig>("tungsten.json") ?? new TungstenConfig();

                // v1.10.1: Update cached config values immediately (inside lock to prevent race)
                ThreadLocalHelper.UpdateConfig(
                    config.TargetCollectionCapacity,
                    config.TrimCheckInterval,
                    config.EnableCapacityTrimming,
                    config.EnableThreadLocalLifecycleReset
                );
                ReusableCollectionPool.UpdateConfig(
                    config.EnableReusableCollectionPoolConcurrentOptimization,
                    config.EnableReusableCollectionPoolConstructorCacheOptimization
                );
                OptimizationRuntimeCircuitBreaker.UpdateConfig(config.EnableUnifiedRuntimeCircuitBreaker);
                if (config.EnableUnifiedRuntimeCircuitBreaker)
                {
                    OptimizationRuntimeCircuitBreaker.TryResetState();
                    OptimizationIlSignatureManifestValidator.ReapplyCircuitBreakerDisables();
                }

                // Log changes
                Api.Logger.Notification("[Tungsten] Config reloaded:");

                // Check memory management settings (can change at runtime)

                if (oldConfig.EnableCapacityTrimming != config.EnableCapacityTrimming)
                    Api.Logger.Notification($"  EnableCapacityTrimming: {oldConfig.EnableCapacityTrimming} → {config.EnableCapacityTrimming}");

                if (oldConfig.ObjectPoolMaxSize != config.ObjectPoolMaxSize)
                    Api.Logger.Notification($"  ObjectPoolMaxSize: {oldConfig.ObjectPoolMaxSize} → {config.ObjectPoolMaxSize} (NOTE: Existing pools not affected)");

                if (oldConfig.ObjectPoolShrinkIntervalSeconds != config.ObjectPoolShrinkIntervalSeconds)
                    Api.Logger.Notification($"  ObjectPoolShrinkIntervalSeconds: {oldConfig.ObjectPoolShrinkIntervalSeconds} → {config.ObjectPoolShrinkIntervalSeconds} (NOTE: Existing pools not affected)");

                if (oldConfig.TargetCollectionCapacity != config.TargetCollectionCapacity)
                    Api.Logger.Notification($"  TargetCollectionCapacity: {oldConfig.TargetCollectionCapacity} → {config.TargetCollectionCapacity} ✓ Applied");

                if (oldConfig.TrimCheckInterval != config.TrimCheckInterval)
                    Api.Logger.Notification($"  TrimCheckInterval: {oldConfig.TrimCheckInterval} → {config.TrimCheckInterval} ✓ Applied");

                if (oldConfig.EnableFrameProfiler != config.EnableFrameProfiler ||
                    oldConfig.FrameProfilerSlowTickThreshold != config.FrameProfilerSlowTickThreshold)
                {
                    if (config.EnableFrameProfiler)
                    {
                        frameProfiler?.Enable(config.FrameProfilerSlowTickThreshold);
                        Api.Logger.Notification($"  FrameProfiler: ENABLED (threshold {config.FrameProfilerSlowTickThreshold} ms)");
                    }
                    else
                    {
                        frameProfiler?.Disable();
                        Api.Logger.Notification("  FrameProfiler: DISABLED (vanilla settings restored)");
                    }
                }

                bool benchmarkChanged =
                    oldConfig.EnableBenchmarkHarness != config.EnableBenchmarkHarness ||
                    oldConfig.BenchmarkProfile != config.BenchmarkProfile ||
                    oldConfig.BenchmarkVariant != config.BenchmarkVariant ||
                    oldConfig.BenchmarkSessionDurationSeconds != config.BenchmarkSessionDurationSeconds ||
                    oldConfig.BenchmarkSampleIntervalMs != config.BenchmarkSampleIntervalMs;

                if (benchmarkChanged)
                {
                    benchmarkHarness?.Stop("config reload");
                    if (config.EnableBenchmarkHarness)
                    {
                        benchmarkHarness ??= new TungstenBenchmarkHarness(Api, () => config, OnBenchmarkHarnessFailure);
                        if (!benchmarkHarness.TryStart())
                        {
                            Api.Logger.Warning("  BenchmarkHarness: FAILED TO START (inactive for this session; tungsten.json not modified)");
                        }
                        else
                        {
                            Api.Logger.Notification("  BenchmarkHarness: ENABLED ✓ Applied");
                        }
                    }
                    else
                    {
                        Api.Logger.Notification("  BenchmarkHarness: DISABLED ✓ Applied");
                    }
                }


                if (oldConfig.EnableAdvancedMonitoring != config.EnableAdvancedMonitoring)
                {
                    leakWatchdog?.SetPeriodicChecksEnabled(config.EnableAdvancedMonitoring);
                    Api.Logger.Notification($"  LeakWatchdog periodic checks: {(config.EnableAdvancedMonitoring ? "ENABLED" : "DISABLED")} Applied");
                }

                // Check if any optimization toggles changed (requires restart)
                bool restartRequired = false;
                restartRequired |= oldConfig.EnableEntityListReuse != config.EnableEntityListReuse;
                restartRequired |= oldConfig.EnableBlockListReuse != config.EnableBlockListReuse;
                restartRequired |= oldConfig.EnableEventManagerListReuse != config.EnableEventManagerListReuse;
                restartRequired |= oldConfig.EnableChunkLoadingOptimization != config.EnableChunkLoadingOptimization;
                restartRequired |= oldConfig.EnableEntitySimulationOptimization != config.EnableEntitySimulationOptimization;
                restartRequired |= oldConfig.EnableSendPlayerEntityDeathsOptimization != config.EnableSendPlayerEntityDeathsOptimization;
                restartRequired |= oldConfig.EnablePhysicsManagerMethodListOptimization != config.EnablePhysicsManagerMethodListOptimization;
                restartRequired |= oldConfig.EnableServerMainLinqOptimization != config.EnableServerMainLinqOptimization;
                restartRequired |= oldConfig.EnablePlaceholderOptimization != config.EnablePlaceholderOptimization;
                restartRequired |= oldConfig.EnableEntityDespawnPacketOptimization != config.EnableEntityDespawnPacketOptimization;
                restartRequired |= oldConfig.EnableRecipeBaseLinqOptimization != config.EnableRecipeBaseLinqOptimization;
                restartRequired |= oldConfig.EnableThreadLocalLifecycleReset != config.EnableThreadLocalLifecycleReset;
                restartRequired |= oldConfig.EnableReusableCollectionPoolConcurrentOptimization != config.EnableReusableCollectionPoolConcurrentOptimization;
                restartRequired |= oldConfig.EnableReusableCollectionPoolConstructorCacheOptimization != config.EnableReusableCollectionPoolConstructorCacheOptimization;
                restartRequired |= oldConfig.EnableIlSignatureManifestValidation != config.EnableIlSignatureManifestValidation;
                restartRequired |= oldConfig.EnableGenTerraZeroAllocOptimization != config.EnableGenTerraZeroAllocOptimization;
                restartRequired |= oldConfig.EnableGenTerraBitArrayOptimization != config.EnableGenTerraBitArrayOptimization;
                restartRequired |= oldConfig.EnableDbPruneOptimization != config.EnableDbPruneOptimization;
                restartRequired |= oldConfig.EnableServerAssetsPacketCacheOptimization != config.EnableServerAssetsPacketCacheOptimization;
                restartRequired |= oldConfig.EnableBlockEntityPacketOptimization != config.EnableBlockEntityPacketOptimization;
                restartRequired |= oldConfig.EnableBroadcastLinqOptimization != config.EnableBroadcastLinqOptimization;
                restartRequired |= oldConfig.EnableBulkEntityAttributesPacketOptimization != config.EnableBulkEntityAttributesPacketOptimization;
                restartRequired |= oldConfig.EnableClassRegistryFrozenOptimization != config.EnableClassRegistryFrozenOptimization;

                if (restartRequired)
                {
                    Api.Logger.Warning("  ⚠ Optimization toggle changes detected - SERVER RESTART REQUIRED for these changes to take effect!");
                }

                Api.StoreModConfig(config, "tungsten.json");
            }
        }

        private void OnBenchmarkHarnessFailure(string reason)
        {
            Api?.Logger?.Warning("[Tungsten] [BenchmarkHarness] Stopped in memory due to runtime error: " + reason);
        }
    }
}
