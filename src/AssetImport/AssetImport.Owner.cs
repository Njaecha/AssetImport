using System.Runtime.CompilerServices;
using System.Text;
using BepInEx.Bootstrap;
using MessagePack;
using UnityEngine;

namespace AssetImport
{
    /// <summary>
    /// The logical thing a saved record (e.g. a <see cref="MeshSwapRecord"/>) belongs to.
    /// Adapted from BlendShapeCreator 2.0. This MessagePack version only supports [Union] on interfaces,
    /// so the implementations live in <see cref="Owner"/>.
    /// The union keys are written into every saved card/scene - never change or reuse them.
    /// </summary>
    [Union(0, typeof(Owner.Unknown))]
    [Union(1, typeof(Owner.ItemOrBodyOrDefault))]
    [Union(2, typeof(Owner.Clothing))]
    [Union(3, typeof(Owner.Accessory))]
    [Union(4, typeof(Owner.Head))]
    [Union(5, typeof(Owner.Body))]
    public interface IOwner { }

    public static class Owner
    {
        /// <summary>
        /// Not resolved yet. Resolved with <see cref="OwnerUtils.ResolveOwner"/> on first use.
        /// </summary>
        [MessagePackObject]
        public class Unknown : IOwner { }

        /// <summary>
        /// Belongs to the whole studio item or to the character itself (hair). Not tied to an outfit slot.
        /// </summary>
        [MessagePackObject]
        public class ItemOrBodyOrDefault : IOwner { }

        /// <summary>
        /// Belongs to a clothing piece in an outfit slot.
        /// </summary>
        [MessagePackObject]
        public class Clothing : IOwner
        {
            [Key(0)] public ChaFileDefine.ClothesKind ClothesKind;
            [Key(1)] public int OutfitSlot;

            public Clothing() { } // for MessagePack

            public Clothing(ChaFileDefine.ClothesKind clothesKind, int outfitSlot)
            {
                ClothesKind = clothesKind;
                OutfitSlot = outfitSlot;
            }
        }

        /// <summary>
        /// Belongs to an accessory slot in an outfit slot.
        /// </summary>
        [MessagePackObject]
        public class Accessory : IOwner
        {
            [Key(0)] public int AccessorySlot;
            [Key(1)] public int OutfitSlot;

            public Accessory() { } // for MessagePack

            public Accessory(int accessorySlot, int outfitSlot)
            {
                AccessorySlot = accessorySlot;
                OutfitSlot = outfitSlot;
            }
        }

        /// <summary>
        /// Belongs to a specific head (renderers below ChaControl.objHead); only active while that head is worn.
        /// </summary>
        [MessagePackObject]
        public class Head : IOwner
        {
            /// <summary>Asset bundle and asset of the head (stable across sessions, unlike Sideloader-resolved head IDs).</summary>
            [Key(0)] public string HeadKey;

            public Head() { } // for MessagePack

            public Head(string headKey)
            {
                HeadKey = headKey;
            }
        }

        /// <summary>
        /// Belongs to the character's body for a specific uncensor (renderers below ChaControl.objBody); only active while that uncensor is worn.
        /// </summary>
        [MessagePackObject]
        public class Body : IOwner
        {
            /// <summary>UncensorSelector body GUID, or "vanilla" without UncensorSelector.</summary>
            [Key(0)] public string UncensorKey;

            public Body() { } // for MessagePack

            public Body(string uncensorKey)
            {
                UncensorKey = uncensorKey;
            }
        }
    }

    /// <summary>
    /// Owner resolution, comparison and outfit-slot gating. Adapted from BlendShapeCreator 2.0.
    /// </summary>
    public static class OwnerUtils
    {
        /// <summary>
        /// Determines the owner of a renderer by walking up the hierarchy to the clothing/accessory component it belongs to.
        /// Never returns <see cref="Owner.Unknown"/> or null.
        /// </summary>
        /// <param name="root">The transform renderer paths are relative to (ChaControl or a studio item's transformTarget).</param>
        /// <param name="rendererTransform">Transform of the renderer.</param>
        public static IOwner ResolveOwner(Transform root, Transform rendererTransform)
        {
            ChaControl chaCtrl = root.GetComponent<ChaControl>();

            // not on a character (e.g. a studio item) => it belongs to the whole item
            if (!chaCtrl) return new Owner.ItemOrBodyOrDefault();

            Component c = GetRelevantComponentInParent(rendererTransform);

            if (!c || c is ChaControl)
            {
                if (chaCtrl.objBody && rendererTransform.IsChildOf(chaCtrl.objBody.transform))
                    return new Owner.Body(GetUncensorKey(chaCtrl));
                if (chaCtrl.objHead && rendererTransform.IsChildOf(chaCtrl.objHead.transform))
                    return new Owner.Head(GetHeadKey(chaCtrl));
                return new Owner.ItemOrBodyOrDefault();
            }

            if (c is ChaClothesComponent clothes)
            {
                if (clothes.gameObject.name.StartsWith("ct_"))
                    return ClothesOwner(clothes, chaCtrl);

                // a clothing component outside of a clothing slot => Clothes to Accessory (C2A)
                ChaAccessoryComponent c2aAccessory = c.GetComponent<ChaAccessoryComponent>();
                if (!c2aAccessory) return new Owner.ItemOrBodyOrDefault();
                return AccessoryOwner(c2aAccessory, chaCtrl);
            }

            if (c is ChaAccessoryComponent accessory)
                return AccessoryOwner(accessory, chaCtrl);

            return new Owner.ItemOrBodyOrDefault();
        }

        /// <summary>
        /// The outfit slot the owner belongs to, or null if it is not tied to an outfit.
        /// </summary>
        public static int? GetOutfitSlot(IOwner owner)
        {
            switch (owner)
            {
                case Owner.Clothing clothing: return clothing.OutfitSlot;
                case Owner.Accessory accessory: return accessory.OutfitSlot;
                default: return null;
            }
        }

        /// <summary>
        /// Whether the owner belongs to the given outfit slot (never true for owners without an outfit slot).
        /// </summary>
        public static bool IsInOutfit(IOwner owner, int outfitSlot) => GetOutfitSlot(owner) == outfitSlot;

        /// <summary>
        /// A copy of the owner moved to another outfit slot. Owners without an outfit slot are returned as a new instance of the same type.
        /// </summary>
        public static IOwner WithOutfitSlot(IOwner owner, int outfitSlot)
        {
            switch (owner)
            {
                case Owner.Clothing clothing: return new Owner.Clothing(clothing.ClothesKind, outfitSlot);
                case Owner.Accessory accessory: return new Owner.Accessory(accessory.AccessorySlot, outfitSlot);
                case Owner.ItemOrBodyOrDefault _: return new Owner.ItemOrBodyOrDefault();
                case Owner.Head head: return new Owner.Head(head.HeadKey);
                case Owner.Body body: return new Owner.Body(body.UncensorKey);
                default: return new Owner.Unknown();
            }
        }

        /// <summary>
        /// Whether something with this owner may be applied on the character in its current state:
        /// its outfit slot or head is currently worn.
        /// </summary>
        public static bool IsOwnerActive(Transform root, IOwner owner)
        {
            ChaControl chaCtrl = root.GetComponent<ChaControl>();
            if (owner is Owner.Head head) return !chaCtrl || GetHeadKey(chaCtrl) == head.HeadKey;
            if (owner is Owner.Body body) return !chaCtrl || GetUncensorKey(chaCtrl) == body.UncensorKey;
            int? outfitSlot = GetOutfitSlot(owner);
            if (outfitSlot == null || !chaCtrl) return true;
            return chaCtrl.fileStatus.coordinateType == outfitSlot.Value;
        }

        /// <summary>
        /// Whether two owners refer to the same thing. Renderer paths repeat across outfit slots,
        /// so records are only identical if path and owner match.
        /// </summary>
        public static bool SameOwner(IOwner a, IOwner b)
        {
            if (a == null || b == null) return a == null && b == null;
            if (a.GetType() != b.GetType()) return false;

            switch (a)
            {
                case Owner.Clothing clothingA:
                    var clothingB = (Owner.Clothing)b;
                    return clothingA.OutfitSlot == clothingB.OutfitSlot && clothingA.ClothesKind == clothingB.ClothesKind;
                case Owner.Accessory accessoryA:
                    var accessoryB = (Owner.Accessory)b;
                    return accessoryA.OutfitSlot == accessoryB.OutfitSlot && accessoryA.AccessorySlot == accessoryB.AccessorySlot;
                case Owner.Head headA:
                    return headA.HeadKey == ((Owner.Head)b).HeadKey;
                case Owner.Body bodyA:
                    return bodyA.UncensorKey == ((Owner.Body)b).UncensorKey;
                default:
                    // ItemOrBodyOrDefault and Unknown carry no data
                    return true;
            }
        }

        /// <summary>
        /// A short human-readable description of an owner, for the UI and logs.
        /// </summary>
        public static string DescribeOwner(IOwner owner)
        {
            switch (owner)
            {
                case Owner.Clothing clothing: return $"outfit {clothing.OutfitSlot}, {clothing.ClothesKind}";
                case Owner.Accessory accessory: return $"outfit {accessory.OutfitSlot}, acc slot {accessory.AccessorySlot}";
                case Owner.Head head: return $"head {head.HeadKey}";
                case Owner.Body body: return $"body {body.UncensorKey}";
                case Owner.ItemOrBodyOrDefault _: return "body/item";
                case Owner.Unknown _: return "not yet resolved";
                default: return "unknown";
            }
        }

        /// <summary>
        /// Path of <paramref name="self"/> relative to <paramref name="root"/>, usable with <see cref="Transform.Find(string)"/>.
        /// Empty if <paramref name="self"/> is <paramref name="root"/>; null if it is not below it.
        /// </summary>
        public static string GetPathFrom(this Transform self, Transform root)
        {
            if (self == root) return "";
            var sb = new StringBuilder(self.name);
            for (Transform t = self.parent; t != null; t = t.parent)
            {
                if (t == root) return sb.ToString();
                sb.Insert(0, t.name + "/");
            }
            return null;
        }

        /// <summary>
        /// Identifies the head the character currently wears by its asset bundle and asset, null if unknown.
        /// </summary>
        public static string GetHeadKey(ChaControl chaCtrl)
        {
            ListInfoBase info = chaCtrl ? chaCtrl.infoHead : null;
            if (info == null) return null;
            return info.GetInfo(ChaListDefine.KeyType.MainAB) + "|" + info.GetInfo(ChaListDefine.KeyType.MainData);
        }

        /// <summary>
        /// Identifies the uncensor body the character currently uses: UncensorSelector's body GUID, "vanilla" without UncensorSelector.
        /// </summary>
        public static string GetUncensorKey(ChaControl chaCtrl)
        {
            if (!chaCtrl || !Chainloader.PluginInfos.ContainsKey(KK_Plugins.UncensorSelector.GUID)) return "vanilla";
            return GetUncensorSelectorBodyGuid(chaCtrl) ?? "vanilla";
        }

        // separate method so the UncensorSelector assembly is only touched when it is installed
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string GetUncensorSelectorBodyGuid(ChaControl chaCtrl)
        {
            var controller = chaCtrl.GetComponent<KK_Plugins.UncensorSelector.UncensorSelectorController>();
            return controller ? controller.BodyData?.BodyGUID : null;
        }

        private static Component GetRelevantComponentInParent(Transform t)
        {
            for (; t != null; t = t.parent)
            {
                ChaClothesComponent cloth = t.GetComponent<ChaClothesComponent>();
                if (cloth) return cloth;
                ChaAccessoryComponent accessory = t.GetComponent<ChaAccessoryComponent>();
                if (accessory) return accessory;
                ChaControl character = t.GetComponent<ChaControl>();
                if (character) return character;
            }
            return null;
        }

        private static IOwner ClothesOwner(ChaClothesComponent clothes, ChaControl chaCtrl)
        {
            ChaFileDefine.ClothesKind kind;
            switch (clothes.gameObject.name)
            {
                case "ct_clothesTop": kind = ChaFileDefine.ClothesKind.top; break;
                case "ct_clothesBot": kind = ChaFileDefine.ClothesKind.bot; break;
                case "ct_bra": kind = ChaFileDefine.ClothesKind.bra; break;
                case "ct_shorts": kind = ChaFileDefine.ClothesKind.shorts; break;
                case "ct_gloves": kind = ChaFileDefine.ClothesKind.gloves; break;
                case "ct_panst": kind = ChaFileDefine.ClothesKind.panst; break;
                case "ct_socks": kind = ChaFileDefine.ClothesKind.socks; break;
                case "ct_shoes_inner": kind = ChaFileDefine.ClothesKind.shoes_inner; break;
                case "ct_shoes_outer": kind = ChaFileDefine.ClothesKind.shoes_outer; break;
                default: return new Owner.ItemOrBodyOrDefault();
            }
            return new Owner.Clothing(kind, chaCtrl.fileStatus.coordinateType);
        }

        private static IOwner AccessoryOwner(ChaAccessoryComponent accessory, ChaControl chaCtrl)
        {
            string goName = accessory.gameObject.name;
            if (!goName.StartsWith("ca_slot") || !int.TryParse(goName.Substring("ca_slot".Length), out int slotIndex))
                return new Owner.ItemOrBodyOrDefault();

            return new Owner.Accessory(slotIndex, chaCtrl.fileStatus.coordinateType);
        }
    }
}
