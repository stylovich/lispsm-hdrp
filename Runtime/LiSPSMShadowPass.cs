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
        /// <summary>
        /// Percentage-closer soft shadows: the penumbra widens with the distance between caster and receiver. HDRP's
        /// directional PCSS (its High shadow filtering quality) with the light's PCSS settings, in meters.
        /// </summary>
        PCSS = 4,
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

        [Tooltip("Hard = one bilinear compare. Tent = HDRP's fixed-size tent filters. PCSS = soft shadows whose penumbra widens with the distance to the caster, like HDRP's High shadow filtering quality: it uses the light's PCSS settings (angular diameter x softness scale, maximum penumbra size, minimum filter size, sample counts...) and costs more (a blocker search and a filter loop per pixel). Volumetric fog always uses one compare.")]
        public LiSPSMFilter filter = LiSPSMFilter.Tent7x7;

        [Tooltip("PCSS only. Angular diameter of the light in degrees: the larger, the faster penumbrae widen with the distance to the caster. 0 = the light's Angular Diameter x its Radius Scale for Softness (what HDRP's own PCSS uses).")]
        [Min(0f)] public float pcssAngularDiameter = 0f;

        [Tooltip("PCSS only. Largest penumbra size in meters; also how far around a receiver casters are searched. 0 = the light's Maximum Penumbra Size (0.56 by default). Casters are measured up to 251 m above a receiver, which limits it to 1.97 m for a 0.5 degree light (in proportion for other angular diameters).")]
        [Min(0f)] public float pcssMaxPenumbra = 0f;

        [Tooltip("PCSS only. Samples of the blocker search (1 to 64). 0 = the light's Blocker Sample Count (24 by default).")]
        [Range(0, 64)] public int pcssBlockerSamples = 0;

        [Tooltip("PCSS only. Samples of the filter (1 to 64). 0 = the light's Filter Sample Count (16 by default). The grain of penumbrae comes from this count: temporal anti-aliasing averages it out, a camera without it shows it as fixed noise and wants 32 to 64.")]
        [Range(0, 64)] public int pcssFilterSamples = 0;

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

        [Tooltip("Tent filter radius limit in meters along each shadow-map axis. 0 = Auto: the uniform map's radius for the chosen filter and the current view (about 2.1 x 2.6 cm for Tent 7x7 in Sponza at 4096). Where the tent would reach further it is narrowed without seams, down to 0.75 texel (about as sharp as Hard). No effect on Hard. A value below the tent radius near the camera narrows it there too. With PCSS it limits the minimum filter (the light's Minimum Filter Size, in texels) the same way, down to 0.5 texel; penumbrae are sized in meters and are not affected.")]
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
            /// <summary>The map was computed for the PCSS filter (depth range extended toward the light), with these settings.</summary>
            public bool pcssOn;
            public PcssSettings pcss;
            /// <summary>
            /// Highest point of the scene bounds along the direction to the light (world space, meters), when the bounds
            /// exist: PCSS searches for blockers no higher above a receiver, like HDRP's cascades whose near plane is
            /// fitted to the casters.
            /// </summary>
            public bool hasCasterTop;
            public float casterTop;
        }

        /// <summary>
        /// Constants of the receiver's PCSS (LiSPSMReceiver.hlsl, _LiSPSM_Pcss0..2): HDRP's directional PCSS settings
        /// (HDGpuLightsBuilder, SetDirectionalRequestSettings) in meters instead of shadow-atlas units.
        /// </summary>
        struct PcssSettings
        {
            /// <summary>Filter radius (m) per meter of blocker height.</summary>
            public float radiusPerHeight;
            /// <summary>Largest blocker height (m) that widens the penumbra, and the cap of one blocker's height.</summary>
            public float maxBlockerHeight, blockerHeightCap;
            public float minFilterTexels, maxSamplingDistance;
            /// <summary>Height (m) per meter of lateral distance of the blocker search's cone and of the minimum filter's.</summary>
            public float blockerConeSlope, minFilterConeSlope;
            public float clumpExponent;
            public int blockerSamples, filterSamples;
        }

        // Longest extension of the map's depth range toward the light for PCSS (meters). Blocker heights are capped
        // so that they fit in it (ResolvePcss): the largest penumbra is then 0.9 x 251 m x 2 tan(angular diameter / 2),
        // 1.97 m for a 0.5 degree light. HDRP's default maximum penumbra size (0.56 m) needs it only below 0.14 degrees.
        const float k_MaxPcssExtrusion = 256f;
        // The depth range is extended by this much more than the cap of a blocker's height: the near plane of a
        // warped map is tilted.
        const float k_PcssExtrusionMargin = 1.02f;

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

            // The map of this frame was fitted for the filter chosen when the camera was culled.
            PcssSettings pcss = default;
            if (filter == LiSPSMFilter.PCSS)
                pcss = frame.pcssOn ? frame.pcss : ResolvePcss(frame.light);

            var constants = new LiSPSMReceiverConstants
            {
                worldToShadow = GL.GetGPUProjectionMatrix(rel, false),
                // The depth bias is a constant in device depth: depthScale keeps its size in meters when the depth range
                // is extended for PCSS (1 otherwise).
                params0 = new Vector4(1f, normalBiasTexels, depthBias * frame.result.depthScale, 0.5f),
                params1 = new Vector4((float)filter, lightBiasTexels, (float)debugView, checkerTexels),
                shadowMapSize = new Vector4(1f / res, 1f / res, res, res),
                limits = ReceiverLimits(frame.result.uniformTexel, normalBiasTexels, slopeFactor, pcss.minFilterTexels),
                pcss0 = new Vector4(pcss.radiusPerHeight, pcss.maxBlockerHeight, pcss.minFilterTexels, pcss.maxSamplingDistance),
                pcss1 = new Vector4(pcss.blockerConeSlope, pcss.minFilterConeSlope, pcss.clumpExponent, pcss.blockerHeightCap),
                // z: the top of the scene bounds along the direction to the light, relative to the camera.
                pcss2 = new Vector4(pcss.blockerSamples, pcss.filterSamples,
                    frame.hasCasterTop ? frame.casterTop - Vector3.Dot(-frame.light.transform.forward, ctx.hdCamera.mainViewConstants.worldSpaceCameraPos) : 0f,
                    frame.hasCasterTop ? 1f : 0f),
            };
            cmd.SetGlobalTexture(LiSPSMGlobals.ShadowMapId, m_ShadowMap);
            ConstantBuffer.PushGlobal(cmd, constants, LiSPSMGlobals.ConstantsId);
            executedCount++;
        }

        /// <summary>
        /// The PCSS constants for <paramref name="light"/>: its HDRP PCSS settings (HDRP's defaults without
        /// HDAdditionalLightData), with the pass's overrides.
        /// </summary>
        PcssSettings ResolvePcss(Light light)
        {
            float angularDiameter = 0.5f, maxPenumbra = 0.56f, maxSamplingDistance = 0.5f, minFilterTexels = 1.5f;
            float minFilterMaxAngle = 10f, blockerSearchAngle = 12f, clumpExponent = 2f;
            int blockerSamples = 24, filterSamples = 16;
            if (light != null && light.TryGetComponent<HDAdditionalLightData>(out var data))
            {
                angularDiameter = data.softnessScale * data.angularDiameter;
                maxPenumbra = data.dirLightPCSSMaxPenumbraSize;
                maxSamplingDistance = data.dirLightPCSSMaxSamplingDistance;
                minFilterTexels = data.dirLightPCSSMinFilterSizeTexels;
                minFilterMaxAngle = data.dirLightPCSSMinFilterMaxAngularDiameter;
                blockerSearchAngle = data.dirLightPCSSBlockerSearchAngularDiameter;
                clumpExponent = data.dirLightPCSSBlockerSamplingClumpExponent;
                blockerSamples = data.dirLightPCSSBlockerSampleCount;
                filterSamples = data.dirLightPCSSFilterSampleCount;
            }
            if (pcssAngularDiameter > 0f)
                angularDiameter = pcssAngularDiameter;
            if (pcssMaxPenumbra > 0f)
                maxPenumbra = pcssMaxPenumbra;
            if (pcssBlockerSamples > 0)
                blockerSamples = pcssBlockerSamples;
            if (pcssFilterSamples > 0)
                filterSamples = pcssFilterSamples;

            // HDRP measures PCSS radii in shadow-map NDC units (2 per map width) and applies them to uv (1 per map
            // width): in meters its filter radius is the full width of the geometric penumbra, 2 h tan(angle / 2), and
            // its cones are twice as wide as their angles say. Same here, so both look alike with the same light.
            const float radiusScale = 2f;
            angularDiameter = Mathf.Clamp(angularDiameter, 0.01f, 90f);
            float searchAngle = Mathf.Min(Mathf.Max(blockerSearchAngle, angularDiameter), 179f);
            // HDRP: the minimum filter's cone covers the blocker search's.
            float minFilterAngle = Mathf.Min(Mathf.Max(Mathf.Max(blockerSearchAngle, minFilterMaxAngle), angularDiameter), 179f);
            float radiusPerHeight = radiusScale * Mathf.Tan(0.5f * Mathf.Deg2Rad * angularDiameter);
            // The map holds blockers up to k_MaxPcssExtrusion above a receiver: no penumbra is sized for more.
            float maxBlockerHeight = Mathf.Min(Mathf.Max(maxPenumbra, 1e-3f) / radiusPerHeight,
                0.9f * k_MaxPcssExtrusion / k_PcssExtrusionMargin);
            return new PcssSettings
            {
                radiusPerHeight = radiusPerHeight,
                maxBlockerHeight = maxBlockerHeight,
                // The penumbra uses 0.9 x the average height: blockers at the cap still reach the largest penumbra.
                blockerHeightCap = maxBlockerHeight / 0.9f,
                // 0.5 texel is the narrowest the receiver uses (LISPSM_PCSS_MIN_RADIUS).
                minFilterTexels = Mathf.Clamp(minFilterTexels, 0.5f, 16f),
                maxSamplingDistance = Mathf.Max(maxSamplingDistance, 0f),
                blockerConeSlope = 1f / (radiusScale * Mathf.Tan(0.5f * Mathf.Deg2Rad * searchAngle)),
                minFilterConeSlope = 1f / (radiusScale * Mathf.Tan(0.5f * Mathf.Deg2Rad * minFilterAngle)),
                // HDRP halves the light's exponent (1 = uniform over the disk's radius); 0 would be 0^0 at the centre tap.
                clumpExponent = Mathf.Max(0.5f * clumpExponent, 0.05f),
                blockerSamples = Mathf.Clamp(blockerSamples, 1, 64),
                filterSamples = Mathf.Clamp(filterSamples, 1, 64),
            };
        }

        /// <summary>
        /// _LiSPSM_Limits (LiSPSMReceiver.hlsl): x normal offset limit (m), y slope factor of the casters' raster bias,
        /// z, w tent radius limit along the map's u and v axes (m); with PCSS, the limit of its minimum filter's radius.
        /// The Auto values are the uniform map's own offset and radius, 0.1 % larger so that float rounding never limits
        /// anything where the local texel is the uniform one.
        /// </summary>
        Vector4 ReceiverLimits(Vector2 uniformTexel, float normalBiasTexels, float slopeFactor, float pcssMinFilterTexels)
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
                float halfWidth = filter == LiSPSMFilter.PCSS ? pcssMinFilterTexels
                    : filter == LiSPSMFilter.Tent3x3 ? 1.5f : filter == LiSPSMFilter.Tent5x5 ? 2.5f : 3.5f;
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

            frame.pcssOn = filter == LiSPSMFilter.PCSS;
            frame.pcss = frame.pcssOn ? ResolvePcss(light) : default;
            frame.hasCasterTop = m_HasSceneBounds;
            frame.casterTop = 0f;
            if (m_HasSceneBounds)
            {
                Vector3 toLight = -light.transform.forward;
                Vector3 bmin = m_SceneBounds.min, bmax = m_SceneBounds.max;
                frame.casterTop = Vector3.Dot(toLight, new Vector3(toLight.x >= 0f ? bmax.x : bmin.x,
                    toLight.y >= 0f ? bmax.y : bmin.y, toLight.z >= 0f ? bmax.z : bmin.z));
            }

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
                // PCSS measures how far above a receiver its casters are: the depth range has to hold them, unclamped,
                // up to the largest height it uses above every point of B. Not stopped at the scanned scene bounds:
                // they miss casters the pass draws (terrain trees, line / trail / particle renderers, procedural
                // draws, anything that moved since the last scan).
                extrudeToCasters = false,
                maxExtrusion = frame.pcssOn ? Mathf.Min(k_PcssExtrusionMargin * frame.pcss.blockerHeightCap, k_MaxPcssExtrusion) : 0f,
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
