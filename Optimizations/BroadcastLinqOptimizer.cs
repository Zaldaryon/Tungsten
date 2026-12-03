using HarmonyLib;
using System;
using System.Linq.Expressions;
using System.Reflection;
using Tungsten.Diagnostics;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace Tungsten.Optimizations;

/// <summary>
/// Replaces non-generic dictionary enumeration and per-client LINQ skip checks in server broadcasts.
/// Packet_Server broadcasts stay on the vanilla serialization and send path.
/// </summary>
public static class BroadcastLinqOptimizer
{
    private const string CircuitKey = "BroadcastLinqOptimization";
    private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);
    private static Action<ServerMain, IServerPlayer, byte[]> callSendPacketPlayer;

    public static void Initialize(ICoreServerAPI serverApi, Harmony harmony)
    {
        callSendPacketPlayer = null;

        var bytesMethod = AccessTools.Method(typeof(ServerMain), "BroadcastArbitraryPacket",
            new[] { typeof(byte[]), typeof(IServerPlayer[]) });
        var sendBytesMethod = AccessTools.Method(typeof(ServerMain), "SendPacket",
            new[] { typeof(IServerPlayer), typeof(byte[]) });

        if (bytesMethod != null && sendBytesMethod != null)
        {
            try
            {
                callSendPacketPlayer = CompileSendPacketPlayer(sendBytesMethod);
                harmony.Patch(bytesMethod,
                    prefix: new HarmonyMethod(typeof(BroadcastLinqOptimizer), nameof(BroadcastBytes_Prefix)));
            }
            catch (Exception ex)
            {
                serverApi.Logger.Warning($"[Tungsten] [BroadcastLinqOptimization] Could not prepare byte broadcast: {ex.GetType().Name}: {ex.Message}");
            }
        }
        else
        {
            serverApi.Logger.Debug("[Tungsten] [BroadcastLinqOptimization] Byte broadcast methods were not found");
        }

        var udpMethod = AccessTools.Method(typeof(ServerMain), "BroadcastArbitraryUdpPacket",
            new[] { typeof(Packet_UdpPacket), typeof(IServerPlayer[]) });
        if (udpMethod != null)
        {
            harmony.Patch(udpMethod,
                prefix: new HarmonyMethod(typeof(BroadcastLinqOptimizer), nameof(BroadcastUdp_Prefix)));
        }
        else
        {
            serverApi.Logger.Debug("[Tungsten] [BroadcastLinqOptimization] UDP broadcast method was not found");
        }
    }

    public static bool BroadcastBytes_Prefix(object __instance, byte[] data, IServerPlayer[] skipPlayers)
    {
        if (__instance is not ServerMain server)
            return true;

        Action<ServerMain, IServerPlayer, byte[]> sendPacketPlayer = callSendPacketPlayer;
        if (!circuitFlag.IsActive || sendPacketPlayer == null)
            return true;

        DiagBroadcastLinq.OnIntercept();
        bool trackClosures = DiagBroadcastLinq.enabled && skipPlayers != null;
        int closuresAvoided = 0;

        foreach (ConnectedClient client in server.Clients.Values)
        {
            if (client.State == EnumClientState.Offline || client.State == EnumClientState.Queued)
                continue;

            if (trackClosures)
                closuresAvoided++;

            if (ShouldSkip(client, skipPlayers))
                continue;

            sendPacketPlayer(server, client.Player, data);
        }

        if (trackClosures)
            DiagBroadcastLinq.OnClosuresAvoided(closuresAvoided);
        return false;
    }

    public static bool BroadcastPacket_Prefix(object __instance, object packet, IServerPlayer[] skipPlayers) => true;

    public static bool BroadcastUdp_Prefix(object __instance, object data, IServerPlayer[] skipPlayers)
    {
        if (__instance is not ServerMain server || data is not Packet_UdpPacket packet)
            return true;

        if (!circuitFlag.IsActive)
            return true;

        DiagBroadcastLinq.OnIntercept();
        bool trackClosures = DiagBroadcastLinq.enabled && skipPlayers != null;
        int closuresAvoided = 0;

        foreach (ConnectedClient client in server.Clients.Values)
        {
            if (client.State == EnumClientState.Offline || client.State == EnumClientState.Queued)
                continue;

            if (trackClosures)
                closuresAvoided++;

            if (ShouldSkip(client, skipPlayers))
                continue;

            server.SendPacket(client, packet);
        }

        if (trackClosures)
            DiagBroadcastLinq.OnClosuresAvoided(closuresAvoided);
        return false;
    }

    private static bool ShouldSkip(ConnectedClient client, IServerPlayer[] skipPlayers)
    {
        if (skipPlayers == null)
            return false;

        for (int i = 0; i < skipPlayers.Length; i++)
        {
            if (skipPlayers[i]?.ClientId == client.Id)
                return true;
        }

        return false;
    }

    private static Action<ServerMain, IServerPlayer, byte[]> CompileSendPacketPlayer(MethodInfo method)
    {
        var server = Expression.Parameter(typeof(ServerMain), "server");
        var player = Expression.Parameter(typeof(IServerPlayer), "player");
        var data = Expression.Parameter(typeof(byte[]), "data");
        var call = Expression.Call(server, method, player, data);
        return Expression.Lambda<Action<ServerMain, IServerPlayer, byte[]>>(call, server, player, data).Compile();
    }

    public static void Dispose()
    {
        callSendPacketPlayer = null;
    }
}
