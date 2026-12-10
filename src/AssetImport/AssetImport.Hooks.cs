using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using KKAPI;
using KKAPI.Studio.SaveLoad;
using KKAPI.Utilities;
using Studio;
using System.Reflection;
using System.Reflection.Emit;
using ChaCustom;
using KK_Plugins.MaterialEditor;
using KKAPI.Maker;
using UnityEngine;

namespace AssetImport
{
    internal class Hooks
    {
        /// <summary>
        /// Runs hook code without letting an exception escape into the game or MaterialEditor (it would abort their loading).
        /// </summary>
        private static void Safe(string hook, Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AssetImport.Logger.LogError($"{hook} failed: {ex}");
            }
        }

        [HarmonyPostfix, HarmonyPatch(typeof(Studio.SceneInfo), nameof(Studio.SceneInfo.Load), new Type[]{typeof(string)})]
        private static void SceneLoadHook(string _path) => Safe(nameof(SceneLoadHook), () =>
        {
            _path = _path.Replace("\\", "/");
            AssetImport.Logger.LogDebug("Scene name registered: "+ _path.Substring(_path.LastIndexOf("/") + 1, _path.Length - _path.LastIndexOf("/")-1));
            AssetImport.asc.SceneName = _path.Substring(_path.LastIndexOf("/") + 1, _path.Length - _path.LastIndexOf("/") - 1);
        });

        // mesh swap reapply points for things that replace meshes outside of MaterialEditor's LoadData

        /// <summary>
        /// BustNormal.Init is called by the game (body, top, bra) and by UncensorSelector (body) once that mesh is final.
        /// Swaps below it are applied again, so they always win over the uncensor.
        /// </summary>
        [HarmonyPostfix, HarmonyPatch(typeof(BustNormal), nameof(BustNormal.Init))]
        private static void BustNormalInitHook(GameObject objTarg) => Safe(nameof(BustNormalInitHook), () =>
        {
            if (!objTarg) return;
            // delayed: UncensorSelector checks the body mesh for UV corruption one frame after swapping it and
            // would "repair" ours with its UVs (wrong size). Remove the delay once UncensorSelector only checks its own mesh.
            objTarg.GetComponentInParent<ChaControl>()?.GetComponent<AssetCharaController>()?.ApplyMeshSwapsBelow(objTarg.transform, 2);
        });

        /// <summary>
        /// Called by both the sync and async head loaders after the new head exists.
        /// </summary>
        [HarmonyPostfix, HarmonyPatch(typeof(ChaControl), nameof(ChaControl.InitShapeFace))]
        private static void InitShapeFaceHook(ChaControl __instance) => Safe(nameof(InitShapeFaceHook), () =>
        {
            if (!__instance || !__instance.objHead) return;
            __instance.GetComponent<AssetCharaController>()?.ApplyMeshSwapsBelow(__instance.objHead.transform);
        });

        // clothing events, piggy-backing on MaterialEditor like BlendShapeCreator does

        [HarmonyPostfix, HarmonyPatch(typeof(MaterialEditorCharaController), "ClothingCopiedEvent")] // internal in MaterialEditor
        private static void MaterialEditorClothingCopiedHook(MaterialEditorCharaController __instance, int copySource, int copyDestination, List<int> copySlots) =>
            Safe(nameof(MaterialEditorClothingCopiedHook), () =>
                __instance?.ChaControl?.gameObject.GetComponent<AssetCharaController>()?.ClothingCopiedEvent(copySource, copyDestination, copySlots));

        // Prefix: ME sets ClothesChanging itself, a postfix would always see it set. Same conditions as ME uses to detect a user change.
        [HarmonyPrefix, HarmonyPatch(typeof(MaterialEditorCharaController), "ChangeCustomClothesEvent")] // internal in MaterialEditor
        private static void MaterialEditorChangeClothesHook(MaterialEditorCharaController __instance, int slot) => Safe(nameof(MaterialEditorChangeClothesHook), () =>
        {
            if (!__instance || !MakerAPI.InsideAndLoaded) return;
            if (__instance.CoordinateChanging || __instance.ClothesChanging || __instance.CharacterLoading
                || __instance.RefreshingTextures || __instance.CustomClothesOverride) return;
            if (new System.Diagnostics.StackTrace().ToString().Contains("KoiClothesOverlayController")) return;
            __instance.ChaControl?.gameObject.GetComponent<AssetCharaController>()?.ClothingChangedEvent(slot);
        });

        [HarmonyPrefix, HarmonyPatch(typeof(KK_Plugins.MaterialEditor.SceneController), "OnSceneLoad")]
        private static void MaterialEditorSceneLoadHook(SceneOperationKind operation, ReadOnlyDictionary<int, ObjectCtrlInfo> loadedItems) =>
            Safe(nameof(MaterialEditorSceneLoadHook), () => AssetImport.asc?.LoadScene(operation, loadedItems));

        [HarmonyPrefix, HarmonyPatch(typeof(KK_Plugins.MaterialEditor.SceneController), "OnObjectsCopied")]
        private static void MaterialEditorSceneCopyHook(ReadOnlyDictionary<int, ObjectCtrlInfo> copiedItems) =>
            Safe(nameof(MaterialEditorSceneCopyHook), () => AssetImport.asc?.ObjectsCopied(copiedItems));

        [HarmonyPrefix, HarmonyPatch(typeof(KK_Plugins.MaterialEditor.MaterialEditorCharaController), "OnCoordinateBeingLoaded")]
        private static void MaterialEditorCoordinateLoadHook(ChaFileCoordinate coordinate, bool maintainState, KK_Plugins.MaterialEditor.MaterialEditorCharaController __instance) =>
            Safe(nameof(MaterialEditorCoordinateLoadHook), () => __instance?.ChaControl?.gameObject.GetComponentInChildren<AssetCharaController>()?.LoadCoordinate(coordinate));

        /// <summary>
        /// Called from inside MaterialEditor's LoadData, after its wait frames and before ME applies its edits,
        /// so imported assets and mesh swaps are in place when ME looks for renderers and materials.
        /// </summary>
        public static void MaterialEditorLoadDataTranspilerContinuer(MaterialEditorCharaController meController, bool clothes, bool accessories, bool hair, bool body) =>
            Safe(nameof(MaterialEditorLoadDataTranspilerContinuer), () =>
        {
            AssetCharaController controller = meController ? meController.ChaControl?.gameObject.GetComponent<AssetCharaController>() : null;
            if (!controller) return;
            if (accessories) // do not reload accessories if they won't be updated by ME
            {
                controller.LoadData();
            }
            controller.ApplyMeshSwaps(clothes, accessories, hair || body);
        });

        [HarmonyTranspiler]
        [HarmonyPatch(typeof(MaterialEditorCharaController), nameof(MaterialEditorCharaController.LoadData), MethodType.Enumerator)]
        [HarmonyPatch(new[] { typeof(bool), typeof(bool), typeof(bool), typeof(bool) })]
        static IEnumerable<CodeInstruction> MaterialEditorLoadDataTranspiler(IEnumerable<CodeInstruction> instructions, ILGenerator generator, MethodBase original)
        {
            // fields of the compiler generated enumerator: the captured arguments and the controller
            Type enumerator = original.DeclaringType;
            FieldInfo thisField = AccessTools.GetDeclaredFields(enumerator).FirstOrDefault(f => f.Name.Contains("__this"));
            FieldInfo clothesField = AccessTools.Field(enumerator, "clothes");
            FieldInfo accessoriesField = AccessTools.Field(enumerator, "accessories");
            FieldInfo hairField = AccessTools.Field(enumerator, "hair");
            FieldInfo bodyField = AccessTools.Field(enumerator, "body");
            if (thisField == null || clothesField == null || accessoriesField == null || hairField == null || bodyField == null)
            {
                AssetImport.Logger.LogError("MaterialEditor LoadData transpiler: enumerator fields not found, assets will not reload with MaterialEditor!");
                return instructions;
            }

            // insert right before the "if (body)" branch in front of CorrectTongue(); the call is stack-neutral, so it runs regardless of body
            CodeMatcher cm = new CodeMatcher(instructions, generator);
            cm.MatchForward(false, new CodeMatch(OpCodes.Call, AccessTools.Method(typeof(MaterialEditorCharaController), "CorrectTongue")));
            if (cm.IsInvalid)
            {
                AssetImport.Logger.LogError("MaterialEditor LoadData transpiler: CorrectTongue call not found, assets will not reload with MaterialEditor!");
                return instructions;
            }
            cm.Advance(-2);
            cm.InsertAndAdvance(
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, thisField),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, clothesField),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, accessoriesField),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, hairField),
                new CodeInstruction(OpCodes.Ldarg_0),
                new CodeInstruction(OpCodes.Ldfld, bodyField),
                new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Hooks), nameof(MaterialEditorLoadDataTranspilerContinuer)))
                );

            return cm.Instructions();
        }

        [HarmonyPrefix, HarmonyPatch(typeof(KK_Plugins.MaterialEditor.MaterialEditorCharaController), "OnReload")]
        private static void MaterialEditorCharacterLoadHook(GameMode currentGameMode, bool maintainState, KK_Plugins.MaterialEditor.MaterialEditorCharaController __instance) =>
            Safe(nameof(MaterialEditorCharacterLoadHook), () =>
        {
            if (MakerAPI.InsideMaker)
            {
                if (GameObject.Find("charaFileControl")?.GetComponentInChildren<ChaCustom.CustomFileWindow>()
                        ?.tglChaLoadCoorde.isOn == false) return;
            }

            __instance?.ChaControl?.gameObject.GetComponentInChildren<AssetCharaController>()?.LoadCharacter(currentGameMode, maintainState);
        });


    }
}
