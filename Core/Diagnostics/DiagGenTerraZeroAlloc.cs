using System;
using System.Runtime.CompilerServices;
using System.Threading;
using Vintagestory.API.Server;

namespace Tungsten.Diagnostics
{
    /// <summary>
    /// Passive diagnostic counters for GenTerraZeroAllocOptimizer.
    /// Tracks pooled array reuses and reallocations without re-running terrain generation.
    /// </summary>
    public sealed class DiagGenTerraZeroAlloc : IDiagModule
    {
        public string ShortName => "genterrazeroalloc";
        public string DisplayName => "GenTerra Zero-Alloc";
        private static volatile bool enabled;
        public bool Enabled => enabled;

        private static long arraysReused;
        private static long arraysAllocated;
        private static long startTick;

        public void Enable()
        {
            Reset();
            enabled = true;
        }

        public void Disable()
        {
            enabled = false;
        }

        public void Reset()
        {
            Interlocked.Exchange(ref arraysReused, 0);
            Interlocked.Exchange(ref arraysAllocated, 0);
            Interlocked.Exchange(ref startTick, Environment.TickCount64);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void OnReuse()
        {
            if (enabled) Interlocked.Increment(ref arraysReused);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void OnAllocate()
        {
            if (enabled) Interlocked.Increment(ref arraysAllocated);
        }

        public void Dump(ICoreServerAPI api, IServerPlayer caller)
        {
            long reused = Interlocked.Read(ref arraysReused);
            long allocated = Interlocked.Read(ref arraysAllocated);
            long total = reused + allocated;
            double reuseRate = total > 0 ? (double)reused / total * 100.0 : 0.0;
            long started = Interlocked.Read(ref startTick);
            double elapsed = started > 0 ? (Environment.TickCount64 - started) / 1000.0 : 0.0;

            DiagLog.Header(api, caller, ShortName);
            DiagLog.Line(api, caller, $"reused={reused} allocated={allocated} total={total} reuseRate={reuseRate:F1}%");
            DiagLog.Line(api, caller, $"rate={reused / Math.Max(elapsed, 1):F1}/s over {elapsed:F0}s");
            DiagLog.Footer(api, caller);
        }
    }
}
