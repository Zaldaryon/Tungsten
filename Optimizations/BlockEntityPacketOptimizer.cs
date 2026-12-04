using HarmonyLib;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Emit;
using System.Text;
using System.Threading;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.Common;
using Vintagestory.Server;

namespace Tungsten
{
    /// <summary>
    /// Reduces per-block-entity heap allocations when building Packet_BlockEntity payloads on the
    /// main server gameplay thread (chunk sends via ServerPackets.getBlockEntityData and dirty
    /// block-entity updates via ServerSystemBlockSimulation.BlockEntityToPacket).
    ///
    /// For verified vanilla BlockEntity instances (with vanilla behaviors, vanilla inventories,
    /// and no foreign Harmony patches on the involved serialization methods):
    /// - Reuses a main-thread flat-array TreeAttribute subclass (and pooled child trees) backed by
    ///   an EntriesDictionaryAdapter wired to base.attributes so both ITreeAttribute and TreeAttribute
    ///   members remain consistent while hot writes avoid DTable/IAttribute heap allocations.
    /// - Inside the synchronous main-thread packet write scope, InventoryBase.SlotsToTreeAttributes
    ///   writes slot ItemStacks directly into a pooled child tree without deep-cloning every
    ///   ItemStack and its attribute tree, using cached slot index strings and O(S) unique appends.
    /// - Reuses a BinaryWriter (Encoding.UTF8) in ServerSystemBlockSimulation.BlockEntityToPacket
    ///   when the FastMemoryStream instance is unchanged.
    /// - Serializes plain TreeAttribute instances directly from DTable arrays (with acquire read
    ///   and bounds clamping) to avoid yield-return enumerator allocations.
    ///
    /// Mod block entities, mod behaviors, mod inventories, foreign Harmony patches, off-thread
    /// calls, and reentrant calls keep the unmodified vanilla path. Pooled references are always
    /// cleared in finally before returning.
    /// </summary>
    public static class BlockEntityPacketOptimizer
    {
        private const string OptimizationKey = "BlockEntityPacketOptimization";
        private const string TungstenHarmonyId = "com.tungsten.optimizations";
        private const int InitialEntryCapacity = 16;
        private const int MaxRetainedEntries = 256;
        private const int MaxRetainedChildTrees = 16;

        private static readonly HashSet<string> vanillaAssemblies = new HashSet<string>(StringComparer.Ordinal)
        {
            "VintagestoryAPI",
            "VintagestoryLib",
            "VSEssentials",
            "VSSurvivalMod",
            "VSCreativeMod"
        };

        private static readonly string[] cachedSlotKeys = CreateSlotKeys(256);

        private static readonly CircuitBreakerFlag circuitFlag = OptimizationRuntimeCircuitBreaker.GetFlag(OptimizationKey);
        private static readonly ConcurrentDictionary<Type, bool> vanillaTypeCache = new();
        private static readonly ConcurrentDictionary<Type, MethodInfo[]> toTreeChainCache = new();

        private static volatile PacketTreePool mainThreadPool;
        private static volatile bool active;

        private static AccessTools.FieldRef<TreeAttribute, IDictionary<string, IAttribute>> treeAttributesField;
        private static AccessTools.FieldRef<ConcurrentSmallDictionary<string, IAttribute>, DTable<string, IAttribute>> dictContentsField;

        private static MethodInfo itemStackToBytesMethod;
        private static MethodInfo treeToBytesMethod;
        private static MethodInfo[] bypassedAttributeToBytesMethods;
        private static MethodInfo slotsToTreeMethod;
        private static MethodInfo inWorldContainerToTreeMethod;

        private static volatile bool getBlockEntityDataMatched;
        private static volatile bool blockEntityToPacketMatched;
        private static volatile bool inWorldContainerMatched;
        private static volatile bool slotsHasForeignPatch;
        private static volatile bool inWorldContainerHasForeignPatch;

        [ThreadStatic]
        private static PacketTreePool activeScopePool;

        [ThreadStatic]
        private static bool activeScopeItemStackDirect;

        [ThreadStatic]
        private static Type activeScopeVerifiedInventoryType;

        private static string[] CreateSlotKeys(int count)
        {
            var keys = new string[count];
            for (int i = 0; i < count; i++)
                keys[i] = i.ToString();
            return keys;
        }

        private static string GetSlotKey(int index)
        {
            return (uint)index < (uint)cachedSlotKeys.Length ? cachedSlotKeys[index] : index.ToString();
        }

        private enum EntryKind : byte
        {
            None = 0,
            Int = 1,
            Long = 2,
            Double = 3,
            Float = 4,
            String = 5,
            Itemstack = 7,
            ByteArray = 8,
            Bool = 9,
            StringArray = 10,
            Attribute = 255
        }

        private struct Entry
        {
            public string Key;
            public EntryKind Kind;
            public long PrimitiveBits;
            public object ObjectRef;
        }

        private sealed class PacketTreePool
        {
            public readonly ReusableWriteTreeAttribute RootTree;
            private readonly List<ReusableWriteTreeAttribute> childTrees = new List<ReusableWriteTreeAttribute>(4);
            private int rentedChildren;

            private FastMemoryStream lastStream;
            private BinaryWriter cachedWriter;

            public PacketTreePool()
            {
                RootTree = new ReusableWriteTreeAttribute(this);
            }

            public ReusableWriteTreeAttribute RentChildTree()
            {
                if (rentedChildren < childTrees.Count)
                {
                    return childTrees[rentedChildren++];
                }

                var created = new ReusableWriteTreeAttribute(this);
                if (childTrees.Count < MaxRetainedChildTrees)
                {
                    childTrees.Add(created);
                    rentedChildren = childTrees.Count;
                }

                return created;
            }

            public BinaryWriter GetWriter(FastMemoryStream stream)
            {
                if (ReferenceEquals(lastStream, stream) && cachedWriter != null)
                    return cachedWriter;

                lastStream = stream;
                cachedWriter = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
                return cachedWriter;
            }

            public void InvalidateWriter()
            {
                lastStream = null;
                cachedWriter = null;
            }

            public void Reset()
            {
                RootTree.Reset();
                for (int i = 0; i < rentedChildren; i++)
                {
                    childTrees[i].Reset();
                }
                rentedChildren = 0;
            }

            public void Clear()
            {
                Reset();
                childTrees.Clear();
                InvalidateWriter();
            }
        }

        /// <summary>
        /// Cold-path IDictionary adapter wired into TreeAttribute.attributes once at construction so
        /// every non-virtual TreeAttribute member (indexer, SetItemstack, Count, Values, Keys, Set,
        /// Clear, Clone, MergeTree, Equals, SortedCopy, GetLong, etc.) stays 100% consistent with
        /// ReusableWriteTreeAttribute's flat Entry[] array at zero hot-path allocation cost.
        /// </summary>
        private sealed class EntriesDictionaryAdapter : IDictionary<string, IAttribute>
        {
            private readonly ReusableWriteTreeAttribute owner;

            public EntriesDictionaryAdapter(ReusableWriteTreeAttribute owner)
            {
                this.owner = owner;
            }

            public IAttribute this[string key]
            {
                get
                {
                    if (TryGetValue(key, out IAttribute value))
                        return value;
                    throw new KeyNotFoundException("The key " + key + " was not found");
                }
                set => owner.SetAttribute(key, value);
            }

            public ICollection<string> Keys => owner.GetKeysArray();
            public ICollection<IAttribute> Values => owner.GetValuesArray();
            public int Count => owner.EntryCount;
            public bool IsReadOnly => false;

            public void Add(string key, IAttribute value) => owner.SetAttribute(key, value);
            public void Add(KeyValuePair<string, IAttribute> item) => owner.SetAttribute(item.Key, item.Value);
            public void Clear() => owner.Reset();
            public bool ContainsKey(string key) => owner.FindIndex(key) >= 0;

            public bool Contains(KeyValuePair<string, IAttribute> item)
            {
                return TryGetValue(item.Key, out IAttribute value) && Equals(value, item.Value);
            }

            public bool Remove(string key) => owner.RemoveByKey(key);

            public bool Remove(KeyValuePair<string, IAttribute> item)
            {
                return Contains(item) && owner.RemoveByKey(item.Key);
            }

            public bool TryGetValue(string key, out IAttribute value) => owner.TryGetMaterialized(key, out value);

            public void CopyTo(KeyValuePair<string, IAttribute>[] array, int arrayIndex)
            {
                int entryCount = owner.EntryCount;
                for (int i = 0; i < entryCount; i++)
                {
                    array[arrayIndex + i] = owner.GetKeyValuePairAt(i);
                }
            }

            public IEnumerator<KeyValuePair<string, IAttribute>> GetEnumerator()
            {
                int entryCount = owner.EntryCount;
                for (int i = 0; i < entryCount; i++)
                {
                    yield return owner.GetKeyValuePairAt(i);
                }
            }

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class ReusableWriteTreeAttribute : TreeAttribute, ITreeAttribute
        {
            private readonly PacketTreePool pool;
            private Entry[] entries = new Entry[InitialEntryCapacity];
            private int count;

            public ReusableWriteTreeAttribute(PacketTreePool pool)
            {
                this.pool = pool;
                treeAttributesField(this) = new EntriesDictionaryAdapter(this);
            }

            public int EntryCount => count;

            public void Reset()
            {
                if (entries.Length > MaxRetainedEntries)
                {
                    entries = new Entry[InitialEntryCapacity];
                    count = 0;
                    return;
                }

                if (count > 0)
                {
                    Array.Clear(entries, 0, count);
                    count = 0;
                }
            }

            public void EnsureCapacity(int minCapacity)
            {
                if (entries.Length >= minCapacity)
                    return;

                int newCapacity = entries.Length;
                while (newCapacity < minCapacity)
                    newCapacity *= 2;
                Array.Resize(ref entries, newCapacity);
            }

            public int FindIndex(string key)
            {
                Entry[] array = entries;
                int entryCount = count;
                for (int i = 0; i < entryCount; i++)
                {
                    if (string.Equals(array[i].Key, key, StringComparison.Ordinal))
                        return i;
                }
                return -1;
            }

            private ref Entry GetOrAddSlot(string key)
            {
                int index = FindIndex(key);
                if (index >= 0)
                    return ref entries[index];

                if (count == entries.Length)
                    Array.Resize(ref entries, entries.Length * 2);

                ref Entry slot = ref entries[count++];
                slot.Key = key;
                return ref slot;
            }

            public void AddUniqueItemstackDirect(string key, ItemStack itemstack)
            {
                if (count == entries.Length)
                    Array.Resize(ref entries, entries.Length * 2);

                ref Entry slot = ref entries[count++];
                slot.Key = key;
                slot.Kind = EntryKind.Itemstack;
                slot.PrimitiveBits = 0;
                slot.ObjectRef = itemstack;
            }

            public void SetItemstackDirect(string key, ItemStack itemstack)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.Itemstack;
                slot.PrimitiveBits = 0;
                slot.ObjectRef = itemstack;
            }

            public override void SetBool(string key, bool value)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.Bool;
                slot.PrimitiveBits = value ? 1L : 0L;
                slot.ObjectRef = null;
            }

            public override void SetInt(string key, int value)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.Int;
                slot.PrimitiveBits = value;
                slot.ObjectRef = null;
            }

            public override void SetLong(string key, long value)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.Long;
                slot.PrimitiveBits = value;
                slot.ObjectRef = null;
            }

            public override void SetDouble(string key, double value)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.Double;
                slot.PrimitiveBits = BitConverter.DoubleToInt64Bits(value);
                slot.ObjectRef = null;
            }

            public override void SetFloat(string key, float value)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.Float;
                slot.PrimitiveBits = BitConverter.SingleToInt32Bits(value);
                slot.ObjectRef = null;
            }

            public override void SetString(string key, string value)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.String;
                slot.PrimitiveBits = 0;
                slot.ObjectRef = value;
            }

            public override void SetStringArray(string key, string[] values)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.StringArray;
                slot.PrimitiveBits = 0;
                slot.ObjectRef = values;
            }

            public override void SetBytes(string key, byte[] value)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.ByteArray;
                slot.PrimitiveBits = 0;
                slot.ObjectRef = value;
            }

            public override void SetAttribute(string key, IAttribute value)
            {
                ref Entry slot = ref GetOrAddSlot(key);
                slot.Kind = EntryKind.Attribute;
                slot.PrimitiveBits = 0;
                slot.ObjectRef = value;
            }

            void ITreeAttribute.SetItemstack(string key, ItemStack itemstack) => SetItemstackDirect(key, itemstack);

            IAttribute ITreeAttribute.this[string key]
            {
                get => TryGetMaterialized(key, out IAttribute value) ? value : null;
                set => SetAttribute(key, value);
            }

            public bool RemoveByKey(string key)
            {
                int index = FindIndex(key);
                if (index < 0)
                    return false;

                int remaining = count - index - 1;
                if (remaining > 0)
                    Array.Copy(entries, index + 1, entries, index, remaining);

                entries[--count] = default;
                return true;
            }

            public override void RemoveAttribute(string key) => RemoveByKey(key);

            public override ITreeAttribute GetTreeAttribute(string key)
            {
                int index = FindIndex(key);
                if (index >= 0 && entries[index].Kind == EntryKind.Attribute)
                    return entries[index].ObjectRef as ITreeAttribute;
                return null;
            }

            public override ITreeAttribute GetOrAddTreeAttribute(string key)
            {
                int index = FindIndex(key);
                if (index < 0)
                {
                    var child = pool.RentChildTree();
                    SetAttribute(key, child);
                    return child;
                }

                if (entries[index].Kind == EntryKind.Attribute)
                {
                    object existingObj = entries[index].ObjectRef;
                    if (existingObj == null)
                    {
                        var child = pool.RentChildTree();
                        entries[index].ObjectRef = child;
                        return child;
                    }

                    if (existingObj is ITreeAttribute existingTree)
                        return existingTree;
                }

                IAttribute existingAttr = MaterializeAttribute(ref entries[index]);
                throw new InvalidOperationException($"The attribute with key '{key}' is a {existingAttr.GetType().Name}, not TreeAttribute.");
            }

            public bool TryGetMaterialized(string key, out IAttribute value)
            {
                int index = FindIndex(key);
                if (index >= 0)
                {
                    value = MaterializeAttribute(ref entries[index]);
                    return true;
                }
                value = null;
                return false;
            }

            public string[] GetKeysArray()
            {
                var result = new string[count];
                for (int i = 0; i < count; i++)
                    result[i] = entries[i].Key;
                return result;
            }

            public IAttribute[] GetValuesArray()
            {
                var result = new IAttribute[count];
                for (int i = 0; i < count; i++)
                    result[i] = MaterializeAttribute(ref entries[i]);
                return result;
            }

            public KeyValuePair<string, IAttribute> GetKeyValuePairAt(int index)
            {
                return new KeyValuePair<string, IAttribute>(entries[index].Key, MaterializeAttribute(ref entries[index]));
            }

            private static IAttribute MaterializeAttribute(ref Entry entry)
            {
                return entry.Kind switch
                {
                    EntryKind.Int => new IntAttribute((int)entry.PrimitiveBits),
                    EntryKind.Long => new LongAttribute(entry.PrimitiveBits),
                    EntryKind.Double => new DoubleAttribute(BitConverter.Int64BitsToDouble(entry.PrimitiveBits)),
                    EntryKind.Float => new FloatAttribute(BitConverter.Int32BitsToSingle((int)entry.PrimitiveBits)),
                    EntryKind.String => new StringAttribute((string)entry.ObjectRef),
                    EntryKind.Itemstack => new ItemstackAttribute((ItemStack)entry.ObjectRef),
                    EntryKind.ByteArray => new ByteArrayAttribute((byte[])entry.ObjectRef),
                    EntryKind.Bool => new BoolAttribute(entry.PrimitiveBits != 0),
                    EntryKind.StringArray => new StringArrayAttribute((string[])entry.ObjectRef),
                    EntryKind.Attribute => (IAttribute)entry.ObjectRef,
                    _ => null
                };
            }

            public override void ToBytes(BinaryWriter stream)
            {
                Entry[] array = entries;
                int entryCount = count;
                for (int i = 0; i < entryCount; i++)
                {
                    ref Entry entry = ref array[i];
                    switch (entry.Kind)
                    {
                        case EntryKind.Int:
                            stream.Write((byte)entry.Kind);
                            stream.Write(entry.Key);
                            stream.Write((int)entry.PrimitiveBits);
                            break;
                        case EntryKind.Long:
                            stream.Write((byte)entry.Kind);
                            stream.Write(entry.Key);
                            stream.Write(entry.PrimitiveBits);
                            break;
                        case EntryKind.Double:
                            stream.Write((byte)entry.Kind);
                            stream.Write(entry.Key);
                            stream.Write(BitConverter.Int64BitsToDouble(entry.PrimitiveBits));
                            break;
                        case EntryKind.Float:
                            stream.Write((byte)entry.Kind);
                            stream.Write(entry.Key);
                            stream.Write(BitConverter.Int32BitsToSingle((int)entry.PrimitiveBits));
                            break;
                        case EntryKind.String:
                            stream.Write((byte)entry.Kind);
                            stream.Write(entry.Key);
                            stream.Write((string)entry.ObjectRef ?? "");
                            break;
                        case EntryKind.Itemstack:
                            stream.Write((byte)entry.Kind);
                            stream.Write(entry.Key);
                            WriteItemStackDirect(stream, (ItemStack)entry.ObjectRef);
                            break;
                        case EntryKind.ByteArray:
                            byte[] bytes = (byte[])entry.ObjectRef;
                            stream.Write((byte)entry.Kind);
                            stream.Write(entry.Key);
                            stream.Write((ushort)bytes.Length);
                            stream.Write(bytes);
                            break;
                        case EntryKind.Bool:
                            stream.Write((byte)entry.Kind);
                            stream.Write(entry.Key);
                            stream.Write(entry.PrimitiveBits != 0);
                            break;
                        case EntryKind.StringArray:
                            string[] strings = (string[])entry.ObjectRef;
                            stream.Write((byte)entry.Kind);
                            stream.Write(entry.Key);
                            stream.Write(strings.Length);
                            for (int j = 0; j < strings.Length; j++)
                                stream.Write(strings[j]);
                            break;
                        case EntryKind.Attribute:
                            IAttribute attribute = (IAttribute)entry.ObjectRef;
                            stream.Write((byte)attribute.GetAttributeId());
                            stream.Write(entry.Key);
                            WriteAttributeValueDirect(stream, attribute);
                            break;
                    }
                }

                TerminateWrite(stream);
            }
        }

        private static void WriteItemStackDirect(BinaryWriter stream, ItemStack stack)
        {
            if (stack == null)
            {
                stream.Write(true);
                return;
            }

            stream.Write(false);
            if (activeScopeItemStackDirect &&
                stack.Attributes is TreeAttribute attributes &&
                attributes.GetType() == typeof(TreeAttribute) &&
                treeAttributesField != null &&
                dictContentsField != null)
            {
                stream.Write((int)stack.Class);
                stream.Write(stack.Id);
                stream.Write(stack.StackSize);
                WritePlainTreeAttributeDirect(stream, attributes);
                return;
            }

            stack.ToBytes(stream);
        }

        private static void WriteAttributeValueDirect(BinaryWriter stream, IAttribute attribute)
        {
            if (attribute is ReusableWriteTreeAttribute reusableTree)
            {
                reusableTree.ToBytes(stream);
                return;
            }

            if (attribute is StringAttribute stringAttribute)
            {
                // Avoid StringAttribute.ToBytes's in-place null -> "" mutation on live uncloned ItemStack attributes
                stream.Write(stringAttribute.value ?? "");
                return;
            }

            if (attribute is ItemstackAttribute itemstackAttribute)
            {
                WriteItemStackDirect(stream, itemstackAttribute.value);
                return;
            }

            if (attribute is TreeAttribute plainTree &&
                plainTree.GetType() == typeof(TreeAttribute) &&
                treeAttributesField != null &&
                dictContentsField != null)
            {
                WritePlainTreeAttributeDirect(stream, plainTree);
                return;
            }

            attribute.ToBytes(stream);
        }

        private static void WritePlainTreeAttributeDirect(BinaryWriter stream, TreeAttribute tree)
        {
            IDictionary<string, IAttribute> dict = treeAttributesField(tree);
            if (dict is ConcurrentSmallDictionary<string, IAttribute> smallDict)
            {
                DTable<string, IAttribute> table = Volatile.Read(ref dictContentsField(smallDict));
                if (table != null)
                {
                    string[] keys = table.keys;
                    IAttribute[] values = table.values;
                    int entryCount = table.count;
                    int limit = Math.Min(keys.Length, values.Length);
                    if ((uint)entryCount > (uint)limit)
                        entryCount = limit;

                    for (int i = 0; i < entryCount; i++)
                    {
                        IAttribute value = values[i];
                        stream.Write((byte)value.GetAttributeId());
                        stream.Write(keys[i]);
                        WriteAttributeValueDirect(stream, value);
                    }
                }

                TreeAttribute.TerminateWrite(stream);
                return;
            }

            tree.ToBytes(stream);
        }

        public static void ApplyPatches(Harmony harmony, Vintagestory.API.Server.ICoreServerAPI api)
        {
            if (!circuitFlag.IsActive)
                return;

            var getBlockEntityData = AccessTools.Method(
                typeof(ServerPackets),
                "getBlockEntityData",
                new[] { typeof(BlockEntity), typeof(FastMemoryStream), typeof(BinaryWriter) });

            var blockSimType = AccessTools.TypeByName("Vintagestory.Server.ServerSystemBlockSimulation");
            var blockEntityToPacket = blockSimType == null
                ? null
                : AccessTools.Method(blockSimType, "BlockEntityToPacket", new[] { typeof(BlockEntity), typeof(FastMemoryStream) });

            var slotsToTreeAttributes = AccessTools.Method(
                typeof(InventoryBase),
                nameof(InventoryBase.SlotsToTreeAttributes),
                new[] { typeof(ItemSlot[]), typeof(ITreeAttribute) });

            var inWorldContainerType = AccessTools.TypeByName("Vintagestory.GameContent.InWorldContainer");
            var inWorldContainerToTree = inWorldContainerType == null
                ? null
                : AccessTools.Method(inWorldContainerType, "ToTreeAttributes", new[] { typeof(ITreeAttribute) });

            itemStackToBytesMethod = AccessTools.Method(typeof(ItemStack), nameof(ItemStack.ToBytes), new[] { typeof(BinaryWriter) });
            treeToBytesMethod = AccessTools.Method(typeof(TreeAttribute), nameof(TreeAttribute.ToBytes), new[] { typeof(BinaryWriter) });
            bypassedAttributeToBytesMethods = new[]
            {
                AccessTools.Method(typeof(BoolAttribute), nameof(BoolAttribute.ToBytes), new[] { typeof(BinaryWriter) }),
                AccessTools.Method(typeof(IntAttribute), nameof(IntAttribute.ToBytes), new[] { typeof(BinaryWriter) }),
                AccessTools.Method(typeof(LongAttribute), nameof(LongAttribute.ToBytes), new[] { typeof(BinaryWriter) }),
                AccessTools.Method(typeof(FloatAttribute), nameof(FloatAttribute.ToBytes), new[] { typeof(BinaryWriter) }),
                AccessTools.Method(typeof(DoubleAttribute), nameof(DoubleAttribute.ToBytes), new[] { typeof(BinaryWriter) }),
                AccessTools.Method(typeof(StringAttribute), nameof(StringAttribute.ToBytes), new[] { typeof(BinaryWriter) }),
                AccessTools.Method(typeof(ByteArrayAttribute), nameof(ByteArrayAttribute.ToBytes), new[] { typeof(BinaryWriter) }),
                AccessTools.Method(typeof(StringArrayAttribute), nameof(StringArrayAttribute.ToBytes), new[] { typeof(BinaryWriter) }),
                AccessTools.Method(typeof(ItemstackAttribute), nameof(ItemstackAttribute.ToBytes), new[] { typeof(BinaryWriter) })
            };
            slotsToTreeMethod = slotsToTreeAttributes;
            inWorldContainerToTreeMethod = inWorldContainerToTree;

            if (getBlockEntityData == null || blockEntityToPacket == null || slotsToTreeAttributes == null ||
                itemStackToBytesMethod == null || treeToBytesMethod == null ||
                Array.Exists(bypassedAttributeToBytesMethods, m => m == null))
            {
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "getBlockEntityData", false, "required serializer or inventory method not found");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "BlockEntityToPacket", false, "required serializer or inventory method not found");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "SlotsToTreeAttributes", false, "required serializer or inventory method not found");
                OptimizationRuntimeCircuitBreaker.Disable(
                    OptimizationKey,
                    "Required ServerPackets/ServerSystemBlockSimulation/InventoryBase/TreeAttribute methods not found");
                return;
            }

            try
            {
                treeAttributesField = AccessTools.FieldRefAccess<TreeAttribute, IDictionary<string, IAttribute>>("attributes");
                dictContentsField = AccessTools.FieldRefAccess<ConcurrentSmallDictionary<string, IAttribute>, DTable<string, IAttribute>>("contents");
            }
            catch (Exception ex)
            {
                treeAttributesField = null;
                dictContentsField = null;
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "getBlockEntityData", false, "attribute field binding failed");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "BlockEntityToPacket", false, "attribute field binding failed");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "SlotsToTreeAttributes", false, "attribute field binding failed");
                OptimizationRuntimeCircuitBreaker.Disable(
                    OptimizationKey,
                    $"Could not bind TreeAttribute/ConcurrentSmallDictionary fields: {ex.GetType().Name} {ex.Message}");
                return;
            }

            var appliedPatches = new List<(MethodBase Method, HarmonyPatchType PatchType)>(4);

            getBlockEntityDataMatched = false;
            blockEntityToPacketMatched = false;
            inWorldContainerMatched = false;
            slotsHasForeignPatch = false;
            inWorldContainerHasForeignPatch = false;

            try
            {
                harmony.Patch(
                    getBlockEntityData,
                    transpiler: new HarmonyMethod(typeof(BlockEntityPacketOptimizer), nameof(GetBlockEntityData_Transpiler)));
                appliedPatches.Add((getBlockEntityData, HarmonyPatchType.Transpiler));

                if (!getBlockEntityDataMatched)
                {
                    RollbackPatches(harmony, appliedPatches);
                    active = false;
                    OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "getBlockEntityData", false, "required serializer IL pattern did not match");
                    return;
                }
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "getBlockEntityData", true);

                harmony.Patch(
                    blockEntityToPacket,
                    transpiler: new HarmonyMethod(typeof(BlockEntityPacketOptimizer), nameof(BlockEntityToPacket_Transpiler)));
                if (blockEntityToPacketMatched)
                {
                    appliedPatches.Add((blockEntityToPacket, HarmonyPatchType.Transpiler));
                    OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "BlockEntityToPacket", true);
                }
                else
                {
                    harmony.Unpatch(blockEntityToPacket, HarmonyPatchType.Transpiler, harmony.Id);
                    OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "BlockEntityToPacket", false, "serializer IL pattern did not match");
                    api?.Logger.Warning("[Tungsten] [BlockEntityPacket] Unexpected IL pattern in ServerSystemBlockSimulation.BlockEntityToPacket; leaving vanilla dirty BE path");
                }

                harmony.Patch(
                    slotsToTreeAttributes,
                    prefix: new HarmonyMethod(typeof(BlockEntityPacketOptimizer), nameof(SlotsToTreeAttributes_Prefix)),
                    transpiler: new HarmonyMethod(typeof(BlockEntityPacketOptimizer), nameof(SlotsToTreeAttributes_PatchObserver_Transpiler)));
                appliedPatches.Add((slotsToTreeAttributes, HarmonyPatchType.Prefix));
                appliedPatches.Add((slotsToTreeAttributes, HarmonyPatchType.Transpiler));
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "SlotsToTreeAttributes", true);
                slotsHasForeignPatch = HasForeignHarmonyPatches(slotsToTreeMethod);

                if (inWorldContainerToTree != null)
                {
                    harmony.Patch(
                        inWorldContainerToTree,
                        transpiler: new HarmonyMethod(typeof(BlockEntityPacketOptimizer), nameof(InWorldContainer_ToTreeAttributes_Transpiler)));
                    if (inWorldContainerMatched)
                    {
                        appliedPatches.Add((inWorldContainerToTree, HarmonyPatchType.Transpiler));
                        OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "InWorldContainer.ToTreeAttributes", true);
                        inWorldContainerHasForeignPatch = HasForeignHarmonyPatches(inWorldContainerToTreeMethod);
                    }
                    else
                    {
                        harmony.Unpatch(inWorldContainerToTree, HarmonyPatchType.Transpiler, harmony.Id);
                        OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "InWorldContainer.ToTreeAttributes", false, "container subtree IL pattern did not match");
                        api?.Logger.Warning("[Tungsten] [BlockEntityPacket] Unexpected IL pattern in InWorldContainer.ToTreeAttributes; leaving vanilla container subtree path");
                    }
                }

                mainThreadPool = new PacketTreePool();
                active = true;
            }
            catch (Exception ex)
            {
                active = false;
                mainThreadPool = null;
                RollbackPatches(harmony, appliedPatches);
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "getBlockEntityData", false, "patch registration failed and was rolled back");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "BlockEntityToPacket", false, "patch registration failed and was rolled back");
                OptimizationStartupStatus.RecordTarget(nameof(TungstenConfig.EnableBlockEntityPacketOptimization), "SlotsToTreeAttributes", false, "patch registration failed and was rolled back");
                OptimizationRuntimeCircuitBreaker.Disable(
                    OptimizationKey,
                    $"Patch registration failed: {ex.GetType().Name} {ex.Message}");
                throw;
            }

            api?.Logger.Notification(
                $"[Tungsten] [BlockEntityPacket] Patched getBlockEntityData, BlockEntityToPacket={blockEntityToPacketMatched}, SlotsToTreeAttributes, InWorldContainer={inWorldContainerMatched}");
        }

        private static void RollbackPatches(Harmony harmony, List<(MethodBase Method, HarmonyPatchType PatchType)> appliedPatches)
        {
            for (int i = appliedPatches.Count - 1; i >= 0; i--)
            {
                try
                {
                    harmony.Unpatch(appliedPatches[i].Method, appliedPatches[i].PatchType, harmony.Id);
                }
                catch
                {
                }
            }
        }

        public static void Dispose()
        {
            active = false;
            activeScopePool = null;
            activeScopeItemStackDirect = false;
            slotsHasForeignPatch = false;
            inWorldContainerHasForeignPatch = false;
            vanillaTypeCache.Clear();
            toTreeChainCache.Clear();
            var pool = Interlocked.Exchange(ref mainThreadPool, null);
            if (pool != null && Environment.CurrentManagedThreadId == RuntimeEnv.ServerMainThreadId)
            {
                pool.Clear();
            }
        }

        private static bool HasForeignHarmonyPatches(MethodBase method)
        {
            if (method == null)
                return false;

            var patchInfo = Harmony.GetPatchInfo(method);
            if (patchInfo == null)
                return false;

            return ContainsForeignOwner(patchInfo.Prefixes) ||
                   ContainsForeignOwner(patchInfo.Postfixes) ||
                   ContainsForeignOwner(patchInfo.Transpilers) ||
                   ContainsForeignOwner(patchInfo.Finalizers);
        }

        private static bool ContainsForeignOwner(System.Collections.ObjectModel.ReadOnlyCollection<Patch> patches)
        {
            if (patches == null)
                return false;

            int patchCount = patches.Count;
            for (int i = 0; i < patchCount; i++)
            {
                if (!string.Equals(patches[i].owner, TungstenHarmonyId, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        private static bool IsVanillaType(Type type)
        {
            if (type == null)
                return false;

            if (vanillaTypeCache.TryGetValue(type, out bool cached))
                return cached;

            string asmName = type.Assembly.GetName().Name;
            bool isVanilla = asmName != null && vanillaAssemblies.Contains(asmName);
            vanillaTypeCache[type] = isVanilla;
            return isVanilla;
        }

        private static MethodInfo[] GetToTreeAttributesChain(Type type)
        {
            if (toTreeChainCache.TryGetValue(type, out MethodInfo[] cached))
                return cached;

            var chain = new List<MethodInfo>(4);
            for (Type current = type; current != null && current != typeof(object); current = current.BaseType)
            {
                var method = current.GetMethod(
                    "ToTreeAttributes",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null,
                    new[] { typeof(ITreeAttribute) },
                    null);
                if (method != null)
                    chain.Add(method);
            }

            MethodInfo[] result = chain.ToArray();
            toTreeChainCache[type] = result;
            return result;
        }

        private static bool HasForeignToTreePatch(Type type)
        {
            MethodInfo[] chain = GetToTreeAttributesChain(type);
            for (int i = 0; i < chain.Length; i++)
            {
                if (HasForeignHarmonyPatches(chain[i]))
                    return true;
            }
            return false;
        }

        private static bool HasForeignBypassedSerializerPatch()
        {
            if (HasForeignHarmonyPatches(treeToBytesMethod))
                return true;

            MethodInfo[] methods = bypassedAttributeToBytesMethods;
            if (methods != null)
            {
                for (int i = 0; i < methods.Length; i++)
                {
                    if (HasForeignHarmonyPatches(methods[i]))
                        return true;
                }
            }

            return false;
        }

        private static bool IsVerifiedVanillaBlockEntity(BlockEntity blockEntity, out Type verifiedInventoryType)
        {
            verifiedInventoryType = null;
            if (blockEntity == null)
                return false;

            if (Environment.CurrentManagedThreadId != RuntimeEnv.ServerMainThreadId)
                return false;

            if (HasForeignBypassedSerializerPatch())
                return false;

            Type entityType = blockEntity.GetType();
            if (!IsVanillaType(entityType) || HasForeignToTreePatch(entityType))
                return false;

            if (blockEntity is IBlockEntityContainer container && container.Inventory != null)
            {
                Type inventoryType = container.Inventory.GetType();
                if (!IsVanillaType(inventoryType) || HasForeignToTreePatch(inventoryType))
                    return false;
                verifiedInventoryType = inventoryType;
            }

            var behaviors = blockEntity.Behaviors;
            if (behaviors != null)
            {
                int behaviorCount = behaviors.Count;
                for (int i = 0; i < behaviorCount; i++)
                {
                    var behavior = behaviors[i];
                    if (behavior == null)
                        continue;

                    Type behaviorType = behavior.GetType();
                    if (!IsVanillaType(behaviorType) || HasForeignToTreePatch(behaviorType))
                        return false;

                    if (behavior is IBlockEntityContainer behaviorContainer && behaviorContainer.Inventory != null)
                    {
                        Type behaviorInventoryType = behaviorContainer.Inventory.GetType();
                        if (!IsVanillaType(behaviorInventoryType) || HasForeignToTreePatch(behaviorInventoryType))
                            return false;
                        verifiedInventoryType ??= behaviorInventoryType;
                    }
                }
            }

            return true;
        }

        public static void SerializeBlockEntity(BlockEntity blockEntity, BinaryWriter writer)
        {
            PacketTreePool pool = mainThreadPool;
            if (!active || !circuitFlag.IsActive || pool == null || activeScopePool != null || !IsVerifiedVanillaBlockEntity(blockEntity, out Type verifiedInventoryType))
            {
                var vanillaTree = new TreeAttribute();
                blockEntity.ToTreeAttributes(vanillaTree);
                vanillaTree.ToBytes(writer);
                return;
            }

            SerializeWithPooledTree(blockEntity, writer, pool, verifiedInventoryType);
        }

        public static void SerializeBlockEntityToStream(BlockEntity blockEntity, FastMemoryStream stream)
        {
            PacketTreePool pool = mainThreadPool;
            if (!active || !circuitFlag.IsActive || pool == null || activeScopePool != null || !IsVerifiedVanillaBlockEntity(blockEntity, out Type verifiedInventoryType))
            {
                var vanillaWriter = new BinaryWriter(stream);
                var vanillaTree = new TreeAttribute();
                blockEntity.ToTreeAttributes(vanillaTree);
                vanillaTree.ToBytes(vanillaWriter);
                return;
            }

            BinaryWriter writer = pool.GetWriter(stream);
            try
            {
                SerializeWithPooledTree(blockEntity, writer, pool, verifiedInventoryType);
            }
            catch
            {
                pool.InvalidateWriter();
                throw;
            }
        }

        private static void SerializeWithPooledTree(BlockEntity blockEntity, BinaryWriter writer, PacketTreePool pool, Type verifiedInventoryType)
        {
            activeScopePool = pool;
            activeScopeItemStackDirect = !HasForeignHarmonyPatches(itemStackToBytesMethod);
            activeScopeVerifiedInventoryType = verifiedInventoryType;
            try
            {
                blockEntity.ToTreeAttributes(pool.RootTree);
                pool.RootTree.ToBytes(writer);
            }
            finally
            {
                activeScopePool = null;
                activeScopeItemStackDirect = false;
                activeScopeVerifiedInventoryType = null;
                pool.Reset();
            }
        }

        public static TreeAttribute AcquireChildTree(ITreeAttribute parentTree)
        {
            PacketTreePool pool = activeScopePool;
            if (pool != null &&
                parentTree is ReusableWriteTreeAttribute &&
                !inWorldContainerHasForeignPatch)
            {
                return pool.RentChildTree();
            }

            return new TreeAttribute();
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> SlotsToTreeAttributes_PatchObserver_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            // Harmony re-runs this transpiler whenever any mod patches or unpatches SlotsToTreeAttributes,
            // keeping slotsHasForeignPatch current with zero per-call allocation on the hot path.
            slotsHasForeignPatch = HasForeignHarmonyPatches(slotsToTreeMethod);
            return instructions;
        }

        [HarmonyPrefix]
        public static bool SlotsToTreeAttributes_Prefix(InventoryBase __instance, ItemSlot[] slots, ITreeAttribute tree)
        {
            PacketTreePool pool = activeScopePool;
            if (pool == null || slotsHasForeignPatch || tree is not ReusableWriteTreeAttribute)
                return true;

            if (slots == null || __instance == null)
                return true;

            Type inventoryType = __instance.GetType();
            if (!ReferenceEquals(inventoryType, activeScopeVerifiedInventoryType) &&
                (!IsVanillaType(inventoryType) || HasForeignToTreePatch(inventoryType)))
                return true;

            tree.SetInt("qslots", slots.Length);
            ReusableWriteTreeAttribute slotsTree = pool.RentChildTree();
            slotsTree.EnsureCapacity(slots.Length);

            for (int i = 0; i < slots.Length; i++)
            {
                ItemStack stack = slots[i].Itemstack;
                if (stack != null)
                {
                    // Vanilla ItemStack.Clone() normalizes null Attributes to an empty TreeAttribute
                    slotsTree.AddUniqueItemstackDirect(GetSlotKey(i), stack.Attributes == null ? stack.Clone() : stack);
                }
            }

            tree["slots"] = slotsTree;
            return false;
        }

        private static bool HasInteriorLabelsOrBlocks(List<CodeInstruction> codes, int startIndex, int endIndex)
        {
            for (int i = startIndex + 1; i <= endIndex; i++)
            {
                if (codes[i].labels.Count > 0 || codes[i].blocks.Count > 0)
                    return true;
            }
            return false;
        }

        private static bool IsStloc(CodeInstruction instruction, out int localIndex)
        {
            if (instruction.opcode == OpCodes.Stloc_0) { localIndex = 0; return true; }
            if (instruction.opcode == OpCodes.Stloc_1) { localIndex = 1; return true; }
            if (instruction.opcode == OpCodes.Stloc_2) { localIndex = 2; return true; }
            if (instruction.opcode == OpCodes.Stloc_3) { localIndex = 3; return true; }
            if ((instruction.opcode == OpCodes.Stloc_S || instruction.opcode == OpCodes.Stloc) && instruction.operand is LocalBuilder lb)
            {
                localIndex = lb.LocalIndex;
                return true;
            }
            localIndex = -1;
            return false;
        }

        private static bool IsLdloc(CodeInstruction instruction, int expectedLocalIndex)
        {
            if (instruction.opcode == OpCodes.Ldloc_0) return expectedLocalIndex == 0;
            if (instruction.opcode == OpCodes.Ldloc_1) return expectedLocalIndex == 1;
            if (instruction.opcode == OpCodes.Ldloc_2) return expectedLocalIndex == 2;
            if (instruction.opcode == OpCodes.Ldloc_3) return expectedLocalIndex == 3;
            if ((instruction.opcode == OpCodes.Ldloc_S || instruction.opcode == OpCodes.Ldloc) && instruction.operand is LocalBuilder lb)
                return lb.LocalIndex == expectedLocalIndex;
            return false;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> GetBlockEntityData_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            var treeCtor = AccessTools.Constructor(typeof(TreeAttribute), Type.EmptyTypes);
            var toTreeMethod = AccessTools.Method(typeof(BlockEntity), nameof(BlockEntity.ToTreeAttributes), new[] { typeof(ITreeAttribute) });
            var toBytesMethod = AccessTools.Method(typeof(TreeAttribute), nameof(TreeAttribute.ToBytes), new[] { typeof(BinaryWriter) });
            var helper = AccessTools.Method(typeof(BlockEntityPacketOptimizer), nameof(SerializeBlockEntity), new[] { typeof(BlockEntity), typeof(BinaryWriter) });

            if (treeCtor == null || toTreeMethod == null || toBytesMethod == null || helper == null)
            {
                OptimizationRuntimeCircuitBreaker.Disable(OptimizationKey, "Could not resolve getBlockEntityData transpiler targets");
                return codes;
            }

            int startIndex = -1;
            int endIndex = -1;
            int matches = 0;

            for (int i = 0; i + 7 < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Newobj && Equals(codes[i].operand, treeCtor) &&
                    IsStloc(codes[i + 1], out int treeLocal) &&
                    codes[i + 2].opcode == OpCodes.Ldarg_0 &&
                    IsLdloc(codes[i + 3], treeLocal) &&
                    codes[i + 4].opcode == OpCodes.Callvirt && Equals(codes[i + 4].operand, toTreeMethod) &&
                    IsLdloc(codes[i + 5], treeLocal) &&
                    codes[i + 6].opcode == OpCodes.Ldarg_2 &&
                    codes[i + 7].opcode == OpCodes.Callvirt && Equals(codes[i + 7].operand, toBytesMethod))
                {
                    startIndex = i;
                    endIndex = i + 7;
                    matches++;
                }
            }

            if (matches != 1 || HasInteriorLabelsOrBlocks(codes, startIndex, endIndex))
            {
                OptimizationRuntimeCircuitBreaker.Disable(OptimizationKey, $"Unexpected IL pattern in ServerPackets.getBlockEntityData (matches={matches})");
                return codes;
            }

            var replacement = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Call, helper)
            };
            replacement[0].labels.AddRange(codes[startIndex].labels);
            replacement[0].blocks.AddRange(codes[startIndex].blocks);

            codes.RemoveRange(startIndex, endIndex - startIndex + 1);
            codes.InsertRange(startIndex, replacement);
            getBlockEntityDataMatched = true;
            return codes;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> BlockEntityToPacket_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            var writerCtor = AccessTools.Constructor(typeof(BinaryWriter), new[] { typeof(Stream) });
            var treeCtor = AccessTools.Constructor(typeof(TreeAttribute), Type.EmptyTypes);
            var toTreeMethod = AccessTools.Method(typeof(BlockEntity), nameof(BlockEntity.ToTreeAttributes), new[] { typeof(ITreeAttribute) });
            var toBytesMethod = AccessTools.Method(typeof(TreeAttribute), nameof(TreeAttribute.ToBytes), new[] { typeof(BinaryWriter) });
            var helper = AccessTools.Method(typeof(BlockEntityPacketOptimizer), nameof(SerializeBlockEntityToStream), new[] { typeof(BlockEntity), typeof(FastMemoryStream) });

            if (writerCtor == null || treeCtor == null || toTreeMethod == null || toBytesMethod == null || helper == null)
                return codes;

            int startIndex = -1;
            int endIndex = -1;
            int matches = 0;

            for (int i = 0; i + 10 < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Ldarg_2 &&
                    codes[i + 1].opcode == OpCodes.Newobj && Equals(codes[i + 1].operand, writerCtor) &&
                    IsStloc(codes[i + 2], out int writerLocal) &&
                    codes[i + 3].opcode == OpCodes.Newobj && Equals(codes[i + 3].operand, treeCtor) &&
                    IsStloc(codes[i + 4], out int treeLocal) &&
                    codes[i + 5].opcode == OpCodes.Ldarg_1 &&
                    IsLdloc(codes[i + 6], treeLocal) &&
                    codes[i + 7].opcode == OpCodes.Callvirt && Equals(codes[i + 7].operand, toTreeMethod) &&
                    IsLdloc(codes[i + 8], treeLocal) &&
                    IsLdloc(codes[i + 9], writerLocal) &&
                    codes[i + 10].opcode == OpCodes.Callvirt && Equals(codes[i + 10].operand, toBytesMethod))
                {
                    startIndex = i;
                    endIndex = i + 10;
                    matches++;
                }
            }

            if (matches != 1 || HasInteriorLabelsOrBlocks(codes, startIndex, endIndex))
                return codes;

            var replacement = new List<CodeInstruction>
            {
                new CodeInstruction(OpCodes.Ldarg_1),
                new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Call, helper)
            };
            replacement[0].labels.AddRange(codes[startIndex].labels);
            replacement[0].blocks.AddRange(codes[startIndex].blocks);

            codes.RemoveRange(startIndex, endIndex - startIndex + 1);
            codes.InsertRange(startIndex, replacement);
            blockEntityToPacketMatched = true;
            return codes;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> InWorldContainer_ToTreeAttributes_Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            inWorldContainerHasForeignPatch = HasForeignHarmonyPatches(inWorldContainerToTreeMethod);
            var codes = new List<CodeInstruction>(instructions);
            var treeCtor = AccessTools.Constructor(typeof(TreeAttribute), Type.EmptyTypes);
            var helper = AccessTools.Method(typeof(BlockEntityPacketOptimizer), nameof(AcquireChildTree), new[] { typeof(ITreeAttribute) });

            if (treeCtor == null || helper == null)
                return codes;

            int matchIndex = -1;
            int matches = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode == OpCodes.Newobj && Equals(codes[i].operand, treeCtor))
                {
                    matchIndex = i;
                    matches++;
                }
            }

            if (matches != 1)
                return codes;

            var original = codes[matchIndex];
            var loadParentTree = new CodeInstruction(OpCodes.Ldarg_1);
            loadParentTree.labels.AddRange(original.labels);
            loadParentTree.blocks.AddRange(original.blocks);

            codes[matchIndex] = loadParentTree;
            codes.Insert(matchIndex + 1, new CodeInstruction(OpCodes.Call, helper));
            inWorldContainerMatched = true;
            return codes;
        }
    }
}
