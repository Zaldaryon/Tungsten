using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using Tungsten.Diagnostics;
using Vintagestory.API.Server;
using Vintagestory.Server;

namespace Tungsten.Optimizations;

/// <summary>
/// Optimizes bulk entity attribute sending at the single vanilla call site
/// (PhysicsManager.SendAttributesViaTCP) while leaving the public
/// ServerPackets.GetBulkEntityAttributesPacket factory completely unpatched.
/// Reuses per-thread Packet_Server, Packet_BulkEntityAttributes, and typed update
/// arrays synchronously across ServerMain.SendPacket, clearing all element
/// references in finally so nothing is pinned between calls.
/// </summary>
public static class BulkEntityAttributesPacketOptimizer
{
    private const string CircuitKey = "BulkEntityAttributesPacketOptimization";
    private const int InitialBufferCapacity = 16;
    private const int MaxRetainedBufferCapacity = 256;
    private const int MaxPowerOfTwoCapacity = 1 << 29;

    private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(CircuitKey);
    private static ICoreServerAPI api;
    private static volatile bool disabled;
    private static int disableLogGate;
    private static bool transpilerMatched;
    private static int transpilerMatchCount;

    private static MethodInfo targetGetBulkMethod;
    private static MethodInfo targetSendPacketMethod;
    private static MethodInfo sendBulkHelperMethod;

    // Open delegates via Delegate.CreateDelegate go through the target method entry point
    // (never JIT-inlined across Harmony detours), so patches applied to SendPacket or
    // GetBulkEntityAttributesPacket before or after Tungsten loads remain respected.
    private static Func<List<Packet_EntityAttributes>, List<Packet_EntityAttributeUpdate>, Packet_Server> invokeVanillaGetBulk;
    private static Action<ServerMain, int, Packet_Server> invokeSendPacket;

    private static ThreadLocal<ThreadState> threadLocalState;

    private sealed class ThreadState
    {
        public readonly Packet_Server ServerPacket;
        public readonly Packet_BulkEntityAttributes BulkPacket;
        public Packet_EntityAttributes[] FullBuffer = Array.Empty<Packet_EntityAttributes>();
        public Packet_EntityAttributeUpdate[] PartialBuffer = Array.Empty<Packet_EntityAttributeUpdate>();
        public bool InUse;

        public ThreadState()
        {
            BulkPacket = new Packet_BulkEntityAttributes();
            ServerPacket = new Packet_Server
            {
                Id = Packet_ServerIdEnum.EntityBulkAttributes,
                BulkEntityAttributes = BulkPacket
            };
        }
    }

    public static void Initialize(ICoreServerAPI serverApi, Harmony harmony)
    {
        api = serverApi;
        disabled = false;
        disableLogGate = 0;
        transpilerMatched = false;
        transpilerMatchCount = 0;

        DisposeThreadLocal();

        targetGetBulkMethod = AccessTools.Method(
            typeof(ServerPackets),
            nameof(ServerPackets.GetBulkEntityAttributesPacket),
            new[] { typeof(List<Packet_EntityAttributes>), typeof(List<Packet_EntityAttributeUpdate>) });

        targetSendPacketMethod = AccessTools.Method(
            typeof(ServerMain),
            nameof(ServerMain.SendPacket),
            new[] { typeof(int), typeof(Packet_Server) });

        var sendAttrsMethod = AccessTools.Method(
            typeof(PhysicsManager),
            nameof(PhysicsManager.SendAttributesViaTCP),
            new[] { typeof(List<ConnectedClient>) });

        sendBulkHelperMethod = typeof(BulkEntityAttributesPacketOptimizer).GetMethod(
            nameof(SendBulkEntityAttributes), BindingFlags.Static | BindingFlags.Public);

        if (targetGetBulkMethod == null || targetSendPacketMethod == null ||
            sendAttrsMethod == null || sendBulkHelperMethod == null)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBulkEntityAttributesPacketOptimization), "SendAttributesViaTCP", false, "required target method not found");
            Disable("target methods not found");
            return;
        }

        invokeVanillaGetBulk = (Func<List<Packet_EntityAttributes>, List<Packet_EntityAttributeUpdate>, Packet_Server>)
            Delegate.CreateDelegate(
                typeof(Func<List<Packet_EntityAttributes>, List<Packet_EntityAttributeUpdate>, Packet_Server>),
                targetGetBulkMethod);

        invokeSendPacket = (Action<ServerMain, int, Packet_Server>)
            Delegate.CreateDelegate(
                typeof(Action<ServerMain, int, Packet_Server>),
                targetSendPacketMethod);

        var transpilerMethod = typeof(BulkEntityAttributesPacketOptimizer).GetMethod(
            nameof(SendAttributesViaTCP_Transpiler), BindingFlags.Static | BindingFlags.Public);

        try
        {
            harmony.Patch(sendAttrsMethod, transpiler: new HarmonyMethod(transpilerMethod));
        }
        catch (Exception ex)
        {
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBulkEntityAttributesPacketOptimization), "SendAttributesViaTCP", false, ex.Message);
            Disable($"patch failed: {ex.Message}");
            return;
        }

        if (!transpilerMatched)
        {
            harmony.Unpatch(sendAttrsMethod, transpilerMethod);
            OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBulkEntityAttributesPacketOptimization), "SendAttributesViaTCP", false, $"expected 1 bulk-send sequence, found {transpilerMatchCount}");
            Disable($"SendAttributesViaTCP: expected 1 bulk-send sequence, found {transpilerMatchCount}");
            return;
        }

        ThreadLocal<ThreadState> created = null;
        ThreadLocalRegistry.Register(ref created, static () => new ThreadState());
        Volatile.Write(ref threadLocalState, created);
        OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBulkEntityAttributesPacketOptimization), "SendAttributesViaTCP", true);
    }

    public static IEnumerable<CodeInstruction> SendAttributesViaTCP_Transpiler(IEnumerable<CodeInstruction> instructions)
    {
        var codes = new List<CodeInstruction>(instructions);
        int matches = 0;
        int matchIndex = -1;

        for (int i = 0; i + 1 < codes.Count; i++)
        {
            if ((codes[i].opcode == OpCodes.Call || codes[i].opcode == OpCodes.Callvirt) &&
                Equals(codes[i].operand, targetGetBulkMethod) &&
                (codes[i + 1].opcode == OpCodes.Callvirt || codes[i + 1].opcode == OpCodes.Call) &&
                Equals(codes[i + 1].operand, targetSendPacketMethod))
            {
                matches++;
                matchIndex = i;
            }
        }

        transpilerMatchCount = matches;
        if (matches != 1)
            return codes;

        var callHelper = new CodeInstruction(OpCodes.Call, sendBulkHelperMethod);
        callHelper.labels.AddRange(codes[matchIndex].labels);
        callHelper.blocks.AddRange(codes[matchIndex].blocks);
        codes[matchIndex] = callHelper;

        var nop = new CodeInstruction(OpCodes.Nop);
        nop.labels.AddRange(codes[matchIndex + 1].labels);
        nop.blocks.AddRange(codes[matchIndex + 1].blocks);
        codes[matchIndex + 1] = nop;

        transpilerMatched = true;
        return codes;
    }

    public static void SendBulkEntityAttributes(
        ServerMain server,
        int clientId,
        List<Packet_EntityAttributes> fullPackets,
        List<Packet_EntityAttributeUpdate> partialPackets)
    {
        if (disabled || !circuitFlag.IsActive || ThreadLocalHelper.IsDisposing || fullPackets == null || partialPackets == null)
        {
            FallbackSend(server, clientId, fullPackets, partialPackets);
            return;
        }

        ThreadState state = null;
        int fullCount = 0;
        int partialCount = 0;
        bool acquired = false;
        try
        {
            TungstenProfiler.Mark("tungsten-bulkattributes");
            DiagBulkEntityAttributesPacket.OnPacketBuilt();

            var threadLocal = Volatile.Read(ref threadLocalState);
            if (threadLocal != null)
            {
                state = threadLocal.Value;
                if (state != null && !state.InUse)
                {
                    state.InUse = true;
                    acquired = true;
                    fullCount = fullPackets.Count;
                    partialCount = partialPackets.Count;

                    Packet_EntityAttributes[] fullArr;
                    if (fullCount > 0)
                    {
                        if (state.FullBuffer.Length < fullCount)
                            state.FullBuffer = new Packet_EntityAttributes[NextCapacity(fullCount)];
                        fullPackets.CopyTo(state.FullBuffer);
                        fullArr = state.FullBuffer;
                    }
                    else
                    {
                        fullArr = Array.Empty<Packet_EntityAttributes>();
                    }

                    Packet_EntityAttributeUpdate[] partialArr;
                    if (partialCount > 0)
                    {
                        if (state.PartialBuffer.Length < partialCount)
                            state.PartialBuffer = new Packet_EntityAttributeUpdate[NextCapacity(partialCount)];
                        partialPackets.CopyTo(state.PartialBuffer);
                        partialArr = state.PartialBuffer;
                    }
                    else
                    {
                        partialArr = Array.Empty<Packet_EntityAttributeUpdate>();
                    }

                    state.BulkPacket.SetFullUpdates(fullArr, fullCount, fullArr.Length);
                    state.BulkPacket.SetPartialUpdates(partialArr, partialCount, partialArr.Length);
                    DiagBulkEntityAttributesPacket.OnWrapperReused();
                }
            }
        }
        catch (ObjectDisposedException)
        {
            if (acquired)
            {
                ReleaseState(state, fullCount, partialCount);
                acquired = false;
            }
        }
        catch (Exception)
        {
            if (acquired)
            {
                ReleaseState(state, fullCount, partialCount);
                acquired = false;
            }
            Disable("runtime exception");
        }

        // Keep both fast-path SendPacket and FallbackSend outside the optimizer catch so any
        // network/caller exception propagates once without double-sending or tripping the circuit breaker.
        if (!acquired)
        {
            FallbackSend(server, clientId, fullPackets, partialPackets);
            return;
        }

        try
        {
            invokeSendPacket(server, clientId, state.ServerPacket);
        }
        finally
        {
            ReleaseState(state, fullCount, partialCount);
        }
    }

    private static void ReleaseState(ThreadState state, int fullCount, int partialCount)
    {
        try
        {
            state.BulkPacket.SetFullUpdates(null, 0, 0);
            state.BulkPacket.SetPartialUpdates(null, 0, 0);

            if (state.FullBuffer.Length > MaxRetainedBufferCapacity)
                state.FullBuffer = Array.Empty<Packet_EntityAttributes>();
            else if (fullCount > 0 && state.FullBuffer.Length >= fullCount)
                Array.Clear(state.FullBuffer, 0, fullCount);

            if (state.PartialBuffer.Length > MaxRetainedBufferCapacity)
                state.PartialBuffer = Array.Empty<Packet_EntityAttributeUpdate>();
            else if (partialCount > 0 && state.PartialBuffer.Length >= partialCount)
                Array.Clear(state.PartialBuffer, 0, partialCount);
        }
        finally
        {
            state.InUse = false;
        }
    }

    private static void FallbackSend(
        ServerMain server,
        int clientId,
        List<Packet_EntityAttributes> fullPackets,
        List<Packet_EntityAttributeUpdate> partialPackets)
    {
        Packet_Server serverPacket = invokeVanillaGetBulk(fullPackets, partialPackets);
        invokeSendPacket(server, clientId, serverPacket);
    }

    private static int NextCapacity(int needed)
    {
        if (needed > MaxPowerOfTwoCapacity)
            return needed;

        int capacity = InitialBufferCapacity;
        while (capacity < needed)
            capacity <<= 1;
        return capacity;
    }

    private static void DisposeThreadLocal()
    {
        var previous = Interlocked.Exchange(ref threadLocalState, null);
        if (previous != null)
        {
            ThreadLocalRegistry.Unregister(previous);
            previous.Dispose();
        }
    }

    private static void Disable(string reason)
    {
        disabled = true;
        OptimizationRuntimeCircuitBreaker.Disable(CircuitKey, reason, emitLog: false);
        if (Interlocked.CompareExchange(ref disableLogGate, 1, 0) == 0)
            (api ?? TungstenMod.Instance?.Api)?.Logger?.Warning(
                $"[Tungsten] [BulkEntityAttributesPacketOptimization] Disabled: {reason}");
    }

    public static void Dispose()
    {
        disabled = true;
        disableLogGate = 0;
        transpilerMatched = false;
        DisposeThreadLocal();
        api = null;
    }
}
