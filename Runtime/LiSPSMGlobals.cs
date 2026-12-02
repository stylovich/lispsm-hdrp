using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace LiSPSM
{
    /// <summary>Layout of the HLSL cbuffer LiSPSMReceiver (Shaders/LiSPSMReceiver.hlsl).</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct LiSPSMReceiverConstants
    {
        public Matrix4x4 worldToShadow;
        public Vector4 params0;
        public Vector4 params1;
        public Vector4 shadowMapSize;
        /// <summary>
        /// _LiSPSM_Limits (Limit In Meters): x normal offset limit (m), y slope factor of the casters' raster bias, z, w
        /// tent radius limit along the map's u and v axes (m); 1e9 = no limit. Left at 0 by <see cref="LiSPSMGlobals.PushDisabled"/>,
        /// where params0.x = 0 makes the receiver return before reading it.
        /// </summary>
        public Vector4 limits;
        /// <summary>
        /// _LiSPSM_Pcss0..2 (filter PCSS): x filter radius per meter of blocker height, y largest blocker height (m),
        /// z minimum filter radius (texels), w max sampling distance (m); x blocker search cone slope, y minimum filter
        /// cone slope, z clump exponent, w cap of one blocker's height (m); x blocker samples, y filter samples.
        /// Only read by the receiver when params1.x is the PCSS filter.
        /// </summary>
        public Vector4 pcss0;
        public Vector4 pcss1;
        public Vector4 pcss2;
    }

    /// <summary>
    /// Process-wide state of the LiSPSM prototype. Nothing here holds a strong reference to a pass: HDRP drops custom
    /// pass instances (removed from the list, undo, re-created by SerializeReference) without calling Cleanup and relies
    /// on their finalizer, which a static reference would keep from ever running.
    /// <list type="bullet">
    /// <item>The patched HDRP shaders declare _LiSPSM_ShadowMap, and compute shaders (deferred lighting, volumetrics)
    /// refuse to dispatch while a declared texture is unbound: a 1x1 depth texture stays bound whenever no LiSPSM map is.</item>
    /// <item>beginCameraRendering, which HDRP raises right before it culls a camera, records the camera and the render
    /// context: a pass runs its private caster cull from AggregateCullingParameters, which HDRP calls while it culls
    /// that camera but without the context.</item>
    /// <item>That cull goes through a hidden proxy camera (one per rendered camera, destroyed with it or before a domain
    /// reload), so the rendered camera's own per-camera culling state keeps the results of HDRP's cull.</item>
    /// <item>After every camera the receiver constants are reset to "disabled", so cameras that do not run the pass
    /// (reflection probes, previews) use HDRP's cascades.</item>
    /// <item>Every LiSPSM shadow map is registered here. Maps released from a finalizer (not the main thread) are
    /// released on the main thread after the next camera, and all of them before a domain reload.</item>
    /// </list>
    /// </summary>
    static class LiSPSMGlobals
    {
        internal static readonly int ShadowMapId = Shader.PropertyToID("_LiSPSM_ShadowMap");
        internal static readonly int ConstantsId = Shader.PropertyToID("LiSPSMReceiver");

        static RenderTexture s_Fallback;
        static bool s_Hooked;
        static int s_MainThreadId = -1;
        static uint s_RenderIndex;
        // The camera HDRP started culling last (beginCameraRendering), its render context and the Render call it belongs to.
        static ScriptableRenderContext s_CullContext;
        static Camera s_CullCamera;
        static uint s_CullRenderIndex;
        // One proxy per rendered camera: each is culled at most once per Render call, like a camera.
        static readonly Dictionary<Camera, Camera> s_CullProxies = new Dictionary<Camera, Camera>();
        static readonly List<Camera> s_DeadProxySources = new List<Camera>();
        static readonly HashSet<RTHandle> s_Maps = new HashSet<RTHandle>();
        static readonly List<RTHandle> s_PendingRelease = new List<RTHandle>();

        /// <summary>Incremented at the start of every render-pipeline Render call; all cameras of that call share it.</summary>
        internal static uint RenderIndex => s_RenderIndex;

        static bool IsMainThread => s_MainThreadId == Thread.CurrentThread.ManagedThreadId;

#if UNITY_EDITOR
        [UnityEditor.InitializeOnLoadMethod]
#endif
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void Initialize() => EnsureInitialized();

        /// <summary>Main thread only.</summary>
        internal static void EnsureInitialized()
        {
            s_MainThreadId = Thread.CurrentThread.ManagedThreadId;
            if (!s_Hooked)
            {
                RenderPipelineManager.beginContextRendering += OnBeginContextRendering;
                RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
                RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
#if UNITY_EDITOR
                UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += ReleaseAllMaps;
                UnityEditor.AssemblyReloadEvents.beforeAssemblyReload += DestroyAllCullProxies;
#endif
                s_Hooked = true;
            }
            BindFallback();
        }

        internal static void BindFallback()
        {
            if (s_Fallback == null)
            {
                var desc = new RenderTextureDescriptor(1, 1, GraphicsFormat.None, GraphicsFormat.D32_SFloat)
                {
                    shadowSamplingMode = ShadowSamplingMode.CompareDepths,
                };
                s_Fallback = new RenderTexture(desc)
                {
                    name = "LiSPSM_FallbackShadowMap",
                    hideFlags = HideFlags.HideAndDontSave,
                };
                s_Fallback.Create();
            }
            Shader.SetGlobalTexture(ShadowMapId, s_Fallback);
        }

        /// <summary>
        /// The render context passed to <paramref name="camera"/>'s beginCameraRendering in the current Render call, while
        /// that camera is the last one HDRP began. HDRP culls the camera right after raising the event and calls custom
        /// passes' AggregateCullingParameters during that culling. Main thread only.
        /// </summary>
        internal static bool TryGetCullContext(Camera camera, out ScriptableRenderContext context)
        {
            context = s_CullContext;
            return s_CullRenderIndex == s_RenderIndex && !ReferenceEquals(camera, null) && ReferenceEquals(camera, s_CullCamera);
        }

        /// <summary>
        /// A hidden, disabled camera set up like <paramref name="source"/> (view, camera type, scene culling mask, layer
        /// cull distances), for the passes' private caster culls. A cull with the rendered camera's own parameters would
        /// also re-evaluate the engine state kept per camera with the light-space planes: the CullingGroups that target
        /// the camera (HDRP reads its decal and planar-probe groups after its own cull, so decals and planar probes outside
        /// the map's frustum would be dropped) and its terrain patches. Main thread only.
        /// </summary>
        internal static Camera GetCullProxy(Camera source)
        {
            if (!s_CullProxies.TryGetValue(source, out var proxy) || proxy == null)
            {
                DestroyCullProxies(onlyDead: true, immediate: false);
                var go = new GameObject("LiSPSM Cull Proxy") { hideFlags = HideFlags.HideAndDontSave };
                proxy = go.AddComponent<Camera>();
                s_CullProxies[source] = proxy;
            }
            proxy.CopyFrom(source);
            proxy.enabled = false;
            // Without the source's target texture: releasing a texture that a camera targets logs a warning.
            proxy.targetTexture = null;
            proxy.aspect = source.aspect;
            return proxy;
        }

        // onlyDead: the proxies whose source camera was destroyed.
        static void DestroyCullProxies(bool onlyDead, bool immediate)
        {
            s_DeadProxySources.Clear();
            foreach (var kv in s_CullProxies)
                if (!onlyDead || kv.Key == null || kv.Value == null)
                    s_DeadProxySources.Add(kv.Key);
            foreach (var source in s_DeadProxySources)
            {
                var proxy = s_CullProxies[source];
                if (proxy != null)
                {
                    if (immediate)
                        UnityEngine.Object.DestroyImmediate(proxy.gameObject);
                    else
                        CoreUtils.Destroy(proxy.gameObject);
                }
                s_CullProxies.Remove(source);
            }
            s_DeadProxySources.Clear();
        }

#if UNITY_EDITOR
        // Hidden cameras outlive the domain while the static dictionary does not: they would leak on every reload.
        static void DestroyAllCullProxies() => DestroyCullProxies(onlyDead: false, immediate: true);
#endif

        /// <summary>Main thread only.</summary>
        internal static RTHandle AllocateShadowMap(int resolution)
        {
            var map = RTHandles.Alloc(resolution, resolution, GraphicsFormat.D32_SFloat,
                filterMode: FilterMode.Bilinear, wrapMode: TextureWrapMode.Clamp, isShadowMap: true, name: "LiSPSM_ShadowMap");
            lock (s_Maps)
                s_Maps.Add(map);
            return map;
        }

        /// <summary>Releases a shadow map now on the main thread; from any other thread (finalizer), after the next camera renders.</summary>
        internal static void Release(RTHandle map)
        {
            if (map == null)
                return;
            if (!IsMainThread)
            {
                lock (s_PendingRelease)
                    s_PendingRelease.Add(map);
                return;
            }
            ReleaseNow(map);
            // The released map may still be the global binding: compute shaders need a valid texture there.
            BindFallback();
        }

        static void ReleaseNow(RTHandle map)
        {
            lock (s_Maps)
            {
                if (!s_Maps.Remove(map))
                    return;
            }
            RTHandles.Release(map);
        }

        static void ReleasePending()
        {
            bool any = false;
            lock (s_PendingRelease)
            {
                foreach (var map in s_PendingRelease)
                {
                    ReleaseNow(map);
                    any = true;
                }
                s_PendingRelease.Clear();
            }
            if (any)
                BindFallback();
        }

        // Maps of dropped instances whose finalizer has not run yet would otherwise survive the domain (HideAndDontSave).
        static void ReleaseAllMaps()
        {
            List<RTHandle> maps;
            lock (s_Maps)
                maps = new List<RTHandle>(s_Maps);
            foreach (var map in maps)
                ReleaseNow(map);
            lock (s_PendingRelease)
                s_PendingRelease.Clear();
            BindFallback();
        }

        internal static void PushDisabled(CommandBuffer cmd)
        {
            var constants = new LiSPSMReceiverConstants
            {
                worldToShadow = Matrix4x4.identity,
                shadowMapSize = Vector4.one,
            };
            ConstantBuffer.PushGlobal(cmd, constants, ConstantsId);
        }

        static void OnBeginContextRendering(ScriptableRenderContext context, List<Camera> cameras) => s_RenderIndex = unchecked(s_RenderIndex + 1);

        // HDRP raises it in TryCull right before it culls the camera (once per camera, for the first XR view).
        static void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            s_CullContext = context;
            s_CullCamera = camera;
            s_CullRenderIndex = s_RenderIndex;
        }

        static void OnEndCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            var cmd = CommandBufferPool.Get("LiSPSM Reset");
            PushDisabled(cmd);
            context.ExecuteCommandBuffer(cmd);
            CommandBufferPool.Release(cmd);
            context.Submit();
            ReleasePending();
        }
    }
}
