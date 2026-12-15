using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.UI;
using IllusionUtility.GetUtility;
using BepInEx.Logging;
using KKAPI;
using KKAPI.Chara;
using ExtensibleSaveFormat;
using MessagePack;
using System.IO;
using Main = AssetImport.AssetImport;
using System.Collections;
using System.Text.RegularExpressions;
using BepInEx.Bootstrap;
using KKABMX.Core;
using HSPE;

namespace AssetImport
{
    /// <summary>
    /// CharacterController for AssetImport.
    /// Handles save/load and all kinds of reload events for Accessories.
    /// </summary>
    class AssetCharaController : CharaCustomFunctionController
    {
        private readonly Dictionary<int, Dictionary<int, Asset>> loadedObjects = new Dictionary<int, Dictionary<int, Asset>>();

        /// <summary>Imported accessories by outfit slot and accessory slot (read-only use, e.g. the info window).</summary>
        internal Dictionary<int, Dictionary<int, Asset>> LoadedObjects => loadedObjects;

        /// <summary>
        /// Renderers on this character whose mesh was swapped through the API.
        /// </summary>
        internal readonly MeshSwapStore MeshSwaps = new MeshSwapStore();

        private MeshSwapper _swapper;

        /// <summary>The swapper if it was created already, without creating it.</summary>
        internal MeshSwapper ExistingSwapper => _swapper;

        /// <summary>
        /// Applies/restores <see cref="MeshSwaps"/> on this character's renderers.
        /// </summary>
        internal MeshSwapper Swapper
        {
            get
            {
                if (_swapper != null) return _swapper;
                _swapper = new MeshSwapper(ChaControl.transform, ChaControl);
                // whenever a record goes away (replaced, item changed, outfit overwritten), undo it on the renderer
                MeshSwaps.RecordRemoved += (record, reason) =>
                {
                    Renderer renderer = _swapper.IsActive(record) ? _swapper.FindRenderer(record) : null;
                    // a replaced record's renderer already shows the new swap
                    if (reason != MeshSwapRemovalReason.Replaced)
                    {
                        try { _swapper.Restore(record); }
                        catch (Exception ex) { Logger.LogError($"Restoring mesh swap {record} failed: {ex}"); }
                    }
                    MeshSwapApi.RaiseRemoved(ChaControl, renderer, record, reason);
                };
                return _swapper;
            }
        }
        
        private readonly ManualLogSource Logger = Main.Logger;

        internal readonly Dictionary<int, string> CoordinateCardNames = new Dictionary<int, string>();
        internal string CharacterCardName { get => ChaControl.chaFile.charaFileName.IsNullOrEmpty() ? "MakerDefault" : ChaControl.chaFile.charaFileName; }

        private bool _hasBeenLoadedAlready;

        // used to transfer plugin data from Coordinate Load Options temp character to the real characters.
        private static PluginData cloTransferPluginData;

        private static IEnumerator RemoveCloTransferPluginData()
        {
            yield return null;
            yield return null;
            cloTransferPluginData = null;
        }

        private IEnumerator ResetLoadedAlready()
        {
            yield return null;
            yield return null;
            yield return null;
            yield return null;
            yield return null;
            yield return null;
            yield return null;
            _hasBeenLoadedAlready = false;
        }

        protected override void Start()
        {
            base.Start();
        }

        public string GetDumpPath()
        {
            return GetDumpPath(ChaControl.fileStatus.coordinateType);
        }

        public string GetDumpPath(int clothingSlot)
        {
            string cha = Regex.Replace(CharacterCardName, @"[^a-zA-Z0-9\-_]", "",RegexOptions.Compiled);
            var c = $"{cha}/{clothingSlot}";
            if (CoordinateCardNames.TryGetValue(clothingSlot, out string cardName)) c = cardName;

            if (!Directory.Exists($"./UserData/AssetImport/Cache/{c}"))
            {
                Directory.CreateDirectory($"./UserData/AssetImport/Cache/{c}");
            }
            return $"./UserData/AssetImport/Cache/{c}/";
        }

        // accessory events

        internal void AccessoryChangeEvent(int slot)
        {
            MeshSwaps.RemoveAccessory(ChaControl.fileStatus.coordinateType, slot, MeshSwapRemovalReason.ItemChanged);
            if (!loadedObjects.ContainsKey(ChaControl.fileStatus.coordinateType)) return;
            if (loadedObjects[ChaControl.fileStatus.coordinateType].ContainsKey(slot))
            {
                loadedObjects[ChaControl.fileStatus.coordinateType].Remove(slot);
            }
        }

        internal void AccessoryTransferedEvent(int source, int destination)
        {
            int cSet = ChaControl.fileStatus.coordinateType;
            StartCoroutine(TransferMeshSwapsDelayed(cSet, source, destination));
            if (!loadedObjects.ContainsKey(cSet)) return;
            Logger.LogDebug("Accessory Transfer Event");
            if (loadedObjects[cSet].ContainsKey(source))
            {
                Asset asset = new Asset
                {
                    SourceFile = loadedObjects[cSet][source].SourceFile,
                    DynamicBoneIndices = loadedObjects[cSet][source].DynamicBoneIndices,
                    Identifier = destination,
                    Scale = loadedObjects[cSet][source].Scale,
                    HasBones = loadedObjects[cSet][source].HasBones,
                    PerRendererMaterials = loadedObjects[cSet][source].PerRendererMaterials
                };
                loadedObjects[cSet][destination] = asset;
                Logger.LogDebug($"Source slot {source} --> Destination slot {destination}");
            }
            else if (loadedObjects[cSet].ContainsKey(destination))
            {
                loadedObjects[cSet].Remove(destination);
            }
        }

        private IEnumerator TransferMeshSwapsDelayed(int cSet, int source, int destination)
        {
            // wait one frame for the destination accessory to be created, its path is needed
            yield return null;
            string sourcePrefix = ChaControl.GetAccessoryComponent(source)?.transform.GetPathFrom(ChaControl.transform);
            string destinationPrefix = ChaControl.GetAccessoryComponent(destination)?.transform.GetPathFrom(ChaControl.transform);
            MeshSwaps.TransferAccessory(cSet, source, destination, sourcePrefix, destinationPrefix);
        }

        internal void AccessoryCopiedEvent(int source, int destination, IEnumerable<int> slots)
        {
            MeshSwaps.CopyAccessories(source, destination, slots.ToList());
            if (!loadedObjects.ContainsKey(source))
            {
                if (!loadedObjects.ContainsKey(destination)) return;
                foreach(int slot in slots)
                {
                    if (loadedObjects[destination].ContainsKey(slot))
                    {
                        loadedObjects[destination].Remove(slot);
                    }
                }
                return;
            }
            if (!loadedObjects.ContainsKey(destination))
            {
                loadedObjects[destination] = new Dictionary<int, Asset>();
            }
            foreach(int slot in slots)
            {
                if (loadedObjects[source].ContainsKey(slot))
                {
                    Asset asset = new Asset();
                    asset.SourceFile = loadedObjects[source][slot].SourceFile;
                    asset.DynamicBoneIndices = loadedObjects[source][slot].DynamicBoneIndices;
                    asset.Identifier = slot;
                    asset.Scale = loadedObjects[source][slot].Scale;
                    asset.HasBones = loadedObjects[source][slot].HasBones;
                    asset.PerRendererMaterials = loadedObjects[source][slot].PerRendererMaterials;
                    loadedObjects[destination][slot] = asset;
                    Logger.LogDebug($"Source: Type {source}, Slot {slot} --> Destination: Type {destination}");
                }
                else if (loadedObjects[destination].ContainsKey(slot))
                {
                    loadedObjects[destination].Remove(slot);
                }
            }
        }

        // clothing events (hooked through MaterialEditor, see Hooks)

        internal void ClothingCopiedEvent(int source, int destination, List<int> kinds)
        {
            MeshSwaps.CopyClothing(source, destination, kinds);
        }

        internal void ClothingChangedEvent(int kind)
        {
            MeshSwaps.RemoveClothing(ChaControl.fileStatus.coordinateType, kind, MeshSwapRemovalReason.ItemChanged);
        }

        protected override void OnCardBeingSaved(GameMode currentGameMode)
        {
            PluginData data = new PluginData();

            var allAssets = loadedObjects.Values.SelectMany(slots => slots.Values).ToList();
            foreach (int cSet in loadedObjects.Keys)
            {
                data.data.Add($"Assets{cSet}", MessagePackSerializer.Serialize(loadedObjects[cSet].Values.ToList()));
            }

            if (MeshSwaps.Count > 0)
                data.data.Add("MeshSwaps", MessagePackSerializer.Serialize(MeshSwaps.Records.ToList()));

            IEnumerable<string> fileHashes = allAssets.Select(asset => asset.SourceFile)
                .Concat(MeshSwaps.Records.Select(swap => swap.MeshHash));
            data.data.Add("Files", MessagePackSerializer.Serialize(AssetDataSerializer.CollectFiles(fileHashes)));
            data.data.Add("Version", AssetDataSerializer.CurrentVersion);

            SetExtendedData(data);
            Logger.LogDebug("Set Extended data");
        }

        internal void LoadCharacter(GameMode currentGameMode, bool MaintainState)
        {
            Logger.LogDebug($"Character Load Started {ChaControl.fileParam.fullname}");
            loadedObjects.Clear();
            Swapper.RestoreAll();
            MeshSwaps.Clear();
            if (currentGameMode == GameMode.Maker)
            {
                RamCacheUtility.ClearCache();
                GameObject toggleObject = GameObject.Find("CustomScene/CustomRoot/FrontUIGroup/CustomUIGroup/CvsMenuTree/06_SystemTop/charaFileControl/charaFileWindow/WinRect/CharaLoad/Select/tglItem05");
                if (toggleObject && toggleObject.GetComponent<Toggle>())
                {
                    if (!toggleObject.GetComponent<Toggle>().isOn) return;
                }
            }
            PluginData data = GetExtendedData();
            if (data == null) return;
            byte version = AssetDataSerializer.GetVersion(data);
            if (!AssetDataSerializer.IsSupportedVersion(version)) return;

            // v3 stores all files once for the whole card
            if (version == 3 && !AssetDataSerializer.LoadFilesToCache(data, "Files", version, null)) return;

            foreach (MeshSwapRecord swap in AssetDataSerializer.ReadMeshSwaps(data))
                MeshSwaps.AddIfAbsent(swap);

            for (int cSet = 0; cSet < ChaControl.chaFile.coordinate.Length; cSet++)
            {
                // keeps track of the hashes for files from this load; only used for v2 -> v3 conversion
                var filenameToHash = new Dictionary<string, string>();

                // v2 stores files per outfit slot
                if (version == 2 && !AssetDataSerializer.LoadFilesToCache(data, $"Files{cSet}", version, filenameToHash)) continue;

                List<Asset> assets = AssetDataSerializer.ReadAssets(data, $"Assets{cSet}", version, filenameToHash);
                if (assets == null) continue;

                foreach (Asset asset in assets)
                {
                    if (!loadedObjects.ContainsKey(cSet)) loadedObjects[cSet] = new Dictionary<int, Asset>();
                    loadedObjects[cSet][asset.Identifier] = asset;
                }
            }
        }

        protected override void OnCoordinateBeingSaved(ChaFileCoordinate coordinate)
        {
            int cSet = ChaControl.fileStatus.coordinateType;
            var assets = loadedObjects.TryGetValue(cSet, out Dictionary<int, Asset> slots) ? slots.Values.ToList() : new List<Asset>();
            List<MeshSwapRecord> swaps = MeshSwaps.ForOutfit(cSet);
            if (assets.Count == 0 && swaps.Count == 0) return;

            IEnumerable<string> fileHashes = assets.Select(asset => asset.SourceFile).Concat(swaps.Select(swap => swap.MeshHash));

            PluginData data = new PluginData();
            data.data.Add("Version", AssetDataSerializer.CurrentVersion);
            data.data.Add("Files", MessagePackSerializer.Serialize(AssetDataSerializer.CollectFiles(fileHashes)));
            data.data.Add("Assets", MessagePackSerializer.Serialize(assets));
            if (swaps.Count > 0)
                data.data.Add("MeshSwaps", MessagePackSerializer.Serialize(swaps));

            SetCoordinateExtendedData(coordinate, data);
            Logger.LogDebug("Set Coordinate Extended data");
        }

        private void LoadCoordinateCompatibilityDynamicBoneEditor(int cSet)
        {
            foreach (KK_Plugins.DynamicBoneEditor.DynamicBoneData dboneData in (List<KK_Plugins.DynamicBoneEditor.DynamicBoneData>)_dBoneBackup)
            {
                if (dboneData.CoordinateIndex != cSet) continue;
                KK_Plugins.DynamicBoneEditor.CharaController dBoneController = ChaControl.gameObject.GetComponentInChildren<KK_Plugins.DynamicBoneEditor.CharaController>();
                if (!dBoneController || dBoneController.AccessoryDynamicBoneData.Any(entry =>
                        entry.CoordinateIndex.Equals(dboneData.CoordinateIndex)
                        && entry.Slot.Equals(dboneData.Slot)
                        && entry.BoneName.Equals(dboneData.BoneName))) continue;
                Logger.LogDebug($"Compatibility Mode: Added back DynamicBoneEditor data for slot {dboneData.Slot}: {dboneData.BoneName}");
                dBoneController.AccessoryDynamicBoneData.Add(dboneData);
            }
        }

        internal void LoadCoordinate(ChaFileCoordinate coordinate)
        {
            int cSet = ChaControl.fileStatus.coordinateType;

            // CoordinateLoadOption compatibilty
            // check if Coordinate Load Option is installed
            var cMode = false;
            var cloImportAccessories = new List<int>(); // slots that are loaded new
            if (Chainloader.PluginInfos.ContainsKey("com.jim60105.kks.coordinateloadoption"))
            {
                Logger.LogDebug("Coordinate Load Option deducted");
                if (GameObject.Find("CoordinateTooglePanel")?.activeInHierarchy == true)
                {
                    Logger.LogDebug("Coordinate Load Option enabled");
                    bool? accEnabled = GameObject.Find("CoordinateTooglePanel/accessories")?.GetComponent<Toggle>()?.isOn;
                    switch (accEnabled)
                    {
                        case true:
                        {
                            Logger.LogDebug("Coordinate Load Option accessory load enabled, entering compatibility mode");
                            cMode = true;

                            if (GameObject.Find("CoordinateTooglePanel/AccessoriesTooglePanel/BtnChangeAccLoadMode")?.GetComponentInChildren<Text>()?.text != "Replace Mode")
                            {
                                Logger.LogMessage("Asset Import WARNING: Add Mode is not supported! Stopping asset load");
                                return;
                            }

                            GameObject list = GameObject.Find("CoordinateTooglePanel/AccessoriesTooglePanel/scroll/Viewport/Content");
                            for(int i = 0; i < list.transform.childCount; i++)
                            {
                                GameObject item = list.transform.GetChild(i).gameObject;
                                bool? isOn = item.GetComponent<Toggle>()?.isOn;
                                bool isEmpty = item.transform.Find("Label")?.gameObject.GetComponent<Text>()?.text == "Empty";

                                if (isOn == true && !isEmpty)
                                {
                                    cloImportAccessories.Add(i);
                                }
                            }

                            break;
                        }
                        case false:
                        {
                            Logger.LogDebug("Coordinate Load Option accessory load disabled -> stopping asset load.");
                            if (Chainloader.PluginInfos.ContainsKey("com.deathweasel.bepinex.dynamicboneeditor")) LoadCoordinateCompatibilityDynamicBoneEditor(cSet);
                            return;
                        }
                    }
                }
            }

            // Maker partial coordinate load: only replace what is actually being loaded
            bool loadAccessories = true;
            bool loadClothes = !cMode; // Coordinate Load Option: clothing mesh swaps are left untouched
            if (KKAPI.Maker.MakerAPI.InsideAndLoaded)
            {
                ChaCustom.CustomFileWindow fileWindow = GameObject.Find("cosFileControl")?.GetComponentInChildren<ChaCustom.CustomFileWindow>();
                if (fileWindow?.tglCoordeLoadAcs.isOn == false) loadAccessories = false;
                if (fileWindow?.tglCoordeLoadClothes.isOn == false) loadClothes = false;
            }
            if (!loadAccessories && !loadClothes) return;

            CoordinateCardNames[cSet] = coordinate.coordinateFileName.Replace(".png", "");

            Logger.LogDebug($"Coordinate Load Started {cSet} on {ChaControl.fileParam.fullname}");

            // the parts being loaded are overwritten, drop what was on them before
            if (loadClothes)
                MeshSwaps.Remove(swap => swap.Owner is Owner.Clothing c && c.OutfitSlot == cSet, MeshSwapRemovalReason.Overwritten);
            if (loadAccessories)
            {
                MeshSwaps.Remove(swap => swap.Owner is Owner.Accessory a && a.OutfitSlot == cSet && (!cMode || cloImportAccessories.Contains(a.AccessorySlot)),
                    MeshSwapRemovalReason.Overwritten);

                if (loadedObjects.ContainsKey(cSet) && !cMode)
                {
                    loadedObjects.Remove(cSet);
                }
                // free slots for loaded accessories while keeping those that should persist
                else if (loadedObjects.ContainsKey(cSet))
                {
                    foreach (int slot in cloImportAccessories.Where(slot => loadedObjects[cSet].ContainsKey(slot)))
                    {
                        loadedObjects[cSet].Remove(slot);
                    }
                }
            }

            PluginData data = null;
            if (cMode) // grab transfer plugindata if exists
            {
                if (cloTransferPluginData != null) data = cloTransferPluginData;
                else
                {
                    data = cloTransferPluginData = GetCoordinateExtendedData(coordinate);
                    if (data != null)
                    {
                        // remove transfer plugindata after load is finished; Coroutine cannot be started on *this* as it's being destroyed by clo too early
                        Main.instance.StartCoroutine(RemoveCloTransferPluginData());
                    }
                }
            }
            else data = GetCoordinateExtendedData(coordinate);

            if (data == null) return;
            byte version = AssetDataSerializer.GetVersion(data);

            if (AssetDataSerializer.IsSupportedVersion(version))
            {
                // keeps track of the hashes for files from this load; only used for v2 -> v3 conversion
                var filenameToHash = new Dictionary<string, string>();

                if (!AssetDataSerializer.LoadFilesToCache(data, "Files", version, filenameToHash)) return;

                // mesh swaps; they may have been saved from a different outfit slot
                MeshSwaps.AddToOutfit(AssetDataSerializer.ReadMeshSwaps(data).Where(swap =>
                    swap.Owner is Owner.Clothing && loadClothes
                    || swap.Owner is Owner.Accessory a && loadAccessories && (!cMode || cloImportAccessories.Contains(a.AccessorySlot))), cSet);

                List<Asset> assets = loadAccessories ? AssetDataSerializer.ReadAssets(data, "Assets", version, filenameToHash) : null;
                if (assets == null) return;

                foreach (Asset asset in assets)
                {
                    if (!loadedObjects.ContainsKey(cSet)) loadedObjects[cSet] = new Dictionary<int, Asset>();

                    // ignore Asset Data of accessories that are not being loaded
                    if (cMode && !cloImportAccessories.Contains(asset.Identifier))
                    {
                        Logger.LogDebug($"Compatibilty Mode: Accessory in slot {asset.Identifier} is not being loaded -> discarding data.");
                        continue;
                    }

                    loadedObjects[cSet][asset.Identifier] = asset;
                    Logger.LogDebug($"Loading dat of asset for accessory in slot {asset.Identifier}");
                }
            }

            // dynamic bone editor 
            if (cMode && Chainloader.PluginInfos.ContainsKey("com.deathweasel.bepinex.dynamicboneeditor"))
            {
                CoordinateLoadOptionDynamicBoneEditor(cSet, cloImportAccessories);
            }
        }

        private void CoordinateLoadOptionDynamicBoneEditor(int cSet, List<int> cloImportAccessories)
        {
            foreach (KK_Plugins.DynamicBoneEditor.DynamicBoneData dboneData in (List<KK_Plugins.DynamicBoneEditor.DynamicBoneData>)_dBoneBackup)
            {
                if (dboneData.CoordinateIndex != cSet || cloImportAccessories.Contains(dboneData.Slot)) continue;
                KK_Plugins.DynamicBoneEditor.CharaController dBoneController = ChaControl.gameObject.GetComponentInChildren<KK_Plugins.DynamicBoneEditor.CharaController>();
                if (dBoneController == null || dBoneController.AccessoryDynamicBoneData.Contains(dboneData)) continue;
                Logger.LogInfo($"Compatibility Mode: Added back DynamicBoneEditor data for {dboneData.Slot}");
                dBoneController.AccessoryDynamicBoneData.Add(dboneData);
            }
        }

        private object _dBoneBackup;

        /// <summary>
        /// Applies the mesh swaps of the parts that were (re)built. Swaps of outfits not currently worn are skipped.
        /// </summary>
        internal void ApplyMeshSwaps(bool clothes, bool accessories, bool bodyAndHair)
        {
            if (MeshSwaps.Count == 0) return;
            foreach (MeshSwapRecord swap in MeshSwaps.Records)
            {
                bool relevant = swap.Owner is Owner.Clothing ? clothes
                    : swap.Owner is Owner.Accessory ? accessories
                    : bodyAndHair || swap.Owner is Owner.Unknown;
                if (!relevant || !Swapper.IsActive(swap)) continue;

                MeshSwapper.ApplyResult result = Swapper.Apply(swap);
                switch (result)
                {
                    case MeshSwapper.ApplyResult.Applied:
                        Logger.LogDebug($"Mesh swap applied: {swap}");
                        break;
                    case MeshSwapper.ApplyResult.AlreadyApplied:
                    case MeshSwapper.ApplyResult.InactiveOwner:
                    case MeshSwapper.ApplyResult.RendererNotFound: // that part isn't there (yet)
                        break;
                    default:
                        Logger.LogWarning($"Mesh swap {swap} not applied: {result}");
                        break;
                }
            }
        }

        /// <summary>
        /// Swaps the mesh of one renderer on this character and stores the swap.
        /// Replaces an earlier swap on the same renderer. If applying fails, nothing is stored and the earlier swap stays.
        /// </summary>
        internal MeshSwapper.ApplyResult SetMeshSwap(Renderer renderer, SerializedMesh mesh, BlendShapeMode blendShapeMode, string ownerGuid, byte[] extraData,
            out MeshSwapRecord record, out string error)
        {
            record = null;
            error = null;
            string path = renderer ? renderer.transform.GetPathFrom(ChaControl.transform) : null;
            if (path == null)
            {
                error = "the renderer is not part of this character";
                return MeshSwapper.ApplyResult.RendererNotFound;
            }

            if (!MeshSwapper.ValidateBlendShapes(renderer, mesh, blendShapeMode, out error))
            {
                Logger.LogWarning($"Mesh swap on {path} rejected: {error}");
                return MeshSwapper.ApplyResult.BlendShapesMismatch;
            }

            Mesh original = Swapper.GetOriginalMesh(renderer);

            if (original && original.vertexCount == mesh.VertexCount)
            {
                error = "the new mesh has the same vertex count as the original; changes that keep the vertex count belong in a blendshape (BlendshapeCreator), not a mesh swap";
                Logger.LogWarning($"Mesh swap on {path} rejected: {error}");
                return MeshSwapper.ApplyResult.VertexCountUnchanged;
            }

            IOwner owner = OwnerUtils.ResolveOwner(ChaControl.transform, renderer.transform);

            record = new MeshSwapRecord
            {
                Owner = owner,
                RendererPath = path,
                MeshHash = mesh.ToCache(),
                Original = original ? MeshFingerprint.Of(original) : null,
                OwnerGuid = ownerGuid,
                ExtraData = extraData
            };

            MeshSwapRecord previous = MeshSwaps.Find(path, owner);
            MeshSwapper.ApplyResult result = Swapper.Apply(record, notify: false);
            if (result != MeshSwapper.ApplyResult.Applied && result != MeshSwapper.ApplyResult.AlreadyApplied)
            {
                error = $"the swap could not be applied: {result}";
                record = null;
                // applying may have taken the earlier swap off the renderer before failing
                if (previous != null)
                {
                    MeshSwapper.ApplyResult restored = Swapper.Apply(previous, notify: false);
                    if (restored != MeshSwapper.ApplyResult.Applied && restored != MeshSwapper.ApplyResult.AlreadyApplied)
                        Logger.LogWarning($"Mesh swap {previous} could not be put back after a failed replacement: {restored}");
                }
                return result;
            }

            MeshSwaps.Set(record);
            MeshSwapApi.RaiseApplied(ChaControl, renderer, record, result);
            return result;
        }

        /// <summary>
        /// Removes the swap on a renderer and restores its original mesh.
        /// </summary>
        internal bool RemoveMeshSwap(Renderer renderer)
        {
            if (!renderer) return false;
            string path = renderer.transform.GetPathFrom(ChaControl.transform);
            IOwner owner = OwnerUtils.ResolveOwner(ChaControl.transform, renderer.transform);
            return MeshSwaps.Remove(r => r.RendererPath == path && OwnerUtils.SameOwner(r.Owner, owner), MeshSwapRemovalReason.Removed) > 0;
        }

        /// <summary>
        /// Reapplies the swaps below a part of the character that was just rebuilt or had its mesh replaced
        /// (body after the game or UncensorSelector, head after a head change, top/bra after BustNormal setup).
        /// </summary>
        internal void ApplyMeshSwapsBelow(Transform parent, int delayFrames = 0)
        {
            if (MeshSwaps.Count == 0 || !parent) return;
            if (delayFrames <= 0) Swapper.ApplyBelow(MeshSwaps.Records, parent);
            else StartCoroutine(ApplyMeshSwapsBelowDelayed(parent, delayFrames));
        }

        private IEnumerator ApplyMeshSwapsBelowDelayed(Transform parent, int delayFrames)
        {
            for (int i = 0; i < delayFrames; i++) yield return null;
            if (parent) Swapper.ApplyBelow(MeshSwaps.Records, parent);
        }

        internal void LoadData()
        {
            if (_hasBeenLoadedAlready) return;
            Logger.LogDebug("Reloading Assets");
            int cSet = ChaControl.fileStatus.coordinateType;
            if (!loadedObjects.ContainsKey(cSet)) return;
            foreach(int slot in loadedObjects[cSet].Keys)
            {
                Asset asset = loadedObjects[cSet][slot];
                // import asset
                AccessoryHelper accessory = new AccessoryHelper(ChaControl, ChaControl.GetAccessoryComponent(asset.Identifier), asset.Identifier);
                if (accessory.Accessory == null)
                {
                    Logger.LogWarning($"Accessory in slot {asset.Identifier} was null");
                    continue;
                }

                if (Main.dumpAssets.Value)
                {
                    File.WriteAllBytes(Path.Combine(GetDumpPath(cSet), RamCacheUtility.GetFileName(asset.SourceFile)), RamCacheUtility.GetFileBlob(asset.SourceFile));
                }

                Import import = global::AssetImport.Import.FromAsset(asset, Instantiate(accessory.Accessory.gameObject.GetComponentInChildren<Renderer>().material));
                if (import == null) continue;
                LoadProcess loadProcess = new LoadProcess(
                    accessory.Accessory.gameObject,
                    accessory,
                    import,
                    asset.ScaleVector,
                    LoadProcess.LoadProcessKind.Load);

                FinishLoadProcess(loadProcess);
            }

            Singleton<HSPE.MainWindow>.Instance?.OnCharaLoad(ChaControl.chaFile); // Force KKSPE update
            ChaControl.gameObject.GetComponentInChildren<PoseController>()?._dynamicBonesEditor?.RefreshDynamicBoneList(); // Force KKSPE update DynamicBoneList
            if (Chainloader.PluginInfos.ContainsKey("com.deathweasel.bepinex.dynamicboneeditor")) DynamicBoneEditorBackup();

            BoneController boneController = ChaControl.gameObject.GetComponentInChildren<BoneController>();
            if (boneController) boneController.NeedsFullRefresh = true;
            
            _hasBeenLoadedAlready = true;
            this.StartCoroutine(ResetLoadedAlready());
        }

        private void DynamicBoneEditorBackup()
        {
            if (_dBoneBackup == null) _dBoneBackup = new List<KK_Plugins.DynamicBoneEditor.DynamicBoneData>();
            if (!ChaControl.gameObject.GetComponentInChildren<KK_Plugins.DynamicBoneEditor.CharaController>() ||
                !(_dBoneBackup is List<KK_Plugins.DynamicBoneEditor.DynamicBoneData> backup)) return;
            ChaControl.StartCoroutine(ChaControl.gameObject.GetComponentInChildren<KK_Plugins.DynamicBoneEditor.CharaController>()?.ApplyData());
            // backup current dynamic bone editor data for potential coordinate load option load
            backup.AddRange(ChaControl.gameObject.GetComponentInChildren<KK_Plugins.DynamicBoneEditor.CharaController>().AccessoryDynamicBoneData);
        }

        private void RenameAccessory(int slot, string newName)
        {
            ListInfoComponent infoComponent = ChaControl.GetAccessoryComponent(slot).gameObject.GetComponent<ListInfoComponent>();
            if (!infoComponent || ChaControl.infoAccessory.IsNullOrEmpty()) return;
            ListInfoBase listInfoBase = ChaControl.infoAccessory[slot].Clone();
            listInfoBase.dictInfo[41] = newName;
            infoComponent.data = listInfoBase;
            ChaControl.infoAccessory[slot] = listInfoBase;
        }

        public void Import(int slot, int type, string parent, string path, Vector3 scale, bool armature, bool perRendererMaterials, bool loadBlendshapes)
        {
            // unify path structure
            path = path.Replace("\"", "");
            path = path.Replace("\\", "/");
            
            if (!(File.Exists(path)))
            {
                Logger.LogMessage($"File {path} does not exist");
                return;
            }

            Logger.LogDebug($"Accessory Import started on slot {slot} with type [{type}] and parentNode [{parent}]");

            ChaAccessoryComponent accessory = ChaControl.GetAccessoryComponent(slot);
            if (!accessory)
            {
                Logger.LogMessage("Please specify a Type and Parent by choosing a normal accessory first.");
                return;
            }

            Logger.LogInfo($"Importing [{path}] started...");

            GameObject baseObject = accessory.gameObject;
            Material baseMaterial = Instantiate(baseObject.GetComponentInChildren<Renderer>().material);

            string identifierHash = RamCacheUtility.ToCache(path);

            if (Main.dumpAssets.Value)
            {
                File.WriteAllBytes(Path.Combine(GetDumpPath(), Path.GetFileName(path)), RamCacheUtility.GetFileBlob(identifierHash));
            }

            Import import = new Import(
                identifierHash,
                armature, 
                baseMaterial, 
                perRendererMaterials,
                loadBlendshapes,
                Path.GetDirectoryName(path)
            );
            import.Load();
            if (!import.IsLoaded) return;

            AccessoryHelper helper = new AccessoryHelper(ChaControl, accessory, slot);
            Main.currentLoadProcess = new LoadProcess(baseObject, helper, import, scale, LoadProcess.LoadProcessKind.Normal);
            AssetUI.ArmatureMode = Main.currentLoadProcess.Import.HasBones;
            AssetUI.CommonPathText = import.CommonPath;
            AssetUI.PreloadUI = true;
        }

        internal void FinishLoadProcess(LoadProcess loadProcess)
        {
            AssetUI.PreloadUI = false;

            Import import = loadProcess.Import;
            GameObject loadProcessBase = loadProcess.BaseGameObject;
            if (!(loadProcess.Component is AccessoryHelper accessory)) return;

            GameObject n_move = loadProcessBase.transform.FindLoop("N_move");

            for (int i = n_move.transform.childCount; i > 0; i--)
            {
                DestroyImmediate(n_move.transform.GetChild(i - 1).gameObject);
            }

            // destroy secondary accessory object if it exists
            if (loadProcessBase.transform.childCount > 1)
            {
                n_move.transform.SetParent(null); // detach n_move
                for (int j = loadProcessBase.transform.childCount; j > 0; j--) // remove all children
                {
                    DestroyImmediate(loadProcessBase.transform.GetChild(j - 1).gameObject);
                }
                n_move.transform.SetParent(loadProcessBase.transform); // reattach n_move
            }

            if (KKAPI.Maker.MakerAPI.InsideMaker && KKAPI.Maker.AccessoriesApi.SelectedMakerAccSlot >= 0) 
                Singleton<ChaCustom.CustomAcsChangeSlot>.Instance?.cvsAccessory[KKAPI.Maker.AccessoriesApi.SelectedMakerAccSlot]?.UpdateCustomUI();

            // set imported gameObject as child of base
            GameObject importObject = import.GameObject;
            import.AttachTo(n_move.transform, loadProcess.Scale);

            // renderers
            accessory.RendNormal = import.Renderers.ToArray();
            accessory.RendAlpha = Array.Empty<Renderer>();

            // name (experimental, does not yet behave as intended)
            RenameAccessory(accessory.Slot, import.SourceFileName);
            Singleton<ChaCustom.CustomAcsChangeSlot>.Instance?.UpdateSlotNames();

            // remove dynamic bones that might exist
            foreach (DynamicBone bone in loadProcessBase.GetComponents<DynamicBone>())
            {
                DestroyImmediate(bone);
            }

            // dynamic bones
            if (import.HasBones)
            {
                var dBones = 0;
                foreach (BoneNode node in import.BoneNodes)
                {
                    if (!node.IsDynamicRoot) continue;
                    DynamicBone dBone = loadProcessBase.AddComponent<DynamicBone>();
                    dBone.enabled = false;
                    dBone.m_Root = node.GameObject.transform;
                    dBone.m_notRolls = new List<Transform>();
                    dBone.m_Colliders = new List<DynamicBoneCollider>();
                    dBone.enabled = true;
                    dBones++;
                }
                if (dBones > 0)
                {
                    Logger.LogDebug($"Activated {dBones} dynamic bone chains on {loadProcess.Import.SourceFileName}");
                }
            }

            if (loadProcess.Kind == LoadProcess.LoadProcessKind.Normal)
            {
                import.ForEachSelectedTexture((material, prop, data) =>
                    Singleton<KK_Plugins.MaterialEditor.MaterialEditorCharaController>.Instance?.SetMaterialTexture(
                        accessory.Slot,
                        KK_Plugins.MaterialEditor.MaterialEditorCharaController.ObjectType.Accessory,
                        material,
                        prop,
                        data,
                        importObject));

                Asset asset = Asset.FromLoadProcess(loadProcess, accessory.Slot);
                int cSet = ChaControl.fileStatus.coordinateType;
                if (!loadedObjects.ContainsKey(cSet)) loadedObjects[cSet] = new Dictionary<int, Asset>();
                loadedObjects[cSet][asset.Identifier] = asset;
            }

            ChaControl.ChangeAccessoryColor(accessory.Slot);

            Logger.LogInfo($"Asset [{loadProcess.Import.SourceFileName}] was loaded successfully");
        }
    }
}
