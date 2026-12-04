using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Common;
using Vintagestory.Server;
using Vintagestory.Server.Network;

namespace Tungsten
{
    /// <summary>
    /// Caches the prepared (compressed or raw-framed) ServerAssets TCP packet bytes per BoxedPacket
    /// instance so dedicated-server and Open-to-LAN TCP joins compress the server assets packet once
    /// instead of re-compressing and allocating a multi-megabyte buffer on every player join.
    ///
    /// Singleplayer (DummyNetConnection) and custom NetConnection or TcpNetConnection subclasses keep
    /// the unmodified vanilla path. Cache entries are stored in a ConditionalWeakTable so they are
    /// reclaimed automatically if a BoxedPacket is replaced or GC'd, and cleared immediately on
    /// TungstenMod.Dispose().
    /// </summary>
    public static class ServerAssetsPacketCacheOptimizer
    {
        private const string OptimizationKey = "ServerAssetsPacketCacheOptimization";
        private const int TcpPacketHeaderSize = 4;
        private const int CompressionFlagBitShift = 31;

        private sealed record BoundDelegates(
            Action<ServerMain, int, BoxedPacket> SendPacket,
            Action<ServerMain, EnumSendResult, int, ConnectedClient> HandleSendingResult,
            MethodInfo SendPacketMethod,
            MethodInfo TcpPreparePacketMethod,
            MethodInfo TcpHiPerformanceSendMethod,
            MethodInfo TcpSendPreparedPacketMethod,
            MethodInfo TcpSendPreparedBytesMethod);

        private sealed record CacheEntry(
            WeakReference<byte[]> SourceBufferRef,
            int SourceLength,
            bool CompressionAllowed,
            ICompression Compressor,
            byte[] PreparedBytes,
            int LengthSent,
            bool Compressed)
        {
            public bool Matches(
                byte[] sourceBuffer,
                int sourceLength,
                bool compressionAllowed,
                ICompression compressor)
            {
                return SourceLength == sourceLength &&
                       CompressionAllowed == compressionAllowed &&
                       ReferenceEquals(Compressor, compressor) &&
                       SourceBufferRef.TryGetTarget(out byte[] cachedSource) &&
                       ReferenceEquals(cachedSource, sourceBuffer);
            }
        }

        private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(OptimizationKey);
        private static readonly Lock cacheLock = new();
        private static readonly ConditionalWeakTable<BoxedPacket, CacheEntry> cache = new();

        private static volatile BoundDelegates boundDelegates;
        private static volatile bool active;
        private static volatile bool transpilerMatched;

        public static void ApplyPatches(Harmony harmony, ICoreServerAPI api)
        {
            if (!circuitFlag.IsActive)
                return;

            var sendServerAssets = AccessTools.Method(
                typeof(ServerMain),
                nameof(ServerMain.SendServerAssets),
                new[] { typeof(IServerPlayer) });

            var sendPacketMethod = AccessTools.Method(
                typeof(ServerMain),
                "SendPacket",
                new[] { typeof(int), typeof(BoxedPacket) });

            var handleSendingResultMethod = AccessTools.Method(
                typeof(ServerMain),
                "HandleSendingResult",
                new[] { typeof(EnumSendResult), typeof(int), typeof(ConnectedClient) });

            var tcpPreparePacketMethod = AccessTools.Method(
                typeof(TcpNetConnection),
                nameof(TcpNetConnection.PreparePacketForSending),
                new[] { typeof(BoxedPacket), typeof(bool), typeof(bool).MakeByRefType() });

            var tcpHiPerformanceSendMethod = AccessTools.Method(
                typeof(TcpNetConnection),
                nameof(TcpNetConnection.HiPerformanceSend),
                new[] { typeof(BoxedPacket), typeof(ILogger), typeof(bool) });

            var tcpSendPreparedPacketMethod = AccessTools.Method(
                typeof(TcpNetConnection),
                nameof(TcpNetConnection.SendPreparedPacket),
                new[] { typeof(byte[]), typeof(bool), typeof(ILogger) });

            var tcpSendPreparedBytesMethod = AccessTools.Method(
                typeof(TcpNetConnection),
                nameof(TcpNetConnection.SendPreparedBytes),
                new[] { typeof(byte[]), typeof(int), typeof(bool) });

            if (sendServerAssets == null || sendPacketMethod == null || handleSendingResultMethod == null ||
                tcpPreparePacketMethod == null || tcpHiPerformanceSendMethod == null ||
                tcpSendPreparedPacketMethod == null || tcpSendPreparedBytesMethod == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization), "SendServerAssets", false, "required ServerMain/TcpNetConnection method not found");
                OptimizationRuntimeCircuitBreaker.Disable(
                    OptimizationKey,
                    "Required ServerMain/TcpNetConnection methods not found");
                return;
            }

            var delegates = new BoundDelegates(
                AccessTools.MethodDelegate<Action<ServerMain, int, BoxedPacket>>(sendPacketMethod),
                AccessTools.MethodDelegate<Action<ServerMain, EnumSendResult, int, ConnectedClient>>(handleSendingResultMethod),
                sendPacketMethod,
                tcpPreparePacketMethod,
                tcpHiPerformanceSendMethod,
                tcpSendPreparedPacketMethod,
                tcpSendPreparedBytesMethod);

            boundDelegates = delegates;
            transpilerMatched = false;

            try
            {
                harmony.Patch(
                    sendServerAssets,
                    transpiler: new HarmonyMethod(typeof(ServerAssetsPacketCacheOptimizer), nameof(SendServerAssets_Transpiler)));

                if (!transpilerMatched)
                {
                    harmony.Unpatch(sendServerAssets, HarmonyPatchType.Transpiler, harmony.Id);
                    active = false;
                    OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization), "SendServerAssets", false, "transpiler did not replace SendPacket");
                    return;
                }

                active = true;
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization), "SendServerAssets", true);
            }
            catch (Exception ex)
            {
                active = false;
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization), "SendServerAssets", false, ex.Message);
                OptimizationRuntimeCircuitBreaker.Disable(
                    OptimizationKey,
                    $"Patch registration failed: {ex.GetType().Name} {ex.Message}");
                throw;
            }

            api?.Logger.Notification("[Tungsten] [ServerAssetsPacketCache] Patched ServerMain.SendServerAssets");
        }

        public static void Dispose()
        {
            lock (cacheLock)
            {
                active = false;
                cache.Clear();
            }
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> SendServerAssets_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            var sendPacket = boundDelegates?.SendPacketMethod
                ?? AccessTools.Method(typeof(ServerMain), "SendPacket", new[] { typeof(int), typeof(BoxedPacket) });
            var replacement = AccessTools.Method(
                typeof(ServerAssetsPacketCacheOptimizer),
                nameof(SendServerAssetsPacket),
                new[] { typeof(ServerMain), typeof(int), typeof(BoxedPacket) });

            if (sendPacket == null || replacement == null)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization), "SendServerAssets", false, "transpiler methods could not be resolved");
                OptimizationRuntimeCircuitBreaker.Disable(
                    OptimizationKey,
                    "Could not resolve SendServerAssets transpiler target");
                return codes;
            }

            int matchIndex = -1;
            int matches = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                if ((codes[i].opcode == OpCodes.Call || codes[i].opcode == OpCodes.Callvirt) &&
                    codes[i].operand is MethodInfo methodInfo &&
                    methodInfo == sendPacket)
                {
                    matchIndex = i;
                    matches++;
                }
            }

            if (matches != 1)
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableServerAssetsPacketCacheOptimization), "SendServerAssets", false, $"expected 1 SendPacket call, found {matches}");
                OptimizationRuntimeCircuitBreaker.Disable(
                    OptimizationKey,
                    $"Expected 1 SendPacket(int, BoxedPacket) call in SendServerAssets, found {matches}");
                return codes;
            }

            var original = codes[matchIndex];
            var callOptimized = new CodeInstruction(OpCodes.Call, replacement);
            callOptimized.labels.AddRange(original.labels);
            callOptimized.blocks.AddRange(original.blocks);
            codes[matchIndex] = callOptimized;
            transpilerMatched = true;
            return codes;
        }

        public static void SendServerAssetsPacket(ServerMain server, int clientId, BoxedPacket box)
        {
            if (server == null)
                return;

            var delegates = boundDelegates;
            if (delegates == null)
                return;

            if (!active || !circuitFlag.IsActive || box == null || server.Config == null)
            {
                delegates.SendPacket(server, clientId, box);
                return;
            }

            ConnectedClient client;
            TcpNetConnection tcpSocket;
            CacheEntry entry = null;
            byte[] uncachedPrepared = null;
            bool uncachedCompressed = false;
            int uncachedLengthSent = 0;
            bool sendUncached = false;

            try
            {
                // Respect any mod that Harmony-patches SendPacket before touching client lookup
                if (HasHarmonyPatches(delegates.SendPacketMethod))
                {
                    delegates.SendPacket(server, clientId, box);
                    return;
                }

                if (!server.Clients.TryGetValue(clientId, out client))
                    return;

                // Exact runtime type check so custom TcpNetConnection subclasses keep their overrides
                if (client?.Socket == null || client.Socket.GetType() != typeof(TcpNetConnection))
                {
                    delegates.SendPacket(server, clientId, box);
                    return;
                }

                tcpSocket = (TcpNetConnection)client.Socket;

                // Respect any mod that Harmony-patches TcpNetConnection packet preparation or send methods
                if (HasHarmonyPatches(delegates.TcpPreparePacketMethod) ||
                    HasHarmonyPatches(delegates.TcpHiPerformanceSendMethod) ||
                    HasHarmonyPatches(delegates.TcpSendPreparedPacketMethod) ||
                    HasHarmonyPatches(delegates.TcpSendPreparedBytesMethod))
                {
                    delegates.SendPacket(server, clientId, box);
                    return;
                }

                byte[] sourceBuffer = box.buffer;
                int sourceLength = box.Length;
                if (sourceBuffer == null || sourceLength <= 0 || sourceLength > sourceBuffer.Length)
                {
                    delegates.SendPacket(server, clientId, box);
                    return;
                }

                bool compressionAllowed = server.Config.CompressPackets;
                ICompression compressor = Compression.compressor;

                if (!cache.TryGetValue(box, out entry) ||
                    !entry.Matches(sourceBuffer, sourceLength, compressionAllowed, compressor))
                {
                    lock (cacheLock)
                    {
                        if (!active)
                        {
                            delegates.SendPacket(server, clientId, box);
                            return;
                        }

                        // Re-read mutable inputs inside cacheLock so cached metadata always matches prepared bytes
                        sourceBuffer = box.buffer;
                        sourceLength = box.Length;
                        if (sourceBuffer == null || sourceLength <= 0 || sourceLength > sourceBuffer.Length)
                        {
                            delegates.SendPacket(server, clientId, box);
                            return;
                        }

                        compressionAllowed = server.Config.CompressPackets;
                        compressor = Compression.compressor;

                        if (!cache.TryGetValue(box, out entry) ||
                            !entry.Matches(sourceBuffer, sourceLength, compressionAllowed, compressor))
                        {
                            byte[] prepared = tcpSocket.PreparePacketForSending(box, compressionAllowed, out bool compressed);
                            if (prepared == null || prepared.Length < TcpPacketHeaderSize)
                            {
                                uncachedPrepared = prepared;
                                uncachedCompressed = compressed;
                                uncachedLengthSent = box.LengthSent;
                                sendUncached = true;
                            }
                            else
                            {
                                int lengthSent = prepared.Length - TcpPacketHeaderSize;

                                // Pre-write the deterministic 4-byte TCP length+compression header before publishing
                                // so concurrent SendPreparedBytes calls write identical bytes into indices 0..3.
                                NetIncomingMessage.WriteInt(
                                    prepared,
                                    lengthSent | (int)((compressed ? 1u : 0u) << CompressionFlagBitShift));

                                entry = new CacheEntry(
                                    new WeakReference<byte[]>(sourceBuffer),
                                    sourceLength,
                                    compressionAllowed,
                                    compressor,
                                    prepared,
                                    lengthSent,
                                    compressed);
                                cache.AddOrUpdate(box, entry);
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                OptimizationRuntimeCircuitBreaker.Disable(
                    OptimizationKey,
                    $"Unexpected pre-send failure: {ex.GetType().Name} {ex.Message}");
                delegates.SendPacket(server, clientId, box);
                return;
            }

            // Always perform socket I/O and HandleSendingResult outside cacheLock (and never retry on send)
            if (sendUncached)
            {
                EnumSendResult uncachedResult = tcpSocket.SendPreparedPacket(uncachedPrepared, uncachedCompressed, ServerMain.Logger);
                delegates.HandleSendingResult(server, uncachedResult, uncachedLengthSent, client);
                return;
            }

            box.LengthSent = entry.LengthSent;
            EnumSendResult result = tcpSocket.SendPreparedPacket(entry.PreparedBytes, entry.Compressed, ServerMain.Logger);
            delegates.HandleSendingResult(server, result, entry.LengthSent, client);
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
    }
}
