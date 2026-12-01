using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace LiSPSM.Editor
{
    /// <summary>
    /// Patches HDRP's shadow code so that it reads the LiSPSM map. One file changes,
    /// Runtime/Lighting/LightLoop/HDShadow.hlsl: it includes this package's Shaders/LiSPSMReceiver.hlsl, and
    /// GetDirectionalShadowAttenuation() uses the LiSPSM map wherever it covers a receiver, HDRP's cascades elsewhere.
    /// HDRP installed from the editor or a registry is read-only, so it is embedded first (copied into
    /// Packages/com.unity.render-pipelines.high-definition). Menu: Tools > LiSPSM.
    /// The patch is text-based: it applies to any HDRP whose HDShadow.hlsl has the lines written for HDRP 17.6.0, and
    /// refuses to touch any other.
    /// </summary>
    [InitializeOnLoad]
    public static class LiSPSMHdrpPatch
    {
        public const string HdrpPackageName = "com.unity.render-pipelines.high-definition";
        public const string ShadowFile = "Runtime/Lighting/LightLoop/HDShadow.hlsl";

        // GUID of Shaders/LiSPSMReceiver.hlsl: finds it wherever this package is (Packages/<name>, or copied into Assets).
        const string k_ReceiverGuid = "f90f9c7511dd4d24c916147db948e62f";
        const string k_PendingKey = "LiSPSM.HdrpPatch.PendingEmbed";
        const string k_CheckedKey = "LiSPSM.HdrpPatch.Checked";

        const string k_ContextInclude =
            "# include \"Packages/com.unity.render-pipelines.high-definition/Runtime/Lighting/Shadow/HDShadowContext.hlsl\"\n";
        const string k_IncludeComment =
            "// LiSPSM: perspective-warped shadow map for the main directional light (Tools > LiSPSM > Install HDRP Patch).\n";

        // A receiver include of any path, with the LiSPSM comment line above it if there is one.
        static readonly Regex s_ReceiverInclude = new Regex(
            "^(?://[^\\n]*LiSPSM[^\\n]*\\n)?[ \\t]*#[ \\t]*include[ \\t]+\"([^\"\\n]*LiSPSMReceiver\\.hlsl)\"[^\\n]*\\n",
            RegexOptions.Multiline);

        // End of GetDirectionalShadowAttenuation() in HDRP 17.6.0, after the normal flip (LF line endings).
        const string k_OriginalBody =
            "#if defined(DIRECTIONAL_SHADOW_ULTRA_LOW) || defined(DIRECTIONAL_SHADOW_LOW) || defined(DIRECTIONAL_SHADOW_MEDIUM)\n" +
            "    return EvalShadow_CascadedDepth_Dither(shadowContext, _ShadowmapCascadeAtlas, s_linear_clamp_compare_sampler, positionSS, positionWS, normalWS, shadowDataIndex, L);\n" +
            "#else\n" +
            "    return EvalShadow_CascadedDepth_Blend(shadowContext, _ShadowmapCascadeAtlas, s_linear_clamp_compare_sampler, positionSS, positionWS, normalWS, shadowDataIndex, L);\n" +
            "#endif\n" +
            "}\n";

        const string k_PatchedBody =
            "    float shadow = 1.0;\n" +
            "#if LISPSM_AVAILABLE\n" +
            "    // LiSPSM prototype: use the LiSPSM map where it covers the receiver, HDRP's cascades elsewhere.\n" +
            "    float lispsmShadow = 1.0;\n" +
            "    bool useLiSPSM = LiSPSM_TryGetDirectionalShadow(positionWS, normalWS, L, lispsmShadow);\n" +
            "    UNITY_BRANCH\n" +
            "    if (useLiSPSM)\n" +
            "    {\n" +
            "        // Keep HDRP's end of shadows: the fade of the last cascade, and the split/fade the shadowmask code reads.\n" +
            "        float alpha;\n" +
            "        int cascadeCount;\n" +
            "        int splitIndex = EvalShadow_GetSplitIndex(shadowContext, shadowDataIndex, positionWS, alpha, cascadeCount);\n" +
            "    #ifdef SHADOWS_SHADOWMASK\n" +
            "        shadowContext.shadowSplitIndex = splitIndex;\n" +
            "        shadowContext.fade = alpha;\n" +
            "    #endif\n" +
            "        shadow = splitIndex < 0 ? 1.0 : (splitIndex == cascadeCount - 1 ? lerp(lispsmShadow, 1.0, alpha) : lispsmShadow);\n" +
            "    }\n" +
            "    else\n" +
            "#endif\n" +
            "    {\n" +
            "#if defined(DIRECTIONAL_SHADOW_ULTRA_LOW) || defined(DIRECTIONAL_SHADOW_LOW) || defined(DIRECTIONAL_SHADOW_MEDIUM)\n" +
            "        shadow = EvalShadow_CascadedDepth_Dither(shadowContext, _ShadowmapCascadeAtlas, s_linear_clamp_compare_sampler, positionSS, positionWS, normalWS, shadowDataIndex, L);\n" +
            "#else\n" +
            "        shadow = EvalShadow_CascadedDepth_Blend(shadowContext, _ShadowmapCascadeAtlas, s_linear_clamp_compare_sampler, positionSS, positionWS, normalWS, shadowDataIndex, L);\n" +
            "#endif\n" +
            "    }\n" +
            "    return shadow;\n" +
            "}\n";

        public enum PatchState
        {
            /// <summary>HDRP is not installed in the project.</summary>
            HdrpMissing,
            /// <summary>Shaders/LiSPSMReceiver.hlsl is not in the project.</summary>
            ReceiverMissing,
            /// <summary>HDShadow.hlsl is HDRP's original code.</summary>
            NotPatched,
            /// <summary>HDShadow.hlsl is patched and includes this package's receiver.</summary>
            Patched,
            /// <summary>HDShadow.hlsl is patched but includes the receiver from another path (package moved or renamed).</summary>
            IncludeOutdated,
            /// <summary>HDShadow.hlsl matches neither the original nor the patched code (other HDRP version, other changes).</summary>
            Unrecognized,
        }

        public struct Status
        {
            public PatchState state;
            /// <summary>HDRP's files can be patched in place: embedded in the project (Packages/), or a local (file:) package.</summary>
            public bool embedded;
            public string hdrpVersion;
            /// <summary>HDRP's source as the Package Manager reports it (diagnostics).</summary>
            public string source;
            /// <summary>Folder HDRP resolves to (the embedded copy when embedded), or null.</summary>
            public string packageRoot;
            /// <summary>Full path of HDRP's HDShadow.hlsl, or null.</summary>
            public string shadowFilePath;
            /// <summary>Include path of the receiver the patch should use, or null.</summary>
            public string expectedInclude;
            /// <summary>Include path of the receiver HDShadow.hlsl uses now, or null.</summary>
            public string currentInclude;
            public string message;
        }

        // How long to wait after a domain reload for an embed that was still running, in seconds.
        const double k_PendingTimeout = 300.0;

        static EmbedRequest s_EmbedRequest;
        static double s_PendingDeadline;

        static LiSPSMHdrpPatch()
        {
            EditorApplication.delayCall += OnEditorLoaded;
            Events.registeringPackages += OnRegisteringPackages;
        }

        [MenuItem("Tools/LiSPSM/Install HDRP Patch", priority = 0)]
        static void InstallFromMenu() => Install(!Application.isBatchMode);

        [MenuItem("Tools/LiSPSM/Remove HDRP Patch", priority = 1)]
        static void RemoveFromMenu() => Remove(!Application.isBatchMode);

        [MenuItem("Tools/LiSPSM/Check HDRP Patch", priority = 2)]
        static void CheckFromMenu()
        {
            var status = GetStatus();
            if (status.state == PatchState.Patched)
                Debug.Log("LiSPSM: " + status.message);
            else
                Debug.LogWarning("LiSPSM: " + status.message);
        }

        /// <summary>True while HDRP is being embedded before the patch (the patch follows when it is done).</summary>
        public static bool IsInstalling => s_EmbedRequest != null || SessionState.GetBool(k_PendingKey, false);

        public static Status GetStatus() => GetStatus(PackageInfo.FindForPackageName(HdrpPackageName));

        // Paths come from the Package Manager, never from "<project>/Packages/<name>": Unity maps that path, relative or
        // absolute, to wherever the package is (Library/PackageCache included), so a file there seems to exist even when
        // HDRP is not embedded.
        static Status GetStatus(PackageInfo info)
        {
            var status = new Status();
            string root = info != null ? Path.GetFullPath(info.resolvedPath) : null;
            // Patched in place: an embedded HDRP (Packages/), or a local one (file:, such as a Graphics checkout). Any other
            // source resolves to Library/PackageCache, which Unity rebuilds and does not version: a patch would not last.
            status.embedded = info != null && (info.source == PackageSource.Embedded || info.source == PackageSource.Local);
            status.hdrpVersion = info != null ? info.version : "?";
            status.source = info != null ? info.source.ToString() : "none";
            status.packageRoot = root;

            string receiver = AssetDatabase.GUIDToAssetPath(k_ReceiverGuid);
            status.expectedInclude = string.IsNullOrEmpty(receiver) ? null : receiver;

            if (root == null)
                return Finish(status, PatchState.HdrpMissing, "HDRP is not installed in this project.");
            if (status.expectedInclude == null)
                return Finish(status, PatchState.ReceiverMissing,
                    "Shaders/LiSPSMReceiver.hlsl of the LiSPSM package was not found (GUID " + k_ReceiverGuid + ").");

            status.shadowFilePath = Path.Combine(root, ShadowFile);
            if (!File.Exists(status.shadowFilePath))
                return Finish(status, PatchState.Unrecognized, $"HDRP {status.hdrpVersion} has no {ShadowFile}: patch it by hand (see the README).");

            string text = Normalize(File.ReadAllText(status.shadowFilePath));
            var includes = s_ReceiverInclude.Matches(text);
            int patched = Count(text, k_PatchedBody);
            int original = Count(text, k_OriginalBody);
            int contextIncludes = Count(text, k_ContextInclude);
            string where = !status.embedded ? "read-only, not embedded" : info.source == PackageSource.Embedded ? "embedded" : "local";

            if (patched == 1 && original == 0 && includes.Count == 1)
            {
                status.currentInclude = includes[0].Groups[1].Value;
                if (status.currentInclude == status.expectedInclude)
                    return Finish(status, PatchState.Patched,
                        $"HDRP {status.hdrpVersion} ({where}) is patched: HDShadow.hlsl includes {status.currentInclude}.");
                return Finish(status, PatchState.IncludeOutdated,
                    $"HDRP {status.hdrpVersion} is patched, but HDShadow.hlsl includes {status.currentInclude} instead of " +
                    $"{status.expectedInclude}. Run Tools > LiSPSM > Install HDRP Patch to update it.");
            }
            if (patched == 0 && original == 1 && includes.Count == 0 && contextIncludes == 1)
                return Finish(status, PatchState.NotPatched,
                    $"HDRP {status.hdrpVersion} ({where}) is not patched for LiSPSM, so HDRP's cascades are used. " +
                    "Run Tools > LiSPSM > Install HDRP Patch.");
            return Finish(status, PatchState.Unrecognized,
                $"HDShadow.hlsl of HDRP {status.hdrpVersion} does not match the code this patch was written for (HDRP 17.6.0), " +
                "so it is left untouched. Patch it by hand (see the README).");
        }

        /// <summary>
        /// Patches HDRP, embedding it first when it is read-only (asynchronous: the patch is applied once the Package
        /// Manager has embedded it, after a domain reload if one happens in between). False if nothing was started.
        /// </summary>
        public static bool Install(bool interactive)
        {
            if (IsInstalling)
            {
                Debug.Log("LiSPSM: HDRP is being embedded; the patch follows when it is done.");
                return true;
            }
            var status = GetStatus();
            switch (status.state)
            {
                case PatchState.Patched:
                    Debug.Log("LiSPSM: " + status.message);
                    return true;
                case PatchState.NotPatched:
                case PatchState.IncludeOutdated:
                    break;
                default:
                    Debug.LogError("LiSPSM: " + status.message);
                    return false;
            }

            if (status.embedded)
                return Apply(status);

            if (interactive && !EditorUtility.DisplayDialog("LiSPSM: Install HDRP Patch",
                    $"HDRP {status.hdrpVersion} is installed read-only. The patch first embeds it: the Package Manager copies it " +
                    $"into Packages/{HdrpPackageName} and Unity reimports it, which can take several minutes.\n\n" +
                    $"Then one file changes: {ShadowFile}.",
                    "Embed and Patch", "Cancel"))
                return false;

            Debug.Log($"LiSPSM: embedding HDRP {status.hdrpVersion} into Packages/{HdrpPackageName}...");
            SessionState.SetBool(k_PendingKey, true);
            s_EmbedRequest = Client.Embed(HdrpPackageName);
            EditorApplication.update += WaitForEmbed;
            return true;
        }

        /// <summary>
        /// Restores HDRP's original HDShadow.hlsl. Interactive: also offers to delete the embedded HDRP, so that the
        /// project goes back to the version its manifest names.
        /// </summary>
        public static bool Remove(bool interactive)
        {
            var status = GetStatus();
            switch (status.state)
            {
                case PatchState.NotPatched:
                    Debug.Log("LiSPSM: HDRP is not patched.");
                    break;
                case PatchState.Patched:
                case PatchState.IncludeOutdated:
                    if (!Restore(status))
                        return false;
                    Debug.Log("LiSPSM: HDRP's original HDShadow.hlsl is restored.");
                    break;
                default:
                    Debug.LogError("LiSPSM: " + status.message +
                        " Remove HDRP Patch only undoes the installer's own patch: undo a hand-made one by hand.");
                    return false;
            }

            string embeddedRoot = status.packageRoot;
            if (interactive && status.source == nameof(PackageSource.Embedded) && EditorUtility.DisplayDialog(
                    "LiSPSM: Remove HDRP Patch",
                    $"HDRP is still embedded in {embeddedRoot}. Delete that copy, so that the project uses the HDRP " +
                    "version named in Packages/manifest.json again?\n\nKeep it if you changed other HDRP files.",
                    "Delete Embedded HDRP", "Keep It"))
            {
                bool deleted = FileUtil.DeleteFileOrDirectory(embeddedRoot) && !Directory.Exists(embeddedRoot);
                Client.Resolve();
                if (deleted)
                    Debug.Log($"LiSPSM: deleted the embedded HDRP ({embeddedRoot}).");
                else
                    Debug.LogError($"LiSPSM: {embeddedRoot} could not be deleted completely (a file in use?). " +
                        "Close what uses it and delete the folder by hand.");
            }
            AssetDatabase.Refresh();
            return true;
        }

        // Writes HDRP's original code back (no asset refresh).
        static bool Restore(Status status) => Write(status.shadowFilePath, text =>
        {
            text = s_ReceiverInclude.Replace(text, "");
            return text.Replace(k_PatchedBody, k_OriginalBody);
        });

        // Raised before the package list changes, while this code and the receiver are still loaded. Without the receiver,
        // a patched HDShadow.hlsl would include a missing file and every HDRP shader would fail to compile.
        static void OnRegisteringPackages(PackageRegistrationEventArgs args)
        {
            var self = PackageInfo.FindForAssembly(typeof(LiSPSMHdrpPatch).Assembly);
            if (self == null)
                return;
            bool leaving = false;
            foreach (var package in args.removed)
                leaving |= package.name == self.name;
            foreach (var package in args.changedTo)
                leaving |= package.name == self.name && package.assetPath != self.assetPath;
            if (!leaving)
                return;
            var status = GetStatus();
            if ((status.state == PatchState.Patched || status.state == PatchState.IncludeOutdated) && Restore(status))
                Debug.Log("LiSPSM: the package is being removed, so HDRP's original HDShadow.hlsl is restored. " +
                    $"HDRP stays embedded in Packages/{HdrpPackageName}; delete that folder to go back to the manifest's HDRP.");
        }

        static void OnEditorLoaded()
        {
            if (SessionState.GetBool(k_PendingKey, false))
            {
                // Usually the domain reload that follows the embed: wait until the Package Manager has registered it.
                if (s_EmbedRequest == null)
                    WaitForRegisteredEmbed();
                return;
            }
            if (SessionState.GetBool(k_CheckedKey, false))
                return;
            SessionState.SetBool(k_CheckedKey, true);
            var status = GetStatus();
            if (status.state != PatchState.Patched && status.state != PatchState.HdrpMissing)
                Debug.LogWarning("LiSPSM: " + status.message);
        }

        static void WaitForEmbed()
        {
            if (s_EmbedRequest != null && !s_EmbedRequest.IsCompleted)
                return;
            EditorApplication.update -= WaitForEmbed;
            var request = s_EmbedRequest;
            s_EmbedRequest = null;
            if (request == null)
                return;
            if (request.Status != StatusCode.Success)
            {
                SessionState.SetBool(k_PendingKey, false);
                Debug.LogError($"LiSPSM: the Package Manager could not embed HDRP ({request.Error?.message}), so it is not " +
                    "patched. HDRP must be a direct dependency in Packages/manifest.json; otherwise embed it by hand " +
                    "(see the README, Patching HDRP by hand) and run Install HDRP Patch again.");
                return;
            }
            // The files are in Packages/ now, but until the Package Manager registers the embedded HDRP, Unity still maps
            // that path to the previous copy (Library/PackageCache): writing now could patch the wrong file.
            WaitForRegisteredEmbed();
        }

        static void WaitForRegisteredEmbed()
        {
            s_PendingDeadline = EditorApplication.timeSinceStartup + k_PendingTimeout;
            EditorApplication.update -= PollRegisteredEmbed;
            EditorApplication.update += PollRegisteredEmbed;
        }

        static void PollRegisteredEmbed()
        {
            var info = PackageInfo.FindForPackageName(HdrpPackageName);
            bool registered = info != null && info.source == PackageSource.Embedded;
            if ((!registered || EditorApplication.isUpdating || EditorApplication.isCompiling) &&
                EditorApplication.timeSinceStartup < s_PendingDeadline)
                return;
            EditorApplication.update -= PollRegisteredEmbed;
            SessionState.SetBool(k_PendingKey, false);
            if (!registered)
            {
                Debug.LogError("LiSPSM: the Package Manager did not register the embedded HDRP in time, so it is not patched. " +
                    "Run Tools > LiSPSM > Install HDRP Patch again.");
                return;
            }
            var status = GetStatus(info);
            if (status.state == PatchState.Patched)
                Debug.Log("LiSPSM: " + status.message);
            else if (status.state == PatchState.NotPatched || status.state == PatchState.IncludeOutdated)
                Apply(status);
            else
                Debug.LogError("LiSPSM: " + status.message);
        }

        static bool Apply(Status status)
        {
            string include = status.expectedInclude;
            // An include of a file that is gone (the Assets/LiSPSM prototype deleted before migrating) broke HDRP's
            // shaders when the editor started, and HDRP stays broken in that session even once they compile again.
            bool includeWasMissing = status.state == PatchState.IncludeOutdated
                && !string.IsNullOrEmpty(status.currentInclude) && !File.Exists(status.currentInclude);
            bool ok = Write(status.shadowFilePath, text =>
            {
                text = s_ReceiverInclude.Replace(text, "");
                if (Count(text, k_PatchedBody) == 0)
                    text = text.Replace(k_OriginalBody, k_PatchedBody);
                if (Count(text, k_PatchedBody) != 1 || Count(text, k_ContextInclude) != 1)
                    return null;
                return text.Replace(k_ContextInclude, k_ContextInclude + k_IncludeComment + "# include \"" + include + "\"\n");
            });
            if (!ok)
                return false;
            AssetDatabase.Refresh();
            var after = GetStatus();
            if (after.state != PatchState.Patched)
            {
                Debug.LogError("LiSPSM: the patch did not apply. " + after.message);
                return false;
            }
            Debug.Log("LiSPSM: " + after.message + " HDRP's shaders recompile as they are used.");
            if (includeWasMissing)
                Debug.LogWarning("LiSPSM: HDShadow.hlsl included " + status.currentInclude + ", which no longer exists, so "
                    + "HDRP may have failed to start in this editor session (black views, 'Blitter is already initialized' "
                    + "errors). Restart the editor if so.");
            return true;
        }

        // Rewrites the file from its LF-normalized text, keeping its line endings. change returns null to leave it untouched.
        static bool Write(string path, Func<string, string> change)
        {
            try
            {
                string raw = File.ReadAllText(path);
                bool crlf = raw.Contains("\r\n");
                string text = change(Normalize(raw));
                if (text == null)
                {
                    Debug.LogError("LiSPSM: " + path + " does not have the expected HDRP code; it is left untouched.");
                    return false;
                }
                if (crlf)
                    text = text.Replace("\n", "\r\n");
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                File.WriteAllText(path, text, new UTF8Encoding(false));
                return true;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                Debug.LogError("LiSPSM: could not write " + path);
                return false;
            }
        }

        static string Normalize(string text) => text.Replace("\r\n", "\n");

        static int Count(string text, string part)
        {
            int count = 0;
            for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal))
                count++;
            return count;
        }

        static Status Finish(Status status, PatchState state, string message)
        {
            status.state = state;
            status.message = message;
            return status;
        }
    }
}
