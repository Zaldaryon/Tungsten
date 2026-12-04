using HarmonyLib;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace Tungsten
{
    /// <summary>
    /// Eliminates per-column array allocations inside GenTerra's NewNormalizedSimplexFractalNoise.ForColumn path:
    /// - Captures GenTerra's private terrainNoise instance via a one-time postfix on GenTerra.initWorldGen()
    ///   (and any already-initialized GenTerra instance).
    /// - Scopes ColumnNoise..ctor array pooling strictly to calls whose terrainNoise matches GenTerra's
    ///   instance via a single ReferenceEquals check at constructor entry, so external callers and mods
    ///   holding multiple ColumnNoise instances on one thread never alias and never touch TLS.
    /// - Consolidates all per-thread buffers into a single [ThreadStatic] ColumnPoolState loaded once per
    ///   GenTerra column, with size-indexed buckets (0..MaxOctaveBucketSize - 1) for OctaveEntry[] and
    ///   PastEvaluation[] (preserving exact array.Length for Noise/NoiseSign) and bounded scratch reuse
    ///   for the non-escaping double[] and int[] constructor buffers.
    /// - Leaves GenTerra.generate() and its Parallel.For lambda unpatched.
    /// </summary>
    public sealed class GenTerraZeroAllocOptimizer
    {
        private const string CircuitKey = "GenTerraZeroAllocOptimization";
        private const int MaxOctaveBucketSize = 32;

        private static ICoreServerAPI staticApi;
        private static volatile bool applied;
        private static volatile bool circuitActive;
        private static volatile bool columnNoiseTranspilerSucceeded;
        private static int disableLogGate;

        private static NewNormalizedSimplexFractalNoise genTerraTerrainNoise;
        private static FieldInfo terrainNoiseField;
        private static MethodInfo initWorldGenMethod;
        private static Type octaveEntryType;
        private static Type pastEvalType;

        [ThreadStatic] private static ColumnPoolState threadPoolState;

        [EditorBrowsable(EditorBrowsableState.Never)]
        public sealed class ColumnPoolState
        {
            internal double[] ScratchDoubles;
            internal int[] ScratchInts;
            internal readonly Array[] OctaveEntryBuckets = new Array[MaxOctaveBucketSize];
            internal readonly Array[] PastEvalBuckets = new Array[MaxOctaveBucketSize];

            internal ColumnPoolState() { }
        }

        public GenTerraZeroAllocOptimizer(ICoreServerAPI api)
        {
            staticApi = api;
        }

        public static string GetRuntimeStatus()
        {
            if (!applied)
                return "inactive";

            if (!circuitActive || !OptimizationRuntimeCircuitBreaker.ShouldRun(CircuitKey))
                return "disabled by circuit-breaker";

            return columnNoiseTranspilerSucceeded ? "active" : "inactive";
        }

        public static void Dispose()
        {
            applied = false;
            circuitActive = false;
            columnNoiseTranspilerSucceeded = false;
            genTerraTerrainNoise = null;
            terrainNoiseField = null;
            initWorldGenMethod = null;
            staticApi = null;
        }

        public void ApplyPatches(Harmony harmony)
        {
            applied = true;
            disableLogGate = 0;
            columnNoiseTranspilerSucceeded = false;
            genTerraTerrainNoise = null;
            circuitActive = OptimizationRuntimeCircuitBreaker.ShouldRun(CircuitKey);

            if (!circuitActive)
                return;

            var genTerraType = AccessTools.TypeByName("Vintagestory.ServerMods.GenTerra");
            if (genTerraType == null)
            {
                Disable("GenTerra type not found");
                return;
            }

            terrainNoiseField = AccessTools.Field(genTerraType, "terrainNoise");
            initWorldGenMethod = AccessTools.Method(genTerraType, "initWorldGen");

            var columnNoiseType = typeof(NewNormalizedSimplexFractalNoise).GetNestedType(
                "ColumnNoise", BindingFlags.Public | BindingFlags.NonPublic);
            octaveEntryType = columnNoiseType?.GetNestedType("OctaveEntry", BindingFlags.NonPublic);
            pastEvalType = columnNoiseType?.GetNestedType("PastEvaluation", BindingFlags.NonPublic);

            var columnNoiseCtor = columnNoiseType != null
                ? AccessTools.Constructor(columnNoiseType, new[]
                {
                    typeof(NewNormalizedSimplexFractalNoise), typeof(double),
                    typeof(double[]), typeof(double[]), typeof(double), typeof(double)
                })
                : null;

            if (terrainNoiseField == null || initWorldGenMethod == null || columnNoiseCtor == null ||
                octaveEntryType == null || pastEvalType == null)
            {
                OptimizationStartupStatus.MarkInitializationFailed(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "GenTerra or ColumnNoise reflection targets not found");
                Disable("GenTerra or ColumnNoise reflection targets not found");
                return;
            }

            var initPostfix = new HarmonyMethod(typeof(GenTerraZeroAllocOptimizer), nameof(InitWorldGen_Postfix));
            var ctorTranspiler = new HarmonyMethod(typeof(GenTerraZeroAllocOptimizer), nameof(ColumnNoiseCtor_Transpiler));

            try
            {
                harmony.Patch(initWorldGenMethod, postfix: initPostfix);

                // If GenTerra already initialized before ApplyPatches ran, capture its terrainNoise immediately.
                object existingGenTerra = staticApi?.ModLoader?.GetModSystem("Vintagestory.ServerMods.GenTerra");
                if (existingGenTerra != null)
                {
                    CaptureTerrainNoise(existingGenTerra);
                }

                harmony.Patch(columnNoiseCtor, transpiler: ctorTranspiler);

                if (!columnNoiseTranspilerSucceeded || !circuitActive)
                {
                    harmony.Unpatch(initWorldGenMethod, HarmonyPatchType.Postfix, harmony.Id);
                    genTerraTerrainNoise = null;
                    OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "initWorldGen", false, "ColumnNoise transpiler did not apply");
                    OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "ColumnNoise..ctor", false, "expected four scoped array-pool replacements");
                    return;
                }

                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "initWorldGen", true);
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "ColumnNoise..ctor", true);
                staticApi?.Logger?.Notification("[Tungsten] [GenTerraZeroAlloc] Patches applied: scoped ColumnNoise pooling for GenTerra");
            }
            catch (Exception ex)
            {
                try
                {
                    harmony.Unpatch(initWorldGenMethod, HarmonyPatchType.Postfix, harmony.Id);
                }
                catch
                {
                    // Best-effort rollback
                }
                genTerraTerrainNoise = null;
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "initWorldGen", false, ex.Message);
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "ColumnNoise..ctor", false, ex.Message);
                Disable($"Patch registration failed: {ex.GetType().Name} {ex.Message}");
            }
        }

        private static void InitWorldGen_Postfix(object __instance)
        {
            CaptureTerrainNoise(__instance);
        }

        private static void CaptureTerrainNoise(object genTerraInstance)
        {
            if (genTerraInstance == null || terrainNoiseField == null)
                return;

            genTerraTerrainNoise = terrainNoiseField.GetValue(genTerraInstance) as NewNormalizedSimplexFractalNoise;
        }

        /// <summary>
        /// Transpiler for ColumnNoise constructor: calls TryGetGenTerraPool(terrainNoise) once at entry
        /// and stores the ColumnPoolState in a local variable. Each of the 4 array allocations branches
        /// on that local, sending external callers straight to the original newarr instruction with
        /// zero TLS lookups and zero aliasing.
        /// </summary>
        private static IEnumerable<CodeInstruction> ColumnNoiseCtor_Transpiler(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            var codes = new List<CodeInstruction>(instructions);
            if (codes.Count == 0)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "ColumnNoise..ctor", false, "constructor has empty IL");
                Disable("ColumnNoise .ctor has empty IL");
                return instructions;
            }

            var tryGetPoolMethod = AccessTools.Method(typeof(GenTerraZeroAllocOptimizer), nameof(TryGetGenTerraPool));
            var getDoublesMethod = AccessTools.Method(typeof(GenTerraZeroAllocOptimizer), nameof(GetPooledScratchDoubles));
            var getIntsMethod = AccessTools.Method(typeof(GenTerraZeroAllocOptimizer), nameof(GetPooledScratchInts));
            var getOctavesMethod = AccessTools.Method(typeof(GenTerraZeroAllocOptimizer), nameof(GetPooledOctaveEntries));
            var getPastEvalsMethod = AccessTools.Method(typeof(GenTerraZeroAllocOptimizer), nameof(GetPooledPastEvaluations));

            LocalBuilder poolLocal = il.DeclareLocal(typeof(ColumnPoolState));

            int replacedDoubles = 0;
            int replacedInts = 0;
            int replacedOctaves = 0;
            int replacedPastEvals = 0;

            var output = new List<CodeInstruction>(codes.Count + 40);

            // Prologue: poolLocal = TryGetGenTerraPool(terrainNoise).
            // Leave any existing labels on codes[0] untouched so backward branches cannot re-enter prologue.
            output.Add(new CodeInstruction(OpCodes.Ldarg_1));
            output.Add(new CodeInstruction(OpCodes.Call, tryGetPoolMethod));
            output.Add(new CodeInstruction(OpCodes.Stloc, poolLocal));

            for (int i = 0; i < codes.Count; i++)
            {
                CodeInstruction instruction = codes[i];
                if (instruction.opcode == OpCodes.Newarr && instruction.operand is Type elementType)
                {
                    MethodInfo helper = null;
                    Type castTarget = null;

                    if (elementType == typeof(double))
                    {
                        helper = getDoublesMethod;
                        replacedDoubles++;
                    }
                    else if (elementType == typeof(int))
                    {
                        helper = getIntsMethod;
                        replacedInts++;
                    }
                    else if (elementType == octaveEntryType)
                    {
                        helper = getOctavesMethod;
                        castTarget = octaveEntryType.MakeArrayType();
                        replacedOctaves++;
                    }
                    else if (elementType == pastEvalType)
                    {
                        helper = getPastEvalsMethod;
                        castTarget = pastEvalType.MakeArrayType();
                        replacedPastEvals++;
                    }

                    if (helper != null)
                    {
                        Label vanillaLabel = il.DefineLabel();
                        Label doneLabel = il.DefineLabel();

                        // Stack on entry: [..., int32 size]
                        var loadPoolCheck = new CodeInstruction(OpCodes.Ldloc, poolLocal)
                        {
                            labels = instruction.labels,
                            blocks = instruction.blocks
                        };
                        output.Add(loadPoolCheck);
                        output.Add(new CodeInstruction(OpCodes.Brfalse_S, vanillaLabel));
                        output.Add(new CodeInstruction(OpCodes.Ldloc, poolLocal));
                        output.Add(new CodeInstruction(OpCodes.Call, helper));
                        if (castTarget != null)
                        {
                            output.Add(new CodeInstruction(OpCodes.Castclass, castTarget));
                        }
                        output.Add(new CodeInstruction(OpCodes.Br_S, doneLabel));

                        var vanillaNewarr = new CodeInstruction(OpCodes.Newarr, elementType);
                        vanillaNewarr.labels.Add(vanillaLabel);
                        output.Add(vanillaNewarr);

                        var doneNop = new CodeInstruction(OpCodes.Nop);
                        doneNop.labels.Add(doneLabel);
                        output.Add(doneNop);
                        continue;
                    }
                }

                output.Add(instruction);
            }

            if (replacedDoubles != 1 || replacedInts != 1 || replacedOctaves != 1 || replacedPastEvals != 1)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "ColumnNoise..ctor", false, $"anchor mismatch (double={replacedDoubles}, int={replacedInts}, octave={replacedOctaves}, pastEval={replacedPastEvals})");
                Disable(
                    $"ColumnNoise .ctor anchor mismatch (double={replacedDoubles}, int={replacedInts}, octave={replacedOctaves}, pastEval={replacedPastEvals})");
                return instructions;
            }

            columnNoiseTranspilerSucceeded = true;
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization), "ColumnNoise..ctor", true);
            staticApi?.Logger?.Debug("[Tungsten] [GenTerraZeroAlloc] ColumnNoise transpiler applied (4 scoped array pools).");
            return output;
        }

        // --- Scoped pool access methods (called from transpiled ColumnNoise..ctor IL) ---

        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static ColumnPoolState TryGetGenTerraPool(NewNormalizedSimplexFractalNoise terrainNoise)
        {
            if (!ReferenceEquals(terrainNoise, genTerraTerrainNoise) || !circuitActive)
            {
                return null;
            }

            return threadPoolState ?? CreateThreadPoolState();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ColumnPoolState CreateThreadPoolState()
        {
            var state = new ColumnPoolState();
            threadPoolState = state;
            return state;
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double[] GetPooledScratchDoubles(int size, ColumnPoolState pool)
        {
            if ((uint)size > MaxOctaveBucketSize)
            {
                Diagnostics.DiagGenTerraZeroAlloc.OnAllocate();
                return new double[size];
            }

            double[] buffer = pool.ScratchDoubles;
            if (buffer != null && buffer.Length >= size)
            {
                Diagnostics.DiagGenTerraZeroAlloc.OnReuse();
                return buffer;
            }

            return CreateScratchDoubles(size, pool);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static double[] CreateScratchDoubles(int size, ColumnPoolState pool)
        {
            var buffer = new double[size];
            pool.ScratchDoubles = buffer;
            Diagnostics.DiagGenTerraZeroAlloc.OnAllocate();
            return buffer;
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int[] GetPooledScratchInts(int size, ColumnPoolState pool)
        {
            if ((uint)size > MaxOctaveBucketSize)
            {
                Diagnostics.DiagGenTerraZeroAlloc.OnAllocate();
                return new int[size];
            }

            int[] buffer = pool.ScratchInts;
            if (buffer != null && buffer.Length >= size)
            {
                Diagnostics.DiagGenTerraZeroAlloc.OnReuse();
                return buffer;
            }

            return CreateScratchInts(size, pool);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int[] CreateScratchInts(int size, ColumnPoolState pool)
        {
            var buffer = new int[size];
            pool.ScratchInts = buffer;
            Diagnostics.DiagGenTerraZeroAlloc.OnAllocate();
            return buffer;
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Array GetPooledOctaveEntries(int size, ColumnPoolState pool)
        {
            if ((uint)size < MaxOctaveBucketSize)
            {
                Array cached = pool.OctaveEntryBuckets[size];
                if (cached != null)
                {
                    Diagnostics.DiagGenTerraZeroAlloc.OnReuse();
                    return cached;
                }

                return CreateAndCacheOctaveEntries(size, pool);
            }

            return CreateUnpooledOctaveEntries(size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Array CreateAndCacheOctaveEntries(int size, ColumnPoolState pool)
        {
            Array created = Array.CreateInstance(octaveEntryType, size);
            pool.OctaveEntryBuckets[size] = created;
            Diagnostics.DiagGenTerraZeroAlloc.OnAllocate();
            return created;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Array CreateUnpooledOctaveEntries(int size)
        {
            Diagnostics.DiagGenTerraZeroAlloc.OnAllocate();
            return Array.CreateInstance(octaveEntryType, size);
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static Array GetPooledPastEvaluations(int size, ColumnPoolState pool)
        {
            if ((uint)size < MaxOctaveBucketSize)
            {
                Array cached = pool.PastEvalBuckets[size];
                if (cached != null)
                {
                    Diagnostics.DiagGenTerraZeroAlloc.OnReuse();
                    return cached;
                }

                return CreateAndCachePastEvaluations(size, pool);
            }

            return CreateUnpooledPastEvaluations(size);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Array CreateAndCachePastEvaluations(int size, ColumnPoolState pool)
        {
            Array created = Array.CreateInstance(pastEvalType, size);
            pool.PastEvalBuckets[size] = created;
            Diagnostics.DiagGenTerraZeroAlloc.OnAllocate();
            return created;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Array CreateUnpooledPastEvaluations(int size)
        {
            Diagnostics.DiagGenTerraZeroAlloc.OnAllocate();
            return Array.CreateInstance(pastEvalType, size);
        }

        private static void Disable(string reason)
        {
            circuitActive = false;
            OptimizationRuntimeCircuitBreaker.Disable(CircuitKey, reason, emitLog: false);
            if (Interlocked.CompareExchange(ref disableLogGate, 1, 0) == 0)
            {
                staticApi?.Logger?.Warning("[Tungsten] [GenTerraZeroAlloc] Disabled and falling back to vanilla: " + reason);
            }
        }
    }
}
