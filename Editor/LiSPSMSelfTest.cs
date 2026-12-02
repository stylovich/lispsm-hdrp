using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace LiSPSM.Editor
{
    /// <summary>
    /// Property checks and reference values for <see cref="LiSPSMMath"/>. Menu: Tools > LiSPSM > Run Math Self-Test.
    /// Random cameras and lights over a Sponza-sized box, for both falloffs:
    /// every point of the body B must land inside the unit cube, a light ray must keep its shadow-map texel,
    /// depth must grow away from the light, and the matrix must stay finite.
    /// </summary>
    public static class LiSPSMSelfTest
    {
        [MenuItem("Tools/LiSPSM/Run Math Self-Test")]
        static void RunFromMenu()
        {
            string report = Run(out bool passed);
            if (passed)
                Debug.Log(report);
            else
                Debug.LogError(report);
        }

        public static string Run(out bool passed)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            var failures = new List<string>();
            void Check(bool ok, string what)
            {
                if (!ok)
                    failures.Add(what);
            }

            var rnd = new System.Random(42);
            float R(float a, float b) => a + (float)rnd.NextDouble() * (b - a);
            // Its own sequence, so the extrusion checks leave the random cameras and lights as they were.
            var rndExt = new System.Random(7);
            float RExt(float a, float b) => a + (float)rndExt.NextDouble() * (b - a);
            Vector3 RandomDir()
            {
                var v = new Vector3(R(-1, 1), R(-1, 1), R(-1, 1));
                return v.sqrMagnitude < 1e-4f ? Vector3.down : v.normalized;
            }

            var scene = new Bounds(new Vector3(0, 7, 0), new Vector3(40, 16, 20));
            var body = new List<Vector3>();
            foreach (var falloff in new[] { LiSPSMFalloff.Lloyd, LiSPSMFalloff.Authors2006 })
            {
                int valid = 0, atMax = 0, insideFails = 0, rayFails = 0, depthFails = 0, nanFails = 0, gainCount = 0, texelFails = 0;
                int extValid = 0, extInvalid = 0, extRowFails = 0, extInsideFails = 0, extHeightFails = 0, extScaleFails = 0;
                float worstHeight = 0, minDepthScale = 1;
                double gainSum = 0, worstTexel = 0;
                float worstRay = 0;
                for (int k = 0; k < 2000; k++)
                {
                    var eye = new Vector3(R(-15, 15), R(1, 10), R(-7, 7));
                    var rot = Quaternion.LookRotation(RandomDir(), Vector3.up);
                    var light = RandomDir();
                    if (light.y > 0)
                        light.y = -light.y;
                    var input = MakeInput(eye, rot, R(30, 90), R(1.2f, 2.1f), R(0.03f, 0.5f), R(10, 120), light, scene, true,
                        falloff, LiSPSMWarpMode.LiSPSM, k % 2 == 0 ? 0f : 2f);
                    var r = new LiSPSMResult();
                    LiSPSMMath.Compute(input, ref r, body);
                    if (!r.valid)
                        continue;
                    valid++;
                    if (r.nAtMax)
                        atMax++;

                    var m = r.worldToShadow;
                    for (int i = 0; i < 4; i++)
                        for (int j = 0; j < 4; j++)
                            if (float.IsNaN(m[i, j]) || float.IsInfinity(m[i, j]))
                                nanFails++;

                    foreach (var p in body)
                    {
                        var c = m * new Vector4(p.x, p.y, p.z, 1);
                        if (c.w <= 0 || Mathf.Abs(c.x) > c.w * 1.002f || Mathf.Abs(c.y) > c.w * 1.002f || Mathf.Abs(c.z) > c.w * 1.002f)
                            insideFails++;
                        var p2 = p - input.lightDir * 3f;
                        var c2 = m * new Vector4(p2.x, p2.y, p2.z, 1);
                        float du = Mathf.Abs(c.x / c.w - c2.x / c2.w), dv = Mathf.Abs(c.y / c.w - c2.y / c2.w);
                        worstRay = Mathf.Max(worstRay, Mathf.Max(du, dv));
                        if (du > 1e-3f || dv > 1e-3f)
                            rayFails++;
                        if (!(c2.z / c2.w < c.z / c.w))
                            depthFails++;
                    }

                    // Depth range extended toward the light (PCSS), in both modes: x, y and w as without it, B and what is
                    // above it up to the extrusion inside the unit cube, heights above a receiver recovered from depth
                    // the way the receiver shader does, and depthScale = ratio of the depth slopes along the light.
                    {
                        var plainInput = input;
                        if (k % 4 == 3)
                            plainInput.mode = LiSPSMWarpMode.Uniform;
                        var rp = r;
                        if (k % 4 == 3)
                            LiSPSMMath.Compute(plainInput, ref rp, null);
                        var extInput = plainInput;
                        extInput.maxExtrusion = RExt(2f, 90f);
                        extInput.extrudeToCasters = k % 3 == 0;
                        extInput.casterBounds = scene;
                        var re = new LiSPSMResult();
                        LiSPSMMath.Compute(extInput, ref re, null);
                        if (!rp.valid || !re.valid)
                        {
                            extInvalid++;
                        }
                        else
                        {
                            extValid++;
                            var mp = rp.worldToShadow;
                            var me = re.worldToShadow;
                            foreach (int row in new[] { 0, 1, 3 })
                                for (int j = 0; j < 4; j++)
                                    if (Mathf.Abs(me[row, j] - mp[row, j]) > 1e-5f * Mathf.Max(1f, Mathf.Abs(mp[row, j])))
                                        extRowFails++;

                            Vector3 toLight = -input.lightDir;
                            float top = float.MinValue;
                            for (int i = 0; i < 8; i++)
                                top = Mathf.Max(top, Vector3.Dot(toLight, new Vector3((i & 1) != 0 ? scene.max.x : scene.min.x,
                                    (i & 2) != 0 ? scene.max.y : scene.min.y, (i & 4) != 0 ? scene.max.z : scene.min.z)));
                            float gzp = Vector3.Dot(new Vector3(mp.m20, mp.m21, mp.m22), toLight);
                            float gze = Vector3.Dot(new Vector3(me.m20, me.m21, me.m22), toLight);
                            minDepthScale = Mathf.Min(minDepthScale, re.depthScale);
                            if (rp.depthScale != 1f || !(re.depthScale > 0f && re.depthScale <= 1f)
                                || !(Mathf.Abs(gze / gzp - re.depthScale) <= 1e-3f * re.depthScale))
                                extScaleFails++;
                            // Vertices of B, then points between them (inside B: it is convex).
                            for (int bi = 0; bi < 2 * body.Count; bi++)
                            {
                                var p = bi < body.Count ? body[bi]
                                    : Vector3.Lerp(body[bi - body.Count], body[(bi * 7 + 3) % body.Count], RExt(0.1f, 0.9f));
                                float h = 0.98f * extInput.maxExtrusion;
                                if (extInput.extrudeToCasters)
                                    h = Mathf.Max(0f, Mathf.Min(h, 0.98f * (top - Vector3.Dot(toLight, p))));
                                var q = p + toLight * h;
                                var c = me * new Vector4(p.x, p.y, p.z, 1);
                                var cq = me * new Vector4(q.x, q.y, q.z, 1);
                                if (c.w <= 0 || cq.w <= 0 || Mathf.Abs(c.z) > c.w * 1.002f || Mathf.Abs(cq.z) > cq.w * 1.002f
                                    || Mathf.Abs(cq.x) > cq.w * 1.002f || Mathf.Abs(cq.y) > cq.w * 1.002f)
                                    extInsideFails++;
                                // LiSPSMReceiver.hlsl: height = (stored depth * receiver w - receiver z) / (depth row . L).
                                float recovered = (cq.z / cq.w * c.w - c.z) / gze;
                                float err = Mathf.Abs(recovered - h) / Mathf.Max(1f, h);
                                worstHeight = Mathf.Max(worstHeight, err);
                                if (!(err < 2e-3f))
                                    extHeightFails++;
                            }
                        }
                    }

                    // Texel density gain near the camera along the warp axis, LiSPSM vs uniform.
                    var uniformInput = input;
                    uniformInput.mode = LiSPSMWarpMode.Uniform;
                    var ru = new LiSPSMResult();
                    LiSPSMMath.Compute(uniformInput, ref ru, null);
                    var pNear = eye + rot * Vector3.forward * Mathf.Max(input.cameraNear, 1f);
                    if (ru.valid && scene.Contains(pNear))
                    {
                        gainSum += Density(m, pNear, r.lightUp) / Mathf.Max(1e-6f, Density(ru.worldToShadow, pNear, r.lightUp));
                        gainCount++;
                    }

                    // Reference texel of Limit In Meters: the same in both modes, and the uniform map's own texel
                    // (affine map, w = 1: 2 NDC units per resolution texels over 1 / |row|).
                    if (ru.valid)
                    {
                        var mu = ru.worldToShadow;
                        double tu = 2.0 / (input.resolution * new Vector3(mu.m00, mu.m01, mu.m02).magnitude);
                        double tv = 2.0 / (input.resolution * new Vector3(mu.m10, mu.m11, mu.m12).magnitude);
                        double err = Math.Max(Math.Abs(ru.uniformTexel.x / tu - 1.0), Math.Abs(ru.uniformTexel.y / tv - 1.0));
                        worstTexel = Math.Max(worstTexel, err);
                        if (!(err < 1e-4) || r.uniformTexel != ru.uniformTexel)
                            texelFails++;
                    }
                }

                sb.AppendLine(string.Format(ci,
                    "[{0}] valid={1}/2000 nAtMax={2} insideFails={3} rayFails={4} worstRay={5:E2} depthFails={6} nan={7} meanNearGain={8:F2} uniformTexelFails={9} worst={10:E2}",
                    falloff, valid, atMax, insideFails, rayFails, worstRay, depthFails, nanFails, gainSum / Math.Max(1, gainCount), texelFails, worstTexel));
                Check(valid > 1800, falloff + ": too many invalid setups");
                Check(insideFails == 0, falloff + ": body points outside the unit cube");
                Check(rayFails == 0, falloff + ": light rays change texel");
                Check(depthFails == 0, falloff + ": depth not increasing away from the light");
                Check(nanFails == 0, falloff + ": non-finite matrix entries");
                Check(gainSum / Math.Max(1, gainCount) > 1.5, falloff + ": no texel density gain near the camera");
                Check(texelFails == 0, falloff + ": uniformTexel differs from the uniform map's texel");
                sb.AppendLine(string.Format(ci,
                    "[{0}] extrusion: valid={1} invalid={2} rowFails={3} insideFails={4} heightFails={5} worstHeight={6:E2} depthScaleFails={7} minDepthScale={8:F4}",
                    falloff, extValid, extInvalid, extRowFails, extInsideFails, extHeightFails, worstHeight, extScaleFails, minDepthScale));
                Check(extValid > 0 && extRowFails == 0, falloff + ": extrusion toward the light changes x, y or w");
                Check(extInvalid == 0, falloff + ": extrusion toward the light makes a valid map invalid");
                Check(extInsideFails == 0, falloff + ": extruded points outside the unit cube");
                Check(extHeightFails == 0, falloff + ": height above a receiver not recovered from depth");
                Check(extScaleFails == 0, falloff + ": depthScale differs from the ratio of the depth slopes");
            }

            // Reference case: light perpendicular to the view (gamma 90), near 0.3, far 50.
            // Expected n = z0 + sqrt(z0 * z1) = 0.3 + sqrt(0.3 * 50) and d = 49.7, for both falloffs.
            var big = new Bounds(Vector3.zero, Vector3.one * 1000f);
            var forward = Quaternion.LookRotation(Vector3.forward, Vector3.up);
            foreach (var falloff in new[] { LiSPSMFalloff.Lloyd, LiSPSMFalloff.Authors2006 })
            {
                var r1 = new LiSPSMResult();
                LiSPSMMath.Compute(MakeInput(Vector3.zero, forward, 60f, 16f / 9f, 0.3f, 50f, Vector3.down, big, false, falloff,
                    LiSPSMWarpMode.LiSPSM, 0f), ref r1, null);
                sb.AppendLine(string.Format(ci, "gamma 90 [{0}]: d={1:F4} (49.7) n={2:F5} (4.17298)", falloff, r1.d, r1.n));
                Check(r1.valid && Mathf.Abs(r1.d - 49.7f) < 1e-3f && Mathf.Abs(r1.n - 4.17298f) < 1e-3f, falloff + ": gamma 90 reference values");
            }

            // gamma 10, light behind and in front of the camera: the same n either way.
            foreach (var falloff in new[] { LiSPSMFalloff.Lloyd, LiSPSMFalloff.Authors2006 })
            {
                float g = 10f * Mathf.Deg2Rad;
                var behind = new Vector3(0, -Mathf.Sin(g), Mathf.Cos(g));
                var rb = new LiSPSMResult();
                var rf = new LiSPSMResult();
                LiSPSMMath.Compute(MakeInput(Vector3.zero, forward, 60f, 16f / 9f, 0.3f, 50f, behind, big, false, falloff, LiSPSMWarpMode.LiSPSM, 0f), ref rb, null);
                LiSPSMMath.Compute(MakeInput(Vector3.zero, forward, 60f, 16f / 9f, 0.3f, 50f, -behind, big, false, falloff, LiSPSMWarpMode.LiSPSM, 0f), ref rf, null);
                sb.AppendLine(string.Format(ci, "gamma 10 [{0}]: n/d={1:F3} nAtMax={2} (front: n/d={3:F3})", falloff, rb.n / rb.d, rb.nAtMax, rf.n / rf.d));
                Check(rb.valid && rf.valid && Mathf.Abs(rb.n - rf.n) <= 1e-4f * Mathf.Max(1f, rb.n), falloff + ": light in front and behind give different n");
                if (falloff == LiSPSMFalloff.Lloyd)
                    Check(rb.nAtMax, "Lloyd: gamma 10 should fall back to uniform");
            }

            // Lloyd falloff must be continuous while gamma goes from 90 to 0.
            {
                float prev = float.NaN, maxJump = 0f;
                int bad = 0;
                for (int deg = 90; deg >= 0; deg--)
                {
                    float g = deg * Mathf.Deg2Rad;
                    var l = new Vector3(0, -Mathf.Sin(g), Mathf.Cos(g));
                    var r4 = new LiSPSMResult();
                    LiSPSMMath.Compute(MakeInput(new Vector3(0, 5, -10), forward, 60f, 16f / 9f, 0.3f, 50f, l, scene, true,
                        LiSPSMFalloff.Lloyd, LiSPSMWarpMode.LiSPSM, 0f), ref r4, null);
                    if (!r4.valid || float.IsNaN(r4.n))
                    {
                        bad++;
                        continue;
                    }
                    float lnd = Mathf.Log(r4.n / r4.d);
                    if (!float.IsNaN(prev))
                        maxJump = Mathf.Max(maxJump, Mathf.Abs(lnd - prev));
                    prev = lnd;
                }
                sb.AppendLine(string.Format(ci, "gamma sweep [Lloyd]: invalid={0} max |dlog(n/d)| per degree={1:F3}", bad, maxJump));
                Check(bad == 0 && maxJump < 1f, "Lloyd: n jumps while gamma changes");
            }

            // View direction close to the light direction, in 0.01 degree steps: n and the warp axis must change gradually
            // (the warp fades out near the light axis instead of switching). Radial: the light leaves the view direction
            // along the camera right, 3 -> 0.01 degrees. Tangential: the view pans past the light axis at 0.5 degrees.
            foreach (bool tangential in new[] { false, true })
            foreach (var falloff in new[] { LiSPSMFalloff.Lloyd, LiSPSMFalloff.Authors2006 })
            {
                var view = Quaternion.LookRotation(new Vector3(0.3f, -0.8f, 0.5f).normalized, Vector3.up);
                Vector3 f = view * Vector3.forward, right = view * Vector3.right, up = view * Vector3.up;
                float closest = 0.5f * Mathf.Deg2Rad;
                double prevLog = double.NaN, maxJump = 0, maxTurn = 0;
                Vector3 prevAxis = Vector3.zero;
                int invalid = 0;
                for (int i = 300; i >= (tangential ? -300 : 1); i--)
                {
                    float a = i * 0.01f * Mathf.Deg2Rad;
                    var l = tangential
                        ? (f + right * Mathf.Tan(a) + up * Mathf.Tan(closest)).normalized
                        : (f * Mathf.Cos(a) + right * Mathf.Sin(a)).normalized;
                    var r5 = new LiSPSMResult();
                    LiSPSMMath.Compute(MakeInput(new Vector3(0, 8, 0), view, 50f, 16f / 9f, 0.3f, 500f, l, scene, true, falloff,
                        LiSPSMWarpMode.LiSPSM, 0f), ref r5, null);
                    if (!r5.valid || float.IsNaN(r5.n))
                    {
                        invalid++;
                        continue;
                    }
                    double lg = Math.Log(r5.n / r5.d);
                    if (!double.IsNaN(prevLog))
                        maxJump = Math.Max(maxJump, Math.Abs(lg - prevLog));
                    if (prevAxis != Vector3.zero)
                    {
                        double dot = Math.Abs((double)prevAxis.x * r5.lightUp.x + (double)prevAxis.y * r5.lightUp.y + (double)prevAxis.z * r5.lightUp.z);
                        maxTurn = Math.Max(maxTurn, Math.Acos(Math.Min(1.0, dot)) * (180.0 / Math.PI));
                    }
                    prevLog = lg;
                    prevAxis = r5.lightUp;
                }
                string sweep = tangential ? "tangential" : "radial";
                sb.AppendLine(string.Format(ci, "light-axis sweep {0} [{1}]: invalid={2} max |dlog(n/d)| per step={3:F3} max axis turn per step={4:F2} deg",
                    sweep, falloff, invalid, maxJump, maxTurn));
                Check(invalid == 0 && maxJump < 1.0, falloff + ": n jumps near the light axis (" + sweep + ")");
                Check(maxTurn < 10.0, falloff + ": warp axis jumps near the light axis (" + sweep + ")");
            }

            // View direction parallel to the light: must stay valid (uniform limit).
            {
                var rp = new LiSPSMResult();
                LiSPSMMath.Compute(MakeInput(new Vector3(0, 10, 0), Quaternion.LookRotation(Vector3.down, Vector3.forward), 60f, 1.7f, 0.1f, 30f,
                    Vector3.down, scene, true, LiSPSMFalloff.Lloyd, LiSPSMWarpMode.LiSPSM, 0f), ref rp, null);
                sb.AppendLine("view parallel to light: valid=" + rp.valid + " nAtMax=" + rp.nAtMax);
                Check(rp.valid && rp.nAtMax, "view parallel to the light");
            }

            passed = failures.Count == 0;
            sb.Insert(0, passed ? "LiSPSM math self-test PASSED\n" : "LiSPSM math self-test FAILED: " + string.Join("; ", failures) + "\n");
            return sb.ToString();
        }

        static float Density(Matrix4x4 m, Vector3 p, Vector3 axis)
        {
            var a = m * new Vector4(p.x, p.y, p.z, 1);
            var q = p + axis * 0.01f;
            var b = m * new Vector4(q.x, q.y, q.z, 1);
            return new Vector2(b.x / b.w - a.x / a.w, b.y / b.w - a.y / a.w).magnitude / 0.01f;
        }

        static LiSPSMInput MakeInput(Vector3 eye, Quaternion rot, float fovY, float aspect, float near, float far, Vector3 light,
            Bounds scene, bool clip, LiSPSMFalloff falloff, LiSPSMWarpMode mode, float pseudoNear)
        {
            var corners = new Vector3[8];
            var fwd = rot * Vector3.forward;
            var up = rot * Vector3.up;
            var right = rot * Vector3.right;
            float th = Mathf.Tan(0.5f * fovY * Mathf.Deg2Rad);
            for (int i = 0; i < 2; i++)
            {
                float z = i == 0 ? near : far;
                float h = z * th, w = h * aspect;
                corners[i * 4 + 0] = eye + fwd * z - right * w - up * h;
                corners[i * 4 + 1] = eye + fwd * z - right * w + up * h;
                corners[i * 4 + 2] = eye + fwd * z + right * w + up * h;
                corners[i * 4 + 3] = eye + fwd * z + right * w - up * h;
            }
            return new LiSPSMInput
            {
                eye = eye,
                viewDir = fwd,
                viewRight = right,
                viewUp = up,
                tanHalfFovY = th,
                tanHalfFovX = th * aspect,
                frustumCorners = corners,
                lightDir = light.normalized,
                clipBodyToBounds = clip,
                bodyBounds = scene,
                cameraNear = near,
                pseudoNear = pseudoNear,
                nScale = 1f,
                mode = mode,
                falloff = falloff,
                resolution = 4096,
                marginTexels = 4f,
            };
        }
    }
}
