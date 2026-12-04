using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Vintagestory.API.Server;

namespace Tungsten.Optimizations;

/// <summary>
/// Eliminates list allocations in PhysicsManager method-local variables.
/// Targets: SendPositionsAndAnimations (3 lists) and SendTrackedEntitiesStateChanges (1 list).
/// Impact: ~420 allocations/minute eliminated (30Hz × 4 lists × threads).
/// </summary>
public static class PhysicsManagerMethodListOptimizer
{
    private const string CircuitKey = "PhysicsManagerMethodListOptimization";
    private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);
    private static ICoreServerAPI api;

    public static void Initialize(ICoreServerAPI serverApi, Harmony harmony)
    {
        api = serverApi;

        var physicsManagerType = AccessTools.TypeByName("Vintagestory.Server.PhysicsManager");
        if (physicsManagerType == null)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendPositionsAndAnimations", false, "PhysicsManager type not found");
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendTrackedEntitiesStateChanges", false, "PhysicsManager type not found");
            api.Logger.Warning("[Tungsten] PhysicsManagerMethodListOptimizer: Could not find PhysicsManager");
            return;
        }

        // Patch SendPositionsAndAnimations (3 list allocations)
        var sendPositionsMethod = AccessTools.Method(physicsManagerType, "SendPositionsAndAnimations");
        if (sendPositionsMethod != null)
        {
            harmony.Patch(sendPositionsMethod,
                transpiler: new HarmonyMethod(typeof(PhysicsManagerMethodListOptimizer), nameof(SendPositionsAndAnimations_Transpiler)));
        }
        else
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendPositionsAndAnimations", false, "target method not found");
        }

        // Patch SendTrackedEntitiesStateChanges (1 list allocation)
        var sendTrackedMethod = AccessTools.Method(physicsManagerType, "SendTrackedEntitiesStateChanges");
        if (sendTrackedMethod != null)
        {
            harmony.Patch(sendTrackedMethod,
                transpiler: new HarmonyMethod(typeof(PhysicsManagerMethodListOptimizer), nameof(SendTrackedEntitiesStateChanges_Transpiler)));
        }
        else
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendTrackedEntitiesStateChanges", false, "target method not found");
        }
    }

    public static IEnumerable<CodeInstruction> SendPositionsAndAnimations_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        int allocCount = 0;

        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor &&
                ctor.DeclaringType?.IsGenericType == true &&
                ctor.DeclaringType.GetGenericTypeDefinition() == typeof(List<>) &&
                ctor.GetParameters().Length == 0)
            {
                allocCount++;
            }
        }

        if (allocCount != 3)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendPositionsAndAnimations", false, $"expected 3 list allocations, found {allocCount}");
            api?.Logger.Warning($"[Tungsten] SendPositionsAndAnimations: Expected 3 list allocations, found {allocCount}. Optimization disabled.");
            return instructions;
        }

        var getReusableListGeneric = typeof(PhysicsManagerMethodListOptimizer)
            .GetMethod(nameof(GetReusableList), 1, new[] { typeof(int) });
        if (getReusableListGeneric == null)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendPositionsAndAnimations", false, "GetReusableList<T> method not found");
            api?.Logger.Warning("[Tungsten] SendPositionsAndAnimations: Could not resolve GetReusableList<T>. Optimization disabled.");
            return instructions;
        }

        int replaced = 0;

        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor &&
                ctor.DeclaringType?.IsGenericType == true &&
                ctor.DeclaringType.GetGenericTypeDefinition() == typeof(List<>) &&
                ctor.GetParameters().Length == 0)
            {
                ReplaceNewobjWithReusableList(codes, i, ctor.DeclaringType, getReusableListGeneric, ReusableCollectionPool.AllocateSlot());
                i++;
                replaced++;
                if (replaced >= 3) break;
            }
        }

        if (replaced == 3)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendPositionsAndAnimations", true);
            api?.Logger.Debug($"[Tungsten] SendPositionsAndAnimations: Replaced {replaced} list allocations");
        }
        else
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendPositionsAndAnimations", false, $"replaced {replaced} of 3 list allocations");
        }

        return codes;
    }

    public static IEnumerable<CodeInstruction> SendTrackedEntitiesStateChanges_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        int allocCount = 0;

        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor &&
                ctor.DeclaringType?.IsGenericType == true &&
                ctor.DeclaringType.GetGenericTypeDefinition() == typeof(List<>) &&
                ctor.GetParameters().Length == 0)
            {
                allocCount++;
            }
        }

        if (allocCount != 1)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendTrackedEntitiesStateChanges", false, $"expected 1 list allocation, found {allocCount}");
            api?.Logger.Warning($"[Tungsten] SendTrackedEntitiesStateChanges: Expected 1 list allocation, found {allocCount}. Optimization disabled.");
            return instructions;
        }

        var getReusableListGeneric = typeof(PhysicsManagerMethodListOptimizer)
            .GetMethod(nameof(GetReusableList), 1, new[] { typeof(int) });
        if (getReusableListGeneric == null)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendTrackedEntitiesStateChanges", false, "GetReusableList<T> method not found");
            api?.Logger.Warning("[Tungsten] SendTrackedEntitiesStateChanges: Could not resolve GetReusableList<T>. Optimization disabled.");
            return instructions;
        }

        int replaced = 0;

        for (int i = 0; i < codes.Count; i++)
        {
            if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor &&
                ctor.DeclaringType?.IsGenericType == true &&
                ctor.DeclaringType.GetGenericTypeDefinition() == typeof(List<>) &&
                ctor.GetParameters().Length == 0)
            {
                ReplaceNewobjWithReusableList(codes, i, ctor.DeclaringType, getReusableListGeneric, ReusableCollectionPool.AllocateSlot());
                replaced++;
                break; // Only replace first allocation
            }
        }

        if (replaced == 1)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendTrackedEntitiesStateChanges", true);
            api?.Logger.Debug($"[Tungsten] SendTrackedEntitiesStateChanges: Replaced {replaced} list allocation");
        }
        else
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization), "SendTrackedEntitiesStateChanges", false, "list allocation replacement was not applied");
        }

        return codes;
    }

    public static void Dispose()
    {
        ReusableCollectionPool.ClearAll();
        api = null;
    }

    private static void ReplaceNewobjWithReusableList(List<CodeInstruction> codes, int index, Type listType, MethodInfo getReusableListGeneric, int slot)
    {
        var elementType = listType.GetGenericArguments()[0];
        var getList = getReusableListGeneric.MakeGenericMethod(elementType);

        var original = codes[index];
        var pushSlot = new CodeInstruction(OpCodes.Ldc_I4, slot);
        pushSlot.labels.AddRange(original.labels);
        pushSlot.blocks.AddRange(original.blocks);

        codes[index] = pushSlot;
        codes.Insert(index + 1, new CodeInstruction(OpCodes.Call, getList));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
    public static List<T> GetReusableList<T>(int slot)
    {
        if (!circuitFlag.IsActive)
            return new List<T>();

        if (Tungsten.Diagnostics.DiagPhysicsManagerMethodList.enabled)
        {
            Tungsten.Diagnostics.DiagPhysicsManagerMethodList.OnTick();
            Tungsten.Diagnostics.DiagPhysicsManagerMethodList.OnAllocationAvoided();
        }
        return ReusableCollectionPool.GetList<T>(slot);
    }
}
