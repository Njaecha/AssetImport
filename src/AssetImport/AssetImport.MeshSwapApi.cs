using System;
using System.Collections.Generic;
using System.Linq;
using Studio;
using UnityEngine;

namespace AssetImport
{
    /// <summary>
    /// Public API to replace the mesh of a single renderer on a character or studio object.
    /// AssetImport acts as the data handler: it stores the mesh in the card/coordinate/scene, reapplies it on every reload
    /// and restores the original mesh when the swap is removed or the item underneath changes.
    /// <para>
    /// Rules:
    /// <list type="bullet">
    /// <item>A swap must change the vertex count. Changes that keep the vertex count belong in a blendshape (BlendshapeCreator).</item>
    /// <item>Blendshapes: see <see cref="BlendShapeMode"/>. Only the renderer's own shapes go into the new mesh, never shapes other plugins appended.</item>
    /// <item>A skinned mesh is expected to be skinned for the renderer's current bones (same order), unless bones are passed explicitly.</item>
    /// <item>The mesh is copied; the caller keeps ownership of the Mesh object it passes in.</item>
    /// </list>
    /// </para>
    /// <para>
    /// Timing contract: on characters, swaps are (re)applied inside MaterialEditor's LoadData, before MaterialEditor applies its edits,
    /// and again after the game or UncensorSelector rebuilt the body/head. Once MaterialEditor's LoadData has finished, swaps are in place.
    /// On studio objects, swaps are applied during scene load and object copy (in front of MaterialEditor's handlers).
    /// </para>
    /// </summary>
    public static class MeshSwapApi
    {
        /// <summary>Increased when the API changes in a way callers need to know about.</summary>
        public const int ApiVersion = 2;

        // ==== events ====

        /// <summary>A swap was applied to a renderer (on creation and on every reload that rebuilt the renderer's mesh).</summary>
        public static event EventHandler<MeshSwapEventArgs> MeshSwapApplied;

        /// <summary>
        /// A stored swap could not be applied, see <see cref="MeshSwapEventArgs.Status"/> (e.g. the item underneath changed).
        /// The swap stays stored and may apply again later. Not raised for swaps of parts that aren't worn (outfit, head, uncensor).
        /// </summary>
        public static event EventHandler<MeshSwapEventArgs> MeshSwapSkipped;

        /// <summary>
        /// A stored swap was removed, see <see cref="MeshSwapEventArgs.RemovalReason"/>. The original mesh was restored where possible,
        /// except for <see cref="MeshSwapRemovalReason.Replaced"/> (raised before <see cref="MeshSwapApplied"/> of the new swap).
        /// Not raised when a card or scene is (re)loaded.
        /// </summary>
        public static event EventHandler<MeshSwapEventArgs> MeshSwapRemoved;

        // ==== characters ====

        /// <summary>
        /// Replaces the mesh of a renderer on a character and stores the swap. Replaces an earlier swap on the same renderer;
        /// if the new swap fails, the earlier one stays in place.
        /// </summary>
        /// <param name="chaControl">The character.</param>
        /// <param name="renderer">A SkinnedMeshRenderer or MeshFilter+MeshRenderer below the character.</param>
        /// <param name="mesh">The new mesh. It is copied (meshes marked as not readable are fine).</param>
        /// <param name="blendShapeMode">What happens to the renderer's blendshapes.</param>
        /// <param name="ownerGuid">GUID of the calling plugin; used to find its swaps again.</param>
        /// <param name="extraData">Optional data owned by the calling plugin, saved and loaded with the swap.</param>
        /// <param name="bones">Bones the mesh is skinned for (same order as its bindposes). Default: the renderer's current bones.</param>
        /// <param name="rootBone">Root bone. Default: the renderer's current root bone.</param>
        public static MeshSwapResult SwapMesh(ChaControl chaControl, Renderer renderer, Mesh mesh, BlendShapeMode blendShapeMode, string ownerGuid,
            byte[] extraData = null, Transform[] bones = null, Transform rootBone = null)
        {
            AssetCharaController controller = GetController(chaControl);
            if (!controller) return MeshSwapResult.Fail(MeshSwapper.ApplyResult.RendererNotFound, "no AssetImport controller on this character");
            if (!TrySerialize(renderer, mesh, bones, rootBone, out SerializedMesh data, out string error))
                return MeshSwapResult.Fail(MeshSwapper.ApplyResult.UnsupportedRenderer, error);

            MeshSwapper.ApplyResult status = controller.SetMeshSwap(renderer, data, blendShapeMode, ownerGuid, extraData, out MeshSwapRecord record, out error);
            return record != null
                ? MeshSwapResult.Ok(status, new MeshSwapInfo(record, controller.Swapper))
                : MeshSwapResult.Fail(status, error);
        }

        /// <summary>Removes the swap on a renderer and restores its original mesh.</summary>
        public static bool RemoveSwap(ChaControl chaControl, Renderer renderer)
        {
            AssetCharaController controller = GetController(chaControl);
            return controller && controller.RemoveMeshSwap(renderer);
        }

        /// <summary>The swap stored for a renderer (for the outfit currently worn), or null.</summary>
        public static MeshSwapInfo GetSwap(ChaControl chaControl, Renderer renderer)
        {
            AssetCharaController controller = GetController(chaControl);
            if (!controller || !renderer) return null;
            string path = renderer.transform.GetPathFrom(chaControl.transform);
            IOwner owner = OwnerUtils.ResolveOwner(chaControl.transform, renderer.transform);
            MeshSwapRecord record = controller.MeshSwaps.Find(path, owner);
            return record == null ? null : new MeshSwapInfo(record, controller.Swapper);
        }

        /// <summary>All swaps stored on a character (all outfits), optionally only those of one plugin.</summary>
        public static List<MeshSwapInfo> GetSwaps(ChaControl chaControl, string ownerGuid = null)
        {
            AssetCharaController controller = GetController(chaControl);
            if (!controller) return new List<MeshSwapInfo>();
            return controller.MeshSwaps.Records
                .Where(r => ownerGuid == null || r.OwnerGuid == ownerGuid)
                .Select(r => new MeshSwapInfo(r, controller.Swapper))
                .ToList();
        }

        /// <summary>The mesh the renderer had before it was swapped, or its current mesh if it isn't swapped.</summary>
        public static Mesh GetOriginalMesh(ChaControl chaControl, Renderer renderer)
        {
            AssetCharaController controller = GetController(chaControl);
            return controller ? controller.Swapper.GetOriginalMesh(renderer) : MeshSwapper.GetMesh(renderer);
        }

        /// <summary>
        /// The stored swap mesh on a renderer, without anything other plugins did to their copies of it (e.g. appended blendshapes),
        /// or null if the renderer isn't swapped. Use this as the base when editing a swapped renderer again. Do not modify or destroy it.
        /// </summary>
        public static Mesh GetSwapMesh(ChaControl chaControl, Renderer renderer)
        {
            AssetCharaController controller = GetController(chaControl);
            return controller ? controller.Swapper.GetSwapMesh(renderer) : null;
        }

        // ==== studio objects ====

        /// <summary>
        /// Replaces the mesh of a renderer on a studio object (not a character, use the ChaControl overload for those) and stores the swap.
        /// </summary>
        public static MeshSwapResult SwapMesh(ObjectCtrlInfo studioObject, Renderer renderer, Mesh mesh, BlendShapeMode blendShapeMode, string ownerGuid,
            byte[] extraData = null, Transform[] bones = null, Transform rootBone = null)
        {
            if (studioObject == null || studioObject is OCIChar)
                return MeshSwapResult.Fail(MeshSwapper.ApplyResult.RendererNotFound, "use the ChaControl overload for characters");
            if (!TrySerialize(renderer, mesh, bones, rootBone, out SerializedMesh data, out string error))
                return MeshSwapResult.Fail(MeshSwapper.ApplyResult.UnsupportedRenderer, error);

            MeshSwapper.ApplyResult status = AssetSceneController.SetMeshSwap(studioObject, renderer, data, blendShapeMode, ownerGuid, extraData, out MeshSwapRecord record, out error);
            return record != null
                ? MeshSwapResult.Ok(status, new MeshSwapInfo(record, AssetSceneController.GetSwapper(studioObject.objectInfo.dicKey)))
                : MeshSwapResult.Fail(status, error);
        }

        /// <summary>Removes the swap on a renderer of a studio object and restores its original mesh.</summary>
        public static bool RemoveSwap(ObjectCtrlInfo studioObject, Renderer renderer)
        {
            return studioObject != null && AssetSceneController.RemoveMeshSwap(studioObject, renderer);
        }

        /// <summary>The swap stored for a renderer of a studio object, or null.</summary>
        public static MeshSwapInfo GetSwap(ObjectCtrlInfo studioObject, Renderer renderer)
        {
            if (studioObject == null || !renderer) return null;
            MeshSwapStore store = AssetSceneController.GetMeshSwaps(studioObject.objectInfo.dicKey);
            MeshSwapper swapper = AssetSceneController.GetSwapper(studioObject.objectInfo.dicKey);
            if (store == null || swapper == null) return null;
            string path = renderer.transform.GetPathFrom(swapper.Root);
            MeshSwapRecord record = store.Records.FirstOrDefault(r => r.RendererPath == path);
            return record == null ? null : new MeshSwapInfo(record, swapper);
        }

        /// <summary>All swaps stored on a studio object, optionally only those of one plugin.</summary>
        public static List<MeshSwapInfo> GetSwaps(ObjectCtrlInfo studioObject, string ownerGuid = null)
        {
            if (studioObject == null) return new List<MeshSwapInfo>();
            MeshSwapStore store = AssetSceneController.GetMeshSwaps(studioObject.objectInfo.dicKey);
            MeshSwapper swapper = AssetSceneController.GetSwapper(studioObject.objectInfo.dicKey);
            if (store == null) return new List<MeshSwapInfo>();
            return store.Records
                .Where(r => ownerGuid == null || r.OwnerGuid == ownerGuid)
                .Select(r => new MeshSwapInfo(r, swapper))
                .ToList();
        }

        /// <summary>The mesh the renderer had before it was swapped, or its current mesh if it isn't swapped.</summary>
        public static Mesh GetOriginalMesh(ObjectCtrlInfo studioObject, Renderer renderer)
        {
            MeshSwapper swapper = studioObject == null ? null : AssetSceneController.GetSwapper(studioObject.objectInfo.dicKey);
            return swapper != null ? swapper.GetOriginalMesh(renderer) : MeshSwapper.GetMesh(renderer);
        }

        /// <summary>The stored swap mesh on a renderer of a studio object, see the ChaControl overload.</summary>
        public static Mesh GetSwapMesh(ObjectCtrlInfo studioObject, Renderer renderer)
        {
            MeshSwapper swapper = studioObject == null ? null : AssetSceneController.GetSwapper(studioObject.objectInfo.dicKey);
            return swapper?.GetSwapMesh(renderer);
        }

        // ==== helpers ====

        /// <summary>
        /// How many leading blendshapes of the renderer the game drives by index (face expressions). These must be kept with
        /// <see cref="BlendShapeMode.Preserve"/>; <see cref="BlendShapeMode.Drop"/> is not allowed if this is above 0.
        /// </summary>
        public static int GetGameDrivenBlendShapeCount(Renderer renderer) => MeshSwapper.GameDrivenBlendShapeCount(renderer);

        private static AssetCharaController GetController(ChaControl chaControl)
        {
            return chaControl ? chaControl.GetComponent<AssetCharaController>() : null;
        }

        private static bool TrySerialize(Renderer renderer, Mesh mesh, Transform[] bones, Transform rootBone, out SerializedMesh data, out string error)
        {
            data = null;
            error = null;
            if (!renderer) { error = "renderer is null"; return false; }
            if (!mesh) { error = "mesh is null"; return false; }

            if (renderer is SkinnedMeshRenderer smr && mesh.bindposes.Length > 0)
            {
                bones = bones ?? smr.bones;
                rootBone = rootBone ? rootBone : smr.rootBone;
                if (bones.Length != mesh.bindposes.Length)
                {
                    error = $"the mesh has {mesh.bindposes.Length} bindposes but {bones.Length} bones are known for the renderer; pass the bones explicitly";
                    return false;
                }
            }
            else
            {
                bones = null;
                rootBone = null;
            }

            try
            {
                data = SerializedMesh.FromMesh(mesh, bones, rootBone);
                return true;
            }
            catch (Exception ex)
            {
                error = $"could not read the mesh: {ex.Message}";
                return false;
            }
        }

        internal static void RaiseApplied(object context, Renderer renderer, MeshSwapRecord record, MeshSwapper.ApplyResult status)
        {
            AssetImport.LogVerbose($"Mesh swap {record} applied on {(renderer ? renderer.name : "?")}");
            Raise(MeshSwapApplied, context, renderer, record, status, null);
        }

        internal static void RaiseSkipped(object context, Renderer renderer, MeshSwapRecord record, MeshSwapper.ApplyResult status)
        {
            AssetImport.LogVerbose($"Mesh swap {record} skipped: {status}");
            Raise(MeshSwapSkipped, context, renderer, record, status, null);
        }

        internal static void RaiseRemoved(object context, Renderer renderer, MeshSwapRecord record, MeshSwapRemovalReason reason)
        {
            AssetImport.LogVerbose($"Mesh swap {record} removed: {reason}");
            Raise(MeshSwapRemoved, context, renderer, record, MeshSwapper.ApplyResult.Applied, reason);
        }

        private static void Raise(EventHandler<MeshSwapEventArgs> handler, object context, Renderer renderer, MeshSwapRecord record,
            MeshSwapper.ApplyResult status, MeshSwapRemovalReason? reason)
        {
            if (handler == null) return;
            var args = new MeshSwapEventArgs(context as ChaControl, context as ObjectCtrlInfo, renderer, new MeshSwapInfo(record, null), status, reason);
            foreach (Delegate d in handler.GetInvocationList())
            {
                try
                {
                    ((EventHandler<MeshSwapEventArgs>)d)(null, args);
                }
                catch (Exception ex)
                {
                    AssetImport.Logger.LogError($"Exception in a {nameof(MeshSwapApi)} event handler: {ex}");
                }
            }
        }
    }

    /// <summary>
    /// Read-only view of a stored mesh swap.
    /// </summary>
    public class MeshSwapInfo
    {
        internal MeshSwapInfo(MeshSwapRecord record, MeshSwapper swapper)
        {
            Owner = record.Owner;
            RendererPath = record.RendererPath;
            OwnerGuid = record.OwnerGuid;
            ExtraData = record.ExtraData == null ? null : (byte[])record.ExtraData.Clone();
            OriginalVertexCount = record.Original?.VertexCount ?? 0;
            OriginalMeshName = record.Original?.Name;
            // only for active owners: a record of another outfit would find the current outfit's renderer at the same path
            Renderer = swapper != null && swapper.IsActive(record) ? swapper.FindRenderer(record) : null;
            IsApplied = swapper != null && Renderer && swapper.IsSwapped(Renderer);
        }

        /// <summary>What the renderer belongs to (clothing piece, accessory, body/item), see <see cref="Owner"/>.</summary>
        public IOwner Owner { get; }

        /// <summary>Path of the renderer relative to the character / studio object root.</summary>
        public string RendererPath { get; }

        /// <summary>GUID of the plugin that created the swap.</summary>
        public string OwnerGuid { get; }

        /// <summary>Copy of the data the creating plugin stored with the swap.</summary>
        public byte[] ExtraData { get; }

        /// <summary>Vertex count of the mesh that was replaced.</summary>
        public int OriginalVertexCount { get; }

        /// <summary>Name of the mesh that was replaced.</summary>
        public string OriginalMeshName { get; }

        /// <summary>The renderer, if it currently exists (null for swaps of outfits not worn, or in events).</summary>
        public Renderer Renderer { get; }

        /// <summary>Whether the renderer currently shows this swap.</summary>
        public bool IsApplied { get; }

        public override string ToString() => $"[{OwnerUtils.DescribeOwner(Owner)}] {RendererPath} ({OwnerGuid})";
    }

    /// <summary>
    /// Result of <see cref="MeshSwapApi.SwapMesh(ChaControl, Renderer, Mesh, BlendShapeMode, string, byte[], Transform[], Transform)"/>.
    /// </summary>
    public class MeshSwapResult
    {
        public bool Success { get; private set; }
        public MeshSwapper.ApplyResult Status { get; private set; }
        /// <summary>Why the swap was refused, null on success.</summary>
        public string Error { get; private set; }
        /// <summary>The stored swap, null on failure.</summary>
        public MeshSwapInfo Swap { get; private set; }

        internal static MeshSwapResult Ok(MeshSwapper.ApplyResult status, MeshSwapInfo swap) =>
            new MeshSwapResult { Success = true, Status = status, Swap = swap };

        internal static MeshSwapResult Fail(MeshSwapper.ApplyResult status, string error) =>
            new MeshSwapResult { Success = false, Status = status, Error = error };

        public override string ToString() => Success ? $"OK ({Status}) {Swap}" : $"Failed ({Status}): {Error}";
    }

    public class MeshSwapEventArgs : EventArgs
    {
        internal MeshSwapEventArgs(ChaControl character, ObjectCtrlInfo studioObject, Renderer renderer, MeshSwapInfo swap, MeshSwapper.ApplyResult status,
            MeshSwapRemovalReason? removalReason)
        {
            Character = character;
            StudioObject = studioObject;
            Renderer = renderer;
            Swap = swap;
            Status = status;
            RemovalReason = removalReason;
        }

        /// <summary>The character, or null for studio objects.</summary>
        public ChaControl Character { get; }

        /// <summary>The studio object, or null for characters.</summary>
        public ObjectCtrlInfo StudioObject { get; }

        /// <summary>The renderer, if it exists (null for parts that aren't worn).</summary>
        public Renderer Renderer { get; }

        /// <summary>The swap. Its <see cref="MeshSwapInfo.Renderer"/> is not set in events, use <see cref="Renderer"/>.</summary>
        public MeshSwapInfo Swap { get; }

        /// <summary>For <see cref="MeshSwapApi.MeshSwapSkipped"/>: why the swap was not applied.</summary>
        public MeshSwapper.ApplyResult Status { get; }

        /// <summary>For <see cref="MeshSwapApi.MeshSwapRemoved"/>: why the swap was removed. Null for the other events.</summary>
        public MeshSwapRemovalReason? RemovalReason { get; }
    }
}
