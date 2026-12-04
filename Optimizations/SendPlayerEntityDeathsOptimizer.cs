using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Vintagestory.API.Server;

namespace Tungsten;

public class SendPlayerEntityDeathsOptimizer
{
    private const string CircuitKey = "SendPlayerEntityDeathsOptimization";
    private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);

    private readonly ICoreServerAPI api;
    private static ICoreServerAPI staticApi;
    private static volatile bool disabled;
    private static int failureCount;
    private static int disableLogGate;

    public SendPlayerEntityDeathsOptimizer(ICoreServerAPI api)
    {
        this.api = api;
        staticApi = api;

        // Static state survives into the next world of the same process; start clean
        disabled = false;
        disableLogGate = 0;
    }

    /// <summary>
    /// Marks this optimizer disabled if initialization fails without clearing shared pools.
    /// </summary>
    public void CleanupOnFailure()
    {
        api?.Logger?.Debug("[Tungsten] [SendPlayerEntityDeathsOptimization] CleanupOnFailure: disabling optimizer");
        disabled = true;
    }

    public static int GetFailureCount()
    {
        return failureCount;
    }

    public static string GetRuntimeStatus()
    {
        if (disabled)
            return "disabled (optimization-local)";

        if (!circuitFlag.IsActive)
            return "disabled by circuit-breaker";

        return "active";
    }

    public void ApplyPatches(Harmony harmony)
    {
        if (!circuitFlag.IsActive)
            return;

        var entitySimulationType = AccessTools.TypeByName("Vintagestory.Server.ServerSystemEntitySimulation");
        var sendPlayerEntityDeathsMethod = AccessTools.Method(entitySimulationType, "SendPlayerEntityDeaths");

        if (sendPlayerEntityDeathsMethod == null)
        {
            Disable("Target method SendPlayerEntityDeaths not found");
            return;
        }

        try
        {
            var transpiler = new HarmonyMethod(typeof(SendPlayerEntityDeathsOptimizer), nameof(Transpiler));
            harmony.Patch(sendPlayerEntityDeathsMethod, transpiler: transpiler);
        }
        catch (Exception ex)
        {
            Disable($"Patch registration failed: {ex.GetType().Name} {ex.Message}");
        }
    }

    public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
    {
        var codes = new List<CodeInstruction>(instructions);
        var toReusableListGeneric = Array.Find(
            typeof(SendPlayerEntityDeathsOptimizer).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static),
            m => m.Name == nameof(ToReusableList) && m.IsGenericMethodDefinition);
        if (toReusableListGeneric == null)
        {
            Disable("Could not resolve SendPlayerEntityDeathsOptimizer.ToReusableList<T>");
            return instructions;
        }

        var toListCount = 0;
        var replacementCount = 0;

        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode == OpCodes.Call && codes[i].operand is System.Reflection.MethodInfo method)
            {
                if (method.Name == "ToList" && method.DeclaringType == typeof(Enumerable))
                    toListCount++;
            }
        }

        if (toListCount != 1)
        {
            Disable($"Expected 1 Enumerable.ToList call, found {toListCount}");
            return instructions;
        }

        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode == OpCodes.Call && codes[i].operand is System.Reflection.MethodInfo method)
            {
                if (method.Name == "ToList" && method.DeclaringType == typeof(Enumerable))
                {
                    var elementType = method.GetGenericArguments()[0];
                    var toReusableList = toReusableListGeneric.MakeGenericMethod(elementType);
                    var original = codes[i];
                    int slot = ReusableCollectionPool.AllocateSlot();

                    var pushSlot = new CodeInstruction(OpCodes.Ldc_I4, slot);
                    pushSlot.labels.AddRange(original.labels);
                    pushSlot.blocks.AddRange(original.blocks);

                    codes[i] = pushSlot;
                    codes.Insert(i + 1, new CodeInstruction(OpCodes.Call, toReusableList));
                    replacementCount++;
                    break;
                }
            }
        }

        if (replacementCount != 1)
        {
            Disable("Could not replace Enumerable.ToList call");
            return instructions;
        }

        OptimizationStartupStatus.RecordTarget(
            nameof(TungstenConfig.EnableSendPlayerEntityDeathsOptimization),
            __originalMethod?.Name ?? "SendPlayerEntityDeaths",
            true);
        return codes;
    }

    public static List<T> ToReusableList<T>(IEnumerable<T> source, int slot)
    {
        if (disabled || !circuitFlag.IsActive)
            return source.ToList();

        if (Diagnostics.DiagSendPlayerEntityDeaths.enabled)
            Diagnostics.DiagSendPlayerEntityDeaths.OnIntercept();

        return ReusableCollectionPool.ToList(source, slot);
    }

    public static void Dispose()
    {
        disabled = false;
        staticApi = null;
    }

    private static void Disable(string reason)
    {
        Interlocked.Increment(ref failureCount);
        disabled = true;
        OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableSendPlayerEntityDeathsOptimization), "SendPlayerEntityDeaths", false, reason);
        OptimizationRuntimeCircuitBreaker.Disable(CircuitKey, reason, emitLog: false);

        if (Interlocked.CompareExchange(ref disableLogGate, 1, 0) == 0)
        {
            staticApi?.Logger?.Warning("[Tungsten] [SendPlayerEntityDeathsOptimization] Disabled and falling back to vanilla: " + reason);
        }
    }
}
