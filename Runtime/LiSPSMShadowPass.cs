using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.Rendering.RendererUtils;

namespace LiSPSM
{
    public enum LiSPSMPassMode
    {
        /// <summary>HDRP cascades only.</summary>
        Off = 0,
        /// <summary>Perspective-warped shadow map focused on the visible body B.</summary>
        LiSPSM = 1,
        /// <summary>Same focusing on B without the warp (baseline for comparisons).</summary>
        Uniform = 2,
    }

    public enum LiSPSMFilter
    {
        Hard = 0,
        Tent3x3 = 1,
        Tent5x5 = 2,
        Tent7x7 = 3,
    }

    public enum LiSPSMDebugView
    {
        None = 0,
        /// <summary>Darkens every other block of shadow-map texels to show the texel density on screen.</summary>
        TexelChecker = 1,
    }

    /// <summary>
    /// Renders a Light Space Perspective Shadow Map for HDRP's main directional light and publishes it to the patched
    /// HDRP shadow code (GetDirectionalShadowAttenuation), which uses it wherever it covers a receiver and falls back to
    /// HDRP's cascades elsewhere. Put it in a global Custom Pass Volume at injection point Before Rendering (HDRP never
    /// asks a pass registered with CustomPassVolume.RegisterGlobalCustomPass for culling parameters, so such a pass
    /// culls nothing and leaves HDRP's cascades in use).
    /// HDRP's own directional shadows must stay enabled on the light (the receiver code is only reached for shadowed lights).
    /// </summary>
    [Serializable]
    public class LiSPSMShadowPass : CustomPass
    {
        [Tooltip("Off = HDRP cascades. LiSPSM = perspective-warped map. Uniform = same focusing without warp (baseline).")]
        public LiSPSMPassMode mode = LiSPSMPassMode.LiSPSM;

        [Tooltip("Choice of the warp parameter n. Lloyd falls off to uniform when the camera looks toward or away from the light.")]
        public LiSPSMFalloff falloff = LiSPSMFalloff.Lloyd;

        [Tooltip("Shadow map size in texels (square, 256 to 8192).")]
        public int resolution = 4096;

        [Tooltip("Multiplies the n computed for each camera: above 1 weakens the warp (towards uniform), below 1 strengthens it. For a tiny camera near plane, use Pseudo Near instead.")]
        [Min(0.001f)] public float nScale = 1f;

        [Tooltip("Pseudo near plane in meters (0 = off). The warp is optimized as if the view started at this depth, so a tiny camera near plane (the Scene view's dynamic clipping, about 0.03 m) does not spend most texels on the first meter. No effect on cameras whose near plane is farther.")]
        [Min(0f)] public float pseudoNear = 0.3f;

        [Tooltip("Shadow distance in meters. 0 = the Max Shadow Distance of HDRP's Shadows volume override.")]
        [Min(0f)] public float shadowDistance = 0f;

        public LiSPSMFilter filter = LiSPSMFilter.Tent7x7;

        [Tooltip("Multiplies the light's Normal Bias, applied in local shadow texels.")]
        [Min(0f)] public float normalBiasScale = 1f;

        [Tooltip("Multiplies the light's Slope Scale Depth Bias (rasterizer bias while rendering casters).")]
        [Min(0f)] public float slopeBiasScale = 1f;

        [Tooltip("Receiver offset toward the light, in local shadow texels.")]
        [Min(0f)] public float lightBiasTexels = 0f;

        [Tooltip("Constant receiver depth bias in device depth units (HDRP uses 1/65536).")]
        public float depthBias = 1f / 65536f;

        [Tooltip("Where LiSPSM texels are longer than the uniform map's (far from the camera, grazing light), bring the receiver's normal offset and the tent filter's radius back toward limits in meters, so thin shadows leak and shift much less. Where neighbouring texel centres are no farther apart than the uniform map's (near the camera, everywhere in Uniform mode with Auto limits) nothing changes. With very long texels both can stay above their limits: the offset never drops below what a flat receiver needs to stay free of acne, and tents never narrow below 0.75 texel. Off = both scale with the local texel everywhere (previous behaviour).")]
        public bool limitInMeters = true;

        [Tooltip("Receiver normal offset limit in meters. 0 = Auto: the uniform map's offset for the current view (the light's Normal Bias x Normal Bias Scale x sqrt(2) x the longer side of the uniform map's texel, about 7.7 mm in Sponza at 4096). Where the texel-sized offset is larger it drops to this value, or to what a flat receiver biased along the shading normal needs to stay free of acne with the chosen filter and slope bias, whichever is larger. In deferred that normal is the normal map's, so faint acne remains possible on normal-mapped surfaces. A value below the texel-sized offset near the camera limits it there too.")]
        [Min(0f)] public float maxNormalOffset = 0f;

        [Tooltip("Tent filter radius limit in meters along each shadow-map axis. 0 = Auto: the uniform map's radius for the chosen filter and the current view (about 2.1 x 2.6 cm for Tent 7x7 in Sponza at 4096). Where the tent would reach further it is narrowed without seams, down to 0.75 texel (about as sharp as Hard). No effect on Hard. A value below the tent radius near the camera narrows it there too.")]
        [Min(0f)] public float maxFilterRadius = 0f;

        [Tooltip("Texels left empty on every side of the focused region, so filter kernels stay inside the map.")]
        [Min(0f)] public float marginTexels = 4f;

        public LiSPSMDebugView debugView = LiSPSMDebugView.None;

        [Tooltip("Checker block size in shadow texels for the Texel Checker debug view.")]
        [Min(1f)] public float checkerTexels = 16f;

        [Tooltip("Layers rendered into the LiSPSM map (intersected with each camera's culling mask).")]
        public LayerMask casterLayers = ~0;

        public bool includeSceneView = true;

        [Tooltip("Directional light to use. Empty = HDRP's main directional light. It must be the light HDRP shadows, otherwise the cascades are used.")]
        public Light lightOverride;

        /// <summary>Setup of the last game camera (or scene camera when no game camera rendered), for inspection.</summary>
        [NonSerialized] public LiSPSMResult lastResult;
        [NonSerialized] public int executedCount;
        public string lastCameraName => m_LastCamera != null ? m_LastCamera.name : null;

        class Frame
        {
            /// <summary>Matrix computed and casters culled during render <see cref="renderIndex"/>.</summary>
            public bool valid;
            public uint renderIndex;
            public LiSPSMResult result;
            public CullingResults casters;
            public Light light;
            /// <summary>Directional light HDRP shadowed for this camera during its last render.</summary>
            public Light hdrpSun;
        }

        // Created lazily: ShaderTagId cannot be built while the volume is being deserialized (static field initializers run then).
        static ShaderTagId s_ShadowCasterTag;
        static bool s_ShadowCasterTagReady;
        static ShaderTagId ShadowCasterTag
        {
            get
            {
                if (!s_ShadowCasterTagReady)
                {
                    s_ShadowCasterTag = new ShaderTagId("ShadowCaster");
                    s_ShadowCasterTagReady = true;
                }
                return s_ShadowCasterTag;
            }
        }

        const string k_CasterShaderName = "Hidden/LiSPSM/Caster";
        // Material in the package's Resources folder: keeps the caster shader and its instancing variants in player builds.
        const string k_CasterMaterialResource = "LiSPSM_Caster";

        static readonly int s_CasterVP = Shader.PropertyToID("_LiSPSM_CasterVP");
        static bool s_ReportedMissingShader, s_ReportedResidentDrawer, s_ReportedShadowmask;

        readonly Dictionary<Camera, Frame> m_Frames = new Dictionary<Camera, Frame>();
        readonly List<Camera> m_DeadCameras = new List<Camera>();
        readonly Vector3[] m_Corners = new Vector3[8];
        readonly Plane[] m_Planes = new Plane[6];

        Shader m_CasterShader;
        double m_ShaderLookupTime = double.NegativeInfinity;
        RTHandle m_ShadowMap;
        int m_AllocatedResolution;
        Camera m_LastCamera;
        Light m_ReportedLightMismatch;

        Bounds m_SceneBounds;
        bool m_HasSceneBounds;
        double m_SceneBoundsTime = double.NegativeInfinity;

        Light m_FoundLight;
        double m_FoundLightTime = double.NegativeInfinity;

        int ClampedResolution => Mathf.Clamp(resolution, 256, 8192);

        protected override void Setup(ScriptableRenderContext renderContext, CommandBuffer cmd)
        {
            LiSPSMGlobals.EnsureInitialized();
            m_CasterShader = LoadCasterShader();
            m_ShaderLookupTime = Time.realtimeSinceStartupAsDouble;
            LiSPSMGlobals.PushDisabled(cmd);
        }

        // Also called by HDRP's finalizer of dropped instances, on the finalizer thread: no Unity API here.
        protected override void Cleanup()
        {
            var map = m_ShadowMap;
            m_ShadowMap = null;
            m_AllocatedResolution = 0;
            m_Frames.Clear();
            LiSPSMGlobals.Release(map);
        }

        static Shader LoadCasterShader()
        {
            var material = Resources.Load<Material>(k_CasterMaterialResource);
            var shader = material != null ? material.shader : null;
            if (shader == null)
                shader = Shader.Find(k_CasterShaderName);
            if (shader == null && !s_ReportedMissingShader)
            {
                s_ReportedMissingShader = true;
                Debug.LogError($"LiSPSM: shader '{k_CasterShaderName}' not found (Resources/{k_CasterMaterialResource}.mat of the LiSPSM package keeps it in builds). Using HDRP's cascades.");
            }
            return shader;
        }

        // HDRP calls this while it culls the camera, every frame and only for the cameras it is about to run the pass for
        // (pass and volume enabled, camera covered by the volume, Custom Pass frame setting on). Culling the casters here
        // makes the pass work from the first frame it runs, whatever turned it on. HDRP's shared culling parameters are
        // left untouched: every other custom pass on the camera draws from them.
        protected override void AggregateCullingParameters(ref ScriptableCullingParameters cullingParameters, HDCamera hdCamera)
        {
            // Kept in every mode: Execute records the camera's shadowed light on it, which the first LiSPSM frame uses.
            var frame = GetFrame(hdCamera.camera);
            // Already culled in this Render call (a later XR multi-pass view of the camera): that cull serves it too.
            if (frame.valid && frame.renderIndex == LiSPSMGlobals.RenderIndex)
                return;
            frame.valid = false;
            if (!LiSPSMGlobals.TryGetCullContext(hdCamera.camera, out var context))
                return;
            // Runs inside HDRP's culling: an exception here must not break the frame (the camera keeps the cascades).
            try
            {
                CullCasters(context, hdCamera, frame);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        // The context is the one HDRP passed to beginCameraRendering right before it started culling this camera. The cull
        // runs on a proxy camera set up like this one, so the camera's own CullingGroups (HDRP's decals and planar probes)
        // and terrain state keep the results of HDRP's cull, which ran just before.
        void CullCasters(ScriptableRenderContext context, HDCamera hdCamera, Frame frame)
        {
            var cam = hdCamera.camera;
            if (!ComputeFrame(hdCamera, frame) || !cam.TryGetCullingParameters(out var view))
                return;
            if (!LiSPSMGlobals.GetCullProxy(cam).TryGetCullingParameters(out var p))
                return;

            // LOD selection exactly as for the camera (the proxy has no target texture, so its pixel height can differ).
            p.lodParameters = view.lodParameters;
            p.cullingOptions = CullingOptions.None;
            p.cullingMask = unchecked((uint)(casterLayers.value & cam.cullingMask));
            p.cullingMatrix = frame.result.worldToShadow;
            LiSPSMMath.ExtractCasterCullingPlanes(frame.result.worldToShadow, m_Planes);
            for (int i = 0; i < m_Planes.Length; i++)
                p.SetCullingPlane(i, m_Planes[i]);
            p.cullingPlaneCount = m_Planes.Length;
            frame.casters = context.Cull(ref p);
            frame.renderIndex = LiSPSMGlobals.RenderIndex;
            frame.valid = true;
        }

        protected override void Execute(CustomPassContext ctx)
        {
            var cmd = ctx.cmd;
            var cam = ctx.hdCamera.camera;
            if (!m_Frames.TryGetValue(cam, out var frame))
            {
                LiSPSMGlobals.PushDisabled(cmd);
                return;
            }

            // HDRP has picked this camera's shadowed directional light by now; the next cull of this camera uses it.
            var hdrp = RenderPipelineManager.currentPipeline as HDRenderPipeline;
            frame.hdrpSun = hdrp != null ? hdrp.GetMainLight() : null;

            if (mode == LiSPSMPassMode.Off || m_CasterShader == null || !frame.valid || frame.renderIndex != LiSPSMGlobals.RenderIndex)
            {
                LiSPSMGlobals.PushDisabled(cmd);
                return;
            }
            if (frame.light != frame.hdrpSun)
            {
                // The receiver code runs for the light HDRP shadows; a map rendered for another light would be wrong there.
                if (m_ReportedLightMismatch != frame.light && lightOverride != null)
                {
                    m_ReportedLightMismatch = frame.light;
                    Debug.LogWarning($"LiSPSM: '{frame.light.name}' is not the directional light HDRP shadows for camera '{cam.name}'. Using HDRP's cascades.");
                }
                LiSPSMGlobals.PushDisabled(cmd);
                return;
            }

            int res = EnsureShadowMap();

            float normalBias = 0.75f, slopeBias = 0.5f;
            if (frame.light.TryGetComponent<HDAdditionalLightData>(out var lightData))
            {
                normalBias = lightData.normalBias;
                slopeBias = lightData.slopeBias;
            }
            float normalBiasTexels = normalBias * normalBiasScale;
            // Casters' slope-scaled raster bias, in multiples of the largest depth slope per texel. The receiver's offset
            // limit computes what flat receivers need from the same value.
            float slopeFactor = 5f * slopeBias * slopeBiasScale;

            // Casters and receivers both use camera-relative positions (HDRP's camera constants are bound at Before Rendering),
            // so precision does not depend on the distance to the world origin.
            Matrix4x4 rel = frame.result.worldToShadowRelative;
            Vector3 delta = ctx.hdCamera.mainViewConstants.worldSpaceCameraPos - frame.result.origin;
            if (delta.sqrMagnitude > 0f)
                rel *= Matrix4x4.Translate(delta);

            using (new CustomPassUtils.DisableSinglePassRendering(ctx))
            {
                CoreUtils.SetRenderTarget(cmd, m_ShadowMap, ClearFlag.Depth);
                cmd.SetViewport(new Rect(0, 0, res, res));
                cmd.SetGlobalMatrix(s_CasterVP, GL.GetGPUProjectionMatrix(rel, true));
                // Same rasterizer bias as HDRP's directional shadows: constant 1, slope 5 x the light's slope bias.
                cmd.SetGlobalDepthBias(1f, slopeFactor);

                bool lightLayers = ctx.hdCamera.frameSettings.IsEnabled(FrameSettingsField.LightLayers);
                var desc = new RendererListDesc(ShadowCasterTag, frame.casters, cam)
                {
                    renderQueueRange = RenderQueueRange.all,
                    sortingCriteria = SortingCriteria.None,
                    rendererConfiguration = PerObjectData.None,
                    layerMask = casterLayers.value & cam.cullingMask,
                    // Like HDRP's shadows: with light layers on, only renderers in the light's shadow layers cast.
                    renderingLayerMask = lightLayers ? unchecked((uint)frame.light.renderingLayerMask) : uint.MaxValue,
                    overrideShader = m_CasterShader,
                    overrideShaderPassIndex = 0,
                    excludeObjectMotionVectors = false,
                };
                CoreUtils.DrawRendererList(cmd, ctx.renderContext.CreateRendererList(desc));
                cmd.SetGlobalDepthBias(0f, 0f);
            }

            var constants = new LiSPSMReceiverConstants
            {
                worldToShadow = GL.GetGPUProjectionMatrix(rel, false),
                params0 = new Vector4(1f, normalBiasTexels, depthBias, 0.5f),
                params1 = new Vector4((float)filter, lightBiasTexels, (float)debugView, checkerTexels),
                shadowMapSize = new Vector4(1f / res, 1f / res, res, res),
                limits = ReceiverLimits(frame.result.uniformTexel, normalBiasTexels, slopeFactor),
            };
            cmd.SetGlobalTexture(LiSPSMGlobals.ShadowMapId, m_ShadowMap);
            ConstantBuffer.PushGlobal(cmd, constants, LiSPSMGlobals.ConstantsId);
            executedCount++;
        }

        /// <summary>
        /// _LiSPSM_Limits (LiSPSMReceiver.hlsl): x normal offset limit (m), y slope factor of the casters' raster bias,
        /// z, w tent radius limit along the map's u and v axes (m). The Auto values are the uniform map's own offset and
        /// tent radius, 0.1 % larger so that float rounding never limits anything where the local texel is the uniform one.
        /// </summary>
        Vector4 ReceiverLimits(Vector2 uniformTexel, float normalBiasTexels, float slopeFactor)
        {
            const float noLimit = 1e9f, autoTolerance = 1.001f;
            var limits = new Vector4(noLimit, slopeFactor, noLimit, noLimit);
            if (!limitInMeters)
                return limits;

            bool autoValid = uniformTexel.x > 0f && uniformTexel.y > 0f && float.IsFinite(uniformTexel.x) && float.IsFinite(uniformTexel.y);
            if (maxNormalOffset > 0f)
                limits.x = maxNormalOffset;
            else if (autoValid)
                limits.x = autoTolerance * normalBiasTexels * 1.41421356f * Mathf.Max(uniformTexel.x, uniformTexel.y);

            if (maxFilterRadius > 0f)
            {
                limits.z = maxFilterRadius;
                limits.w = maxFilterRadius;
            }
            else if (autoValid)
            {
                float halfWidth = filter == LiSPSMFilter.Tent3x3 ? 1.5f : filter == LiSPSMFilter.Tent5x5 ? 2.5f : 3.5f;
                limits.z = autoTolerance * halfWidth * uniformTexel.x;
                limits.w = autoTolerance * halfWidth * uniformTexel.y;
            }
            return limits;
        }

        bool ComputeFrame(HDCamera hdCamera, Frame frame)
        {
            var cam = hdCamera.camera;
            if (mode == LiSPSMPassMode.Off || !IsSupportedCamera(cam))
                return false;

            if (m_CasterShader == null)
            {
                // Resources.Load and Shader.Find are not free: retry a failed lookup at most once per second.
                double now = Time.realtimeSinceStartupAsDouble;
                if (now - m_ShaderLookupTime >= 1.0)
                {
                    m_ShaderLookupTime = now;
                    m_CasterShader = LoadCasterShader();
                }
            }
            if (m_CasterShader == null)
            {
                frame.result = default;
                frame.result.status = "Caster shader Hidden/LiSPSM/Caster not found";
                Publish(cam, frame.result);
                return false;
            }

            // The override caster shader has no DOTS instancing variant, so it cannot draw BatchRendererGroup batches.
            if (IGPUResidentRenderPipeline.IsGPUResidentDrawerEnabled())
            {
                if (!s_ReportedResidentDrawer)
                {
                    s_ReportedResidentDrawer = true;
                    Debug.LogWarning("LiSPSM: the GPU Resident Drawer is on; its renderers cannot be drawn into the LiSPSM map. Using HDRP's cascades.");
                }
                frame.result = default;
                frame.result.status = "GPU Resident Drawer is on (not supported)";
                Publish(cam, frame.result);
                return false;
            }

            var light = ResolveLight(frame);
            if (light == null)
            {
                frame.result = default;
                frame.result.status = "No shadow-casting directional light";
                Publish(cam, frame.result);
                return false;
            }
            if (UsesShadowmaskMode(light))
            {
                if (!s_ReportedShadowmask)
                {
                    s_ReportedShadowmask = true;
                    Debug.LogWarning($"LiSPSM: '{light.name}' is in Shadowmask mode, where lightmapped objects cast only baked shadows; the LiSPSM map cannot leave them out. Using HDRP's cascades.");
                }
                frame.result = default;
                frame.result.status = "Light in Shadowmask mode (not supported)";
                Publish(cam, frame.result);
                return false;
            }

            float maxDistance = shadowDistance;
            if (maxDistance <= 0f)
            {
                var settings = hdCamera.volumeStack != null ? hdCamera.volumeStack.GetComponent<HDShadowSettings>() : null;
                maxDistance = settings != null ? settings.maxShadowDistance.value : 150f;
            }
            float near = cam.nearClipPlane;
            float far = Mathf.Min(maxDistance, cam.farClipPlane);
            if (!(far > near))
                return false;

            LiSPSMMath.GetFrustumCornersWS(cam, near, far, m_Corners);
            UpdateSceneBounds();

            Transform t = cam.transform;
            float tanY = Mathf.Tan(0.5f * cam.fieldOfView * Mathf.Deg2Rad);
            var input = new LiSPSMInput
            {
                eye = t.position,
                viewDir = t.forward,
                viewRight = t.right,
                viewUp = t.up,
                tanHalfFovY = tanY,
                tanHalfFovX = tanY * cam.aspect,
                frustumCorners = m_Corners,
                lightDir = light.transform.forward,
                clipBodyToBounds = m_HasSceneBounds,
                bodyBounds = m_SceneBounds,
                extrudeToCasters = false,
                cameraNear = near,
                pseudoNear = pseudoNear,
                nScale = nScale,
                mode = mode == LiSPSMPassMode.Uniform ? LiSPSMWarpMode.Uniform : LiSPSMWarpMode.LiSPSM,
                falloff = falloff,
                resolution = ClampedResolution,
                marginTexels = marginTexels,
            };
            LiSPSMMath.Compute(input, ref frame.result);
            Publish(cam, frame.result);
            if (!frame.result.valid)
                return false;

            frame.light = light;
            return true;
        }

        void Publish(Camera cam, in LiSPSMResult result)
        {
            if (cam.cameraType == CameraType.Game || m_LastCamera == null || m_LastCamera == cam)
            {
                lastResult = result;
                m_LastCamera = cam;
            }
        }

        bool IsSupportedCamera(Camera cam)
        {
            if (cam == null || cam.orthographic)
                return false;
            if (cam.cameraType == CameraType.Game)
                return true;
            return cam.cameraType == CameraType.SceneView && includeSceneView;
        }

        Frame GetFrame(Camera cam)
        {
            if (m_Frames.TryGetValue(cam, out var frame))
                return frame;

            m_DeadCameras.Clear();
            foreach (var kv in m_Frames)
                if (kv.Key == null)
                    m_DeadCameras.Add(kv.Key);
            foreach (var dead in m_DeadCameras)
                m_Frames.Remove(dead);

            frame = new Frame();
            m_Frames.Add(cam, frame);
            return frame;
        }

        Light ResolveLight(Frame frame)
        {
            if (lightOverride != null)
                return IsUsable(lightOverride) ? lightOverride : null;

            // The light HDRP shadowed for this camera last time; HDRP picks it only after culling.
            if (IsUsable(frame.hdrpSun))
                return frame.hdrpSun;
            var hdrp = RenderPipelineManager.currentPipeline as HDRenderPipeline;
            var main = hdrp != null ? hdrp.GetMainLight() : null;
            if (IsUsable(main))
                return main;
            if (IsUsable(RenderSettings.sun))
                return RenderSettings.sun;

            double now = Time.realtimeSinceStartupAsDouble;
            if (!IsUsable(m_FoundLight) && now - m_FoundLightTime > 1.0)
            {
                m_FoundLightTime = now;
                m_FoundLight = null;
                foreach (var l in UnityEngine.Object.FindObjectsByType<Light>())
                {
                    if (IsUsable(l))
                    {
                        m_FoundLight = l;
                        break;
                    }
                }
            }
            return IsUsable(m_FoundLight) ? m_FoundLight : null;
        }

        static bool IsUsable(Light l) => l != null && l.isActiveAndEnabled && l.type == LightType.Directional && l.shadows != LightShadows.None;

        // HDRP's Shadowmask mode (a Mixed light baked with shadowmasks, Shadowmask Mode = Shadowmask) leaves lightmapped
        // renderers out of the realtime shadow map; there is no renderer-list filter to do the same here.
        static bool UsesShadowmaskMode(Light light)
        {
            var baking = light.bakingOutput;
            if (!baking.isBaked || baking.lightmapBakeType != LightmapBakeType.Mixed || baking.mixedLightingMode != MixedLightingMode.Shadowmask)
                return false;
            var casterMode = light.lightShadowCasterMode;
            return casterMode == LightShadowCasterMode.ShadowMask
                || (casterMode == LightShadowCasterMode.Default && QualitySettings.shadowmaskMode == ShadowmaskMode.Shadowmask);
        }

        // Union of the bounds of every active mesh renderer and terrain; refreshed twice per second.
        // Scans the scene: fine for a prototype, a large scene would want a cached renderer set.
        void UpdateSceneBounds()
        {
            double now = Time.realtimeSinceStartupAsDouble;
            if (now - m_SceneBoundsTime < 0.5)
                return;
            m_SceneBoundsTime = now;
            m_HasSceneBounds = false;
            foreach (var r in UnityEngine.Object.FindObjectsByType<MeshRenderer>())
                if (r.enabled && r.gameObject.activeInHierarchy)
                    Encapsulate(r.bounds);
            foreach (var r in UnityEngine.Object.FindObjectsByType<SkinnedMeshRenderer>())
                if (r.enabled && r.gameObject.activeInHierarchy)
                    Encapsulate(r.bounds);
            foreach (var t in Terrain.activeTerrains)
            {
                if (t == null || t.terrainData == null)
                    continue;
                var b = t.terrainData.bounds;
                b.center += t.GetPosition();
                Encapsulate(b);
            }
        }

        void Encapsulate(Bounds b)
        {
            // One renderer with non-finite bounds would poison the union.
            if (!IsFinite(b.min) || !IsFinite(b.max))
                return;
            if (!m_HasSceneBounds)
            {
                m_SceneBounds = b;
                m_HasSceneBounds = true;
            }
            else
                m_SceneBounds.Encapsulate(b);
        }

        static bool IsFinite(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

        int EnsureShadowMap()
        {
            int res = ClampedResolution;
            // rt is null after LiSPSMGlobals released every map before a domain reload.
            if (m_ShadowMap == null || m_ShadowMap.rt == null || m_AllocatedResolution != res)
            {
                ReleaseShadowMap();
                m_ShadowMap = LiSPSMGlobals.AllocateShadowMap(res);
                m_AllocatedResolution = res;
            }
            return res;
        }

        void ReleaseShadowMap()
        {
            var map = m_ShadowMap;
            m_ShadowMap = null;
            m_AllocatedResolution = 0;
            LiSPSMGlobals.Release(map);
        }
    }
}
