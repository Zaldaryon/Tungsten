using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using Tungsten.Diagnostics;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace Tungsten.Optimizations;

/// <summary>
/// Eliminates LINQ Any()/All() closure and enumerator allocations in
/// ServerMain.BroadcastArbitraryPacket(byte[], params IServerPlayer[]) and
/// ServerMain.BroadcastArbitraryUdpPacket(Packet_UdpPacket, params IServerPlayer[]).
/// Iterates CachingConcurrentDictionary.Values directly as IList&lt;ConnectedClient&gt;
/// with zero boxing while preserving the vanilla SendPacket paths and Harmony patches.
/// </summary>
public static class BroadcastLinqOptimizer
{
    private const string CircuitKey = "BroadcastLinqOptimization";
    private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);

    // Open delegates via Delegate.CreateDelegate go through each target method entry point
    // (never JIT-inlined across Harmony detours), so patches applied to SendPacket before
    // or after Tungsten loads remain respected.
    private static Action<ServerMain, IServerPlayer, byte[]> sendPacketBytes;
    private static Action<ServerMain, ConnectedClient, Packet_UdpPacket> sendPacketUdp;

    public static void Initialize(ICoreServerAPI serverApi, Harmony harmony)
    {
        var byteBroadcastMethod = AccessTools.Method(
            typeof(ServerMain),
            "BroadcastArbitraryPacket",
            new[] { typeof(byte[]), typeof(IServerPlayer[]) });

        var udpBroadcastMethod = AccessTools.Method(
            typeof(ServerMain),
            "BroadcastArbitraryUdpPacket",
            new[] { typeof(Packet_UdpPacket), typeof(IServerPlayer[]) });

        var sendBytesMethod = AccessTools.Method(
            typeof(ServerMain),
            "SendPacket",
            new[] { typeof(IServerPlayer), typeof(byte[]) });

        var sendUdpMethod = AccessTools.Method(
            typeof(ServerMain),
            "SendPacket",
            new[] { typeof(ConnectedClient), typeof(Packet_UdpPacket) });

        var bytePrefix = AccessTools.Method(
            typeof(BroadcastLinqOptimizer),
            nameof(BroadcastBytesCore_Prefix),
            new[] { typeof(ServerMain), typeof(byte[]), typeof(IServerPlayer[]) });
        var udpPrefix = AccessTools.Method(
            typeof(BroadcastLinqOptimizer),
            nameof(BroadcastUdpCore_Prefix),
            new[] { typeof(ServerMain), typeof(Packet_UdpPacket), typeof(IServerPlayer[]) });

        if (byteBroadcastMethod == null || udpBroadcastMethod == null ||
            sendBytesMethod == null || sendUdpMethod == null ||
            bytePrefix == null || udpPrefix == null)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBroadcastLinqOptimization), "BroadcastArbitraryPacket", false, "target method, send helper, or prefix not found");
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBroadcastLinqOptimization), "BroadcastArbitraryUdpPacket", false, "target method, send helper, or prefix not found");
            Disable("target methods or prefixes not found");
            return;
        }

        try
        {
            sendPacketBytes = (Action<ServerMain, IServerPlayer, byte[]>)
                Delegate.CreateDelegate(typeof(Action<ServerMain, IServerPlayer, byte[]>), sendBytesMethod);
            sendPacketUdp = (Action<ServerMain, ConnectedClient, Packet_UdpPacket>)
                Delegate.CreateDelegate(typeof(Action<ServerMain, ConnectedClient, Packet_UdpPacket>), sendUdpMethod);
        }
        catch (Exception ex)
        {
            Disable($"SendPacket delegate binding failed: {ex.Message}");
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBroadcastLinqOptimization), "BroadcastArbitraryPacket", false, ex.Message);
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBroadcastLinqOptimization), "BroadcastArbitraryUdpPacket", false, ex.Message);
            return;
        }

        bool bytePatched = false;
        try
        {
            harmony.Patch(byteBroadcastMethod, prefix: new HarmonyMethod(bytePrefix));
            bytePatched = true;
            harmony.Patch(udpBroadcastMethod, prefix: new HarmonyMethod(udpPrefix));
        }
        catch (Exception ex)
        {
            if (bytePatched)
                harmony.Unpatch(byteBroadcastMethod, bytePrefix);
            Disable($"patch failed: {ex.Message}");
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBroadcastLinqOptimization), "BroadcastArbitraryPacket", false, ex.Message);
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBroadcastLinqOptimization), "BroadcastArbitraryUdpPacket", false, ex.Message);
            return;
        }

        OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBroadcastLinqOptimization), "BroadcastArbitraryPacket", true);
        OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBroadcastLinqOptimization), "BroadcastArbitraryUdpPacket", true);
    }

    private static bool BroadcastBytesCore_Prefix(ServerMain __instance, byte[] data, IServerPlayer[] skipPlayers)
    {
        Action<ServerMain, IServerPlayer, byte[]> sendBytes = sendPacketBytes;
        if (!circuitFlag.IsActive || __instance?.Clients == null || sendBytes == null)
            return true;

        IList<ConnectedClient> clients;
        int count;
        int diagnosticGeneration = 0;
        bool trackDiagnostics = false;
        try
        {
            ICollection<ConnectedClient> values = __instance.Clients.Values;
            if (values is not IList<ConnectedClient> list)
                return true;

            clients = list;
            count = list.Count;
            trackDiagnostics = DiagBroadcastLinq.OnInterceptAndCapture(out diagnosticGeneration);
        }
        catch (Exception ex)
        {
            Disable($"runtime exception before BroadcastBytes dispatch: {ex.GetType().Name}: {ex.Message}");
            return true;
        }

        int sendPacketCalls = 0;
        try
        {
            for (int i = 0; i < count; i++)
            {
                ConnectedClient client = clients[i];
                if (client.State != EnumClientState.Offline && client.State != EnumClientState.Queued && !ShouldSkip(client, skipPlayers))
                {
                    if (trackDiagnostics)
                        sendPacketCalls++;
                    sendBytes(__instance, client.Player, data);
                }
            }
        }
        finally
        {
            if (trackDiagnostics)
                DiagBroadcastLinq.RecordSendPacketCalls(sendPacketCalls, diagnosticGeneration);
        }
        return false;
    }

    private static bool BroadcastUdpCore_Prefix(ServerMain __instance, Packet_UdpPacket data, IServerPlayer[] skipPlayers)
    {
        Action<ServerMain, ConnectedClient, Packet_UdpPacket> sendUdp = sendPacketUdp;
        if (data == null || !circuitFlag.IsActive || __instance?.Clients == null || sendUdp == null)
            return true;

        IList<ConnectedClient> clients;
        int count;
        int diagnosticGeneration = 0;
        bool trackDiagnostics = false;
        try
        {
            ICollection<ConnectedClient> values = __instance.Clients.Values;
            if (values is not IList<ConnectedClient> list)
                return true;

            clients = list;
            count = list.Count;
            trackDiagnostics = DiagBroadcastLinq.OnInterceptAndCapture(out diagnosticGeneration);
        }
        catch (Exception ex)
        {
            Disable($"runtime exception before BroadcastUdp dispatch: {ex.GetType().Name}: {ex.Message}");
            return true;
        }

        int sendPacketCalls = 0;
        try
        {
            for (int i = 0; i < count; i++)
            {
                ConnectedClient client = clients[i];
                if (client.State != EnumClientState.Offline && client.State != EnumClientState.Queued && !ShouldSkip(client, skipPlayers))
                {
                    if (trackDiagnostics)
                        sendPacketCalls++;
                    sendUdp(__instance, client, data);
                }
            }
        }
        finally
        {
            if (trackDiagnostics)
                DiagBroadcastLinq.RecordSendPacketCalls(sendPacketCalls, diagnosticGeneration);
        }
        return false;
    }

    public static bool BroadcastBytes_Prefix(object __instance, byte[] data, IServerPlayer[] skipPlayers)
        => __instance is ServerMain server
            ? BroadcastBytesCore_Prefix(server, data, skipPlayers)
            : true;

    public static bool BroadcastPacket_Prefix(object __instance, object packet, IServerPlayer[] skipPlayers)
        => true;

    public static bool BroadcastUdp_Prefix(object __instance, object data, IServerPlayer[] skipPlayers)
        => __instance is ServerMain server && data is Packet_UdpPacket packet
            ? BroadcastUdpCore_Prefix(server, packet, skipPlayers)
            : true;

    private static bool ShouldSkip(ConnectedClient client, IServerPlayer[] skipPlayers)
    {
        if (skipPlayers == null || skipPlayers.Length == 0)
            return false;

        for (int i = 0; i < skipPlayers.Length; i++)
        {
            var player = skipPlayers[i];
            if (player?.ClientId == client.Id)
                return true;
        }
        return false;
    }

    private static void Disable(string reason)
    {
        OptimizationRuntimeCircuitBreaker.Disable(CircuitKey, reason);
    }

    public static void Dispose()
    {
        sendPacketBytes = null;
        sendPacketUdp = null;
    }
}
