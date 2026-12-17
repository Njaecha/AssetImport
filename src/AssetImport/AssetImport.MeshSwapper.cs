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
            InactiveOwner,
            RendererNotFound,
            MeshDataMissing,
            FingerprintMismatch,
            BoneNotFound,
            UnsupportedRenderer,
            BlendShapesMismatch,
            VertexCountUnchanged,
            Exception
        }

        /// <summary>
        /// State of one swapped renderer. Everything needed later is copied here, so nothing depends on our mesh object
        /// staying alive (another plugin may destroy it after putting its own copy on the renderer).
        /// </summary>
        private class SwapState
        {
            public Mesh Original;
            public int OriginalVertexCount;
            public bool OriginalWasSkinned;
            public Transform[] OriginalBones;
            public Transform OriginalRootBone;
            public Material[] OriginalMaterials;
            public Mesh Swapped;
            public int SwappedVertexCount;
            public string Hash;
        }

        /// <summary>
        /// Keyed by the renderer's GameObject, not the Renderer component: another plugin may replace the component
        /// (BlendshapeCreator converts MeshFilter+MeshRenderer into a SkinnedMeshRenderer), the object stays.
        /// </summary>
        private readonly Dictionary<GameObject, SwapState> _states = new Dictionary<GameObject, SwapState>();

        private readonly Transform _root;

        /// <param name="root">Transform renderer paths are relative to (ChaControl / studio object's transformTarget).</param>
        /// <param name="context">The ChaControl or studio ObjectCtrlInfo this swapper belongs to, passed on in API events.</param>
        public MeshSwapper(Transform root, object context)
        {
            _root = root;
            Context = context;
        }

        public Transform Root => _root;

        /// <summary>The ChaControl or studio ObjectCtrlInfo this swapper belongs to.</summary>
        public object Context { get; }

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
            if (renderer && _states.TryGetValue(renderer.gameObject, out SwapState state)) return state.Original;
            return GetMesh(renderer);
        }

        public bool IsSwapped(Renderer renderer) => renderer && _states.TryGetValue(renderer.gameObject, out SwapState state) && IsOurs(GetMesh(renderer), state);

        /// <summary>
        /// The stored swap mesh applied to the renderer (without anything other plugins did to their copies), or null if it isn't swapped.
        /// Rebuilt from the stored data if our mesh object was destroyed by someone else.
        /// </summary>
        public Mesh GetSwapMesh(Renderer renderer)
        {
            if (!IsSwapped(renderer)) return null;
            SwapState state = _states[renderer.gameObject];
            if (!state.Swapped) state.Swapped = SerializedMesh.FromCache(state.Hash)?.ToMesh();
            return state.Swapped;
        }

        /// <summary>
        /// Applies a swap. Idempotent: a renderer that already shows this swap (or another plugin's copy of it) is left alone.
        /// Raises <see cref="MeshSwapApi.MeshSwapApplied"/> / <see cref="MeshSwapApi.MeshSwapSkipped"/> unless <paramref name="notify"/> is false.
        /// </summary>
        public ApplyResult Apply(MeshSwapRecord record, bool notify = true)
        {
            ApplyResult result;
            try
            {
                result = ApplyInternal(record);
            }
            catch (System.Exception ex)
            {
                AssetImport.Logger.LogError($"Mesh swap {record} failed: {ex}");
                result = ApplyResult.Exception;
            }
            if (!notify) return result;
            switch (result)
            {
                case ApplyResult.Applied:
                    MeshSwapApi.RaiseApplied(Context, FindRenderer(record), record, result);
                    break;
                case ApplyResult.AlreadyApplied:
                case ApplyResult.InactiveOwner:
                case ApplyResult.RendererNotFound: // part not loaded (yet); not worth an event
                    break;
                default:
                    MeshSwapApi.RaiseSkipped(Context, FindRenderer(record), record, result);
                    break;
            }
            return result;
        }

        /// <summary>
        /// Whether the record's owner is currently worn (outfit slot, head, uncensor). Checked before any renderer lookup:
        /// paths repeat across outfit slots, so a record of another outfit would find the current outfit's renderer.
        /// Unknown owners can only be resolved from their renderer and count as active.
        /// </summary>
        public bool IsActive(MeshSwapRecord record) =>
            record.Owner == null || record.Owner is Owner.Unknown || OwnerUtils.IsOwnerActive(_root, record.Owner);

        private ApplyResult ApplyInternal(MeshSwapRecord record)
        {
            PruneDestroyed();
            if (!IsActive(record)) return ApplyResult.InactiveOwner;

            Renderer renderer = FindRenderer(record);
            if (!renderer) return ApplyResult.RendererNotFound;
            GameObject key = renderer.gameObject;

            if (record.Owner is Owner.Unknown || record.Owner == null)
                record.Owner = OwnerUtils.ResolveOwner(_root, renderer.transform);
            if (!OwnerUtils.IsOwnerActive(_root, record.Owner)) return ApplyResult.InactiveOwner;

            if (!(renderer is SkinnedMeshRenderer) && !renderer.GetComponent<MeshFilter>()) return ApplyResult.UnsupportedRenderer;

            Mesh current = GetMesh(renderer);

            // already swapped by us?
            if (_states.TryGetValue(key, out SwapState existing))
            {
                if (IsOurs(current, existing))
                {
                    if (existing.Hash == record.MeshHash) return ApplyResult.AlreadyApplied;
                    Restore(renderer);
                    current = GetMesh(renderer);
                }
                else
                {
                    // the renderer got a different mesh from somewhere else (e.g. item reloaded, uncensor changed); our state is stale
                    Forget(key);
                }
            }

            if (record.Original != null && !record.Original.Matches(current)) return ApplyResult.FingerprintMismatch;

            SerializedMesh data = SerializedMesh.FromCache(record.MeshHash);
            if (data == null) return ApplyResult.MeshDataMissing;
            // ownership of the renderer's mesh is recognised by vertex count, so a swap must change it
            if (current && data.VertexCount == current.vertexCount) return ApplyResult.VertexCountUnchanged;

            var state = new SwapState
            {
                Original = current,
                OriginalVertexCount = current ? current.vertexCount : 0,
                OriginalWasSkinned = renderer is SkinnedMeshRenderer,
                OriginalMaterials = renderer.sharedMaterials,
                SwappedVertexCount = data.VertexCount,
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

            _states[key] = state;
            return ApplyResult.Applied;
        }

        /// <summary>
        /// Restores the renderer the record points to, if it currently shows a swap.
        /// </summary>
        public bool Restore(MeshSwapRecord record)
        {
            if (!IsActive(record)) return false;
            Renderer renderer = FindRenderer(record);
            return renderer && Restore(renderer);
        }

        /// <summary>
        /// Restores the original mesh, bones and materials of a swapped renderer.
        /// Whatever other plugins did to their copy of our mesh is dropped with it; they redo it on the original if they need to.
        /// </summary>
        public bool Restore(Renderer renderer)
        {
            if (!renderer || !_states.TryGetValue(renderer.gameObject, out SwapState state)) return false;
            Forget(renderer.gameObject);

            // only put things back if the renderer still shows our swap (or a copy of it)
            if (!IsOurs(GetMesh(renderer), state)) return true;

            if (renderer is SkinnedMeshRenderer smr)
            {
                smr.sharedMesh = null;
                smr.sharedMesh = state.Original;
                // bones only if the renderer was skinned before; a converted renderer keeps what the converter set up
                if (state.OriginalWasSkinned)
                {
                    smr.bones = state.OriginalBones;
                    smr.rootBone = state.OriginalRootBone;
                }
            }
            else
            {
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                if (filter) filter.sharedMesh = state.Original;
            }
            renderer.sharedMaterials = state.OriginalMaterials;
            return true;
        }

        /// <summary>
        /// Restores every swapped renderer that still exists and forgets the rest.
        /// </summary>
        public void RestoreAll()
        {
            PruneDestroyed();
            foreach (GameObject go in _states.Keys.ToList())
            {
                Renderer renderer = go.GetComponent<Renderer>();
                if (renderer) Restore(renderer);
                else Forget(go);
            }
        }

        /// <summary>
        /// Forgets all state (e.g. the character got rebuilt). Swapped meshes are destroyed, renderers are not touched.
        /// </summary>
        public void Reset()
        {
            foreach (SwapState state in _states.Values) DestroyOurMesh(state);
            _states.Clear();
        }

        private void Forget(GameObject key)
        {
            if (!_states.TryGetValue(key, out SwapState state)) return;
            DestroyOurMesh(state);
            _states.Remove(key);
        }

        private void PruneDestroyed()
        {
            foreach (GameObject dead in _states.Keys.Where(go => !go).ToList())
            {
                DestroyOurMesh(_states[dead]);
                _states.Remove(dead);
            }
        }

        private static void DestroyOurMesh(SwapState state)
        {
            if (state.Swapped) Object.Destroy(state.Swapped);
            state.Swapped = null;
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
        /// Whether the renderer's current mesh is our swap or derived from it. Other plugins may put their own copy of our mesh
        /// on the renderer (BustNormal.Init, BlendshapeCreator, PregnancyPlus clone it and add/replace blendshapes or normals);
        /// only we change the vertex count, so a mesh with our vertex count is ours. A swap always changes the vertex count,
        /// so this cannot be confused with the original.
        /// </summary>
        private static bool IsOurs(Mesh candidate, SwapState state)
        {
            if (!candidate) return false;
            if (state.Swapped && candidate == state.Swapped) return true;
            return candidate.vertexCount == state.SwappedVertexCount && candidate.vertexCount != state.OriginalVertexCount;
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
                if (!IsActive(record)) continue;
                Renderer renderer = FindRenderer(record);
                if (!renderer || !renderer.transform.IsChildOf(parent)) continue;
                ApplyResult result = Apply(record);
                if (result != ApplyResult.Applied && result != ApplyResult.AlreadyApplied && result != ApplyResult.InactiveOwner)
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
