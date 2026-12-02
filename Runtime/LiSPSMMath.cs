using System;
using System.Collections.Generic;
using UnityEngine;

namespace LiSPSM
{
    /// <summary>How the shadow map is parameterized inside the focused light frustum.</summary>
    public enum LiSPSMWarpMode
    {
        /// <summary>Light Space Perspective Shadow Maps (Wimmer, Scherzer, Purgathofer 2004).</summary>
        LiSPSM = 0,
        /// <summary>Same focusing on the body B but no perspective warp (focused uniform shadow map). Baseline for comparisons.</summary>
        Uniform = 1,
    }

    /// <summary>How the free parameter n (distance from the projection center to the near side of B) is chosen.</summary>
    public enum LiSPSMFalloff
    {
        /// <summary>
        /// Lloyd et al. (Lloyd's thesis 2007, eqs. 5.29/5.33/5.64/5.65/5.76): optimal n with the eta(gamma) reparameterization,
        /// which falls back to uniform smoothly when the view looks toward or away from the light.
        /// </summary>
        Lloyd = 0,
        /// <summary>Wimmer et al. 2004/2006: n = (z0 + sqrt(zp z1)) / sin(gamma) with z1 = z0 + d sin(gamma).</summary>
        Authors2006 = 1,
    }

    /// <summary>Everything the LiSPSM setup needs about one camera and the light, in world space.</summary>
    public struct LiSPSMInput
    {
        /// <summary>Camera position.</summary>
        public Vector3 eye;
        /// <summary>Camera forward, right and up (normalized).</summary>
        public Vector3 viewDir, viewRight, viewUp;
        /// <summary>tan(horizontal FOV / 2) and tan(vertical FOV / 2) of the camera.</summary>
        public float tanHalfFovX, tanHalfFovY;
        /// <summary>8 world-space corners of the shadowed view frustum: near BL, TL, TR, BR then far BL, TL, TR, BR.</summary>
        public Vector3[] frustumCorners;
        /// <summary>Direction the light travels (Light.transform.forward), normalized.</summary>
        public Vector3 lightDir;
        /// <summary>Intersect the view frustum with <see cref="bodyBounds"/> to build a tighter body B (recommended).</summary>
        public bool clipBodyToBounds;
        /// <summary>Scene / receiver bounds used to tighten the body B.</summary>
        public Bounds bodyBounds;
        /// <summary>
        /// Extrude every point of B toward the light out to <see cref="casterBounds"/> (and no further than
        /// <see cref="maxExtrusion"/>), so the map's depth range also holds the casters above B. Casters are drawn with
        /// depth clamp (ZClip False), so this is only needed when their real depth matters (PCSS measures how far above
        /// a receiver its casters are). It costs depth precision.
        /// </summary>
        public bool extrudeToCasters;
        /// <summary>Bounds of every potential shadow caster (used by <see cref="extrudeToCasters"/>).</summary>
        public Bounds casterBounds;
        /// <summary>
        /// Largest distance (meters) a point of B is extruded toward the light. With <see cref="extrudeToCasters"/> the
        /// extrusion also stops at <see cref="casterBounds"/>; without it every point is extruded by this distance.
        /// 0 = no limit (<see cref="extrudeToCasters"/> only).
        /// </summary>
        public float maxExtrusion;
        /// <summary>Camera near plane distance (meters).</summary>
        public float cameraNear;
        /// <summary>Pseudo near plane (meters, 0 = off): the warp is optimized as if the view started there, which spends fewer texels on the first meters.</summary>
        public float pseudoNear;
        /// <summary>Multiplies n: 1 = optimum, larger = weaker warp (towards uniform), smaller = stronger warp.</summary>
        public float nScale;
        /// <summary>LiSPSM or the uniform baseline.</summary>
        public LiSPSMWarpMode mode;
        /// <summary>Choice of n.</summary>
        public LiSPSMFalloff falloff;
        /// <summary>Shadow map size in texels (square).</summary>
        public int resolution;
        /// <summary>Empty texels left on every side of the map so filter kernels never read outside the focused region.</summary>
        public float marginTexels;
    }

    /// <summary>Output of <see cref="LiSPSMMath.Compute"/>.</summary>
    public struct LiSPSMResult
    {
        public bool valid;
        public string status;
        /// <summary>Absolute world position to shadow clip space, OpenGL conventions: NDC in [-1,1]^3, z = -1 is the side closest to the light.</summary>
        public Matrix4x4 worldToShadow;
        /// <summary>(world position - <see cref="origin"/>) to shadow clip space. Same conventions as <see cref="worldToShadow"/>.</summary>
        public Matrix4x4 worldToShadowRelative;
        /// <summary>Origin of <see cref="worldToShadowRelative"/> (the camera position).</summary>
        public Vector3 origin;
        /// <summary>Light-space basis in world space: lateral axis X, warp axis Y (view direction projected perpendicular to the light) and light direction Z.</summary>
        public Vector3 lightRight, lightUp, lightForward;
        /// <summary>True when no perspective warp is applied (uniform mode or degenerate body).</summary>
        public bool uniform;
        /// <summary>
        /// World size (meters) of one texel of the uniform map of the same body B (same margin and resolution), along
        /// <see cref="lightRight"/> (map u) and <see cref="lightUp"/> (map v): the reference of the receiver's automatic
        /// Limit In Meters. In uniform mode it is the map's own texel.
        /// </summary>
        public Vector2 uniformTexel;
        /// <summary>True when n was clamped to its upper limit (warp negligible, nearly uniform).</summary>
        public bool nAtMax;
        /// <summary>sin and angle (degrees, folded into [0, 90]) between the view direction and the light direction.</summary>
        public float sinGamma, gammaDegrees;
        /// <summary>
        /// Lloyd mode only: gamma (degrees) at which the far face starts to dip below the eye along the warp axis, where the
        /// pseudo-gamma reaches the half field of view; and eta (-1 uniform, 0 LiSPSM).
        /// </summary>
        public float thetaEffDegrees, eta;
        /// <summary>n before scaling and clamping (infinity means uniform), applied n, and depth d of B along the warp axis (meters).</summary>
        public float nOpt, n, d;
        /// <summary>View-depth range of the body used for n (meters).</summary>
        public float zNear, zFar;
        /// <summary>Number of vertices of the body B.</summary>
        public int bodyPointCount;
        /// <summary>
        /// Device depth per meter along the light, divided by its value without the extrusion toward the light
        /// (<see cref="LiSPSMInput.extrudeToCasters"/>, <see cref="LiSPSMInput.maxExtrusion"/>): 1 without extrusion,
        /// below 1 with it. A constant bias in device depth multiplied by it keeps its size in meters.
        /// </summary>
        public float depthScale;
    }

    /// <summary>
    /// LiSPSM matrix setup for a directional light (Wimmer, Scherzer, Purgathofer, "Light Space Perspective Shadow Maps", EGSR 2004),
    /// with the choice of n from Lloyd et al. or from the authors' 2006 code. All internal math runs in double precision.
    /// </summary>
    public static class LiSPSMMath
    {
        /// <summary>
        /// Below this sin(gamma) the view is nearly parallel to the light and the warp is useless: n is at its uniform limit.
        /// Between 2 x and 1 x this value the warp fades out continuously.
        /// </summary>
        public const double MinSinGamma = 0.02;
        /// <summary>n is clamped to [NMinOverD d, NMaxOverD d]. At 100 d the warp changes texel density by only 2 %: uniform limit, kept continuous.</summary>
        public const double NMinOverD = 0.02, NMaxOverD = 100.0;

        static readonly List<Vec3d> s_Body = new List<Vec3d>(64);
        static readonly List<Vec3d> s_Fit = new List<Vec3d>(128);
        static readonly Vec3d[] s_Frustum = new Vec3d[8];
        static readonly Vector3[] s_Corners4 = new Vector3[4];

        /// <summary>World-space corners of the camera frustum between two view depths, in <see cref="LiSPSMInput.frustumCorners"/> order.</summary>
        public static void GetFrustumCornersWS(Camera cam, float near, float far, Vector3[] corners)
        {
            // Position and rotation only: like the camera's view matrix, ignore the scale of the camera's transform.
            Vector3 position = cam.transform.position;
            Quaternion rotation = cam.transform.rotation;
            var viewport = new Rect(0f, 0f, 1f, 1f);
            cam.CalculateFrustumCorners(viewport, near, Camera.MonoOrStereoscopicEye.Mono, s_Corners4);
            for (int i = 0; i < 4; i++)
                corners[i] = position + rotation * s_Corners4[i];
            cam.CalculateFrustumCorners(viewport, far, Camera.MonoOrStereoscopicEye.Mono, s_Corners4);
            for (int i = 0; i < 4; i++)
                corners[4 + i] = position + rotation * s_Corners4[i];
        }

        /// <summary>
        /// Builds the world-to-shadow-clip matrix. Main thread only (uses static scratch buffers).
        /// </summary>
        /// <param name="bodyWorld">Optional: receives the vertices of the body B (world space) for debug drawing.</param>
        public static void Compute(in LiSPSMInput input, ref LiSPSMResult r, List<Vector3> bodyWorld = null)
        {
            r = default;
            r.origin = input.eye;
            r.depthScale = 1f;
            bodyWorld?.Clear();

            if (input.frustumCorners == null || input.frustumCorners.Length < 8)
            {
                r.status = "Missing frustum corners";
                return;
            }

            Vec3d v = Vec3d.From(input.viewDir).Normalized();
            Vec3d L = Vec3d.From(input.lightDir).Normalized();
            if (!L.IsFinite || !v.IsFinite || L.LengthSq < 0.5 || v.LengthSq < 0.5)
            {
                r.status = "Invalid light or view direction";
                return;
            }

            Vec3d rC = Vec3d.From(input.viewRight);
            rC = (rC - v * Vec3d.Dot(rC, v)).Normalized();
            if (rC.LengthSq < 0.5)
                rC = Vec3d.Cross(Math.Abs(v.y) < 0.99 ? new Vec3d(0, 1, 0) : new Vec3d(0, 0, 1), v).Normalized();
            Vec3d uC = Vec3d.Cross(v, rC).Normalized();
            double tx = Math.Max(1e-4, input.tanHalfFovX);
            double ty = Math.Max(1e-4, input.tanHalfFovY);

            // 1. Body B: view frustum (near .. shadow distance), optionally intersected with the scene bounds.
            for (int i = 0; i < 8; i++)
                s_Frustum[i] = Vec3d.From(input.frustumCorners[i]);

            s_Body.Clear();
            if (input.clipBodyToBounds)
                ConvexBody.IntersectFrustumWithAabb(s_Frustum, Vec3d.From(input.bodyBounds.min), Vec3d.From(input.bodyBounds.max), s_Body);
            else
                s_Body.AddRange(s_Frustum);

            r.bodyPointCount = s_Body.Count;
            if (s_Body.Count < 4)
            {
                r.status = "Body B is empty (view frustum does not reach the scene bounds)";
                return;
            }

            if (bodyWorld != null)
                foreach (var p in s_Body)
                    bodyWorld.Add(p.ToVector3());

            // 2. Light space. Z = light direction, Y = view direction projected perpendicular to the light (warp axis),
            //    X = cross(Y, Z), so det[X; Y; Z] = +1 like Unity's world axes.
            //    Y follows the projected view direction right up to the light axis, so it never jumps; it turns fast
            //    near the axis, which is inherent (no axis field can be continuous there). Only on the axis itself,
            //    where the direction is undefined, the projected camera up is used. The warp fades to uniform between
            //    2 and 1 x MinSinGamma (warpFade), so n does not jump either.
            double cosG = Vec3d.Dot(v, L);
            double sinG = Math.Sqrt(Math.Max(0.0, 1.0 - cosG * cosG));
            Vec3d yView = v - L * cosG;
            Vec3d Y;
            if (yView.Length > 1e-7)
                Y = yView.Normalized();
            else
            {
                Y = uC - L * Vec3d.Dot(uC, L);
                if (Y.Length < 1e-3)
                    Y = rC - L * Vec3d.Dot(rC, L);
                Y = Y.Normalized();
            }
            double warpFade = SmoothStep(MinSinGamma, 2.0 * MinSinGamma, sinG);
            Vec3d Z = L;
            Vec3d X = Vec3d.Cross(Y, Z).Normalized();

            r.lightRight = X.ToVector3();
            r.lightUp = Y.ToVector3();
            r.lightForward = Z.ToVector3();
            r.sinGamma = (float)sinG;
            r.gammaDegrees = (float)(Math.Acos(Math.Min(1.0, Math.Abs(cosG))) * (180.0 / Math.PI));

            // 3. Light-space bounds of B (origin at the eye) and its view-depth range.
            Vec3d eye = Vec3d.From(input.eye);
            double x0 = double.MaxValue, x1 = double.MinValue;
            double y0 = double.MaxValue, y1 = double.MinValue;
            double z0 = double.MaxValue, z1 = double.MinValue;
            double zv0 = double.MaxValue, zv1 = double.MinValue;
            s_Fit.Clear();
            foreach (var p in s_Body)
            {
                Vec3d q = p - eye;
                var l = new Vec3d(Vec3d.Dot(X, q), Vec3d.Dot(Y, q), Vec3d.Dot(Z, q));
                s_Fit.Add(l);
                x0 = Math.Min(x0, l.x); x1 = Math.Max(x1, l.x);
                y0 = Math.Min(y0, l.y); y1 = Math.Max(y1, l.y);
                z0 = Math.Min(z0, l.z); z1 = Math.Max(z1, l.z);
                double zv = Vec3d.Dot(v, q);
                zv0 = Math.Min(zv0, zv); zv1 = Math.Max(zv1, zv);
            }
            double d = y1 - y0;

            // Extrusion toward the light: B swept along the light direction. Every added point repeats the x and y of
            // a point of B, so the lateral fit and w (rows 0, 1 and 3 of the matrix) stay exactly as they are; only the
            // depth row changes. Sweeping each point by a limited distance costs much less depth range in a warped map
            // than raising all of B to one height.
            int bodyFitCount = s_Fit.Count;
            double z0Body = z0;
            bool limitedExtrusion = input.maxExtrusion > 0f && !float.IsInfinity(input.maxExtrusion);
            if (input.extrudeToCasters || limitedExtrusion)
            {
                // Light depth of the casters' side closest to the light.
                double zc = double.NegativeInfinity;
                if (input.extrudeToCasters)
                {
                    Vector3 cmin = input.casterBounds.min, cmax = input.casterBounds.max;
                    zc = double.MaxValue;
                    for (int i = 0; i < 8; i++)
                    {
                        var c = new Vec3d((i & 1) != 0 ? cmax.x : cmin.x, (i & 2) != 0 ? cmax.y : cmin.y, (i & 4) != 0 ? cmax.z : cmin.z);
                        zc = Math.Min(zc, Vec3d.Dot(Z, c - eye));
                    }
                }
                double limit = limitedExtrusion ? input.maxExtrusion : double.PositiveInfinity;
                for (int i = 0; i < bodyFitCount; i++)
                {
                    Vec3d q = s_Fit[i];
                    double ze = Math.Max(zc, q.z - limit);
                    if (ze < q.z)
                    {
                        s_Fit.Add(new Vec3d(q.x, q.y, ze));
                        z0 = Math.Min(z0, ze);
                    }
                }
                // With both limits the swept body is cut by the casters' plane, and the cut has vertices of its own:
                // where an edge of the swept top goes from a point above the plane to one below it. The tilted near
                // plane of a warped map needs them. Every pair is a superset of the edges and stays inside the cut
                // body (it is convex); x and y stay inside B's.
                if (input.extrudeToCasters && limitedExtrusion)
                {
                    for (int i = 0; i < bodyFitCount; i++)
                    {
                        Vec3d a = s_Fit[i];
                        if (!(a.z - limit > zc))
                            continue;
                        for (int j = 0; j < bodyFitCount; j++)
                        {
                            Vec3d b = s_Fit[j];
                            if (!(b.z - limit < zc))
                                continue;
                            double t = (a.z - limit - zc) / (a.z - b.z);
                            s_Fit.Add(new Vec3d(a.x + (b.x - a.x) * t, a.y + (b.y - a.y) * t, zc));
                        }
                    }
                }
            }
            bool extruded = s_Fit.Count > bodyFitCount;

            var R = Mat4d.FromRows(
                X.x, X.y, X.z, 0,
                Y.x, Y.y, Y.z, 0,
                Z.x, Z.y, Z.z, 0,
                0, 0, 0, 1);

            double g = 2.0 - 4.0 * Math.Max(0.0, input.marginTexels) / Math.Max(16, input.resolution);
            g = Math.Max(g, 1.0);
            // The uniform map (FitBox below) maps the x and y extents of B to g NDC units, and 2 NDC units are resolution texels.
            double texelPerExtent = 2.0 / (g * Math.Max(16, input.resolution));
            r.uniformTexel = new Vector2((float)(FitExtent(x0, x1) * texelPerExtent), (float)(FitExtent(y0, y1) * texelPerExtent));

            // 4. Free parameter n.
            double zNear = Math.Max(1e-4, input.cameraNear);
            double zn = Math.Max(zNear, zv0);
            double zfV = Math.Max(zn * (1.0 + 1e-9), zv1);
            double s = Vec3d.Dot(Y, v);
            r.zNear = (float)zn;
            r.zFar = (float)zfV;

            bool degenerate = d <= 1e-6 * Math.Max(Math.Max(x1 - x0, z1 - z0), 1e-6);
            Mat4d mRel;
            if (input.mode == LiSPSMWarpMode.Uniform || degenerate)
            {
                r.uniform = true;
                r.nOpt = float.PositiveInfinity;
                r.n = float.PositiveInfinity;
                r.d = (float)d;
                mRel = FitBox(x0, x1, y0, y1, z0, z1, g) * R;
                if (extruded)
                    r.depthScale = (float)(FitExtent(z0Body, z1) / FitExtent(z0, z1));
            }
            else
            {
                double n;
                r.eta = 0f;
                if (warpFade <= 0.0 || s <= 1e-9)
                    n = double.PositiveInfinity;
                else if (input.falloff == LiSPSMFalloff.Authors2006)
                {
                    double zz1 = zn + d * s;
                    double nb = NbarOpt(zn, ClampPseudoNear(input.pseudoNear, zn, zz1), zz1);
                    n = double.IsPositiveInfinity(nb) ? nb : nb * d;
                }
                else
                {
                    double zp = ClampPseudoNear(input.pseudoNear, zn, zfV);
                    double nb0 = NbarOpt(zn, zp, zfV);
                    double gammaP = PseudoGammaDegrees(r.gammaDegrees, L, v, rC, uC, tx, ty, out double thetaEff);
                    double eta = EtaFp(gammaP, Math.Atan(ty) * (180.0 / Math.PI));
                    r.thetaEffDegrees = (float)thetaEff;
                    r.eta = (float)eta;
                    double nb = ApplyEta(nb0, eta, zfV / zp);
                    n = double.IsPositiveInfinity(nb) ? nb : nb * d;
                }
                // 1/n fades to 0 (uniform) as the view gets parallel to the light.
                if (warpFade < 1.0)
                    n = warpFade > 0.0 ? n / warpFade : double.PositiveInfinity;

                r.nOpt = (float)n;
                n *= Math.Max(1e-3, input.nScale);
                double nMin = NMinOverD * d, nMax = NMaxOverD * d;
                if (double.IsNaN(n) || double.IsInfinity(n) || n > nMax)
                {
                    n = nMax;
                    r.nAtMax = true;
                }
                if (n < nMin)
                    n = nMin;
                r.n = (float)n;
                r.d = (float)d;

                // 5. Warp P and projection center C (C lies n in front of P's near plane, on the eye side).
                double cx = Clamp(0.0, x0, x1);
                double cz = Clamp(0.0, z0, z1);
                double cyy = y0 - n;
                double f = n + d;
                var W = Mat4d.FromRows(
                    1, 0, 0, 0,
                    0, (f + n) / (f - n), 0, -2.0 * f * n / (f - n),
                    0, 0, 1, 0,
                    0, 1, 0, 0);
                var T = Mat4d.Translation(-cx, -cyy, -cz);
                var WT = W * T;

                // 6. Fit to the unit cube. Every point of B has w = y - Cy in [n, n + d] > 0.
                double lx = double.MaxValue, hx = double.MinValue;
                double ly = double.MaxValue, hy = double.MinValue;
                double lz = double.MaxValue, hz = double.MinValue;
                // Depth range B alone would get (cz as it would be without the extrusion), for depthScale.
                double czBody = Clamp(0.0, z0Body, z1);
                double lzBody = double.MaxValue, hzBody = double.MinValue;
                for (int i = 0; i < s_Fit.Count; i++)
                {
                    Vec3d q = s_Fit[i];
                    WT.MulPoint(q, out double px, out double py, out double pz, out double pw);
                    double iw = 1.0 / pw;
                    px *= iw; py *= iw; pz *= iw;
                    lx = Math.Min(lx, px); hx = Math.Max(hx, px);
                    ly = Math.Min(ly, py); hy = Math.Max(hy, py);
                    lz = Math.Min(lz, pz); hz = Math.Max(hz, pz);
                    if (i < bodyFitCount)
                    {
                        double zb = (q.z - czBody) * iw;
                        lzBody = Math.Min(lzBody, zb); hzBody = Math.Max(hzBody, zb);
                    }
                }
                mRel = FitBox(lx, hx, ly, hy, lz, hz, g) * WT * R;
                if (extruded)
                    r.depthScale = (float)(FitExtent(lzBody, hzBody) / FitExtent(lz, hz));
            }

            // 7. Every vertex of B must land inside the unit cube.
            var mAbs = mRel * Mat4d.Translation(-eye.x, -eye.y, -eye.z);
            foreach (var p in s_Body)
            {
                mAbs.MulPoint(p, out double cx, out double cy, out double cz, out double cw);
                const double tol = 1.0 + 1e-3;
                if (!(cw > 0) || Math.Abs(cx) > cw * tol || Math.Abs(cy) > cw * tol || Math.Abs(cz) > cw * tol)
                {
                    r.status = "Fit check failed (body point outside the unit cube)";
                    return;
                }
            }

            r.worldToShadow = mAbs.ToMatrix4x4();
            r.worldToShadowRelative = mRel.ToMatrix4x4();
            r.valid = true;
            if (r.uniform)
                r.status = input.mode == LiSPSMWarpMode.Uniform ? "Uniform (mode)" : "Uniform (B is flat along the warp axis)";
            else if (r.nAtMax)
                r.status = "LiSPSM (n at its uniform limit)";
            else
                r.status = "LiSPSM";
        }

        /// <summary>Maps [x0,x1] x [y0,y1] x [z0,z1] to the unit cube, keeping (1 - g/2) of the range as margin in x and y.</summary>
        static Mat4d FitBox(double x0, double x1, double y0, double y1, double z0, double z1, double g)
        {
            Widen(ref x0, ref x1);
            Widen(ref y0, ref y1);
            Widen(ref z0, ref z1);
            double fx = g / (x1 - x0);
            double fy = g / (y1 - y0);
            double fz = 2.0 / ((z1 - z0) * (1.0 + 2e-3));
            return Mat4d.FromRows(
                fx, 0, 0, -fx * (x1 + x0) * 0.5,
                0, fy, 0, -fy * (y1 + y0) * 0.5,
                0, 0, fz, -fz * (z1 + z0) * 0.5,
                0, 0, 0, 1);
        }

        /// <summary>Extent that <see cref="FitBox"/> maps to g NDC units (after <see cref="Widen"/>).</summary>
        static double FitExtent(double lo, double hi)
        {
            Widen(ref lo, ref hi);
            return hi - lo;
        }

        static void Widen(ref double lo, ref double hi)
        {
            if (hi - lo < 1e-12)
            {
                lo -= 1e-6;
                hi += 1e-6;
            }
        }

        static double Clamp(double x, double lo, double hi) => x < lo ? lo : (x > hi ? hi : x);

        static double ClampPseudoNear(double pseudoNear, double a, double b) => Clamp(Math.Max(pseudoNear, a), a, b);

        /// <summary>Optimal n normalized by (zf - z0), with a pseudo near plane zp (Lloyd eq. 5.64) and the 5.65 cap.</summary>
        static double NbarOpt(double z0, double zp, double zf)
        {
            double span = Math.Max(zf - z0, 1e-9);
            double nb = (z0 + Math.Sqrt(zp * zf)) / span;
            if (zp > z0)
            {
                double vnp = (zp - z0) / span;
                if (vnp >= 2.0 / 3.0)
                    return double.PositiveInfinity;
                nb = Math.Max(nb, vnp / (2.0 - 3.0 * vnp));
            }
            return nb;
        }

        /// <summary>
        /// Lloyd's pseudo-gamma for a 3D frustum (thesis 5.2.2.1): gamma rescaled so that it reaches the vertical half
        /// field of view exactly when the corners of the far face start to dip below the eye along the warp axis, which
        /// happens at tan(gamma) = tx |u.r| + ty |u.u| (u: light direction projected perpendicular to the view).
        /// <paramref name="thetaEffDegrees"/> is that gamma.
        /// </summary>
        static double PseudoGammaDegrees(double gammaDegrees, Vec3d L, Vec3d v, Vec3d rC, Vec3d uC, double tx, double ty, out double thetaEffDegrees)
        {
            Vec3d u = L - v * Vec3d.Dot(L, v);
            double ur = 0.0, uu = 1.0;
            if (u.Length > 1e-9)
            {
                u = u.Normalized();
                ur = Math.Abs(Vec3d.Dot(u, rC));
                uu = Math.Abs(Vec3d.Dot(u, uC));
            }
            double spread = Math.Max(tx * ur + ty * uu, 1e-9);
            thetaEffDegrees = Math.Atan(spread) * (180.0 / Math.PI);
            if (gammaDegrees >= 90.0)
                return 90.0;
            return Math.Atan(Math.Tan(gammaDegrees * (Math.PI / 180.0)) * ty / spread) * (180.0 / Math.PI);
        }

        static double SmoothStep(double a, double b, double x)
        {
            double t = Clamp((x - a) / (b - a), 0.0, 1.0);
            return t * t * (3.0 - 2.0 * t);
        }

        /// <summary>Lloyd's eta(gamma) for perspective aliasing (eq. 5.76): -1 = uniform, 0 = LiSPSM.</summary>
        static double EtaFp(double gamma, double theta)
        {
            double ga = theta / 3.0, gb = theta, gc = theta + 0.3 * (90.0 - theta);
            const double eb = -0.2, ec = 0.0;
            const double deg = Math.PI / 180.0;
            if (gamma <= ga)
                return -1.0;
            if (gamma <= gb)
                return -1.0 + (eb + 1.0) * (1.0 - Math.Cos(deg * 90.0 * (gamma - ga) / Math.Max(gb - ga, 1e-6)));
            if (gamma < gc)
                return eb + (ec - eb) * Math.Sin(deg * 90.0 * (gamma - gb) / Math.Max(gc - gb, 1e-6));
            return ec;
        }

        /// <summary>Lloyd eq. 5.33 rewritten for the normalized n: eta = -1 gives infinity (uniform), 0 the LiSPSM value, 1 PSM.</summary>
        static double ApplyEta(double nb0, double eta, double alpha)
        {
            if (double.IsPositiveInfinity(nb0) || eta <= -1.0 + 1e-6)
                return double.PositiveInfinity;
            if (eta < 0.0)
                return (nb0 - eta) / (1.0 + eta);
            return nb0 / (1.0 + eta * Math.Sqrt(Math.Max(alpha, 1.0)));
        }

        /// <summary>Distance (meters) the near culling plane is pushed toward the light, so it never culls a caster.</summary>
        public const float CasterNearPlanePushBack = 1e5f;

        /// <summary>
        /// The 6 inward culling planes of a world-to-clip matrix in OpenGL conventions, in Unity's order
        /// (left, right, bottom, top, near, far). Unity's culling requires exactly 6. The near plane is pushed far toward
        /// the light so casters between the light and B are kept (they are depth clamped when rendered).
        /// </summary>
        public static void ExtractCasterCullingPlanes(Matrix4x4 m, Plane[] planes)
        {
            Vector4 r0 = m.GetRow(0), r1 = m.GetRow(1), r2 = m.GetRow(2), r3 = m.GetRow(3);
            planes[0] = MakePlane(r3 + r0);
            planes[1] = MakePlane(r3 - r0);
            planes[2] = MakePlane(r3 + r1);
            planes[3] = MakePlane(r3 - r1);
            var near = MakePlane(r3 + r2);
            if (near.distance < float.MaxValue * 0.5f)
                near.distance += CasterNearPlanePushBack;
            planes[4] = near;
            planes[5] = MakePlane(r3 - r2);
        }

        static Plane MakePlane(Vector4 p)
        {
            var n = new Vector3(p.x, p.y, p.z);
            float len = n.magnitude;
            if (len < 1e-20f)
                return new Plane(Vector3.up, float.MaxValue); // degenerate: never culls
            return new Plane(n / len, p.w / len);
        }
    }

    /// <summary>Vertices of the intersection of a view frustum with an axis-aligned box (both convex).</summary>
    static class ConvexBody
    {
        // Corner order: near BL, TL, TR, BR (0..3), far BL, TL, TR, BR (4..7).
        static readonly int[] k_FrustumEdges = { 0, 1, 1, 2, 2, 3, 3, 0, 4, 5, 5, 6, 6, 7, 7, 4, 0, 4, 1, 5, 2, 6, 3, 7 };
        static readonly int[] k_FrustumFaces = { 0, 1, 2, 3, 4, 5, 6, 7, 0, 1, 5, 4, 1, 2, 6, 5, 2, 3, 7, 6, 3, 0, 4, 7 };

        static readonly Vec3d[] s_PlaneN = new Vec3d[12];
        static readonly double[] s_PlaneD = new double[12];
        static readonly Vec3d[] s_Box = new Vec3d[8];

        /// <summary>
        /// Every vertex of (frustum ∩ box) is a frustum corner inside the box, a box corner inside the frustum,
        /// or the intersection of an edge of one polyhedron with a face plane of the other.
        /// </summary>
        public static void IntersectFrustumWithAabb(Vec3d[] f, Vec3d bmin, Vec3d bmax, List<Vec3d> output)
        {
            output.Clear();

            Vec3d centroid = default;
            for (int i = 0; i < 8; i++)
                centroid += f[i];
            centroid /= 8.0;

            double scale = 1.0;
            for (int i = 0; i < 8; i++)
                scale = Math.Max(scale, (f[i] - centroid).Length);
            scale = Math.Max(scale, (bmax - bmin).Length);
            double eps = 1e-7 * scale;

            // Frustum planes (inward), Newell normals over each quad.
            for (int face = 0; face < 6; face++)
            {
                Vec3d nrm = default, fc = default;
                for (int k = 0; k < 4; k++)
                {
                    Vec3d a = f[k_FrustumFaces[face * 4 + k]];
                    Vec3d b = f[k_FrustumFaces[face * 4 + (k + 1) % 4]];
                    nrm.x += (a.y - b.y) * (a.z + b.z);
                    nrm.y += (a.z - b.z) * (a.x + b.x);
                    nrm.z += (a.x - b.x) * (a.y + b.y);
                    fc += a;
                }
                fc /= 4.0;
                double len = nrm.Length;
                nrm = len > 1e-30 ? nrm / len : new Vec3d(0, 0, 0);
                double dd = -Vec3d.Dot(nrm, fc);
                if (Vec3d.Dot(nrm, centroid) + dd < 0)
                {
                    nrm = -nrm;
                    dd = -dd;
                }
                s_PlaneN[face] = nrm;
                s_PlaneD[face] = dd;
            }

            // Box planes (inward).
            s_PlaneN[6] = new Vec3d(1, 0, 0); s_PlaneD[6] = -bmin.x;
            s_PlaneN[7] = new Vec3d(-1, 0, 0); s_PlaneD[7] = bmax.x;
            s_PlaneN[8] = new Vec3d(0, 1, 0); s_PlaneD[8] = -bmin.y;
            s_PlaneN[9] = new Vec3d(0, -1, 0); s_PlaneD[9] = bmax.y;
            s_PlaneN[10] = new Vec3d(0, 0, 1); s_PlaneD[10] = -bmin.z;
            s_PlaneN[11] = new Vec3d(0, 0, -1); s_PlaneD[11] = bmax.z;

            for (int i = 0; i < 8; i++)
                s_Box[i] = new Vec3d((i & 1) != 0 ? bmax.x : bmin.x, (i & 2) != 0 ? bmax.y : bmin.y, (i & 4) != 0 ? bmax.z : bmin.z);

            // Corners of one solid inside the other.
            for (int i = 0; i < 8; i++)
            {
                if (Inside(f[i], 6, 12, eps))
                    output.Add(f[i]);
                if (Inside(s_Box[i], 0, 6, eps))
                    output.Add(s_Box[i]);
            }

            // Frustum edges against box planes.
            for (int e = 0; e < 12; e++)
                ClipEdge(f[k_FrustumEdges[e * 2]], f[k_FrustumEdges[e * 2 + 1]], 6, 12, eps, output);

            // Box edges against frustum planes.
            for (int bit = 1; bit <= 4; bit <<= 1)
                for (int i = 0; i < 8; i++)
                    if ((i & bit) == 0)
                        ClipEdge(s_Box[i], s_Box[i | bit], 0, 6, eps, output);
        }

        static void ClipEdge(Vec3d a, Vec3d b, int planeBegin, int planeEnd, double eps, List<Vec3d> output)
        {
            for (int p = planeBegin; p < planeEnd; p++)
            {
                double da = Vec3d.Dot(s_PlaneN[p], a) + s_PlaneD[p];
                double db = Vec3d.Dot(s_PlaneN[p], b) + s_PlaneD[p];
                if ((da < 0) == (db < 0))
                    continue;
                double t = da / (da - db);
                Vec3d x = a + (b - a) * t;
                if (Inside(x, 0, 12, eps))
                    output.Add(x);
            }
        }

        static bool Inside(Vec3d p, int planeBegin, int planeEnd, double eps)
        {
            for (int i = planeBegin; i < planeEnd; i++)
                if (Vec3d.Dot(s_PlaneN[i], p) + s_PlaneD[i] < -eps)
                    return false;
            return true;
        }
    }

    /// <summary>Minimal double-precision 3D vector.</summary>
    struct Vec3d
    {
        public double x, y, z;

        public Vec3d(double x, double y, double z)
        {
            this.x = x;
            this.y = y;
            this.z = z;
        }

        public static Vec3d From(Vector3 v) => new Vec3d(v.x, v.y, v.z);
        public Vector3 ToVector3() => new Vector3((float)x, (float)y, (float)z);
        public double LengthSq => x * x + y * y + z * z;
        public double Length => Math.Sqrt(LengthSq);
        public bool IsFinite => !(double.IsNaN(x) || double.IsNaN(y) || double.IsNaN(z) || double.IsInfinity(x) || double.IsInfinity(y) || double.IsInfinity(z));

        public Vec3d Normalized()
        {
            double l = Length;
            return l > 1e-300 ? this / l : new Vec3d(0, 0, 0);
        }

        public static double Dot(Vec3d a, Vec3d b) => a.x * b.x + a.y * b.y + a.z * b.z;
        public static Vec3d Cross(Vec3d a, Vec3d b) => new Vec3d(a.y * b.z - a.z * b.y, a.z * b.x - a.x * b.z, a.x * b.y - a.y * b.x);
        public static Vec3d operator +(Vec3d a, Vec3d b) => new Vec3d(a.x + b.x, a.y + b.y, a.z + b.z);
        public static Vec3d operator -(Vec3d a, Vec3d b) => new Vec3d(a.x - b.x, a.y - b.y, a.z - b.z);
        public static Vec3d operator -(Vec3d a) => new Vec3d(-a.x, -a.y, -a.z);
        public static Vec3d operator *(Vec3d a, double s) => new Vec3d(a.x * s, a.y * s, a.z * s);
        public static Vec3d operator /(Vec3d a, double s) => new Vec3d(a.x / s, a.y / s, a.z / s);
    }

    /// <summary>Minimal double-precision 4x4 matrix (row-major fields, column-vector convention like Matrix4x4).</summary>
    struct Mat4d
    {
        public double m00, m01, m02, m03, m10, m11, m12, m13, m20, m21, m22, m23, m30, m31, m32, m33;

        public static Mat4d FromRows(
            double a00, double a01, double a02, double a03,
            double a10, double a11, double a12, double a13,
            double a20, double a21, double a22, double a23,
            double a30, double a31, double a32, double a33)
        {
            return new Mat4d
            {
                m00 = a00, m01 = a01, m02 = a02, m03 = a03,
                m10 = a10, m11 = a11, m12 = a12, m13 = a13,
                m20 = a20, m21 = a21, m22 = a22, m23 = a23,
                m30 = a30, m31 = a31, m32 = a32, m33 = a33,
            };
        }

        public static Mat4d Translation(double x, double y, double z) => FromRows(1, 0, 0, x, 0, 1, 0, y, 0, 0, 1, z, 0, 0, 0, 1);

        public static Mat4d operator *(Mat4d a, Mat4d b)
        {
            return FromRows(
                a.m00 * b.m00 + a.m01 * b.m10 + a.m02 * b.m20 + a.m03 * b.m30,
                a.m00 * b.m01 + a.m01 * b.m11 + a.m02 * b.m21 + a.m03 * b.m31,
                a.m00 * b.m02 + a.m01 * b.m12 + a.m02 * b.m22 + a.m03 * b.m32,
                a.m00 * b.m03 + a.m01 * b.m13 + a.m02 * b.m23 + a.m03 * b.m33,
                a.m10 * b.m00 + a.m11 * b.m10 + a.m12 * b.m20 + a.m13 * b.m30,
                a.m10 * b.m01 + a.m11 * b.m11 + a.m12 * b.m21 + a.m13 * b.m31,
                a.m10 * b.m02 + a.m11 * b.m12 + a.m12 * b.m22 + a.m13 * b.m32,
                a.m10 * b.m03 + a.m11 * b.m13 + a.m12 * b.m23 + a.m13 * b.m33,
                a.m20 * b.m00 + a.m21 * b.m10 + a.m22 * b.m20 + a.m23 * b.m30,
                a.m20 * b.m01 + a.m21 * b.m11 + a.m22 * b.m21 + a.m23 * b.m31,
                a.m20 * b.m02 + a.m21 * b.m12 + a.m22 * b.m22 + a.m23 * b.m32,
                a.m20 * b.m03 + a.m21 * b.m13 + a.m22 * b.m23 + a.m23 * b.m33,
                a.m30 * b.m00 + a.m31 * b.m10 + a.m32 * b.m20 + a.m33 * b.m30,
                a.m30 * b.m01 + a.m31 * b.m11 + a.m32 * b.m21 + a.m33 * b.m31,
                a.m30 * b.m02 + a.m31 * b.m12 + a.m32 * b.m22 + a.m33 * b.m32,
                a.m30 * b.m03 + a.m31 * b.m13 + a.m32 * b.m23 + a.m33 * b.m33);
        }

        public void MulPoint(Vec3d p, out double x, out double y, out double z, out double w)
        {
            x = m00 * p.x + m01 * p.y + m02 * p.z + m03;
            y = m10 * p.x + m11 * p.y + m12 * p.z + m13;
            z = m20 * p.x + m21 * p.y + m22 * p.z + m23;
            w = m30 * p.x + m31 * p.y + m32 * p.z + m33;
        }

        public Matrix4x4 ToMatrix4x4()
        {
            var m = new Matrix4x4();
            m.m00 = (float)m00; m.m01 = (float)m01; m.m02 = (float)m02; m.m03 = (float)m03;
            m.m10 = (float)m10; m.m11 = (float)m11; m.m12 = (float)m12; m.m13 = (float)m13;
            m.m20 = (float)m20; m.m21 = (float)m21; m.m22 = (float)m22; m.m23 = (float)m23;
            m.m30 = (float)m30; m.m31 = (float)m31; m.m32 = (float)m32; m.m33 = (float)m33;
            return m;
        }
    }
}
