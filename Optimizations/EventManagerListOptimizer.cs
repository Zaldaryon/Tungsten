using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Vintagestory.API.MathTools;

namespace Tungsten
{
    public class EventManagerListOptimizer
    {
        private const string CircuitKey = "EventManagerListOptimization";
        private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);

        private static ThreadLocal<List<BlockPos>> reusableBlockPosList;
        private static volatile bool disabled;
        private static int disableLogGate;
        private static int patchFailureCount;

        /// <summary>
        /// Cleanup ThreadLocal registrations if initialization fails.
        /// </summary>
        public static void CleanupOnFailure()
        {
            ThreadLocalRegistry.Unregister(reusableBlockPosList);
        }

        public static void ApplyPatches(Harmony harmony)
        {
            // Static state survives into the next world of the same process; start clean
            disabled = false;
            disableLogGate = 0;
            patchFailureCount = 0;
            ThreadLocalRegistry.Register(ref reusableBlockPosList, () => new List<BlockPos>());

            var eventManagerType = AccessTools.TypeByName("Vintagestory.Common.EventManager");
            if (eventManagerType == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), "TriggerGameTick", false, "EventManager type not found");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), "TriggerGameTickDebug", false, "EventManager type not found");
                TungstenMod.Instance?.Api?.Logger?.Warning("[Tungsten] EventManagerListOptimizer: Could not find EventManager type");
                return;
            }

            var triggerGameTickMethod = AccessTools.Method(
                eventManagerType,
                "TriggerGameTick",
                new[] { typeof(long), typeof(Vintagestory.API.Common.IWorldAccessor) }
            );

            var triggerGameTickDebugMethod = AccessTools.Method(
                eventManagerType,
                "TriggerGameTickDebug",
                new[] { typeof(long), typeof(Vintagestory.API.Common.IWorldAccessor) }
            );

            if (triggerGameTickMethod == null || triggerGameTickDebugMethod == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), "TriggerGameTick", false, "required EventManager method not found");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), "TriggerGameTickDebug", false, "required EventManager method not found");
                TungstenMod.Instance?.Api?.Logger?.Warning("[Tungsten] EventManagerListOptimizer: Required methods not found on EventManager");
                return;
            }

            if (triggerGameTickMethod.ReturnType != typeof(void) || triggerGameTickDebugMethod.ReturnType != typeof(void))
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), "TriggerGameTick", false, "method signature changed");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), "TriggerGameTickDebug", false, "method signature changed");
                Disable("TriggerGameTick signature changed: expected void return type");
                return;
            }

            var transpilerMethod = AccessTools.Method(typeof(EventManagerListOptimizer), nameof(Transpiler));
            harmony.Patch(triggerGameTickMethod, transpiler: new HarmonyMethod(transpilerMethod));
            harmony.Patch(triggerGameTickDebugMethod, transpiler: new HarmonyMethod(transpilerMethod));
        }

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
        {
            string target = __originalMethod?.Name == "TriggerGameTickDebug" ? "TriggerGameTickDebug" : "TriggerGameTick";
            if (disabled)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), target, false, "optimizer was disabled during transpilation");
                return instructions;
            }

            var codes = new List<CodeInstruction>(instructions);
            var listBlockPosType = typeof(List<BlockPos>);
            var listConstructor = AccessTools.Constructor(listBlockPosType, new[] { typeof(IEnumerable<BlockPos>) });
            if (listConstructor == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), target, false, "List<BlockPos> constructor not found");
                Disable("Could not find List<BlockPos> ctor(IEnumerable<BlockPos>)");
                return instructions;
            }

            int candidateReplacements = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor &&
                    ctor == listConstructor)
                {
                    candidateReplacements++;
                }
            }

            if (candidateReplacements != 1)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), target, false, $"expected 1 List<BlockPos> constructor call, found {candidateReplacements}");
                Disable($"Expected 1 List<BlockPos> constructor call, found {candidateReplacements}");
                return instructions;
            }

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Newobj && codes[i].operand is ConstructorInfo ctor &&
                    ctor == listConstructor)
                {
                    // Replace with call to GetReusableList while preserving labels and exception blocks
                    var replacement = new CodeInstruction(
                        OpCodes.Call,
                        AccessTools.Method(typeof(EventManagerListOptimizer), nameof(GetReusableList))
                    );
                    replacement.labels.AddRange(codes[i].labels);
                    replacement.blocks.AddRange(codes[i].blocks);
                    codes[i] = replacement;
                    break;
                }
            }

            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableEventManagerListReuse), target, true);
            return codes;
        }

        public static List<BlockPos> GetReusableList(IEnumerable<BlockPos> source)
        {
            if (disabled || !circuitFlag.IsActive)
                return new List<BlockPos>(source);

            if (Diagnostics.DiagEventManagerListReuse.enabled)
                Diagnostics.DiagEventManagerListReuse.OnReuse();

            // v1.10.0: ThreadLocalHelper uses cached config (no GetConfig() call needed)
            var list = ThreadLocalHelper.GetAndClear(reusableBlockPosList);

            list.AddRange(source);
            return list;
        }

        public static void Dispose()
        {
            disabled = false;
            patchFailureCount = 0;

            // Clear current thread's list before ThreadLocalRegistry.DisposeAll() disposes it
            try
            {
                if (reusableBlockPosList != null && reusableBlockPosList.IsValueCreated)
                {
                    reusableBlockPosList.Value.Clear();
                    reusableBlockPosList.Value.TrimExcess();
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public static string GetRuntimeStatus()
        {
            if (disabled)
                return "degraded";

            if (!circuitFlag.IsActive)
                return "disabled by circuit-breaker";

            return "active";
        }

        public static int GetFailureCount()
        {
            return patchFailureCount;
        }

        private static void Disable(string reason)
        {
            disabled = true;
            patchFailureCount++;
            OptimizationRuntimeCircuitBreaker.Disable(CircuitKey, reason, emitLog: false);
            if (Interlocked.CompareExchange(ref disableLogGate, 1, 0) == 0)
            {
                TungstenMod.Instance?.Api?.Logger?.Warning("[Tungsten] EventManagerListOptimizer: Disabled and falling back to vanilla: " + reason);
            }
        }
    }
}
