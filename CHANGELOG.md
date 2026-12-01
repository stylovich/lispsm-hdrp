# Changelog

## [0.1.0] - 2026-12-01

### Added

- LiSPSM Shadow Pass: a Custom Pass (Before Rendering) that renders a Light Space Perspective Shadow Map for HDRP's main directional light, with Lloyd and Authors2006 warp falloffs, Uniform mode as a baseline, Pseudo Near, N Scale, tent filters up to 7x7, Limit In Meters and a texel checker debug view.
- Caster cull from AggregateCullingParameters through a hidden proxy camera: LiSPSM is used from the first frame after it is turned on, and the rendered camera's CullingGroups (decals, planar probes) and terrain keep HDRP's results.
- HDRP patch installer (Tools > LiSPSM > Install / Remove / Check HDRP Patch): embeds HDRP when it is read-only and patches `HDShadow.hlsl` so that `GetDirectionalShadowAttenuation()` uses the LiSPSM map, with HDRP's cascades elsewhere. Removing the package through the Package Manager restores the original `HDShadow.hlsl`.
- GameObject > Volume > LiSPSM Shadows: a global Custom Pass Volume at Before Rendering with the pass.
- Math self-test (Tools > LiSPSM > Run Math Self-Test).
