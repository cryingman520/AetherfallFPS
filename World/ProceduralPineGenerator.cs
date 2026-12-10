using System;
using Microsoft.Xna.Framework;
using AetherfallFPS.Rendering;

namespace AetherfallFPS.World
{
    /// <summary>
    /// Deterministic runtime procedural geometry generator for layered Twilight Canyon pine trees.
    /// Builds curved tapered trunks, dead lower snags, radiating woody limbs, and sculpted 3D needle boughs
    /// directly into a shared static MeshBuilder without external assets or per-frame allocations.
    /// Triangle budget: ~395-410 tris (highDetail), 116 tris (lowDetail).
    /// </summary>
    public static class ProceduralPineGenerator
    {
        // Source-space only: no wind animation, camera-dependent LOD or extra alpha layers.
        private static readonly bool LobedCrowns =
            Environment.GetEnvironmentVariable("AETHERFALL_PINE_MASSES") != "0";
        private static readonly bool ClearBasinWalk =
            Environment.GetEnvironmentVariable("AETHERFALL_BASIN_PINE_CLEARANCE") != "0";

        // Neighbouring branch tiers share a broad pocket on one flank. A slight twist with
        // height avoids vertical cut-outs; the narrow leader retains its original outline.
        private static float CrownPocket(float azimuth, float yaw, float height)
        {
            float phase = azimuth - yaw + 0.55f * height;
            float lobe = 0.68f * MathF.Cos(phase) + 0.32f * MathF.Cos(2f * phase + 0.72f);
            return Math.Clamp((lobe + 0.33f) / 1.33f, 0f, 1f) * (1f - height * height);
        }

        private struct FastRng
        {
            private uint _state;

            public FastRng(int seed)
            {
                unchecked
                {
                    uint s = (uint)seed * 747796405u + 2891336453u;
                    s = ((s >> (int)((s >> 28) + 4u)) ^ s) * 277803737u;
                    s ^= s >> 22;
                    _state = s == 0u ? 0x6D2B79F5u : s;
                }
            }

            public uint NextUInt()
            {
                unchecked
                {
                    uint x = _state;
                    x ^= x << 13;
                    x ^= x >> 17;
                    x ^= x << 5;
                    _state = x;
                    return x;
                }
            }

            public float NextFloat()
            {
                return (NextUInt() & 0x00FFFFFFu) / 16777216f;
            }

            public float Range(float min, float max)
            {
                return min + (max - min) * NextFloat();
            }

            public int RangeInt(int minInclusive, int maxExclusive)
            {
                return minInclusive + (int)(NextUInt() % (uint)(maxExclusive - minInclusive));
            }
        }

        private readonly struct PinePalette
        {
            public readonly Color BarkBase;
            public readonly Color BarkMid;
            public readonly Color BarkTop;
            public readonly Color DeadWoodBase;
            public readonly Color DeadWoodTip;

            public readonly Color PineShadow;
            public readonly Color PineDeep;
            public readonly Color PineMid;
            public readonly Color PineLight;
            public readonly Color PineTip;

            public PinePalette(ref FastRng rng)
            {
                float barkWarm = rng.Range(-8f, 10f);
                BarkBase = MakeColor(54f + barkWarm * 0.5f, 38f + barkWarm * 0.3f, 30f);
                BarkMid = MakeColor(86f + barkWarm, 58f + barkWarm * 0.5f, 42f);
                BarkTop = MakeColor(108f + barkWarm, 75f + barkWarm * 0.6f, 52f);
                DeadWoodBase = MakeColor(84f + barkWarm * 0.4f, 68f + barkWarm * 0.3f, 56f);
                DeadWoodTip = MakeColor(120f + barkWarm * 0.3f, 104f + barkWarm * 0.3f, 88f);

                // Per-tree conifer hue shift: spans cool spruce-teal to warm twilight pine-olive
                float hueShift = rng.Range(-1f, 1f);
                float lumShift = rng.Range(-7f, 9f);

                PineShadow = MakeColor(
                    18f + hueShift * 4f + lumShift * 0.4f,
                    44f + lumShift * 0.6f,
                    40f - hueShift * 6f + lumShift * 0.4f);

                PineDeep = MakeColor(
                    28f + hueShift * 7f + lumShift * 0.5f,
                    66f + lumShift * 0.8f,
                    52f - hueShift * 8f + lumShift * 0.5f);

                PineMid = MakeColor(
                    44f + hueShift * 10f + lumShift * 0.7f,
                    96f + lumShift,
                    64f - hueShift * 9f + lumShift * 0.5f);

                PineLight = MakeColor(
                    68f + hueShift * 12f + lumShift * 0.8f,
                    122f + lumShift,
                    74f - hueShift * 8f + lumShift * 0.5f);

                PineTip = MakeColor(
                    104f + hueShift * 14f + lumShift * 0.9f,
                    146f + lumShift * 0.9f,
                    82f - hueShift * 7f + lumShift * 0.5f);
            }
        }

        private readonly struct TrunkCurve
        {
            public readonly Vector3 BasePos;
            public readonly float TotalHeight;
            public readonly float BaseRadius;
            public readonly Vector2 LeanDir;
            public readonly float LeanAmount;
            public readonly Vector2 BendDir;
            public readonly float BendAmount;

            public TrunkCurve(Vector3 basePos, float scale, float yaw, ref FastRng rng)
            {
                BasePos = basePos;
                TotalHeight = scale * rng.Range(7.45f, 8.75f);
                BaseRadius = scale * rng.Range(0.37f, 0.43f);

                float leanAngle = yaw + rng.Range(-MathF.PI, MathF.PI);
                LeanDir = new Vector2(MathF.Cos(leanAngle), MathF.Sin(leanAngle));
                LeanAmount = scale * rng.Range(0.14f, 0.38f);

                float bendAngle = leanAngle + rng.Range(1.1f, 2.3f);
                BendDir = new Vector2(MathF.Cos(bendAngle), MathF.Sin(bendAngle));
                BendAmount = scale * rng.Range(0.08f, 0.22f);
            }

            public Vector3 SamplePosition(float t)
            {
                float h = t * TotalHeight;
                float sway = t * t * LeanAmount;
                float sCurve = MathF.Sin(t * MathF.PI) * BendAmount;
                return new Vector3(
                    BasePos.X + LeanDir.X * sway + BendDir.X * sCurve,
                    BasePos.Y + h,
                    BasePos.Z + LeanDir.Y * sway + BendDir.Y * sCurve);
            }

            public float SampleRadius(float t)
            {
                if (t <= 0f)
                    return BaseRadius * 1.12f;
                if (t >= 1f)
                    return 0.015f;

                float flare = MathF.Pow(1f - Math.Clamp(t * 4.5f, 0f, 1f), 2f) * (BaseRadius * 0.16f);
                float core = BaseRadius * MathF.Pow(1f - t, 0.92f);
                return MathF.Max(0.02f, core + flare);
            }
        }

        // Only the original solid pines capture these faces. Raycasts use the same
        // triangle diagonals as MeshBuilder.AddQuad, never a widened root cylinder.
        internal sealed class GroundFoot
        {
            private readonly Vector3[] _lowerRing, _upperRing;
            private readonly BoundingBox _bounds;
            internal readonly float Bottom, RayCeiling;

            internal GroundFoot(ReadOnlySpan<Vector3> lower, ReadOnlySpan<Vector3> upper,
                float bottom, float ceiling)
            {
                _lowerRing = lower.ToArray();
                _upperRing = upper.ToArray();
                Bottom = bottom;
                RayCeiling = ceiling;
                Vector3 min = lower[0], max = lower[0];
                for (int i = 0; i < lower.Length; i++)
                {
                    min = Vector3.Min(min, Vector3.Min(lower[i], upper[i]));
                    max = Vector3.Max(max, Vector3.Max(lower[i], upper[i]));
                }
                min.Y = bottom;
                max.Y = ceiling;
                _bounds = new BoundingBox(min - new Vector3(.001f), max + new Vector3(.001f));
            }

            internal bool Raycast(Vector3 origin, Vector3 direction, ref float best)
            {
                Vector3 end = origin + direction * best;
                Vector3 min = Vector3.Min(origin, end), max = Vector3.Max(origin, end);
                if (max.X < _bounds.Min.X || min.X > _bounds.Max.X ||
                    max.Z < _bounds.Min.Z || min.Z > _bounds.Max.Z ||
                    max.Y < _bounds.Min.Y || min.Y > _bounds.Max.Y)
                    return false;

                float nearest = best;
                for (int i = 0; i < _lowerRing.Length; i++)
                {
                    int j = (i + 1) % _lowerRing.Length;
                    Vector3 a = _lowerRing[i], b = _lowerRing[j];
                    Vector3 downA = a, downB = b;
                    downA.Y = downB.Y = Bottom;
                    // First the skirt, then the original bark that also falls below
                    // the proxy on this hillside. No horizontal cap is rendered.
                    TestTriangle(downA, downB, b);
                    TestTriangle(downA, b, a);
                    TestTriangle(a, b, _upperRing[j]);
                    TestTriangle(a, _upperRing[j], _upperRing[i]);
                }

                bool found = nearest < best;
                best = nearest;
                return found;

                void TestTriangle(Vector3 a, Vector3 b, Vector3 c)
                {
                    Vector3 edge1 = b - a, edge2 = c - a;
                    Vector3 cross = Vector3.Cross(direction, edge2);
                    float determinant = Vector3.Dot(edge1, cross);
                    if (MathF.Abs(determinant) < 1e-7f) return;
                    Vector3 offset = origin - a, q = Vector3.Cross(offset, edge1);
                    float u = Vector3.Dot(offset, cross) / determinant;
                    float v = Vector3.Dot(direction, q) / determinant;
                    if (u < 0f || v < 0f || u + v > 1f) return;
                    float distance = Vector3.Dot(edge2, q) / determinant;
                    if (distance <= .05f || distance >= nearest) return;
                    Vector3 point = origin + direction * distance;
                    if (point.Y >= RayCeiling ||
                        point.Y < CanyonTerrain.SampleRenderedHeight(point.X, point.Z) - .001f)
                        return;
                    nearest = distance;
                }
            }
        }

        public static void AddPine(
            MeshBuilder mesh,
            MeshBuilder needles,
            Vector3 basePosition,
            float scale,
            float yaw,
            int seed,
            bool highDetail)
        {
            AddPine(mesh, needles, basePosition, scale, yaw, seed, highDetail, out _);
        }

        internal static void AddPine(MeshBuilder mesh, MeshBuilder needles, Vector3 basePosition,
            float scale, float yaw, int seed, bool highDetail, out float trunkEnvelope)
        {
            AddPine(mesh, needles, basePosition, scale, yaw, seed, highDetail, out trunkEnvelope, false, false, out _);
        }

        internal static void AddPine(MeshBuilder mesh, MeshBuilder needles, Vector3 basePosition,
            float scale, float yaw, int seed, bool highDetail, out float trunkEnvelope, bool groundOnTerrain,
            bool solid, out GroundFoot foot)
        {
            foot = null;
            trunkEnvelope = 0f;
            if (mesh == null)
                return;

            float safeScale = MathF.Max(0.15f, scale);
            var rng = new FastRng(seed * 92821 + (highDetail ? 17 : 53));
            var palette = new PinePalette(ref rng);
            var trunk = new TrunkCurve(basePosition, safeScale, yaw, ref rng);

            trunkEnvelope = BuildCurvedTrunk(mesh, in trunk, in palette, safeScale, yaw, highDetail, groundOnTerrain, solid, out foot);
            BuildDeadLowerBranches(mesh, in trunk, in palette, safeScale, yaw, ref rng, highDetail,
                seed >= 0 && (seed & 3) == 1 && !CanyonPropsBuilder.BasinSightlinePine(seed, basePosition)
                    ? ((seed >> 2) % 3) : -1, (seed & 4) != 0 ? 1 : -1);

            if (highDetail)
            {
                bool nearBasinWalk = ClearBasinWalk && CanyonPropsBuilder.BasinSightlinePine(seed, basePosition);
                // The two north-trail pines share a crowded crown. Match the original
                // seeded pair as well as their anchors so other layouts remain untouched.
                float contactSide = seed == 30 && Vector2.DistanceSquared(new(basePosition.X, basePosition.Z), new(-4.2703f,-50.6891f)) < .01f ? 1f :
                    seed == 34 && Vector2.DistanceSquared(new(basePosition.X, basePosition.Z), new(-1.2830f,-50.8029f)) < .01f ? -1f : 0f;
                BuildNeedleCrown(mesh, needles, in trunk, in palette, safeScale, yaw, ref rng, nearBasinWalk, seed % 5 == 2, contactSide);
            }
            else
            {
                BuildLowDetailCrown(mesh, in trunk, in palette, safeScale, yaw, ref rng);
            }
        }

        private static float BuildCurvedTrunk(
            MeshBuilder mesh,
            in TrunkCurve trunk,
            in PinePalette palette,
            float scale,
            float yaw,
            bool highDetail, bool groundOnTerrain, bool solid, out GroundFoot foot)
        {
            foot = null;
            int sides = highDetail ? 9 : 6;
            int segments = highDetail ? 8 : 4;

            Span<Vector3> ring0 = stackalloc Vector3[9];
            Span<Vector3> ring1 = stackalloc Vector3[9];

            // A continuous strip of bark bends with the trunk, but its facet still
            // breaks around the circumference. Use the same longitudinal secant on
            // both sides of each interior height ring. Rotate a look-ahead ring so
            // the real geometry also supplies the tangents, without extra trig.
            bool smoothBend = highDetail && groundOnTerrain;
            Span<Vector3> nextRing = stackalloc Vector3[9];
            Span<Vector3> lowerTangent = stackalloc Vector3[9];
            Span<Vector3> upperTangent = stackalloc Vector3[9];
            float buryOffset = 0.28f * scale;
            Vector3 prevCenter = trunk.SamplePosition(0f) - new Vector3(0f, buryOffset, 0f);
            float prevRadius = trunk.SampleRadius(0f);
            float envelope = prevRadius;
            Color prevColor = palette.BarkBase;
            float prevV = 0f;

            FillHorizontalRing(ring0, prevCenter, prevRadius, sides, yaw);

            float bottom = prevCenter.Y;
            if (groundOnTerrain)
            {
                // The origin uses the gameplay ground, but the downhill edge can
                // still overhang the rendered terrain. Leave buried rings untouched.
                float minGround = float.PositiveInfinity;
                for (int i = 0; i < sides; i++)
                {
                    for (int k = 0; k < 8; k++)
                    {
                        Vector3 q = Vector3.Lerp(ring0[i], ring0[(i + 1) % sides], k / 8f);
                        minGround = MathF.Min(minGround, CanyonTerrain.SampleRenderedHeight(q.X, q.Z));
                    }
                }
                if (minGround < bottom - .001f) bottom = minGround - .025f;
            }

            for (int s = 1; s <= segments; s++)
            {
                float t = s / (float)segments;
                bool isApex = (s == segments);
                Vector3 currCenter = trunk.SamplePosition(t);
                float currRadius = isApex ? 0f : trunk.SampleRadius(t);
                // The triangle faces interpolate consecutive rings. A common circle
                // enclosing every ring therefore encloses the entire curved trunk.
                float ox = currCenter.X-trunk.BasePos.X, oz = currCenter.Z-trunk.BasePos.Z;
                envelope = MathF.Max(envelope, MathF.Sqrt(ox*ox + oz*oz) + currRadius);
                Color currColor = t < 0.5f
                    ? Color.Lerp(palette.BarkBase, palette.BarkMid, t * 2f)
                    : Color.Lerp(palette.BarkMid, palette.BarkTop, (t - 0.5f) * 2f);
                float currV = t * trunk.TotalHeight * 0.45f;

                if (!isApex)
                {
                    if (!smoothBend || s == 1)
                        FillHorizontalRing(ring1, currCenter, currRadius, sides, yaw + t * 0.35f);
                    if (smoothBend && s < segments - 1)
                    {
                        float nextT = (s + 1) / (float)segments;
                        FillHorizontalRing(nextRing, trunk.SamplePosition(nextT), trunk.SampleRadius(nextT), sides, yaw + nextT * .35f);
                        for (int i = 0; i < sides; i++)
                            upperTangent[i] = nextRing[i] - ring0[i];
                    }
                    if (s == 1 && bottom < prevCenter.Y)
                    {
                        if (solid)
                            foot = new GroundFoot(ring0[..sides], ring1[..sides], bottom, trunk.BasePos.Y - .2f);

                        for (int i = 0; i < sides; i++)
                        {
                            int j = (i + 1) % sides;
                            Vector3 a = ring0[i], b = ring0[j], downA = a, downB = b;
                            downA.Y = downB.Y = bottom;
                            float u0 = i / (float)sides, u1 = (i + 1) / (float)sides;
                            float lowV = (bottom - a.Y) * .45f;
                            AddOutwardQuad(mesh, downA, downB, b, a, prevCenter,
                                prevColor, prevColor, prevColor, prevColor,
                                new Vector2(u0, lowV), new Vector2(u1, lowV),
                                new Vector2(u1, 0), new Vector2(u0, 0));
                        }
                    }

                    for (int i = 0; i < sides; i++)
                    {
                        int next = (i + 1) % sides;
                        float u0 = i / (float)sides;
                        float u1 = (i + 1) / (float)sides;

                        // A twisted, tapering pair of rings is a ruled patch, not a plane.
                        // Its local circumferential and longitudinal tangents meet at
                        // each corner. Keep adjacent bark facets sharp around the trunk.
                        Vector3 a = ring0[i], b = ring0[next], c = ring1[next], d = ring1[i];
                        Vector3 lower = b - a, upper = c - d, left = d - a, right = c - b;
                        if (d.Y <= a.Y || lower.LengthSquared() < 1e-8f || upper.LengthSquared() < 1e-8f)
                        {
                            // External generators may pass coordinates large enough to
                            // collapse a ring edge to one float. Retain the old fallback.
                            AddOutwardQuad(mesh, a, b, c, d, (prevCenter + currCenter) * 0.5f,
                                prevColor, prevColor, currColor, currColor,
                                new Vector2(u0, prevV), new Vector2(u1, prevV),
                                new Vector2(u1, currV), new Vector2(u0, currV));
                            continue;
                        }
                        // The nine-sided trunk is still visibly fluted, but bark is
                        // not nine flat boards: round the light across each panel.
                        // Preserve the authored root flare and the pointed cap.
                        static Vector3 PanelTangent(ReadOnlySpan<Vector3> ring, int k, int count, Vector3 edge)
                        {
                            Vector3 arc = (ring[(k + 1) % count] - ring[(k + count - 1) % count]) * .5f;
                            return Vector3.Lerp(edge, arc, .60f);
                        }
                        Vector3 lowerA = lower, lowerB = lower, upperC = upper, upperD = upper;
                        if (smoothBend && s > 1)
                        {
                            lowerA = PanelTangent(ring0, i, sides, lower);
                            lowerB = PanelTangent(ring0, next, sides, lower);
                        }
                        if (smoothBend && s < segments - 1)
                        {
                            upperC = PanelTangent(ring1, next, sides, upper);
                            upperD = PanelTangent(ring1, i, sides, upper);
                        }
                        var va = new VertexPositionNormalColorTexture(a, Vector3.Normalize(Vector3.Cross(smoothBend && s > 1 ? lowerTangent[i] : left, lowerA)),
                            prevColor, new Vector2(u0, prevV));
                        var vb = new VertexPositionNormalColorTexture(b, Vector3.Normalize(Vector3.Cross(smoothBend && s > 1 ? lowerTangent[next] : right, lowerB)),
                            prevColor, new Vector2(u1, prevV));
                        var vc = new VertexPositionNormalColorTexture(c, Vector3.Normalize(Vector3.Cross(smoothBend && s < segments - 1 ? upperTangent[next] : right, upperC)),
                            currColor, new Vector2(u1, currV));
                        var vd = new VertexPositionNormalColorTexture(d, Vector3.Normalize(Vector3.Cross(smoothBend && s < segments - 1 ? upperTangent[i] : left, upperD)),
                            currColor, new Vector2(u0, currV));
                        mesh.AddTriangle(va, vb, vc);
                        mesh.AddTriangle(va, vc, vd);
                    }

                    for (int i = 0; i < sides; i++)
                        ring0[i] = ring1[i];
                    if (smoothBend && s < segments - 1)
                    {
                        nextRing.CopyTo(ring1);
                        upperTangent.CopyTo(lowerTangent);
                    }
                }
                else
                {
                    Vector3 coneCenter = Vector3.Lerp(prevCenter, currCenter, 0.35f);
                    for (int i = 0; i < sides; i++)
                    {
                        int next = (i + 1) % sides;
                        float u0 = i / (float)sides;
                        float u1 = (i + 1) / (float)sides;

                        AddOutwardTriangle(
                            mesh,
                            ring0[i], ring0[next], currCenter,
                            coneCenter,
                            prevColor, prevColor, currColor,
                            new Vector2(u0, prevV), new Vector2(u1, prevV),
                            new Vector2((u0 + u1) * 0.5f, currV),
                            0f);
                    }
                }

                prevCenter = currCenter;
                prevRadius = currRadius;
                prevColor = currColor;
                prevV = currV;
            }
            return envelope + 0.0001f; // Float tolerance at world-space ring offsets.
        }

        private static void BuildDeadLowerBranches(
            MeshBuilder mesh,
            in TrunkCurve trunk,
            in PinePalette palette,
            float scale,
            float yaw,
            ref FastRng rng,
            bool highDetail, int forkedSnag, int hand)
        {
            int deadCount = highDetail ? 3 : 2;
            float baseAngle = yaw + rng.Range(0f, MathF.Tau);

            for (int i = 0; i < deadCount; i++)
            {
                float t = rng.Range(0.14f, 0.27f) + i * 0.025f;
                float angle = baseAngle + (i / (float)deadCount) * MathF.Tau + rng.Range(-0.55f, 0.55f);
                Vector3 dirXZ = new(MathF.Cos(angle), 0f, MathF.Sin(angle));

                Vector3 trunkPt = trunk.SamplePosition(t);
                float trunkR = trunk.SampleRadius(t);
                Vector3 root = trunkPt + dirXZ * (trunkR * 0.55f);

                float len = scale * rng.Range(0.55f, 1.05f);
                float baseThick = scale * rng.Range(0.055f, 0.085f);

                if (highDetail)
                {
                    // Kinked two-segment bare dead branch (9 tris)
                    Vector3 elbow = root + dirXZ * (len * 0.58f) + new Vector3(0f, -len * rng.Range(0.14f, 0.32f), 0f);
                    float kinkYaw = angle + rng.Range(-0.48f, 0.48f);
                    Vector3 tipDir = new(MathF.Cos(kinkYaw), 0f, MathF.Sin(kinkYaw));
                    Vector3 tip = elbow + tipDir * (len * 0.48f) + new Vector3(0f, len * rng.Range(-0.08f, 0.22f), 0f);

                    AddTwoSegmentTwig(
                        mesh,
                        root, elbow, tip,
                        baseThick, baseThick * 0.48f,
                        palette.DeadWoodBase, palette.DeadWoodTip, i == forkedSnag ? (hand > 0 ? 1 : 2) : -1);

                    // On occasional mature snags, one shorter lateral survived the break.
                    // Its collar is inside the parent; keep its tip inside the old branch reach.
                    // Do not consume the layout RNG: neighbouring crowns must not shift.
                    if (i == forkedSnag)
                    {
                        Vector3 side = new(-dirXZ.Z * hand, 0f, dirXZ.X * hand);
                        Vector3 collar = Vector3.Lerp(root, elbow, .66f);
                        Vector3 crook = collar + (dirXZ * .16f + side * .22f + Vector3.Up * .07f) * len;
                        Vector3 spur = crook + (dirXZ * .06f + side * .11f + Vector3.Up * .31f) * len;
                        AddTwoSegmentTwig(mesh, collar, crook, spur, baseThick * .26f, baseThick * .16f,
                            Color.Lerp(palette.DeadWoodBase, palette.DeadWoodTip, .38f), palette.DeadWoodTip);
                    }
                }
                else
                {
                    // Compact single-segment dead snag (3 tris)
                    Vector3 tip = root + dirXZ * len + new Vector3(0f, -len * rng.Range(0.12f, 0.28f), 0f);
                    AddWoodStrut(mesh, root, tip, baseThick, palette.DeadWoodBase, palette.DeadWoodTip);
                }
            }
        }

        private static void BuildNeedleCrown(
            MeshBuilder wood, MeshBuilder mesh, in TrunkCurve trunk, in PinePalette palette, float scale, float yaw, ref FastRng rng,
            bool nearBasinWalk, bool secondaryLeader, float contactSide)
        {
            const int tiers = 9;
            float reach = scale * rng.Range(2.65f, 3.18f);
            float azimuth = yaw;
            // The exposed west lip of the opening overlook has bronzed, weathered tips.
            // Paint the older outer fans, not a whole tree: sheltered wood and this year's
            // leader stay green. The stain is baked in tree space, never facing the camera.
            float lip = MathF.Max(0f, 1f - MathF.Abs(trunk.BasePos.X + 8f) / 7f)
                * MathF.Max(0f, 1f - MathF.Abs(trunk.BasePos.Z - 74f) / 14f);
            // One-sided, shaded branch loss on the pine beside the east sanctuary
            // bend. The lower whorls open toward the trail; the back and leader stay full.
            bool eastBendPine = MathF.Abs(trunk.BasePos.X - 10.5f) < .75f
                && MathF.Abs(trunk.BasePos.Z + 52.3f) < .75f;
            for (int tier = 0; tier < tiers; tier++)
            {
                float h = tier / (float)(tiers - 1);
                azimuth += 2.399963f + rng.Range(-0.22f, 0.22f);
                float taper = MathF.Pow(1f - h * 0.90f, 0.91f);
                int count = tier < 5 ? 8 : 6;
                for (int i = 0; i < count; i++)
                {
                    float angle = azimuth + MathF.Tau * i / count + rng.Range(-0.21f, 0.21f);
                    Vector3 forward = new(MathF.Cos(angle), 0f, MathF.Sin(angle));
                    Vector3 side = new(-forward.Z, 0f, forward.X);
                    float trunkT = Math.Clamp(0.22f + h * 0.72f + rng.Range(-0.042f, 0.042f), 0.18f, 0.98f);
                    Vector3 origin = trunk.SamplePosition(trunkT);
                    float length = reach * taper * rng.Range(0.76f, 1.20f);
                    float pocket = LobedCrowns ? CrownPocket(angle, yaw, h) : 0f;
                    length *= 1f - 0.24f * pocket;
                    float rise = length * MathHelper.Lerp(-0.27f, 0.51f, h) + rng.Range(-0.12f, 0.12f) * scale;
                    Vector3 end = origin + forward * length + Vector3.Up * rise;
                    float spread = length * rng.Range(0.36f, 0.51f);
                    float tone = rng.Range(0.82f, 1.14f);
                    Color inner = AdjustBrightness(Color.Lerp(new Color(39, 52, 31), palette.PineDeep, h * 0.52f), tone);
                    Color outer = AdjustBrightness(Color.Lerp(new Color(89, 106, 56), palette.PineTip, h * 0.45f), tone);
                    if (lip > 0f)
                    {
                        float exposed = Math.Clamp(.55f + .75f * (forward.X * .60f + forward.Z * .80f), 0f, 1f);
                        float oldWhorl = MathF.Max(0f, 1f - MathF.Abs(h - .40f) / .45f);
                        float stain = Math.Clamp(1.8f * lip * exposed * oldWhorl, 0f, .9f);
                        if (stain > 0f)
                            outer = Color.Lerp(outer, AdjustBrightness(new Color(175, 100, 49), tone), stain);
                    }
                    Vector3 tilted = SafeNormalize(side + Vector3.Up * rng.Range(-0.56f, 0.56f), side);
                    float forkAt = rng.Range(0.28f, 0.50f);
                    // Skip the whole attached fan, after its random samples. Shortening
                    // it would move its side fork into the very window being opened.
                    if (eastBendPine && tier < 3
                        && forward.X * .55f + forward.Z * .835f > .67f + .08f * tier)
                        continue;
                    float sideSign = i % 2 == 0 ? 1f : -1f;
                    Vector3 fork = Vector3.Lerp(origin, end, forkAt);
                    Vector3 forkTip = end + side * (sideSign * spread * 0.88f) + Vector3.Up * (length * 0.19f);
                    if (LobedCrowns)
                    {
                        // A lateral branchlet grows from the parent spray instead of
                        // hanging past its tip. Leave one shared, readable terminal line.
                        float overlap = 0.12f + 0.12f * pocket;
                        forkTip -= forward * (length * overlap);
                        forkTip -= side * (sideSign * spread * overlap);
                    }
                    Vector3 forkWidth = SafeNormalize(side * 0.57f + Vector3.Up * sideSign, Vector3.Up);
                    if (contactSide != 0f)
                    {
                        // Crown shyness: shorten the entire attached fan, never cut
                        // the card or move its bark attachment. The baked atlas spine
                        // spans [-.064,1.078]; its twist/curl is purely vertical.
                        // Bound both sprays so neither daughter crosses the other crown.
                        const float midX = -2.7766f;
                        float room = (midX - origin.X) * contactSide - .08f;
                        float ReachX(Vector3 root, Vector3 tip, Vector3 width)
                        {
                            float x = (tip.X-root.X)*contactSide;
                            return (root.X-origin.X)*contactSide + MathF.Max(-.064f*x,1.078f*x) + MathF.Abs(width.X);
                        }
                        float extent = MathF.Max(ReachX(origin,end,tilted*spread),
                            ReachX(fork,forkTip,forkWidth*(spread*.62f)));
                        if (extent > room && room > 0f)
                        {
                            float k = room/extent;
                            end = origin + (end-origin)*k;
                            fork = origin + (fork-origin)*k;
                            forkTip = origin + (forkTip-origin)*k;
                            spread *= k;
                        }
                    }
                    // Sample the actual bowed stem if the fork survived the walk cut.
                    // A daughter may be aligned only when it clears the protected walk.
                    int parentStart = mesh.VertexCount;
                    Vector3? join = nearBasinWalk
                        ? AddWalkSpray(mesh, origin, end, tilted * spread, inner, outer, forkAt, null)
                        : PineNeedleMaterial.AddSpray(mesh, origin, end, tilted * spread, inner, outer, forkAt, null);
                    // The walk can remove an entire parent spray. Its fork starts
                    // partway along that absent stem; drawing it alone leaves detached
                    // needles hanging in the player corridor. Retain shortened parents.
                    if (nearBasinWalk && mesh.VertexCount == parentStart) continue;
                    if (nearBasinWalk)
                        AddWalkSpray(mesh, fork, forkTip, forkWidth * spread * 0.62f, inner, outer, -1f, join);
                    else
                    {
                        // Older lateral branchlets on occasional seed-bearing pines carry
                        // pendant cones. Sample the inked spine after bow/twist and the
                        // daughter join operation; never attach to a clipped/missing card.
                        bool fruit = secondaryLeader && contactSide == 0f && scale >= .8f &&
                            ((tier == 1 && i == 2) || (tier == 2 && i == 6));
                        Vector3? stalk = PineNeedleMaterial.AddSpray(mesh, fork, forkTip, forkWidth * spread * .62f,
                            inner, outer, fruit ? .72f : -1f, join);
                        if (stalk.HasValue && stalk.Value.Y - CanyonTerrain.SampleRenderedHeight(stalk.Value.X, stalk.Value.Z) > .50f)
                            AddPendantCone(wood, stalk.Value, forward, Math.Clamp(.19f * scale, .15f, .27f));
                    }
                }
            }

            Vector3 leader = trunk.SamplePosition(0.95f);
            Vector3 apex = trunk.SamplePosition(1f) + Vector3.Up * (scale * 0.68f);
            for (int i = 0; i < 3; i++)
            {
                float a = yaw + i * MathF.PI / 3f;
                Vector3 side = new(MathF.Cos(a), 0f, MathF.Sin(a));
                if (i != 2 || !secondaryLeader || nearBasinWalk)
                {
                    PineNeedleMaterial.AddSpray(mesh, leader, apex, side * (0.35f * scale), palette.PineMid, palette.PineTip);
                    continue;
                }

                // Occasional co-dominant shoot, below the existing highest bud.
                // Sample the inked leader, not its straight construction chord.
                const float split = .25f;
                Vector3? join = PineNeedleMaterial.AddSpray(mesh, leader, apex, side * (.35f * scale),
                    palette.PineMid, palette.PineTip, split, null);
                if (!join.HasValue) continue;
                Vector3 root = Vector3.Lerp(leader, apex, split);
                Vector3 tip = Vector3.Lerp(leader, apex, .78f) + side * (.62f * scale);
                Vector3 across = new(-side.Z, 0f, side.X);
                Vector3 over = SafeNormalize(Vector3.Cross(tip - root, across), Vector3.Up);
                // Fresh terminal growth is paler than the old whorl supporting it.
                // On the shorter co-leader keep the parent tint at the junction:
                // the straw-green flush grows outward, never turning the whole
                // tree brighter or introducing an angle-dependent highlight.
                Color springTip = Color.Lerp(palette.PineTip, new Color(177, 175, 91), .68f);
                // Crossed, narrow sprays keep the smaller shoot visible on a turn.
                for (int sign = -1; sign <= 1; sign += 2)
                    PineNeedleMaterial.AddSpray(mesh, root, tip, (across * .82f + over * (sign * .57f)) * (.20f * scale),
                        palette.PineMid, springTip, -1f, join);
            }
        }

        // A closed, flared woody cone with three staggered courses of scales.
        // Its stalk meets the actual textured branch. No new material, RNG or draw.
        private static void AddPendantCone(MeshBuilder wood, Vector3 top, Vector3 dir, float h)
        {
            const int sides = 6;
            var tangent = new Vector3(-dir.Z, 0f, dir.X);
            var down = Vector3.Normalize(Vector3.Down + .19f * dir);
            var radial = Vector3.Cross(down, tangent);
            Span<Vector3> previous = stackalloc Vector3[sides];
            Span<Vector3> next = stackalloc Vector3[sides];
            Color bark = new(93, 76, 53), cleft = new(80, 55, 37), lip = new(162, 121, 73);
            Vector3 bottom = top + down*h;
            for (int j=0; j<4; j++)
            {
                float t = j == 0 ? .13f : j == 1 ? .36f : j == 2 ? .62f : .84f;
                float radius = h * (j == 0 ? .065f : j == 1 ? .205f : j == 2 ? .205f : .119f);
                for (int k=0; k<sides; k++)
                {
                    float a = MathF.Tau * (k + .27f*j) / sides;
                    next[k] = top + down*(t*h) + radius*(radial*MathF.Cos(a) + tangent*MathF.Sin(a));
                }
                for (int k=0; k<sides; k++)
                {
                    int l = (k+1)%sides;
                    if (j == 0) Face(top,next[l],next[k],bark,cleft,cleft);
                    else
                    {
                        Vector3 direction = Vector3.Normalize((next[k]+next[l])*.5f-(top+down*(t*h)));
                        Vector3 boss = (previous[k]+previous[l]+next[k]+next[l])*.25f + direction*(.072f*h) + down*(.034f*h);
                        Face(previous[k],previous[l],boss,cleft,cleft,lip);
                        Face(previous[l],next[l],boss,cleft,cleft,lip);
                        Face(next[l],next[k],boss,cleft,cleft,lip);
                        Face(next[k],previous[k],boss,cleft,cleft,lip);
                    }
                    if (j == 3) Face(next[k],next[l],bottom,cleft,cleft,bark);
                }
                next.CopyTo(previous);
            }
            void Face(Vector3 a, Vector3 b, Vector3 c, Color ca, Color cb, Color cc)
            {
                Vector3 n = Vector3.Cross(b-a,c-a);
                // Fixed clockwise topology keeps the undercut scale lips outward too.
                wood.AddTriangle(a,b,c,Vector3.Normalize(-n),ca,cb,cc,Vector2.Zero,Vector2.Zero,Vector2.Zero);
            }
        }

        private static Vector3? AddWalkSpray(MeshBuilder mesh, Vector3 root, Vector3 tip, Vector3 width, Color inner,
            Color outer, float sampleAlong, Vector3? join)
        {
            if (!BasinWalk.CutsSpray(root, tip, width))
                return PineNeedleMaterial.AddSpray(mesh, root, tip, width, inner, outer, sampleAlong, join, guardWalk: true);

            // Shorten and taper only the offending sprays. All other RNG, trunk,
            // collision and canopy shapes are unchanged, including the upper leader.
            float safe = 0f, unsafeReach = 1f;
            for (int i = 0; i < 6; ++i)
            {
                float mid = (safe + unsafeReach) * 0.5f;
                if (BasinWalk.CutsSpray(root, Vector3.Lerp(root, tip, mid), width * mid))
                    unsafeReach = mid;
                else
                    safe = mid;
            }
            if (safe < 0.20f) return null;
            // The fork parameter is expressed on the original chord. On a shortened
            // spray it is farther along the surviving spine. Don't clamp a missing
            // fork onto the tip; retain the original placement in that case.
            float survivingFork = sampleAlong >= 0f && sampleAlong <= safe ? sampleAlong / safe : -1f;
            return PineNeedleMaterial.AddSpray(mesh, root, Vector3.Lerp(root, tip, safe), width * safe,
                inner, outer, survivingFork, join, guardWalk: true);
        }

        internal static bool ClearOfBasinWalk(Vector3 min, Vector3 max) => BasinWalk.ClearBox(min, max);

        private static class BasinWalk
        {
            internal const float MinZ = 19.5f;
            internal const float MaxZ = CanyonPropsBuilder.BasinBypassStartZ + 2f;
            private const float SliceLength = 0.75f;
            private static readonly (Vector3 Min, Vector3 Max)[] Slices = BuildSlices();

            internal static bool ClearBox(Vector3 min, Vector3 max)
            {
                foreach (var (low, high) in Slices)
                    if (min.X <= high.X && max.X >= low.X && min.Y <= high.Y && max.Y >= low.Y &&
                        min.Z <= high.Z && max.Z >= low.Z)
                        return false;
                return true;
            }

            private static (Vector3, Vector3)[] BuildSlices()
            {
                var slices = new (Vector3, Vector3)[(int)MathF.Ceiling((MaxZ - MinZ) / SliceLength)];
                for (int i = 0; i < slices.Length; ++i)
                {
                    float near = MinZ + i * SliceLength, far = MathF.Min(MaxZ, near + SliceLength);
                    Vector3 min = new(float.PositiveInfinity, float.PositiveInfinity, near);
                    Vector3 max = new(float.NegativeInfinity, float.NegativeInfinity, far);
                    for (int sample = 0; sample < 3; ++sample)
                    {
                        float z = MathHelper.Lerp(near, far, sample * 0.5f);
                        float center = CanyonPropsBuilder.BasinBypassCenterX(z);
                        float left = center - 1.28f, right = center + 1.28f;
                        // Also cover the real-client walking line on the east side
                        // of the bypass, including the lakeward bend beyond the stones.
                        float eastWalk = CanyonRelief.Smooth(19.5f, 22f, z) *
                            (1f - CanyonRelief.Smooth(38f, 43f, z));
                        right = MathHelper.Lerp(right, MathF.Max(right, 2.55f), eastWalk);
                        min.X = MathF.Min(min.X, left - 0.10f);
                        max.X = MathF.Max(max.X, right + 0.10f);
                        for (int across = 0; across < 3; ++across)
                        {
                            float y = CanyonTerrain.SampleRenderedHeight(MathHelper.Lerp(left, right, across * 0.5f), z);
                            min.Y = MathF.Min(min.Y, y + 0.25f);
                            max.Y = MathF.Max(max.Y, y + 3.20f);
                        }
                    }
                    slices[i] = (min, max);
                }
                return slices;
            }

            // A section's AABB may touch the walking envelope while its two actual triangles
            // miss. Test the emitted faces for both whole sprays and shortened trial lengths;
            // retain a small safety margin and the existing conservative shortening factor.
            private static bool TriangleMayHit(Vector3 a, Vector3 b, Vector3 c, Vector3 low, Vector3 high)
            {
                Vector3 center = (low + high) * 0.5f;
                Vector3 half = (high - low) * 0.5f + new Vector3(.0005f);
                a -= center; b -= center; c -= center;
                Vector3 ab = b - a, bc = c - b, ca = a - c;
                return !Separates(Vector3.Cross(ab, bc)) &&
                    !SeparatesAlongEdge(ab) && !SeparatesAlongEdge(bc) && !SeparatesAlongEdge(ca);

                bool SeparatesAlongEdge(Vector3 e) =>
                    Separates(new Vector3(0f, e.Z, -e.Y)) ||
                    Separates(new Vector3(-e.Z, 0f, e.X)) ||
                    Separates(new Vector3(e.Y, -e.X, 0f));

                bool Separates(Vector3 n)
                {
                    float radius = half.X * MathF.Abs(n.X) + half.Y * MathF.Abs(n.Y) + half.Z * MathF.Abs(n.Z);
                    float p = Vector3.Dot(a, n), q = Vector3.Dot(b, n), r = Vector3.Dot(c, n);
                    return MathF.Min(p, MathF.Min(q, r)) > radius || MathF.Max(p, MathF.Max(q, r)) < -radius;
                }
            }

            internal static bool CutsSpray(Vector3 root, Vector3 tip, Vector3 width)
            {
                // Bound each of the four actual curved ribbon strips, including
                // its twisted edges. Take the existing Signal Gate trim into account.
                Vector3 axis = tip - root;
                float gate = CanyonApproach.NeedleReach(root, axis, width);
                if (gate < 0.085f)
                    return false;
                axis *= gate;
                width *= gate;
                float curl = axis.Length() * 0.14f;
                float roll = MathF.Sin(root.X * 1.23f + root.Z * 0.69f);
                Vector3 oldCenter = root - axis * 0.064f;
                Vector3 oldEdge = Edge(0f);
                for (int i = 1; i <= 4; ++i)
                {
                    float u = i * 0.25f;
                    Vector3 center = root + axis * (1.142f * u - 0.064f) - Vector3.Up * (MathF.Sin(u * MathF.PI) * curl);
                    Vector3 edge = Edge(u);
                    Vector3 min = Vector3.Min(Vector3.Min(oldCenter - oldEdge, oldCenter + oldEdge),
                        Vector3.Min(center - edge, center + edge));
                    Vector3 max = Vector3.Max(Vector3.Max(oldCenter - oldEdge, oldCenter + oldEdge),
                        Vector3.Max(center - edge, center + edge));
                    Vector3 a = oldCenter - oldEdge, b = center - edge, c = center + edge, d = oldCenter + oldEdge;
                    oldCenter = center;
                    oldEdge = edge;
                    if (max.Z < MinZ || min.Z > MaxZ)
                        continue;
                    int first = Math.Clamp((int)((min.Z - MinZ) / SliceLength), 0, Slices.Length - 1);
                    int last = Math.Clamp((int)((max.Z - MinZ) / SliceLength), first, Slices.Length - 1);
                    for (int slice = first; slice <= last; ++slice)
                    {
                        var (low, high) = Slices[slice];
                        if (max.X >= low.X && min.X <= high.X && max.Y >= low.Y && min.Y <= high.Y &&
                            (TriangleMayHit(a, b, c, low, high) || TriangleMayHit(a, c, d, low, high)))
                            return true;
                    }
                }
                return false;

                Vector3 Edge(float u) =>
                    width + Vector3.Up * (width.Length() * roll * (u - 0.45f) * 0.62f);
            }
        }

        private static void BuildLowDetailCrown(
            MeshBuilder mesh,
            in TrunkCurve trunk,
            in PinePalette palette,
            float scale,
            float yaw,
            ref FastRng rng)
        {
            // 4 staggered whorls of 6-tri sculpted needle plumes (84 tris) + 1 spire tip (6 tris)
            const int whorlCount = 4;
            float crownStartT = rng.Range(0.25f, 0.30f);
            float crownEndT = 0.85f;
            float baseReach = scale * rng.Range(2.15f, 2.55f);
            float whorlAzimuth = yaw + rng.Range(0f, MathF.Tau);

            for (int w = 0; w < whorlCount; w++)
            {
                float wt = w / (float)(whorlCount - 1);
                float tHeight = MathHelper.Lerp(crownStartT, crownEndT, wt);
                int branchCount = w <= 1 ? 4 : 3;

                whorlAzimuth += 2.399963f + rng.Range(-0.3f, 0.3f);
                float tierReach = baseReach * MathF.Pow(1f - wt * 0.72f, 0.88f);
                float tierPitch = MathHelper.Lerp(-0.28f, 0.26f, wt);

                Color cShadow = Color.Lerp(palette.PineShadow, palette.PineDeep, wt * 0.6f);
                Color cMid = Color.Lerp(palette.PineMid, palette.PineLight, wt * 0.7f);
                Color cTip = Color.Lerp(palette.PineLight, palette.PineTip, 0.35f + wt * 0.65f);

                for (int b = 0; b < branchCount; b++)
                {
                    float slotStep = MathF.Tau / branchCount;
                    float angle = whorlAzimuth + b * slotStep + rng.Range(-slotStep * 0.25f, slotStep * 0.25f);
                    Vector3 dirXZ = new(MathF.Cos(angle), 0f, MathF.Sin(angle));
                    Vector3 rightXZ = new(-dirXZ.Z, 0f, dirXZ.X);

                    float localT = Math.Clamp(tHeight + rng.Range(-0.03f, 0.03f), 0.22f, 0.90f);
                    Vector3 root = trunk.SamplePosition(localT);
                    float reach = tierReach * rng.Range(0.84f, 1.18f);
                    if (LobedCrowns)
                        reach *= 1f - 0.24f * CrownPocket(angle, yaw, wt);
                    Vector3 tip = root + dirXZ * reach + new Vector3(0f, reach * (tierPitch + rng.Range(-0.10f, 0.10f)), 0f);

                    float shade = rng.Range(0.92f, 1.08f);
                    AddNeedlePlume(
                        mesh,
                        root,
                        tip,
                        rightXZ,
                        reach * rng.Range(0.50f, 0.64f),
                        scale * MathHelper.Lerp(0.46f, 0.30f, wt),
                        AdjustBrightness(cShadow, shade),
                        AdjustBrightness(cMid, shade),
                        AdjustBrightness(cTip, shade));
                }
            }

            Vector3 leaderRoot = trunk.SamplePosition(0.85f);
            Vector3 leaderTip = trunk.SamplePosition(1.0f) + new Vector3(0f, scale * rng.Range(0.85f, 1.2f), 0f);
            Vector3 leaderRight = new(MathF.Cos(whorlAzimuth), 0f, MathF.Sin(whorlAzimuth));

            AddNeedlePlume(
                mesh,
                leaderRoot,
                leaderTip,
                leaderRight,
                scale * 0.42f,
                scale * 0.42f,
                palette.PineDeep, palette.PineLight, palette.PineTip);
        }

        /// <summary>
        /// Builds a closed 8-triangle 3D pine bough pad with raised ridge, drooping side skirts,
        /// and shaded underside keel so it catches twilight light cleanly from all viewing angles.
        /// </summary>
        /// <summary>
        /// Builds a closed 6-triangle 3D needle plume / lateral sub-tuft (5-vertex triangular bipyramid).
        /// </summary>
        private static void AddNeedlePlume(
            MeshBuilder mesh,
            Vector3 root,
            Vector3 tip,
            Vector3 sideHint,
            float halfWidth,
            float thickness,
            Color shadowColor,
            Color midColor,
            Color tipColor)
        {
            Vector3 axis = tip - root;
            float len = axis.Length();
            if (len < 1e-4f)
                return;

            Vector3 fwd = axis / len;
            Vector3 right = Vector3.Cross(Vector3.Up, fwd);
            if (right.LengthSquared() < 1e-4f)
                right = sideHint;
            right = SafeNormalize(right, Vector3.UnitX);
            Vector3 localUp = SafeNormalize(Vector3.Cross(fwd, right), Vector3.Up);
            if (localUp.Y < 0f)
            {
                localUp = -localUp;
                right = -right;
            }

            Vector3 mid = Vector3.Lerp(root, tip, 0.40f);
            Vector3 pTop = mid + localUp * thickness;
            Vector3 pLeft = mid - right * halfWidth - localUp * (thickness * 0.42f);
            Vector3 pRight = mid + right * halfWidth - localUp * (thickness * 0.42f);

            Vector3 hullCenter = (root + tip + pTop + pLeft + pRight) * 0.2f;

            Vector2 uvBase = new(0.5f, 0f);
            Vector2 uvTop = new(0.5f, 0.45f);
            Vector2 uvLeft = new(0f, 0.48f);
            Vector2 uvRight = new(1f, 0.48f);
            Vector2 uvTip = new(0.5f, 1f);

            // Back 3 faces (from root to triangular cross-section)
            AddOutwardTriangle(mesh, root, pLeft, pTop, hullCenter, shadowColor, midColor, midColor, uvBase, uvLeft, uvTop, 0.2f);
            AddOutwardTriangle(mesh, root, pTop, pRight, hullCenter, shadowColor, midColor, midColor, uvBase, uvTop, uvRight, 0.2f);
            AddOutwardTriangle(mesh, root, pRight, pLeft, hullCenter, shadowColor, shadowColor, shadowColor, uvBase, uvRight, uvLeft, 0f);

            // Front 3 faces (from triangular cross-section to pointed tip)
            AddOutwardTriangle(mesh, pTop, pLeft, tip, hullCenter, midColor, midColor, tipColor, uvTop, uvLeft, uvTip, 0.2f);
            AddOutwardTriangle(mesh, pTop, tip, pRight, hullCenter, midColor, tipColor, midColor, uvTop, uvTip, uvRight, 0.2f);
            AddOutwardTriangle(mesh, pLeft, pRight, tip, hullCenter, shadowColor, shadowColor, midColor, uvLeft, uvRight, uvTip, 0f);
        }

        /// <summary>
        /// Builds a 3-sided tapered wooden branch strut (3 triangles).
        /// </summary>
        private static void AddWoodStrut(
            MeshBuilder mesh,
            Vector3 start,
            Vector3 end,
            float baseRadius,
            Color baseColor,
            Color tipColor)
        {
            Vector3 axis = end - start;
            if (axis.LengthSquared() < 1e-6f)
                return;

            Vector3 fwd = Vector3.Normalize(axis);
            ComputeOrthoBasis(fwd, out Vector3 u, out Vector3 v);

            Vector3 b0 = start + u * baseRadius;
            Vector3 b1 = start + (-0.5f * u + 0.8660254f * v) * baseRadius;
            Vector3 b2 = start + (-0.5f * u - 0.8660254f * v) * baseRadius;

            Vector3 hullCenter = Vector3.Lerp(start, end, 0.33f);

            AddOutwardTriangle(mesh, b0, b1, end, hullCenter, baseColor, baseColor, tipColor, new Vector2(0f, 0f), new Vector2(0.33f, 0f), new Vector2(0.16f, 1f), 0f);
            AddOutwardTriangle(mesh, b1, b2, end, hullCenter, baseColor, baseColor, tipColor, new Vector2(0.33f, 0f), new Vector2(0.66f, 0f), new Vector2(0.50f, 1f), 0f);
            AddOutwardTriangle(mesh, b2, b0, end, hullCenter, baseColor, baseColor, tipColor, new Vector2(0.66f, 0f), new Vector2(1.0f, 0f), new Vector2(0.83f, 1f), 0f);
        }

        /// <summary>
        /// Builds a kinked 2-segment bare wooden dead branch (3 quads + 3 tip triangles = 9 triangles).
        /// </summary>
        private static void AddTwoSegmentTwig(
            MeshBuilder mesh,
            Vector3 start,
            Vector3 elbow,
            Vector3 tip,
            float startRadius,
            float elbowRadius,
            Color baseColor,
            Color tipColor, int brokenRib = -1)
        {
            Vector3 seg0 = elbow - start;
            Vector3 seg1 = tip - elbow;
            if (seg0.LengthSquared() < 1e-6f || seg1.LengthSquared() < 1e-6f)
                return;

            Vector3 fwd0 = Vector3.Normalize(seg0);
            Vector3 fwd1 = Vector3.Normalize(seg1);
            ComputeOrthoBasis(fwd0, out Vector3 u0, out Vector3 v0);
            Vector3 midDir = SafeNormalize(fwd0 + fwd1, fwd0);
            ComputeOrthoBasis(midDir, out Vector3 u1, out Vector3 v1);

            Color midColor = Color.Lerp(baseColor, tipColor, 0.55f);

            Span<Vector3> r0 = stackalloc Vector3[3];
            Span<Vector3> r1 = stackalloc Vector3[3];

            r0[0] = start + u0 * startRadius;
            r0[1] = start + (-0.5f * u0 + 0.8660254f * v0) * startRadius;
            r0[2] = start + (-0.5f * u0 - 0.8660254f * v0) * startRadius;

            r1[0] = elbow + u1 * elbowRadius;
            r1[1] = elbow + (-0.5f * u1 + 0.8660254f * v1) * elbowRadius;
            r1[2] = elbow + (-0.5f * u1 - 0.8660254f * v1) * elbowRadius;

            Vector3 c0 = (start + elbow) * 0.5f;
            Vector3 c1 = Vector3.Lerp(elbow, tip, 0.33f);

            for (int i = 0; i < 3; i++)
            {
                int next = (i + 1) % 3;
                float ua = i / 3f;
                float ub = (i + 1) / 3f;

                AddOutwardQuad(
                    mesh,
                    r0[i], r0[next], r1[next], r1[i],
                    c0,
                    baseColor, baseColor, midColor, midColor,
                    new Vector2(ua, 0f), new Vector2(ub, 0f),
                    new Vector2(ub, 0.55f), new Vector2(ua, 0.55f));

                if (brokenRib < 0)
                {
                    AddOutwardTriangle(
                        mesh, r1[i], r1[next], tip, c1,
                        midColor, midColor, tipColor,
                        new Vector2(ua, 0.55f), new Vector2(ub, 0.55f),
                        new Vector2((ua + ub) * 0.5f, 1f), 0f);
                    continue;
                }
                // A forked snag lost its main tip, but kept its side shoot. Clip
                // the existing taper on a slant; the longest rib is a bark lip.
                // Every cut corner stays on its original edge, inside the old hull.
                float a = BreakAt(i, brokenRib), b = BreakAt(next, brokenRib);
                Vector3 p = Vector3.Lerp(r1[i], tip, a), q = Vector3.Lerp(r1[next], tip, b);
                AddOutwardQuad(mesh, r1[i], r1[next], q, p, c1,
                    midColor, midColor, Color.Lerp(midColor, tipColor, b), Color.Lerp(midColor, tipColor, a),
                    new Vector2(ua,.55f), new Vector2(ub,.55f),
                    new Vector2(ub,.55f + .45f*b), new Vector2(ua,.55f + .45f*a));
            }
            if (brokenRib >= 0)
            {
                Vector3 a = Vector3.Lerp(r1[0], tip, BreakAt(0, brokenRib));
                Vector3 b = Vector3.Lerp(r1[1], tip, BreakAt(1, brokenRib));
                Vector3 c = Vector3.Lerp(r1[2], tip, BreakAt(2, brokenRib));
                Color grain = Color.Lerp(tipColor, new Color(165,135,91), .63f);
                AddOutwardTriangle(mesh, a,b,c,elbow, grain,grain,grain,
                    Vector2.Zero,Vector2.UnitX,Vector2.UnitY,0f);
            }
            static float BreakAt(int i, int lip) =>
                i == lip ? .68f : (i+1)%3 == lip ? .42f : .50f;
        }

        private static void FillHorizontalRing(Span<Vector3> dst, Vector3 center, float radius, int sides, float yawOffset)
        {
            for (int i = 0; i < sides; i++)
            {
                float a = yawOffset + (i / (float)sides) * MathF.Tau;
                dst[i] = new Vector3(
                    center.X + MathF.Cos(a) * radius,
                    center.Y,
                    center.Z + MathF.Sin(a) * radius);
            }
        }

        private static void AddOutwardTriangle(
            MeshBuilder mesh,
            Vector3 p0, Vector3 p1, Vector3 p2,
            Vector3 hullCenter,
            Color c0, Color c1, Color c2,
            Vector2 uv0, Vector2 uv1, Vector2 uv2,
            float upBias)
        {
            Vector3 geoN = Vector3.Cross(p1 - p0, p2 - p0);
            if (geoN.LengthSquared() < 1e-10f)
                return;

            Vector3 faceCenter = (p0 + p1 + p2) * (1f / 3f);
            if (Vector3.Dot(geoN, faceCenter - hullCenter) < 0f)
                geoN = -geoN;

            geoN = Vector3.Normalize(geoN);
            Vector3 finalN = geoN;

            if (upBias > 0f)
            {
                Vector3 biased = SafeNormalize(geoN + Vector3.Up * upBias, geoN);
                if (Vector3.Dot(biased, geoN) > 0.25f)
                    finalN = biased;
            }

            mesh.AddTriangle(p0, p1, p2, finalN, c0, c1, c2, uv0, uv1, uv2);
        }

        private static void AddOutwardQuad(
            MeshBuilder mesh,
            Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
            Vector3 hullCenter,
            Color c0, Color c1, Color c2, Color c3,
            Vector2 uv0, Vector2 uv1, Vector2 uv2, Vector2 uv3)
        {
            Vector3 geoN = Vector3.Cross(p1 - p0, p2 - p0);
            if (geoN.LengthSquared() < 1e-10f)
                geoN = Vector3.Cross(p2 - p0, p3 - p0);
            if (geoN.LengthSquared() < 1e-10f)
                return;

            Vector3 quadCenter = (p0 + p1 + p2 + p3) * 0.25f;
            if (Vector3.Dot(geoN, quadCenter - hullCenter) < 0f)
                geoN = -geoN;

            mesh.AddQuad(p0, p1, p2, p3, Vector3.Normalize(geoN), c0, c1, c2, c3, uv0, uv1, uv2, uv3);
        }

        private static void ComputeOrthoBasis(Vector3 forward, out Vector3 u, out Vector3 v)
        {
            Vector3 refAxis = MathF.Abs(forward.Y) < 0.9f ? Vector3.Up : Vector3.UnitX;
            u = SafeNormalize(Vector3.Cross(refAxis, forward), Vector3.UnitX);
            v = SafeNormalize(Vector3.Cross(forward, u), Vector3.UnitZ);
        }

        private static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
        {
            float lenSq = v.LengthSquared();
            return lenSq > 1e-8f ? v / MathF.Sqrt(lenSq) : fallback;
        }

        private static Color MakeColor(float r, float g, float b)
        {
            return new Color(
                Math.Clamp((int)MathF.Round(r), 0, 255),
                Math.Clamp((int)MathF.Round(g), 0, 255),
                Math.Clamp((int)MathF.Round(b), 0, 255));
        }

        private static Color AdjustBrightness(Color c, float factor)
        {
            return new Color(
                Math.Clamp((int)MathF.Round(c.R * factor), 0, 255),
                Math.Clamp((int)MathF.Round(c.G * factor), 0, 255),
                Math.Clamp((int)MathF.Round(c.B * factor), 0, 255),
                c.A);
        }
    }
}
