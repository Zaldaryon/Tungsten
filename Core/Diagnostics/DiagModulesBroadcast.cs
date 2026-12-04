using System;
using System.Threading;
using Vintagestory.API.Server;

namespace Tungsten.Diagnostics
{
    public sealed class DiagBroadcastLinq : IDiagModule
    {
        public string ShortName => "broadcastlinq";
        public string DisplayName => "Broadcast LINQ Optimization";
        public static volatile bool enabled;
        public bool Enabled => enabled;

        static readonly object sync = new();
        static long broadcastsIntercepted;
        static long sendPacketCalls;
        static long legacyClosuresAvoided;
        static long startTick;
        static int generation;

        public void Enable()
        {
            lock (sync)
            {
                if (enabled) return;
                generation++;
                startTick = Environment.TickCount64;
                enabled = true;
            }
        }

        public void Disable()
        {
            lock (sync)
            {
                generation++;
                enabled = false;
            }
        }

        public void Reset()
        {
            lock (sync)
            {
                generation++;
                broadcastsIntercepted = 0;
                sendPacketCalls = 0;
                legacyClosuresAvoided = 0;
                startTick = Environment.TickCount64;
            }
        }

        public static void OnIntercept() { OnInterceptAndCapture(out _); }

        internal static bool OnInterceptAndCapture(out int capturedGeneration)
        {
            capturedGeneration = 0;
            if (!enabled) return false;
            lock (sync)
            {
                if (!enabled) return false;
                capturedGeneration = generation;
                broadcastsIntercepted++;
                return true;
            }
        }

        internal static bool RecordSendPacketCalls(int count, int capturedGeneration)
        {
            if (!enabled) return false;
            lock (sync)
            {
                if (!enabled || generation != capturedGeneration)
                    return false;

                sendPacketCalls += count;
                return true;
            }
        }

        public static void OnClosuresAvoided(int count)
        {
            if (!enabled) return;
            lock (sync)
            {
                if (enabled) legacyClosuresAvoided += count;
            }
        }

        public void Dump(ICoreServerAPI api, IServerPlayer caller)
        {
            long broadcasts;
            long sendCalls;
            long legacyClosures;
            double elapsed;
            lock (sync)
            {
                broadcasts = broadcastsIntercepted;
                sendCalls = sendPacketCalls;
                legacyClosures = legacyClosuresAvoided;
                elapsed = (Environment.TickCount64 - startTick) / 1000.0;
            }

            DiagLog.Header(api, caller, ShortName);
            DiagLog.Line(api, caller, $"broadcastsIntercepted={broadcasts} sendPacketCalls={sendCalls} legacyClosuresAvoided={legacyClosures}");
            DiagLog.Line(api, caller, $"rate={broadcasts / Math.Max(elapsed, 1):F1}/s over {elapsed:F0}s | sendPacketCalls={sendCalls / Math.Max(elapsed, 1):F1}/s");
            DiagLog.Footer(api, caller);
        }
    }

    public sealed class DiagBulkEntityAttributesPacket : IDiagModule
    {
        public string ShortName => "bulkentityattributespacket";
        public string DisplayName => "BulkEntityAttributes Packet Optimization";
        public static volatile bool enabled;
        public bool Enabled => enabled;

        static long packetsBuilt;
        static long wrappersReused;
        static long startTick;

        public void Enable() { startTick = Environment.TickCount64; enabled = true; }
        public void Disable() { enabled = false; }
        public void Reset() { Interlocked.Exchange(ref packetsBuilt, 0); Interlocked.Exchange(ref wrappersReused, 0); startTick = Environment.TickCount64; }

        public static void OnPacketBuilt() { if (enabled) Interlocked.Increment(ref packetsBuilt); }
        public static void OnWrapperReused() { if (enabled) Interlocked.Increment(ref wrappersReused); }

        public void Dump(ICoreServerAPI api, IServerPlayer caller)
        {
            var pkts = Interlocked.Read(ref packetsBuilt);
            var reused = Interlocked.Read(ref wrappersReused);
            var pct = pkts > 0 ? (double)reused / pkts * 100.0 : 0;
            var elapsed = (Environment.TickCount64 - startTick) / 1000.0;

            DiagLog.Header(api, caller, ShortName);
            DiagLog.Line(api, caller, $"packetsBuilt={pkts} wrappersReused={reused} reuseRate={pct:F1}%");
            DiagLog.Line(api, caller, $"rate={pkts / Math.Max(elapsed, 1):F1}/s over {elapsed:F0}s | GC saved ~{reused * 2 * 48 / 1024.0 / 1024.0:F3} MB");
            DiagLog.Footer(api, caller);
        }
    }

    public sealed class DiagClassRegistryFrozen : IDiagModule
    {
        public string ShortName => "classregistryfrozen";
        public string DisplayName => "ClassRegistry Frozen Optimization";
        public static volatile bool enabled;
        public bool Enabled => enabled;

        static long dictionariesCompacted;
        static long totalEntriesTrimmed;
        static long startTick;

        public void Enable() { startTick = Environment.TickCount64; enabled = true; }
        public void Disable() { enabled = false; }
        public void Reset() { Interlocked.Exchange(ref dictionariesCompacted, 0); Interlocked.Exchange(ref totalEntriesTrimmed, 0); startTick = Environment.TickCount64; }

        public static void OnDictionaryCompacted(int entries) { Interlocked.Increment(ref dictionariesCompacted); Interlocked.Add(ref totalEntriesTrimmed, entries); }

        public void Dump(ICoreServerAPI api, IServerPlayer caller)
        {
            var dicts = Interlocked.Read(ref dictionariesCompacted);
            var entries = Interlocked.Read(ref totalEntriesTrimmed);

            DiagLog.Header(api, caller, ShortName);
            DiagLog.Line(api, caller, $"dictionariesCompacted={dicts} totalEntries={entries} (one-shot at startup)");
            DiagLog.Line(api, caller, $"estimated memory saved ~{dicts * 2 / 1024.0:F1} KB (hash table slack reclaimed)");
            DiagLog.Footer(api, caller);
        }
    }
}
