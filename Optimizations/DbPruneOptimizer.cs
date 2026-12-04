using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Common.Database;
using Vintagestory.Server;

namespace Tungsten
{
    /// <summary>
    /// Optimizes /db prune (ServerSystemSupplyChunkCommands.prune) while preserving exact vanilla
    /// keep/delete column decisions and destructive deletion flow:
    /// - Pre-indexes LandClaim areas into a bounded chunk-column HashSet (with overflow fallback),
    ///   evaluating land claims at most once per unique chunk column instead of O(chunks x claims).
    /// - Skips all remaining chunks of any column already marked in toKeep.
    /// - Extracts only BlocksPlaced (17), BlocksRemoved (18), and GameVersionCreated (12) using a
    ///   zero-allocation protobuf wire reader instead of fully deserializing ServerChunk, falling
    ///   back to vanilla's per-chunk delegate on any malformed or unexpected wire encoding, or when
    ///   another mod Harmony-patches the per-chunk prune callback or LandClaim.Intersects2d.
    /// </summary>
    public static class DbPruneOptimizer
    {
        private const string OptimizationKey = "DbPruneOptimization";
        private const int FieldGameVersionCreated = 12;
        private const int FieldBlocksPlaced = 17;
        private const int FieldBlocksRemoved = 18;

        private const int WireTypeVarint = 0;
        private const int WireTypeFixed64 = 1;
        private const int WireTypeLengthDelimited = 2;
        private const int WireTypeStartGroup = 3;
        private const int WireTypeEndGroup = 4;
        private const int WireTypeFixed32 = 5;

        private const int MaxProtobufGroupDepth = 64;
        private const int MaxExpandedColumnsPerArea = 4096;
        private const int MaxTotalExpandedColumns = 65536;
        private const int MaxClaimSnapshotAttempts = 3;
        private const int MaxMruVersionEntries = 16;
        private const int MaxCachedVersionEntries = 256;
        private const int MaxCachedVersionUtf8Bytes = 64;

        private static readonly MethodInfo landClaimIntersects2dMethod =
            AccessTools.Method(typeof(LandClaim), nameof(LandClaim.Intersects2d), new[] { typeof(HorRectanglei) });

        private static readonly MethodInfo cuboidiIntersectsHorRectMethod =
            AccessTools.Method(typeof(Cuboidi), nameof(Cuboidi.Intersects), new[] { typeof(HorRectanglei) });

        private sealed class BoundClosureFields
        {
            public readonly FieldInfo KeepClaims;
            public readonly FieldInfo ChunkSize;
            public readonly FieldInfo Claims;
            public readonly FieldInfo ToKeep;
            public readonly FieldInfo Threshold;
            public readonly FieldInfo AboveVersion;
            public readonly FieldInfo ToDelete;

            public BoundClosureFields(
                FieldInfo keepClaims,
                FieldInfo chunkSize,
                FieldInfo claims,
                FieldInfo toKeep,
                FieldInfo threshold,
                FieldInfo aboveVersion,
                FieldInfo toDelete)
            {
                KeepClaims = keepClaims;
                ChunkSize = chunkSize;
                Claims = claims;
                ToKeep = toKeep;
                Threshold = threshold;
                AboveVersion = aboveVersion;
                ToDelete = toDelete;
            }
        }

        private static volatile BoundClosureFields boundFields;
        private static volatile MethodInfo forAllChunksMethod;
        private static volatile bool transpilerMatched;

        public static void ApplyPatches(Harmony harmony, ICoreServerAPI api)
        {
            if (!VerifyServerChunkProtoSchema(api))
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableDbPruneOptimization), "PruneBackgroundLambda", false, "ServerChunk protobuf schema mismatch");
                return;
            }

            var commandsType = AccessTools.TypeByName("Vintagestory.Server.ServerSystemSupplyChunkCommands");
            if (commandsType == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableDbPruneOptimization), "PruneBackgroundLambda", false, "ServerSystemSupplyChunkCommands type not found");
                api?.Logger.Warning("[Tungsten] [DbPrune] ServerSystemSupplyChunkCommands type not found");
                return;
            }

            var bgLambda = ResolvePruneBackgroundLambda(commandsType);
            if (bgLambda == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableDbPruneOptimization), "PruneBackgroundLambda", false, "prune background lambda not found or ambiguous");
                api?.Logger.Warning("[Tungsten] [DbPrune] prune background lambda not found or ambiguous");
                return;
            }

            var bindings = TryBindClosureFields(bgLambda.DeclaringType);
            if (bindings == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableDbPruneOptimization), "PruneBackgroundLambda", false, "prune closure fields could not be bound");
                api?.Logger.Warning("[Tungsten] [DbPrune] Could not bind prune closure fields; leaving vanilla behavior");
                return;
            }

            var targetForAll = AccessTools.Method(typeof(GameDatabase), nameof(GameDatabase.ForAllChunks), new[] { typeof(Action<DbChunk>) });
            if (targetForAll == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableDbPruneOptimization), "PruneBackgroundLambda", false, "GameDatabase.ForAllChunks not found");
                api?.Logger.Warning("[Tungsten] [DbPrune] GameDatabase.ForAllChunks not found; leaving vanilla behavior");
                return;
            }

            forAllChunksMethod = targetForAll;
            transpilerMatched = false;
            try
            {
                harmony.Patch(
                    bgLambda,
                    transpiler: new HarmonyMethod(typeof(DbPruneOptimizer), nameof(PruneBackgroundLambda_Transpiler))
                );
                boundFields = bindings;
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableDbPruneOptimization), "PruneBackgroundLambda", transpilerMatched, transpilerMatched ? null : "transpiler did not replace ForAllChunks");
            }
            catch
            {
                boundFields = null;
                forAllChunksMethod = null;
                throw;
            }

            api?.Logger.Notification("[Tungsten] [DbPrune] Patched ServerSystemSupplyChunkCommands.prune scan loop");
        }

        public static void Dispose()
        {
            boundFields = null;
            forAllChunksMethod = null;
            transpilerMatched = false;
        }

        private static bool VerifyServerChunkProtoSchema(ICoreServerAPI api)
        {
            if (!HasExpectedProtoMember(typeof(ServerChunk), nameof(ServerChunk.GameVersionCreated), typeof(string), FieldGameVersionCreated) ||
                !HasExpectedProtoMember(typeof(ServerChunk), nameof(ServerChunk.BlocksPlaced), typeof(int), FieldBlocksPlaced) ||
                !HasExpectedProtoMember(typeof(ServerChunk), nameof(ServerChunk.BlocksRemoved), typeof(int), FieldBlocksRemoved))
            {
                api?.Logger.Warning("[Tungsten] [DbPrune] ServerChunk protobuf field schema mismatch; leaving vanilla behavior");
                return false;
            }

            return true;
        }

        private static bool HasExpectedProtoMember(Type ownerType, string fieldName, Type expectedType, int expectedTag)
        {
            var field = ownerType.GetField(fieldName, BindingFlags.Public | BindingFlags.Instance);
            if (field == null || field.FieldType != expectedType)
                return false;

            object[] attrs = field.GetCustomAttributes(inherit: false);
            for (int i = 0; i < attrs.Length; i++)
            {
                var attrType = attrs[i].GetType();
                if (!string.Equals(attrType.Name, "ProtoMemberAttribute", StringComparison.Ordinal))
                    continue;

                var tagProp = attrType.GetProperty("Tag", BindingFlags.Public | BindingFlags.Instance);
                if (tagProp != null && tagProp.GetValue(attrs[i]) is int tag && tag == expectedTag)
                    return true;
            }

            return false;
        }

        internal static MethodInfo ResolvePruneBackgroundLambda(Type commandsType)
        {
            if (commandsType == null)
                return null;

            var targetForAll = AccessTools.Method(typeof(GameDatabase), nameof(GameDatabase.ForAllChunks), new[] { typeof(Action<DbChunk>) });
            if (targetForAll == null)
                return null;

            const BindingFlags methodFlags = BindingFlags.NonPublic | BindingFlags.Public |
                                             BindingFlags.Instance | BindingFlags.DeclaredOnly;

            MethodInfo found = null;
            int matches = 0;

            foreach (var nestedType in commandsType.GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
            {
                foreach (var method in nestedType.GetMethods(methodFlags))
                {
                    if (method.IsStatic)
                        continue;

                    try
                    {
                        if (method.GetMethodBody() == null)
                            continue;

                        var instrs = PatchProcessor.GetOriginalInstructions(method);
                        for (int i = 0; i < instrs.Count; i++)
                        {
                            if (instrs[i].opcode == OpCodes.Callvirt && instrs[i].operand is MethodInfo callTarget && callTarget == targetForAll)
                            {
                                found = method;
                                matches++;
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore unreadable compiler-generated members
                    }
                }
            }

            return matches == 1 ? found : null;
        }

        internal static MethodInfo ResolvePruneChunkLambda(Type commandsType)
        {
            var bgLambda = ResolvePruneBackgroundLambda(commandsType);
            if (bgLambda == null || bgLambda.DeclaringType == null)
                return null;

            try
            {
                var instrs = PatchProcessor.GetOriginalInstructions(bgLambda);
                MethodInfo found = null;
                int matches = 0;

                for (int i = 0; i < instrs.Count; i++)
                {
                    if (instrs[i].opcode == OpCodes.Ldftn &&
                        instrs[i].operand is MethodInfo target &&
                        target.DeclaringType == bgLambda.DeclaringType)
                    {
                        var parameters = target.GetParameters();
                        if (parameters.Length == 1 && parameters[0].ParameterType == typeof(DbChunk))
                        {
                            found = target;
                            matches++;
                        }
                    }
                }

                return matches == 1 ? found : null;
            }
            catch
            {
                return null;
            }
        }

        private static BoundClosureFields TryBindClosureFields(Type displayClassType)
        {
            if (displayClassType == null)
                return null;

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            var keepClaims = displayClassType.GetField("keepClaims", flags);
            var chunksize = displayClassType.GetField("chunksize", flags);
            var claims = displayClassType.GetField("claims", flags);
            var toKeep = displayClassType.GetField("toKeep", flags);
            var threshold = displayClassType.GetField("threshold", flags);
            var aboveVersion = displayClassType.GetField("aboveVersion", flags);
            var toDelete = displayClassType.GetField("toDelete", flags);

            if (keepClaims == null || keepClaims.FieldType != typeof(bool) ||
                chunksize == null || chunksize.FieldType != typeof(int) ||
                claims == null || claims.FieldType != typeof(List<LandClaim>) ||
                toKeep == null || toKeep.FieldType != typeof(HashSet<FastVec2i>) ||
                threshold == null || threshold.FieldType != typeof(int) ||
                aboveVersion == null || aboveVersion.FieldType != typeof(string) ||
                toDelete == null || toDelete.FieldType != typeof(HashSet<FastVec2i>))
            {
                return null;
            }

            return new BoundClosureFields(keepClaims, chunksize, claims, toKeep, threshold, aboveVersion, toDelete);
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> PruneBackgroundLambda_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            var targetForAll = forAllChunksMethod ?? AccessTools.Method(typeof(GameDatabase), nameof(GameDatabase.ForAllChunks), new[] { typeof(Action<DbChunk>) });
            var replacementCall = AccessTools.Method(typeof(DbPruneOptimizer), nameof(ForAllChunksOptimized));

            if (targetForAll == null || replacementCall == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableDbPruneOptimization), "PruneBackgroundLambda", false, "transpiler methods could not be resolved");
                TungstenMod.Instance?.Api?.Logger.Warning("[Tungsten] [DbPrune] Could not resolve transpiler methods. Optimization disabled.");
                return codes;
            }

            int matchIndex = -1;
            int matches = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Callvirt && codes[i].operand is MethodInfo callTarget && callTarget == targetForAll)
                {
                    matchIndex = i;
                    matches++;
                }
            }

            if (matches != 1)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableDbPruneOptimization), "PruneBackgroundLambda", false, $"expected 1 ForAllChunks call, found {matches}");
                TungstenMod.Instance?.Api?.Logger.Warning($"[Tungsten] [DbPrune] Expected 1 ForAllChunks call, found {matches}. Optimization disabled.");
                return codes;
            }

            var orig = codes[matchIndex];
            var loadClosure = new CodeInstruction(OpCodes.Ldarg_0);
            loadClosure.labels.AddRange(orig.labels);
            loadClosure.blocks.AddRange(orig.blocks);

            var callOptimized = new CodeInstruction(OpCodes.Call, replacementCall);

            codes[matchIndex] = loadClosure;
            codes.Insert(matchIndex + 1, callOptimized);
            transpilerMatched = true;
            return codes;
        }

        public static void ForAllChunksOptimized(GameDatabase gameDatabase, Action<DbChunk> vanillaAction, object displayClass)
        {
            if (gameDatabase == null)
                return;

            if (vanillaAction == null)
            {
                gameDatabase.ForAllChunks(null);
                return;
            }

            var bindings = boundFields;
            if (bindings == null || displayClass == null || !OptimizationRuntimeCircuitBreaker.ShouldRun(OptimizationKey))
            {
                gameDatabase.ForAllChunks(vanillaAction);
                return;
            }

            // Respect any mod that Harmony-patches the per-chunk prune callback directly
            if (HasHarmonyPatches(vanillaAction.Method))
            {
                gameDatabase.ForAllChunks(vanillaAction);
                return;
            }

            bool keepClaims;
            int chunksize;
            List<LandClaim> claims;
            HashSet<FastVec2i> toKeep;
            int threshold;
            string aboveVersion;
            HashSet<FastVec2i> toDelete;

            try
            {
                keepClaims = (bool)bindings.KeepClaims.GetValue(displayClass);
                chunksize = (int)bindings.ChunkSize.GetValue(displayClass);
                claims = (List<LandClaim>)bindings.Claims.GetValue(displayClass);
                toKeep = (HashSet<FastVec2i>)bindings.ToKeep.GetValue(displayClass);
                threshold = (int)bindings.Threshold.GetValue(displayClass);
                aboveVersion = (string)bindings.AboveVersion.GetValue(displayClass);
                toDelete = (HashSet<FastVec2i>)bindings.ToDelete.GetValue(displayClass);
            }
            catch (Exception ex)
            {
                OptimizationRuntimeCircuitBreaker.Disable(OptimizationKey, "closure field read failed: " + ex.Message);
                gameDatabase.ForAllChunks(vanillaAction);
                return;
            }

            if (toKeep == null || toDelete == null || chunksize <= 0)
            {
                gameDatabase.ForAllChunks(vanillaAction);
                return;
            }

            bool useVanillaClaimCheck = keepClaims &&
                claims != null &&
                claims.Count > 0 &&
                (HasHarmonyPatches(landClaimIntersects2dMethod) || HasHarmonyPatches(cuboidiIntersectsHorRectMethod));

            ClaimIndex claimIndex = ClaimIndex.Empty;
            LandClaim[] vanillaClaimsSnapshot = null;

            if (keepClaims && claims != null && claims.Count > 0)
            {
                if (useVanillaClaimCheck)
                {
                    if (!TrySnapshotClaims(claims, out vanillaClaimsSnapshot))
                    {
                        gameDatabase.ForAllChunks(vanillaAction);
                        return;
                    }
                }
                else if (!ClaimIndex.TryBuild(claims, chunksize, out claimIndex))
                {
                    gameDatabase.ForAllChunks(vanillaAction);
                    return;
                }
            }

            bool hasActiveClaims = keepClaims && (useVanillaClaimCheck ? vanillaClaimsSnapshot != null && vanillaClaimsSnapshot.Length > 0 : !claimIndex.IsEmpty);
            bool needChunkScan = threshold > 0 || aboveVersion != null;
            bool needGameVersion = aboveVersion != null;
            bool precheckToDelete = !needChunkScan || useVanillaClaimCheck || claimIndex.HasOverflow;
            HorRectanglei scratchRect = (useVanillaClaimCheck || claimIndex.HasOverflow) ? new HorRectanglei() : null;

            List<VersionCacheEntry> versionMru = null;
            Dictionary<string, bool> versionOverflowCache = null;

            gameDatabase.ForAllChunks(delegate (DbChunk schunk)
            {
                if (schunk == null)
                {
                    vanillaAction(schunk);
                    return;
                }

                FastVec2i col = new FastVec2i(schunk.Position.X, schunk.Position.Z);
                if (toKeep.Contains(col))
                    return;

                bool alreadyUnclaimed = precheckToDelete && toDelete.Contains(col);
                if (hasActiveClaims && !alreadyUnclaimed)
                {
                    bool claimed = useVanillaClaimCheck
                        ? IntersectsAnyClaimVanilla(vanillaClaimsSnapshot, col, chunksize, scratchRect)
                        : claimIndex.Intersects(col, chunksize, scratchRect);

                    if (claimed)
                    {
                        toKeep.Add(col);
                        return;
                    }
                }

                if (!needChunkScan)
                {
                    if (!alreadyUnclaimed)
                        toDelete.Add(col);
                    return;
                }

                byte[] data = schunk.Data;
                if (data == null || !TryReadPruneFields(
                        data,
                        needGameVersion,
                        out int blocksPlaced,
                        out int blocksRemoved,
                        out ReadOnlySpan<byte> gameVersionUtf8,
                        out bool hasGameVersion))
                {
                    vanillaAction(schunk);
                    return;
                }

                bool keep = blocksRemoved + blocksPlaced >= threshold && threshold > 0;
                if (needGameVersion)
                {
                    if (!hasGameVersion || gameVersionUtf8.IsEmpty || string.IsNullOrEmpty(aboveVersion))
                    {
                        // Preserve exact vanilla GameVersion.IsLowerVersionThan exception/return semantics
                        if (GameVersion.IsLowerVersionThan(hasGameVersion ? string.Empty : null, aboveVersion))
                            keep = true;
                    }
                    else if (!keep)
                    {
                        if (IsVersionLowerCached(gameVersionUtf8, aboveVersion, ref versionMru, ref versionOverflowCache))
                            keep = true;
                    }
                }

                if (keep)
                {
                    toKeep.Add(col);
                }
                else if (!alreadyUnclaimed)
                {
                    toDelete.Add(col);
                }
            });
        }

        private static bool HasHarmonyPatches(MethodBase method)
        {
            if (method == null)
                return false;

            var patchInfo = Harmony.GetPatchInfo(method);
            if (patchInfo == null)
                return false;

            return patchInfo.Prefixes.Count > 0 ||
                   patchInfo.Postfixes.Count > 0 ||
                   patchInfo.Transpilers.Count > 0 ||
                   patchInfo.Finalizers.Count > 0;
        }

        private static bool TrySnapshotClaims(List<LandClaim> claims, out LandClaim[] snapshot)
        {
            snapshot = null;
            for (int attempt = 0; attempt < MaxClaimSnapshotAttempts; attempt++)
            {
                try
                {
                    snapshot = claims.ToArray();
                    return true;
                }
                catch (Exception ex) when (ex is ArgumentException || ex is ArgumentOutOfRangeException || ex is IndexOutOfRangeException)
                {
                    // Retry brief concurrent main-thread list mutation
                }
            }

            return false;
        }

        private static bool IntersectsAnyClaimVanilla(LandClaim[] claims, FastVec2i col, int chunksize, HorRectanglei scratchRect)
        {
            int x1 = col.X * chunksize;
            int z1 = col.Y * chunksize;
            scratchRect.X1 = x1;
            scratchRect.Z1 = z1;
            scratchRect.X2 = x1 + chunksize;
            scratchRect.Z2 = z1 + chunksize;

            for (int i = 0; i < claims.Length; i++)
            {
                var claim = claims[i];
                if (claim != null && claim.Intersects2d(scratchRect))
                    return true;
            }

            return false;
        }

        private readonly struct VersionCacheEntry
        {
            public readonly byte[] Utf8;
            public readonly bool IsLower;

            public VersionCacheEntry(byte[] utf8, bool isLower)
            {
                Utf8 = utf8;
                IsLower = isLower;
            }
        }

        private static bool IsVersionLowerCached(
            ReadOnlySpan<byte> utf8Version,
            string aboveVersion,
            ref List<VersionCacheEntry> mru,
            ref Dictionary<string, bool> overflowCache)
        {
            if (mru != null)
            {
                for (int i = 0; i < mru.Count; i++)
                {
                    if (utf8Version.SequenceEqual(mru[i].Utf8))
                    {
                        bool cachedResult = mru[i].IsLower;
                        if (i > 0)
                        {
                            var hit = mru[i];
                            mru[i] = mru[0];
                            mru[0] = hit;
                        }
                        return cachedResult;
                    }
                }
            }

            string version = Encoding.UTF8.GetString(utf8Version);
            if (overflowCache != null && overflowCache.TryGetValue(version, out bool cachedOverflow))
                return cachedOverflow;

            bool isLower = GameVersion.IsLowerVersionThan(version, aboveVersion);

            if (utf8Version.Length <= MaxCachedVersionUtf8Bytes)
            {
                mru ??= new List<VersionCacheEntry>(4);
                if (mru.Count < MaxMruVersionEntries)
                {
                    mru.Add(new VersionCacheEntry(utf8Version.ToArray(), isLower));
                }
                else
                {
                    overflowCache ??= new Dictionary<string, bool>(16, StringComparer.Ordinal);
                    if (overflowCache.Count < MaxCachedVersionEntries)
                        overflowCache[version] = isLower;
                }
            }

            return isLower;
        }

        /// <summary>
        /// Zero-allocation protobuf wire reader extracting only ServerChunk fields needed by /db prune:
        /// - Field 12 (LengthDelimited): GameVersionCreated (UTF-8 slice)
        /// - Field 17 (Varint): BlocksPlaced
        /// - Field 18 (Varint): BlocksRemoved
        /// Returns false on any truncated, malformed, or unexpected wire encoding so callers fall back
        /// to ProtoBuf.Serializer.Deserialize&lt;ServerChunk&gt;.
        /// </summary>
        internal static bool TryReadPruneFields(
            ReadOnlySpan<byte> data,
            bool needGameVersion,
            out int blocksPlaced,
            out int blocksRemoved,
            out ReadOnlySpan<byte> gameVersionUtf8,
            out bool hasGameVersion)
        {
            blocksPlaced = 0;
            blocksRemoved = 0;
            gameVersionUtf8 = default;
            hasGameVersion = false;

            int pos = 0;
            int length = data.Length;
            int groupDepth = 0;
            int[] groupStack = null;

            while (pos < length)
            {
                if (!ReadVarint64(data, ref pos, out ulong tag))
                    return false;

                if (tag > uint.MaxValue)
                    return false;

                int wireType = (int)(tag & 0x7UL);
                uint fieldNumber = (uint)(tag >> 3);
                if (fieldNumber == 0)
                    return false;

                switch (wireType)
                {
                    case WireTypeVarint:
                        if (!ReadVarint64(data, ref pos, out ulong varintVal))
                            return false;

                        if (groupDepth == 0)
                        {
                            if (fieldNumber == FieldBlocksPlaced)
                            {
                                if (varintVal > uint.MaxValue && varintVal < 0xFFFF_FFFF_8000_0000UL)
                                    return false;
                                blocksPlaced = unchecked((int)varintVal);
                            }
                            else if (fieldNumber == FieldBlocksRemoved)
                            {
                                if (varintVal > uint.MaxValue && varintVal < 0xFFFF_FFFF_8000_0000UL)
                                    return false;
                                blocksRemoved = unchecked((int)varintVal);
                            }
                            else if (fieldNumber == FieldGameVersionCreated)
                            {
                                return false;
                            }
                        }
                        break;

                    case WireTypeFixed64:
                        if (groupDepth == 0 && (fieldNumber == FieldGameVersionCreated || fieldNumber == FieldBlocksPlaced || fieldNumber == FieldBlocksRemoved))
                            return false;
                        if (length - pos < 8)
                            return false;
                        pos += 8;
                        break;

                    case WireTypeLengthDelimited:
                        if (!ReadVarint64(data, ref pos, out ulong byteLenU) || byteLenU > (ulong)(length - pos))
                            return false;
                        int byteLen = (int)byteLenU;
                        if (groupDepth == 0)
                        {
                            if (fieldNumber == FieldGameVersionCreated)
                            {
                                hasGameVersion = true;
                                if (needGameVersion)
                                    gameVersionUtf8 = data.Slice(pos, byteLen);
                            }
                            else if (fieldNumber == FieldBlocksPlaced || fieldNumber == FieldBlocksRemoved)
                            {
                                return false;
                            }
                        }
                        pos += byteLen;
                        break;

                    case WireTypeStartGroup:
                        if (groupDepth == 0 && (fieldNumber == FieldGameVersionCreated || fieldNumber == FieldBlocksPlaced || fieldNumber == FieldBlocksRemoved))
                            return false;
                        if (groupDepth >= MaxProtobufGroupDepth)
                            return false;
                        groupStack ??= new int[MaxProtobufGroupDepth];
                        groupStack[groupDepth++] = (int)fieldNumber;
                        break;

                    case WireTypeEndGroup:
                        if (groupDepth == 0 || groupStack[groupDepth - 1] != (int)fieldNumber)
                            return false;
                        groupDepth--;
                        break;

                    case WireTypeFixed32:
                        if (groupDepth == 0 && (fieldNumber == FieldGameVersionCreated || fieldNumber == FieldBlocksPlaced || fieldNumber == FieldBlocksRemoved))
                            return false;
                        if (length - pos < 4)
                            return false;
                        pos += 4;
                        break;

                    default:
                        return false;
                }
            }

            return groupDepth == 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ReadVarint64(ReadOnlySpan<byte> data, ref int pos, out ulong value)
        {
            int length = data.Length;
            if (pos >= length)
            {
                value = 0;
                return false;
            }

            byte first = data[pos++];
            if (first < 0x80)
            {
                value = first;
                return true;
            }

            value = (ulong)(first & 0x7F);
            for (int shift = 7; shift < 64; shift += 7)
            {
                if (pos >= length)
                    return false;

                byte current = data[pos++];
                if (shift == 63 && current > 1)
                    return false;

                value |= (ulong)(current & 0x7F) << shift;
                if ((current & 0x80) == 0)
                    return true;
            }

            return false;
        }

        internal readonly struct ClaimIndex
        {
            public static readonly ClaimIndex Empty = default;

            private readonly HashSet<FastVec2i> claimedColumns;
            private readonly List<Cuboidi> overflowAreas;

            public bool HasOverflow => overflowAreas != null && overflowAreas.Count > 0;
            public bool IsEmpty => (claimedColumns == null || claimedColumns.Count == 0) && !HasOverflow;

            private ClaimIndex(HashSet<FastVec2i> claimedColumns, List<Cuboidi> overflowAreas)
            {
                this.claimedColumns = claimedColumns;
                this.overflowAreas = overflowAreas;
            }

            public static bool TryBuild(List<LandClaim> claims, int chunksize, out ClaimIndex index)
            {
                index = Empty;
                if (claims == null || claims.Count == 0 || chunksize <= 0)
                    return true;

                for (int attempt = 0; attempt < MaxClaimSnapshotAttempts; attempt++)
                {
                    try
                    {
                        index = BuildAttempt(claims, chunksize);
                        return true;
                    }
                    catch (Exception ex) when (ex is ArgumentException || ex is ArgumentOutOfRangeException || ex is IndexOutOfRangeException)
                    {
                        // Retry brief concurrent main-thread LandClaim / Areas mutation
                    }
                }

                return false;
            }

            private static ClaimIndex BuildAttempt(List<LandClaim> claims, int chunksize)
            {
                HashSet<FastVec2i> columns = null;
                List<Cuboidi> overflow = null;
                int totalExpanded = 0;

                LandClaim[] claimSnapshot = claims.ToArray();
                for (int claimIdx = 0; claimIdx < claimSnapshot.Length; claimIdx++)
                {
                    var claim = claimSnapshot[claimIdx];
                    var areasList = claim?.Areas;
                    if (areasList == null || areasList.Count == 0)
                        continue;

                    Cuboidi[] areaSnapshot = areasList.ToArray();
                    for (int areaIdx = 0; areaIdx < areaSnapshot.Length; areaIdx++)
                    {
                        var area = areaSnapshot[areaIdx];
                        if (area == null)
                            continue;

                        // Read coordinates once into locals to avoid torn reads on concurrent edits
                        int x1 = area.X1;
                        int x2 = area.X2;
                        int z1 = area.Z1;
                        int z2 = area.Z2;
                        int minX = x1 < x2 ? x1 : x2;
                        int maxX = x1 > x2 ? x1 : x2;
                        int minZ = z1 < z2 ? z1 : z2;
                        int maxZ = z1 > z2 ? z1 : z2;

                        long startX = FloorDiv(minX, chunksize);
                        long endX = FloorDiv((long)maxX - 1L, chunksize);
                        long startZ = FloorDiv(minZ, chunksize);
                        long endZ = FloorDiv((long)maxZ - 1L, chunksize);

                        if (startX > endX || startZ > endZ)
                            continue;

                        long width = endX - startX + 1L;
                        long depth = endZ - startZ + 1L;

                        if (width <= MaxExpandedColumnsPerArea &&
                            depth <= MaxExpandedColumnsPerArea &&
                            width * depth <= MaxExpandedColumnsPerArea &&
                            totalExpanded + (int)(width * depth) <= MaxTotalExpandedColumns &&
                            startX >= int.MinValue && endX <= int.MaxValue &&
                            startZ >= int.MinValue && endZ <= int.MaxValue)
                        {
                            columns ??= new HashSet<FastVec2i>();
                            for (int cx = (int)startX; cx <= (int)endX; cx++)
                            {
                                for (int cz = (int)startZ; cz <= (int)endZ; cz++)
                                {
                                    columns.Add(new FastVec2i(cx, cz));
                                }
                            }
                            totalExpanded += (int)(width * depth);
                        }
                        else
                        {
                            overflow ??= new List<Cuboidi>();
                            overflow.Add(new Cuboidi(minX, 0, minZ, maxX, 0, maxZ));
                        }
                    }
                }

                return new ClaimIndex(columns, overflow);
            }

            public bool Intersects(FastVec2i col, int chunksize, HorRectanglei scratchRect)
            {
                if (claimedColumns != null && claimedColumns.Contains(col))
                    return true;

                if (overflowAreas == null)
                    return false;

                int x1 = col.X * chunksize;
                int z1 = col.Y * chunksize;
                scratchRect.X1 = x1;
                scratchRect.Z1 = z1;
                scratchRect.X2 = x1 + chunksize;
                scratchRect.Z2 = z1 + chunksize;

                for (int i = 0; i < overflowAreas.Count; i++)
                {
                    if (overflowAreas[i].Intersects(scratchRect))
                        return true;
                }

                return false;
            }

            private static long FloorDiv(long value, int divisor)
            {
                long quotient = value / divisor;
                long remainder = value % divisor;
                if (remainder != 0 && value < 0)
                    quotient--;
                return quotient;
            }
        }

        // Minimal internal test hook for Atlas parity verification
        internal static bool TryReadPruneFieldsForTesting(
            byte[] data,
            bool needGameVersion,
            out int blocksPlaced,
            out int blocksRemoved,
            out string gameVersionCreated)
        {
            gameVersionCreated = null;
            if (data == null)
            {
                blocksPlaced = 0;
                blocksRemoved = 0;
                return false;
            }

            if (!TryReadPruneFields(data, needGameVersion, out blocksPlaced, out blocksRemoved, out ReadOnlySpan<byte> utf8, out bool hasVer))
                return false;

            if (needGameVersion && hasVer)
                gameVersionCreated = Encoding.UTF8.GetString(utf8);

            return true;
        }
    }
}
