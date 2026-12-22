using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace Tungsten
{
    /// <summary>
    /// P9: validates patch target methods and constructors using token-independent canonical IL
    /// fingerprints before Harmony patches are applied.
    /// Auto-disables are kept strictly in memory (never persisted to tungsten.json) so future
    /// Tungsten or game updates re-enable optimizations cleanly without manual config edits.
    /// </summary>
    public static partial class OptimizationIlSignatureManifestValidator
    {
        [GeneratedRegex(@"<>c__DisplayClass\d+_(\d+)")]
        private static partial Regex CompilerDisplayClassRegex();

        [GeneratedRegex(@"<>9__\d+_(\d+)")]
        private static partial Regex CompilerCacheFieldRegex();

        [GeneratedRegex(@"(b__|g__[^|]+\|)\d+_(\d+)")]
        private static partial Regex CompilerLambdaRegex();

        [GeneratedRegex(@"d__\d+")]
        private static partial Regex CompilerStateMachineRegex();

        private static readonly SignatureRule[] rules =
        {
            new SignatureRule(
                "EntityListReuseOptimization.TickEntities",
                nameof(TungstenConfig.EnableEntityListReuse),
                "EntityListReuseOptimization",
                "Vintagestory.Server.ServerSystemEntitySimulation",
                "TickEntities",
                new[] { "System.Single" },
                new[] { "0f20ee1733c1621c93d39108a6373010d362b5e69afd5ba6aa0a2a174eeeb2f6" }
            ),
            new SignatureRule(
                "EntityListReuseOptimization.SendEntityDespawns",
                nameof(TungstenConfig.EnableEntityListReuse),
                "EntityListReuseOptimization",
                "Vintagestory.Server.ServerSystemEntitySimulation",
                "SendEntityDespawns",
                Array.Empty<string>(),
                new[]
                {
                    "b93935cfac4e4a5929c2f9de158a53380f70ee14df8f60f0c7c0f9e045469365",
                    // 1.22.0 and 1.22.1: the same method plus a debug log inside the skipped-tick branch, ahead of the
                    // three list allocations that the transpiler replaces. The transpiler matches allocations by
                    // type and local, not by position, so the extra branch does not affect it.
                    "372e4b4a1f7a8d4a852a4afd3ed83164de6d1c2a049c93194fc93d3149938828"
                }
            ),
            new SignatureRule(
                "BlockListReuseOptimization.HandleDirtyAndUpdatedBlocks",
                nameof(TungstenConfig.EnableBlockListReuse),
                "BlockListReuseOptimization",
                "Vintagestory.Server.ServerSystemBlockSimulation",
                "HandleDirtyAndUpdatedBlocks",
                Array.Empty<string>(),
                new[] { "b8b617775d8a5e1fd02c07721ef2cc01a716e856be21ebaf6f111f7f7be082fb" }
            ),
            new SignatureRule(
                "EventManagerListOptimization.TriggerGameTick",
                nameof(TungstenConfig.EnableEventManagerListReuse),
                "EventManagerListOptimization",
                "Vintagestory.Common.EventManager",
                "TriggerGameTick",
                new[] { "System.Int64", "IWorldAccessor" },
                new[] { "054334fd2bd04a05624c1861567b9751586f174eebecdf47e5cd68dd9ca58e1f" }
            ),
            new SignatureRule(
                "EventManagerListOptimization.TriggerGameTickDebug",
                nameof(TungstenConfig.EnableEventManagerListReuse),
                "EventManagerListOptimization",
                "Vintagestory.Common.EventManager",
                "TriggerGameTickDebug",
                new[] { "System.Int64", "IWorldAccessor" },
                new[] { "e3df47128e6c00b41737f3064397e6c974a8f72e03a62a1c17a2e726d2509e56" }
            ),
            new SignatureRule(
                "ChunkLoadingOptimization.moveRequestsToGeneratingQueue",
                nameof(TungstenConfig.EnableChunkLoadingOptimization),
                "ChunkLoadingOptimization",
                "Vintagestory.Server.ServerSystemSupplyChunks",
                "moveRequestsToGeneratingQueue",
                Array.Empty<string>(),
                new[] { "aab38fd49d8f2176fd889463a60a74c7cc757072bce4ecd7f7192f636194c4cb" }
            ),
            new SignatureRule(
                "ChunkLoadingOptimization.deleteChunkColumns",
                nameof(TungstenConfig.EnableChunkLoadingOptimization),
                "ChunkLoadingOptimization",
                "Vintagestory.Server.ServerSystemSupplyChunks",
                "deleteChunkColumns",
                Array.Empty<string>(),
                new[] { "314c616e1af862838c0728c4e4c59e90e301fbc3467b69f50ceb863e4aebc6cc" }
            ),
            new SignatureRule(
                "EntitySimulationOptimization.TickEntities",
                nameof(TungstenConfig.EnableEntitySimulationOptimization),
                "EntitySimulationOptimization",
                "Vintagestory.Server.ServerSystemEntitySimulation",
                "TickEntities",
                new[] { "System.Single" },
                new[] { "0f20ee1733c1621c93d39108a6373010d362b5e69afd5ba6aa0a2a174eeeb2f6" }
            ),
            new SignatureRule(
                "SendPlayerEntityDeathsOptimization.SendPlayerEntityDeaths",
                nameof(TungstenConfig.EnableSendPlayerEntityDeathsOptimization),
                "SendPlayerEntityDeathsOptimization",
                "Vintagestory.Server.ServerSystemEntitySimulation",
                "SendPlayerEntityDeaths",
                Array.Empty<string>(),
                new[] { "62e1b588235e893dbe2ec8c0ab9ea3f078e030165846fac84fe2422731c17a89" }
            ),
            new SignatureRule(
                "PhysicsManagerMethodListOptimization.SendPositionsAndAnimations",
                nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization),
                "PhysicsManagerMethodListOptimization",
                "Vintagestory.Server.PhysicsManager",
                "SendPositionsAndAnimations",
                new[] { "System.Collections.Generic.Dictionary`2", "System.Collections.Generic.Dictionary`2", "System.Int32", "System.Boolean" },
                new[] { "9df8accb4ef468b497fd08ecfd41c3862194764395e91adc287529f914b98227" }
            ),
            new SignatureRule(
                "PhysicsManagerMethodListOptimization.SendTrackedEntitiesStateChanges",
                nameof(TungstenConfig.EnablePhysicsManagerMethodListOptimization),
                "PhysicsManagerMethodListOptimization",
                "Vintagestory.Server.PhysicsManager",
                "SendTrackedEntitiesStateChanges",
                Array.Empty<string>(),
                new[] { "ae2f7dc4a515b591f6494a357d68a6f99e93e053adf5c0b8ba2619944e5f2e19" }
            ),
            new SignatureRule(
                "ServerMainLinqOptimization.get_AllOnlinePlayers",
                nameof(TungstenConfig.EnableServerMainLinqOptimization),
                "ServerMainLinqOptimization",
                "Vintagestory.Server.ServerMain",
                "get_AllOnlinePlayers",
                Array.Empty<string>(),
                new[] { "6d30f4e7eb1a4744f538952c17b0c3c441af133104d9751adf2a269807e62b7e" }
            ),
            new SignatureRule(
                "PlaceholderOptimization.FillPlaceHolder",
                nameof(TungstenConfig.EnablePlaceholderOptimization),
                "PlaceholderOptimization",
                "Vintagestory.API.Common.RegistryObject",
                "FillPlaceHolder",
                new[] { "System.String", "OrderedDictionary" },
                new[] { "9702a426f7623413f95a39c76078667b3982d34065ee22154673b39e0512a7f8" }
            ),
            new SignatureRule(
                "EntityDespawnPacketOptimization.GetEntityDespawnPacket",
                nameof(TungstenConfig.EnableEntityDespawnPacketOptimization),
                "EntityDespawnPacketOptimization",
                "Vintagestory.Server.ServerPackets",
                "GetEntityDespawnPacket",
                new[] { "EntityDespawn" },
                new[] { "03c1a7d38c0857522ed7b24ce49a9349a0141eb0cb5cd21d4f49538d4dbe37b4" }
            ),
            new SignatureRule(
                "RecipeBaseLinqOptimization.MergeStacks",
                nameof(TungstenConfig.EnableRecipeBaseLinqOptimization),
                "RecipeBaseLinqOptimization",
                "Vintagestory.API.Common.RecipeBase",
                "MergeStacks",
                new[] { "ItemSlot[]", "ItemStack" },
                new[] { "2bb28f3c1b4b9b44cdb5e45c62b0c9cfc7e2718fd253af0f13060955103c3b17" }
            ),
            new SignatureRule(
                "RecipeBaseLinqOptimization.MatchWildcardIngredients",
                nameof(TungstenConfig.EnableRecipeBaseLinqOptimization),
                "RecipeBaseLinqOptimization",
                "Vintagestory.API.Common.RecipeBase",
                "MatchWildcardIngredients",
                new[] { "ItemStack", "IRecipeIngredient[]" },
                new[] { "36b451d0e2d7f5b7b337abc65aeb2dd8d67617b3027c3dbefd174a860ce506f3" }
            ),
            new SignatureRule(
                "BroadcastLinqOptimization.BroadcastArbitraryPacket_Bytes",
                nameof(TungstenConfig.EnableBroadcastLinqOptimization),
                "BroadcastLinqOptimization",
                "Vintagestory.Server.ServerMain",
                "BroadcastArbitraryPacket",
                new[] { "System.Byte[]", "IServerPlayer[]" },
                new[] { "1235b9e3e38c80d205a738f727e27058a6379038e5c613a6d3b587fe825cc728" }
            ),
            new SignatureRule(
                "BroadcastLinqOptimization.BroadcastArbitraryUdpPacket",
                nameof(TungstenConfig.EnableBroadcastLinqOptimization),
                "BroadcastLinqOptimization",
                "Vintagestory.Server.ServerMain",
                "BroadcastArbitraryUdpPacket",
                new[] { "Packet_UdpPacket", "IServerPlayer[]" },
                new[] { "65fa9ed086a2ebb44917a40f6af353ad6eb43ee7d956da083931bb51c8758ada" }
            ),
            new SignatureRule(
                "BulkEntityAttributesPacketOptimization.SendAttributesViaTCP",
                nameof(TungstenConfig.EnableBulkEntityAttributesPacketOptimization),
                "BulkEntityAttributesPacketOptimization",
                "Vintagestory.Server.PhysicsManager",
                "SendAttributesViaTCP",
                new[] { "ConnectedClient" },
                new[] { "f02b12260a1a76024c2f7572907802c71045941b0a95c4eff765450d53635f2f" }
            ),
            new SignatureRule(
                "GenTerraZeroAllocOptimization.ColumnNoise_ctor",
                nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization),
                "GenTerraZeroAllocOptimization",
                "Vintagestory.API.MathTools.NewNormalizedSimplexFractalNoise+ColumnNoise",
                ".ctor",
                new[] { "NewNormalizedSimplexFractalNoise", "System.Double", "System.Double[]", "System.Double[]", "System.Double", "System.Double" },
                new[] { "a818ee19d5cb8d6fb8c7ae6e20dfd9fba969a4e9544915b8c60ca0043a400d10" }
            ),
            new SignatureRule(
                "GenTerraZeroAllocOptimization.initWorldGen",
                nameof(TungstenConfig.EnableGenTerraZeroAllocOptimization),
                "GenTerraZeroAllocOptimization",
                "Vintagestory.ServerMods.GenTerra",
                "initWorldGen",
                Array.Empty<string>(),
                new[] { "c165bdbf95d3e3c45928d5eedabd5aebae235fbb06bf0170d75f1ec811a7949d" }
            ),
            new SignatureRule(
                "GenTerraBitArrayOptimization.generate",
                nameof(TungstenConfig.EnableGenTerraBitArrayOptimization),
                "GenTerraBitArrayOptimization",
                ResolveGenTerraGenerate,
                new[] { "dabe114c64330461705506a4693eebae74f0979e8f2bd805389e393a77f266cf" }
            ),
            new SignatureRule(
                "GenTerraBitArrayOptimization.generate_lambda",
                nameof(TungstenConfig.EnableGenTerraBitArrayOptimization),
                "GenTerraBitArrayOptimization",
                ResolveGenTerraBitArrayLambda,
                new[] { "ce8bddb4e59439833da4b30bab795501f642062de123725c5b215be6a6ab0fec" }
            ),
            new SignatureRule(
                "DbPruneOptimization.prune_lambda",
                nameof(TungstenConfig.EnableDbPruneOptimization),
                "DbPruneOptimization",
                ResolveDbPruneBackgroundLambda,
                new[] { "f1fc0d25383054bf526707525588dc65282f4318d8e512e12776d073ea966152" }
            ),
            new SignatureRule(
                "DbPruneOptimization.prune_chunk_lambda",
                nameof(TungstenConfig.EnableDbPruneOptimization),
                "DbPruneOptimization",
                ResolveDbPruneChunkLambda,
                new[] { "a7b4a3a021b1cbb55851a66f7cef1e4c1ea25732c7934622f306749d64f655a8" }
            ),
            new SignatureRule(
                "ServerAssetsPacketCacheOptimization.SendServerAssets",
                nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization),
                "ServerAssetsPacketCacheOptimization",
                "Vintagestory.Server.ServerMain",
                "SendServerAssets",
                new[] { "IServerPlayer" },
                new[] { "fb7637037623fe8115b92106707fda3716695c7d59156eb1be6e2f7a2341d818" }
            ),
            new SignatureRule(
                "ServerAssetsPacketCacheOptimization.SendPacket",
                nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization),
                "ServerAssetsPacketCacheOptimization",
                "Vintagestory.Server.ServerMain",
                "SendPacket",
                new[] { "System.Int32", "BoxedPacket" },
                new[] { "859769254e5dcd4bf1327ddb9c00672bd0d8d5cbe71cc720da077fde4dfdab3e" }
            ),
            new SignatureRule(
                "ServerAssetsPacketCacheOptimization.PreparePacketForSending",
                nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization),
                "ServerAssetsPacketCacheOptimization",
                "Vintagestory.Server.Network.TcpNetConnection",
                "PreparePacketForSending",
                new[] { "BoxedPacket", "System.Boolean", "System.Boolean&" },
                new[] { "76f8d6ee47551165d6fc2ff3cf6be365b5a89619175b14f6a9590ad151b7afda" }
            ),
            new SignatureRule(
                "ServerAssetsPacketCacheOptimization.HiPerformanceSend",
                nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization),
                "ServerAssetsPacketCacheOptimization",
                "Vintagestory.Server.Network.TcpNetConnection",
                "HiPerformanceSend",
                new[] { "BoxedPacket", "ILogger", "System.Boolean" },
                new[] { "8a008a6ef0bab2ca80584ac8dcffc214c3a74f93aac035d3fb173aadb81dfc0a" }
            ),
            new SignatureRule(
                "ServerAssetsPacketCacheOptimization.SendPreparedPacket",
                nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization),
                "ServerAssetsPacketCacheOptimization",
                "Vintagestory.Server.Network.TcpNetConnection",
                "SendPreparedPacket",
                new[] { "System.Byte[]", "System.Boolean", "ILogger" },
                new[] { "10d73dfd7a55cdfa633d2dbdaefd18dc2a01185fc9e751d583f45d0e5c058285" }
            ),
            new SignatureRule(
                "ServerAssetsPacketCacheOptimization.SendPreparedBytes",
                nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization),
                "ServerAssetsPacketCacheOptimization",
                "Vintagestory.Server.Network.TcpNetConnection",
                "SendPreparedBytes",
                new[] { "System.Byte[]", "System.Int32", "System.Boolean" },
                new[] { "38f380d44c000180a4898995ed39a5d034e783d14a82f7f02e268a30197e85ee" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.getBlockEntityData",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.Server.ServerPackets",
                "getBlockEntityData",
                new[] { "BlockEntity", "FastMemoryStream", "BinaryWriter" },
                new[] { "029cc79a3f7861cfaa12dd2d1c6ed76547134977cc2e0476f773620c332356d3" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.BlockEntityToPacket",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.Server.ServerSystemBlockSimulation",
                "BlockEntityToPacket",
                new[] { "BlockEntity", "FastMemoryStream" },
                new[] { "ecb707d55006a2e14e4d5bde23cb75fc5970c3dc413ab17e2570aac016b761a1" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.SlotsToTreeAttributes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Common.InventoryBase",
                "SlotsToTreeAttributes",
                new[] { "ItemSlot[]", "ITreeAttribute" },
                new[] { "98ea9a130d4a7c95463376d05dd1a13c5f0a30e198ec8fb49e6e4e64f6bf0cae" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.InWorldContainer_ToTreeAttributes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.GameContent.InWorldContainer",
                "ToTreeAttributes",
                new[] { "ITreeAttribute" },
                new[] { "05b98713584fedbc1a9a44116663cb4f1b2b173b6ba99a0a56a3da91d4a6db0d" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.ItemStack_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Common.ItemStack",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "4f77b3c1bacf61b670f7143d32cba9a15f0b709aaa1b196df25ac86de35f4a95" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.TreeAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.TreeAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "6675590e4e7591a8880e3f619b6782c800e5665ed9d64a39fb7786467aff8853" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.BoolAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.BoolAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "ba5741b6991ff0a7fa61f9f389f56c0eaad695c134353096ff0f652f0b0abb31" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.IntAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.IntAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "5522da1960106e558574ef85c8ee77b31566fa01774e341f3da0c59ca3f0b4f5" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.LongAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.LongAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "57b4d7b83fa03e0d05726c00a67b25365ca1651c9b58fe97c635065194053e0a" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.FloatAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.FloatAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "d058933542eb697214ca99005b438233329b5afb4ecb3762575c9f0e3c79e6a5" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.DoubleAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.DoubleAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "425a6a2739d9427a8538b203f9c02760f30bfd0e05f6f19b4b0596b8cc794e17" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.StringAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.StringAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "ca2937abd58ef6a4817bcc6667d7b7c126729cd62964e6df124897d7b59c35fb" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.ByteArrayAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.ByteArrayAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "f0601cb9d2d2e76c803eb878526d245b97b048cbc5df8e8754aec4577a712491" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.StringArrayAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.StringArrayAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "33f341f4ce6daf2b3f544879c9699eb2d87cd331b78655a5ee9962f4723d3f7f" }
            ),
            new SignatureRule(
                "BlockEntityPacketOptimization.ItemstackAttribute_ToBytes",
                nameof(TungstenConfig.EnableBlockEntityPacketOptimization),
                "BlockEntityPacketOptimization",
                "Vintagestory.API.Datastructures.ItemstackAttribute",
                "ToBytes",
                new[] { "BinaryWriter" },
                new[] { "35cbd3da8c2c5ea6dbac76a111b73c484b6c8a3e736d00d4757d6963222355cf" }
            )
        };

        private sealed class SignatureRule
        {
            public SignatureRule(
                string ruleKey,
                string configProperty,
                string optimizationKey,
                string typeName,
                string methodName,
                string[] parameterTypeContains,
                string[] expectedSignatures)
            {
                RuleKey = ruleKey;
                ConfigProperty = configProperty;
                OptimizationKey = optimizationKey;
                TypeName = typeName;
                MethodName = methodName;
                ParameterTypeContains = parameterTypeContains;
                ExpectedSignatures = expectedSignatures;
            }

            public SignatureRule(
                string ruleKey,
                string configProperty,
                string optimizationKey,
                Func<Dictionary<string, Type>, MethodBase> customResolver,
                string[] expectedSignatures)
            {
                RuleKey = ruleKey;
                ConfigProperty = configProperty;
                OptimizationKey = optimizationKey;
                CustomResolver = customResolver;
                ParameterTypeContains = Array.Empty<string>();
                ExpectedSignatures = expectedSignatures;
            }

            public string RuleKey { get; }
            public string ConfigProperty { get; }
            public string OptimizationKey { get; }
            public string TypeName { get; }
            public string MethodName { get; }
            public string[] ParameterTypeContains { get; }
            public Func<Dictionary<string, Type>, MethodBase> CustomResolver { get; }
            public string[] ExpectedSignatures { get; }

            public bool MatchesSignature(string signature)
            {
                if (string.IsNullOrEmpty(signature) || ExpectedSignatures == null)
                    return false;

                for (int i = 0; i < ExpectedSignatures.Length; i++)
                {
                    if (string.Equals(ExpectedSignatures[i], signature, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                return false;
            }
        }

        public sealed class ValidationResult
        {
            private readonly HashSet<string> disabledConfigProperties = new HashSet<string>(StringComparer.Ordinal);
            private readonly HashSet<string> disabledOptimizationKeys = new HashSet<string>(StringComparer.Ordinal);

            public bool WasRun { get; internal set; }
            public int CheckedRules { get; internal set; }
            public int DisabledOptimizations => disabledConfigProperties.Count;
            public IReadOnlyCollection<string> DisabledConfigProperties => disabledConfigProperties;
            public IReadOnlyCollection<string> DisabledOptimizationKeys => disabledOptimizationKeys;

            public bool IsDisabled(string configProperty)
            {
                return !string.IsNullOrEmpty(configProperty) && disabledConfigProperties.Contains(configProperty);
            }

            internal bool MarkDisabled(string configProperty, string optimizationKey)
            {
                if (!string.IsNullOrEmpty(optimizationKey))
                    disabledOptimizationKeys.Add(optimizationKey);

                return !string.IsNullOrEmpty(configProperty) && disabledConfigProperties.Add(configProperty);
            }
        }

        private static volatile ValidationResult lastResult = new ValidationResult();

        public static ValidationResult LastResult => lastResult;

        public static bool IsOptimizationDisabled(string configProperty)
        {
            return lastResult.IsDisabled(configProperty);
        }

        public static void ResetState()
        {
            lastResult = new ValidationResult();
        }

        /// <summary>
        /// Re-applies boot-time IL-mismatch circuit-breaker disables after runtime circuit-breaker resets
        /// (e.g., /tungsten reload or /tungsten unifiedruntimecircuitbreaker on).
        /// </summary>
        public static void ReapplyCircuitBreakerDisables()
        {
            var result = lastResult;
            foreach (var key in result.DisabledOptimizationKeys)
            {
                OptimizationRuntimeCircuitBreaker.Disable(key, "IL signature mismatch", emitLog: false);
            }
        }

        public static ValidationResult ValidateAndApply(ICoreServerAPI api, TungstenConfig config)
        {
            var result = ValidateRules(api, config, rules);
            lastResult = result;
            return result;
        }

        internal static ValidationResult ValidateSingleRuleForTesting(
            ICoreServerAPI api,
            TungstenConfig config,
            string ruleKey,
            string configProperty,
            string optimizationKey,
            string typeName,
            string methodName,
            string[] parameterTypeContains,
            string[] expectedSignatures,
            bool updateLastResult = false)
        {
            var syntheticRule = new SignatureRule(
                ruleKey,
                configProperty,
                optimizationKey,
                typeName,
                methodName,
                parameterTypeContains ?? Array.Empty<string>(),
                expectedSignatures ?? Array.Empty<string>());

            var result = ValidateRules(api, config, new[] { syntheticRule });
            if (updateLastResult)
                lastResult = result;

            return result;
        }

        private static ValidationResult ValidateRules(
            ICoreServerAPI api,
            TungstenConfig config,
            SignatureRule[] ruleSet)
        {
            var result = new ValidationResult();
            if (api == null || config == null || !config.EnableIlSignatureManifestValidation)
                return result;

            result.WasRun = true;
            var typeCache = new Dictionary<string, Type>(StringComparer.Ordinal);
            var signatureCache = new Dictionary<MethodBase, string>();

            foreach (var rule in ruleSet)
            {
                if (!GetConfigFlag(config, rule.ConfigProperty))
                    continue;

                result.CheckedRules++;

                if (!TryResolveMethod(rule, typeCache, out MethodBase method, out string resolveError))
                {
                    RecordInMemoryDisable(api, result, rule, resolveError);
                    continue;
                }

                if (!signatureCache.TryGetValue(method, out string currentSignature))
                {
                    if (!TryComputeCanonicalSignature(method, out currentSignature, out string hashError))
                    {
                        RecordInMemoryDisable(api, result, rule, "could not compute canonical IL signature (" + hashError + ")");
                        continue;
                    }
                    signatureCache[method] = currentSignature;
                }

                if (!rule.MatchesSignature(currentSignature))
                {
                    RecordInMemoryDisable(
                        api,
                        result,
                        rule,
                        "canonical IL signature mismatch (got " + currentSignature + ")"
                    );
                }
            }

            string version = GetRuntimeGameVersion();
            if (result.DisabledOptimizations == 0)
            {
                api.Logger.Notification(
                    "[Tungsten] [ILSignatureManifest] Validation passed (" + result.CheckedRules +
                    " rule(s) checked on game version " + version + ")"
                );
            }
            else
            {
                api.Logger.Warning(
                    "[Tungsten] [ILSignatureManifest] Skipped " + result.DisabledOptimizations +
                    " optimization(s) in memory due to IL signature mismatch on game version " + version +
                    "; falling back to vanilla paths (tungsten.json not modified)"
                );
            }

            return result;
        }

        /// <summary>
        /// Version of the game this server is running. <c>GameVersion.ShortGameVersion</c> is a <c>const</c>, which the
        /// compiler copies into this assembly, so reading it directly would report the version Tungsten was built
        /// against. The raw constant is read from the loaded game assembly's metadata instead.
        /// </summary>
        internal static string GetRuntimeGameVersion()
        {
            try
            {
                FieldInfo field = typeof(GameVersion).GetField(nameof(GameVersion.ShortGameVersion), BindingFlags.Public | BindingFlags.Static);
                if (field != null && field.IsLiteral && field.GetRawConstantValue() is string value && !string.IsNullOrWhiteSpace(value))
                    return NormalizeVersion(value);
            }
            catch (Exception)
            {
                // Fall through to the assembly version.
            }

            Version assemblyVersion = typeof(GameVersion).Assembly.GetName().Version;
            return assemblyVersion == null ? "unknown" : NormalizeVersion(assemblyVersion.ToString(3));
        }

        private static string NormalizeVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
                return "unknown";

            string core = version.Split('-')[0];
            string[] parts = core.Split('.');
            if (parts.Length >= 3)
                return parts[0] + "." + parts[1] + "." + parts[2];

            return core;
        }

        private static Type ResolveTypeCached(string typeName, Dictionary<string, Type> typeCache)
        {
            if (string.IsNullOrEmpty(typeName))
                return null;

            if (!typeCache.TryGetValue(typeName, out Type resolved))
            {
                resolved = AccessTools.TypeByName(typeName);
                typeCache[typeName] = resolved;
            }

            return resolved;
        }

        private static bool TryResolveMethod(
            SignatureRule rule,
            Dictionary<string, Type> typeCache,
            out MethodBase method,
            out string error)
        {
            method = null;
            error = null;

            if (rule.CustomResolver != null)
            {
                method = rule.CustomResolver(typeCache);
                if (method == null)
                {
                    error = "target method not found or ambiguous";
                    return false;
                }
                return true;
            }

            var type = ResolveTypeCached(rule.TypeName, typeCache);
            if (type == null)
            {
                error = "target type not found (" + rule.TypeName + ")";
                return false;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic |
                                       BindingFlags.Instance | BindingFlags.Static |
                                       BindingFlags.DeclaredOnly;

            IEnumerable<MethodBase> candidates = string.Equals(rule.MethodName, ".ctor", StringComparison.Ordinal)
                ? type.GetConstructors(flags)
                : type.GetMethods(flags).Where(m => string.Equals(m.Name, rule.MethodName, StringComparison.Ordinal));

            MethodBase found = null;
            int matches = 0;

            foreach (var candidate in candidates)
            {
                var parameters = candidate.GetParameters();
                if (parameters.Length != rule.ParameterTypeContains.Length)
                    continue;

                bool match = true;
                for (int i = 0; i < parameters.Length; i++)
                {
                    string fullName = parameters[i].ParameterType.FullName ?? parameters[i].ParameterType.Name;
                    if (!fullName.Contains(rule.ParameterTypeContains[i], StringComparison.Ordinal))
                    {
                        match = false;
                        break;
                    }
                }

                if (!match)
                    continue;

                found = candidate;
                matches++;
            }

            if (matches == 1)
            {
                method = found;
                return true;
            }

            error = matches == 0
                ? "target method not found"
                : "target method resolution ambiguous (" + matches + " matches)";
            return false;
        }

        private static MethodBase ResolveGenTerraGenerate(Dictionary<string, Type> typeCache)
        {
            var genTerraType = ResolveTypeCached("Vintagestory.ServerMods.GenTerra", typeCache);
            return GenTerraBitArrayOptimizer.ResolveGenerateMethod(genTerraType);
        }

        private static MethodBase ResolveGenTerraBitArrayLambda(Dictionary<string, Type> typeCache)
        {
            var genTerraType = ResolveTypeCached("Vintagestory.ServerMods.GenTerra", typeCache);
            return GenTerraBitArrayOptimizer.ResolveParallelLambda(genTerraType);
        }

        private static MethodBase ResolveDbPruneBackgroundLambda(Dictionary<string, Type> typeCache)
        {
            var commandsType = ResolveTypeCached("Vintagestory.Server.ServerSystemSupplyChunkCommands", typeCache);
            return DbPruneOptimizer.ResolvePruneBackgroundLambda(commandsType);
        }

        private static MethodBase ResolveDbPruneChunkLambda(Dictionary<string, Type> typeCache)
        {
            var commandsType = ResolveTypeCached("Vintagestory.Server.ServerSystemSupplyChunkCommands", typeCache);
            return DbPruneOptimizer.ResolvePruneChunkLambda(commandsType);
        }

        /// <summary>
        /// Computes a deterministic, token-independent SHA-256 fingerprint of a method or
        /// constructor's original unpatched IL instructions.
        /// </summary>
        public static bool TryComputeCanonicalSignature(MethodBase method, out string signature)
        {
            return TryComputeCanonicalSignature(method, out signature, out _);
        }

        private static bool TryComputeCanonicalSignature(MethodBase method, out string signature, out string error)
        {
            signature = null;
            error = null;

            if (method == null)
            {
                error = "null method";
                return false;
            }

            try
            {
                var body = method.GetMethodBody();
                if (body == null)
                {
                    error = "method has no IL body";
                    return false;
                }

                var sb = new StringBuilder(2048);
                var visited = new HashSet<MethodBase>();
                if (!AppendMethodCanonical(sb, method, method.DeclaringType, visited, out error))
                    return false;

                byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
                signature = Convert.ToHexStringLower(digest);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.GetType().Name + ": " + ex.Message;
                return false;
            }
        }

        private static bool AppendMethodCanonical(
            StringBuilder sb,
            MethodBase method,
            Type rootDeclaringType,
            HashSet<MethodBase> visited,
            out string error)
        {
            error = null;
            if (!visited.Add(method))
                return true;

            var body = method.GetMethodBody();
            if (body == null)
            {
                error = "method has no IL body";
                return false;
            }

            var instrs = PatchProcessor.GetOriginalInstructions(method);
            if (instrs == null || instrs.Count == 0)
            {
                error = "no original IL instructions";
                return false;
            }

            var labelIndex = new Dictionary<Label, int>();
            for (int i = 0; i < instrs.Count; i++)
            {
                var labels = instrs[i].labels;
                for (int l = 0; l < labels.Count; l++)
                {
                    labelIndex[labels[l]] = i;
                }
            }

            sb.Append("SIG:").Append(FormatMember(method)).Append('\n');
            sb.Append("INITLOCALS:").Append(body.InitLocals ? '1' : '0').Append('\n');
            var localVariables = body.LocalVariables;
            for (int i = 0; i < localVariables.Count; i++)
            {
                var lv = localVariables[i];
                sb.Append("LV:")
                  .Append(lv.LocalIndex.ToString(CultureInfo.InvariantCulture))
                  .Append(':')
                  .Append(FormatType(lv.LocalType))
                  .Append(lv.IsPinned ? ":P" : string.Empty)
                  .Append('\n');
            }

            List<MethodInfo> nestedLambdas = null;

            for (int i = 0; i < instrs.Count; i++)
            {
                var ci = instrs[i];
                var blocks = ci.blocks;
                for (int b = 0; b < blocks.Count; b++)
                {
                    sb.Append("BLK:")
                      .Append(((int)blocks[b].blockType).ToString(CultureInfo.InvariantCulture))
                      .Append(':')
                      .Append(FormatType(blocks[b].catchType))
                      .Append('\n');
                }

                sb.Append(NormalizeOpcode(ci.opcode).ToString("x4", CultureInfo.InvariantCulture)).Append(':');
                AppendOperand(sb, ci.opcode, ci.operand, i, labelIndex, rootDeclaringType, ref nestedLambdas);
                sb.Append('\n');
            }

            if (nestedLambdas != null)
            {
                for (int i = 0; i < nestedLambdas.Count; i++)
                {
                    sb.Append("NESTED:\n");
                    if (!AppendMethodCanonical(sb, nestedLambdas[i], rootDeclaringType, visited, out error))
                        return false;
                }
            }

            return true;
        }

        private static short NormalizeOpcode(OpCode opcode)
        {
            if (opcode == OpCodes.Br_S) return OpCodes.Br.Value;
            if (opcode == OpCodes.Brfalse_S) return OpCodes.Brfalse.Value;
            if (opcode == OpCodes.Brtrue_S) return OpCodes.Brtrue.Value;
            if (opcode == OpCodes.Beq_S) return OpCodes.Beq.Value;
            if (opcode == OpCodes.Bge_S) return OpCodes.Bge.Value;
            if (opcode == OpCodes.Bgt_S) return OpCodes.Bgt.Value;
            if (opcode == OpCodes.Ble_S) return OpCodes.Ble.Value;
            if (opcode == OpCodes.Blt_S) return OpCodes.Blt.Value;
            if (opcode == OpCodes.Bne_Un_S) return OpCodes.Bne_Un.Value;
            if (opcode == OpCodes.Bge_Un_S) return OpCodes.Bge_Un.Value;
            if (opcode == OpCodes.Bgt_Un_S) return OpCodes.Bgt_Un.Value;
            if (opcode == OpCodes.Ble_Un_S) return OpCodes.Ble_Un.Value;
            if (opcode == OpCodes.Blt_Un_S) return OpCodes.Blt_Un.Value;
            if (opcode == OpCodes.Leave_S) return OpCodes.Leave.Value;
            return opcode.Value;
        }

        private static bool IsNestedCompilerGenerated(MethodInfo candidate, Type outerDeclaringType)
        {
            if (outerDeclaringType == null || candidate?.DeclaringType == null)
                return false;

            Type decl = candidate.DeclaringType;
            bool isCompilerGen = decl.IsDefined(typeof(CompilerGeneratedAttribute), false) ||
                                 decl.Name.StartsWith("<>", StringComparison.Ordinal);
            if (!isCompilerGen)
                return false;

            Type cur = decl.DeclaringType;
            while (cur != null)
            {
                if (cur == outerDeclaringType)
                    return true;
                cur = cur.DeclaringType;
            }

            return false;
        }

        private static void AppendOperand(
            StringBuilder sb,
            OpCode opcode,
            object operand,
            int instructionIndex,
            Dictionary<Label, int> labelIndex,
            Type rootDeclaringType,
            ref List<MethodInfo> nestedLambdas)
        {
            switch (operand)
            {
                case null:
                    break;
                case MethodBase mb:
                    sb.Append("M:").Append(FormatMember(mb));
                    if (opcode == OpCodes.Ldftn && mb is MethodInfo mi && IsNestedCompilerGenerated(mi, rootDeclaringType))
                    {
                        nestedLambdas ??= new List<MethodInfo>();
                        nestedLambdas.Add(mi);
                    }
                    break;
                case FieldInfo fi:
                    sb.Append("F:")
                      .Append(FormatType(fi.DeclaringType))
                      .Append("::")
                      .Append(NormalizeCompilerName(fi.Name))
                      .Append(':')
                      .Append(FormatType(fi.FieldType));
                    break;
                case Type ty:
                    sb.Append("T:").Append(FormatType(ty));
                    break;
                case string s:
                    sb.Append("S:").Append(s.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(s);
                    break;
                case Label lbl:
                    sb.Append("B:")
                      .Append(labelIndex.TryGetValue(lbl, out int targetIdx)
                          ? (targetIdx - instructionIndex).ToString(CultureInfo.InvariantCulture)
                          : "?");
                    break;
                case Label[] lbls:
                    sb.Append("SW:");
                    for (int k = 0; k < lbls.Length; k++)
                    {
                        if (k > 0) sb.Append(',');
                        sb.Append(labelIndex.TryGetValue(lbls[k], out int targetIdx2)
                            ? (targetIdx2 - instructionIndex).ToString(CultureInfo.InvariantCulture)
                            : "?");
                    }
                    break;
                case LocalVariableInfo lv:
                    sb.Append("L:")
                      .Append(lv.LocalIndex.ToString(CultureInfo.InvariantCulture))
                      .Append(':')
                      .Append(FormatType(lv.LocalType));
                    if (lv.IsPinned)
                        sb.Append(":P");
                    break;
                case float f:
                    sb.Append("R4:").Append(BitConverter.SingleToInt32Bits(f).ToString("x8", CultureInfo.InvariantCulture));
                    break;
                case double d:
                    sb.Append("R8:").Append(BitConverter.DoubleToInt64Bits(d).ToString("x16", CultureInfo.InvariantCulture));
                    break;
                case IFormattable formattable:
                    sb.Append("N:")
                      .Append(operand.GetType().Name)
                      .Append(':')
                      .Append(formattable.ToString(null, CultureInfo.InvariantCulture));
                    break;
                default:
                    sb.Append("O:").Append(operand);
                    break;
            }
        }

        private static string NormalizeCompilerName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return string.Empty;

            name = CompilerDisplayClassRegex().Replace(name, "<>c__DisplayClass_$1");
            name = CompilerCacheFieldRegex().Replace(name, "<>9__$1");
            name = CompilerLambdaRegex().Replace(name, "$1_$2");
            name = CompilerStateMachineRegex().Replace(name, "d__");
            return name;
        }

        private static string FormatType(Type type)
        {
            if (type == null)
                return string.Empty;

            if (type.IsGenericParameter)
                return (type.IsGenericMethodParameter ? "!!" : "!") + type.GenericParameterPosition.ToString(CultureInfo.InvariantCulture);

            if (type.IsByRef)
                return FormatType(type.GetElementType()) + "&";

            if (type.IsPointer)
                return FormatType(type.GetElementType()) + "*";

            if (type.IsArray)
                return FormatType(type.GetElementType()) + "[" + new string(',', type.GetArrayRank() - 1) + "]";

            if (type.IsGenericType)
            {
                var def = type.GetGenericTypeDefinition();
                string defName = NormalizeCompilerName(def.FullName ?? def.Name);
                var args = type.GetGenericArguments();
                var sb = new StringBuilder(defName.Length + 16);
                sb.Append(defName).Append('<');
                for (int i = 0; i < args.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(FormatType(args[i]));
                }
                sb.Append('>');
                return sb.ToString();
            }

            return NormalizeCompilerName(type.FullName ?? type.Name);
        }

        private static string FormatMember(MethodBase member)
        {
            var sb = new StringBuilder(64);
            sb.Append(FormatType(member.DeclaringType))
              .Append("::")
              .Append(NormalizeCompilerName(member.Name));

            if (member.IsGenericMethod)
            {
                var gArgs = member.GetGenericArguments();
                sb.Append('<');
                for (int i = 0; i < gArgs.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(FormatType(gArgs[i]));
                }
                sb.Append('>');
            }

            var parameters = member.GetParameters();
            sb.Append('(');
            for (int i = 0; i < parameters.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(FormatType(parameters[i].ParameterType));
            }
            sb.Append(')');

            if (member is MethodInfo mi)
            {
                sb.Append(':').Append(FormatType(mi.ReturnType));
            }

            return sb.ToString();
        }

        private static bool GetConfigFlag(TungstenConfig config, string propertyName)
        {
            var prop = typeof(TungstenConfig).GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            if (prop == null || prop.PropertyType != typeof(bool))
                return false;

            return (bool)prop.GetValue(config);
        }

        private static void RecordInMemoryDisable(
            ICoreServerAPI api,
            ValidationResult result,
            SignatureRule rule,
            string reason)
        {
            result.MarkDisabled(rule.ConfigProperty, rule.OptimizationKey);
            OptimizationRuntimeCircuitBreaker.Disable(rule.OptimizationKey, "IL signature mismatch", emitLog: false);

            api.Logger.Warning(
                "[Tungsten] [ILSignatureManifest] Skipping " + rule.OptimizationKey +
                " for this session due to rule " + rule.RuleKey + ": " + reason
            );
        }

        /// <summary>
        /// Dumps token-independent canonical IL signatures for all tracked rules on the running game version.
        /// Use via /tungsten manifest to capture signatures when a game update legitimately changes a target method.
        /// </summary>
        public static void DumpCurrentHashes(ICoreServerAPI api)
        {
            _ = DumpCurrentHashesWithSummary(api);
        }

        internal static string DumpCurrentHashesWithSummary(ICoreServerAPI api)
        {
            if (api == null)
                return "Server API unavailable; cannot dump canonical IL signatures.";

            string version = GetRuntimeGameVersion();
            api.Logger.Notification("[Tungsten] [ILSignatureManifest] Dumping canonical IL signatures for version " + version + ":");

            var typeCache = new Dictionary<string, Type>(StringComparer.Ordinal);
            var signatureCache = new Dictionary<MethodBase, string>();
            int matched = 0;
            int mismatched = 0;
            int notFound = 0;
            int hashFailed = 0;

            foreach (var rule in rules)
            {
                if (!TryResolveMethod(rule, typeCache, out MethodBase method, out string resolveError))
                {
                    notFound++;
                    api.Logger.Warning("[Tungsten] [ILSignatureManifest]   " + rule.RuleKey + " = NOT FOUND (" + resolveError + ")");
                    continue;
                }

                if (!signatureCache.TryGetValue(method, out string hash))
                {
                    if (!TryComputeCanonicalSignature(method, out hash, out string hashError))
                    {
                        hashFailed++;
                        api.Logger.Warning("[Tungsten] [ILSignatureManifest]   " + rule.RuleKey + " = HASH FAILED (" + hashError + ")");
                        continue;
                    }
                    signatureCache[method] = hash;
                }

                bool isMatch = rule.MatchesSignature(hash);
                if (isMatch)
                    matched++;
                else
                    mismatched++;

                string status = isMatch ? "MATCH" : "MISMATCH";
                api.Logger.Notification("[Tungsten] [ILSignatureManifest]   " + rule.RuleKey + " [" + status + "] = \"" + hash + "\"");
            }

            return $"Canonical IL signatures dumped ({rules.Length} rules: {matched} match, {mismatched} mismatch, {notFound} missing, {hashFailed} error). Check server-main.log for output.";
        }
    }
}
