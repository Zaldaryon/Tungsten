using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Tungsten
{
    /// <summary>
    /// Reuses List&lt;T&gt; and HashSet&lt;T&gt; instances per thread with dedicated slot IDs.
    /// Uses a single non-generic [ThreadStatic] ThreadSlotBag (direct TLS offset, zero generic
    /// TLS runtime helper) and a single volatile activeGeneration sentinel (-1 when disabled or
    /// disposing) for fast-path reuse.
    /// </summary>
    public static class ReusableCollectionPool
    {
        private const int MaxSlots = 64;
        private const int DynamicSlotStart = 16;

        private static readonly Lock stateLock = new();
        private static readonly CircuitBreakerFlag concurrentCircuitFlag =
            OptimizationRuntimeCircuitBreaker.GetFlag("ReusableCollectionPoolConcurrentOptimization");
        private static readonly CircuitBreakerFlag ctorCacheCircuitFlag =
            OptimizationRuntimeCircuitBreaker.GetFlag("ReusableCollectionPoolConstructorCacheOptimization");

        private static volatile bool cachedEnableConcurrentHotPath = true;
        private static volatile bool cachedEnableConstructorCache = true;
        private static volatile bool vanillaFallbackActive = false;
        private static volatile bool constructorFallbackActive = false;
        private static int fallbackLogGate = 0;
        private static int constructorFallbackLogGate = 0;

        // Monotonic generation incremented on ClearAll() and startup reset; activeGeneration holds
        // poolGeneration while fast-path pooling is active, or -1 when disabled / disposing.
        private static int poolGeneration = 0;
        private static volatile int activeGeneration = 0;
        private static int nextDynamicSlot = DynamicSlotStart;

        private sealed class ThreadSlotBag
        {
            public readonly object[] Slots = new object[MaxSlots];
            public int Generation;
        }

        // Non-generic [ThreadStatic] gets a direct fixed TLS offset in CoreCLR (no generic helper call).
        [ThreadStatic] private static ThreadSlotBag currentBag;

        /// <summary>
        /// Reserves a unique slot index for a transpiled call site so distinct optimizers never alias.
        /// Falls back cleanly to unpooled allocation if MaxSlots is exceeded.
        /// </summary>
        public static int AllocateSlot()
        {
            lock (stateLock)
            {
                if (nextDynamicSlot >= MaxSlots)
                    return -1;

                return nextDynamicSlot++;
            }
        }

        internal static void RefreshFastPathState()
        {
            lock (stateLock)
            {
                bool active = !ThreadLocalHelper.IsDisposing &&
                              ThreadLocalHelper.IsCoreCircuitActive &&
                              cachedEnableConcurrentHotPath &&
                              concurrentCircuitFlag.IsActive &&
                              !vanillaFallbackActive;
                activeGeneration = active ? poolGeneration : -1;
            }
        }

        public static void UpdateConfig(bool enableConcurrentHotPath, bool enableConstructorCacheOptimization)
        {
            lock (stateLock)
            {
                cachedEnableConcurrentHotPath = enableConcurrentHotPath;
                cachedEnableConstructorCache = enableConstructorCacheOptimization;
            }
            RefreshFastPathState();
        }

        public static bool IsConcurrentHotPathEnabled => cachedEnableConcurrentHotPath && !vanillaFallbackActive;
        public static bool IsVanillaFallbackActive => vanillaFallbackActive;
        public static bool IsConstructorCacheEnabled => cachedEnableConstructorCache && !constructorFallbackActive && ctorCacheCircuitFlag.IsActive;
        public static bool IsConstructorCacheFallbackActive => constructorFallbackActive;

        public static bool TryResetRuntimeState()
        {
            if (!cachedEnableConcurrentHotPath)
            {
                TungstenMod.Instance?.Api?.Logger?.Notification(
                    "[Tungsten] [ReusableCollectionPool] Concurrent hot-path disabled by config; startup reset skipped"
                );
                return false;
            }

            try
            {
                lock (stateLock)
                {
                    vanillaFallbackActive = false;
                    fallbackLogGate = 0;
                    poolGeneration = (poolGeneration + 1) & int.MaxValue;
                    nextDynamicSlot = DynamicSlotStart;
                }
                RefreshFastPathState();
                return true;
            }
            catch (Exception ex)
            {
                ForceVanillaFallback("runtime reset failed: " + ex.Message);
                return false;
            }
        }

        public static bool TryResetConstructorCacheState()
        {
            if (!cachedEnableConstructorCache)
            {
                TungstenMod.Instance?.Api?.Logger?.Notification(
                    "[Tungsten] [ReusableCollectionPoolCtorCache] Disabled by config; startup reset skipped"
                );
                return false;
            }

            try
            {
                lock (stateLock)
                {
                    constructorFallbackActive = false;
                    constructorFallbackLogGate = 0;
                }
                return true;
            }
            catch (Exception ex)
            {
                ForceConstructorCacheFallback("runtime reset failed: " + ex.Message);
                return false;
            }
        }

        public static void ForceVanillaFallback(string reason)
        {
            lock (stateLock)
            {
                vanillaFallbackActive = true;
                activeGeneration = -1;
            }
            OptimizationRuntimeCircuitBreaker.Disable("ReusableCollectionPoolConcurrentOptimization", reason, emitLog: false);
            if (Interlocked.CompareExchange(ref fallbackLogGate, 1, 0) == 0)
            {
                TungstenMod.Instance?.Api?.Logger?.Warning(
                    "[Tungsten] [ReusableCollectionPool] Falling back to vanilla allocation mode: " + reason
                );
            }
        }

        public static void ForceConstructorCacheFallback(string reason)
        {
            lock (stateLock)
            {
                constructorFallbackActive = true;
            }
            OptimizationRuntimeCircuitBreaker.Disable("ReusableCollectionPoolConstructorCacheOptimization", reason, emitLog: false);
            if (Interlocked.CompareExchange(ref constructorFallbackLogGate, 1, 0) == 0)
            {
                TungstenMod.Instance?.Api?.Logger?.Warning(
                    "[Tungsten] [ReusableCollectionPoolCtorCache] Falling back to Activator allocation mode: " + reason
                );
            }
        }

        /// <summary>
        /// Direct non-generic TLS reusable list lookup for a thread and slot index.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static List<T> GetList<T>(int slot)
        {
            int gen = activeGeneration;
            ThreadSlotBag bag = currentBag;
            if (bag == null || bag.Generation != gen || (uint)slot >= MaxSlots)
                return GetListSlow<T>(slot, gen);

            if (bag.Slots[slot] is not List<T> list)
                return GetListSlow<T>(slot, gen);

            list.Clear();
            if (list.Capacity > ThreadLocalHelper.EffectiveTrimThreshold)
                ThreadLocalHelper.TrimOversizeListSlow(list);

            return list;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static List<T> GetListSlow<T>(int slot, int gen)
        {
            if (gen < 0 || (uint)slot >= MaxSlots)
                return new List<T>();

            ThreadSlotBag bag = currentBag;
            if (bag == null || bag.Generation != gen)
            {
                bag = new ThreadSlotBag { Generation = gen };
                currentBag = bag;
            }

            if (bag.Slots[slot] is not List<T> list)
            {
                list = new List<T>();
                bag.Slots[slot] = list;
                return list;
            }

            list.Clear();
            return list;
        }

        /// <summary>
        /// Direct non-generic TLS reusable HashSet lookup for a thread and slot index.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static HashSet<T> GetHashSet<T>(int slot)
        {
            int gen = activeGeneration;
            ThreadSlotBag bag = currentBag;
            if (bag == null || bag.Generation != gen || (uint)slot >= MaxSlots)
                return GetHashSetSlow<T>(slot, gen);

            if (bag.Slots[slot] is not HashSet<T> set)
                return GetHashSetSlow<T>(slot, gen);

            set.Clear();
            ThreadLocalHelper.MaybeTrimHashSet(set);
            return set;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static HashSet<T> GetHashSetSlow<T>(int slot, int gen)
        {
            if (gen < 0 || (uint)slot >= MaxSlots)
                return new HashSet<T>();

            ThreadSlotBag bag = currentBag;
            if (bag == null || bag.Generation != gen)
            {
                bag = new ThreadSlotBag { Generation = gen };
                currentBag = bag;
            }

            if (bag.Slots[slot] is not HashSet<T> set)
            {
                set = new HashSet<T>();
                bag.Slots[slot] = set;
                return set;
            }

            set.Clear();
            return set;
        }

        /// <summary>
        /// Zero-boxing generic replacement for Enumerable.ToList using a thread-local reusable list.
        /// Matches Enumerable.ToList null-source semantics.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static List<T> ToList<T>(IEnumerable<T> source, int slot)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));

            List<T> list = GetList<T>(slot);
            list.AddRange(source);
            return list;
        }

        public static void ClearAll()
        {
            lock (stateLock)
            {
                poolGeneration = (poolGeneration + 1) & int.MaxValue;
                if (activeGeneration >= 0)
                {
                    activeGeneration = poolGeneration;
                }
            }
        }
    }
}
