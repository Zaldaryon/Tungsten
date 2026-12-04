using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Tungsten.Diagnostics;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace Tungsten.Optimizations;

/// <summary>
/// Optimizes ClassRegistry dictionaries after mod loading completes.
/// Calls TrimExcess() on all Dictionary fields to compact internal hash tables after bulk insertion,
/// reducing memory footprint and improving cache locality for subsequent lookups.
/// Impact: reduced memory waste (~2-4KB per dictionary), marginally faster lookups due to
/// better cache line utilization. One-time startup cost.
/// </summary>
public static class ClassRegistryFrozenOptimizer
{
    private const string CircuitKey = "ClassRegistryFrozenOptimization";
    private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);
    private static ICoreServerAPI api;
    private static volatile bool disabled;
    private static int disableLogGate;

    public static void Initialize(ICoreServerAPI serverApi, Harmony harmony)
    {
        api = serverApi;
        OptimizationStartupStatus.MarkPending(nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), "ModsAndConfigReady callback");
        serverApi.Event.ServerRunPhase(EnumServerRunPhase.ModsAndConfigReady, OptimizeRegistries);
    }

    private static void OptimizeRegistries()
    {
        if (disabled || !circuitFlag.IsActive)
        {
            OptimizationStartupStatus.RecordDeferredResult(
                nameof(TungstenConfig.EnableClassRegistryFrozenOptimization),
                "ClassRegistryCompaction",
                false,
                "disabled before the ModsAndConfigReady callback");
            return;
        }

        int trimmed = 0;
        try
        {
            var classRegistryType = AccessTools.TypeByName("Vintagestory.Common.ClassRegistry");
            if (classRegistryType == null)
            {
                OptimizationStartupStatus.RecordDeferredResult(nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), "ClassRegistryCompaction", false, "ClassRegistry type not found");
                api.Logger.Warning("[Tungsten] [ClassRegistryFrozenOptimization] Could not find ClassRegistry type");
                return;
            }

            var instance = GetClassRegistryInstance(classRegistryType);
            if (instance == null)
            {
                OptimizationStartupStatus.RecordDeferredResult(nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), "ClassRegistryCompaction", false, "ClassRegistry instance not found");
                api.Logger.Warning("[Tungsten] [ClassRegistryFrozenOptimization] Could not get ClassRegistry instance");
                return;
            }

            int totalEntries = 0;

            // Process all dictionary fields
            var fields = classRegistryType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            foreach (var field in fields)
            {
                if (!field.FieldType.IsGenericType) continue;
                var genDef = field.FieldType.GetGenericTypeDefinition();
                if (genDef != typeof(Dictionary<,>)) continue;

                var dict = field.GetValue(field.IsStatic ? null : instance);
                if (dict == null) continue;

                // Call TrimExcess() via reflection (generic method)
                var trimMethod = field.FieldType.GetMethod("TrimExcess", Type.EmptyTypes);
                if (trimMethod != null)
                {
                    trimMethod.Invoke(dict, null);
                    trimmed++;
                }

                // Get count for logging
                var countProp = field.FieldType.GetProperty("Count");
                int entryCount = 0;
                if (countProp != null)
                {
                    entryCount = (int)countProp.GetValue(dict);
                    totalEntries += entryCount;
                }
                DiagClassRegistryFrozen.OnDictionaryCompacted(entryCount);
            }

            if (trimmed > 0)
            {
                OptimizationStartupStatus.RecordDeferredResult(nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), "ClassRegistryCompaction", true);
                api.Logger.Notification($"[Tungsten] [ClassRegistryFrozenOptimization] Compacted {trimmed} dictionaries ({totalEntries} total entries)");
            }
            else
            {
                OptimizationStartupStatus.RecordDeferredResult(nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), "ClassRegistryCompaction", false, "no registry dictionaries were compacted");
            }
        }
        catch (Exception ex)
        {
            if (trimmed > 0)
            {
                OptimizationStartupStatus.RecordDeferredResult(nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), "ClassRegistryCompaction", true);
                OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), $"callback failed after compacting {trimmed} dictionaries: {ex.Message}");
            }
            else
            {
                OptimizationStartupStatus.RecordDeferredResult(nameof(TungstenConfig.EnableClassRegistryFrozenOptimization), "ClassRegistryCompaction", false, ex.Message);
            }
            Disable("exception: " + ex.Message);
        }
    }

    private static object GetClassRegistryInstance(Type classRegistryType)
    {
        // ServerMain.ClassRegistry is a public static field; no instance needed.
        var serverMainType = AccessTools.TypeByName("Vintagestory.Server.ServerMain");
        if (serverMainType != null)
        {
            try
            {
                var field = serverMainType.GetField("ClassRegistry", BindingFlags.Public | BindingFlags.Static);
                var val = field?.GetValue(null);
                if (val != null && val.GetType() == classRegistryType)
                    return val;
            }
            catch
            {
                // fall through to the IClassRegistryAPI path below
            }
        }

        // api.ClassRegistry returns a ClassRegistryAPI wrapper that holds the native
        // ClassRegistry in its internal `registry` field.
        try
        {
            var classRegApi = api.ClassRegistry;
            if (classRegApi != null)
            {
                if (classRegApi.GetType() == classRegistryType)
                    return classRegApi;

                var innerFields = classRegApi.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                foreach (var f in innerFields)
                {
                    if (f.FieldType == classRegistryType)
                    {
                        var val = f.GetValue(classRegApi);
                        if (val != null) return val;
                    }
                }
            }
        }
        catch
        {
            // no access path succeeded
        }

        return null;
    }

    private static void Disable(string reason)
    {
        disabled = true;
        OptimizationRuntimeCircuitBreaker.Disable(CircuitKey, reason, emitLog: false);
        if (Interlocked.CompareExchange(ref disableLogGate, 1, 0) == 0)
            TungstenMod.Instance?.Api?.Logger?.Warning($"[Tungsten] [ClassRegistryFrozenOptimization] Disabled: {reason}");
    }

    public static void Dispose()
    {
        disabled = false;
        disableLogGate = 0;
        api = null;
    }
}
