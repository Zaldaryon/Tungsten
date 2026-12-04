using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Tungsten;

/// <summary>
/// Tracks what each optimization actually installed during this server session,
/// separately from the config that will be read on the next restart.
/// </summary>
internal static class OptimizationStartupStatus
{
    private enum PatchState
    {
        NotReported,
        Active,
        Partial,
        Failed,
        Skipped,
        Pending,
        ConfigDisabled,
        ManifestDisabled
    }

    private sealed class TargetResult
    {
        public bool Applied;
        public string Reason;
    }

    private sealed class Entry
    {
        public string[] CircuitBreakerKeys;
        public bool EnabledAtStartup;
        public bool ManifestDisabled;
        public int ExpectedTargets;
        public bool IsDeferred;
        public string DeferredReason;
        public string FailureReason;
        public PatchState State;
        public readonly Dictionary<string, TargetResult> Targets = new(StringComparer.Ordinal);
    }

    private static readonly Lock stateLock = new();
    private static readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);

    public static void Reset()
    {
        lock (stateLock)
        {
            entries.Clear();
        }
    }

    public static void Configure(
        string key,
        bool enabled,
        bool manifestDisabled,
        int expectedTargets,
        params string[] circuitBreakerKeys)
    {
        lock (stateLock)
        {
            entries[key] = new Entry
            {
                CircuitBreakerKeys = circuitBreakerKeys ?? Array.Empty<string>(),
                EnabledAtStartup = enabled,
                ManifestDisabled = manifestDisabled,
                ExpectedTargets = Math.Max(0, expectedTargets),
                State = !enabled
                    ? PatchState.ConfigDisabled
                    : manifestDisabled
                        ? PatchState.ManifestDisabled
                        : PatchState.NotReported
            };
        }
    }

    public static void RecordTarget(string key, string target, bool applied, string reason = null)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(target))
            return;

        lock (stateLock)
        {
            if (!entries.TryGetValue(key, out Entry entry))
                return;

            entry.Targets[target] = new TargetResult
            {
                Applied = applied,
                Reason = applied ? null : NormalizeReason(reason)
            };

            if (!entry.IsDeferred)
                RefreshState(entry);
        }
    }

    public static void MarkInitializationFailed(string key, string reason)
    {
        lock (stateLock)
        {
            if (!entries.TryGetValue(key, out Entry entry))
                return;

            entry.IsDeferred = false;
            entry.DeferredReason = null;
            entry.FailureReason = NormalizeReason(reason);
            RefreshState(entry);
        }
    }

    public static void MarkSkipped(string key, string reason)
    {
        lock (stateLock)
        {
            if (!entries.TryGetValue(key, out Entry entry))
                return;

            entry.State = PatchState.Skipped;
            entry.FailureReason = NormalizeReason(reason);
        }
    }

    public static void MarkPending(string key, string reason)
    {
        lock (stateLock)
        {
            if (!entries.TryGetValue(key, out Entry entry))
                return;

            entry.IsDeferred = true;
            entry.DeferredReason = NormalizeReason(reason);
            entry.State = PatchState.Pending;
        }
    }

    public static void RecordDeferredResult(string key, string target, bool applied, string reason = null)
    {
        lock (stateLock)
        {
            if (!entries.TryGetValue(key, out Entry entry))
                return;

            entry.IsDeferred = false;
            entry.Targets[target] = new TargetResult
            {
                Applied = applied,
                Reason = applied ? null : NormalizeReason(reason)
            };
            RefreshState(entry);
        }
    }

    public static void CompleteStartup()
    {
        lock (stateLock)
        {
            foreach (Entry entry in entries.Values)
            {
                if (entry.State is PatchState.ConfigDisabled or PatchState.ManifestDisabled or PatchState.Skipped or PatchState.Pending)
                    continue;

                RefreshState(entry);
            }
        }
    }

    public static string Format(string key, bool configuredNow)
    {
        lock (stateLock)
        {
            if (!entries.TryGetValue(key, out Entry entry))
                return $"Config={(configuredNow ? "ON" : "OFF")}; Patch=UNKNOWN (status unavailable)";

            string config = configuredNow ? "ON" : "OFF";
            if (configuredNow != entry.EnabledAtStartup)
                config += " (restart required)";

            return $"Config={config}; Patch={FormatPatchState(entry)}";
        }
    }

    public static string BuildSummary()
    {
        lock (stateLock)
        {
            int active = 0;
            int pending = 0;
            int skipped = 0;
            int partial = 0;
            int failed = 0;
            int configDisabled = 0;
            int manifestDisabled = 0;
            int runtimeDisabled = 0;

            foreach (Entry entry in entries.Values)
            {
                if (!entry.EnabledAtStartup)
                {
                    configDisabled++;
                    continue;
                }

                if (entry.ManifestDisabled)
                {
                    manifestDisabled++;
                    continue;
                }

                switch (entry.State)
                {
                    case PatchState.Active:
                        if (TryGetCircuitBreakerReason(entry, out _, out _))
                            runtimeDisabled++;
                        else
                            active++;
                        break;
                    case PatchState.Pending:
                        pending++;
                        break;
                    case PatchState.Skipped:
                        skipped++;
                        break;
                    case PatchState.Partial:
                        partial++;
                        break;
                    case PatchState.Failed:
                    case PatchState.NotReported:
                        failed++;
                        break;
                }
            }

            return $"Initialized (active={active}/{entries.Count}, pending={pending}, skipped={skipped}, partial={partial}, failed={failed}, runtime-disabled={runtimeDisabled}, config-off={configDisabled}, IL-mismatch={manifestDisabled})";
        }
    }

    private static void RefreshState(Entry entry)
    {
        if (!entry.EnabledAtStartup)
        {
            entry.State = PatchState.ConfigDisabled;
            return;
        }

        if (entry.ManifestDisabled)
        {
            entry.State = PatchState.ManifestDisabled;
            return;
        }

        if (entry.State == PatchState.Skipped || entry.IsDeferred)
            return;

        int applied = entry.Targets.Values.Count(target => target.Applied);
        int failed = entry.Targets.Count - applied;

        if (!string.IsNullOrEmpty(entry.FailureReason))
            failed++;

        if (applied >= entry.ExpectedTargets && failed == 0)
        {
            entry.State = PatchState.Active;
        }
        else if (applied > 0)
        {
            entry.State = PatchState.Partial;
        }
        else if (failed > 0)
        {
            entry.State = PatchState.Failed;
        }
        else
        {
            entry.State = PatchState.NotReported;
        }
    }

    private static string FormatPatchState(Entry entry)
    {
        if (!entry.EnabledAtStartup || entry.State == PatchState.ConfigDisabled)
            return "OFF (config disabled at startup)";

        if (entry.ManifestDisabled || entry.State == PatchState.ManifestDisabled)
            return "OFF (IL mismatch)";

        if (entry.State == PatchState.Skipped)
            return "OFF (skipped: " + entry.FailureReason + ")";

        if (entry.State == PatchState.Pending)
            return "PENDING (" + entry.DeferredReason + ")";

        int applied = entry.Targets.Values.Count(target => target.Applied);
        int failed = entry.Targets.Count - applied;
        string detail = GetFailureDetail(entry);
        bool runtimeDisabled = TryGetCircuitBreakerReason(entry, out string key, out string reason);

        if (runtimeDisabled && entry.State == PatchState.Active)
            return $"OFF (runtime circuit-breaker: {key}: {reason})";

        if (runtimeDisabled && entry.State == PatchState.Partial)
            return $"PARTIAL ({applied}/{entry.ExpectedTargets} targets applied; runtime circuit-breaker: {key}: {reason})";

        if (runtimeDisabled && entry.State is PatchState.Failed or PatchState.NotReported)
            return $"OFF (runtime circuit-breaker: {key}: {reason})";

        return entry.State switch
        {
            PatchState.Active => $"ON ({applied} {(applied == 1 ? "target" : "targets")} applied)",
            PatchState.Partial => $"PARTIAL ({applied}/{entry.ExpectedTargets} targets applied{(failed > 0 ? $", failed={failed}" : string.Empty)}{(detail == null ? string.Empty : "; " + detail)})",
            PatchState.Failed => "OFF (" + (detail ?? "no patch result was reported") + ")",
            _ => "OFF (patch result not reported)"
        };
    }

    private static string GetFailureDetail(Entry entry)
    {
        if (!string.IsNullOrEmpty(entry.FailureReason))
            return entry.FailureReason;

        return entry.Targets.Values
            .Where(target => !target.Applied && !string.IsNullOrEmpty(target.Reason))
            .Select(target => target.Reason)
            .FirstOrDefault();
    }

    private static bool TryGetCircuitBreakerReason(Entry entry, out string key, out string reason)
    {
        foreach (string circuitBreakerKey in entry.CircuitBreakerKeys)
        {
            if (OptimizationRuntimeCircuitBreaker.TryGetDisabledReason(circuitBreakerKey, out reason))
            {
                key = circuitBreakerKey;
                return true;
            }
        }

        key = null;
        reason = null;
        return false;
    }

    private static string NormalizeReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            return "no reason reported";

        return reason.Length <= 180 ? reason : reason.Substring(0, 177) + "...";
    }
}
