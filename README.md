# LiSPSM Shadows for HDRP

Light Space Perspective Shadow Maps (Wimmer, Scherzer, Purgathofer 2004) for HDRP's main directional light,
Unity 6000.6 / HDRP 17.6. The warp parameter n comes from Lloyd et al. (with the η(γ) falloff) or from the
authors' 2006 code.

A custom pass renders a perspective-warped shadow map for each camera: more texels near the camera, fewer far away.
A small patch to HDRP's shadow code uses that map wherever it covers a receiver, and HDRP's cascades elsewhere.
This is a prototype: read [Limitations](#limitations) before using it in production.

## Requirements

- Unity 6000.6 with HDRP 17.6.0. The HDRP patch is text-based: it applies to an HDRP whose `HDShadow.hlsl` has the
  lines written for 17.6.0 and refuses to touch any other (see [Patching HDRP by hand](#patching-hdrp-by-hand)).
- Camera-relative rendering (HDRP's default).
- GPU Resident Drawer off, and the light not in Shadowmask mode (otherwise the pass turns itself off with a warning
  and HDRP's cascades are used).

## Installation

1. **Add the package.** Window > Package Manager > **+** > *Install package from git URL...*:

   ```
   https://github.com/stylovich/lispsm-hdrp.git
   ```

   or add it to `Packages/manifest.json` (append `#<tag or commit>` to pin a version):

   ```json
   "com.stylovich.lispsm-hdrp": "https://github.com/stylovich/lispsm-hdrp.git"
   ```

2. **Patch HDRP: Tools > LiSPSM > Install HDRP Patch.** HDRP installed with the editor is read-only, so the
   command first embeds it: the Package Manager copies it into `Packages/com.unity.render-pipelines.high-definition`
   and Unity reimports it (several minutes). Then one file changes,
   `Runtime/Lighting/LightLoop/HDShadow.hlsl` (see [What the patch changes](#what-the-patch-changes)).
   **Tools > LiSPSM > Check HDRP Patch** reports the state. Until HDRP is patched, the editor warns once per session
   and the pass has no visible effect (HDRP's cascades are used). Commit the embedded HDRP folder with your project:
   it is what the rest of the team and your builds use. A local HDRP (`file:` in the manifest, such as a Graphics
   checkout) is patched in place instead.

3. **Add the pass: GameObject > Volume > LiSPSM Shadows.** It creates a global Custom Pass Volume at injection point
   **Before Rendering** with a `LiSPSM Shadow Pass`. You can also add the pass to an existing Custom Pass Volume at
   Before Rendering. One pass per scene is enough: each pass renders its own map for every camera.

4. Keep **Shadows enabled** on the main directional light: the receiver code is only reached for the directional
   light HDRP shadows.

**Upgrading Unity or HDRP.** An embedded HDRP no longer follows editor upgrades. Before upgrading, run
**Tools > LiSPSM > Remove HDRP Patch** and choose *Delete Embedded HDRP*; after upgrading, run **Install HDRP Patch**
again. It applies only if the new `HDShadow.hlsl` still has the lines written for 17.6.0; otherwise see
[Patching HDRP by hand](#patching-hdrp-by-hand).

**Migrating from the `Assets/LiSPSM` prototype.** The package keeps the prototype's assembly names, type names and
asset GUIDs, so scenes keep their LiSPSM volumes and settings. Delete `Assets/LiSPSM` first (both copies cannot
compile side by side), then add the package and run **Install HDRP Patch**: it moves the existing include from
`Assets/LiSPSM/...` to the package. Until then HDRP's shaders cannot find the include, and HDRP may fail to start for
the rest of that editor session (black Game and Scene views, `Blitter is already initialized` errors): restart the
editor after the install.

## How it works

1. `LiSPSMShadowPass` (a Custom Pass at **Before Rendering**) computes, per camera, the body B = view frustum
   (near .. shadow distance) ∩ scene bounds, the light-space basis, n, the perspective warp and the fit to the unit
   cube (`LiSPSMMath.cs`, double precision).
2. While HDRP culls a camera, it calls `AggregateCullingParameters` on every custom pass it is about to run for that
   camera. The pass runs its own cull for the casters there: the light-space frustum (no near plane: casters between
   the light and B are kept and depth clamped), limited to `Caster Layers` ∩ the camera's culling mask. It uses the
   render context that `LiSPSMGlobals.cs` records at `beginCameraRendering` (HDRP does not pass it to that call) and
   a hidden proxy camera set up like the rendered one (`Camera.CopyFrom`). The rendered camera's own per-camera state
   (the CullingGroups of HDRP's decals and planar probes, terrain) thus keeps the results of HDRP's cull. HDRP's
   shared custom-pass culling is not touched, so other custom passes are unaffected. HDRP makes that call only in
   frames where it runs the pass, so LiSPSM is used from the first frame after it is turned on: by Mode, by the
   pass's checkbox, by the volume, or by opening the scene.
3. It renders the casters into its own depth map (`D32_SFloat`, default 4096²) with `Hidden/LiSPSM/Caster`
   as an override shader (it keeps each material's alpha clipping), with `ZClip False` and HDRP's slope bias.
   Like HDRP, with Light Layers enabled only renderers in the light's shadow layers cast. Casters and receivers both
   use camera-relative positions. `Resources/LiSPSM_Caster.mat` keeps the shader in player builds.
4. It binds the map and a global constant buffer (`LiSPSMReceiver`) that the patched HDRP shader code reads.
   After every camera the constants are reset to "off", so cameras that do not run the pass use HDRP's cascades.
5. The patched `GetDirectionalShadowAttenuation()` (HDRP's `HDShadow.hlsl`) uses the LiSPSM map wherever it covers
   the receiver, falling back to HDRP's cascades elsewhere. Deferred (compute), forward and volumetric lighting all
   go through that function. HDRP's end of shadows is kept: the fade of the last cascade (Cascade border) and the
   split/fade values the shadowmask code reads.

## What the patch changes

`Packages/com.unity.render-pipelines.high-definition/Runtime/Lighting/LightLoop/HDShadow.hlsl`, two places
(`Editor/LiSPSMHdrpPatch.cs` holds the exact text):

- After the include of `HDShadowContext.hlsl`, an include of this package's `Shaders/LiSPSMReceiver.hlsl`
  (`Packages/com.stylovich.lispsm-hdrp/Shaders/LiSPSMReceiver.hlsl`; the installer uses the receiver's actual path).
- At the end of `GetDirectionalShadowAttenuation()`, the two `return EvalShadow_CascadedDepth_*(...)` lines become:

  ```hlsl
  float shadow = 1.0;
  #if LISPSM_AVAILABLE
  float lispsmShadow = 1.0;
  bool useLiSPSM = LiSPSM_TryGetDirectionalShadow(positionWS, normalWS, L, lispsmShadow);
  UNITY_BRANCH
  if (useLiSPSM)
  {
      // Keep HDRP's end of shadows: the fade of the last cascade, and the split/fade the shadowmask code reads.
      float alpha;
      int cascadeCount;
      int splitIndex = EvalShadow_GetSplitIndex(shadowContext, shadowDataIndex, positionWS, alpha, cascadeCount);
  #ifdef SHADOWS_SHADOWMASK
      shadowContext.shadowSplitIndex = splitIndex;
      shadowContext.fade = alpha;
  #endif
      shadow = splitIndex < 0 ? 1.0 : (splitIndex == cascadeCount - 1 ? lerp(lispsmShadow, 1.0, alpha) : lispsmShadow);
  }
  else
  #endif
  {
      shadow = EvalShadow_CascadedDepth_Dither(...);  // or _Blend: HDRP's original two lines
  }
  return shadow;
  ```

With the pass off or absent the constants say "off" and HDRP's cascades are used, so the patched HDRP renders
like the original. The include needs this package, though: when the package is removed through the Package
Manager, it restores HDRP's original `HDShadow.hlsl` first (see [Removing it](#removing-it)).

### Patching HDRP by hand

If the installer reports that `HDShadow.hlsl` does not match (another HDRP version), embed HDRP yourself: copy
`Library/PackageCache/com.unity.render-pipelines.high-definition@<hash>` to
`Packages/com.unity.render-pipelines.high-definition` (without the `@<hash>`). Then make the two changes above where
the same code is, taking the exact text from `k_IncludeComment` and `k_PatchedBody` in `Editor/LiSPSMHdrpPatch.cs`.
The tools recognize only that text around HDRP 17.6.0's lines, so with a hand-made patch Check HDRP Patch and the
startup check keep reporting that `HDShadow.hlsl` does not match, Remove HDRP Patch leaves it alone, and removing the
package does not restore it: undo the two changes yourself (or delete the embedded HDRP) before removing the package.

## Settings (Inspector of the volume > Custom Pass)

| Field | Meaning |
|---|---|
| Mode | `Off` = HDRP cascades, `LiSPSM`, `Uniform` = same focusing without warp (baseline) |
| Falloff | `Lloyd` (default; falls back to uniform when looking toward/away from the light) or `Authors2006` |
| Resolution | Map size (256 .. 8192) |
| N Scale | Multiplies the n computed for the view (see below): > 1 weaker warp (toward uniform), < 1 stronger. It applies to every camera |
| Pseudo Near | Meters, default 0.3, 0 = off. n is optimized as if the view started at this depth: fewer texels on the first meters, more for the rest. No effect on cameras whose near plane is already farther |
| Shadow Distance | 0 = HDRP's Max Shadow Distance. Shadows still end where HDRP's last cascade ends, so a larger value only spreads the map over more distance |
| Filter | Hard, Tent 3x3 / 5x5 / 7x7, or PCSS: soft shadows whose penumbra widens with the distance to the caster, with the light's PCSS settings (see [PCSS](#pcss)). Volumetrics always use 1 tap |
| Pcss Angular Diameter / Pcss Max Penumbra | PCSS only, degrees and meters. 0 = the light's Angular Diameter × Radius Scale for Softness, and its Maximum Penumbra Size (what HDRP's own PCSS uses) |
| Pcss Blocker Samples / Pcss Filter Samples | PCSS only, 1 .. 64. 0 = the light's Blocker Sample Count and Filter Sample Count (24 and 16 by default) |
| Normal Bias Scale / Slope Bias Scale | Multiply the light's Normal Bias (in local texels) and Slope Scale Depth Bias |
| Light Bias Texels / Depth Bias | Extra receiver offset toward the light (texels) and constant depth bias |
| Limit In Meters | On by default. Where LiSPSM texels are longer than the uniform map's (far away, grazing light), the receiver's normal offset and the tent's radius are brought back toward limits in meters instead of growing with the texel, so thin shadows hardly leak and their edges stay close to HDRP's (see below). Where neighbouring texel centres are no farther apart than the uniform map's (near the camera, and everywhere in `Uniform` mode with Auto limits) nothing changes. Off = both scale with the local texel everywhere |
| Max Normal Offset / Max Filter Radius | Meters, 0 = Auto: the uniform map's own values for the current view and filter (about 7.7 mm, and 2.1 × 2.6 cm for Tent 7×7, in Sponza at 4096). Above its limit the offset drops to the limit, or to what a flat receiver biased along the shading normal needs to stay free of acne with the filter used, whichever is larger (in deferred that normal is the normal map's, see Limitations). Tents are narrowed without seams (exact-area tent) down to 0.75 texel, about as sharp as Hard; Hard keeps its footprint. A value below the offset or radius near the camera limits them there too. With PCSS the radius limit applies to the minimum filter (down to 0.5 texel); penumbrae are sized in meters and are not affected |
| Margin Texels | Texels left empty on every side of the region the map is fitted to, so filter kernels stay inside the map (default 4) |
| Debug View | `Texel Checker`: darkens every other block of map texels to show texel density |
| Checker Texels | Block size of the Texel Checker, in map texels (default 16) |
| Caster Layers | Layers drawn into the map (also limited by each camera's culling mask) |
| Include Scene View | Also use LiSPSM in the Scene view |
| Light Override | Empty = HDRP's main directional light. It must be the light HDRP shadows, otherwise the cascades are used |

The numbers below were measured in the Sponza atrium (not included), mostly from a game camera with near plane
0.3 m ("Camera_4").

**What n does.** n is the distance from the warp's projection center to the near side of B. The warp gives the
near side about ((n + d) / n)² times the texel density of the far side (d: depth of B along the warp axis), so a
small n means a strong warp. The optimal n grows with z₀ = max(camera near, nearest depth of B), roughly
n ≈ z₀ + √(z₀ · far). The Scene view's dynamic clipping uses near ≈ far / 200000 (about 0.03 m in Sponza), which
gives n ≈ 1 m instead of 3.4 m for Camera_4 (near 0.3): about 1000× more density near the eye than far away.
That view's map is finer than with N Scale = 2 only in the first ~1.3 m, where it shows nothing. On the far wall
(19 m away, grazing light) one texel then covers about 1 × 32 cm, against 0.7 × 2.2 cm for the uniform map, and the
0.8 m shadow strip under the cornice is only about 2.5 texel rows tall. Without Limit In Meters, the receiver's normal
offset, which is in texels (about 10 cm there), lights most of that strip (light leaking); the Tent 7×7 spreads the
leak, while the slope bias hardly matters (measured with each term turned off, contact shadows off). HDRP's contact
shadows, enabled on Sponza's sun, darken the lower part of the strip again; near the cornice the leak stays visible
and follows the staircase of the cornice's edge in the map (one step every ~0.77 m along it): the slanted streaks
seen with N Scale = 1.
`Pseudo Near` = 0.3 (the default) brings that texel to about 1 × 12 cm (n ≈ 3.1), leaves Camera_4 unchanged and
keeps n steady when the Scene view's near plane changes with zoom. With `Pseudo Near` = 0, `N Scale` = 2 gives about
1 × 16 cm, but n still follows that near plane (about √near) and the warp of every other camera gets weaker.
With `Pseudo Near` = 0.3 and Limit In Meters off, the strip's lower edge sits about 8 cm higher than HDRP's with the
Hard filter (normal offset), and the Tent 7×7 (±3.5 texels, about ±40 cm on that wall) also lightens its lower half.
With Limit In Meters on (the default) the strip is as dark as HDRP's with every filter, and its lower edge sits about
2.5 cm (one pixel at 1379×780) higher than HDRP's. With `Pseudo Near` = 0 the limits remove most of the leak (mean
luminance of the strip 178 → 118 with Tent 7×7, 157 → 117 with Hard; HDRP 115), but with texels 32 cm long the offset
a flat receiver needs stays above the limit, and the lower edge sits about 13 cm higher than HDRP's. Below about
N Scale = 0.6, n reaches its lower clamp (0.02 d) in that view and stops changing.

Screen-space shadows work (HDRP's screen-space shadow pass calls the same patched function); ray-traced shadows do
not use the map. With the **GPU Resident Drawer** on, or a light in **Shadowmask** mode (Mixed light baked with
shadowmasks and Shadowmask Mode = Shadowmask), the pass turns itself off with a warning and HDRP's cascades are used
(Distance Shadowmask works).

### PCSS

`Filter` = `PCSS` gives the LiSPSM map HDRP's directional PCSS (HDRP's High shadow filtering quality): a search for
casters around the receiver, then a filter whose radius grows with their average height above it, so shadows are
sharp at contact and soften with distance. It reads the light's own PCSS settings (Angular Diameter × Radius Scale for
Softness, Maximum Penumbra Size, Maximum Sampling Distance, Minimum Filter Size, Minimum Filter Max Angular Diameter,
Blocker Search Angular Diameter, Blocker Sampling Clump Exponent and both sample counts), so `Mode` = `Off` and
`Filter` = `PCSS` look alike with the same light. The pass's four `Pcss` fields override the first two and the counts.

- Kernels are sized in meters in the plane perpendicular to the light, and every tap goes through the warp on its
  own. A penumbra is therefore as wide in `LiSPSM` mode as in `Uniform` mode or in HDRP's cascades, wherever it falls
  in the map. Caster heights are measured in meters from the stored depth.
- The filter's radius is HDRP's: 2 tan(angular diameter / 2) × 0.9 × the average caster height, at most Maximum
  Penumbra Size. Its minimum is the light's Minimum Filter Size, in texels of the LiSPSM map (with Limit In Meters it
  is narrowed where texels are long, like the tents).
- The map's depth range is extended toward the light by the largest caster height that matters (Maximum Penumbra Size
  / (0.9 × 2 tan(angular diameter / 2)), about 71 m with the light's defaults of 0.56 m and 0.5°), no further than
  256 m (which limits the penumbra to 1.97 m for a 0.5° light). Casters above that are clamped to the end of the range
  and give the largest penumbra. `Depth Bias` is rescaled so that it keeps its size in meters. The other filters keep the tight range.
- The blocker search looks no higher above a receiver than the top of the scene bounds, as HDRP's search ends at its
  cascade's near plane, which is fitted to the casters. A wider search mixes far blockers into the average of nearby
  ones: in Sponza, the plants in the vases lost most of their own shadows without this limit.
- The kernels are rotated per pixel, and per frame when the camera's temporal anti-aliasing advances its frame index.
  With TAA the grain averages out; without it the grain is fixed, and 32 to 64 filter samples hide it.
- Per pixel, with the light's defaults: 24 point lookups and 16 bilinear compares (Tent 7×7: 16 bilinear compares),
  24 + 4 where the search finds no caster. HDRP's own PCSS takes 24 + 16. Volumetric fog keeps 1 compare.

Measured in Sponza with HDRP's shadow-only debug view (Shadow Debug Mode = Single Shadow), 1280×720, light's defaults:

- Penumbra of the roof's edge on the atrium floor, seen from above: 13.8 pixels between 10 % and 90 % with HDRP's
  PCSS, with `LiSPSM` + PCSS and with `Uniform` + PCSS (the three profiles within 5 levels of each other); 1.1 pixels
  with Tent 7×7.
- Camera_4, pixels more than 15 levels away from HDRP's PCSS, out of 921,600: 10,954 with `LiSPSM` + PCSS and 8,576
  with `Uniform` + PCSS, against 13,081 / 12,584 with `LiSPSM` + Tent 7×7 / Hard and 11,522 with `Uniform` + Tent 7×7.
  They lie along shadow edges, where the LiSPSM map and the cascades place the edge differently. Pixels lit with PCSS
  where HDRP's are dark (below 16 against above 128): 345 with `LiSPSM`, 94 with `Uniform`.
- Camera_7 (TAA): 10,968 pixels with `LiSPSM` + PCSS, 15,032 with `LiSPSM` + Tent 7×7.
- Whole frame (CPU and GPU, `Camera.Render`, 1920×1080, best of three batches): `LiSPSM` + Hard 8.6 ms, Tent 7×7
  9.7 ms, PCSS 10.3 ms; `Off` (HDRP's cascades with its PCSS) 13.9 ms.

## Checks and measurements

- **Tools > LiSPSM > Run Math Self-Test** (`Editor/LiSPSMSelfTest.cs`): 2000 random cameras and lights per falloff.
  Every point of B must land in the unit cube, a light ray must keep its texel, depth must grow away from the light
  and the matrix must stay finite. Plus the γ = 90° reference (n = z₀ + √(z₀·z₁)), light in front of / behind the
  camera, continuity of the Lloyd falloff over γ, a view parallel to the light, and sweeps where the view direction
  passes within 3° of the light direction (radial and tangential, 0.01° steps): n and the warp axis must change
  gradually there. With the depth range extended toward the light (PCSS), x, y and w must not change, B and the
  space above it up to the extension must stay in the unit cube, and the height of a caster above a receiver must
  come back from depth the way the receiver shader computes it.
  Texel density near the camera along the warp axis is about 2.9× (Lloyd) and 3.1× (Authors2006) the uniform
  map's (mean over the random cases).
- Sponza, Camera_4 view, 1600×900, RTX 5070 (GPU profiler markers, median of 40 frames):

  | | Off (HDRP cascades, PCSS) | LiSPSM 4096, Tent 7×7 | LiSPSM 2048, Tent 7×7 |
  |---|---|---|---|
  | `LiSPSM Shadows` (map render) | – | 0.53 ms | 0.16 ms |
  | `RenderShadowMaps` (HDRP, still rendered) | 0.65 ms | 0.65 ms | 0.65 ms |
  | `Deferred Lighting` | 0.69 ms | 0.32 ms | 0.31 ms |
  | `Volumetric Lighting` | 0.52 ms | 0.47 ms | 0.46 ms |

  The lighting gets cheaper only because the LiSPSM map uses a 16-tap tent instead of HDRP's PCSS.
- Limit In Meters, Sponza at 1379×780 (fixed exposure, contact shadows off, every filter), in four views: Camera_4,
  a Scene-view-like view (near 0.028 m), a high view (10 m up) and a side view:
  - `Uniform` mode: on and off differ in 35-59 pixels by more than 8 levels, fewer than two captures of the same view
    and settings do (101-239).
  - Pixels more than 15 levels away from HDRP's cascades, off → on, Tent 7×7 / Hard: Camera_4 16243 → 9067 /
    12843 → 9404, Scene-view-like 16803 → 11389 / 14276 → 11837, side 9935 → 5201 / 6985 → 6173, high 2697 → 2407 /
    2852 → 2877 (unchanged within noise). On and off differ only where texels are long (far walls, cornices, the far
    arcade).
  - Strip under the far cornice (Scene-view-like view): mean luminance 114.8 with HDRP, 114.8-114.9 on with every
    filter, 127.2 / 121.9 / 117.8 / 116.0 off with Tent 7×7 / 5×5 / 3×3 / Hard. Its lower edge sits 1.0-1.2 pixels
    above HDRP's on, 10.1 / 8.1 / 5.6 / 3.5 off (`Uniform`: 0.4).
  - Same view with `Pseudo Near` = 0: strip luminance 177.8 / 167.1 / 157.1 off → 117.8 / 117.8 / 117.3 on (Tent 7×7 /
    3×3 / Hard), lower edge 19.8 / 17.7 / 15.8 → 6.1 / 6.1 / 5.7 pixels above HDRP's, and 27209 → 14941 pixels more
    than 15 levels away from HDRP's (Tent 7×7).
  - Cost, Camera_4 at 1600×900 with Tent 7×7, twelve alternating phases of 30 frames: `Deferred Lighting` 0.295 ms and
    `Volumetric Lighting` 0.52 ms on and off (mean of the undisturbed phases; neighbouring phases differ by at most
    0.006 ms, either way).

## Limitations

- The override caster shader replaces each material's vertex stage. Vertex displacement and tessellation,
  Shader Graph vertex offsets (wind, foliage) and instanced terrain are drawn from their undeformed meshes, so their
  shadows do not match what HDRP renders (terrain patches come out wrong). Fixing it means drawing each material's
  own ShadowCaster pass with the LiSPSM matrices in HDRP's camera constants (HDRP internals) or through a proxy camera.
- Where LiSPSM texels are long (far from the camera, grazing light) the map has less resolution than HDRP's cascades.
  Limit In Meters keeps the normal offset and the tent radius from growing with the texel, but shadow edges still
  follow the map's texel staircase (a sawtooth along the strips under the cornices in the Scene view, there without
  the limits too). With very long texels the offset stays at what a flat receiver needs and tents at 0.75 texel, so
  very thin shadows can still lighten a little and their edges sit higher than HDRP's (`Pseudo Near` = 0 above), and
  the casters' slope bias stays in texels.
- In deferred, HDRP offsets receivers along the normal-mapped normal (the GBuffer has no geometric normal), and Limit
  In Meters computes the offset a flat receiver needs for that normal. Where texels are long, faint acne is therefore
  possible on strongly normal-mapped surfaces (estimated below 1 % darkening with the default biases; none visible in
  the test captures). Forward passes the geometric normal.
- Only HDRP/Lit property names are read for alpha clipping (LayeredLit layers are not).
- Renderers with Cast Shadows = Off are still drawn into the map (the renderer list cannot filter on it);
  Shadows Only renderers are not (camera culling skips them).
- Ray-traced effects keep using HDRP's cascades (`LISPSM_AVAILABLE` is 0 in ray tracing shaders).
- PCSS: where a LiSPSM texel is longer than the penumbra (far from the camera, grazing light) the minimum filter
  takes over and the edge follows the texel staircase, as with the tents. Kernel taps that fall outside the map are
  dropped, so a penumbra is cut short within its own width of the map's border. Casters higher above a receiver than
  the extended depth range are clamped to its end. Like HDRP's PCSS it averages one depth layer, so a low caster
  under a much higher one gets a penumbra between both, and a receiver that curves toward the light inside a large
  kernel can darken itself a little (a flat receiver cannot). Without temporal anti-aliasing the penumbra's grain is
  fixed on screen.
- Single map, no temporal stabilization: the warp changes with the camera, so edges can shimmer while moving.
  Within about 2.3° of the light direction (sin γ < 0.04) the warp fades out, and below 1.15° the map is uniform.
  Its orientation still follows the view direction around the light direction, so it turns quickly there (panning
  past the light at 0.5° turns it about 1° per 0.01° of camera rotation) and edges shimmer; this is inherent.
- Only the light HDRP shadows for a camera can use the map; a change of that light takes one frame.
- The pass must be in a Custom Pass Volume. HDRP never asks a pass registered with
  `CustomPassVolume.RegisterGlobalCustomPass` for culling parameters, so such a pass culls nothing and HDRP's
  cascades stay in use.
- Scene bounds come from a scan of all mesh renderers and terrains, twice per second; a large scene would want a
  cached renderer set.
- Orthographic, reflection and preview cameras use HDRP's cascades.
- Relies on HDRP's camera-relative rendering (on by default): casters and receivers are transformed from
  camera-relative positions.
- Developed and tested in the editor on Windows (Direct3D). Not tested: player builds, XR, other graphics
  APIs.

## Removing it

1. **Tools > LiSPSM > Remove HDRP Patch** restores HDRP's original `HDShadow.hlsl` and offers to delete the
   embedded HDRP (`Packages/com.unity.render-pipelines.high-definition`), so that the project goes back to the HDRP
   named in `Packages/manifest.json`. Keep the embedded copy if you changed other HDRP files.
2. Delete the LiSPSM volumes (or their passes) and remove the package.

Removing the package first also works: just before the Package Manager removes it, the package restores HDRP's
original `HDShadow.hlsl` (HDRP stays embedded; delete `Packages/com.unity.render-pipelines.high-definition` yourself
to go back to the manifest's HDRP). This does not cover a hand-made patch, or a package deleted outside the
Package Manager: then HDRP's shaders include a missing file until you undo the patch by hand.

## License

MIT, see [LICENSE.md](LICENSE.md). `Editor/LiSPSMHdrpPatch.cs` contains a few lines of HDRP's `HDShadow.hlsl` to
find and restore them; see [Third Party Notices.md](Third%20Party%20Notices.md).
