using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Vintagestory.API.Server;

namespace Tungsten
{
    /// <summary>
    /// Monitoring and diagnostics for Tungsten memory optimization.
    /// Tracks thread usage, pool statistics, and memory patterns.
    /// Statistics collection is independent of optimizations - works even if all optimizations are disabled.
    /// </summary>
    public class TungstenMonitor
    {
        private const int AdvancedMonitorIntervalMs = 10000;
        private readonly ICoreServerAPI api;
        private readonly Dictionary<string, object> poolRegistry;
        private readonly Dictionary<string, System.Reflection.MethodInfo> cachedGetStatsMethods;
        private int maxThreadsObserved;
        private long lastMemoryBytes;
        private long lastTotalAllocations;
        private int lastGen0, lastGen1, lastGen2;
        private System.Threading.Timer advancedMonitorTimer;
        private string csvDirectory;
        private readonly Lock csvLock = new();
        private readonly Process currentProcess;
        private TimeSpan lastCpuTime;
        private DateTime lastCpuCheck;

        public TungstenMonitor(ICoreServerAPI api)
        {
            this.api = api;
            this.poolRegistry = new Dictionary<string, object>();
            this.cachedGetStatsMethods = new Dictionary<string, System.Reflection.MethodInfo>();
            this.maxThreadsObserved = 0;
            this.lastTotalAllocations = GC.GetTotalAllocatedBytes(false);
            this.lastGen0 = GC.CollectionCount(0);
            this.lastGen1 = GC.CollectionCount(1);
            this.lastGen2 = GC.CollectionCount(2);
            this.currentProcess = Process.GetCurrentProcess();
            this.lastCpuTime = currentProcess.TotalProcessorTime;
            this.lastCpuCheck = DateTime.UtcNow;

            csvDirectory = api.GetOrCreateDataPath("ModData");

            LogInitialDiagnostics();
        }

        private void LogInitialDiagnostics()
        {
            int threadCount = currentProcess.Threads.Count;
            int threadPoolThreads = 0;
            int completionPortThreads = 0;
            ThreadPool.GetAvailableThreads(out threadPoolThreads, out completionPortThreads);

            int minWorkerThreads, minCompletionPortThreads;
            ThreadPool.GetMinThreads(out minWorkerThreads, out minCompletionPortThreads);

            int maxWorkerThreads, maxCompletionPortThreads;
            ThreadPool.GetMaxThreads(out maxWorkerThreads, out maxCompletionPortThreads);            api.Logger.Notification($"  In-Use Workers (approx): {maxWorkerThreads - threadPoolThreads}");
            maxThreadsObserved = threadCount;
            lastMemoryBytes = GC.GetTotalMemory(false);
        }

        public void RegisterPool(string name, object pool)
        {
            lock (poolRegistry)
            {
                poolRegistry[name] = pool;

                // Cache GetStats method to avoid reflection on every report
                if (pool != null)
                {
                    var statsMethod = pool.GetType().GetMethod("GetStats");
                    if (statsMethod != null)
                    {
                        cachedGetStatsMethods[name] = statsMethod;
                    }
                }
            }
        }

        private void ReportStatistics()
        {
            try
            {
                int currentThreadCount = currentProcess.Threads.Count;
                if (currentThreadCount > maxThreadsObserved)
                {
                    maxThreadsObserved = currentThreadCount;
                }

                // Calculate CPU usage
                DateTime now = DateTime.UtcNow;
                TimeSpan currentCpuTime = currentProcess.TotalProcessorTime;
                double cpuUsedMs = (currentCpuTime - lastCpuTime).TotalMilliseconds;
                double totalMs = (now - lastCpuCheck).TotalMilliseconds;
                double cpuUsagePercent = (cpuUsedMs / (Environment.ProcessorCount * totalMs)) * 100.0;
                lastCpuTime = currentCpuTime;
                lastCpuCheck = now;

                long currentMemory = GC.GetTotalMemory(false);
                long memoryDelta = currentMemory - lastMemoryBytes;
                lastMemoryBytes = currentMemory;

                int gen0 = GC.CollectionCount(0);
                int gen1 = GC.CollectionCount(1);
                int gen2 = GC.CollectionCount(2);
                int gen0Delta = gen0 - lastGen0;
                int gen1Delta = gen1 - lastGen1;
                int gen2Delta = gen2 - lastGen2;
                lastGen0 = gen0;
                lastGen1 = gen1;
                lastGen2 = gen2;

                long totalAllocations = GC.GetTotalAllocatedBytes(false);
                long allocationsDelta = totalAllocations - lastTotalAllocations;
                long allocationRatePerSec = allocationsDelta * 1000 / AdvancedMonitorIntervalMs;
                lastTotalAllocations = totalAllocations;

                var gcMemoryInfo = GC.GetGCMemoryInfo();
                long lohSize = gcMemoryInfo.FragmentedBytes;

                var (tlCapacity, tlCount, tlInstances) = ThreadLocalRegistry.GetStatistics();

                int cpuCores = Environment.ProcessorCount;

                api.Logger.Debug("[Tungsten] Periodic Statistics:");
                api.Logger.Debug($"  CPU Usage: {cpuUsagePercent:F1}% (Cores: {cpuCores})");
                api.Logger.Debug($"  Current Threads: {currentThreadCount}, Peak: {maxThreadsObserved}");
                api.Logger.Debug($"  Managed Memory: {currentMemory / 1024 / 1024} MB (Δ{memoryDelta / 1024} KB)");
                api.Logger.Debug($"  GC Gen0: {gen0} (+{gen0Delta}), Gen1: {gen1} (+{gen1Delta}), Gen2: {gen2} (+{gen2Delta})");
                api.Logger.Debug($"  Allocation Rate: {allocationRatePerSec / 1024 / 1024} MB/s");
                api.Logger.Debug($"  LOH Fragmented: {lohSize / 1024 / 1024} MB");
                api.Logger.Debug($"  ThreadLocal: {tlInstances} instances, Capacity: {tlCapacity}, Count: {tlCount}");

                // Write to daily CSV file
                lock (csvLock)
                {
                    string csvFilePath = System.IO.Path.Combine(csvDirectory, $"tungsten_stats_{DateTime.Now:yyyy-MM-dd}.csv");
                    System.IO.Directory.CreateDirectory(csvDirectory);
                    bool fileExists = System.IO.File.Exists(csvFilePath);
                    using (var writer = new System.IO.StreamWriter(csvFilePath, true))
                    {
                        if (!fileExists)
                        {
                            writer.WriteLine("Timestamp,CPU_Percent,CPU_Cores,Threads,PeakThreads,MemoryMB,MemoryDeltaKB,GC_Gen0,GC_Gen1,GC_Gen2,GC_Gen0_Delta,GC_Gen1_Delta,GC_Gen2_Delta,AllocationRate_MB_s,LOH_MB,TL_Instances,TL_Capacity,TL_Count");
                        }
                        writer.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss},{cpuUsagePercent:F1},{cpuCores},{currentThreadCount},{maxThreadsObserved},{currentMemory / 1024 / 1024},{memoryDelta / 1024},{gen0},{gen1},{gen2},{gen0Delta},{gen1Delta},{gen2Delta},{allocationRatePerSec / 1024 / 1024},{lohSize / 1024 / 1024},{tlInstances},{tlCapacity},{tlCount}");
                    }
                }

                // Report pool statistics using cached method info
                lock (poolRegistry)
                {
                    if (poolRegistry.Count > 0)
                    {
                        api.Logger.Debug("  Object Pool Stats:");
                        foreach (var kvp in poolRegistry)
                        {
                            // Use cached GetStats method to avoid reflection
                            if (cachedGetStatsMethods.TryGetValue(kvp.Key, out var statsMethod))
                            {
                                try
                                {
                                    var stats = statsMethod.Invoke(kvp.Value, null);
                                    api.Logger.Debug($"    {kvp.Key}: {stats}");
                                }
                                catch
                                {
                                    // Suppress exceptions in monitoring
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                api.Logger.Warning($"[Tungsten] Monitor error: {ex.Message}");
            }
        }

        public void Dispose()
        {
            advancedMonitorTimer?.Dispose();
            currentProcess?.Dispose();
            lock (poolRegistry)
            {
                poolRegistry.Clear();
                cachedGetStatsMethods.Clear();
            }
        }

        public void StartAdvancedMonitoring()
        {
            if (advancedMonitorTimer == null)
            {
                advancedMonitorTimer = new System.Threading.Timer(_ => ReportStatistics(), null, AdvancedMonitorIntervalMs, AdvancedMonitorIntervalMs);
                api.Logger.Notification($"[Tungsten] Advanced monitoring started ({AdvancedMonitorIntervalMs / 1000}s interval)");
            }
        }

        public void StopAdvancedMonitoring()
        {
            if (advancedMonitorTimer != null)
            {
                advancedMonitorTimer.Dispose();
                advancedMonitorTimer = null;
            }
        }

        /// <summary>
        /// Force a statistics report (for debugging).
        /// </summary>
        public void ForceReport()
        {
            ReportStatistics();
        }
    }

    /// <summary>
    /// Helper for managing ThreadLocal collections with low-overhead capacity trimming.
    /// </summary>
    public static class ThreadLocalHelper
    {
        private static readonly CircuitBreakerFlag coreCircuitFlag =
            OptimizationRuntimeCircuitBreaker.GetFlag("ThreadLocalCollectionReuseCore");

        // Cached config values (volatile for safe reads from physics and chunk worker threads)
        private static volatile int cachedTargetCapacity = 200;
        private static volatile int effectiveTrimThreshold = 400;
        private static volatile int cachedTrimInterval = 5000;
        private static volatile bool cachedEnableTrimming = true;
        private static volatile bool cachedEnableLifecycleReset = true;

        // Track disposal state to prevent ObjectDisposedException during shutdown
        private static volatile bool isDisposing = false;
        private static int fallbackLogGate = 0;

        // Sampled counters used only on the cold oversize-list path and Dictionary/HashSet trimming.
        [ThreadStatic]
        private static int oversizeListTrimCounter;

        [ThreadStatic]
        private static int dictSetTrimCounter;

        public static void UpdateConfig(int targetCapacity, int trimInterval, bool enableTrimming, bool enableLifecycleReset)
        {
            int clampedTarget = Math.Clamp(targetCapacity, 16, 1_000_000);
            cachedTargetCapacity = clampedTarget;
            cachedTrimInterval = trimInterval > 0 ? trimInterval : 5000;
            cachedEnableTrimming = enableTrimming;
            effectiveTrimThreshold = enableTrimming ? clampedTarget * 2 : int.MaxValue;
            cachedEnableLifecycleReset = enableLifecycleReset;
        }

        public static bool IsDisposing => isDisposing;
        public static bool LifecycleResetEnabled => cachedEnableLifecycleReset;
        internal static bool IsCoreCircuitActive => coreCircuitFlag.IsActive;
        internal static int EffectiveTrimThreshold => effectiveTrimThreshold;

        /// <summary>
        /// Startup safety reset for the lifecycle disposal flag.
        /// Returns false if reset is disabled or cannot be applied safely.
        /// </summary>
        public static bool TryResetDisposing()
        {
            if (!cachedEnableLifecycleReset)
            {
                TungstenMod.Instance?.Api?.Logger?.Notification(
                    "[Tungsten] [ThreadLocalLifecycleReset] Disabled by config; startup reset skipped"
                );
                return false;
            }

            try
            {
                isDisposing = false;
                fallbackLogGate = 0;
                ReusableCollectionPool.RefreshFastPathState();
                return true;
            }
            catch (Exception ex)
            {
                ForceVanillaFallback("reset failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Notify that ThreadLocal instances are being disposed.
        /// Called by TungstenMod before disposal to prevent race conditions.
        /// </summary>
        public static void NotifyDisposing()
        {
            isDisposing = true;
            ReusableCollectionPool.RefreshFastPathState();
        }

        /// <summary>
        /// Hard safety mode: force allocation behavior equivalent to vanilla list/dictionary/hashset creation.
        /// </summary>
        public static void ForceVanillaFallback(string reason)
        {
            isDisposing = true;
            OptimizationRuntimeCircuitBreaker.Disable("ThreadLocalCollectionReuseCore", reason, emitLog: false);
            ReusableCollectionPool.RefreshFastPathState();
            if (Interlocked.CompareExchange(ref fallbackLogGate, 1, 0) == 0)
            {
                TungstenMod.Instance?.Api?.Logger?.Warning(
                    "[Tungsten] [ThreadLocalLifecycleReset] Falling back to vanilla allocation mode: " + reason
                );
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static List<T> GetAndClear<T>(ThreadLocal<List<T>> threadLocal)
        {
            if (isDisposing || !coreCircuitFlag.IsActive)
                return new List<T>();

            return GetAndClearCore(threadLocal);
        }

        private static List<T> GetAndClearCore<T>(ThreadLocal<List<T>> threadLocal)
        {
            try
            {
                var list = threadLocal.Value;
                list.Clear();
                if (list.Capacity > effectiveTrimThreshold)
                    TrimOversizeListSlow(list);
                return list;
            }
            catch (ObjectDisposedException)
            {
                return new List<T>();
            }
        }

        public static Dictionary<TKey, TValue> GetAndClear<TKey, TValue>(ThreadLocal<Dictionary<TKey, TValue>> threadLocal)
        {
            if (isDisposing || !coreCircuitFlag.IsActive)
                return new Dictionary<TKey, TValue>();

            try
            {
                var dict = threadLocal.Value;
                dict.Clear();
                if (cachedEnableTrimming && ShouldTrimDictOrSet())
                    dict.TrimExcess();
                return dict;
            }
            catch (ObjectDisposedException)
            {
                return new Dictionary<TKey, TValue>();
            }
        }

        public static HashSet<T> GetAndClear<T>(ThreadLocal<HashSet<T>> threadLocal)
        {
            if (isDisposing || !coreCircuitFlag.IsActive)
                return new HashSet<T>();

            try
            {
                var set = threadLocal.Value;
                set.Clear();
                if (cachedEnableTrimming && ShouldTrimDictOrSet())
                    set.TrimExcess();
                return set;
            }
            catch (ObjectDisposedException)
            {
                return new HashSet<T>();
            }
        }

        public static void MaybeTrimList<T>(List<T> list)
        {
            if (list != null && list.Capacity > effectiveTrimThreshold)
                TrimOversizeListSlow(list);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        internal static void TrimOversizeListSlow<T>(List<T> list)
        {
            // Sampled hysteresis avoids per-tick shrink/regrow thrashing on sustained workloads
            // above the threshold, and shrinks to cachedTargetCapacity rather than 0.
            if (++oversizeListTrimCounter >= cachedTrimInterval)
            {
                oversizeListTrimCounter = 0;
                int target = cachedTargetCapacity;
                if (list.Capacity > target && list.Count <= target)
                {
                    list.Capacity = target;
                }
            }
        }

        internal static void MaybeTrimHashSet<T>(HashSet<T> set)
        {
            if (cachedEnableTrimming && ShouldTrimDictOrSet())
                set.TrimExcess();
        }

        private static bool ShouldTrimDictOrSet()
        {
            if (++dictSetTrimCounter >= cachedTrimInterval)
            {
                dictSetTrimCounter = 0;
                return true;
            }
            return false;
        }
    }
}
