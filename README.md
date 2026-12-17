# AssetImport
Mod for Koikatsu Sunshine that lets you import 3D assets into the game. Build around [Assimp](https://assimp.org/).

## Mesh swap API (for plugin developers)

`AssetImport.MeshSwapApi` lets other plugins replace the mesh of a single renderer on a character or studio object.
AssetImport is the data handler: it stores the new mesh in the card, coordinate or scene, reapplies it on every reload and
restores the original mesh when the swap is removed or the item underneath changes. Cards keep showing the swapped mesh
even if the plugin that created it is not installed.

### Rules
- **A swap must change the vertex count.** Changes that keep the vertex count belong in a blendshape (BlendshapeCreator).
- **Blendshapes** (`BlendShapeMode`):
  - `Drop`: the new mesh has no blendshapes. Refused on renderers whose blendshapes the game drives (face expressions).
  - `Preserve`: the new mesh carries the renderer's own blendshapes, recomputed for the new vertices: same names, same order,
    as the leading block of the renderer's current list, covering at least `GetGameDrivenBlendShapeCount(renderer)` shapes.
    Never include shapes other plugins appended (BlendshapeCreator, PregnancyPlus); their data stays with them.
- **Skinning:** a skinned mesh is expected to use the renderer's current bones (same order as its bindposes), unless bones are passed.
- The mesh is copied; you keep ownership of the `Mesh` you pass in. Stored data is lossless.
- To read a game mesh that is not readable, use KKAPI's `MeshUtils.WithReadAccess` / `MeshUtils.ForceReadable`.
- To edit a renderer that is already swapped, start from `GetSwapMesh(...)` (the stored mesh without other plugins' additions),
  not from the renderer's current mesh.

### Timing
On characters, swaps are applied inside MaterialEditor's `LoadData`, before MaterialEditor applies its edits, and again after the
game or UncensorSelector rebuilt the body or head. **Once MaterialEditor's `LoadData` has finished, swaps are in place.**
On studio objects, swaps are applied during scene load and object copy, before MaterialEditor's handlers.

### Swaps are tied to what they were made for
Clothing and accessory swaps belong to their outfit slot, face swaps to the head, body swaps to the UncensorSelector body.
They only apply while that is worn and come back when it is worn again. Changing the clothing item or accessory removes the swap.

### API
| Member | |
|---|---|
| `SwapMesh(target, renderer, mesh, blendShapeMode, ownerGuid, extraData = null, bones = null, rootBone = null)` | Swap and store; returns `MeshSwapResult` (`Success`, `Status`, `Error`, `Swap`). `target` is a `ChaControl` or a studio `ObjectCtrlInfo` |
| `RemoveSwap(target, renderer)` | Remove and restore the original mesh |
| `GetSwap(target, renderer)` / `GetSwaps(target, ownerGuid = null)` | Stored swaps (`MeshSwapInfo`: owner, renderer path, `OwnerGuid`, `ExtraData`, original vertex count, `IsApplied`) |
| `GetOriginalMesh(target, renderer)` | The mesh before the swap (or the current mesh if not swapped) |
| `GetSwapMesh(target, renderer)` | The stored swap mesh; do not modify or destroy it |
| `GetGameDrivenBlendShapeCount(renderer)` | Leading blendshapes that must be kept with `Preserve` |
| `MeshSwapApplied` / `MeshSwapSkipped` / `MeshSwapRemoved` | Events, see below |
| `ApiVersion` | Increased on API changes |

### Events
- `MeshSwapApplied`: on creation and whenever a reload rebuilt the renderer's mesh.
- `MeshSwapSkipped`: a stored swap could not be applied (`Status`, e.g. `FingerprintMismatch`). It stays stored and may apply again later.
  Swaps of parts that aren't worn (other outfit, other head, other uncensor) are simply inactive: no event.
- `MeshSwapRemoved`: the swap is gone for good, `RemovalReason` says why:
  `Removed` (`RemoveSwap`), `Replaced` (a new `SwapMesh` on the same renderer; raised right before `MeshSwapApplied` of the new swap,
  the renderer is not restored), `ItemChanged` (the clothing piece or accessory underneath changed),
  `Overwritten` (coordinate load, outfit/clothing copy or accessory transfer replaced the slot; other plugins replace their data for it too).
  Not raised when a card or scene is (re)loaded.
- In events, use `e.Renderer` (null for parts that aren't worn); `e.Swap.Renderer` is not set.
- A `SwapMesh` that fails leaves an earlier swap on the renderer in place and raises no events.

`ownerGuid` is your plugin's GUID, so you can find your swaps again. `extraData` is saved and loaded with the swap and belongs to you.

### Example (soft dependency)
```csharp
[BepInDependency("org.njaecha.plugins.assetimport", BepInDependency.DependencyFlags.SoftDependency)]
public class MyPlugin : BaseUnityPlugin
{
    internal static bool HasAssetImport => Chainloader.PluginInfos.ContainsKey("org.njaecha.plugins.assetimport");

    public void Subdivide(ChaControl chaControl, SkinnedMeshRenderer renderer)
    {
        if (HasAssetImport) SwapWithAssetImport(chaControl, renderer);
    }

    // separate method, so AssetImport's assembly is only touched when it is installed
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SwapWithAssetImport(ChaControl chaControl, SkinnedMeshRenderer renderer)
    {
        Mesh source = AssetImport.MeshSwapApi.GetSwapMesh(chaControl, renderer)
                      ?? AssetImport.MeshSwapApi.GetOriginalMesh(chaControl, renderer);
        Mesh result = source.WithReadAccess(m => BuildSubdividedMesh(m)); // your code, keeps the mesh's own blendshapes

        var swap = AssetImport.MeshSwapApi.SwapMesh(chaControl, renderer, result, AssetImport.BlendShapeMode.Preserve, Info.Metadata.GUID);
        if (!swap.Success) Logger.LogWarning($"Mesh swap refused: {swap.Error}");
        Destroy(result);
    }
}
```

## References

This mod uses a [.NET 4.6.2 backport](https://github.com/Njaecha/AssimpNetter) of [AssimpNetter](https://github.com/Saalvage/AssimpNetter).