# Tungsten

Server-side performance optimization mod for Vintage Story.

If you'd like to support my mods and need a server of your own, check out:

<p align="center">
  <a href="https://suhosting.net/ref/ZALDARYON?to=products%2FVintage-Story%2Fvintage-story-6gb"><img src=".github/assets/suhosting-banner.png" alt="Something Unique Hosting" width="800"></a>
</p>

## Scope
- Side: server only (`requiredOnClient: false`)
- Dependency declared in `modinfo.json`: `game: 1.22.0` (minimum-version semantics)
- Target framework: `net10.0` (Vintage Story 1.22 ships with .NET 10)
- Validated operational window: `1.22.0+`

## Latest Release

[v1.3.9](https://github.com/Zaldaryon/Tungsten/releases/tag/v1.3.9) was checked on every Vintage Story 1.22 release from 1.22.0 to 1.22.8: all 46 patch-target checks pass and the server starts and stops cleanly with Tungsten loaded. The full automated test suite passed on 1.22.7 and 1.22.8. The minimum game dependency remains 1.22.0.

## Goals
- Reduce allocation pressure and GC churn in hot paths.
- Keep black-box behavior equivalent to vanilla gameplay logic.
- Fail safe: if optimization safety checks fail, fallback to vanilla-like paths.

## Optimization Catalog (19)

### Core list reuse
1. `EnableEntityListReuse`
2. `EnableBlockListReuse`
3. `EnableEventManagerListReuse`

### Chunk and world flow
4. `EnableChunkLoadingOptimization`
5. `EnableDbPruneOptimization`

### Gameplay/crafting/inventory
6. `EnableEntitySimulationOptimization`

### Networking and server loop
7. `EnableSendPlayerEntityDeathsOptimization`
8. `EnablePhysicsManagerMethodListOptimization`
9. `EnableServerMainLinqOptimization`

### Registry and pattern matching
10. `EnablePlaceholderOptimization`

### Entity packets and recipe LINQ (v1.3.0)
11. `EnableEntityDespawnPacketOptimization`
12. `EnableRecipeBaseLinqOptimization`

### Broadcast, packets, and registry compaction (v1.3.1)
13. `EnableBroadcastLinqOptimization`
14. `EnableBulkEntityAttributesPacketOptimization`
15. `EnableClassRegistryFrozenOptimization`

### WorldGen
16. `EnableGenTerraZeroAllocOptimization`
17. `EnableGenTerraBitArrayOptimization`

### Join and block-entity packet optimizations
18. `EnableServerAssetsPacketCacheOptimization`
19. `EnableBlockEntityPacketOptimization`

## Key Optimizations Summary
- `PlaceholderOptimization`:
  - patches `RegistryObject.FillPlaceHolder(string, OrderedDictionary<string,string>)`
  - single-pass placeholder parsing with startup equivalence self-check
- `EntityDespawnPacketOptimization` (v1.3.0):
  - patches `ServerPackets.GetEntityDespawnPacket`
  - single-pass loop replacing 3x LINQ Select().ToArray() chains
- `RecipeBaseLinqOptimization` (v1.3.0):
  - patches `RecipeBase.MergeStacks` and `RecipeBase.MatchWildcardIngredients`
  - eliminates LINQ iterator allocations in crafting recipe matching
- `ServerMainLinqOptimization`:
  - patches `ServerMain.AllOnlinePlayers` (leaving `ServerMain.AllPlayers` unpatched because vanilla `PlayersByUid.Values.ToArray()` is already optimal)
  - iterates `Clients.Values` directly as `IList<ConnectedClient>` without `IDictionary` boxing or LINQ iterators; when every connected client has a player, it returns one `ServerPlayer[]` allocation
- `BroadcastLinqOptimization` (v1.3.1):
  - patches `ServerMain.BroadcastArbitraryPacket(byte[], params IServerPlayer[])` and `ServerMain.BroadcastArbitraryUdpPacket(Packet_UdpPacket, params IServerPlayer[])`
  - iterates `Clients.Values` directly without `IDictionary` boxing and eliminates LINQ `Any()`/`All()` closure allocations in player filtering
- `BulkEntityAttributesPacketOptimization` (v1.3.1):
  - patches `PhysicsManager.SendAttributesViaTCP` (leaving `ServerPackets.GetBulkEntityAttributesPacket` unpatched)
  - reuses per-thread `Packet_Server`, `Packet_BulkEntityAttributes`, and typed update arrays synchronously across `SendPacket`, clearing element references and trimming oversized buffers in `finally`
- `ClassRegistryFrozenOptimization` (v1.3.1):
  - compacts 19 ClassRegistry dictionaries via `TrimExcess()` after mod loading
  - reduces memory waste and improves cache locality for registry lookups
- `DbPruneOptimization`:
  - patches `/db prune` chunk scanning to pre-index land claims per chunk column, skip remaining chunks of columns already kept, and read only `BlocksPlaced`, `BlocksRemoved`, and `GameVersionCreated` via a minimal protobuf wire reader instead of full `ServerChunk` deserialization
- `ServerAssetsPacketCacheOptimization`:
  - caches the prepared (compressed or raw-framed) TCP server assets packet after the first TCP client join so subsequent joins reuse the prepared bytes without re-compressing or re-allocating on every join; singleplayer and custom connection subclasses keep the unmodified vanilla path, and cache entries are cleared on mod disposal and automatically reclaimed by GC if replaced
- `BlockEntityPacketOptimization`:
  - reuses thread-local flat-array attribute trees, pooled child trees, and a reusable `BinaryWriter` when serializing verified vanilla block entity packets on the main server thread (`ServerPackets.getBlockEntityData` and `ServerSystemBlockSimulation.BlockEntityToPacket`), and avoids redundant `ItemStack.Clone()` deep copies inside `InventoryBase.SlotsToTreeAttributes` during the synchronous packet write; mod block entities, mod behaviors, mod inventories, and off-thread calls keep the unmodified vanilla path

## Removed optimizations
- **Removed** `EnableChunkUnloadingOptimization` - reusing 12 thread-local collections across `ServerSystemUnloadChunks` (`SaveDirtyUnloadedChunks`, `SaveDirtyMapRegions`, `UnloadChunkColumns`, `SendUnloadedChunkUnloads`, `SendOutOfRangeChunkUnloads`) without clearing them on return kept disposed `ServerChunk`, `ServerMapChunk`, `ServerMapRegion`, `Vec3i`, and serialized `DbChunk.Data` byte arrays alive in Gen2 until the next unload pass, defeated the server's empty-server `GC.Collect()`, and bypassed capacity trimming, all to save a few list headers on infrequent unload passes (128 B on idle background save passes, ~3.4 KB per 32-block chunk crossing). An existing `EnableChunkUnloadingOptimization` key in `tungsten.json` is ignored and removed the next time the config is saved.
- **Removed** `EnableGenTerraNativeNoiseOptimization` - the `tungsten_noise` native library shipped 4 platform binaries and loaded and validated the host binary at startup, but was never called by worldgen. Steady-state .NET 10 Release benchmarks (after Tier-1 Dynamic PGO promotion) showed vanilla managed `NewSimplexNoiseLayer.Evaluate_ImprovedXZ` and zero-alloc `ColumnNoise` running slightly faster than the `-O3 -flto -ffp-contract=off` C port (`59.7 ns` vs `61.6 ns/eval` single-point, `33.62 us` vs `34.15 us/col` single-threaded, `234.1 ms` vs `236.9 ms` median across 32 parallel chunks), because `-ffp-contract=off` prevents FMA for bit-exact parity while .NET 10 Dynamic PGO optimizes the 12-way simplex branch layout at runtime. Removing the unused loader and binaries eliminates `AllowUnsafeBlocks`, P/Invoke, and the bundled native binaries, cuts package size (`187 KB` to `80 KB`), and removes startup validation overhead. An existing `EnableGenTerraNativeNoiseOptimization` key in `tungsten.json` is ignored and removed the next time the config is saved.
- **Removed** `EnableWildcardFastMatchOptimization` - since Vintage Story 1.22.2, vanilla `WildcardUtil.fastMatch` caches `@` regex patterns in `RegexCache` (`ConcurrentDictionary<string, Regex>`) with zero allocation per hit. Intercepting `fastMatch` allocated `needle.Substring(1)` per `@` hit, acquired all dictionary locks via `ConcurrentDictionary.Count` and incremented a shared atomic counter on every lookup, and added Harmony detour overhead to every `*` wildcard call. An existing `EnableWildcardFastMatchOptimization` key in `tungsten.json` is ignored and removed the next time the config is saved.
- **Removed** `EnableContainerOptimization`, `EnableCookingContainerOptimization`, and `EnableGridRecipeOptimization` - reusing single small temporary lists on methods that still allocate `.ToArray()`, `.Clone()`, or LINQ iterators cost more than vanilla allocation (e.g. `BEContainer.GetNonEmptyContentStacks` and `RecipeBase.MatchesShapeLess` were slower than vanilla) while pinning `ItemStack` references in thread-local lists between calls. Existing keys in `tungsten.json` are ignored and dropped the next time the config is saved.
- **Removed** `EnablePropickReadingOptimization` - `GetBearingBlocksCached` was dead code in `OreBearingBlockQuantityRelative_Transpiler` (the loop hit `new HashSet<int>()` at IL index 0 and executed `break` before reaching `GetBearingBlocks()` at index 8), did reflection and `int` boxing per call, and keyed its cache only on dictionary `Count`. The remaining `HashSet<int>` reuse only ran on `DiscDepositGenerator.oreBearingBlockQuantityRelative`, which has a single on-demand call path (`DiscDepositGenerator.GetPropickReading`, invoked by `ItemProspectingPick.GenProbeResults`, saving ~336 B per deposit or ~10 KB per 3-block prospecting probe, and 0 calls in normal server ticks). Existing `EnablePropickReadingOptimization` and `EnableDepositGeneratorOptimization` keys in `tungsten.json` are ignored and removed the next time the config is saved.
- **Removed** `EnableGetDropsListReuse` - reusing the two `List<ItemStack>` instances in `Block.GetDrops` had no reentrancy guard, so a modded `BlockBehavior.GetDrops` calling `GetDrops` on another block cleared the outer call's list and dropped earlier behaviors' items, while pinning the last dropped stacks in thread-local storage between calls. In 3-round interleaved Release microbenchmarks on 1.22.7, the patch was also slower than vanilla (median 366 ns vs 248 ns on tallgrass, 835 ns vs 712 ns on soil) to save 64 to 120 bytes per block break. An existing `EnableGetDropsListReuse` key in `tungsten.json` is ignored and removed the next time the config is saved.
- **Removed** `EnablePhysicsManagerListOptimization` - reusing `PhysicsManager.ClientList` cleared and refilled the same list on the main thread while `physicsManagerHelper` could still be iterating it in `SendAttributesViaTCP` or `SendEntitySpawns`, causing `InvalidOperationException` or skipped clients. Vanilla allocates one small list per physics tick so off-thread sends read an unchanged snapshot. An existing key in `tungsten.json` is ignored and removed the next time the config is saved.
- **Removed** `EnableGetPlayersAroundOptimization` - the patch was slower than vanilla (about 410 ns and 360 B per call against 240 ns and 168 B, because it enumerated the client dictionary through the non-generic `IDictionary`), returned wrong players when a `matches` callback queried again, and ran the callback again after an exception. Vanilla only calls the method from `AiTaskBellAlarm`, and a real workload made no calls at all. An existing key in `tungsten.json` is ignored and removed the next time the config is saved.
- **Removed** `EnableGetEntitiesAroundOptimization` - patching `GameMain.GetEntitiesAround` made typical calls about 1.5 us slower, because a patched method is compiled without tiering or dynamic PGO, to save a few dozen bytes per call (most calls use radius 3 or less and return no entities). On a real workload it made no measurable difference to tick time or GC. An existing `EnableGetEntitiesAroundOptimization` key in `tungsten.json` is ignored and removed the next time the config is saved.

## v1.2.3 Migration Notes (from 1.2.x)
- **Removed** `EnableSendChunksListReuse` - vanilla 1.22 uses `FastList<T>` which already implements zero-allocation clear
- **Removed** `EnableRegistryResolveExperimentalOptimization` - was 1.21.6-only experimental
- **Rewritten** `GridRecipeOptimizer` - target moved from `GridRecipe` to `RecipeBase`, list types updated for 1.22 API
- **Refactored** `WildcardFastMatchOptimization` - vanilla 1.22 has same iterative matcher; intercepted `@` regex patterns only (later removed once vanilla 1.22.2 cached `@` regexes)
- **Target framework** changed from `net8.0` to `net10.0`
- **Minimum game version** changed from `1.21.5` to `1.22.0`
- IL signature manifest must be regenerated (all hashes changed due to .NET 10 recompilation)

## Safety and Fallback Model

### Startup safety
- Patch failure: optimization remains disabled, vanilla path is preserved.
- Lifecycle safety:
  - P1 `EnableThreadLocalLifecycleReset`: startup reset; fallback to vanilla allocations if reset fails.
  - P2 `EnableReusableCollectionPoolConcurrentOptimization`: concurrent pool path reset; fallback if reset fails.
  - P3 `EnableReusableCollectionPoolConstructorCacheOptimization`: constructor-cache reset; fallback to `Activator` path if reset fails.
  - P4 `EnableUnifiedRuntimeCircuitBreaker`: global runtime breaker reset; disabled in memory if reset fails.
  - P9 `EnableIlSignatureManifestValidation`: validates token-independent canonical IL signatures for all patched targets before patching; skips mismatched optimizations in memory without modifying `tungsten.json`.
  - P10 `EnableBenchmarkHarness`: starts benchmark session only when healthy; leaves harness inactive in memory if startup fails without modifying `tungsten.json`.

### Runtime safety
- Runtime exceptions in integrated optimization keys degrade to vanilla-safe paths.
- Circuit-breaker status is visible in `/tungsten`.
- Benchmark harness failure stops the harness in memory without modifying `tungsten.json` and preserves gameplay behavior.

## Installation
1. Build/package or obtain `Tungsten.zip`.
2. Place it in `VintagestoryData/Mods/`.
3. Start or restart the server.

## Configuration
- File: `VintagestoryData/ModConfig/tungsten.json`
- Most optimization toggles require server restart.
- Runtime/process toggles that apply immediately:
  - `EnableAdvancedMonitoring`
  - `EnableUnifiedRuntimeCircuitBreaker`
  - `EnableCapacityTrimming` (also `/tungsten capacitytrimming on|off`)
  - `EnableBenchmarkHarness`
  - `EnableFrameProfiler`

### Default operational/safety settings
- `EnableAdvancedMonitoring: false`
- `EnableCapacityTrimming: true`
- `EnableThreadLocalLifecycleReset: true`
- `EnableReusableCollectionPoolConcurrentOptimization: true`
- `EnableReusableCollectionPoolConstructorCacheOptimization: true`
- `EnableUnifiedRuntimeCircuitBreaker: true`
- `EnableIlSignatureManifestValidation: true`
- `EnableBenchmarkHarness: false`
- `EnableFrameProfiler: false`

### Benchmark defaults
- `BenchmarkProfile: "default"`
- `BenchmarkVariant: "A"`
- `BenchmarkSessionDurationSeconds: 600`
- `BenchmarkSampleIntervalMs: 5000`

### Pool/memory defaults
- `ObjectPoolMaxSize: 32`
- `ObjectPoolShrinkIntervalSeconds: 60`
- `TargetCollectionCapacity: 200`
- `TrimCheckInterval: 5000`
- `FrameProfilerSlowTickThreshold: 40`

## Commands
- `/tungsten` shows configured optimization flags, patch application status, and runtime circuit-breaker health.
- `/tungsten all on|off` toggles all optimization flags (restart required).
- `/tungsten <optimization> on|off` toggles one optimization flag.
- `/tungsten capacitytrimming on|off` toggles capacity trimming of reused collections (applied immediately).
- `/tungsten reload` reloads config and applies runtime-safe settings.
- `/tungsten stats [on|off]` shows/toggles advanced monitoring.
- `/tungsten health` shows multi-mod patch conflicts and event handler counts.
- `/tungsten diag [all|<module>] [on|off|dump|reset]` controls registered diagnostic modules.
- `/tungsten manifest` dumps current token-independent canonical IL signatures to the server log.
- `/tungsten benchmarkharness [on|off]` controls benchmark harness.
- `/tungsten frameprofiler on|off [thresholdMs]` controls vanilla frame profiler integration.

## Logging Conventions
- Prefix: `[Tungsten]`
- Optimization-specific tags, for example:
  - `[PlaceholderOptimization]`
  - `[RuntimeCircuitBreaker]`
  - `[ILSignatureManifest]`
  - `[BenchmarkHarness]`
- Automatic disable/fallback events are explicitly logged.

## Operational Process

### Recommended rollout
1. Keep defaults and start server.
2. Verify startup logs for disabled optimizations and safety warnings.
3. Run representative workload.
4. Use `/tungsten` and `/tungsten stats` to inspect health.
5. If needed, run `/tungsten benchmarkharness on` for A/B sessions.

### Regression response
1. Identify degraded key in runtime circuit-breaker status.
2. Disable the specific optimization via command/config.
3. Restart if toggle requires restart.
4. Keep other optimizations enabled.

### Version upgrades
1. Upgrade server.
2. Review startup IL manifest validation logs.
3. Confirm that critical keys are not auto-disabled due to signature drift.
4. Re-run benchmark profile.

## Compatibility Notes
- Compatible with most content/gameplay mods.
- Harmony conflicts are possible when another mod patches identical methods.

## Documentation Index
- Main docs index: `Documentation/README.md`
- Detailed optimization summaries: `Documentation/Description/`
- PR analysis and implementation docs: `Documentation/ImplementationInTungsten/`
- Vanilla reference notes: `Documentation/ImplementationInVS/`

## License
Copyright (c) 2025 Zaldaryon - All Rights Reserved
