using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AssetImport
{
    /// <summary>
    /// What happens to the blendshapes of the renderer whose mesh is swapped.
    /// </summary>
    public enum BlendShapeMode
    {
        /// <summary>The new mesh has no blendshapes. Not allowed on renderers whose blendshapes the game drives (face expressions).</summary>
        Drop,

        /// <summary>
        /// The new mesh carries the renderer's own blendshapes (recomputed for the new vertices), with the same names in the same order
        /// as the leading block of the renderer's current list, covering at least every shape the game drives.
        /// Shapes added by other plugins (e.g. BlendshapeCreator, which appends its shapes) must not be included.
        /// </summary>
        Preserve
    }

    /// <summary>
    /// Applies and restores <see cref="MeshSwapRecord"/>s on the renderers of one character or studio object.
    /// Keeps the original mesh, bones and materials of every swapped renderer so the swap can be undone.
    /// </summary>
    public class MeshSwapper
    {
        public enum ApplyResult
        {
            Applied,
            AlreadyApplied,
            InactiveOutfit,
            RendererNotFound,
            MeshDataMissing,
            FingerprintMismatch,
            BoneNotFound,
            UnsupportedRenderer,
            BlendShapesMismatch
        }

        private class SwapState
        {
            public Mesh Original;
            public Transform[] OriginalBones;
            public Transform OriginalRootBone;
            public Material[] OriginalMaterials;
            public Mesh Swapped;
            public string Hash;
        }

        private readonly Transform _root;
        private readonly Dictionary<Renderer, SwapState> _states = new Dictionary<Renderer, SwapState>();

        /// <param name="root">Transform renderer paths are relative to (ChaControl / studio object's transformTarget).</param>
        public MeshSwapper(Transform root)
        {
            _root = root;
        }

        public Transform Root => _root;

        public Renderer FindRenderer(MeshSwapRecord record)
        {
            Transform t = record.RendererPath == "" ? _root : _root.Find(record.RendererPath);
            return t ? t.GetComponent<Renderer>() : null;
        }

        /// <summary>
        /// The mesh the renderer had before it was swapped, or its current mesh if it isn't swapped.
        /// </summary>
        public Mesh GetOriginalMesh(Renderer renderer)
        {
            if (renderer && _states.TryGetValue(renderer, out SwapState state)) return state.Original;
            return GetMesh(renderer);
        }

        public bool IsSwapped(Renderer renderer) => renderer && _states.TryGetValue(renderer, out SwapState state) && IsOurs(GetMesh(renderer), state.Swapped);

        /// <summary>
        /// The stored swap mesh currently applied to the renderer (without anything other plugins added on top), or null if it isn't swapped.
        /// </summary>
        public Mesh GetSwapMesh(Renderer renderer) => IsSwapped(renderer) ? _states[renderer].Swapped : null;

        /// <summary>
        /// Applies a swap. Idempotent: a renderer that already shows this swap is left alone.
        /// </summary>
        public ApplyResult Apply(MeshSwapRecord record)
        {
            PruneDestroyed();

            Renderer renderer = FindRenderer(record);
            if (!renderer) return ApplyResult.RendererNotFound;

            if (record.Owner is Owner.Unknown || record.Owner == null)
                record.Owner = OwnerUtils.ResolveOwner(_root, renderer.transform);
            if (!OwnerUtils.IsOwnerActive(_root, record.Owner)) return ApplyResult.InactiveOutfit;

            if (!(renderer is SkinnedMeshRenderer) && !renderer.GetComponent<MeshFilter>()) return ApplyResult.UnsupportedRenderer;

            Mesh current = GetMesh(renderer);

            // already swapped by us?
            if (_states.TryGetValue(renderer, out SwapState existing))
            {
                // our mesh, or a copy of it with shapes appended (BlendshapeCreator) or untouched (BustNormal.Init): still our swap
                if (IsOurs(current, existing.Swapped))
                {
                    if (existing.Hash == record.MeshHash) return ApplyResult.AlreadyApplied;
                    Restore(renderer);
                    current = GetMesh(renderer);
                }
                else
                {
                    // the renderer got a different mesh from somewhere else (e.g. item reloaded); our state is stale
                    Object.Destroy(existing.Swapped);
                    _states.Remove(renderer);
                }
            }

            Mesh original = current;
            if (record.Original != null && !record.Original.Matches(original)) return ApplyResult.FingerprintMismatch;

            SerializedMesh data = SerializedMesh.FromCache(record.MeshHash);
            if (data == null) return ApplyResult.MeshDataMissing;

            var state = new SwapState
            {
                Original = original,
                OriginalMaterials = renderer.sharedMaterials,
                Hash = record.MeshHash
            };

            // bones: map the stored bone names onto the renderer's existing bones
            Transform[] newBones = null;
            if (renderer is SkinnedMeshRenderer smr)
            {
                state.OriginalBones = smr.bones;
                state.OriginalRootBone = smr.rootBone;
                if (data.BoneNames != null)
                {
                    Dictionary<string, Transform> available = BoneLookup(state.OriginalBones, state.OriginalRootBone);
                    newBones = new Transform[data.BoneNames.Length];
                    for (int i = 0; i < newBones.Length; i++)
                    {
                        if (data.BoneNames[i] == null || !available.TryGetValue(data.BoneNames[i], out newBones[i]))
                        {
                            AssetImport.Logger.LogWarning($"Mesh swap {record}: bone {data.BoneNames[i]} not found on the renderer.");
                            return ApplyResult.BoneNotFound;
                        }
                    }
                }
            }

            state.Swapped = data.ToMesh();

            if (renderer is SkinnedMeshRenderer skinned)
            {
                if (newBones != null) skinned.bones = newBones;
                if (data.RootBoneName != null && BoneLookup(state.OriginalBones, state.OriginalRootBone).TryGetValue(data.RootBoneName, out Transform root))
                    skinned.rootBone = root;
                // detaching first makes the renderer drop skinning buffers sized for the old mesh (vertex count changes)
                skinned.sharedMesh = null;
                skinned.sharedMesh = state.Swapped;
            }
            else
            {
                renderer.GetComponent<MeshFilter>().sharedMesh = state.Swapped;
            }

            // one material per submesh: extend with the last material, or drop extra slots
            Material[] materials = state.OriginalMaterials;
            int subMeshes = state.Swapped.subMeshCount;
            if (materials.Length > 0 && materials.Length != subMeshes)
            {
                var adjusted = new Material[subMeshes];
                for (int i = 0; i < subMeshes; i++) adjusted[i] = materials[Mathf.Min(i, materials.Length - 1)];
                renderer.sharedMaterials = adjusted;
            }

            _states[renderer] = state;
            return ApplyResult.Applied;
        }

        /// <summary>
        /// Restores the renderer the record points to, if it currently shows a swap.
        /// </summary>
        public bool Restore(MeshSwapRecord record)
        {
            Renderer renderer = FindRenderer(record);
            return renderer && _states.ContainsKey(renderer) && Restore(renderer);
        }

        /// <summary>
        /// Restores the original mesh, bones and materials of a swapped renderer.
        /// </summary>
        public bool Restore(Renderer renderer)
        {
            if (!renderer || !_states.TryGetValue(renderer, out SwapState state)) return false;
            _states.Remove(renderer);

            // only put things back if nobody replaced our mesh in the meantime (a copy of it still counts as ours)
            if (IsOurs(GetMesh(renderer), state.Swapped))
            {
                if (renderer is SkinnedMeshRenderer smr)
                {
                    smr.sharedMesh = null;
                    smr.sharedMesh = state.Original;
                    smr.bones = state.OriginalBones;
                    smr.rootBone = state.OriginalRootBone;
                }
                else
                {
                    renderer.GetComponent<MeshFilter>().sharedMesh = state.Original;
                }
                renderer.sharedMaterials = state.OriginalMaterials;
            }
            Object.Destroy(state.Swapped);
            return true;
        }

        /// <summary>
        /// Restores every swapped renderer that still exists and forgets the rest.
        /// </summary>
        public void RestoreAll()
        {
            foreach (Renderer renderer in _states.Keys.ToList()) Restore(renderer);
            PruneDestroyed();
        }

        /// <summary>
        /// Forgets all state (e.g. the character got rebuilt). Swapped meshes are destroyed, renderers are not touched.
        /// </summary>
        public void Reset()
        {
            foreach (SwapState state in _states.Values) Object.Destroy(state.Swapped);
            _states.Clear();
        }

        private void PruneDestroyed()
        {
            foreach (Renderer dead in _states.Keys.Where(r => !r).ToList())
            {
                Object.Destroy(_states[dead].Swapped);
                _states.Remove(dead);
            }
        }

        /// <summary>
        /// The renderer's original bones and root bone by name.
        /// </summary>
        private static Dictionary<string, Transform> BoneLookup(Transform[] bones, Transform rootBone)
        {
            var lookup = new Dictionary<string, Transform>();
            if (bones != null)
                foreach (Transform bone in bones)
                    if (bone && !lookup.ContainsKey(bone.name)) lookup[bone.name] = bone;
            if (rootBone && !lookup.ContainsKey(rootBone.name)) lookup[rootBone.name] = rootBone;
            return lookup;
        }

        /// <summary>
        /// Whether <paramref name="candidate"/> is our swapped mesh or derived from it: an Instantiate() copy (BustNormal.Init)
        /// or a copy with blendshapes appended (BlendshapeCreator clones the mesh and appends its shapes).
        /// </summary>
        private static bool IsOurs(Mesh candidate, Mesh swapped)
        {
            if (!candidate || !swapped) return false;
            if (candidate == swapped) return true;
            if (candidate.vertexCount != swapped.vertexCount || candidate.subMeshCount != swapped.subMeshCount) return false;
            if (candidate.blendShapeCount < swapped.blendShapeCount) return false;
            for (int i = 0; i < swapped.blendShapeCount; i++)
                if (candidate.GetBlendShapeName(i) != swapped.GetBlendShapeName(i)) return false;
            return true;
        }

        /// <summary>
        /// Checks the blendshapes of a new mesh against the renderer it is meant for.
        /// The renderer's own shapes are always a leading block of its current list (other plugins append theirs).
        /// </summary>
        /// <param name="renderer">Target renderer, in its current state.</param>
        /// <param name="replacement">The new mesh.</param>
        /// <param name="mode">See <see cref="BlendShapeMode"/>.</param>
        /// <param name="problem">Why the mesh is not acceptable.</param>
        public static bool ValidateBlendShapes(Renderer renderer, SerializedMesh replacement, BlendShapeMode mode, out string problem)
        {
            problem = null;
            Mesh current = GetMesh(renderer);
            int currentCount = current ? current.blendShapeCount : 0;
            int newCount = replacement.BlendShapes.Count;
            int required = GameDrivenBlendShapeCount(renderer);

            switch (mode)
            {
                case BlendShapeMode.Drop:
                    if (newCount > 0)
                    {
                        problem = $"mode is Drop but the new mesh has {newCount} blendshapes";
                        return false;
                    }
                    if (required > 0)
                    {
                        problem = $"the game drives the first {required} blendshapes of this renderer (face expressions), they cannot be dropped";
                        return false;
                    }
                    return true;

                case BlendShapeMode.Preserve:
                    if (newCount < required)
                    {
                        problem = $"the game drives the first {required} blendshapes of this renderer (face expressions), the new mesh only has {newCount}";
                        return false;
                    }
                    if (newCount > currentCount)
                    {
                        problem = $"the new mesh has {newCount} blendshapes, the renderer only {currentCount}; Preserve cannot add shapes";
                        return false;
                    }
                    for (int i = 0; i < newCount; i++)
                    {
                        string expected = current.GetBlendShapeName(i);
                        if (replacement.BlendShapes[i].Name != expected)
                        {
                            problem = $"blendshape {i} of the new mesh is '{replacement.BlendShapes[i].Name}', the renderer has '{expected}' there";
                            return false;
                        }
                    }
                    return true;

                default:
                    problem = $"unknown mode {mode}";
                    return false;
            }
        }

        /// <summary>
        /// How many leading blendshapes of the renderer the game drives by index: the face blendshape controllers
        /// (eyebrows, eyes, mouth) address shapes through FBSTargetInfo.PtnSet (Close/Open indices, -1 = none).
        /// 0 if the renderer is not driven.
        /// </summary>
        public static int GameDrivenBlendShapeCount(Renderer renderer)
        {
            if (!renderer) return 0;
            ChaControl chaCtrl = renderer.GetComponentInParent<ChaControl>();
            FaceBlendShape fbs = chaCtrl ? chaCtrl.fbsCtrl : null;
            if (!fbs) return 0;

            int highest = -1;
            foreach (FBSBase ctrl in new FBSBase[] { fbs.EyebrowCtrl, fbs.EyesCtrl, fbs.MouthCtrl })
            {
                if (ctrl?.FBSTarget == null) continue;
                foreach (FBSTargetInfo target in ctrl.FBSTarget)
                {
                    if (target?.PtnSet == null || target.ObjTarget != renderer.gameObject) continue;
                    foreach (FBSTargetInfo.CloseOpen ptn in target.PtnSet)
                        highest = Mathf.Max(highest, ptn.Close, ptn.Open);
                }
            }
            return highest + 1;
        }

        /// <summary>
        /// Applies all records whose renderer lies below <paramref name="parent"/> (used after something rebuilt part of the hierarchy).
        /// </summary>
        public void ApplyBelow(IEnumerable<MeshSwapRecord> records, Transform parent)
        {
            foreach (MeshSwapRecord record in records)
            {
                Renderer renderer = FindRenderer(record);
                if (!renderer || !renderer.transform.IsChildOf(parent)) continue;
                ApplyResult result = Apply(record);
                if (result != ApplyResult.Applied && result != ApplyResult.AlreadyApplied && result != ApplyResult.InactiveOutfit)
                    AssetImport.Logger.LogWarning($"Mesh swap {record} not applied: {result}");
            }
        }

        internal static Mesh GetMesh(Renderer renderer)
        {
            if (renderer is SkinnedMeshRenderer smr) return smr.sharedMesh;
            if (!renderer) return null;
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            return filter ? filter.sharedMesh : null;
        }
    }
}
