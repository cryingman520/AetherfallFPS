using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using AetherfallFPS.Rendering;

namespace AetherfallFPS.World
{
    internal static class CanyonGroundCover
    {
        private static readonly Color Root = new(49, 59, 32);
        private static readonly Color DryTip = new(151, 131, 75);
        private static readonly Color GreenTip = new(104, 133, 74);
        private static readonly Color SedgeTip = new(143, 152, 91);
        private static readonly Color NorthOat = new(149, 140, 92);
        private static readonly Color LampMoss = new(85, 117, 65);
        private static readonly Color LampOchre = new(157, 135, 75);
        private static readonly Color TrailStubble = new(94, 101, 66);
        private static readonly Color TrailFringe = new(136, 132, 76);
        private static readonly bool ShapeBasinGrass =
            Environment.GetEnvironmentVariable("AETHERFALL_BASIN_GRASS") != "0";
        private static readonly bool ShapeNorthGrass =
            Environment.GetEnvironmentVariable("AETHERFALL_NORTH_GRASS") != "0";
        private static readonly bool ShapeLampGrass =
            Environment.GetEnvironmentVariable("AETHERFALL_LAMP_GRASS") != "0";
        private static readonly bool ShapeBasinTrailGrass =
            Environment.GetEnvironmentVariable("AETHERFALL_BASIN_TRAIL_GRASS") != "0";
        private static readonly bool UseLayoutCache =
            Environment.GetEnvironmentVariable("AETHERFALL_GRASS_LAYOUT_CACHE") != "0";
        private const float TrailNearFade = CanyonPropsBuilder.BasinBypassStartZ + 3.4f;
        private const float TrailFarFade = CanyonPropsBuilder.BasinBypassEndZ - 3f;

        // Terrain and the grass profile are process-static. Cache the compact
        // unlit layout across F8 exits, not shaded mesh data or GPU resources.
        private static readonly Lazy<(Blade[] blades, int heads, int ferns, int folds, int oats, int blooms, int sideSpikes, int curls, int horsetailVertices, int brokenTips)> Layout = new(CreateLayout);
        // These bounds enclose unlit positions of the same immutable blade layout.
        // Keep a tiny array of boxes across F8 resource rebuilds, not rendered vertices.
        private static BoundingBox[] _bandBounds;

        private readonly record struct Blade(
            Vector3 Foot, Vector3 Lean, float Height, float Width, float Reach, Color Leaf, float Sculpt, bool SeedHead, bool Fern, bool Oat, bool Yarrow, bool Horsetail);

        public static void Build(MeshBuilder mesh, List<(int start, int end, BoundingBox box)> bands = null)
        {
            if (!UseLayoutCache)
            {
                Scatter(mesh, null);
                return;
            }

            var (layout, heads, ferns, folds, oats, blooms, sideSpikes, curls, horsetailVertices, brokenTips) = Layout.Value;
            // Ordinary blades use 11 vertices/15 indices. Reserve exactly once,
            // including fifteen extra triangles per sedge stem and spike and 177 per bracken, plus five for a keeled marsh blade and 74 per awned oat and flag leaf; uncached
            // scatter deliberately remains single-pass.
            mesh.ReserveAdditional(checked(layout.Length * 11 + heads * 33 + ferns * 507 + folds * 19 + oats * 222 + blooms * 600 + sideSpikes * 240 + curls * 564 + horsetailVertices + brokenTips), checked(layout.Length * 15 + heads * 45 + ferns * 531 + folds * 15 + oats * 222 + blooms * 600 + sideSpikes * 240 + curls * 600 + horsetailVertices + 3 * brokenTips));
            // Scatter walks from north to south. Bounds of consecutive small
            // batches preserve the original triangle/index order, including the
            // grass leaning across a nominal row boundary.
            const int bladesPerBand = 64;
            BoundingBox[] cached = System.Threading.Volatile.Read(ref _bandBounds);
            BoundingBox[] discovered = bands != null && cached == null
                ? new BoundingBox[(layout.Length + bladesPerBand - 1) / bladesPerBand] : null;
            for (int i = 0, band = 0; i < layout.Length; ++band)
            {
                int first = mesh.PrimitiveCount, vertex = mesh.VertexCount;
                int end = Math.Min(i + bladesPerBand, layout.Length);
                for (; i < end; ++i)
                    AddBlade(mesh, in layout[i]);
                if (bands != null)
                {
                    BoundingBox box = cached != null ? cached[band] : (discovered[band] = mesh.BoundsSince(vertex));
                    bands.Add((first, mesh.PrimitiveCount, box));
                }
            }
            if (discovered != null)
                System.Threading.Volatile.Write(ref _bandBounds, discovered);
        }

        private static (Blade[] blades, int heads, int ferns, int folds, int oats, int blooms, int sideSpikes, int curls, int horsetailVertices, int brokenTips) CreateLayout()
        {
            var layout = new List<Blade>(4500);
            Scatter(null, layout);
            int heads = 0, ferns = 0, folds = 0, oats = 0, blooms = 0, sideSpikes = 0, curls = 0, horsetailVertices = 0, brokenTips = 0;
            foreach (Blade blade in layout)
            {
                if (blade.SeedHead) ++heads;
                if (GateTreadBreak(in blade)) ++brokenTips;
                if (blade.Fern) ++ferns;
                if (NorthernCrozier(in blade)) ++curls;
                if (blade.Oat) ++oats;
                if (blade.Horsetail) horsetailVertices += MatureHorsetail(in blade) ? 732 : 564;
                if (blade.Yarrow) ++blooms;
                if (BranchedSedge(in blade)) ++sideSpikes;
                if (ShoreReed(in blade)) ++folds;
            }
            return (layout.ToArray(), heads, ferns, folds, oats, blooms, sideSpikes, curls, horsetailVertices, brokenTips);
        }

        private static void Scatter(MeshBuilder mesh, List<Blade> layout)
        {
            var rng = new Random(81721);
            const float spacing = 1.45f;
            for (float row = -69f; row <= 109f; row += spacing)
            {
                for (float col = -38f; col <= 38f; col += spacing)
                {
                    float z = row + Range(rng, -0.6f, 0.6f);
                    float axis = MathF.Sin(z * 0.028f) * 14f;
                    float x = axis + col + Range(rng, -0.6f, 0.6f);
                    float h = CanyonTerrain.SampleHeight(x, z);
                    if (h < CanyonTerrain.WaterLevel + 0.10f || h >= 23f)
                        continue;

                    float tilt = CanyonTerrain.SampleNormal(x, z).Y;
                    if (tilt < 0.81f)
                        continue;

                    bool wet = h < CanyonTerrain.WaterLevel + 0.9f;
                    float path = MathHelper.SmoothStep(0.06f, 1f, Math.Clamp((MathF.Abs(col) - 1.6f) / 5f, 0f, 1f));
                    float patches = 0.54f + MathF.Sin(x * 0.27f + z * 0.13f) * 0.25f
                        + MathF.Cos(x * 0.16f - z * 0.23f) * 0.20f;
                    float spread = path * patches * (wet ? 0.85f : 0.57f);
                    if (rng.NextSingle() >= spread)
                        continue;

                    float sculpt = ShapeBasinGrass
                        ? SmoothBand(z, 17f, 26f) * (1f - SmoothBand(z, 58f, 68f))
                            * (1f - SmoothBand(MathF.Abs(x - axis), 17f, 26f))
                        : 0f;
                    float shoulder = ShapeNorthGrass && !wet && z > -66f && z < -37f
                        ? NorthShoulder(x - axis, z)
                        : 0f;
                    float lampFringe = ShapeLampGrass && !wet && x < -2.7f && x > -10.6f && z > 70f && z < 84f
                        ? WestLampFringe(x, z)
                        : 0f;
                    AddClump(mesh, layout, rng, x, z, wet, sculpt, shoulder, lampFringe);
                }
            }
        }

        private static float NorthShoulder(float across, float z)
        {
            // Below the temple and beyond the crossing stones. Plants
            // centered within 3.2m of the meander are left alone.
            float offset = MathF.Abs(across);
            float band = SmoothBand(offset, 3.2f, 4.65f) * (1f - SmoothBand(offset, 6.15f, 8.2f));
            float length = SmoothBand(-z, 37f, 41f) * (1f - SmoothBand(-z, 62f, 66f));
            // Irregular, out-of-phase clumps instead of two symmetric walls of grass.
            float patches = 0.58f + 0.42f * MathF.Sin(z * 0.63f + MathF.CopySign(1.07f, across));
            return MathF.CopySign(band * length * patches, across);
        }

        private static float WestLampFringe(float x, float z)
        {
            // The west bank has enough rooted cover for contrasting patches. Leave
            // the bare east bank and Signal Gate walking lane as they were.
            float across = SmoothBand(-x, 2.7f, 4.1f) * (1f - SmoothBand(-x, 8.85f, 10.6f));
            float along = SmoothBand(z, 70f, 73.6f) * (1f - SmoothBand(z, 81.4f, 84f));
            // These are the west pedestal and its two cover stones. Grade back to
            // the original grass before masonry, rather than brighten intersecting tips.
            float clearStone = SmoothBand(DistanceSquared(x, z, -3.45f, 76.9f), 2.1f, 3.8f)
                * SmoothBand(DistanceSquared(x, z, -4.8f, 78.05f), 1.75f, 3.1f)
                * SmoothBand(DistanceSquared(x, z, -5.5f, 76.83f), 1.75f, 3.1f);
            return across * along * clearStone;
        }

        private static float DistanceSquared(float x, float z, float cx, float cz)
        {
            float dx = x - cx, dz = z - cz;
            return dx * dx + dz * dz;
        }

        private static void AddClump(MeshBuilder mesh, List<Blade> layout, Random rng, float x, float z, bool wet,
            float sculpt, float shoulder, float lampFringe)
        {
            float scale = wet ? Range(rng, 0.67f, 1.20f) : Range(rng, 0.27f, 0.79f);
            float angle = Range(rng, 0f, MathF.Tau);
            int blades = wet ? 6 : 4;
            Color tip = wet ? SedgeTip : Color.Lerp(DryTip, GreenTip, rng.NextSingle());
            float northInfluence = MathF.Abs(shoulder);
            if (northInfluence > 0f)
            {
                // A low, broader straw silhouette frames the ramp without masking actors.
                scale = MathHelper.Lerp(scale, Math.Clamp(scale * 1.23f, 0.38f, 0.71f), northInfluence);
                tip = Color.Lerp(tip, NorthOat, 0.64f * northInfluence);
            }
            if (lampFringe > 0f)
            {
                // Dry straw on the exposed foreground shoulder and green beneath
                // it; pigment only, not a second lamp or an emissive layer.
                float exposed = 1f - SmoothBand(DistanceSquared(x, z, -4.95f, 79.75f), 0.5f, 11f);
                float warmth = Math.Clamp(0.14f + 0.76f * exposed + 0.13f * MathF.Sin(z * 0.71f + x * 0.31f), 0f, 1f);
                tip = Color.Lerp(tip, Color.Lerp(LampMoss, LampOchre, warmth), 0.74f * lampFringe);
            }
            // Broad static drift gives bunches one silhouette instead of a radial spray.
            // Basin shaping still leaves its original root and height profile alone.
            Vector3 drift = Vector3.Zero;
            float leanWeight = 0f;
            if (sculpt > 0f)
            {
                drift = Vector3.Normalize(new Vector3(0.44f + 0.28f * MathF.Sin(x * 0.13f + z * 0.07f), 0f, -0.9f));
                leanWeight = 0.39f * sculpt;
            }
            else if (northInfluence > 0f)
            {
                drift = new Vector3(MathF.CopySign(0.60f, shoulder), 0f, -0.80f);
                leanWeight = 0.42f * northInfluence;
            }

            // The four stone shelters beside the signal gate were placed after
            // the seeded grass layout. A tuft centred inside a solid cover can
            // put its tips through the wall while its entire crown is buried.
            // Move the whole tuft, not its individual blades, onto the outside
            // shoulder. Keep its scatter offsets and random sequence intact.
            if (!wet && z > 74f && z < 80f && MathF.Abs(x) > 3.7f && MathF.Abs(x) < 6.3f)
            {
                float bank = MathF.CopySign(1f, x);
                float lampZ = bank < 0f ? 76.9f : 75.6f;
                for (int c = 0; c < 2; ++c)
                {
                    float cx = bank * (c == 0 ? 4.8f : 5.5f);
                    float cz = lampZ + (c == 0 ? 1.15f : -.07f);
                    if (DistanceSquared(x, z, cx, cz) >= .52f * .52f) continue;
                    x = cx + bank * 1.48f;
                    break;
                }
            }

            // The solid lower drum of the Sun-Spire has a 3.7 m outer radius.
            // Tufts seeded under its core cannot emerge through stone. Grow
            // these existing clumps along its soil apron instead; retain their
            // angular distribution and local scatter, not an evenly spaced ring.
            if (!wet && z > 45f && z < 51f)
            {
                float cx = CanyonPropsBuilder.WaypointCenterXZ.X - 7.8f;
                float cz = CanyonPropsBuilder.WaypointCenterXZ.Z;
                Vector2 radial = new(x - cx, z - cz);
                float d2 = radial.LengthSquared();
                if (d2 > .0001f && d2 < 2.8f * 2.8f)
                {
                    float radius = MathF.Sqrt(d2);
                    radial *= (4.55f + .25f * radius) / radius;
                    x = cx + radial.X;
                    z = cz + radial.Y;
                }
            }

            // Two east-bank trail lanterns have solid, 2.15 m square plinths.
            // On this seeded trail a tuft falls inside each foundation. Keep the
            // four blades together on its southern soil shoulder, not in the walking
            // corridor or against the fallen stone north of the broken lantern.
            float markerZ = MathF.Abs(z - 31.5f) < 1f ? 31.5f
                : MathF.Abs(z - 68.5f) < 1f ? 68.5f : 0f;
            if (!wet && markerZ != 0f)
            {
                float markerX = MathF.Sin(markerZ * .028f) * 14f + 5.5f;
                float dx = x - markerX;
                // Inside the plinth's inscribed circle, regardless of its yaw.
                if (dx * dx + (z - markerZ) * (z - markerZ) < 1f)
                    z = markerZ + 2.25f + .20f * (z - markerZ);
            }

            for (int i = 0; i < blades; i++)
            {
                angle += 2.40f + Range(rng, -0.28f, 0.28f);
                var direction = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle));
                Vector3 lean = leanWeight > 0f ? Vector3.Normalize(Vector3.Lerp(direction, drift, leanWeight)) : direction;
                float scatter = Range(rng, 0.025f, 0.29f) * scale;
                float footX = x + direction.X * scatter;
                float footZ = z + direction.Z * scatter;
                float height = scale * Range(rng, 0.63f, 1.22f);
                float width = Range(rng, 0.022f, 0.056f) * scale;
                width *= 1f + 0.16f * northInfluence;
                float reach = height * Range(rng, 0.22f, 0.60f);
                Color leaf = Color.Lerp(tip, GreenTip, Range(rng, 0f, 0.27f));
                float burial = 0.045f;
                if (ShapeBasinTrailGrass && footZ > TrailFarFade && footZ < TrailNearFade)
                    ShapeTrailBlade(footX, footZ, ref height, ref width, ref reach, ref leaf, ref burial);
                // The stream meander used for scatter runs east of the opening gate.
                // Boots instead pass *between* its two stone posts. Bend the few dry
                // leaves on that tread downhill; keep their rooted clumps and outer banks.
                if (!wet && footZ > 69f && footZ < 82f && MathF.Abs(footX) < 1.9f)
                {
                    float wear = SmoothBand(footZ, 69f, 71.1f) * (1f - SmoothBand(footZ, 79.3f, 82f))
                        * (1f - SmoothBand(MathF.Abs(footX), .82f, 1.9f));
                    float turn = MathF.Atan2(lean.X, -lean.Z) * (1f - .75f * wear);
                    lean = new Vector3(MathF.Sin(turn), 0f, -MathF.Cos(turn));
                    reach = MathHelper.Lerp(reach, .70f * height, wear);
                    height *= 1f - .68f * wear;
                }
                var foot = new Vector3(footX, CanyonTerrain.SampleRenderedHeight(footX, footZ) - burial, footZ);
                // A mature sedge carries a single tawny spike above its leaves.
                // Only an existing tall member of a lake-margin clump changes;
                // leave dry plants, scuffed trail stems and RNG order untouched.
                bool seedHead = wet && i == 0 && height >= 0.66f &&
                    MathF.Abs(footX) < 30f && MathF.Abs(footZ) < 25f &&
                    foot.Y >= CanyonTerrain.WaterLevel + 0.10f &&
                    foot.Y <= CanyonTerrain.WaterLevel + 0.86f;
                // Low bracken nests in the sheltered north shoulder. Grow it from a
                // real clump below the boulder shelf, off the path and outside wet sedges.
                bool fern = i == 0 && footZ > -58f && northInfluence > .24f && height > .34f &&
                    MathF.Abs(footX - MathF.Sin(footZ * .028f) * 14f) > 4.1f;
                // The eastern waterfall follows exposed bedrock from (36,-6)
                // to (10,-4). Its narrow central strip is scoured; leave its
                // damp fringes vegetated. Test *after* all random draws so the
                // rest of the canyon keeps exactly the same clumps.
                if (footX > 11.5f && footX < 35.5f &&
                    MathF.Abs(footZ - (-6f + (36f - footX) / 13f)) < .75f)
                    continue;
                var blade = new Blade(foot, lean, height, width, reach, leaf,
                    sculpt + 0.48f * northInfluence + 0.32f * lampFringe, seedHead, fern,
                    i == 0 && !wet && !fern && footZ > -65f && footZ < -61f &&
                    shoulder > .015f && height > .4f, // upper terrace above the sandstone lobe
                    i == 0 && lampFringe > .40f && height > .33f,
                    // One shoot per mature tuft along the moist lower inlet apron,
                    // never in the central bedrock chute, nor on the dry cliff above.
                    wet && i == 2 && height > .47f && footX > 12f && footX < 17f &&
                    MathF.Abs(footZ + 6f - (36f - footX) / 13f) < 4.3f &&
                    foot.Y > CanyonTerrain.WaterLevel + .08f);
                if (layout != null)
                    layout.Add(blade);
                else
                    AddBlade(mesh, in blade);
            }
        }

        private static void ShapeTrailBlade(float x, float z, ref float height, ref float width,
            ref float reach, ref Color leaf, ref float burial)
        {
            // Same west-bank curve as the low trail stones; the vegetation profile
            // is independently switchable and keeps the original root locations in XZ.
            float across = x - CanyonPropsBuilder.BasinBypassCenterX(z);
            float d = MathF.Abs(across);
            if (d >= 3.65f)
                return;

            float span = SmoothBand(z, TrailFarFade, CanyonPropsBuilder.BasinBypassEndZ - 0.55f)
                * (1f - SmoothBand(z, CanyonPropsBuilder.BasinBypassStartZ + 0.55f, TrailNearFade));
            float wear = span * (1f - SmoothBand(d, 1.10f, 2.08f));
            float fringe = span * SmoothBand(d, 1.40f, 2.24f) * (1f - SmoothBand(d, 2.42f, 3.65f));
            // Off-phase broad tufts on the two sides, not a rigid grass stripe.
            fringe *= 0.64f + 0.36f * MathF.Sin(z * 0.58f + MathF.CopySign(0.92f, across));

            height *= 1f - 0.92f * wear + 0.05f * fringe;
            reach *= 1f - 0.85f * wear;
            width *= 1f + 0.18f * fringe;
            if (wear > 0f)
            {
                // Scuffed shoots can be shorter than the usual 4.5 cm burial.
                // Keep these roots underground without swallowing the stubble.
                burial = MathF.Min(burial, 0.25f * height);
                leaf = Color.Lerp(leaf, TrailStubble, 0.66f * wear);
            }
            if (fringe > 0f)
                leaf = Color.Lerp(leaf, TrailFringe, 0.38f * fringe);
        }

        // Mature leaves in the sheltered west-bank reed bed have a distinct keel.
        // Preserve the scattered stand, the crowns carrying spikes and the path's dry stubble.
        private static bool ShoreReed(in Blade b) =>
            !b.SeedHead && !b.Fern && b.Foot.X > -23f && b.Foot.X < -14f &&
            b.Foot.Z > -16f && b.Foot.Z < 2f && b.Foot.Y <= CanyonTerrain.WaterLevel + .86f &&
            b.Height >= .66f && b.Width >= .028f;

        private static void AddShoreReed(MeshBuilder mesh, in Blade b)
        {
            // Build two joined planes about one longitudinal rib, not a second
            // translucent card on the original sheet. The old perimeter stays put.
            Vector3 lean = b.Lean, side = new(-lean.Z, 0f, lean.X);
            Span<Vector3> left = stackalloc Vector3[4], right = stackalloc Vector3[4], rib = stackalloc Vector3[4];
            Span<Color> edgeTint = stackalloc Color[4], ribTint = stackalloc Color[4];
            left[0] = b.Foot - side * (b.Width * .75f);
            right[0] = b.Foot + side * (b.Width * .75f);
            rib[0] = b.Foot; edgeTint[0] = ribTint[0] = Root;
            for (int i = 1; i <= 3; ++i)
            {
                float t = i / 3f;
                Vector3 mid = b.Foot + Vector3.Up * (b.Height * t * (1.17f - .36f * t)) + lean * (b.Reach * t * t);
                Color upper = Color.Lerp(Root, b.Leaf, t * (1f - .20f * b.Sculpt * t * t));
                if (i == 3)
                {
                    // On the windward lip of the reed bed, the exposed end of a
                    // tall strap bends over its crease. Keep the last section's
                    // length, the two lower rings and the sheltered blades intact.
                    float exposure = SmoothBand(b.Height, .91f, 1.16f)
                        * (1f - SmoothBand(b.Foot.Z, -12f, -9f))
                        * SmoothBand(b.Foot.X, -21f, -18f);
                    if (exposure > 0f)
                    {
                        Vector3 crease = (left[2] + right[2]) * .5f;
                        Vector3 tail = mid - crease;
                        float run = Vector3.Dot(tail, lean);
                        var (sn, cs) = MathF.SinCos(1.29f * exposure);
                        mid = crease + lean * (run * cs + tail.Y * sn)
                            + Vector3.Up * (tail.Y * cs - run * sn);
                    }
                    left[i] = right[i] = rib[i] = mid;
                    edgeTint[i] = ribTint[i] = upper;
                    break;
                }
                float width = b.Width * (1f - t * .87f + t * .09f * b.Sculpt);
                left[i] = mid - side * width;
                right[i] = mid + side * width;
                Vector3 face = Vector3.Normalize(lean * (b.Height * (1.17f - .72f*t)) - Vector3.Up * (2f*b.Reach*t));
                rib[i] = mid + face * (width * (i == 1 ? .72f : .55f));
                edgeTint[i] = upper;
                ribTint[i] = Color.Lerp(upper, new Color(157, 163, 99), i == 1 ? .26f : .18f);
            }
            // Each half is one curving sheet. Smooth its longitudinal receiver
            // through the two bends; do not interpolate across the central keel.
            Span<Vector3> nl = stackalloc Vector3[4], nr = stackalloc Vector3[4];
            WingNormals(left, rib, nl);
            WingNormals(rib, right, nr);
            for (int i = 0; i < 3; ++i)
            {
                int j = i + 1;
                var l0 = new VertexPositionNormalColorTexture(left[i], nl[i], edgeTint[i], Vector2.Zero);
                var l1 = new VertexPositionNormalColorTexture(left[j], nl[j], edgeTint[j], Vector2.Zero);
                var k0 = new VertexPositionNormalColorTexture(rib[i], nl[i], ribTint[i], Vector2.Zero);
                var k1 = new VertexPositionNormalColorTexture(rib[j], nl[j], ribTint[j], Vector2.Zero);
                var m0 = new VertexPositionNormalColorTexture(rib[i], nr[i], ribTint[i], Vector2.Zero);
                var m1 = new VertexPositionNormalColorTexture(rib[j], nr[j], ribTint[j], Vector2.Zero);
                var r0 = new VertexPositionNormalColorTexture(right[i], nr[i], edgeTint[i], Vector2.Zero);
                var r1 = new VertexPositionNormalColorTexture(right[j], nr[j], edgeTint[j], Vector2.Zero);
                mesh.AddTriangle(l0, k0, k1);
                if (j < 3) mesh.AddTriangle(l0, k1, l1);
                mesh.AddTriangle(m0, r0, r1);
                if (j < 3) mesh.AddTriangle(m0, r1, m1);
            }
            static void WingNormals(ReadOnlySpan<Vector3> a, ReadOnlySpan<Vector3> b, Span<Vector3> n)
            {
                Span<Vector3> section = stackalloc Vector3[3];
                for (int i = 0; i < 3; ++i)
                {
                    Vector3 v = Vector3.Cross(b[i+1] - a[i], a[i+1] - b[i]);
                    if (v.Y < 0f) v = -v;
                    section[i] = Vector3.Normalize(v);
                }
                n[0] = section[0]; n[3] = section[2];
                n[1] = Vector3.Normalize(section[0] + section[1]);
                n[2] = Vector3.Normalize(section[1] + section[2]);
            }
        }

        // Only the fully trodden centre of the gate path: these leaves were already
        // turned downhill and flattened in AddClump. Do not break the fringe.
        private static bool GateTreadBreak(in Blade b) =>
            b.Foot.Z >= 71.1f && b.Foot.Z <= 79.3f && MathF.Abs(b.Foot.X) <= .82f
            && !b.SeedHead && !b.Fern && !b.Oat && !b.Yarrow && !b.Horsetail;

        private static void AddBlade(MeshBuilder mesh, in Blade blade)
        {
            if (blade.Horsetail) AddInletHorsetail(mesh, in blade);
            if (ShoreReed(in blade)) { AddShoreReed(mesh, in blade); return; }
            if (blade.Fern) AddBracken(mesh, in blade);
            if (blade.Oat) AddNorthOat(mesh, in blade);
            if (blade.Yarrow) AddGateYarrow(mesh, in blade);
            Vector3 foot = blade.Foot;
            Vector3 lean = blade.Lean;
            var cross = new Vector3(-lean.Z, 0f, lean.X);
            float height = blade.Height, width = blade.Width, reach = blade.Reach, sculpt = blade.Sculpt;
            Vector3 lo = foot - cross * width * 0.75f;
            Vector3 hi = foot + cross * width * 0.75f;
            Color previous = Root;
            // On the raised banks below the overlook, mature grass cures from
            // the exposed tip while the lower leaf stays green. Keep short trail
            // stubble, wet sedges and the path itself on their original palette.
            float cure = 0f;
            if (ShapeBasinGrass && height > .40f && foot.Z > 19f && foot.Z < 44f &&
                foot.Y > CanyonTerrain.WaterLevel + 1.1f && !blade.SeedHead)
            {
                float bank = MathF.Abs(foot.X);
                cure = SmoothBand(bank, 5f, 8f) * (1f - SmoothBand(bank, 16f, 20f))
                    * SmoothBand(foot.Z, 19f, 25f) * (1f - SmoothBand(foot.Z, 38f, 44f))
                    * SmoothBand(foot.Y - CanyonTerrain.WaterLevel, 1.1f, 2.15f)
                    * SmoothBand(height, .40f, .66f);
            }
            // The root and tip are already matte facets. Across the middle strip
            // connect their receiver normals, rather than baking two hard light
            // seams into a single curved blade.
            float first = blade.SeedHead ? .65f : 1f / 3f;
            Vector3 rootNormal = Receiver(first), tipNormal = Receiver(1f);
            Vector3 rolledNormal = rootNormal;
            Vector3 Receiver(float t) => Vector3.Normalize(Vector3.Up + lean * (0.72f - 0.37f * t));
            for (int segment = 1; segment <= 3; segment++)
            {
                float t = blade.SeedHead ? (segment == 1 ? first : segment == 2 ? .83f : 1f) : segment / 3f;
                Vector3 spine = foot + Vector3.Up * (height * t * (1.17f - 0.36f * t)) + lean * (reach * t * t);
                Vector3 normal = segment == 1 ? rootNormal : segment == 3 ? tipNormal : Receiver(t);
                // De-emphasize the single-point highlight but keep the rooted
                // value gradient and the opaque outline of the nearby foliage.
                Color color = Color.Lerp(Root, blade.Leaf, t * (1f - 0.20f * sculpt * t * t));
                if (cure > 0f)
                {
                    Color pigment = segment == 1 ? new Color(71, 96, 64)
                        : segment == 2 ? new Color(146, 88, 51) : new Color(193, 158, 96);
                    color = Color.Lerp(color, pigment, cure * .88f);
                }
                if (blade.SeedHead && segment == 2)
                {
                    // A ripe spike is not a flat leaf. Give its existing shoulder
                    // a smaller second radius so it remains readable side-on.
                    Vector3 tip = foot + Vector3.Up * (height * (1.17f - 0.36f)) + lean * reach;
                    AddSedgeSpike(mesh, lo, hi, spine, tip, cross, lean, width, previous, blade.Leaf);
                    if (BranchedSedge(in blade))
                        AddLateralSedgeSpikes(mesh, foot, (lo + hi) * .5f, lean, cross, height, blade.Leaf);
                    return;
                }
                if (segment == 3)
                {
                    if (GateTreadBreak(in blade))
                    {
                        // An oblique break clips the existing terminal triangle. Both
                        // endpoints stay on its edges; keep the lower rings unchanged.
                        bool reverse = lean.X < 0f;
                        Vector3 left = Vector3.Lerp(lo, spine, reverse ? .58f : .30f);
                        Vector3 right = Vector3.Lerp(hi, spine, reverse ? .30f : .58f);
                        mesh.AddGroundCoverQuad(lo, hi, right, left, normal, previous,
                            Color.Lerp(color, new Color(171, 153, 97), .61f));
                        break;
                    }
                    mesh.AddTriangle(lo, hi, spine, cure > 0f ? rolledNormal : normal, previous, previous, color,
                        Vector2.Zero, Vector2.Zero, Vector2.Zero);
                    break;
                }
                // Seed stalks keep their original narrow waist below the head.
                float span = blade.SeedHead ? .19f
                    : 1f - t * 0.87f + t * 0.09f * sculpt;
                Vector3 lateral = cross;
                Vector3 previousNormal = rolledNormal;
                if (cure > 0f)
                {
                    // Dry bank leaves roll about their rising midrib. A perfectly
                    // flat ribbon disappears along its width; turn the upper
                    // sections without moving the root, spine or pointed tip.
                    float up = height * (1.17f - .72f * t);
                    Vector3 front = Vector3.Normalize(lean * up - Vector3.Up * (2f * reach * t));
                    float roll = MathF.CopySign(.90f * t * cure, lean.X);
                    lateral = Vector3.Normalize(cross + front * roll);
                    // Roll the matte receiver through the very same angle as
                    // this ring. Keep its component along the growing blade;
                    // only the component in the cross-section turns. Otherwise
                    // the illuminated side still belongs to a flat grass card.
                    Vector3 receiver = segment == 1 ? rootNormal : tipNormal;
                    Vector3 rolledFront = Vector3.Normalize(front - cross * roll);
                    rolledNormal = Vector3.Normalize(receiver +
                        (rolledFront - front) * Vector3.Dot(receiver, front));
                }
                Vector3 side = lateral * (width * span);
                if (blade.SeedHead)
                {
                    // A ripe spike is supported by a culm, not by a paper-thin leaf.
                    // Four connected faces keep the stem continuous in grazing views.
                    AddSedgeStem(mesh, foot, lo, hi, spine, side, lean, width, previous, color);
                }
                else if (cure > 0f)
                    mesh.AddGroundCoverQuad(lo, hi, spine + side, spine - side, normal,
                        previous, color, previousNormal, rolledNormal);
                else if (segment == 2)
                    mesh.AddGroundCoverQuad(lo, hi, spine + side, spine - side, normal,
                        previous, color, Vector3.Normalize(rootNormal), Vector3.Normalize(tipNormal));
                else
                    mesh.AddGroundCoverQuad(lo, hi, spine + side, spine - side, normal, previous, color);
                lo = spine - side;
                hi = spine + side;
                previous = color;
            }
        }

        // Mature shoots can carry a scaly terminal cone. Short, green shoots
        // retain their taper; do not introduce a new scatter or plant instance.
        private static bool MatureHorsetail(in Blade blade) => blade.Height >= .72f;

        // Damp mineral ground at the inlet supports jointed horsetail shoots. The
        // whorls meet the actual collar rings; no stacked cards or camera-facing tips.
        private static void AddInletHorsetail(MeshBuilder mesh, in Blade blade)
        {
            Vector3 root = blade.Foot, lean = blade.Lean, side = new(-lean.Z, 0f, lean.X);
            float h = Math.Clamp(.35f + .63f * blade.Height, .63f, .95f);
            Color lower = new(65, 82, 49), shaft = new(123, 145, 86), collar = new(66, 82, 55);
            Color green = new(78, 112, 70), sun = new(133, 151, 87);
            Vector3 Center(float t) => root + h * (Vector3.Up * t + lean * (.13f * t*t));
            Vector3 Radial(int i) => (i & 3) switch { 0 => lean, 1 => side, 2 => -lean, _ => -side };
            Vector3 last = root;
            float lastR = .020f * h;
            for (int j = 0; j < 3; ++j)
            {
                float t = .24f + .24f*j, r = h * (.019f - .003f*j);
                Vector3 ring = Center(t-.028f), lip = Center(t);
                for (int k = 0; k < 4; ++k)
                {
                    Vector3 a = Radial(k), b = Radial(k+1), n = a+b;
                    Vector3 p = last + a*lastR, q = last + b*lastR;
                    Vector3 u = ring + a*r, v = ring + b*r;
                    Vector3 x = lip + a*(1.31f*r), y = lip + b*(1.31f*r);
                    if (j == 0)
                    {
                        Face(p,q,v,n,lower,lower,shaft); Face(p,v,u,n,lower,shaft,shaft);
                    }
                    else
                    {
                        // On the two lower nodes the fused leaf sheath ends in
                        // pointed teeth, rather than a uniformly level band.
                        // Divide the internode itself: all four tooth edges meet
                        // the shaft, with no floating tips or coplanar sleeves.
                        Vector3 tooth = Vector3.Lerp((p+q)*.5f,(u+v)*.5f,.32f) + n*(.0032f*h);
                        Color toothTip = new(91,84,56);
                        Face(p,q,tooth,n,green,green,toothTip);
                        Face(q,v,tooth,n,green,shaft,green);
                        Face(v,u,tooth,n,shaft,shaft,green);
                        Face(u,p,tooth,n,shaft,green,green);
                    }
                    Face(u,v,y,n,collar,collar,green); Face(u,y,x,n,collar,green,green);
                }
                for (int k = 0; k < 5; ++k)
                {
                    float a = k*(MathF.Tau/5f) + j*.68f;
                    Vector3 d = lean*MathF.Cos(a) + side*MathF.Sin(a), w = new(-d.Z,0f,d.X);
                    float span = h*(.31f-.060f*j);
                    Vector3 joint = lip + d*(.60f*span) + Vector3.Up*(.11f*span);
                    Vector3 tip = lip + d*span + Vector3.Up*(.52f*span);
                    Vector3 left=joint-w*(.042f*span),right=joint+w*(.042f*span);
                    Vector3 rib=joint+Vector3.Up*(.045f*span);
                    Face(lip,left,rib,Vector3.Up,green,green,sun);
                    Face(lip,rib,right,Vector3.Up,green,sun,green);
                    Face(left,tip,rib,Vector3.Up,green,sun,sun);
                    Face(rib,tip,right,Vector3.Up,sun,sun,green);
                    // The whorl branches are four-ridged green shoots. Retain
                    // their upper keel and their tip; close the previous open
                    // underside so a downhill view sees a shaded lower facet,
                    // rather than the lit upper skin from its reverse side.
                    Vector3 belly=joint-Vector3.Up*(.045f*span);
                    Face(lip,belly,left,Vector3.Down,green,green,green);
                    Face(lip,right,belly,Vector3.Down,green,green,green);
                    Face(left,belly,tip,Vector3.Down,green,green,sun);
                    Face(belly,right,tip,Vector3.Down,green,green,sun);
                }
                last=lip; lastR=1.31f*r; lower=green;
            }
            Color tipColor = sun;
            if (MatureHorsetail(in blade))
            {
                // Close the top of the stem into the spore cone: its narrow neck
                // and shield-shaped scales share every seam, rather than overlay
                // coplanar patches. The original apex and all three whorls stay put.
                ReadOnlySpan<float> heights = stackalloc float[] { .775f, .81f, .87f, .93f, .967f };
                ReadOnlySpan<float> radii = stackalloc float[] { .010f, .032f, .043f, .040f, .026f };
                Color seam = new(106, 105, 64), shield = new(166, 142, 83);
                for (int j = 0; j < heights.Length; ++j)
                {
                    Vector3 upper = Center(heights[j]);
                    float rr = radii[j] * h;
                    Color ringTint = j == 0 ? green : seam;
                    for (int k = 0; k < 4; ++k)
                    {
                        Vector3 a = Radial(k), b = Radial(k + 1), outer = a + b;
                        Vector3 p = last + a*lastR, q = last + b*lastR;
                        Vector3 u = upper + a*rr, v = upper + b*rr;
                        if (j == 2 || j == 3)
                        {
                            Vector3 boss = (p + q + u + v) * .25f + outer*(.006f*h);
                            Face(p, q, boss, outer, lower, lower, shield);
                            Face(q, v, boss, outer, lower, ringTint, shield);
                            Face(v, u, boss, outer, ringTint, ringTint, shield);
                            Face(u, p, boss, outer, ringTint, lower, shield);
                        }
                        else
                        {
                            Face(p, q, v, outer, lower, lower, ringTint);
                            Face(p, v, u, outer, lower, ringTint, ringTint);
                        }
                    }
                    last = upper; lastR = rr; lower = ringTint;
                }
                tipColor = shield;
            }
            for (int k = 0; k < 4; ++k)
            {
                Vector3 a=Radial(k), b=Radial(k+1);
                Face(last+a*lastR,last+b*lastR,Center(1f),a+b,lower,lower,tipColor);
            }
            void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 outside, Color ca, Color cb, Color cc)
            {
                Vector3 normal=Vector3.Normalize(Vector3.Cross(b-a,c-a));
                if (Vector3.Dot(normal,outside)<0f) normal=-normal;
                mesh.AddTriangle(a,b,c,normal,ca,cb,cc,Vector2.Zero,Vector2.Zero,Vector2.Zero);
            }
        }

        // On the sunny, dry shoulder beside the west gate lamp only. The flower
        // grows from one existing mature tuft; its flat corymb is visible from
        // the path without adding a second patch, billboard, or emissive layer.
        private static void AddGateYarrow(MeshBuilder mesh, in Blade b)
        {
            Vector3 d = b.Lean, across = new(-d.Z, 0f, d.X), foot = b.Foot;
            float h = Math.Clamp(.34f + b.Height, .65f, .93f);
            Vector3 top = foot + (Vector3.Up + d * .13f) * h;
            Color stalk = new(91, 106, 55), calyx = new(123, 116, 61);
            Color ochre = new(179, 151, 78), pollen = new(206, 185, 109);
            Stem(foot, top, .016f * h, .008f * h);
            // Alternate two divided leaves below the flower branches. Their
            // narrow notches are cut into one opaque, ridged surface per leaf:
            // no coincident cards, alpha coverage or camera-facing rotation.
            DividedLeaf(.34f, d * .61f + across * .79f, .27f);
            DividedLeaf(.51f, d * .26f - across * .97f, .22f);
            void DividedLeaf(float nodeHeight, Vector3 outward, float reach)
            {
                Vector3 node = Vector3.Lerp(foot, top, nodeHeight);
                Vector3 dir = Vector3.Normalize(outward), side = new(-dir.Z, 0f, dir.X);
                float len = h * reach;
                Color edge = new(97, 126, 72), vein = new(128, 143, 77);
                ReadOnlySpan<float> along = stackalloc float[] { .20f, .32f, .50f, .63f, .78f };
                ReadOnlySpan<float> widths = stackalloc float[] { .155f, .040f, .175f, .038f, .113f };
                // Serrations belong to the silhouette, not the light field. Each
                // wing is one folded sheet: share its receiver along the leaf,
                // while retaining the separate left/right normals at the keel.
                Span<Vector3> left = stackalloc Vector3[7], right = stackalloc Vector3[7], ribs = stackalloc Vector3[7];
                left[0] = right[0] = ribs[0] = node;
                for (int i = 0; i < along.Length; ++i)
                {
                    float t = along[i], w = widths[i];
                    Vector3 mid = node + len * (dir * t + Vector3.Up * (t * (.61f - .48f*t)));
                    Vector3 skew = dir * (w * .54f * len);
                    left[i+1] = mid + skew - side * (w * len);
                    right[i+1] = mid + skew + side * (w * len);
                    ribs[i+1] = mid + Vector3.Up * (len * (.038f - .015f*t));
                }
                left[6] = right[6] = ribs[6] = node + len * (dir + Vector3.Up * .13f);
                Span<Vector3> nl = stackalloc Vector3[7], nr = stackalloc Vector3[7];
                for (int i = 1; i <= 5; ++i)
                {
                    Vector3 tangent = ribs[i+1] - ribs[i-1];
                    nl[i] = Receiver(tangent, ribs[i] - left[i]);
                    nr[i] = Receiver(tangent, right[i] - ribs[i]);
                }
                nl[0] = nl[1]; nr[0] = nr[1]; nl[6] = nl[5]; nr[6] = nr[5];
                static Vector3 Receiver(Vector3 tangent, Vector3 wing)
                {
                    Vector3 n = Vector3.Normalize(Vector3.Cross(tangent, wing));
                    return n.Y < 0f ? -n : n;
                }
                for (int i = 0; i < 6; ++i)
                {
                    int j = i+1;
                    Color oldEdge = i == 0 ? stalk : edge, oldVein = i == 0 ? stalk : vein;
                    var l = new VertexPositionNormalColorTexture(left[i],nl[i],oldEdge,Vector2.Zero);
                    var r = new VertexPositionNormalColorTexture(right[i],nr[i],oldEdge,Vector2.Zero);
                    var kl = new VertexPositionNormalColorTexture(ribs[i],nl[i],oldVein,Vector2.Zero);
                    var kr = new VertexPositionNormalColorTexture(ribs[i],nr[i],oldVein,Vector2.Zero);
                    var lj = new VertexPositionNormalColorTexture(left[j],nl[j],edge,Vector2.Zero);
                    var rj = new VertexPositionNormalColorTexture(right[j],nr[j],edge,Vector2.Zero);
                    var kjl = new VertexPositionNormalColorTexture(ribs[j],nl[j],j == 6 ? edge : vein,Vector2.Zero);
                    var kjr = new VertexPositionNormalColorTexture(ribs[j],nr[j],j == 6 ? edge : vein,Vector2.Zero);
                    if (i != 0)
                    {
                        mesh.AddTriangle(l,kl,kjl);
                        // The tip has one triangle per wing; keep the old order.
                        if (j == 6) { mesh.AddTriangle(kr,r,kjr); break; }
                        mesh.AddTriangle(kr,r,rj);
                    }
                    mesh.AddTriangle(l,kjl,lj);
                    mesh.AddTriangle(kr,rj,kjr);
                }
            }
            Head(top, .071f * h, open: true);
            for (int j = 0; j < 4; ++j)
            {
                float a = j * 2.39996f;
                Vector3 radial = d * MathF.Cos(a) + across * MathF.Sin(a);
                Vector3 node = Vector3.Lerp(foot, top, .69f + j * .035f);
                Vector3 end = top + (radial * (.097f + .017f * j) - Vector3.Up * (.042f - .008f * j)) * h;
                Stem(node, end, .009f * h, .005f * h);
                Head(end, (.064f - .004f * j) * h, open: j < 2);
            }
            void Stem(Vector3 from, Vector3 to, float r0, float r1)
            {
                Vector3 axis = Vector3.Normalize(to - from);
                Vector3 u = Vector3.Normalize(Vector3.Cross(axis, d)), v = Vector3.Cross(axis, u);
                for (int k = 0; k < 3; ++k)
                {
                    float a = MathF.Tau * k / 3f, n = MathF.Tau * ((k + 1) % 3) / 3f;
                    Vector3 e = u * MathF.Cos(a) + v * MathF.Sin(a);
                    Vector3 f = u * MathF.Cos(n) + v * MathF.Sin(n);
                    Vector3 p = from + e * r0, q = from + f * r0, r = to + f * r1, t = to + e * r1;
                    Face(p, q, r, e + f, stalk, stalk, calyx);
                    Face(p, r, t, e + f, stalk, calyx, calyx);
                }
            }
            void Head(Vector3 basePoint, float radius, bool open)
            {
                Vector3 ring = basePoint + Vector3.Up * (.55f * radius);
                Vector3 crown = ring + Vector3.Up * (.22f * radius);
                for (int k = 0; k < 5; ++k)
                {
                    float a = MathF.Tau * k / 5f, n = MathF.Tau * ((k + 1) % 5) / 5f;
                    Vector3 p = ring + (d * MathF.Cos(a) + across * MathF.Sin(a)) * radius;
                    Vector3 q = ring + (d * MathF.Cos(n) + across * MathF.Sin(n)) * radius;
                    if (!open)
                    {
                        // An unopened corymb bud is a narrow cup of folded
                        // bracts, not an ochre disc the width of an open ray flower.
                        // Keep its stalk attachment and the open heads untouched.
                        Vector3 rp = p - ring, rq = q - ring;
                        Vector3 bp = ring + rp * .68f, bq = ring + rq * .68f;
                        Vector3 shoulder = ring + Vector3.Up * (.43f * radius);
                        Vector3 sp = shoulder + rp * .52f, sq = shoulder + rq * .52f;
                        Vector3 apex = shoulder + Vector3.Up * (.25f * radius);
                        Color green = Color.Lerp(stalk, calyx, .55f);
                        Face(basePoint, bp, bq, Vector3.Down, stalk, green, green);
                        Face(bp, sp, sq, rp + rq, green, ochre, ochre);
                        Face(bp, sq, bq, rp + rq, green, ochre, green);
                        Face(apex, sq, sp, Vector3.Up, pollen, ochre, ochre);
                        continue;
                    }
                    // On the three mature heads five ochre ray tips surround an
                    // amber disc. A recessed junction separates the rays in profile;
                    // it stays inside the old pentagon, joined to both top and calyx.
                    // The two smaller buds keep their tight, unbroken outlines.
                    Vector3 notch = ring + ((p - ring) + (q - ring)) * .415f;
                    notch.Y += radius * .035f;
                    Face(basePoint, p, notch, Vector3.Down, calyx, ochre, calyx);
                    Face(basePoint, notch, q, Vector3.Down, calyx, calyx, ochre);
                    // The ray florets previously met at one point of pollen color:
                    // from above there was no disc and the pale tips looked
                    // identical to the center. Continue the rays around a small
                    // solid receptacle with a shared (non-overlapping) rim.
                    Vector3 inner = ring + (p - ring) * .39f + Vector3.Up * (.13f * radius);
                    Vector3 next = ring + (q - ring) * .39f + Vector3.Up * (.13f * radius);
                    Color paleRay = new(215, 194, 133), throat = new(176, 146, 82);
                    Color discEdge = new(154, 109, 53);
                    Face(inner, notch, p, Vector3.Up, throat, ochre, paleRay);
                    Face(inner, next, notch, Vector3.Up, throat, throat, ochre);
                    Face(next, q, notch, Vector3.Up, throat, paleRay, ochre);
                    Face(crown, next, inner, Vector3.Up, pollen, discEdge, discEdge);
                }
            }
            void Face(Vector3 p, Vector3 q, Vector3 r, Vector3 outside, Color a, Color c, Color e)
            {
                Vector3 normal = Vector3.Normalize(Vector3.Cross(q - p, r - p));
                if (Vector3.Dot(normal, outside) < 0f) normal = -normal;
                mesh.AddTriangle(p, q, r, normal, a, c, e, Vector2.Zero, Vector2.Zero, Vector2.Zero);
            }
        }

        // A few dry tufts on the outside of the sanctuary approach set seed.
        // A three-sided culm rises from the existing crown. Nodding husks meet
        // their pedicels rather than floating on thin camera-facing cards.
        private static void AddNorthOat(MeshBuilder mesh, in Blade b)
        {
            float h = Math.Clamp(.22f + b.Height, .72f, 1.02f);
            Vector3 d = b.Lean, side = new(-d.Z, 0f, d.X), foot = b.Foot;
            Vector3 node = foot + Vector3.Up * (.93f*h) + d * (.22f*h);
            Color stem = new(110,113,65), straw = new(171,145,83);
            Color husk = new(156,113,65), chaff = new(193,160,94);
            Stem(foot,node,.018f*h,.007f*h,Root,straw);
            for (int j=0;j<3;j++)
            {
                float k=j*.5f;
                Vector3 origin = Vector3.Lerp(foot,node,.80f+.20f*k);
                Vector3 crown = origin + (d*(.095f+.055f*k) + side*(j==1 ? -.088f : .070f) +
                    Vector3.Up*(.052f+.014f*k))*h;
                Stem(origin,crown,.008f*h,.005f*h,stem,straw);
                Vector3 belly = crown + (d*.030f - Vector3.Up*.057f)*h;
                Vector3 end = crown + (d*.065f - Vector3.Up*(.155f-.023f*k))*h;
                Vector3 a = belly + side*(.030f*h), c = belly-side*(.030f*h);
                Vector3 e = belly+d*(.022f*h), g=belly-d*(.022f*h);
                // One tawny dorsal ridge, with paler flanks turning into the chaff.
                // Pigment follows each physical corner around the grain: otherwise
                // the same edge switched from husk to chaff on its opposite face.
                Color flank = Color.Lerp(husk, chaff, .5f);
                Husk(a,e,flank,chaff); Husk(e,c,chaff,flank);
                Husk(c,g,flank,husk); Husk(g,a,husk,flank);
                void Husk(Vector3 p, Vector3 q, Color atP, Color atQ)
                {
                    Vector3 radial = (p+q)*.5f-belly;
                    // The husk nods downward. Its shoulder and taper meet at
                    // the widest ring, but each receives light on its own plane.
                    Vector3 top = Vector3.Normalize(Vector3.Cross(p - crown, q - crown));
                    Vector3 lower = Vector3.Normalize(Vector3.Cross(end - p, q - p));
                    if (Vector3.Dot(top, radial) < 0f) top = -top;
                    if (Vector3.Dot(lower, radial) < 0f) lower = -lower;
                    mesh.AddTriangle(crown,p,q,top,straw,atP,atQ,Vector2.Zero,Vector2.Zero,Vector2.Zero);
                    mesh.AddTriangle(p,end,q,lower,atP,chaff,atQ,Vector2.Zero,Vector2.Zero,Vector2.Zero);
                }
            }
            // The two outer spikelets carry a bent, drying awn. It grows out of
            // the back of the existing husk, not from a free-floating card. The
            // middle spikelet stays unawned, preserving an open three-part panicle.
            for (int j = 0; j <= 2; j += 2)
            {
                float k = j * .5f;
                Vector3 crown = Vector3.Lerp(foot,node,.80f+.20f*k) +
                    (d*(.095f+.055f*k) + side*.070f + Vector3.Up*(.052f+.014f*k))*h;
                Vector3 basePoint = crown + (d*.008f - Vector3.Up*.057f)*h;
                float sign = j == 0 ? -1f : 1f;
                Vector3 elbow = basePoint + (-d*.057f + side*(sign*.049f) + Vector3.Up*.058f)*h;
                Vector3 point = elbow + (-d*.042f + side*(sign*.092f) + Vector3.Up*.035f)*h;
                Vector3 u = Vector3.Normalize(Vector3.Cross(elbow-basePoint,Vector3.Up));
                Vector3 v = Vector3.Normalize(Vector3.Cross(elbow-basePoint,u));
                Vector3 s0 = u, s1 = -.5f*u+.8660254f*v, s2 = -.5f*u-.8660254f*v;
                Wing(s0,s1); Wing(s1,s2); Wing(s2,s0);
                void Wing(Vector3 l, Vector3 r)
                {
                    Vector3 p = basePoint+l*(.012f*h), q = basePoint+r*(.012f*h);
                    Vector3 a = elbow+l*(.008f*h), c = elbow+r*(.008f*h);
                    Vector3 lower = Vector3.Normalize(Vector3.Cross(q-p,c-p));
                    Vector3 upper = Vector3.Normalize(Vector3.Cross(c-a,point-a));
                    if (Vector3.Dot(lower,l+r)<0f) lower=-lower;
                    if (Vector3.Dot(upper,l+r)<0f) upper=-upper;
                    mesh.AddTriangle(p,q,c,lower,husk,husk,straw,Vector2.Zero,Vector2.Zero,Vector2.Zero);
                    mesh.AddTriangle(p,c,a,lower,husk,straw,straw,Vector2.Zero,Vector2.Zero,Vector2.Zero);
                    mesh.AddTriangle(a,c,point,upper,straw,straw,chaff,Vector2.Zero,Vector2.Zero,Vector2.Zero);
                }
            }
            // The last leaf of a cereal culm emerges from its upper sheath,
            // below the hanging panicle. Keep it below the grain and folded
            // around a midrib so a grazing view does not lose the whole leaf.
            {
                Vector3 along = Vector3.Normalize(-d * .63f + side * .78f);
                Vector3 across = new(-along.Z, 0f, along.X);
                Vector3 root = Vector3.Lerp(foot, node, .57f);
                Vector3 first = root + (along * .070f + Vector3.Up * .102f) * h;
                Vector3 knee = root + (along * .179f + Vector3.Up * .139f) * h;
                Vector3 tip = root + (along * .321f + Vector3.Up * .077f) * h;
                Vector3 l0 = first - across * (.026f*h), r0 = first + across * (.026f*h);
                Vector3 l1 = knee - across * (.019f*h), r1 = knee + across * (.019f*h);
                Vector3 k0 = first - Vector3.Up * (.017f*h), k1 = knee - Vector3.Up * (.011f*h);
                Color green = Color.Lerp(stem, b.Leaf, .63f);
                Color distal = Color.Lerp(green, straw, .46f);
                // Each wing is a single arching sheet. Match its receiver across
                // the two rings and the triangulation diagonal, without blunting
                // the fold between the two wings of this narrow, V-shaped leaf.
                var left = Receivers(l0, k0, l1, k1);
                var right = Receivers(k0, r0, k1, r1);
                var lr = V(root, left.start, stem); var rr = V(root, right.start, stem);
                var ll = V(l0, left.first, green);  var lk = V(k0, left.first, green);
                var rk = V(k0, right.first, green); var re = V(r0, right.first, green);
                var lm = V(l1, left.knee, distal);  var ln = V(k1, left.knee, distal);
                var rn = V(k1, right.knee, distal); var rm = V(r1, right.knee, distal);
                mesh.AddTriangle(lr,ll,lk); mesh.AddTriangle(rr,rk,re);
                mesh.AddTriangle(ll,lm,ln); mesh.AddTriangle(ll,ln,lk);
                mesh.AddTriangle(rk,rn,rm); mesh.AddTriangle(rk,rm,re);
                mesh.AddTriangle(lm,V(tip,left.end,straw),ln);
                mesh.AddTriangle(rn,V(tip,right.end,straw),rm);

                (Vector3 start, Vector3 first, Vector3 knee, Vector3 end) Receivers(
                    Vector3 a, Vector3 b, Vector3 c, Vector3 e)
                {
                    Vector3 start = UpNormal(a-root,b-root);
                    Vector3 mid = UpNormal(e-a,b-c); // sum of the two oriented area vectors
                    Vector3 end = UpNormal(tip-c,e-c);
                    return (start, Vector3.Normalize(start+mid), Vector3.Normalize(mid+end), end);
                }
                static Vector3 UpNormal(Vector3 u, Vector3 v)
                {
                    Vector3 n = Vector3.Normalize(Vector3.Cross(u,v));
                    return n.Y < 0f ? -n : n;
                }
                static VertexPositionNormalColorTexture V(Vector3 p, Vector3 n, Color c) =>
                    new(p,n,c,Vector2.Zero);
            }
            void Stem(Vector3 from, Vector3 to, float w0, float w1, Color ca, Color cb)
            {
                // Axis-adapted triangular tube; material has no texture seam.
                Vector3 axis=Vector3.Normalize(to-from);
                Vector3 u=Vector3.Normalize(Vector3.Cross(axis,d)), v=Vector3.Cross(axis,u);
                Vector3 s0=u,s1=-.5f*u+.8660254f*v,s2=-.5f*u-.8660254f*v;
                Side(s0,s1); Side(s1,s2); Side(s2,s0);
                void Side(Vector3 l, Vector3 r)
                {
                    Vector3 a=from+l*w0, b0=from+r*w0, c=to+r*w1, e=to+l*w1;
                    // A tapered triangular culm has planar sides: the rising stem
                    // and its crosswise pedicels cannot share a sky-facing normal.
                    Vector3 n=Vector3.Normalize(Vector3.Cross(b0-a,c-a));
                    if (Vector3.Dot(n,l+r)<0f) n=-n;
                    mesh.AddTriangle(a,b0,c,n,ca,ca,cb,Vector2.Zero,Vector2.Zero,Vector2.Zero);
                    mesh.AddTriangle(a,c,e,n,ca,cb,cb,Vector2.Zero,Vector2.Zero,Vector2.Zero);
                }
            }
        }

        // A young furled frond beside the open fans on the sheltered upper shoulder.
        // It shares the crown, but not the straight, feathery silhouette of the older fronds.
        private static bool NorthernCrozier(in Blade b) => b.Fern && b.Foot.Z < -55f;

        private static void AddCrozier(MeshBuilder mesh, in Blade b)
        {
            float h = Math.Clamp(.34f + .40f * b.Height, .48f, .67f);
            Vector3 d = b.Lean, side = new(-d.Z, 0f, d.X);
            Vector3 center = b.Foot + (Vector3.Up * .87f + d * .25f) * h;
            // A continuous rectangular tube turns through just over one revolution.
            // A diminishing radius keeps the central bud distinct from its outer turn.
            Span<Vector3> path = stackalloc Vector3[15];
            path[0] = b.Foot;
            path[1] = b.Foot + (Vector3.Up * .46f + d * .045f) * h;
            for (int k = 0; k <= 12; ++k)
            {
                float t = k / 12f, a = t * 7.25f, r = h * (.185f - .154f * t);
                path[2 + k] = center + (Vector3.Up * MathF.Sin(a) - d * MathF.Cos(a)) * r;
            }
            Color bud = new(154, 152, 79), young = new(118, 135, 66);
            // The four ribs stay sharply separated across the shoot, while each
            // face follows the continuous curl along its length. Treating every
            // diagonal and ring as a lighting crease made the bud look striped.
            Span<Vector3> rings = stackalloc Vector3[15 * 4];
            Span<Vector3> normals = stackalloc Vector3[14 * 4];
            Span<Color> tints = stackalloc Color[15];
            Vector3 cap = default, capNormal = default;
            for (int i = 0; i < path.Length; ++i)
            {
                Vector3 tangent = Vector3.Normalize(path[Math.Min(i+1,14)] - path[Math.Max(i-1,0)]);
                Vector3 across = Vector3.Cross(side, tangent);
                float t = Math.Clamp((i-2)/12f, 0f, 1f);
                float w = h * (i == 0 ? .032f : .039f - .019f * t);
                Vector3 x = side * (.84f*w), y = across * w;
                var ring = rings.Slice(i*4,4);
                ring[0]=path[i]+x; ring[1]=path[i]+y; ring[2]=path[i]-x; ring[3]=path[i]-y;
                tints[i] = i < 2 ? Color.Lerp(Root, young, i * .63f) : Color.Lerp(young, bud, t);
                if (i == 14) { cap = path[i]+tangent*w*.60f; capNormal = tangent; }
            }
            for (int i=0;i<14;++i)
                for (int k=0;k<4;++k)
                {
                    int j=i*4, n=(k+1)%4;
                    Vector3 p=rings[j+k], q=rings[j+n], r=rings[j+4+n], v=rings[j+4+k];
                    Vector3 normal=Vector3.Normalize(Vector3.Cross(r-p,v-q));
                    Vector3 outward=(r-path[i+1])+(v-path[i+1]);
                    normals[j+k]=Vector3.Dot(normal,outward)<0f ? -normal : normal;
                }
            for (int i=0;i<14;++i)
                for (int k=0;k<4;++k)
                {
                    int j=i*4, n=(k+1)%4;
                    Vector3 normal=normals[j+k];
                    // Keep the planted stem and its bend into the coiled head
                    // distinct. Smooth only the continuous spiral sections.
                    Vector3 from=i>2 ? Vector3.Normalize(normal+normals[j-4+k]) : normal;
                    Vector3 to=i>=2 && i<13 ? Vector3.Normalize(normal+normals[j+4+k]) : normal;
                    var p=new VertexPositionNormalColorTexture(rings[j+k],from,tints[i],Vector2.Zero);
                    var q=new VertexPositionNormalColorTexture(rings[j+n],from,tints[i],Vector2.Zero);
                    var r=new VertexPositionNormalColorTexture(rings[j+4+n],to,tints[i+1],Vector2.Zero);
                    var v=new VertexPositionNormalColorTexture(rings[j+4+k],to,tints[i+1],Vector2.Zero);
                    mesh.AddTriangle(p,q,r); mesh.AddTriangle(p,r,v);
                }
            for (int k=0;k<4;++k)
            {
                Vector3 p=rings[56+k], q=rings[56+(k+1)%4];
                Vector3 normal=Vector3.Normalize(Vector3.Cross(q-p,cap-p));
                if (Vector3.Dot(normal,capNormal)<0f) normal=-normal;
                mesh.AddTriangle(p,q,cap,normal,tints[14],tints[14],bud,
                    Vector2.Zero,Vector2.Zero,Vector2.Zero);
            }
        }

        // Three low, arching compound fronds. The paired tapered leaflets meet
        // the rib rather than intersecting as camera-facing cards. All colors
        // enter the same ground-cover lighting and shadow path as nearby grass.
        private static void AddBracken(MeshBuilder mesh, in Blade blade)
        {
            bool northern = NorthernCrozier(in blade);
            if (northern) AddCrozier(mesh, in blade);
            Vector3 root = blade.Foot;
            float length = Math.Clamp(.40f + .45f * blade.Height, .54f, .82f);
            float azimuth = MathF.Atan2(blade.Lean.Z, blade.Lean.X);
            Color stem = new(90, 92, 48);
            Color leaf = Color.Lerp(new Color(77, 107, 54), blade.Leaf, .20f);
            Color lit = Color.Lerp(leaf, new Color(143, 152, 81), .55f);
            Span<Vector3> rib = stackalloc Vector3[5];
            Span<Vector3> upperNormal = stackalloc Vector3[5];
            for (int j = 0; j < 3; ++j)
            {
                float a = azimuth + j * 2.24f, len = length * (1f - j * .12f);
                Vector3 dir = new(MathF.Cos(a), 0f, MathF.Sin(a));
                Vector3 side = new(-dir.Z, 0f, dir.X);
                Vector3 end = root + dir * len;
                float grade = CanyonTerrain.SampleRenderedHeight(end.X, end.Z) -
                    CanyonTerrain.SampleRenderedHeight(root.X, root.Z);
                Vector3 Rib(float t) => root + dir * (len * t) + Vector3.Up *
                    (t * grade + len * t * (1.72f - 1.28f * t));
                for (int k = 0; k < rib.Length; ++k) rib[k] = Rib(k * .25f);
                // The upper skin runs unbroken from the stipe into the terminal lance.
                // Light internal rings from the secant of their actual drawn neighbours;
                // keep the separate underside keel, folded pinnae and end tangents.
                for (int k = 0; k < rib.Length; ++k)
                    upperNormal[k] = UpFacing(side, rib[Math.Min(k+1,4)] - rib[Math.Max(k-1,0)]);
                for (int k = 0; k < 4; ++k)
                {
                    float lo = k * .25f, hi = lo + .25f;
                    Vector3 p = rib[k], q = rib[k + 1];
                    // Each rib section has a different slope and also follows the
                    // terrain grade. Light its ribbon on the chord it actually draws.
                    Vector3 n = UpFacing(side, q - p);
                    float w = len * (.014f - .009f * lo), w2 = len * (.014f - .009f * hi);
                    if (k == 3)
                    {
                        // Grow the terminal lance out of the last rib segment
                        // itself: no bare wire and no coplanar overlay.
                        Vector3 mid = Vector3.Lerp(p, q, .61f);
                        Vector3 wing = side * (.048f * len);
                        Vector3 middleNormal = Vector3.Normalize(Vector3.Lerp(upperNormal[k], upperNormal[k+1], .61f));
                        mesh.AddGroundCoverQuad(p - side*w, p + side*w, mid + wing, mid - wing,
                            n, stem, leaf, upperNormal[k], middleNormal);
                        Smooth(mid - wing, mid + wing, q, middleNormal, middleNormal, upperNormal[k+1],
                            leaf, leaf, lit);
                    }
                    else
                    {
                        Color basal = k == 0 ? Root : stem;
                        mesh.AddGroundCoverQuad(p - side*w, p + side*w, q + side*w2, q - side*w2,
                            n, basal, stem, upperNormal[k], upperNormal[k+1]);
                        if (northern)
                        {
                            // The exposed northern frond has a keeled stalk. Keep the
                            // existing upper surface and every pinna attachment in place.
                            // The keel grows from zero at the foot and returns to zero
                            // where the stalk flares into its terminal lance.
                            Vector3 lowerP = p - Vector3.Up * (k == 0 ? 0f : w);
                            Vector3 lowerQ = q - Vector3.Up * (k == 2 ? 0f : w2);
                            for (int hand = -1; hand <= 1; hand += 2)
                            {
                                Vector3 edgeP = p + side * (hand*w), edgeQ = q + side * (hand*w2);
                                Vector3 normal = Vector3.Normalize(Vector3.Cross(
                                    edgeQ - lowerP, lowerQ - edgeP));
                                if (normal.Y > 0f) normal = -normal;
                                mesh.AddGroundCoverQuad(lowerP,edgeP,edgeQ,lowerQ,normal,basal,stem);
                            }
                        }
                    }
                }
                // Feather the frond from its broad basal fans to the narrow crown.
                // Five distinct pairs read as a compound leaf when seen obliquely.
                for (int k = 0; k < 5; ++k)
                {
                    for (int hand = -1; hand <= 1; hand += 2)
                    {
                        float t = .225f + k * .157f + (hand < 0 ? .026f : 0f);
                        float width = len * (.269f - k * .042f);
                        // Anchor on the four straight segments actually drawn, not the
                        // smooth design curve floating above their chord.
                        Vector3 from = OnRib(rib, t);
                        // Both sides of the short leaf base meet the stem, so at a
                        // grazing angle the leaflet does not hang from a single pixel.
                        Vector3 rootA = OnRib(rib, t - .019f), rootB = OnRib(rib, t + .019f);
                        Vector3 axis = (side * hand + dir * .72f) * width;
                        Vector3 bend = from + axis*.42f + Vector3.Up*(width*.12f);
                        Vector3 tip = from + axis - Vector3.Up*(width*.10f);
                        Vector3 spread = dir * (width*.245f);
                        // A living leaflet cups along its midrib. Divide the original
                        // blade around a raised crease: no floating second card or
                        // camera-facing rotation. Keep its anchored base, wings and tip.
                        Vector3 ridge = bend + Vector3.Up * (width * .135f);
                        Vector3 minus = bend - spread, plus = bend + spread;
                        Vector3 mBase = UpFacing(minus - rootA, ridge - rootA);
                        Vector3 mTip = UpFacing(tip - minus, ridge - minus);
                        Vector3 pBase = UpFacing(ridge - rootB, plus - rootB);
                        Vector3 pTip = UpFacing(tip - ridge, plus - ridge);
                        // Each side is a continuous epidermis. Blend only the
                        // artificial crosswise diagonal; keep the folded central
                        // vein and the wedge where the leaflet joins its stalk.
                        Vector3 m = Vector3.Normalize(mBase + mTip);
                        Vector3 p = Vector3.Normalize(pBase + pTip);
                        Smooth(rootA, minus, ridge, mBase, m, m, leaf, leaf, lit);
                        Emit(rootA, ridge, rootB, leaf, lit, leaf);
                        Smooth(rootB, ridge, plus, pBase, p, p, leaf, lit, lit);
                        if (northern && k < 2)
                        {
                            // The broad basal pinnae of these mature ferns divide again.
                            // Cut a sinus into each exposed margin. Both lobes stay on
                            // the original folded surface; the stem and midrib stay whole.
                            SplitWing(minus, m, mTip, leaf, false);
                            SplitWing(plus, p, pTip, lit, true);
                            void SplitWing(Vector3 edge, Vector3 baseN, Vector3 tipN, Color edgeTint, bool reverse)
                            {
                                Vector3 shoulder = Vector3.Lerp(edge, tip, .37f);
                                Vector3 notch = Vector3.Lerp(Vector3.Lerp(edge, tip, .49f), ridge, .50f);
                                Vector3 Normal(float t) => Vector3.Normalize(Vector3.Lerp(baseN, tipN, t));
                                Color sc = Color.Lerp(edgeTint, lit, .37f);
                                Color nc = Color.Lerp(Color.Lerp(edgeTint, lit, .49f), lit, .50f);
                                Piece(edge, shoulder, baseN, Normal(.37f), edgeTint, sc);
                                Piece(shoulder, notch, Normal(.37f), Normal(.245f), sc, nc);
                                Piece(notch, tip, Normal(.245f), tipN, nc, lit);
                                void Piece(Vector3 a, Vector3 b, Vector3 na, Vector3 nb, Color ca, Color cb)
                                {
                                    if (reverse) Smooth(ridge,b,a,baseN,nb,na,lit,cb,ca);
                                    else Smooth(a,b,ridge,na,nb,baseN,ca,cb,lit);
                                }
                            }
                        }
                        else
                        {
                            Smooth(minus, tip, ridge, m, mTip, m, leaf, lit, lit);
                            Smooth(ridge, tip, plus, p, pTip, p, lit, lit, lit);
                        }
                    }
                }
            }

            // Winding mirrors between the left and right hands. The same upper
            // epidermis faces the light on both; the raised crease splits the facets.
            static Vector3 UpFacing(Vector3 u, Vector3 v)
            {
                Vector3 face = Vector3.Normalize(Vector3.Cross(u, v));
                return face.Y < 0f ? -face : face;
            }

            void Emit(Vector3 a, Vector3 b, Vector3 c, Color ca, Color cb, Color cc)
            {
                mesh.AddTriangle(a, b, c, UpFacing(b - a, c - a), ca, cb, cc,
                    Vector2.Zero, Vector2.Zero, Vector2.Zero);
            }

            void Smooth(Vector3 a, Vector3 b, Vector3 c, Vector3 na, Vector3 nb, Vector3 nc,
                Color ca, Color cb, Color cc) => mesh.AddTriangle(
                    new VertexPositionNormalColorTexture(a, na, ca, Vector2.Zero),
                    new VertexPositionNormalColorTexture(b, nb, cb, Vector2.Zero),
                    new VertexPositionNormalColorTexture(c, nc, cc, Vector2.Zero));

            static Vector3 OnRib(ReadOnlySpan<Vector3> points, float t)
            {
                int section = (int)(4f * t);
                return Vector3.Lerp(points[section], points[section + 1], 4f * t - section);
            }
        }

        private static void AddSedgeStem(MeshBuilder mesh, Vector3 foot, Vector3 lo, Vector3 hi,
            Vector3 waist, Vector3 side, Vector3 lean, float width, Color root, Color stem)
        {
            Vector3 cross = new(-lean.Z, 0f, lean.X);
            Vector3 footFront = foot + lean * (width * .48f), footBack = foot - lean * (width * .48f);
            // Match the first ring of the head exactly. The original foot, outer
            // edges of the stalk, waist, and the seed tip remain in place.
            Vector3 center = ((waist - side) + (waist + side)) * .5f;
            Vector3 front = center + lean * (width * .16f), back = center - lean * (width * .16f);
            void Strip(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 radial)
            {
                // The culm tapers and leans. Illuminate its four sides as stems,
                // not as upward-facing leaves. Preserve indexed winding and corners.
                Vector3 lower = Vector3.Normalize(Vector3.Cross(b - a, c - a));
                Vector3 upper = Vector3.Normalize(Vector3.Cross(c - a, d - a));
                Vector3 receiver = Vector3.Normalize(lower + upper);
                if (Vector3.Dot(receiver, radial) < 0f) receiver = -receiver;
                mesh.AddGroundCoverQuad(a, b, c, d, Vector3.Up + radial * .30f,
                    root, stem, receiver, receiver);
            }
            Strip(lo,footFront,front,waist-side, lean-cross);
            Strip(footFront,hi,waist+side,front, lean+cross);
            Strip(hi,footBack,back,waist+side, -lean+cross);
            Strip(footBack,lo,waist-side,back, -lean-cross);
        }

        // In the sheltered southwest stand, mature culms carry two shorter lateral
        // spikes below the terminal one. Start inside the actual straight lower
        // culm and join each pedicel, husk and pointed tip as a single closed shell.
        private static bool BranchedSedge(in Blade b) =>
            b.SeedHead && b.Foot.X > -23f && b.Foot.X < -14f && b.Foot.Z > -16f && b.Foot.Z < -8f;

        private static void AddLateralSedgeSpikes(MeshBuilder mesh, Vector3 foot, Vector3 waist,
            Vector3 lean, Vector3 cross, float height, Color leaf)
        {
            Color stalk = Color.Lerp(Root, leaf, .59f);
            Color husk = Color.Lerp(leaf, new Color(143, 94, 50), .80f);
            Color ripe = Color.Lerp(leaf, new Color(179, 141, 76), .78f);
            for (int j = 0; j < 2; ++j)
            {
                float h = height * (j == 0 ? 1f : .81f);
                Vector3 outwards = Vector3.Normalize(cross * (j == 0 ? 1f : -1f) + lean * (j == 0 ? .32f : .66f));
                Vector3 node = Vector3.Lerp(foot, waist, j == 0 ? .66f : .89f);
                Vector3 basePoint = node + (outwards * .111f + Vector3.Up * .079f) * h;
                Vector3 axis = Vector3.Normalize(Vector3.Up + outwards * .43f);
                // In this sheltered stand the long, ripening lateral spikes nod
                // under their seed load. Bend about the attached pedicel, not
                // the soil or the main culm; immature, upright heads stay put.
                float ripeness = SmoothBand(height, .97f, 1.28f);
                if (ripeness > 0f)
                {
                    var (sn, cs) = MathF.SinCos(1.34f * ripeness * (j == 0 ? 1f : .83f));
                    Vector3 gravitySide = Vector3.Normalize(outwards - Vector3.Up * .43f);
                    axis = axis * cs + gravitySide * sn;
                }
                Vector3 belly = basePoint + axis * (.058f * h);
                Vector3 neck = belly + axis * (.076f * h);
                Vector3 tip = neck + axis * (.051f * h);
                Vector3 u = Vector3.Normalize(Vector3.Cross(axis, outwards)), v = Vector3.Cross(axis, u);
                Side(u, v); Side(v, -u); Side(-u, -v); Side(-v, u);
                void Side(Vector3 l, Vector3 r)
                {
                    Vector3 b0 = basePoint + l * (.007f * h), b1 = basePoint + r * (.007f * h);
                    Vector3 m0 = belly + l * (.035f * h), m1 = belly + r * (.035f * h);
                    Vector3 n0 = neck + l * (.025f * h), n1 = neck + r * (.025f * h);
                    Vector3 outNormal = l + r;
                    Face(node, b1, b0, stalk, stalk, stalk);
                    Face(b0, b1, m1, stalk, stalk, husk); Face(b0, m1, m0, stalk, husk, husk);
                    // Each lateral fruit has a swollen lower sac and a narrowing beak;
                    // keep the two shared rings intact so the husk stays watertight.
                    Vector3 lower = (m0 + m1) * .5f, upper = (n0 + n1) * .5f;
                    Vector3 radial = Vector3.Normalize(outNormal);
                    Vector3 sac = Vector3.Lerp(lower, upper, .31f) + radial * (.014f * h);
                    Vector3 beak = Vector3.Lerp(lower, upper, .79f) + radial * (.006f * h);
                    Color awn = Color.Lerp(ripe, new Color(218, 185, 111), .48f + .28f * ripeness);
                    Color fold = Color.Lerp(husk, new Color(91, 74, 42), .38f);
                    Face(m0, m1, sac, husk, husk, ripe);
                    Face(m1, beak, sac, fold, awn, ripe); Face(m1, n1, beak, fold, ripe, awn);
                    Face(n1, n0, beak, ripe, ripe, awn);
                    Face(n0, sac, beak, ripe, ripe, awn); Face(n0, m0, sac, ripe, husk, ripe);
                    Face(n0, n1, tip, ripe, ripe, husk);
                    void Face(Vector3 a, Vector3 b, Vector3 c, Color ca, Color cb, Color cc)
                    {
                        Vector3 normal = Vector3.Normalize(Vector3.Cross(b - a, c - a));
                        if (Vector3.Dot(normal, outNormal) < 0f) normal = -normal;
                        mesh.AddTriangle(a, b, c, normal, ca, cb, cc, Vector2.Zero, Vector2.Zero, Vector2.Zero);
                    }
                }
            }
        }

        private static void AddSedgeSpike(MeshBuilder mesh, Vector3 baseL, Vector3 baseR, Vector3 center,
            Vector3 tip, Vector3 cross, Vector3 lean, float width, Color stem, Color leaf)
        {
            Vector3 l = center - cross * (width * 0.70f), r = center + cross * (width * 0.70f);
            Vector3 front = center + lean * (width * 0.54f), back = center - lean * (width * 0.54f);
            Color husk = Color.Lerp(leaf, new Color(159, 105, 54), 0.82f);
            Color bud = Color.Lerp(leaf, new Color(190, 153, 88), 0.82f);
            // The terminal spike is a closed, leaning husk, like its smaller
            // lateral neighbours. Light the tip and widening collar from their
            // actual outward facets, not as upward-facing blades.
            static Vector3 Outside(Vector3 a, Vector3 b, Vector3 c, Vector3 radial)
            {
                Vector3 n = Vector3.Normalize(Vector3.Cross(b - a, c - a));
                return Vector3.Dot(n, radial) < 0f ? -n : n;
            }
            void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 radial, Color ca, Color cb, Color cc) =>
                mesh.AddTriangle(a, b, c, Outside(a,b,c,radial), ca, cb, cc,
                    Vector2.Zero, Vector2.Zero, Vector2.Zero);
            Vector3 waist = (baseL + baseR) * .5f;
            Vector3 waistFront = waist + lean * (width * .16f), waistBack = waist - lean * (width * .16f);
            void Collar(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 radial)
            {
                // The four indexed corners are shared within each collar strip.
                Vector3 receiver = Vector3.Normalize(Outside(a,b,c,radial) + Outside(a,c,d,radial));
                mesh.AddGroundCoverQuad(a,b,c,d,receiver,stem,husk,receiver,receiver);
            }
            Collar(baseL,waistFront,front,l, lean-cross);
            Collar(waistFront,baseR,r,front, lean+cross);
            Collar(baseR,waistBack,back,r, -lean+cross);
            Collar(waistBack,baseL,l,back, -lean-cross);
            Face(l, front, tip, lean - cross, husk, husk, bud);
            Face(front, r, tip, lean + cross, husk, husk, bud);
            Face(r, back, tip, -lean + cross, husk, husk, bud);
            Face(back, l, tip, -lean - cross, husk, husk, bud);
        }

        private static float SmoothBand(float value, float min, float max) =>
            MathHelper.SmoothStep(0f, 1f, Math.Clamp((value - min) / (max - min), 0f, 1f));

        private static float Range(Random rng, float min, float max) => MathHelper.Lerp(min, max, rng.NextSingle());
    }
}
