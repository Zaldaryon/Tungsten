using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using System.Threading;
using Tungsten.Diagnostics;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Server;

namespace Tungsten
{
    /// <summary>
    /// Eliminates the per-call List&lt;Entity&gt; allocation in GameMain.GetEntitiesAround.
    /// The intermediate list is reused via ThreadLocal; the .ToArray() remains (callers hold array references).
    /// ~300-450 calls/sec continuous on a 10-player server.
    ///
    /// Safety: the caller's matches predicate runs while the list is being filled and may call
    /// GetEntitiesAround again on the same thread. The list is taken out of its slot for the whole
    /// call and only put back after ToArray, so a nested call finds the slot empty and allocates its
    /// own list, exactly like vanilla. No list is shared between calls that overlap.
    /// </summary>
    public class GetEntitiesAroundOptimizer
    {
        private readonly ICoreServerAPI api;
        private static readonly ThreadLocal<List<Entity>> reusableEntityList = new(() => new List<Entity>(200));

        public GetEntitiesAroundOptimizer(ICoreServerAPI api)
        {
            this.api = api;
            ThreadLocalRegistry.Register(reusableEntityList);
        }

        public void CleanupOnFailure()
        {
            ThreadLocalRegistry.Unregister(reusableEntityList);
        }

        public void ApplyPatches(Harmony harmony)
        {
            var gameMainType = AccessTools.TypeByName("Vintagestory.Common.GameMain");
            if (gameMainType == null)
            {
                api.Logger.Warning("[Tungsten] [GetEntitiesAroundOptimization] Could not find GameMain type");
                return;
            }

            var method = AccessTools.Method(gameMainType, "GetEntitiesAround");
            if (method == null)
            {
                api.Logger.Warning("[Tungsten] [GetEntitiesAroundOptimization] Could not find GetEntitiesAround method");
                return;
            }

            var transpiler = AccessTools.Method(typeof(GetEntitiesAroundOptimizer), nameof(GetEntitiesAround_Transpiler));
            harmony.Patch(method, transpiler: new HarmonyMethod(transpiler));
        }

        public static IEnumerable<CodeInstruction> GetEntitiesAround_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var original = new List<CodeInstruction>(instructions);
            var codes = new List<CodeInstruction>(original);
            var rentList = AccessTools.Method(typeof(GetEntitiesAroundOptimizer), nameof(RentEntityList));
            var returnAsArray = AccessTools.Method(typeof(GetEntitiesAroundOptimizer), nameof(ReturnEntityListAsArray));
            var toArray = AccessTools.Method(typeof(List<Entity>), nameof(List<Entity>.ToArray));
            int rented = 0;
            int returned = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is System.Reflection.ConstructorInfo ctor &&
                    ctor.DeclaringType == typeof(List<Entity>) &&
                    ctor.GetParameters().Length == 0)
                {
                    codes[i] = new CodeInstruction(OpCodes.Call, rentList)
                    {
                        labels = codes[i].labels,
                        blocks = codes[i].blocks
                    };
                    rented++;
                }
                else if (codes[i].opcode == OpCodes.Callvirt && Equals(codes[i].operand, toArray))
                {
                    codes[i] = new CodeInstruction(OpCodes.Call, returnAsArray)
                    {
                        labels = codes[i].labels,
                        blocks = codes[i].blocks
                    };
                    returned++;
                }
            }

            if (rented != 1 || returned != 1)
            {
                TungstenMod.Instance?.Api?.Logger?.Warning($"[Tungsten] [GetEntitiesAroundOptimization] Expected 1 list allocation and 1 ToArray, found {rented} and {returned}. Leaving vanilla code unchanged.");
                return original;
            }

            return codes;
        }

        public static List<Entity> RentEntityList()
        {
            var list = ThreadLocalHelper.Rent(reusableEntityList, out bool reused);
            if (reused)
                Diagnostics.DiagGetEntitiesAround.OnReuse();
            else
                Diagnostics.DiagGetEntitiesAround.OnRecursionFallback();
            return list;
        }

        public static Entity[] ReturnEntityListAsArray(List<Entity> list)
        {
            return ThreadLocalHelper.ReturnAsArray(reusableEntityList, list);
        }
    }
}
