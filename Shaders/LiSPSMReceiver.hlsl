#ifndef LISPSM_RECEIVER_HLSL
#define LISPSM_RECEIVER_HLSL

// LiSPSM receiver for HDRP's main directional light.
//
// Included by HDRP's Runtime/Lighting/LightLoop/HDShadow.hlsl right after HDShadowContext.hlsl (which brings
// HDShadowSampling.hlsl), once Tools > LiSPSM > Install HDRP Patch has patched it (Editor/LiSPSMHdrpPatch.cs).
// GetDirectionalShadowAttenuation() calls LiSPSM_TryGetDirectionalShadow() first and falls back to HDRP's cascades
// when it returns false.
//
// Everything here is fed by LiSPSMShadowPass (C#): the shadow map is rendered by a Custom Pass at BeforeRendering
// and the constants are bound as a global constant buffer, so pixel and compute shaders (deferred lighting,
// volumetrics) read the same data. Ray tracing shaders keep HDRP's cascades.
//
// Far from the camera a LiSPSM texel can be many times longer than the uniform map's, and a normal offset and a filter
// radius counted in texels grow with it: thin shadows leak and their edges shift. Limit In Meters (_LiSPSM_Limits)
// brings both back toward limits in meters, by default the uniform map's own offset and tent radius:
// - Filter: where HDRP's tent would reach further than the radius limit along a map axis, an exact-area tent of smaller
//   half-width is used instead (HDRP's window and bilinear compares, equal to HDRP's tent at full width), down to
//   LISPSM_MIN_TENT_HALF_WIDTH. Its weights are areas under a continuous tent, so narrowing it adds no seams.
// - Normal offset: where the texel-sized offset exceeds the offset limit, it drops to the larger of the limit and the
//   offset a flat receiver biased along normalWS needs to stay lit under the filter actually used, given the casters'
//   slope bias.
// Where texels are very long, both can stay above their limits (the tent's floor, the flat receiver's need).
// Where neighbouring texel centres are no farther apart than the reference's along each map axis (near the camera, and
// everywhere in Uniform mode with the automatic limits), the result is exactly the one without limits. Toward the sides
// of a LiSPSM map texels are sheared: their centre spacing can exceed the reference where the texel itself is smaller,
// and the tent is narrowed slightly there.
//
// PCSS (filter 4) follows HDRP's directional PCSS (HDShadowSampling.hlsl, SampleShadow_PCSS_Directional) with the
// light's own settings, but works in meters instead of shadow-map units: a LiSPSM texel has no fixed size, and a plane
// perpendicular to the light is not a surface of constant depth in a warped map. See LiSPSM_SamplePCSS.

#if defined(SHADER_STAGE_RAY_TRACING)
    #define LISPSM_AVAILABLE 0
#else
    #define LISPSM_AVAILABLE 1
#endif

#if LISPSM_AVAILABLE

TEXTURE2D(_LiSPSM_ShadowMap);

CBUFFER_START(LiSPSMReceiver)
    // Camera-relative world position -> shadow clip space. xy/w: NDC in [-1, 1] (uv = xy * 0.5 + 0.5, no flip),
    // z/w: device depth of the shadow map (reversed Z on D3D: 1 = closest to the light).
    float4x4 _LiSPSM_WorldToShadow;
    // x: enabled (0/1), y: normal bias (shadow texels), z: depth bias (device depth), w: guard band (texels)
    float4 _LiSPSM_Params;
    // x: filter (0 hard, 1 tent 3x3, 2 tent 5x5, 3 tent 7x7, 4 PCSS), y: bias toward the light (texels), z: debug view (1 = texel checker), w: checker size (texels)
    float4 _LiSPSM_Params2;
    // 1 / width, 1 / height, width, height
    float4 _LiSPSM_ShadowMapSize;
    // Limit In Meters. x: normal offset limit (meters), y: slope factor of the casters' raster bias (5 x slopeBias x
    // slopeBiasScale, the value given to SetGlobalDepthBias), z, w: tent radius limit along the map's u and v axes
    // (meters, measured perpendicular to the light). 1e9 in x, z and w: no limit. With PCSS, z and w limit the radius
    // of its minimum filter instead.
    float4 _LiSPSM_Limits;
    // PCSS. x: filter radius per meter of blocker height = 2 tan(angular diameter / 2) (HDRP uses the penumbra's full
    // width as the radius), y: largest blocker height that widens the penumbra (meters) = max penumbra / x, z: minimum
    // filter radius (texels), w: max sampling distance (meters): the most the cone may lift a filter tap.
    float4 _LiSPSM_Pcss0;
    // PCSS. x: blocker search cone, meters of height per meter of lateral distance = 1 / (2 tan(blocker search angular
    // diameter / 2)), y: the same for the minimum filter's cone, z: clump exponent of the blocker search (0.5 x the
    // light's), w: cap of one blocker's height (meters) = _LiSPSM_Pcss0.y / 0.9.
    float4 _LiSPSM_Pcss1;
    // PCSS. x: blocker search samples, y: filter samples (1 to 64 each), z: height of the top of the scene bounds
    // along the direction to the light, in camera-relative space (dot(L, positionRWS) at the top), w: 1 if z is set.
    float4 _LiSPSM_Pcss2;
CBUFFER_END

// Narrowest tent (half-width in texels) the radius limit may ask for. 0.75: its footprint (std 0.42 texel including the
// texel's own width) matches one bilinear compare (0.41), so a narrowed tent is never sharper than Hard (it reaches
// texel centres 1.25 texels away, against 1). Where texels are long, shadow edges then show the map's texel staircase.
// A floor of 1.5 (HDRP's 3x3 tent) softens the staircase but lets the tent lighten thin shadows again where texels are
// very long (measured on Sponza's cornices with Pseudo Near 0: strip luminance 126 against 118 and HDRP's 115).
#define LISPSM_MIN_TENT_HALF_WIDTH 0.75

// _LiSPSM_Params2.x of the PCSS filter (LiSPSMFilter.PCSS).
#define LISPSM_FILTER_PCSS 4
// PCSS is left out where HDRP asks for its cheapest directional filter (volumetric lighting: many samples per pixel).
#if defined(DIRECTIONAL_SHADOW_ULTRA_LOW)
    #define LISPSM_PCSS_AVAILABLE 0
#else
    #define LISPSM_PCSS_AVAILABLE 1
#endif
// HDRP's constants: the penumbra is sized for 0.9 x the average blocker height, and the cone lifts a filter tap by at
// most 25 % of that height.
#define LISPSM_PCSS_PENUMBRA_SCALE 0.9
#define LISPSM_PCSS_MAX_LIFT_FRACTION 0.25
// Narrowest minimum filter (radius in texels) the radius limit may ask for. A disk of 0.5 texel read with bilinear
// compares has about the footprint of the narrowest tent (std 0.48 texel against 0.42).
#define LISPSM_PCSS_MIN_RADIUS 0.5
// Radius, in minimum-filter radii, of the four compares returned when the blocker search finds nothing.
#define LISPSM_PCSS_PROBE_RADIUS 0.7
// The receiver's own plane raises a filter tap's reference by at most this fraction of the blocker height the penumbra
// was sized for. Without a cap, a shading normal almost perpendicular to the light (a few pixels of any normal-mapped
// wall) puts that plane above the blockers on one side of the kernel and lets light into deep shadow; with it, a flat
// receiver still cannot shadow itself up to about 89 degrees from the light under the sun's penumbrae.
#define LISPSM_PCSS_MAX_PLANE_FRACTION 0.5

// World-space size of one shadow texel at a receiver, measured perpendicular to the light.
// Derived from the Jacobian of the projective map: d(ndc.x)/dp = (M[0].xyz - ndc.x M[3].xyz) / w.
float LiSPSM_WorldTexelSize(float4x4 m, float4 clip)
{
    float2 ndc = clip.xy / clip.w;
    float3 gx = m[0].xyz - ndc.x * m[3].xyz;
    float3 gy = m[1].xyz - ndc.y * m[3].xyz;
    float tx = _LiSPSM_ShadowMapSize.x * rsqrt(max(dot(gx, gx), 1e-30));
    float ty = _LiSPSM_ShadowMapSize.y * rsqrt(max(dot(gy, gy), 1e-30));
    // 2 / resolution NDC units per texel; sqrt(2) x the longer extent (a square texel's diagonal, like HDRP's
    // worldTexelSize).
    return 2.0 * 1.41421356 * clip.w * max(tx, ty);
}

// World displacement (meters) of exactly one texel along the map's u axis (eu, v unchanged) and v axis (ev, u
// unchanged), perpendicular to L. Rows 0, 1 and 3 of the map have no component along L (the warp acts perpendicular to
// the light), so u and v only vary perpendicular to L, and eu, ev are the columns of the inverse Jacobian in that
// plane. |eu| and |ev| are the distances between neighbouring texel centres; they equal the texel extents used by
// LiSPSM_WorldTexelSize where the u and v gradients are orthogonal (everywhere in the uniform map) and exceed them
// elsewhere. No derivatives, so compute shaders can use it.
void LiSPSM_TexelSteps(float4x4 m, float4 clip, float3 L, out float3 eu, out float3 ev)
{
    float2 ndc = clip.xy / clip.w;
    float3 gx = m[0].xyz - ndc.x * m[3].xyz;
    float3 gy = m[1].xyz - ndc.y * m[3].xyz;
    float3 cy = cross(gy, L);
    float det = dot(gx, cy); // L . (gx x gy): non-zero for any valid map
    det = abs(det) > 1e-30 ? det : 1e-30;
    float k = 2.0 * clip.w / det;
    eu = cy * (k * _LiSPSM_ShadowMapSize.x);
    ev = cross(L, gx) * (k * _LiSPSM_ShadowMapSize.y);
}

// Smallest normal offset (meters) that keeps a planar receiver with normal n, offset along n, lit when the filter reads
// texels whose centres lie up to reach.x texels from the lookup along u and reach.y along v, given the casters' raster
// bias of slopeFactor x (largest depth slope per texel). An offset d along n moves the lookup by d (n - L / (n.L))
// within the plane and raises it by d / (n.L) along L, which changes only its depth; the plane's depth changes by
// s = gd.e - (gd.L) (n.e) / (n.L) per texel step e. A tap (du, dv) texels away is lit when the raise is at least
// du s.u + dv s.v - slopeFactor max(|s.u|, |s.v|); multiplied through by (n.L) / (gd.L), the worst tap gives
//     need = reach.x a.x + reach.y a.y - slopeFactor max(a.x, a.y),   a = |n.e - (n.L) (gd.e) / (gd.L)|,
// with gd the device-depth gradient. Depth is affine in the map's uv on a plane, so s is the same all over it, but
// gd.L scales with 1 / w and the move within the plane changes w by d (m[3].xyz . n) (rows 0, 1, 3 have no L component):
// d w / (w + d (m[3].xyz . n)) = need is solved for d, which makes the result exact for planes. No division by n.L and
// no derivatives. The result can be negative (the raster bias alone covers the footprint).
float LiSPSM_PlanarNormalOffset(float4x4 m, float4 clip, float3 n, float3 L, float3 eu, float3 ev, float2 reach, float slopeFactor)
{
    float3 gz = m[2].xyz - (clip.z / clip.w) * m[3].xyz;
    float gzL = dot(gz, L); // depth always changes along L
    float3 gdn = gz / (abs(gzL) > 1e-30 ? gzL : 1e-30);
    float c = dot(n, L);
    float au = abs(dot(n, eu) - c * dot(gdn, eu));
    float av = abs(dot(n, ev) - c * dot(gdn, ev));
    float need = reach.x * au + reach.y * av - slopeFactor * max(au, av);
    float k = dot(m[3].xyz, n) / clip.w; // 0 in the uniform map
    return need > 0.0 ? need / max(1.0 - need * k, 0.5) : need;
}

// Cumulative distribution of a unit-area tent of half-width 1 / invA, at signed distance t from its centre.
float LiSPSM_TentCdf(float t, float invA)
{
    float u = 1.0 - saturate(abs(t) * invA);
    float tail = 0.5 * u * u;
    return t >= 0.0 ? 1.0 - tail : tail;
}

// One axis of the exact-area tent: areas of a tent of half-width a texels (0 < a <= n - 0.5) centred at x (texel
// units, texel i covers [i, i + 1]) over HDRP's window of 2n texels, c - n .. c + n - 1 with c = floor(x + 0.5), grouped
// in n pairs of neighbouring texels. Pair k is read with one bilinear compare at pos[k] (texel units), which splits
// the pair's weight weight[k] between its two texels. The window always holds the whole tent, so the result is
// continuous in x and in a, the tent reaches texel centres up to a + 0.5 texels away, and with a = n - 0.5 the weights
// are those of HDRP's SampleShadow_PCF_Tent_3x3 / 5x5 / 7x7.
void LiSPSM_TentAxis(float x, float a, int n, out float4 pos, out float4 weight)
{
    pos = 0.0;
    weight = 0.0;
    float invA = 1.0 / a;
    float first = floor(x + 0.5) - n;
    float f0 = LiSPSM_TentCdf(first - x, invA);
    UNITY_UNROLL
    for (int k = 0; k < 4; k++)
    {
        if (k < n) // n is a literal at every call site
        {
            float b = first + 2.0 * k;
            float f1 = LiSPSM_TentCdf(b + 1.0 - x, invA);
            float f2 = LiSPSM_TentCdf(b + 2.0 - x, invA);
            pos[k] = b + 0.5 + saturate((f2 - f1) / max(f2 - f0, 1e-30));
            weight[k] = f2 - f0;
            f0 = f2;
        }
    }
}

// Separable exact-area tent PCF with n x n bilinear compares (n = 2, 3, 4: the 4, 9 and 16 fetches of HDRP's 3x3, 5x5,
// 7x7 tents), half-width a texels along u and v. texelPos: lookup in texels (uv * size). z: receiver depth, biases included.
float LiSPSM_SampleTent(int n, float2 texelPos, float2 a, float z)
{
    float4 pu, wu, pv, wv;
    LiSPSM_TentAxis(texelPos.x, a.x, n, pu, wu);
    LiSPSM_TentAxis(texelPos.y, a.y, n, pv, wv);
    pu *= _LiSPSM_ShadowMapSize.x;
    pv *= _LiSPSM_ShadowMapSize.y;
    float shadow = 0.0;
#if SHADOW_OPTIMIZE_REGISTER_USAGE == 1
    // One row of fetches per iteration, like HDRP's tents with SHADOW_OPTIMIZE_REGISTER_USAGE: keeps the compiler from
    // holding all n x n fetches in flight.
    UNITY_LOOP
#else
    UNITY_UNROLL
#endif
    for (int j = 0; j < n; j++)
    {
        float row = 0.0;
        UNITY_UNROLL
        for (int i = 0; i < 4; i++)
        {
            if (i < n)
                row += wu[i] * SAMPLE_TEXTURE2D_SHADOW(_LiSPSM_ShadowMap, s_linear_clamp_compare_sampler, float3(pu[i], pv[j], z)).x;
        }
        shadow += wv[j] * row;
    }
    return shadow;
}

#if LISPSM_PCSS_AVAILABLE

// LiSPSM_PlanarNormalOffset for PCSS's minimum filter: a disk of radius.x texels along u and radius.y along v read
// with bilinear compares (one more texel along each axis). The worst tap of the disk is length(radius a) texel slopes
// away instead of the box's radius.x a.x + radius.y a.y.
float LiSPSM_PlanarNormalOffsetDisk(float4x4 m, float4 clip, float3 n, float3 L, float3 eu, float3 ev, float2 radius, float slopeFactor)
{
    float3 gz = m[2].xyz - (clip.z / clip.w) * m[3].xyz;
    float gzL = dot(gz, L);
    float3 gdn = gz / (abs(gzL) > 1e-30 ? gzL : 1e-30);
    float c = dot(n, L);
    float2 a = abs(float2(dot(n, eu) - c * dot(gdn, eu), dot(n, ev) - c * dot(gdn, ev)));
    float need = length(radius * a) + a.x + a.y - slopeFactor * max(a.x, a.y);
    float k = dot(m[3].xyz, n) / clip.w;
    return need > 0.0 ? need / max(1.0 - need * k, 0.5) : need;
}

// Pixel the camera-relative position projects to (integer coordinates, like HDRP's posInput.positionSS), for the
// per-pixel rotation of the PCSS kernels: HDShadow.hlsl does not pass positionSS on. UNITY_MATRIX_VP is the matrix
// positions were rasterized with (forward) or rebuilt from depth with (deferred), jitter included, so pixel centres
// come back at x.5 and floor() recovers the pixel. Positions that are not on the pixel's view ray only need a finite,
// repeatable value.
float2 LiSPSM_PixelCoord(float3 positionRWS)
{
#if (SHADEROPTIONS_CAMERA_RELATIVE_RENDERING != 0) && defined(USING_STEREO_MATRICES)
    // The light loop shades XR single-pass views relative to the combined centre view.
    positionRWS -= _WorldSpaceCameraPosViewOffset;
#endif
    float4 cs = mul(UNITY_MATRIX_VP, float4(positionRWS, 1.0));
    float2 ndc = cs.xy / (abs(cs.w) > 1e-6 ? cs.w : 1e-6);
#if UNITY_UV_STARTS_AT_TOP
    ndc.y = -ndc.y;
#endif
    return floor(clamp((ndc * 0.5 + 0.5) * _ScreenSize.xy, -16384.0, 16384.0));
}

// PCSS kernels live in the plane through the biased receiver perpendicular to the light, spanned by the orthonormal
// a (along the map's u axis: eu is perpendicular to L) and b = L x a. The texel steps eu, ev are not orthogonal toward
// the sides of a LiSPSM map, so a disk drawn along them would be sheared.
struct LiSPSMKernel
{
    float4 clipC;   // clip position of the kernel's centre (the biased receiver)
    float4 clipA;   // clip displacement per meter along a
    float4 clipB;   // clip displacement per meter along b
    float4 minToS;  // minimum filter: the point (x, y) of its unit disk lies at (dot(minToS.xy, (x, y)), dot(minToS.zw, (x, y))) meters along a, b
    float4 sToMin;  // inverse of minToS, rows in xy and zw
    float3 nab;     // normal of the receiver's plane along a, b and L (L itself when there is no usable normal)
    float gzL;      // clip z gained per meter toward the light (positive with reversed Z, negative otherwise)
    float invGzL;
    float biasZ;    // constant depth bias (device depth), signed toward the light
    float guard;    // taps are kept while |ndc| < guard
};

// minR: radius of the minimum filter in texels along u and v. It is the image of a texel-space disk, so in meters it
// is an ellipse with conjugate radii minR.x eu and minR.y ev.
LiSPSMKernel LiSPSM_MakeKernel(float4x4 m, float4 clipC, float3 n, float3 L, float3 eu, float3 ev, float2 minR, float depthBias, float guard)
{
    LiSPSMKernel k;
    float3 a = eu * rsqrt(max(dot(eu, eu), 1e-30));
    float3 b = cross(L, a);
    k.clipC = clipC;
    k.clipA = mul(m, float4(a, 0.0));
    k.clipB = mul(m, float4(b, 0.0));
    float2 ea = float2(dot(eu, a), dot(ev, a)) * minR;
    float2 eb = float2(dot(eu, b), dot(ev, b)) * minR;
    k.minToS = float4(ea, eb);
    float det = ea.x * eb.y - ea.y * eb.x; // +-|eu x ev| minR.x minR.y: non-zero for any valid map
    det = abs(det) > 1e-30 ? det : 1e-30;
    k.sToMin = float4(eb.y, -ea.y, -eb.x, ea.x) / det;
    // A missing normal or one that faces away from the light gives no plane to stay above: the kernel's own plane.
    float nL = dot(n, L);
    k.nab = (dot(n, n) > 0.25 && nL > 0.0) ? float3(dot(n, a), dot(n, b), nL) : float3(0.0, 0.0, 1.0);
    // Rows 0, 1 and 3 of the map have no component along L and m[2].xyz = gzL L + B m[3].xyz: a point moved t meters
    // toward the light keeps its uv and w, and its clip z grows by t gzL. gzL carries the depth convention.
    float gzL = dot(m[2].xyz, L);
    k.gzL = abs(gzL) > 1e-30 ? gzL : 1e-30;
    k.invGzL = 1.0 / k.gzL;
#if SHADOW_USE_DEPTH_BIAS == 1
    k.biasZ = k.gzL > 0.0 ? depthBias : -depthBias;
#else
    k.biasZ = 0.0;
#endif
    k.guard = guard;
    return k;
}

// Symmetric 2x2 matrix (xx, xy, yy) that maps the unit disk to kernel offsets in meters along a, b:
// K = max(R I, sqrt(E E^T)), E = minToS, the maximum taken on their common principal axes. It is the disk of radius R
// meters where that covers the minimum filter in every direction, the minimum filter's ellipse where R is smaller, and
// the larger of the two along each principal axis in between: HDRP's max(filter radius, minimum filter radius) for
// texels that are neither square nor orthogonal. K xi is never farther than the minimum filter's radius from R xi.
float3 LiSPSM_KernelMatrix(LiSPSMKernel k, float R)
{
    float4 e = k.minToS;
    float g11 = dot(e.xy, e.xy);
    float g12 = dot(e.xy, e.zw);
    float g22 = dot(e.zw, e.zw);
    float det = abs(e.x * e.w - e.y * e.z);
    // sqrt(G) = (G + sqrt(det G) I) / sqrt(tr G + 2 sqrt(det G)) for G = E E^T, and sqrt(det G) = |det E|.
    float t = rsqrt(max(g11 + g22 + 2.0 * det, 1e-30));
    float3 A = float3((g11 + det) * t - R, g12 * t, (g22 + det) * t - R); // sqrt(G) - R I
    // Positive part of A: l1 P + l2 (I - P), P the projector on the eigenvector of its larger eigenvalue.
    float h = 0.5 * (A.x + A.z);
    float dA = A.x - A.z;
    float q = sqrt(0.25 * dA * dA + A.y * A.y);
    float l1 = max(h + q, 0.0);
    float l2 = max(h - q, 0.0);
    float3 P = float3(1.0, 0.0, 1.0);
    if (q > 1e-5 * (abs(h) + R))
        P = float3(A.x - (h - q), A.y, A.z - (h - q)) / (2.0 * q);
    return float3(R + l1 * P.x + l2 * (1.0 - P.x), (l1 - l2) * P.y, R + l1 * P.z + l2 * (1.0 - P.z));
}

float2 LiSPSM_KernelOffset(float3 K, float2 xi)
{
    return float2(K.x * xi.x + K.y * xi.y, K.y * xi.x + K.z * xi.y);
}

// Clip position of the kernel point s meters along a, b from the centre. Exact: the map is linear in homogeneous
// coordinates.
float4 LiSPSM_KernelClip(LiSPSMKernel k, float2 s)
{
    return k.clipC + s.x * k.clipA + s.y * k.clipB;
}

// uv of a kernel point. False for a tap to discard: outside the map, or at or behind the warp's projection centre
// (w <= 0, possible where a kernel is wider than the smallest w of the map; its uv would be mirrored back into the
// map). Written so that a NaN fails.
bool LiSPSM_KernelUV(LiSPSMKernel k, float4 c, out float2 uv)
{
    uv = c.xy / max(c.w, 1e-6) * 0.5 + 0.5;
    return c.w > 1e-6 && all(abs(c.xy) < k.guard * c.w);
}

// One bilinear compare at the kernel point c (s meters from the centre, at uv) against the device depth dRef, raised
// where needed to the receiver's own plane: that plane stands -dot(nab.xy, s) / nab.z meters above the kernel's plane
// at s, and a reference below it would let a flat receiver shadow itself where it is tilted more steeply than the cone.
// The plane is the shading normal's (the normal map's in deferred): it only ever raises the reference, and by at most
// maxPlaneHeight meters.
float LiSPSM_KernelCompare(LiSPSMKernel k, float4 c, float2 s, float2 uv, float dRef, float maxPlaneHeight)
{
    float floorHeight = min(-dot(k.nab.xy, s) / max(k.nab.z, 1e-4), maxPlaneHeight);
    float refHeight = (dRef * c.w - c.z) * k.invGzL; // of dRef above the kernel's plane at this tap
    float d = refHeight < floorHeight ? (c.z + floorHeight * k.gzL) / c.w : dRef;
    // Saturated: the kernel's plane can leave the map's depth range at a tap (a perpendicular plane is not a surface of
    // constant depth), where a reference beyond the far plane would read cleared texels as blockers.
    return SAMPLE_TEXTURE2D_SHADOW(_LiSPSM_ShadowMap, s_linear_clamp_compare_sampler, float3(uv, saturate(d + k.biasZ))).x;
}

// Percentage-closer soft shadows, HDRP's directional algorithm in meters:
// 1) Blocker search over the disk the light's cone reaches at the largest blocker height. A texel blocks when it rises
//    above a cone standing on the receiver (which keeps the receiver's own surface out); blocker heights above the
//    kernel's plane are averaged.
// 2) The penumbra radius is that height times the light's angular size.
// 3) The filter averages compares over a disk of that radius, each tap's reference lifted along the same kind of cone.
// Differences from HDRP's code, all needed by a map whose texels vary in size and shape:
// - Offsets are meters in the plane perpendicular to the light, and every tap is projected exactly; the reference of a
//   tap is the kernel's plane at that tap, not the receiver's depth.
// - Heights in meters are averaged, not depths: with the warp the two differ unless the blockers are symmetric.
//   Each height is capped (_LiSPSM_Pcss1.w), so the result does not depend on where the map's near plane clamps high
//   casters (LiSPSMMath extends the depth range by that cap above the visible body when the filter is PCSS).
// - The minimum filter is a disk in texels, an ellipse in meters (LiSPSM_KernelMatrix). A tap it pushes outside the
//   penumbra disk keeps the reference of its place in the penumbra disk, so the minimum filter stays a blur in map
//   space like the tents', covered by the casters' slope bias and the receiver's normal offset.
// - Blockers and references never go below the receiver's own plane (LiSPSM_KernelCompare).
// - When the search finds no blocker, four compares over the minimum filter are returned instead of "lit": the cone
//   hides low blockers a few texels away, which would otherwise cut the minimum filter's blur off along shadow edges
//   at contact.
float LiSPSM_SamplePCSS(float4x4 m, float4 clipBiased, float3 positionRWS, float3 normalWS, float3 L, float3 eu, float3 ev, float2 minR, float depthBias, float guard)
{
    float tanLight = _LiSPSM_Pcss0.x;
    float hMax = _LiSPSM_Pcss0.y;
    float maxLiftMeters = _LiSPSM_Pcss0.w;
    float blockerCot = _LiSPSM_Pcss1.x;
    float minCot = _LiSPSM_Pcss1.y;
    float clump = _LiSPSM_Pcss1.z;
    float hCap = _LiSPSM_Pcss1.w;
    int blockerCount = (int)_LiSPSM_Pcss2.x;
    int filterCount = (int)_LiSPSM_Pcss2.y;

    LiSPSMKernel k = LiSPSM_MakeKernel(m, clipBiased, normalWS, L, eu, ev, minR, depthBias, guard);

    // Per-pixel rotation of the kernels, a new one every frame while HDRP jitters the camera (TAA, DLSS, FSR2, STP).
    float jitterAngle = InterleavedGradientNoise(LiSPSM_PixelCoord(positionRWS), (int)_TaaFrameInfo.z) * 2.0 * PI;
    float2 jitter = float2(sin(jitterAngle), cos(jitterAngle));

    // 1) Blocker search. Its disk is the light cone's at the largest blocker height, or at the map's near plane where
    // that is lower (casters above it are stored at the near plane), or at the top of the scene bounds: HDRP's search
    // ends at its cascade's near plane, which is fitted to the casters, and a wider disk mixes far blockers into the
    // average of nearby ones (foliage loses its own shadows).
    float hNear = ((1.0 - UNITY_RAW_FAR_CLIP_VALUE) * k.clipC.w - k.clipC.z) * k.invGzL;
    if (_LiSPSM_Pcss2.w > 0.5)
        hNear = min(hNear, _LiSPSM_Pcss2.z - dot(L, positionRWS));
    float3 Ks = LiSPSM_KernelMatrix(k, max(min(hNear, hMax), 0.0) * tanLight);
    float invBlockerCount = rcp((float)blockerCount);
    float heightSum = 0.0;
    float blockers = 0.0;
    UNITY_LOOP
    for (int i = 0; i < blockerCount && i < DISK_SAMPLE_COUNT; ++i)
    {
        // Denser toward the centre; tap 0 is the centre itself.
        float rho;
        float2 xi = ComputeFibonacciSpiralDiskSampleClumped_Directional(i, invBlockerCount, clump, rho);
        xi = float2(xi.x * jitter.y + xi.y * jitter.x, xi.x * -jitter.x + xi.y * jitter.y);
        float2 s = LiSPSM_KernelOffset(Ks, xi);
        float4 c = LiSPSM_KernelClip(k, s);
        float2 uv;
        if (LiSPSM_KernelUV(k, c, uv))
        {
            // The texel under the tap, read without a sampler (HDRP's search uses s_point_clamp_sampler, one more
            // sampler in every shader that has none yet).
            float stored = LOAD_TEXTURE2D(_LiSPSM_ShadowMap, int2(uv * _LiSPSM_ShadowMapSize.zw)).x;
            // Height of the stored surface above the kernel's plane, meters toward the light.
            float h = ((stored - k.biasZ) * c.w - c.z) * k.invGzL;
            // The cone over the tap's real lateral distance; the minimum filter's cone inside its footprint, like HDRP.
            float2 q = float2(dot(k.sToMin.xy, s), dot(k.sToMin.zw, s));
            float cone = length(s) * (dot(q, q) < 1.0 ? minCot : blockerCot);
            // Not the far plane's value (an empty texel, or geometry clamped there: below every receiver of the map),
            // above the cone and above the receiver's own plane.
            if (stored != UNITY_RAW_FAR_CLIP_VALUE && h > cone && dot(k.nab.xy, s) + h * k.nab.z > 0.0)
            {
                heightSum += min(h, hCap);
                blockers += 1.0;
            }
        }
    }

    float lit = 0.0;
    float taps = 0.0;
    // A real branch: pixels without blockers skip the filter loop.
    UNITY_BRANCH
    if (blockers > 0.0)
    {
        // 2) Penumbra.
        float hPenumbra = min(LISPSM_PCSS_PENUMBRA_SCALE * heightSum / blockers, hMax);
        float Rf = hPenumbra * tanLight;
        float maxLift = min(maxLiftMeters, LISPSM_PCSS_MAX_LIFT_FRACTION * hPenumbra);
        float3 Kf = LiSPSM_KernelMatrix(k, Rf);

        // 3) Filter: uniform over the disk, no tap at the centre.
        float invFilterCount = rcp((float)filterCount);
        UNITY_LOOP
        for (int j = 0; j < filterCount && j < DISK_SAMPLE_COUNT; ++j)
        {
            float rho;
            float2 xi = ComputeFibonacciSpiralDiskSampleUniform_Directional(j, invFilterCount, 0.5 * invFilterCount, rho);
            xi = float2(xi.x * jitter.y + xi.y * jitter.x, xi.x * -jitter.x + xi.y * jitter.y);
            float2 s = LiSPSM_KernelOffset(Kf, xi);
            float4 c = LiSPSM_KernelClip(k, s);
            // The reference: the kernel's plane at the tap's place in the penumbra disk (Rf xi; s itself unless the
            // minimum filter moved the tap), lifted along the cone.
            float2 zw = k.clipC.zw + (Rf * xi.x) * k.clipA.zw + (Rf * xi.y) * k.clipB.zw;
            float2 uv;
            if (LiSPSM_KernelUV(k, c, uv) && zw.y > 1e-6)
            {
                float lift = min(Rf * rho * minCot, maxLift);
                lit += LiSPSM_KernelCompare(k, c, s, uv, (zw.x + lift * k.gzL) / zw.y, LISPSM_PCSS_MAX_PLANE_FRACTION * hPenumbra);
                taps += 1.0;
            }
        }
    }
    else
    {
        // No blocker: four compares on a rotated square inside the minimum filter, against the receiver's depth.
        float dCentre = k.clipC.z / k.clipC.w;
        UNITY_UNROLL
        for (int p = 0; p < 4; ++p)
        {
            float2 xi = float2((p & 1) != 0 ? 1.0 : -1.0, (p & 2) != 0 ? 1.0 : -1.0) * (0.70710678 * LISPSM_PCSS_PROBE_RADIUS);
            xi = float2(xi.x * jitter.y + xi.y * jitter.x, xi.x * -jitter.x + xi.y * jitter.y);
            float2 s = float2(dot(k.minToS.xy, xi), dot(k.minToS.zw, xi));
            float4 c = LiSPSM_KernelClip(k, s);
            float2 uv;
            if (LiSPSM_KernelUV(k, c, uv))
            {
                // The plane may raise the reference as far as the search's cone: nothing was found above that.
                lit += LiSPSM_KernelCompare(k, c, s, uv, dCentre, length(s) * minCot);
                taps += 1.0;
            }
        }
    }
    // Every tap outside the map: lit.
    return taps > 0.0 ? lit / taps : 1.0;
}

#endif // LISPSM_PCSS_AVAILABLE

// Returns true when the receiver is covered by the LiSPSM map; shadow is then 1 (lit) .. 0 (shadowed).
// positionRWS: camera-relative world position. normalWS: the normal HDRP biases shadows along (geometric normal in
// forward, the normal map's normal in deferred), turned toward the light by HDRP except in volumetrics. L: unit vector
// toward the light.
bool LiSPSM_TryGetDirectionalShadow(float3 positionRWS, float3 normalWS, float3 L, out float shadow)
{
    shadow = 1.0;
    if (_LiSPSM_Params.x < 0.5)
        return false;

    float4x4 m = _LiSPSM_WorldToShadow;
    float4 clip = mul(m, float4(positionRWS, 1.0));
    if (clip.w <= 1e-6)
        return false;

#if defined(DIRECTIONAL_SHADOW_ULTRA_LOW)
    // Volumetric lighting evaluates many samples per pixel: one tap is enough there.
    int filter = 0;
#else
    int filter = (int)_LiSPSM_Params2.x;
#endif
#if LISPSM_PCSS_AVAILABLE
    bool pcss = filter >= LISPSM_FILTER_PCSS;
#else
    bool pcss = false;
#endif
    // Half-width of HDRP's tent in texels: 1.5, 2.5, 3.5 for 3x3, 5x5, 7x7.
    float fullHalfWidth = min(filter, 3) + 0.5;

    // Receiver-side biases scaled by the local texel size, which varies across a LiSPSM map.
    float texel = LiSPSM_WorldTexelSize(m, clip);
    float normalOffset = _LiSPSM_Params.y * texel;

    // Limit In Meters, filter: the tent's half-width along u and v, narrowed where HDRP's tent would reach further than
    // the radius limit.
    float3 eu, ev;
    LiSPSM_TexelSteps(m, clip, L, eu, ev);
    float2 halfWidth = fullHalfWidth;
    if (filter > 0 && !pcss)
        halfWidth = clamp(_LiSPSM_Limits.zw / max(float2(length(eu), length(ev)), 1e-9), LISPSM_MIN_TENT_HALF_WIDTH, fullHalfWidth);
#if LISPSM_PCSS_AVAILABLE
    // PCSS: the radius limit narrows the minimum filter, whose radius in texels would otherwise exceed any penumbra
    // where texels are long. The penumbra itself is in meters and needs no limit.
    float2 pcssMinRadius = clamp(_LiSPSM_Limits.zw / max(float2(length(eu), length(ev)), 1e-9), LISPSM_PCSS_MIN_RADIUS, max(_LiSPSM_Pcss0.z, LISPSM_PCSS_MIN_RADIUS));
#endif

    // Limit In Meters, normal offset: a normal offset d slides the lookup by about d x tan(angle to the light) along the
    // surface, which shifts and lights thin shadows where it grows with long texels. Above the limit it drops to the
    // limit, but never below what a plane with normal normalWS needs under this filter. Where normalWS is the surface's
    // geometric normal (forward), the limit therefore adds no acne on planes. In deferred HDRP biases along the normal
    // map's normal, and the surface's real plane, which differs from it, can need slightly more: faint acne is possible
    // there (HDRP's own texel-sized offset has the same dependence on the normal map).
    UNITY_BRANCH
    if (normalOffset > _LiSPSM_Limits.x)
    {
#if defined(DIRECTIONAL_SHADOW_ULTRA_LOW)
        // Volumetrics pass a view-ray jitter direction (or zero), not a surface normal: plain limit.
        normalOffset = _LiSPSM_Limits.x;
#else
        // Reach of the footprint in texels: a + 0.5 for a tent of half-width a, 1 for one bilinear compare.
        float2 reach = filter > 0 ? halfWidth + 0.5 : 1.0;
        float need = LiSPSM_PlanarNormalOffset(m, clip, normalWS, L, eu, ev, reach, _LiSPSM_Limits.y);
#if LISPSM_PCSS_AVAILABLE
        // PCSS: only the minimum filter is a blur in map space (the penumbra's taps are lifted along a cone instead).
        if (pcss)
            need = LiSPSM_PlanarNormalOffsetDisk(m, clip, normalWS, L, eu, ev, pcssMinRadius, _LiSPSM_Limits.y);
#endif
        normalOffset = min(normalOffset, max(need, _LiSPSM_Limits.x));
#endif
    }

    float3 offset = normalWS * normalOffset + L * (_LiSPSM_Params2.y * texel);
    float4 clipBiased = mul(m, float4(positionRWS + offset, 1.0));
    if (clipBiased.w <= 1e-6)
        return false;

    float3 coord = clipBiased.xyz / clipBiased.w;
    float guard = 1.0 - 2.0 * _LiSPSM_Params.w * _LiSPSM_ShadowMapSize.x;
    if (any(abs(coord.xy) > guard) || coord.z < 0.0 || coord.z > 1.0)
        return false;

    float3 tc = float3(coord.xy * 0.5 + 0.5, coord.z);
    float depthBias = _LiSPSM_Params.z;

#if LISPSM_PCSS_AVAILABLE
    UNITY_BRANCH
    if (pcss)
    {
        shadow = LiSPSM_SamplePCSS(m, clipBiased, positionRWS, normalWS, L, eu, ev, pcssMinRadius, depthBias, guard);
    }
    else
#endif
    UNITY_BRANCH
    if (filter > 0 && any(halfWidth < fullHalfWidth))
    {
        // Narrowed tent: exact areas of a tent of half-width halfWidth texels per map axis, read with as many bilinear
        // compares as HDRP's tent of the same size.
#if SHADOW_USE_DEPTH_BIAS == 1
        tc.z += depthBias;
#endif
        float2 texelPos = tc.xy * _LiSPSM_ShadowMapSize.zw;
        UNITY_BRANCH
        if (filter >= 3)
            shadow = LiSPSM_SampleTent(4, texelPos, halfWidth, tc.z);
        else if (filter == 2)
            shadow = LiSPSM_SampleTent(3, texelPos, halfWidth, tc.z);
        else
            shadow = LiSPSM_SampleTent(2, texelPos, halfWidth, tc.z);
    }
    else if (filter >= 3)
        shadow = SampleShadow_PCF_Tent_7x7(_LiSPSM_ShadowMapSize, tc, _LiSPSM_ShadowMap, s_linear_clamp_compare_sampler, depthBias);
    else if (filter == 2)
        shadow = SampleShadow_PCF_Tent_5x5(_LiSPSM_ShadowMapSize, tc, _LiSPSM_ShadowMap, s_linear_clamp_compare_sampler, depthBias);
    else if (filter == 1)
        shadow = SampleShadow_PCF_Tent_3x3(_LiSPSM_ShadowMapSize, tc, _LiSPSM_ShadowMap, s_linear_clamp_compare_sampler, depthBias);
    else
    {
#if SHADOW_USE_DEPTH_BIAS == 1
        tc.z += depthBias;
#endif
        shadow = SAMPLE_TEXTURE2D_SHADOW(_LiSPSM_ShadowMap, s_linear_clamp_compare_sampler, tc);
    }

    if (_LiSPSM_Params2.z > 0.5)
    {
        // Debug: checker of shadow-map texels, to compare texel density between LiSPSM and the uniform map.
        float2 cell = floor(tc.xy * _LiSPSM_ShadowMapSize.zw / max(_LiSPSM_Params2.w, 1.0));
        float checker = frac((cell.x + cell.y) * 0.5) * 2.0;
        shadow *= lerp(0.35, 1.0, checker);
    }

    return true;
}

#endif // LISPSM_AVAILABLE

#endif // LISPSM_RECEIVER_HLSL
