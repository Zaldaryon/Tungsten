using HarmonyLib;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.API.Util;

namespace Tungsten
{
    /// <summary>
    /// Eliminates LINQ iterator allocations in RecipeBase.MergeStacks (2 iterators/call)
    /// and RecipeBase.MatchWildcardIngredients (3 iterators/call).
    /// ~25-750 allocs/sec eliminated during active crafting.
    /// </summary>
    public static class RecipeBaseLinqOptimizer
    {
        private const string CircuitKey = "RecipeBaseLinqOptimization";
        private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);

        public static void Initialize(ICoreServerAPI api, Harmony harmony)
        {
            var recipeBaseType = AccessTools.TypeByName("Vintagestory.API.Common.RecipeBase");
            if (recipeBaseType == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableRecipeBaseLinqOptimization), "MergeStacks", false, "RecipeBase type not found");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableRecipeBaseLinqOptimization), "MatchWildcardIngredients", false, "RecipeBase type not found");
                api.Logger.Warning("[Tungsten] [RecipeBaseLinqOptimization] Could not find RecipeBase type");
                return;
            }

            var mergeStacks = AccessTools.Method(recipeBaseType, "MergeStacks");
            if (mergeStacks != null)
            {
                harmony.Patch(mergeStacks, prefix: new HarmonyMethod(typeof(RecipeBaseLinqOptimizer), nameof(MergeStacks_Prefix)));
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableRecipeBaseLinqOptimization), "MergeStacks", true);
            }
            else
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableRecipeBaseLinqOptimization), "MergeStacks", false, "target method not found");
                api.Logger.Warning("[Tungsten] [RecipeBaseLinqOptimization] Could not find MergeStacks method");
            }

            var matchWildcard = AccessTools.Method(recipeBaseType, "MatchWildcardIngredients");
            if (matchWildcard != null)
            {
                harmony.Patch(matchWildcard, prefix: new HarmonyMethod(typeof(RecipeBaseLinqOptimizer), nameof(MatchWildcardIngredients_Prefix)));
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableRecipeBaseLinqOptimization), "MatchWildcardIngredients", true);
            }
            else
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableRecipeBaseLinqOptimization), "MatchWildcardIngredients", false, "target method not found");
                api.Logger.Warning("[Tungsten] [RecipeBaseLinqOptimization] Could not find MatchWildcardIngredients method");
            }
        }

        /// <summary>
        /// Replaces slots.Select(slot => slot.Itemstack).OfType&lt;ItemStack&gt;() with a direct for-loop.
        /// Exceptions propagate directly so vanilla never re-runs over partially merged stacks.
        /// </summary>
        public static bool MergeStacks_Prefix(ItemSlot[] slots, List<ItemStack> stacks)
        {
            if (!circuitFlag.IsActive)
                return true;

            TungstenProfiler.Mark("tungsten-mergestacks");
            Diagnostics.DiagRecipeBaseLinq.OnIntercept();
            Diagnostics.DiagRecipeBaseLinq.OnAllocationAvoided(2);
            for (int i = 0; i < slots.Length; i++)
            {
                ItemStack suppliedStack = slots[i].Itemstack;
                if (suppliedStack == null) continue;

                ItemStack similarStack = null;
                for (int j = 0; j < stacks.Count; j++)
                {
                    if (stacks[j].Satisfies(suppliedStack))
                    {
                        similarStack = stacks[j];
                        break;
                    }
                }

                if (similarStack != null)
                {
                    similarStack.StackSize += suppliedStack.StackSize;
                }
                else
                {
                    stacks.Add(suppliedStack.Clone());
                }
            }

            return false;
        }

        /// <summary>
        /// Replaces ingredients.OfType&lt;IRecipeIngredient&gt;().Where(...) with a direct for-loop.
        /// Exceptions propagate directly so vanilla never re-runs after suppliedStacks removals.
        /// </summary>
        public static bool MatchWildcardIngredients_Prefix(RecipeBase __instance, List<ItemStack> suppliedStacks, IRecipeIngredient[] ingredients, ref bool __result)
        {
            if (!circuitFlag.IsActive)
                return true;

            TungstenProfiler.Mark("tungsten-matchwildcard");
            Diagnostics.DiagRecipeBaseLinq.OnIntercept();
            Diagnostics.DiagRecipeBaseLinq.OnAllocationAvoided(1);
            for (int i = 0; i < ingredients.Length; i++)
            {
                var ingredient = ingredients[i];
                if (ingredient == null) continue;
                if (ingredient.MatchingType == EnumRecipeMatchType.Exact) continue;

                bool found = false;
                int matchIndex = -1;

                for (int j = 0; j < suppliedStacks.Count; j++)
                {
                    ItemStack inputStack = suppliedStacks[j];

                    if (ingredient.Type == inputStack.Class &&
                        WildcardUtil.Match(ingredient.Code, inputStack.Collectible.Code, ingredient.AllowedVariants) &&
                        inputStack.StackSize >= ingredient.Quantity &&
                        ingredient.Tags.Matches(in inputStack.Collectible.Tags) &&
                        inputStack.Collectible.MatchesForCrafting(inputStack, __instance, ingredient))
                    {
                        found = true;
                        matchIndex = j;
                        break;
                    }
                }

                if (!found)
                {
                    __result = false;
                    return false;
                }

                suppliedStacks.RemoveAt(matchIndex);
            }

            __result = true;
            return false;
        }

        public static void Dispose()
        {
        }
    }
}
