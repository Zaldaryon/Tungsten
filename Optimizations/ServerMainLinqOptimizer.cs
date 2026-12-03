using HarmonyLib;
using System;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace Tungsten.Optimizations;

/// <summary>
/// Builds AllOnlinePlayers from the typed Clients.Values snapshot without LINQ iterator allocations.
/// AllPlayers already uses PlayersByUid.Values.ToArray() in vanilla and is left unpatched.
/// </summary>
public static class ServerMainLinqOptimizer
{
    private const string CircuitKey = "ServerMainLinqOptimization";
    private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);

    public static void Initialize(ICoreServerAPI serverApi, Harmony harmony)
    {
        var getter = AccessTools.PropertyGetter(typeof(ServerMain), "AllOnlinePlayers");
        if (getter != null)
        {
            harmony.Patch(getter,
                prefix: new HarmonyMethod(typeof(ServerMainLinqOptimizer), nameof(AllOnlinePlayers_Prefix)));
        }
    }

    public static bool AllOnlinePlayers_Prefix(object __instance, ref IPlayer[] __result)
    {
        if (__instance is not ServerMain server)
            return true;

        if (!circuitFlag.IsActive)
            return true;

        try
        {
            Diagnostics.DiagServerMainLinq.OnIntercept();

            var clients = server.Clients.Values;
            int clientCount = clients.Count;
            if (clientCount == 0)
            {
                __result = Array.Empty<ServerPlayer>();
                return false;
            }

            var players = new ServerPlayer[clientCount];
            int playerCount = 0;

            foreach (ConnectedClient client in clients)
            {
                ServerPlayer player = client.Player;
                if (player == null)
                    continue;

                players[playerCount++] = player;
            }

            if (playerCount == 0)
                __result = Array.Empty<ServerPlayer>();
            else if (playerCount != players.Length)
            {
                Array.Resize(ref players, playerCount);
                __result = players;
            }
            else
                __result = players;

            return false;
        }
        catch (Exception ex)
        {
            OptimizationRuntimeCircuitBreaker.Disable(CircuitKey, ex.GetType().Name + ": " + ex.Message);
            return true;
        }
    }

    public static void Dispose()
    {
    }

    public static bool AllPlayers_Prefix(object __instance, ref IPlayer[] __result) => true;
}
