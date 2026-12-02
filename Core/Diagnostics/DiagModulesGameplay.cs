using System;
using System.Threading;
using Vintagestory.API.Server;

namespace Tungsten.Diagnostics
{
    public sealed class DiagEntitySimulation : IDiagModule
    {
        public string ShortName => "entitysimulation";
        public string DisplayName => "Entity Simulation Optimization";
        public static volatile bool enabled;
        public bool Enabled => enabled;

        static long ticksTotal;
        static long allocationsAvoided;
        static long startTick;

        public void Enable() { startTick = Environment.TickCount64; enabled = true; }
        public void Disable() { enabled = false; }
        public void Reset() { Interlocked.Exchange(ref ticksTotal, 0); Interlocked.Exchange(ref allocationsAvoided, 0); startTick = Environment.TickCount64; }

        public static void OnTick() { if (enabled) Interlocked.Increment(ref ticksTotal); }
        public static void OnAllocationAvoided() { if (enabled) Interlocked.Increment(ref allocationsAvoided); }

        public void Dump(ICoreServerAPI api, IServerPlayer caller)
        {
            var ticks = Interlocked.Read(ref ticksTotal);
            var allocs = Interlocked.Read(ref allocationsAvoided);
            var elapsed = (Environment.TickCount64 - startTick) / 1000.0;

            DiagLog.Header(api, caller, ShortName);
            if (ticks == 0)
                DiagLog.Line(api, caller, "path covered by entitylistreuse (shared TickEntities patch)");
            else
                DiagLog.Line(api, caller, $"ticks={ticks} allocsAvoided={allocs}");
            DiagLog.Line(api, caller, $"rate={ticks / Math.Max(elapsed, 1):F1} ticks/s over {elapsed:F0}s");
            DiagLog.Footer(api, caller);
        }
    }
}
