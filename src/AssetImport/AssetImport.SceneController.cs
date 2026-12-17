using System;
using System.Linq;
using System.Collections.Generic;
using UnityEngine;
using IllusionUtility.GetUtility;
using BepInEx.Logging;
using Studio;
using KKAPI.Studio.SaveLoad;
using KKAPI.Utilities;
using ExtensibleSaveFormat;
using MessagePack;
using System.IO;
using System.Xml;
using HSPE;
using MaterialEditorAPI;
using Main = AssetImport.AssetImport;

namespace AssetImport
{
    /// <summary>
    /// SceneController for AssetImport.
    /// Handles save/load and all kinds of reload events for StudioItems.
    /// </summary>
    public class AssetSceneController : SceneCustomFunctionController
    {
        private static readonly Dictionary<int, Asset> LoadedObjects = new Dictionary<int, Asset>();

        /// <summary>Imported items by dicKey (read-only use, e.g. the info window).</summary>
        internal static Dictionary<int, Asset> Assets => LoadedObjects;

        /// <summary>
        /// Mesh swaps on studio objects (not characters, those are handled by <see cref="AssetCharaController"/>), keyed by the object's dicKey.
        /// Renderer paths are relative to the object's guideObject.transformTarget.
        /// </summary>
        internal static readonly Dictionary<int, MeshSwapStore> ItemMeshSwaps = new Dictionary<int, MeshSwapStore>();

        private static readonly Dictionary<int, MeshSwapper> ItemSwappers = new Dictionary<int, MeshSwapper>();

        internal static MeshSwapStore GetMeshSwaps(int dicKey, bool create = false)
        {
            if (ItemMeshSwaps.TryGetValue(dicKey, out MeshSwapStore store)) return store;
            if (!create) return null;
            store = ItemMeshSwaps[dicKey] = new MeshSwapStore();
            store.RecordRemoved += (record, reason) =>
            {
                MeshSwapper swapper = GetSwapper(dicKey);
                Renderer renderer = swapper?.FindRenderer(record);
                // a replaced record's renderer already shows the new swap
                if (reason != MeshSwapRemovalReason.Replaced)
                {
                    try { swapper?.Restore(record); }
                    catch (Exception ex) { Logger.LogError($"Restoring mesh swap {record} failed: {ex}"); }
                }
                MeshSwapApi.RaiseRemoved(swapper?.Context, renderer, record, reason);
            };
            return store;
        }

        /// <summary>
        /// The swapper for a studio object, null if the object doesn't exist (anymore).
        /// </summary>
        internal static MeshSwapper GetSwapper(int dicKey)
        {
            if (!Studio.Studio.Instance.dicObjectCtrl.TryGetValue(dicKey, out ObjectCtrlInfo oci) || oci is OCIChar) return null;
            Transform root = oci.guideObject ? oci.guideObject.transformTarget : null;
            if (!root) return null;
            if (ItemSwappers.TryGetValue(dicKey, out MeshSwapper swapper) && swapper.Root == root) return swapper;
            swapper?.Reset();
            return ItemSwappers[dicKey] = new MeshSwapper(root, oci);
        }

        /// <summary>The swapper of a studio object if it was created already, without creating or resetting it.</summary>
        internal static MeshSwapper ExistingSwapper(int dicKey) => ItemSwappers.TryGetValue(dicKey, out MeshSwapper swapper) ? swapper : null;

        /// <summary>
        /// Applies all mesh swaps of a studio object.
        /// </summary>
        internal static void ApplyItemMeshSwaps(int dicKey)
        {
            MeshSwapStore store = GetMeshSwaps(dicKey);
            if (store == null || store.Count == 0) return;
            MeshSwapper swapper = GetSwapper(dicKey);
            if (swapper == null) return;
            foreach (MeshSwapRecord swap in store.Records)
            {
                MeshSwapper.ApplyResult result = swapper.Apply(swap);
                if (result == MeshSwapper.ApplyResult.Applied) Logger.LogDebug($"Mesh swap applied on object {dicKey}: {swap}");
                else if (result != MeshSwapper.ApplyResult.AlreadyApplied) Logger.LogWarning($"Mesh swap {swap} on object {dicKey} not applied: {result}");
            }
        }

        /// <summary>
        /// Swaps the mesh of one renderer on a studio object and stores the swap.
        /// Replaces an earlier swap on the same renderer. If applying fails, nothing is stored and the earlier swap stays.
        /// </summary>
        internal static MeshSwapper.ApplyResult SetMeshSwap(ObjectCtrlInfo oci, Renderer renderer, SerializedMesh mesh, BlendShapeMode blendShapeMode, string ownerGuid, byte[] extraData,
            out MeshSwapRecord record, out string error)
        {
            record = null;
            error = null;
            int dicKey = oci.objectInfo.dicKey;
            MeshSwapper swapper = GetSwapper(dicKey);
            string path = swapper != null && renderer ? renderer.transform.GetPathFrom(swapper.Root) : null;
            if (path == null)
            {
                error = "the renderer is not part of this studio object";
                return MeshSwapper.ApplyResult.RendererNotFound;
            }

            if (!MeshSwapper.ValidateBlendShapes(renderer, mesh, blendShapeMode, out error))
            {
                Logger.LogWarning($"Mesh swap on {path} rejected: {error}");
                return MeshSwapper.ApplyResult.BlendShapesMismatch;
            }

            Mesh original = swapper.GetOriginalMesh(renderer);

            if (original && original.vertexCount == mesh.VertexCount)
            {
                error = "the new mesh has the same vertex count as the original; changes that keep the vertex count belong in a blendshape (BlendshapeCreator), not a mesh swap";
                Logger.LogWarning($"Mesh swap on {path} rejected: {error}");
                return MeshSwapper.ApplyResult.VertexCountUnchanged;
            }
            record = new MeshSwapRecord
            {
                Owner = new Owner.ItemOrBodyOrDefault(),
                RendererPath = path,
                MeshHash = mesh.ToCache(),
                Original = original ? MeshFingerprint.Of(original) : null,
                OwnerGuid = ownerGuid,
                ExtraData = extraData
            };

            MeshSwapStore store = GetMeshSwaps(dicKey, true);
            MeshSwapRecord previous = store.Find(path, record.Owner);
            MeshSwapper.ApplyResult result = swapper.Apply(record, notify: false);
            if (result != MeshSwapper.ApplyResult.Applied && result != MeshSwapper.ApplyResult.AlreadyApplied)
            {
                error = $"the swap could not be applied: {result}";
                record = null;
                // applying may have taken the earlier swap off the renderer before failing
                if (previous != null)
                {
                    MeshSwapper.ApplyResult restored = swapper.Apply(previous, notify: false);
                    if (restored != MeshSwapper.ApplyResult.Applied && restored != MeshSwapper.ApplyResult.AlreadyApplied)
                        Logger.LogWarning($"Mesh swap {previous} could not be put back after a failed replacement: {restored}");
                }
                return result;
            }

            store.Set(record);
            MeshSwapApi.RaiseApplied(swapper.Context, renderer, record, result);
            return result;
        }

        /// <summary>
        /// Removes the swap on a renderer of a studio object and restores its original mesh.
        /// </summary>
        internal static bool RemoveMeshSwap(ObjectCtrlInfo oci, Renderer renderer)
        {
            MeshSwapStore store = GetMeshSwaps(oci.objectInfo.dicKey);
            MeshSwapper swapper = GetSwapper(oci.objectInfo.dicKey);
            if (store == null || swapper == null || !renderer) return false;
            string path = renderer.transform.GetPathFrom(swapper.Root);
            return store.Remove(r => r.RendererPath == path, MeshSwapRemovalReason.Removed) > 0;
        }

        private static readonly ManualLogSource Logger = Main.Logger;

        internal string SceneName = "";

        public string GetDumpPath()
        {
            string c = SceneName.Replace(".png", "");
            if (!Directory.Exists($"./UserData/AssetImport/{c}"))
            {
                Directory.CreateDirectory($"./UserData/AssetImport/{c}");
            }
            return $"./UserData/AssetImport/{c}/";
        }

        protected override void OnSceneLoad(SceneOperationKind operation, ReadOnlyDictionary<int, ObjectCtrlInfo> loadedItems)
        {
            // on scene load is not handeled here, because I hook Material Editor to guarantee loading before ME
        }

        protected override void OnSceneSave()
        {
            Dictionary<int, List<MeshSwapRecord>> swaps = ItemMeshSwaps
                .Where(kvp => kvp.Value.Count > 0)
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Records.ToList());

            if (LoadedObjects.Count == 0 && swaps.Count == 0)
            {
                SetExtendedData(null);
                return;
            }
            PluginData data = new PluginData();
            var assets = LoadedObjects.Values.ToList();

            IEnumerable<string> fileHashes = assets.Select(asset => asset.SourceFile)
                .Concat(swaps.Values.SelectMany(list => list).Select(swap => swap.MeshHash));

            data.data.Add("Version", AssetDataSerializer.CurrentVersion);
            data.data.Add("Files", MessagePackSerializer.Serialize(AssetDataSerializer.CollectFiles(fileHashes)));
            data.data.Add("Assets", MessagePackSerializer.Serialize(assets));
            if (swaps.Count > 0)
                data.data.Add("ItemMeshSwaps", MessagePackSerializer.Serialize(swaps));

            SetExtendedData(data);
        }

        

        private void Start()
        {
            Main.asc = this;
        }


        internal void LoadScene(SceneOperationKind operation, ReadOnlyDictionary<int, ObjectCtrlInfo> loadedItems)
        {
            Logger.LogDebug("Scene Load started");
            PluginData data = GetExtendedData();
            if (operation == SceneOperationKind.Clear || operation == SceneOperationKind.Load)
            {
                LoadedObjects.Clear();
                ItemMeshSwaps.Clear();
                foreach (MeshSwapper swapper in ItemSwappers.Values) swapper.Reset();
                ItemSwappers.Clear();
            }
            if (data == null || operation == SceneOperationKind.Clear) return;

            byte version = AssetDataSerializer.GetVersion(data);

            if (AssetDataSerializer.IsSupportedVersion(version))
            {
                // keeps track of the hashes for files from this load; only used for v2 -> v3 conversion
                var filenameToHash = new Dictionary<string, string>();

                if (!AssetDataSerializer.LoadFilesToCache(data, "Files", version, filenameToHash)) return;

                LoadItemMeshSwaps(data, loadedItems);

                List<Asset> assets = AssetDataSerializer.ReadAssets(data, "Assets", version, filenameToHash);
                if (assets == null) return;

                foreach (Asset asset in assets)
                {
                    try
                    {
                        ObjectCtrlInfo newOCI = loadedItems[asset.Identifier];

                        asset.Identifier = ((OCIItem)newOCI).itemInfo.dicKey;

                        LoadedObjects[((OCIItem)newOCI).itemInfo.dicKey] = asset;

                        if (Main.dumpAssets.Value)
                        {
                            File.WriteAllBytes(Path.Combine(GetDumpPath(), RamCacheUtility.GetFileName(asset.SourceFile)), RamCacheUtility.GetFileBlob(asset.SourceFile));
                        }

                        Import import = global::AssetImport.Import.FromAsset(asset, Instantiate(((OCIItem)newOCI).objectItem.GetComponentInChildren<MeshRenderer>().material));
                        if (import == null) continue;
                        LoadProcess loadProcess = new LoadProcess(
                            ((OCIItem)newOCI).objectItem,
                            (OCIItem)newOCI,
                            import,
                            asset.ScaleVector,
                            operation == SceneOperationKind.Load ? LoadProcess.LoadProcessKind.Load : LoadProcess.LoadProcessKind.Import);

                        FinishLoadProcess(loadProcess);
                    }
                    catch (Exception e)
                    {
                        Logger.LogError("Error creating asset: " + e.Message);
                    }
                }
            }
            
            // mesh swaps last, they may target renderers of imported assets
            foreach (ObjectCtrlInfo oci in loadedItems.Values)
                if (oci?.objectInfo != null) ApplyItemMeshSwaps(oci.objectInfo.dicKey);

            ForceKKPEreload();
        }

        /// <summary>
        /// Reads the item mesh swaps and moves them from the dicKeys they were saved with to the dicKeys of the loaded objects.
        /// </summary>
        private void LoadItemMeshSwaps(PluginData data, ReadOnlyDictionary<int, ObjectCtrlInfo> loadedItems)
        {
            if (!data.data.TryGetValue("ItemMeshSwaps", out object serialized) || serialized == null) return;
            Dictionary<int, List<MeshSwapRecord>> saved;
            try
            {
                saved = MessagePackSerializer.Deserialize<Dictionary<int, List<MeshSwapRecord>>>((byte[])serialized);
            }
            catch (Exception ex)
            {
                Logger.LogError($"Could not read item mesh swaps: {ex.Message}");
                return;
            }

            foreach (KeyValuePair<int, List<MeshSwapRecord>> entry in saved)
            {
                if (!loadedItems.TryGetValue(entry.Key, out ObjectCtrlInfo oci) || oci is OCIChar)
                {
                    Logger.LogWarning($"Mesh swaps for object {entry.Key} found no matching loaded object, discarding {entry.Value.Count} swap(s).");
                    continue;
                }
                MeshSwapStore store = GetMeshSwaps(oci.objectInfo.dicKey, true);
                entry.Value.ForEach(swap => store.AddIfAbsent(swap));
            }
        }

        private void ForceKKPEreload()
        {
            try
            {
                PluginData data = ExtendedSave.GetSceneExtendedDataById("kkpe");
                if (data == null)
                    return;
                XmlDocument doc = new XmlDocument();
                doc.LoadXml((string)data.data["sceneInfo"]);
                XmlNode node = doc.FirstChild;
                Singleton<HSPE.MainWindow>.Instance.ExternalLoadScene(node);
            }
            catch (Exception e)
            {
                Logger.LogWarning("Forcing KKPE reload failed: "+ e.Message);
            }
        }

        protected override void OnObjectDeleted(ObjectCtrlInfo oci)
        {
            if (oci?.objectInfo != null)
            {
                ItemMeshSwaps.Remove(oci.objectInfo.dicKey);
                if (ItemSwappers.TryGetValue(oci.objectInfo.dicKey, out MeshSwapper swapper)) swapper.Reset();
                ItemSwappers.Remove(oci.objectInfo.dicKey);
            }
            if (!(oci is OCIItem item)) return;
            if (LoadedObjects.ContainsKey(item.itemInfo.dicKey))
            {
                LoadedObjects.Remove(item.itemInfo.dicKey);
            }
        }

        internal void ObjectsCopied(ReadOnlyDictionary<int, ObjectCtrlInfo> copiedItems)
        {
            Dictionary<int, ObjectCtrlInfo> sceneObjects = Studio.Studio.Instance.dicObjectCtrl;
            foreach(int id in copiedItems.Keys)
            {
                // mesh swaps: copy the records to the new object
                if (!(copiedItems[id] is OCIChar) && sceneObjects.TryGetValue(id, out ObjectCtrlInfo source)
                    && GetMeshSwaps(source.objectInfo.dicKey) is MeshSwapStore sourceSwaps && sourceSwaps.Count > 0)
                {
                    MeshSwapStore copy = GetMeshSwaps(copiedItems[id].objectInfo.dicKey, true);
                    foreach (MeshSwapRecord swap in sourceSwaps.Records) copy.Set(swap.CloneFor(swap.Owner));
                }

                if (!(copiedItems[id] is OCIItem)) continue;
                OCIItem newItem = (OCIItem)copiedItems[id];
                OCIItem oldItem = (OCIItem)sceneObjects[id];
                if (!LoadedObjects.TryGetValue(oldItem.itemInfo.dicKey, out Asset oldAsset)) continue;

                if (Main.dumpAssets.Value)
                {
                    File.WriteAllBytes(Path.Combine(GetDumpPath(), RamCacheUtility.GetFileName(oldAsset.SourceFile)), RamCacheUtility.GetFileBlob(oldAsset.SourceFile));
                }

                Import import = global::AssetImport.Import.FromAsset(oldAsset, Instantiate(newItem.objectItem.GetComponentInChildren<MeshRenderer>().material));
                if (import == null) continue;
                LoadProcess newLp = new LoadProcess(newItem.objectItem, newItem, import, oldAsset.ScaleVector, LoadProcess.LoadProcessKind.Copy);
                FinishLoadProcess(newLp);
            }

            foreach (ObjectCtrlInfo copied in copiedItems.Values)
                if (copied?.objectInfo != null) ApplyItemMeshSwaps(copied.objectInfo.dicKey);
        }


        /// <summary>
        /// 
        /// </summary>
        /// <param name="path"></param>
        /// <param name="scale"></param>
        /// <param name="armature"></param>
        /// <param name="perRendererMaterials"></param>
        /// <param name="loadBlendshapes"></param>
        /// <returns></returns>
        public void Import(string path, Vector3 scale, bool armature, bool perRendererMaterials, bool loadBlendshapes)
        {
            // unify path structure
            path = path.Replace("\"", "");
            path = path.Replace("\\", "/");

            if (!(File.Exists(path)))
            {
                Logger.LogMessage($"File {path} does not exist");
                return;
            }
            
            // add a sphere
            OCIItem ociitem = AddObjectItem.Add(0, 0, 0);
            ociitem.objectItem.SetActive(false);
            ociitem.itemInfo.bones.Clear();

            Logger.LogInfo($"Importing [{path}] started...");

            GameObject baseGameObject = ociitem.objectItem;

            // grab a copy of the sphere's material to create the materials for the imported objects from
            Material baseMaterial = Instantiate(baseGameObject.GetComponentInChildren<MeshRenderer>().material);

            string hash = RamCacheUtility.ToCache(path);

            if (Main.dumpAssets.Value)
            {
                File.WriteAllBytes(Path.Combine(GetDumpPath(), Path.GetFileName(path)), RamCacheUtility.GetFileBlob(hash));
            }

            Import import = new Import(
                hash,
                armature, 
                baseMaterial, 
                perRendererMaterials,
                loadBlendshapes,
                Path.GetDirectoryName(path)
            );
            import.Load();
            if (!import.IsLoaded) return;

            // preimport phase
            Main.currentLoadProcess = new LoadProcess(baseGameObject, ociitem, import, scale, LoadProcess.LoadProcessKind.Normal);
            AssetUI.ArmatureMode = Main.currentLoadProcess.Import.HasBones;
            AssetUI.CommonPathText = import.CommonPath;
            AssetUI.PreloadUI = true;

            DynamicBoneCollider[] colliders = Resources.FindObjectsOfTypeAll<DynamicBoneCollider>();
            foreach(DynamicBoneCollider collider in colliders)
            {
                Logger.LogInfo(collider.gameObject.name);
            }
        }

        /// <summary>
        /// Second part of the import, after preload option have been set.
        /// </summary>
        /// <param name="loadProcess"></param>
        /// <returns></returns>
        internal OCIItem FinishLoadProcess(LoadProcess loadProcess)
        {
            AssetUI.PreloadUI = false;
            Import import = loadProcess.Import;
            GameObject loadProcessBase = loadProcess.BaseGameObject;
            if (!(loadProcess.Component is OCIItem ociitem)) return null;

            // destroy normal sub-object
            DestroyImmediate(loadProcessBase.transform.Find("item_O_Sphere").gameObject);
            ociitem.listBones.ForEach(info => Destroy(info.guideObject.gameObject));
            ociitem.listBones.Clear();

            // set imported gameObject as child of base
            GameObject importGameObject = import.GameObject;
            import.AttachTo(loadProcessBase.transform, loadProcess.Scale);
            if (!ociitem.visible) loadProcess.Import.Renderers.ForEach(rend => rend.enabled = false);

            // ==== OCIItem ====

            ociitem.arrayRender = import.Renderers.ToArray();

            ociitem.objectItem.SetActive(true);

            // ==== components ====

            // ItemComponent
            ItemComponent itemComponent = loadProcessBase.GetComponent<ItemComponent>();
            itemComponent.rendNormal = import.Renderers.ToArray();
            itemComponent.rendAlpha = Array.Empty<Renderer>(); // remove alpha renderer that is on the sphere by default

            // ItemFKCtrl
            ItemFKCtrl itemFKCtrl = loadProcessBase.GetComponent<ItemFKCtrl>();
            itemFKCtrl.listBones.Clear();
            if (!import.HasBones)
            {
                itemFKCtrl.count = 0;
                itemFKCtrl.listBones = new List<ItemFKCtrl.TargetInfo>();
                ociitem.dynamicBones = Array.Empty<DynamicBone>();
                ociitem.listBones = new List<OCIChar.BoneInfo>();

            }
            else
            {
                itemFKCtrl.count = import.Bones.Count;
                ociitem.listBones = new List<OCIChar.BoneInfo>();
                foreach (Transform bone in import.Bones)
                {
                    GameObject go = importGameObject.transform.FindLoop(bone.name);
                    if (!go) continue;
                    var isNew = false;
                    if (!ociitem.itemInfo.bones.TryGetValue(bone.name, out OIBoneInfo oiboneInfo))
                    {
                        oiboneInfo = new OIBoneInfo(Studio.Studio.GetNewIndex());
                        ociitem.itemInfo.bones.Add(bone.name, oiboneInfo);
                        isNew = true;
                    }
                    GuideObject guideObject = Singleton<GuideObjectManager>.Instance.Add(go.transform, oiboneInfo.dicKey);
                    guideObject.enablePos = false;
                    guideObject.enableScale = false;
                    guideObject.enableMaluti = false;
                    guideObject.calcScale = false;
                    guideObject.scaleRate = 0.5f;
                    guideObject.scaleRot = 0.025f;
                    guideObject.scaleSelect = 0.05f;
                    guideObject.parentGuide = ociitem.guideObject;
                    ociitem.listBones.Add(new OCIChar.BoneInfo(guideObject, oiboneInfo, -1));
                    guideObject.SetActive(false, true);
                    ItemFKCtrl.TargetInfo info = new ItemFKCtrl.TargetInfo(go, oiboneInfo.changeAmount, isNew)
                        {
                            baseRot = bone.localEulerAngles,
                            changeAmount =
                            {
                                defRot = bone.localEulerAngles,
                                isDefRot = true
                            }
                        };
                    itemFKCtrl.listBones.Add(info);
                }
                ociitem.dynamicBones = Array.Empty<DynamicBone>();
                ociitem.ActiveFK(ociitem.isFK);

                // dynamic bones
                var dBones = new List<DynamicBone>();
                foreach (BoneNode node in import.BoneNodes)
                {
                    if (!node.IsDynamicRoot) continue;
                    DynamicBone dBone = loadProcessBase.AddComponent<DynamicBone>();
                    dBone.enabled = false;
                    dBone.m_Root = node.GameObject.transform;
                    dBone.m_notRolls = new List<Transform>();
                    dBone.m_Colliders = new List<DynamicBoneCollider>();
                    dBones.Add(dBone);
                }
                if (dBones.Count > 0)
                {
                    ociitem.dynamicBones = dBones.ToArray();
                    ociitem.ActiveDynamicBone(true);
                    DestroyImmediate(loadProcessBase.GetComponent<PoseController>());
                    loadProcessBase.AddComponent<PoseController>();

                    Logger.LogDebug($"Activated {ociitem.dynamicBones.Length} dynamic bone chains on {loadProcess.Import.SourceFileName}");
                }

            }

            // ==== finish ====

            if (loadProcess.Kind == LoadProcess.LoadProcessKind.Normal)
            {
                import.ForEachSelectedTexture((material, prop, data) =>
                    Singleton<KK_Plugins.MaterialEditor.SceneController>.Instance.SetMaterialTexture(ociitem.itemInfo.dicKey, material, prop, data));
            }

            ociitem.treeNodeObject.textName = loadProcess.Import.SourceFileName;

            if (loadProcess.Kind == LoadProcess.LoadProcessKind.Normal || loadProcess.Kind == LoadProcess.LoadProcessKind.Copy)
            {
                if (SceneName == null) SceneName = "";
                LoadedObjects[ociitem.itemInfo.dicKey] = Asset.FromLoadProcess(loadProcess, ociitem.itemInfo.dicKey);
            }

            Logger.LogInfo($"Asset [{loadProcess.Import.SourceFileName}] was loaded successfully");

            return ociitem;
        }
    }
}
