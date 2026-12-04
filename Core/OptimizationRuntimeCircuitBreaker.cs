using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Tungsten
{
    /// <summary>
    /// Per-optimization circuit-breaker handle readable in a single volatile load on hot paths.
    /// </summary>
    public sealed class CircuitBreakerFlag
    {
        internal volatile bool active;

        internal CircuitBreakerFlag(bool initialActive)
        {
            active = initialActive;
        }

        public bool IsActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => active;
        }
    }

    /// <summary>
    /// Uniform runtime circuit-breaker for optimization paths.
    /// When enabled, a failing optimization key is degraded to vanilla-safe behavior for the rest of runtime.
    /// </summary>
    public static class OptimizationRuntimeCircuitBreaker
    {
        private static readonly Lock stateLock = new();
        private static readonly CircuitBreakerFlag alwaysActiveFlag = new(true);
        private static volatile bool enabled = true;
        private static readonly ConcurrentDictionary<string, byte> disabledKeys = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, string> disabledReasons = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> perKeyLogGates = new(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, CircuitBreakerFlag> flags = new(StringComparer.OrdinalIgnoreCase);
        private static int resetLogGate;

        public static void UpdateConfig(bool isEnabled)
        {
            lock (stateLock)
            {
                enabled = isEnabled;
                if (!isEnabled)
                {
                    disabledKeys.Clear();
                    disabledReasons.Clear();
                    perKeyLogGates.Clear();
                    resetLogGate = 0;
                    foreach (CircuitBreakerFlag flag in flags.Values)
                    {
                        flag.active = true;
                    }
                }
                else
                {
                    foreach ((string key, CircuitBreakerFlag flag) in flags)
                    {
                        flag.active = !disabledKeys.ContainsKey(key);
                    }
                }
            }

            ReusableCollectionPool.RefreshFastPathState();
        }

        public static bool Enabled => enabled;

        /// <summary>
        /// Returns a cached flag handle for hot-path checks without per-call dictionary lookups.
        /// </summary>
        public static CircuitBreakerFlag GetFlag(string optimizationKey)
        {
            if (string.IsNullOrWhiteSpace(optimizationKey))
                return alwaysActiveFlag;

            if (flags.TryGetValue(optimizationKey, out CircuitBreakerFlag existing))
                return existing;

            lock (stateLock)
            {
                if (flags.TryGetValue(optimizationKey, out existing))
                    return existing;

                var created = new CircuitBreakerFlag(!enabled || !disabledKeys.ContainsKey(optimizationKey));
                flags[optimizationKey] = created;
                return created;
            }
        }

        public static bool ShouldRun(string optimizationKey)
        {
            if (!enabled || string.IsNullOrWhiteSpace(optimizationKey))
                return true;

            return !disabledKeys.ContainsKey(optimizationKey);
        }

        public static bool TryResetState()
        {
            if (!enabled)
            {
                TungstenMod.Instance?.Api?.Logger?.Notification(
                    "[Tungsten] [RuntimeCircuitBreaker] Disabled by config; startup reset skipped"
                );
                return false;
            }

            try
            {
                lock (stateLock)
                {
                    disabledKeys.Clear();
                    disabledReasons.Clear();
                    perKeyLogGates.Clear();
                    resetLogGate = 0;
                    foreach (CircuitBreakerFlag flag in flags.Values)
                    {
                        flag.active = true;
                    }
                }

                ReusableCollectionPool.RefreshFastPathState();
                return true;
            }
            catch (Exception ex)
            {
                if (Interlocked.CompareExchange(ref resetLogGate, 1, 0) == 0)
                {
                    TungstenMod.Instance?.Api?.Logger?.Warning(
                        "[Tungsten] [RuntimeCircuitBreaker] Reset failed: " + ex.Message
                    );
                }
                return false;
            }
        }

        public static void Disable(string optimizationKey, string reason, bool emitLog = true)
        {
            if (string.IsNullOrWhiteSpace(optimizationKey))
                return;

            bool shouldLog = false;
            bool refreshPool = false;

            lock (stateLock)
            {
                if (!enabled)
                    return;

                disabledKeys[optimizationKey] = 1;
                disabledReasons[optimizationKey] = string.IsNullOrWhiteSpace(reason) ? "no reason reported" : reason;
                if (flags.TryGetValue(optimizationKey, out CircuitBreakerFlag flag))
                {
                    flag.active = false;
                }
                else
                {
                    flags[optimizationKey] = new CircuitBreakerFlag(false);
                }

                refreshPool = string.Equals(optimizationKey, "ReusableCollectionPoolConcurrentOptimization", StringComparison.OrdinalIgnoreCase)
                           || string.Equals(optimizationKey, "ThreadLocalCollectionReuseCore", StringComparison.OrdinalIgnoreCase);

                if (emitLog && perKeyLogGates.TryAdd(optimizationKey, 1))
                {
                    shouldLog = true;
                }
            }

            if (refreshPool)
            {
                ReusableCollectionPool.RefreshFastPathState();
            }

            if (shouldLog)
            {
                TungstenMod.Instance?.Api?.Logger?.Warning(
                    "[Tungsten] [RuntimeCircuitBreaker] Disabled optimization and falling back to vanilla path: "
                    + optimizationKey + " (" + reason + ")"
                );
            }
        }

        public static string GetStatusSummary()
        {
            if (!enabled)
                return "CircuitBreaker=OFF";

            int degradedCount = disabledKeys.Count;
            if (degradedCount == 0)
                return "CircuitBreaker=ON (degraded=0)";

            string degradedList = string.Join(", ", disabledKeys.Keys.OrderBy(x => x, StringComparer.OrdinalIgnoreCase));
            return "CircuitBreaker=ON (degraded=" + degradedCount + ": " + degradedList + ")";
        }

        public static bool TryGetDisabledReason(string optimizationKey, out string reason)
        {
            if (string.IsNullOrWhiteSpace(optimizationKey))
            {
                reason = null;
                return false;
            }

            return disabledReasons.TryGetValue(optimizationKey, out reason);
        }
    }
}
