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
    // x: filter (0 hard, 1 tent 3x3, 2 tent 5x5, 3 tent 7x7), y: bias toward the light (texels), z: debug view (1 = texel checker), w: checker size (texels)
    float4 _LiSPSM_Params2;
    // 1 / width, 1 / height, width, height
    float4 _LiSPSM_ShadowMapSize;
    // Limit In Meters. x: normal offset limit (meters), y: slope factor of the casters' raster bias (5 x slopeBias x
    // slopeBiasScale, the value given to SetGlobalDepthBias), z, w: tent radius limit along the map's u and v axes
    // (meters, measured perpendicular to the light). 1e9 in x, z and w: no limit.
    float4 _LiSPSM_Limits;
CBUFFER_END

// Narrowest tent (half-width in texels) the radius limit may ask for. 0.75: its footprint (std 0.42 texel including the
// texel's own width) matches one bilinear compare (0.41), so a narrowed tent is never sharper than Hard (it reaches
// texel centres 1.25 texels away, against 1). Where texels are long, shadow edges then show the map's texel staircase.
// A floor of 1.5 (HDRP's 3x3 tent) softens the staircase but lets the tent lighten thin shadows again where texels are
// very long (measured on Sponza's cornices with Pseudo Near 0: strip luminance 126 against 118 and HDRP's 115).
#define LISPSM_MIN_TENT_HALF_WIDTH 0.75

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
    if (filter > 0)
        halfWidth = clamp(_LiSPSM_Limits.zw / max(float2(length(eu), length(ev)), 1e-9), LISPSM_MIN_TENT_HALF_WIDTH, fullHalfWidth);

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
