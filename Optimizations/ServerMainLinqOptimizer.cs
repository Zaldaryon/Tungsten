using HarmonyLib;
using System;
using System.Collections.Generic;
using Vintagestory.API.Common;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace Tungsten.Optimizations;

/// <summary>
/// Eliminates LINQ iterator allocations in ServerMain.AllOnlinePlayers by iterating
/// CachingConcurrentDictionary.Values directly as IList&lt;ConnectedClient&gt; without
/// IDictionary boxing or LINQ iterators. The common case with a player for every client
/// returns one ServerPlayer[] allocation.
/// ServerMain.AllPlayers is intentionally left unpatched because vanilla
/// PlayersByUid.Values.ToArray() already copies in a single array allocation.
/// </summary>
public static class ServerMainLinqOptimizer
{
    private const string CircuitKey = "ServerMainLinqOptimization";
    private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);

    public static void Initialize(ICoreServerAPI serverApi, Harmony harmony)
    {
        var getter = AccessTools.PropertyGetter(typeof(ServerMain), nameof(ServerMain.AllOnlinePlayers));
        var prefix = AccessTools.Method(
            typeof(ServerMainLinqOptimizer),
            nameof(AllOnlinePlayersCore_Prefix),
            new[] { typeof(ServerMain), typeof(IPlayer[]).MakeByRefType() });

        if (getter == null || prefix == null)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableServerMainLinqOptimization), "AllOnlinePlayers", false, "target getter or prefix not found");
            Disable("target getter or prefix not found");
            return;
        }

        try
        {
            harmony.Patch(getter, prefix: new HarmonyMethod(prefix));
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableServerMainLinqOptimization), "AllOnlinePlayers", true);
        }
        catch (Exception ex)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableServerMainLinqOptimization), "AllOnlinePlayers", false, ex.Message);
            Disable($"patch failed: {ex.Message}");
        }
    }

    private static bool AllOnlinePlayersCore_Prefix(ServerMain __instance, ref IPlayer[] __result)
    {
        if (!circuitFlag.IsActive || __instance?.Clients == null)
            return true;

        try
        {
            ICollection<ConnectedClient> values = __instance.Clients.Values;
            if (values is not IList<ConnectedClient> list)
                return true;

            Diagnostics.DiagServerMainLinq.OnIntercept();

            int count = list.Count;
            if (count == 0)
            {
                __result = Array.Empty<ServerPlayer>();
                return false;
            }

            var result = new ServerPlayer[count];
            int validCount = 0;
            for (int i = 0; i < count; i++)
            {
                ConnectedClient client = list[i];
                var player = client.Player;
                if (player != null)
                    result[validCount++] = player;
            }

            if (validCount == count)
            {
                __result = result;
                return false;
            }

            if (validCount == 0)
            {
                __result = Array.Empty<ServerPlayer>();
                return false;
            }

            var trimmed = new ServerPlayer[validCount];
            Array.Copy(result, trimmed, validCount);
            __result = trimmed;
            return false;
        }
        catch (Exception ex)
        {
            Disable(ex.GetType().Name + ": " + ex.Message);
            return true;
        }
    }

    public static bool AllOnlinePlayers_Prefix(object __instance, ref IPlayer[] __result)
        => __instance is ServerMain server
            ? AllOnlinePlayersCore_Prefix(server, ref __result)
            : true;

    public static bool AllPlayers_Prefix(object __instance, ref IPlayer[] __result) => true;

    private static void Disable(string reason)
    {
        OptimizationRuntimeCircuitBreaker.Disable(CircuitKey, reason);
    }

    public static void Dispose()
    {
    }
}
