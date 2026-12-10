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
            UnsupportedRenderer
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

            // already swapped by us?
            if (_states.TryGetValue(renderer, out SwapState existing))
            {
                if (GetMesh(renderer) == existing.Swapped)
                {
                    if (existing.Hash == record.MeshHash) return ApplyResult.AlreadyApplied;
                    Restore(renderer);
                }
                else
                {
                    // the renderer got a new mesh from somewhere else (e.g. item reloaded); our state is stale
                    Object.Destroy(existing.Swapped);
                    _states.Remove(renderer);
                }
            }

            Mesh current = GetMesh(renderer);
            if (record.Original != null && !record.Original.Matches(current)) return ApplyResult.FingerprintMismatch;

            SerializedMesh data = SerializedMesh.FromCache(record.MeshHash);
            if (data == null) return ApplyResult.MeshDataMissing;

            var state = new SwapState
            {
                Original = current,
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
                    Dictionary<string, Transform> available = BoneLookup(smr);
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
                if (data.RootBoneName != null && BoneLookup(skinned).TryGetValue(data.RootBoneName, out Transform root))
                    skinned.rootBone = root;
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

            // only put things back if nobody replaced our mesh in the meantime
            if (GetMesh(renderer) == state.Swapped)
            {
                if (renderer is SkinnedMeshRenderer smr)
                {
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

        private Dictionary<string, Transform> BoneLookup(SkinnedMeshRenderer smr)
        {
            var lookup = new Dictionary<string, Transform>();
            // the renderer's own bones (the original ones if it is swapped already) and its root bone
            Transform[] bones = _states.TryGetValue(smr, out SwapState state) ? state.OriginalBones : smr.bones;
            foreach (Transform bone in bones)
                if (bone && !lookup.ContainsKey(bone.name)) lookup[bone.name] = bone;
            if (smr.rootBone && !lookup.ContainsKey(smr.rootBone.name)) lookup[smr.rootBone.name] = smr.rootBone;
            return lookup;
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
