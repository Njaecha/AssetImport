using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace AssetImport
{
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

        public bool IsSwapped(Renderer renderer) => renderer && _states.TryGetValue(renderer, out SwapState state) && GetMesh(renderer) == state.Swapped;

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
            SwapState adopted = null;

            // already swapped by us?
            if (_states.TryGetValue(renderer, out SwapState existing))
            {
                if (current == existing.Swapped)
                {
                    if (existing.Hash == record.MeshHash) return ApplyResult.AlreadyApplied;
                    Restore(renderer);
                    current = GetMesh(renderer);
                }
                else if (IsCopyOf(current, existing.Swapped))
                {
                    // someone instantiated our mesh and put the copy on the renderer (BustNormal.Init does this);
                    // it is still our swap, keep the original from before and swap again with a fresh instance
                    Object.Destroy(existing.Swapped);
                    _states.Remove(renderer);
                    adopted = existing;
                }
                else
                {
                    // the renderer got a different mesh from somewhere else (e.g. item reloaded); our state is stale
                    Object.Destroy(existing.Swapped);
                    _states.Remove(renderer);
                }
            }

            Mesh original = adopted != null ? adopted.Original : current;
            if (record.Original != null && !record.Original.Matches(original)) return ApplyResult.FingerprintMismatch;

            SerializedMesh data = SerializedMesh.FromCache(record.MeshHash);
            if (data == null) return ApplyResult.MeshDataMissing;

            var state = new SwapState
            {
                Original = original,
                OriginalMaterials = adopted != null ? adopted.OriginalMaterials : renderer.sharedMaterials,
                Hash = record.MeshHash
            };

            // bones: map the stored bone names onto the renderer's existing bones
            Transform[] newBones = null;
            if (renderer is SkinnedMeshRenderer smr)
            {
                state.OriginalBones = adopted != null ? adopted.OriginalBones : smr.bones;
                state.OriginalRootBone = adopted != null ? adopted.OriginalRootBone : smr.rootBone;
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
            Mesh current = GetMesh(renderer);
            if (current == state.Swapped || IsCopyOf(current, state.Swapped))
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
        /// Whether <paramref name="candidate"/> looks like an Instantiate() copy of <paramref name="mesh"/>.
        /// </summary>
        private static bool IsCopyOf(Mesh candidate, Mesh mesh)
        {
            return candidate && mesh && candidate != mesh
                   && candidate.vertexCount == mesh.vertexCount
                   && candidate.subMeshCount == mesh.subMeshCount
                   && candidate.blendShapeCount == mesh.blendShapeCount
                   && candidate.name.Replace("(Clone)", "").Trim() == mesh.name.Replace("(Clone)", "").Trim();
        }

        /// <summary>
        /// Whether <paramref name="replacement"/> keeps all blendshapes of <paramref name="original"/> by name at the same indices.
        /// The game drives face/body expressions by blendshape index (FBSTargetInfo.PtnSet), so body and head swaps must keep them.
        /// Additional blendshapes after the original ones are allowed.
        /// </summary>
        public static bool KeepsBlendShapes(Mesh original, SerializedMesh replacement, out string problem)
        {
            problem = null;
            if (!original) return true;
            int count = original.blendShapeCount;
            if (replacement.BlendShapes.Count < count)
            {
                problem = $"original has {count} blendshapes, replacement only {replacement.BlendShapes.Count}";
                return false;
            }
            for (int i = 0; i < count; i++)
            {
                string name = original.GetBlendShapeName(i);
                if (replacement.BlendShapes[i].Name != name)
                {
                    problem = $"blendshape {i} is '{replacement.BlendShapes[i].Name}' but the original has '{name}' there";
                    return false;
                }
            }
            return true;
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
