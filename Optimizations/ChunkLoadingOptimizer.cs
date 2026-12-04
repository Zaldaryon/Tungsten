using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace Tungsten
{
    public class ChunkLoadingOptimizer
    {
        private readonly ICoreServerAPI api;

        private static ThreadLocal<List<long>> reusableRequestList;
        public ChunkLoadingOptimizer(ICoreServerAPI api)
        {
            this.api = api;

            ThreadLocalRegistry.Register(ref reusableRequestList, () => new List<long>(200));
        }

        public void CleanupOnFailure()
        {
            ThreadLocalRegistry.Unregister(reusableRequestList);
        }

        public void ApplyPatches(Harmony harmony)
        {
            var supplyChunksType = AccessTools.TypeByName("Vintagestory.Server.ServerSystemSupplyChunks");
            if (supplyChunksType == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableChunkLoadingOptimization), "moveRequestsToGeneratingQueue", false, "ServerSystemSupplyChunks type not found");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableChunkLoadingOptimization), "deleteChunkColumns", false, "ServerSystemSupplyChunks type not found");
                api.Logger.Warning("[Tungsten] [ChunkLoadingOptimizer] Could not find ServerSystemSupplyChunks type");
                return;
            }

            var moveRequestsMethod = AccessTools.Method(supplyChunksType, "moveRequestsToGeneratingQueue");
            if (moveRequestsMethod != null)
            {
                harmony.Patch(moveRequestsMethod, 
                    transpiler: new HarmonyMethod(typeof(ChunkLoadingOptimizer), nameof(MoveRequests_Transpiler)));
            }
            else
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableChunkLoadingOptimization), "moveRequestsToGeneratingQueue", false, "target method not found");
            }

            var deleteChunksMethod = AccessTools.Method(supplyChunksType, "deleteChunkColumns");
            if (deleteChunksMethod != null)
            {
                harmony.Patch(deleteChunksMethod,
                    transpiler: new HarmonyMethod(typeof(ChunkLoadingOptimizer), nameof(DeleteChunks_Transpiler)));
            }
            else
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableChunkLoadingOptimization), "deleteChunkColumns", false, "target method not found");
            }
        }

        public static IEnumerable<CodeInstruction> MoveRequests_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            var listLongType = typeof(List<long>);
            int allocCount = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor)
                {
                    if (ctor.DeclaringType == listLongType && ctor.GetParameters().Length == 0)
                        allocCount++;
                }
            }

            if (allocCount != 1)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableChunkLoadingOptimization), "moveRequestsToGeneratingQueue", false, $"expected 1 List<long> allocation, found {allocCount}");
                TungstenMod.Instance?.Api?.Logger?.Warning(
                    $"[Tungsten] [ChunkLoadingOptimizer] moveRequestsToGeneratingQueue: Expected 1 List<long> allocation, found {allocCount}. Optimization disabled.");
                return instructions;
            }

            bool replaced = false;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor)
                {
                    if (ctor.DeclaringType == listLongType && ctor.GetParameters().Length == 0)
                    {
                        var replacement = new CodeInstruction(OpCodes.Call,
                            AccessTools.Method(typeof(ChunkLoadingOptimizer), nameof(GetReusableRequestList)));
                        replacement.labels.AddRange(codes[i].labels);
                        replacement.blocks.AddRange(codes[i].blocks);
                        codes[i] = replacement;
                        replaced = true;
                        break;
                    }
                }
            }

            OptimizationStartupStatus.RecordTarget(
                nameof(TungstenConfig.EnableChunkLoadingOptimization),
                "moveRequestsToGeneratingQueue",
                replaced,
                replaced ? null : "allocation instruction not found");
            return codes;
        }

        public static IEnumerable<CodeInstruction> DeleteChunks_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            int listAllocCount = 0;
            int setAllocCount = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor)
                {
                    if (ctor.DeclaringType != null &&
                        ctor.DeclaringType.IsGenericType &&
                        ctor.DeclaringType.GetGenericTypeDefinition() == typeof(List<>) &&
                        ctor.GetParameters().Length == 0)
                    {
                        listAllocCount++;
                    }
                    else if (ctor.DeclaringType != null &&
                             ctor.DeclaringType.IsGenericType &&
                             ctor.DeclaringType.GetGenericTypeDefinition() == typeof(HashSet<>) &&
                             ctor.GetParameters().Length == 0)
                    {
                        setAllocCount++;
                    }
                }
            }

            if (listAllocCount != 2 || setAllocCount != 1)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableChunkLoadingOptimization), "deleteChunkColumns", false, $"expected 2 List<> and 1 HashSet<> allocations, found {listAllocCount} and {setAllocCount}");
                TungstenMod.Instance?.Api?.Logger?.Warning(
                    $"[Tungsten] [ChunkLoadingOptimizer] deleteChunkColumns: Expected 2 List<> and 1 HashSet<> allocations, found {listAllocCount} and {setAllocCount}. Optimization disabled.");
                return instructions;
            }

            var getListGeneric = typeof(ReusableCollectionPool)
                .GetMethod(nameof(ReusableCollectionPool.GetList), 1, new[] { typeof(int) });
            var getSetGeneric = typeof(ReusableCollectionPool)
                .GetMethod(nameof(ReusableCollectionPool.GetHashSet), 1, new[] { typeof(int) });
            if (getListGeneric == null || getSetGeneric == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableChunkLoadingOptimization), "deleteChunkColumns", false, "reusable collection methods not found");
                TungstenMod.Instance?.Api?.Logger?.Warning(
                    "[Tungsten] [ChunkLoadingOptimizer] deleteChunkColumns: Could not resolve ReusableCollectionPool methods. Optimization disabled.");
                return instructions;
            }

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor)
                {
                    if (ctor.DeclaringType != null &&
                        ctor.DeclaringType.IsGenericType &&
                        ctor.DeclaringType.GetGenericTypeDefinition() == typeof(List<>) &&
                        ctor.GetParameters().Length == 0)
                    {
                        ReplaceNewobjWithReusableCollection(codes, i, ctor.DeclaringType, getListGeneric, ReusableCollectionPool.AllocateSlot());
                        i++;
                    }
                    else if (ctor.DeclaringType != null &&
                             ctor.DeclaringType.IsGenericType &&
                             ctor.DeclaringType.GetGenericTypeDefinition() == typeof(HashSet<>) &&
                             ctor.GetParameters().Length == 0)
                    {
                        ReplaceNewobjWithReusableCollection(codes, i, ctor.DeclaringType, getSetGeneric, ReusableCollectionPool.AllocateSlot());
                        i++;
                    }
                }
            }

            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableChunkLoadingOptimization), "deleteChunkColumns", true);
            return codes;
        }

        public static List<long> GetReusableRequestList()
        {
            if (Diagnostics.DiagChunkLoading.enabled)
            {
                Diagnostics.DiagChunkLoading.OnChunkProcessed();
                Diagnostics.DiagChunkLoading.OnAllocationAvoided();
            }
            return ThreadLocalHelper.GetAndClear(reusableRequestList);
        }

        private static void ReplaceNewobjWithReusableCollection(List<CodeInstruction> codes, int index, Type collectionType, MethodInfo genericMethod, int slot)
        {
            var elementType = collectionType.GetGenericArguments()[0];
            var closedMethod = genericMethod.MakeGenericMethod(elementType);

            var original = codes[index];
            var pushSlot = new CodeInstruction(OpCodes.Ldc_I4, slot);
            pushSlot.labels.AddRange(original.labels);
            pushSlot.blocks.AddRange(original.blocks);

            codes[index] = pushSlot;
            codes.Insert(index + 1, new CodeInstruction(OpCodes.Call, closedMethod));
        }
    }
}
