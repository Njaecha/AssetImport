using System;
using System.Collections.Generic;
using System.Linq;
using MessagePack;

namespace AssetImport
{
    /// <summary>
    /// Saved representation of one renderer whose mesh was swapped through the API.
    /// </summary>
    [MessagePackObject]
    public class MeshSwapRecord
    {
        /// <summary>What the renderer belongs to (clothing piece, accessory, body/item).</summary>
        [Key("Owner")] public IOwner Owner { get; set; } = new Owner.Unknown();

        /// <summary>Path of the renderer relative to the ChaControl (character) or the item's transformTarget (studio).</summary>
        [Key("RendererPath")] public string RendererPath { get; set; }

        /// <summary>Hash of the serialized mesh in the RAM cache / saved files.</summary>
        [Key("MeshHash")] public string MeshHash { get; set; }

        /// <summary>Fingerprint of the mesh that was replaced, to detect that the item underneath changed.</summary>
        [Key("Original")] public MeshFingerprint Original { get; set; }

        /// <summary>GUID of the plugin that created the swap.</summary>
        [Key("OwnerGuid")] public string OwnerGuid { get; set; }

        /// <summary>Opaque data owned by <see cref="OwnerGuid"/>, saved with the swap.</summary>
        [Key("ExtraData")] public byte[] ExtraData { get; set; }

        /// <summary>
        /// A copy of this record with a different owner and (optionally) renderer path.
        /// The mesh data itself is shared through <see cref="MeshHash"/>.
        /// </summary>
        public MeshSwapRecord CloneFor(IOwner owner, string rendererPath = null)
        {
            return new MeshSwapRecord
            {
                Owner = owner,
                RendererPath = rendererPath ?? RendererPath,
                MeshHash = MeshHash,
                Original = Original,
                OwnerGuid = OwnerGuid,
                ExtraData = ExtraData == null ? null : (byte[])ExtraData.Clone()
            };
        }

        public override string ToString() => $"[{OwnerUtils.DescribeOwner(Owner)}] {RendererPath} ({OwnerGuid})";
    }

    /// <summary>
    /// Identifies the mesh a swap replaced.
    /// </summary>
    [MessagePackObject]
    public class MeshFingerprint
    {
        [Key("Name")] public string Name { get; set; }
        [Key("VertexCount")] public int VertexCount { get; set; }
        [Key("SubMeshCount")] public int SubMeshCount { get; set; }

        public bool Matches(UnityEngine.Mesh mesh)
        {
            return mesh && mesh.vertexCount == VertexCount && mesh.subMeshCount == SubMeshCount;
        }

        public static MeshFingerprint Of(UnityEngine.Mesh mesh)
        {
            return new MeshFingerprint { Name = mesh.name, VertexCount = mesh.vertexCount, SubMeshCount = mesh.subMeshCount };
        }
    }

    /// <summary>
    /// Why a stored swap went away, see <see cref="MeshSwapApi.MeshSwapRemoved"/>.
    /// </summary>
    public enum MeshSwapRemovalReason
    {
        /// <summary>RemoveSwap was called.</summary>
        Removed,

        /// <summary>A new swap was stored for the same renderer. The new one is already applied; the renderer is not restored.</summary>
        Replaced,

        /// <summary>The clothing piece or accessory underneath was changed.</summary>
        ItemChanged,

        /// <summary>
        /// The slot's data was replaced as a whole (coordinate load, outfit or clothing copy, accessory transfer onto it).
        /// Other plugins replace their own data for that slot in the same operation.
        /// </summary>
        Overwritten
    }

    /// <summary>
    /// Owner-aware collection of <see cref="MeshSwapRecord"/>s for one character or studio item.
    /// Implements the bookkeeping for outfit loads, clothing/accessory copies, transfers and kind changes.
    /// </summary>
    public class MeshSwapStore
    {
        private readonly List<MeshSwapRecord> _records = new List<MeshSwapRecord>();

        /// <summary>
        /// Called for every record that is removed (replaced, deleted, its item changed),
        /// so the swap can be undone on the renderer.
        /// </summary>
        public event Action<MeshSwapRecord, MeshSwapRemovalReason> RecordRemoved;

        public IList<MeshSwapRecord> Records => _records.AsReadOnly();

        public int Count => _records.Count;

        public void Clear(bool notify = false)
        {
            if (notify) _records.ForEach(r => RecordRemoved?.Invoke(r, MeshSwapRemovalReason.Overwritten));
            _records.Clear();
        }

        /// <summary>
        /// Adds a record, replacing an existing one for the same renderer (same path and owner).
        /// </summary>
        public void Set(MeshSwapRecord record)
        {
            Remove(r => r.RendererPath == record.RendererPath && OwnerUtils.SameOwner(r.Owner, record.Owner), MeshSwapRemovalReason.Replaced);
            _records.Add(record);
        }

        /// <summary>
        /// Adds a record unless one for the same renderer already exists (used when loading, to not stack duplicates).
        /// </summary>
        public bool AddIfAbsent(MeshSwapRecord record)
        {
            if (Find(record.RendererPath, record.Owner) != null) return false;
            _records.Add(record);
            return true;
        }

        public MeshSwapRecord Find(string rendererPath, IOwner owner)
        {
            return _records.FirstOrDefault(r => r.RendererPath == rendererPath && OwnerUtils.SameOwner(r.Owner, owner));
        }

        public List<MeshSwapRecord> FindAll(Predicate<MeshSwapRecord> match) => _records.FindAll(match);

        public int Remove(Predicate<MeshSwapRecord> match, MeshSwapRemovalReason reason)
        {
            return _records.RemoveAll(r =>
            {
                if (!match(r)) return false;
                RecordRemoved?.Invoke(r, reason);
                return true;
            });
        }

        /// <summary>Records that belong to the given outfit slot (clothing and accessories).</summary>
        public List<MeshSwapRecord> ForOutfit(int outfitSlot) => FindAll(r => OwnerUtils.IsInOutfit(r.Owner, outfitSlot));

        /// <summary>Removes everything belonging to the given outfit slot (an outfit is being replaced).</summary>
        public int RemoveOutfit(int outfitSlot) => Remove(r => OwnerUtils.IsInOutfit(r.Owner, outfitSlot), MeshSwapRemovalReason.Overwritten);

        /// <summary>
        /// Adds records loaded from a coordinate into <paramref name="outfitSlot"/>, which can differ from the slot they were saved from.
        /// </summary>
        public void AddToOutfit(IEnumerable<MeshSwapRecord> records, int outfitSlot)
        {
            foreach (MeshSwapRecord record in records)
            {
                record.Owner = OwnerUtils.WithOutfitSlot(record.Owner, outfitSlot);
                AddIfAbsent(record);
            }
        }

        public int RemoveClothing(int outfitSlot, int kind, MeshSwapRemovalReason reason) => Remove(r =>
            r.Owner is Owner.Clothing c && c.OutfitSlot == outfitSlot && (int)c.ClothesKind == kind, reason);

        public int RemoveAccessory(int outfitSlot, int slot, MeshSwapRemovalReason reason) => Remove(r =>
            r.Owner is Owner.Accessory a && a.OutfitSlot == outfitSlot && a.AccessorySlot == slot, reason);

        /// <summary>
        /// Clothing pieces <paramref name="kinds"/> were copied from one outfit slot to another.
        /// Renderer paths stay the same: clothing paths do not depend on the outfit slot.
        /// </summary>
        public void CopyClothing(int sourceOutfit, int destinationOutfit, ICollection<int> kinds)
        {
            Remove(r => r.Owner is Owner.Clothing c && c.OutfitSlot == destinationOutfit && kinds.Contains((int)c.ClothesKind), MeshSwapRemovalReason.Overwritten);
            foreach (MeshSwapRecord r in FindAll(r => r.Owner is Owner.Clothing c && c.OutfitSlot == sourceOutfit && kinds.Contains((int)c.ClothesKind)))
            {
                var c = (Owner.Clothing)r.Owner;
                _records.Add(r.CloneFor(new Owner.Clothing(c.ClothesKind, destinationOutfit)));
            }
        }

        /// <summary>
        /// Accessory <paramref name="slots"/> were copied from one outfit slot to another (same slot numbers).
        /// </summary>
        public void CopyAccessories(int sourceOutfit, int destinationOutfit, ICollection<int> slots)
        {
            Remove(r => r.Owner is Owner.Accessory a && a.OutfitSlot == destinationOutfit && slots.Contains(a.AccessorySlot), MeshSwapRemovalReason.Overwritten);
            foreach (MeshSwapRecord r in FindAll(r => r.Owner is Owner.Accessory a && a.OutfitSlot == sourceOutfit && slots.Contains(a.AccessorySlot)))
            {
                var a = (Owner.Accessory)r.Owner;
                _records.Add(r.CloneFor(new Owner.Accessory(a.AccessorySlot, destinationOutfit)));
            }
        }

        /// <summary>
        /// An accessory was transferred to another slot within the same outfit.
        /// Accessory renderer paths contain the slot object, so the path prefix is rewritten.
        /// </summary>
        /// <param name="sourcePrefix">Path of the source slot object (e.g. ".../ca_slot03").</param>
        /// <param name="destinationPrefix">Path of the destination slot object.</param>
        public void TransferAccessory(int outfitSlot, int sourceSlot, int destinationSlot, string sourcePrefix, string destinationPrefix)
        {
            RemoveAccessory(outfitSlot, destinationSlot, MeshSwapRemovalReason.Overwritten);
            foreach (MeshSwapRecord r in FindAll(r => r.Owner is Owner.Accessory a && a.OutfitSlot == outfitSlot && a.AccessorySlot == sourceSlot))
            {
                if (sourcePrefix == null || destinationPrefix == null || !r.RendererPath.StartsWith(sourcePrefix))
                {
                    AssetImport.Logger.LogWarning($"[AccessoryTransfer] Mesh swap {r} does not match source accessory path {sourcePrefix}; not transferred.");
                    continue;
                }
                string newPath = destinationPrefix + r.RendererPath.Substring(sourcePrefix.Length);
                _records.Add(r.CloneFor(new Owner.Accessory(destinationSlot, outfitSlot), newPath));
            }
        }
    }
}
