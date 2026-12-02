# Changelog

## [0.2.0] - 2026-12-02

### Added

- PCSS filter (`Filter` = `PCSS`): HDRP's directional percentage-closer soft shadows on the LiSPSM map, with the light's own PCSS settings (angular diameter × softness scale, maximum penumbra size, maximum sampling distance, minimum filter size, cone angles, clump exponent, sample counts). Kernels are sized in meters and projected tap by tap through the warp, so penumbrae are as wide as HDRP's in `LiSPSM` and `Uniform` modes. Pass overrides: Pcss Angular Diameter, Pcss Max Penumbra, Pcss Blocker Samples, Pcss Filter Samples.
- With PCSS the map's depth range is extended toward the light (`LiSPSMInput.maxExtrusion`) so that caster heights are stored unclamped, and `LiSPSMResult.depthScale` keeps the constant depth bias at its size in meters. The other filters are unchanged.
- Math self-test: the extended depth range keeps x, y and w, holds B and what is above it, and caster heights are recovered from depth.

## [0.1.0] - 2026-12-01

### Added

- LiSPSM Shadow Pass: a Custom Pass (Before Rendering) that renders a Light Space Perspective Shadow Map for HDRP's main directional light, with Lloyd and Authors2006 warp falloffs, Uniform mode as a baseline, Pseudo Near, N Scale, tent filters up to 7x7, Limit In Meters and a texel checker debug view.
- Caster cull from AggregateCullingParameters through a hidden proxy camera: LiSPSM is used from the first frame after it is turned on, and the rendered camera's CullingGroups (decals, planar probes) and terrain keep HDRP's results.
- HDRP patch installer (Tools > LiSPSM > Install / Remove / Check HDRP Patch): embeds HDRP when it is read-only and patches `HDShadow.hlsl` so that `GetDirectionalShadowAttenuation()` uses the LiSPSM map, with HDRP's cascades elsewhere. Removing the package through the Package Manager restores the original `HDShadow.hlsl`.
- GameObject > Volume > LiSPSM Shadows: a global Custom Pass Volume at Before Rendering with the pass.
- Math self-test (Tools > LiSPSM > Run Math Self-Test).
