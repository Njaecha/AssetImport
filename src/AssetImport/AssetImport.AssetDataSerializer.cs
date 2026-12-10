using System;
using System.Collections.Generic;
using BepInEx.Logging;
using ExtensibleSaveFormat;
using MessagePack;

namespace AssetImport
{
    internal static class AssetDataSerializer
    {
        internal const byte CurrentVersion = 3;

        private static ManualLogSource Logger => AssetImport.Logger;

        internal static byte GetVersion(PluginData data)
        {
            if (data?.data != null && data.data.TryGetValue("Version", out object version) && version != null)
                return (byte)version;
            return 0;
        }

        internal static bool IsSupportedVersion(byte version) => version == 2 || version == 3;

        /// <summary>
        /// Reads the mesh swap records stored under "MeshSwaps". Older AssetImport versions ignore this key.
        /// </summary>
        /// <returns>The records, empty if none were stored.</returns>
        internal static List<MeshSwapRecord> ReadMeshSwaps(PluginData data, string key = "MeshSwaps")
        {
            if (data?.data == null || !data.data.TryGetValue(key, out object serialized) || serialized == null)
                return new List<MeshSwapRecord>();
            try
            {
                return MessagePackSerializer.Deserialize<List<MeshSwapRecord>>((byte[])serialized) ?? new List<MeshSwapRecord>();
            }
            catch (Exception ex)
            {
                Logger.LogError($"Could not read mesh swaps: {ex.Message}");
                return new List<MeshSwapRecord>();
            }
        }

        /// <summary>
        /// Collects the cached files (main files and their additional files) referenced by the given source hashes.
        /// </summary>
        internal static List<AssetFile> CollectFiles(IEnumerable<string> sourceHashes)
        {
            var files = new List<AssetFile>();
            var alreadySaved = new HashSet<string>();

            foreach (string hash in sourceHashes)
            {
                if (hash == null || alreadySaved.Contains(hash)) continue;

                var file = new AssetFile();
                if (file.AutoFill(hash))
                {
                    alreadySaved.Add(hash);
                    files.Add(file);
                }

                // additional files (.gltf buffers, .mtl)
                List<string> additionalFiles = RamCacheUtility.GetFileAdditionalFileHashes(hash);
                if (additionalFiles.IsNullOrEmpty()) continue;
                foreach (string additional in additionalFiles)
                {
                    if (alreadySaved.Contains(additional)) continue;
                    var extraFile = new AssetFile();
                    if (!extraFile.AutoFill(additional)) continue;
                    alreadySaved.Add(additional);
                    files.Add(extraFile);
                }
            }

            return files;
        }

        /// <summary>
        /// Reads the files stored under <paramref name="filesKey"/> into the RAM cache.
        /// </summary>
        /// <returns>false if no files were stored under the key.</returns>
        internal static bool LoadFilesToCache(PluginData data, string filesKey, byte version, Dictionary<string, string> filenameToHash)
        {
            if (!data.data.TryGetValue(filesKey, out object filesSerialized) || filesSerialized == null)
            {
                Logger.LogDebug($"No sourceFiles found in extended data under key {filesKey}.");
                return false;
            }

            switch (version)
            {
                case 2:
                {
                    var sourceFiles = MessagePackSerializer.Deserialize<List<AssetSource>>((byte[])filesSerialized);
                    Logger.LogDebug($"{sourceFiles.Count} sourceFiles found, extracting to cache...");
                    foreach (AssetSource sourceFile in sourceFiles)
                    {
                        try
                        {
                            var extraFileHashes = new List<string>();
                            // the order is important here! First load all extra files to cache then the main file
                            for (int i = 0; i < sourceFile.ExtraFiles.Count; i++)
                            {
                                string extraFileName = sourceFile.ExtraFileNames[i];
                                string extraHash = RamCacheUtility.ToCache(sourceFile.ExtraFiles[i], extraFileName, null); // extra files do not have extra files themselves
                                extraFileHashes.Add(extraHash);
                                filenameToHash.Add(extraFileName, extraHash);
                            }
                            // add to cache with reference to the extra files if there are any.
                            string hash = RamCacheUtility.ToCache(sourceFile.File, sourceFile.FileName, extraFileHashes.IsNullOrEmpty() ? null : extraFileHashes);
                            filenameToHash.Add(sourceFile.FileName, hash);
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError("Error extracting file: " + ex.Message);
                        }
                    }
                    sourceFiles.Clear();
                    return true;
                }
                case 3:
                {
                    var sourceFiles = MessagePackSerializer.Deserialize<List<AssetFile>>((byte[])filesSerialized);
                    Logger.LogDebug($"{sourceFiles.Count} sourceFiles found, extracting to cache...");
                    foreach (AssetFile sourceFile in sourceFiles)
                    {
                        try
                        {
                            RamCacheUtility.ToCache(sourceFile);
                        }
                        catch (Exception ex)
                        {
                            Logger.LogError("Error extracting file: " + ex.Message);
                        }
                    }
                    sourceFiles.Clear();
                    return true;
                }
                default:
                    return false;
            }
        }

        /// <summary>
        /// Reads the assets stored under <paramref name="assetsKey"/>.
        /// Version 2 assets get their file name replaced by the cache hash; assets whose file is missing are dropped.
        /// </summary>
        /// <returns>The assets, or null if none were stored under the key.</returns>
        internal static List<Asset> ReadAssets(PluginData data, string assetsKey, byte version, Dictionary<string, string> filenameToHash)
        {
            if (!data.data.TryGetValue(assetsKey, out object assetsSerialized) || assetsSerialized == null)
            {
                Logger.LogDebug($"No assets found in extended data under key {assetsKey}.");
                return null;
            }

            var assets = MessagePackSerializer.Deserialize<List<Asset>>((byte[])assetsSerialized);
            if (version != 2) return assets;

            // v2 -> v3: replace asset.SourceFile (a file name) with the hash from the cache
            assets.RemoveAll(asset =>
            {
                if (filenameToHash.TryGetValue(asset.SourceFile, out string hash))
                {
                    asset.SourceFile = hash;
                    return false;
                }
                // should never happen since the file should have been in the loaded data
                Logger.LogError($"Asset with filename {asset.SourceFile} could not be updated to version 3 because there was no file with that name in the cache! This asset will not be loaded!");
                return true;
            });
            return assets;
        }
    }
}
