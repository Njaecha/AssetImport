using System;
using HarmonyLib;
using MonoMod.RuntimeDetour;
using UnityEngine;

namespace AssetImport
{
    /// <summary>
    /// Makes meshes readable while a scope is open, even if they are marked isReadable = false (common for vanilla KKS meshes).
    /// Technique taken from PregnancyPlus (tools/NativeDetourMesh.cs): a native detour replaces the getter of Unity's internal
    /// Mesh.canAccess with one returning true; Unity's managed getters then return the mesh data.
    /// <para>
    /// The detour is only active inside <see cref="Force"/> scopes (reference-counted, main thread only) and removed right after,
    /// so other plugins that detour the same method (PregnancyPlus) never see ours outside of a read.
    /// </para>
    /// </summary>
    public static class MeshReadAccess
    {
        private static NativeDetour _detour;
        private static int _depth;
        private static bool _failed;

        /// <summary>
        /// Opens a scope in which every mesh is readable. Dispose it as soon as the reads are done.
        /// </summary>
        public static IDisposable Force()
        {
            if (_depth++ == 0) Apply();
            return new Scope();
        }

        /// <summary>Whether a scope is currently open and the detour is active.</summary>
        public static bool Active => _depth > 0 && _detour != null && !_failed;

        private static void Apply()
        {
            if (_failed) return;
            try
            {
                if (_detour == null)
                {
                    _detour = new NativeDetour(
                        AccessTools.PropertyGetter(typeof(Mesh), "canAccess"),
                        AccessTools.Method(typeof(MeshReadAccess), nameof(CanAccess)),
                        new NativeDetourConfig { ManualApply = true });
                }
                _detour.Apply();
            }
            catch (Exception ex)
            {
                _failed = true;
                AssetImport.Logger.LogError($"Could not make meshes readable (Mesh.canAccess detour failed): {ex}");
            }
        }

        private static void Undo()
        {
            if (_failed || _detour == null) return;
            try
            {
                _detour.Undo();
            }
            catch (Exception ex)
            {
                AssetImport.Logger.LogError($"Could not remove the Mesh.canAccess detour: {ex}");
            }
        }

        /// <summary>Replacement for the instance getter Mesh.canAccess.</summary>
        private static bool CanAccess(Mesh self) => true;

        private sealed class Scope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (--_depth == 0) Undo();
            }
        }
    }
}
