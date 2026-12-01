using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace Tungsten
{
    /// <summary>
    /// On-demand and opt-in periodic watchdog that counts GameTickListeners per mod assembly
    /// on the server game thread. Periodic leak checks normalize growth by loaded entity count
    /// so normal exploration does not produce false warnings.
    /// </summary>
    public sealed class LeakWatchdog : IDisposable
    {
        private readonly ICoreServerAPI api;
        private readonly Dictionary<string, int> previousCounts = new();
        private readonly Dictionary<string, double> previousRatios = new();
        private readonly Dictionary<string, int> growthStreak = new();
        private readonly Dictionary<Type, FieldInfo> handlerFields = new();
        private readonly Dictionary<Assembly, string> assemblyToMod = new();
        private readonly object eventManagerTarget;
        private readonly FieldInfo[] listenerFields;
        private long tickListenerId;

        private const int CheckIntervalMs = 60_000;
        private const int GrowthThreshold = 3; // 3 consecutive normalized increases = leak warning
        private const int MinGrowthDelta = 32; // ignore tiny jitter
        private const double MinRatioIncrease = 0.05; // handlers/entity increase required

        public LeakWatchdog(ICoreServerAPI api, bool enablePeriodicChecks = false)
        {
            this.api = api;
            BuildAssemblyMap();
            eventManagerTarget = ResolveEventManagerTarget(api);
            listenerFields = eventManagerTarget != null
                ? GetListenerFields(eventManagerTarget.GetType())
                : Array.Empty<FieldInfo>();

            if (enablePeriodicChecks)
            {
                SetPeriodicChecksEnabled(true);
            }
        }

        public void SetPeriodicChecksEnabled(bool enabled)
        {
            if (enabled)
            {
                if (tickListenerId == 0)
                {
                    tickListenerId = api.Event.RegisterGameTickListener(OnWatchdogTick, CheckIntervalMs);
                }
            }
            else if (tickListenerId != 0)
            {
                api?.Event?.UnregisterGameTickListener(tickListenerId);
                tickListenerId = 0;
                previousCounts.Clear();
                previousRatios.Clear();
                growthStreak.Clear();
            }
        }

        private void BuildAssemblyMap()
        {
            foreach (var mod in api.ModLoader.Mods)
            {
                foreach (var system in mod.Systems)
                {
                    var asm = system.GetType().Assembly;
                    assemblyToMod.TryAdd(asm, mod.Info.ModID);
                }
            }
        }

        private static object ResolveEventManagerTarget(ICoreServerAPI api)
        {
            // ServerMain.EventManager holds GameTickListenersEntity and GameTickListenersBlock
            var world = api.World;
            if (world != null)
            {
                var worldType = world.GetType();
                var emField = worldType.GetField("EventManager", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var em = emField?.GetValue(world);
                if (em != null) return em;

                var emProp = worldType.GetProperty("EventManager", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                em = emProp?.GetValue(world);
                if (em != null) return em;
            }

            return api.Event;
        }

        private void OnWatchdogTick(float dt)
        {
            Check();
        }

        internal void Check()
        {
            try
            {
                var currentCounts = CountHandlersByMod();
                int loadedEntities = Math.Max(api.World?.LoadedEntities?.Count ?? 0, 1);

                foreach (var (modId, count) in currentCounts)
                {
                    double ratio = (double)count / loadedEntities;

                    if (previousCounts.TryGetValue(modId, out int prev) &&
                        previousRatios.TryGetValue(modId, out double prevRatio) &&
                        count - prev >= MinGrowthDelta &&
                        ratio > prevRatio + MinRatioIncrease)
                    {
                        growthStreak.TryGetValue(modId, out int streak);
                        growthStreak[modId] = streak + 1;

                        if (growthStreak[modId] == GrowthThreshold)
                        {
                            api.Logger.Warning(
                                $"[Tungsten] [LeakWatchdog] Mod '{modId}' handler count growing: {prev} -> {count} " +
                                $"({ratio.ToString("F2", CultureInfo.InvariantCulture)}/entity, {GrowthThreshold} consecutive increases). Possible event handler leak.");
                        }
                    }
                    else
                    {
                        growthStreak[modId] = 0;
                    }
                }

                previousCounts.Clear();
                previousRatios.Clear();
                foreach (var kv in currentCounts)
                {
                    previousCounts[kv.Key] = kv.Value;
                    previousRatios[kv.Key] = (double)kv.Value / loadedEntities;
                }
            }
            catch
            {
                // Watchdog must never crash the server
            }
        }

        private Dictionary<string, int> CountHandlersByMod()
        {
            var counts = new Dictionary<string, int>();
            if (eventManagerTarget == null || listenerFields.Length == 0)
                return counts;

            for (int i = 0; i < listenerFields.Length; i++)
            {
                var list = listenerFields[i].GetValue(eventManagerTarget);
                if (list == null) continue;

                CountDelegatesInList(list, counts);
            }

            return counts;
        }

        private static FieldInfo[] GetListenerFields(Type type)
        {
            var fields = new List<FieldInfo>();
            var current = type;
            while (current != null)
            {
                foreach (var f in current.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly))
                {
                    if (f.FieldType.IsGenericType &&
                        f.FieldType.GetGenericTypeDefinition() == typeof(List<>) &&
                        f.Name.Contains("Listener", StringComparison.OrdinalIgnoreCase))
                    {
                        fields.Add(f);
                    }
                }
                current = current.BaseType;
            }
            return fields.ToArray();
        }

        private void CountDelegatesInList(object list, Dictionary<string, int> counts)
        {
            if (list is not IList ilist) return;

            for (int i = 0; i < ilist.Count; i++)
            {
                var item = ilist[i];
                if (item == null) continue;

                var itemType = item.GetType();
                if (!handlerFields.TryGetValue(itemType, out var handlerField))
                {
                    handlerField = itemType.GetField("Handler", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    handlerFields[itemType] = handlerField;
                }

                if (handlerField == null) continue;

                var handler = handlerField.GetValue(item) as Delegate;
                if (handler == null) continue;

                string modId = ResolveModId(handler);
                counts.TryGetValue(modId, out int c);
                counts[modId] = c + 1;
            }
        }

        private string ResolveModId(Delegate handler)
        {
            var asm = handler.Method.DeclaringType?.Assembly;
            if (asm != null && assemblyToMod.TryGetValue(asm, out string modId))
                return modId;
            return "game";
        }

        /// <summary>
        /// Returns current handler counts by mod for the /tungsten health command.
        /// Must be called on the server game thread.
        /// </summary>
        public Dictionary<string, int> GetCurrentCounts()
        {
            return CountHandlersByMod();
        }

        public void Dispose()
        {
            if (tickListenerId != 0)
            {
                api?.Event?.UnregisterGameTickListener(tickListenerId);
                tickListenerId = 0;
            }

            previousCounts.Clear();
            previousRatios.Clear();
            growthStreak.Clear();
            handlerFields.Clear();
            assemblyToMod.Clear();
        }
    }
}
