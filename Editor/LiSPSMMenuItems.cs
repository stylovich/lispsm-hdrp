using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace LiSPSM.Editor
{
    static class LiSPSMMenuItems
    {
        /// <summary>A global Custom Pass Volume at Before Rendering with a LiSPSM Shadow Pass, as the pass needs.</summary>
        [MenuItem("GameObject/Volume/LiSPSM Shadows", priority = 32)]
        static void CreateVolume(MenuCommand menuCommand)
        {
            // From the Hierarchy's context menu Unity calls this once per selected object: create a single volume.
            var selected = Selection.gameObjects;
            if (selected.Length > 1 && menuCommand.context != null && menuCommand.context != selected[0])
                return;

            // Every LiSPSM pass renders its own map for every camera, and the receiver reads whichever was bound last.
            foreach (var existing in Object.FindObjectsByType<CustomPassVolume>(FindObjectsInactive.Include))
            {
                foreach (var pass in existing.customPasses)
                {
                    if (pass is LiSPSMShadowPass)
                    {
                        Selection.activeGameObject = existing.gameObject;
                        EditorGUIUtility.PingObject(existing.gameObject);
                        Debug.LogWarning($"LiSPSM: '{existing.name}' already has a LiSPSM Shadow Pass; one per scene is enough.", existing);
                        return;
                    }
                }
            }

            var go = new GameObject("LiSPSM Shadows");
            GameObjectUtility.SetParentAndAlign(go, menuCommand.context as GameObject);
            GameObjectUtility.EnsureUniqueNameForSibling(go);
            var volume = go.AddComponent<CustomPassVolume>();
            volume.isGlobal = true;
            volume.injectionPoint = CustomPassInjectionPoint.BeforeRendering;
            volume.AddPassOfType<LiSPSMShadowPass>().name = "LiSPSM";
            Undo.RegisterCreatedObjectUndo(go, "Create LiSPSM Shadows");
            Selection.activeGameObject = go;

            var status = LiSPSMHdrpPatch.GetStatus();
            if (status.state != LiSPSMHdrpPatch.PatchState.Patched && !LiSPSMHdrpPatch.IsInstalling)
                Debug.LogWarning("LiSPSM: " + status.message, go);
        }
    }
}
