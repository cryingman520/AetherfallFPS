using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.Rendering;

namespace AetherfallFPS.World
{
    internal static class PineNeedleMaterial
    {
        private static readonly bool FilterEdgeEnergy =
            Environment.GetEnvironmentVariable("AETHERFALL_PINE_EDGE_ENERGY") != "0";

        // The atlas is sampled with straight alpha. Uncovered texels should not
        // contribute nearly-white RGB to an interpolated needle edge.
        private const int FringeTone = 182;

        private const int AtlasWidth = 512;
        private const int AtlasHeight = 256;
        // Re-entering the canyon recreates GPU resources. Only retain the immutable
        // CPU atlas, never a Texture2D or GraphicsDevice from a previous session.
        private static readonly Lazy<Color[][]> Atlas = new(CreateAtlas);

        public static Texture2D Build(GraphicsDevice device)
        {
            var texture = new Texture2D(device, AtlasWidth, AtlasHeight, true, SurfaceFormat.Color);
            try
            {
                var levels = Atlas.Value;
                for (int i = 0; i < levels.Length; i++)
                    texture.SetData(i, null, levels[i], 0, levels[i].Length);
                return texture;
            }
            catch
            {
                texture.Dispose();
                throw;
            }
        }

        private static Color[][] CreateAtlas()
        {
            const int width = AtlasWidth, height = AtlasHeight;
            var pixels = new Color[width * height];
            var rng = new Random(71241);
            int backdrop = FilterEdgeEnergy ? FringeTone : 224;
            Array.Fill(pixels, new Color(backdrop, backdrop, backdrop, 0));
            Vector2 stem = new(31f, 128f);
            Vector2 tip = new(480f, 128f);
            Stroke(stem, tip, 2.7f, 195);

            for (int pair = 0; pair < 13; pair++)
            {
                float t = 0.07f + pair * 0.067f;
                for (int side = -1; side <= 1; side += 2)
                {
                    float stretch = MathF.Sin(MathF.PI * MathF.Pow(t, 0.80f));
                    Vector2 start = Vector2.Lerp(stem, tip, t + side * 0.008f);
                    Vector2 stop = start + new Vector2(38f + stretch * 37f,
                        side * (18f + stretch * 88f) * (0.88f + rng.NextSingle() * 0.22f));
                    Stroke(start, stop, 1.35f, 210);
                    int needles = 8 + (int)(stretch * 10f);
                    for (int i = 0; i < needles; i++)
                    {
                        float u = (i + 0.30f) / needles;
                        Vector2 point = Vector2.Lerp(start, stop, u);
                        float length = (11f + 21f * rng.NextSingle()) * (1f - 0.44f * u);
                        byte tone = (byte)rng.Next(194, 256);
                        Vector2 fan = new(length * 0.82f, side * length * 0.59f);
                        Stroke(point, point + fan, 1.05f, tone);
                        Stroke(point, point + new Vector2(-length * 0.40f, side * length * 0.79f), 0.83f, tone);
                    }
                }
            }

            var levels = new Color[1 + System.Numerics.BitOperations.Log2((uint)Math.Max(width, height))][];
            int w = width;
            int h = height;
            for (int level = 0; level < levels.Length; level++)
            {
                levels[level] = pixels;
                if (level == levels.Length - 1)
                    break;
                int nextW = Math.Max(1, w / 2);
                int nextH = Math.Max(1, h / 2);
                var next = new Color[nextW * nextH];
                // The power-of-two atlas halves exactly down to 2x1. A one-texel
                // dimension repeats that sample, as in the original clamped box filter.
                int right = w > 1 ? 1 : 0;
                int down = h > 1 ? w : 0;
                int emptyTone = FilterEdgeEnergy ? FringeTone : 228;
                var empty = new Color(emptyTone, emptyTone, emptyTone, 0);
                for (int y = 0; y < nextH; y++)
                {
                    int row = y * 2 * w;
                    for (int x = 0; x < nextW; x++)
                    {
                        int p = row + 2 * x;
                        Color v0 = pixels[p], v1 = pixels[p + right],
                              v2 = pixels[p + down], v3 = pixels[p + down + right];
                        int total = v0.A + v1.A + v2.A + v3.A;
                        if (total == 0)
                        {
                            next[y * nextW + x] = empty;
                            continue;
                        }
                        int peak = Math.Max(Math.Max(v0.A, v1.A), Math.Max(v2.A, v3.A));
                        int intensity = v0.A * v0.R + v1.A * v1.R + v2.A * v2.R + v3.A * v3.R;
                        int color = intensity / total;
                        int alpha = (total * 5 + peak * 2) / 22;
                        if (FilterEdgeEnergy)
                        {
                            // A lone peak retains half the old coverage lift so thin
                            // branches don't vanish. Supported peaks retain the lift.
                            int mean = (total + 2) / 4;
                            int support = Math.Min(256, 128 + (total - peak) * 128 / peak);
                            alpha = mean + ((alpha - mean) * support + 128) / 256;
                            color = CapFringeTone(color, alpha);
                        }
                        next[y * nextW + x] = new Color(color, color, color, alpha);
                    }
                }
                pixels = next;
                w = nextW;
                h = nextH;
            }
            // Narrow lines close to the cutout threshold can toggle opaque at
            // neighbouring pixel centres as a distant branch moves. Reserve the
            // original sharp atlas for near views; low-pass just the minified
            // alpha coverage, after the unaltered mip pyramid has been generated.
            // A symmetric normalized tent redistributes coverage instead of
            // globally lowering opacity or changing the colour of the bough.
            if (FilterEdgeEnergy)
            {
                // Each row needs the previous (unfiltered) row's alpha only.
                // Left is saved before the output overwrites its source texel.
                Span<byte> previous = stackalloc byte[AtlasWidth / 4];
                for (int level = 2; level <= 6; ++level)
                {
                    int mw = width >> level, mh = height >> level;
                    Color[] mip = levels[level];
                    for (int y = 0; y < mh; ++y)
                    {
                        int row = y * mw;
                        int left = mip[row].A;
                        for (int x = 0; x < mw; ++x)
                        {
                            int at = row + x, mid = mip[at].A;
                            int up = y == 0 ? mid : previous[x];
                            int down = y + 1 == mh ? mid : mip[at + mw].A;
                            int right = x + 1 == mw ? mid : mip[at + 1].A;
                            mip[at].A = (byte)((4 * mid + left + right + up + down + 4) / 8);
                            previous[x] = (byte)mid;
                            left = mid;
                        }
                    }
                }
            }
            return levels;

            void Stroke(Vector2 start, Vector2 end, float radius, byte tone)
            {
                Vector2 segment = end - start;
                // A tapered needle is a continuous swept disc, not a row of dots.
                // Maximise radius(s) - distance(centre(s), texel centre) on
                // the finite spine. This removes stamp-phase scallops in thin
                // needles without widening the brush or blurring the atlas.
                float length = segment.Length();
                Vector2 dir = length > 0f ? segment / length : Vector2.UnitX;
                float fall = length > 0f ? radius * .61f / length : 1f;
                float skew = fall < 1f ? fall / MathF.Sqrt(1f - fall * fall) : 0f;
                float reach = radius + .66f;
                int minX = Math.Max(0, (int)MathF.Ceiling(MathF.Min(start.X, end.X) - .5f - reach));
                int maxX = Math.Min(width - 1, (int)MathF.Floor(MathF.Max(start.X, end.X) - .5f + reach));
                int minY = Math.Max(0, (int)MathF.Ceiling(MathF.Min(start.Y, end.Y) - .5f - reach));
                int maxY = Math.Min(height - 1, (int)MathF.Floor(MathF.Max(start.Y, end.Y) - .5f + reach));
                for (int y = minY; y <= maxY; ++y)
                {
                    float dy = y + .5f - start.Y;
                    for (int x = minX; x <= maxX; ++x)
                    {
                        int index = y * width + x;
                        if (pixels[index].A == byte.MaxValue) continue;
                        float dx = x + .5f - start.X;
                        float across = MathF.Abs(dx * dir.Y - dy * dir.X);
                        if (across >= reach) continue;
                        float along = dx * dir.X + dy * dir.Y;
                        float t = fall < 1f ? Math.Clamp(along - across * skew, 0f, length) : 0f;
                        float a = along - t;
                        float cover = reach - fall * t - MathF.Sqrt(a * a + across * across);
                        byte alpha = (byte)(255f * Math.Clamp(cover, 0f, 1f));
                        if (alpha > pixels[index].A)
                        {
                            byte edgeTone = FilterEdgeEnergy ? (byte)CapFringeTone(tone, alpha) : tone;
                            pixels[index] = new Color(edgeTone, edgeTone, edgeTone, alpha);
                        }
                    }
                }
            }
        }

        private static int CapFringeTone(int tone, int alpha) =>
            Math.Min(tone, FringeTone + Math.Min(255 - FringeTone, ((255 - FringeTone) * alpha + 96) / 192));

        // Every four-strip spray samples the same five arc positions. Evaluate the
        // original float expressions once (including sin(pi), not an assumed zero).
        private const int SpraySections = 4;
        private static readonly (float U, float Along, float Bow)[] SprayStations = BuildSprayStations();

        private static (float, float, float)[] BuildSprayStations()
        {
            var stations = new (float, float, float)[SpraySections + 1];
            for (int i = 0; i <= SpraySections; i++)
            {
                float u = i / (float)SpraySections;
                stations[i] = (u, 1.142f * u - 0.064f, MathF.Sin(u * MathF.PI));
            }
            return stations;
        }

        public static void AddSpray(MeshBuilder mesh, Vector3 root, Vector3 tip, Vector3 width, Color inner, Color outer)
            => AddSpray(mesh, root, tip, width, inner, outer, -1f, null);

        // A fork grows from the textured parent's bowed stem, not its straight
        // source chord. Return a sampled join only for an untrimmed parent.
        internal static Vector3? AddSpray(MeshBuilder mesh, Vector3 root, Vector3 tip, Vector3 width,
            Color inner, Color outer, float sampleAlong, Vector3? join, bool guardWalk = false)
        {
            Vector3 axis = tip - root;
            float reach = CanyonApproach.NeedleReach(root, axis, width);
            if (reach < 0.085f)
                return null;
            axis *= reach;
            width *= reach;
            float curl = axis.Length() * 0.14f;
            float roll = MathF.Sin(root.X * 1.23f + root.Z * 0.69f);
            float twist = width.Length() * roll;
            (Vector3 Left, Vector3 Right) Edge(int station)
            {
                var (u, along, bow) = SprayStations[station];
                Vector3 center = root + axis * along - Vector3.Up * (bow * curl);
                Vector3 twisted = width + Vector3.Up * (twist * (u - 0.45f) * 0.62f);
                return (center - twisted, center + twisted);
            }

            // A spray is a single bent sheet, not four separate leaves. Use one
            // receiver normal (and hence one baked tint) at each shared edge.
            // Keep the true face normal separately for the two winding tests.
            Span<(Vector3 Left, Vector3 Right)> edges = stackalloc (Vector3, Vector3)[SpraySections + 1];
            Span<Vector3> faces = stackalloc Vector3[SpraySections];
            for (int i = 0; i <= SpraySections; ++i)
                edges[i] = Edge(i);
            if (join.HasValue && reach == 1f)
            {
                // Stem ink begins at atlas x=31. Translate the first strip
                // equally at both ends, taper through the next two, and leave
                // the outer quarter (including its tip) in exactly the same place.
                Vector3 delta = join.Value - StemPoint(edges, 31f / AtlasWidth);
                if (ClearsGround(edges, delta, guardWalk))
                    for (int i = 0; i < 3; ++i)
                    {
                        Vector3 lift = i < 2 ? delta : delta * .5f;
                        edges[i] = (edges[i].Left + lift, edges[i].Right + lift);
                    }
            }
            static Color Tint(Color tone, Vector3 normal)
            {
                float light = 0.67f + 0.31f * Math.Clamp(Vector3.Dot(normal, AetherfallRendererAssets.ToSunDirection), 0f, 1f);
                Color result = tone * light;
                result.A = 255;
                return result;
            }
            // Each strip twists as its width rolls. Its two rails therefore have
            // different longitudinal tangents. Use local receiver normals at both
            // sides, retaining the original face normals for triangle winding.
            Span<(Vector3 L0, Vector3 R0, Vector3 L1, Vector3 R1)> surface =
                stackalloc (Vector3, Vector3, Vector3, Vector3)[SpraySections];
            for (int i = 0; i < SpraySections; ++i)
            {
                var a = edges[i]; var b = edges[i + 1];
                Vector3 span0 = a.Right - a.Left, span1 = b.Right - b.Left;
                Vector3 left = b.Left - a.Left, right = b.Right - a.Right;
                Vector3 reference = Vector3.Cross(span0, left);
                float side = reference.Y < 0f ? -1f : 1f;
                Vector3 face = faces[i] = Vector3.Normalize(reference) * side;
                Vector3 R(Vector3 span, Vector3 rail)
                {
                    Vector3 n = Vector3.Cross(span, rail) * side;
                    return n.LengthSquared() > 1e-12f ? Vector3.Normalize(n) : face;
                }
                Vector3 r0 = R(span0, right), l1 = R(span1, left), r1 = R(span1, right);
                // A strip that turns edge-on or folds back has no continuous
                // upward receiver. Keep its existing faceted treatment.
                bool safe = r0.Y > 0 && l1.Y > 0 && r1.Y > 0 &&
                    Vector3.Dot(r0, face) > 0f && Vector3.Dot(l1, face) > 0f && Vector3.Dot(r1, face) > 0f;
                surface[i] = safe ? (face, r0, l1, r1) : (face, face, face, face);
            }
            for (int i = 0; i + 1 < SpraySections; ++i)
            {
                var a = surface[i]; var b = surface[i + 1];
                if (Vector3.Dot(faces[i], faces[i + 1]) <= 0f ||
                    Vector3.Dot(a.L1, b.L0) <= 0f || Vector3.Dot(a.R1, b.R0) <= 0f) continue;
                a.L1 = b.L0 = Vector3.Normalize(a.L1 + b.L0);
                a.R1 = b.R0 = Vector3.Normalize(a.R1 + b.R0);
                surface[i] = a; surface[i + 1] = b;
            }
            for (int i = 0; i < SpraySections; ++i)
            {
                float a = SprayStations[i].U, b = SprayStations[i + 1].U;
                Color baseTone = i == 0 ? inner : Color.Lerp(inner, outer, a);
                Color endTone = Color.Lerp(inner, outer, b);
                var n = surface[i];
                mesh.AddNeedleQuad(edges[i].Left, edges[i + 1].Left, edges[i + 1].Right, edges[i].Right,
                    faces[i], n.L0, n.L1, n.R1, n.R0, Tint(baseTone, n.L0), Tint(endTone, n.L1),
                    Tint(endTone, n.R1), Tint(baseTone, n.R0), a, b);
            }
            return sampleAlong >= 0f && reach == 1f
                ? StemPoint(edges, (sampleAlong + .064f) / 1.142f) : null;
        }

        // Only the first three sections move. Bound their full new triangles
        // above the rendered terrain cells, not just the point where stems meet.
        // A low fork on a hillside is better left detached than pushed under rock.
        private static bool ClearsGround(ReadOnlySpan<(Vector3 Left, Vector3 Right)> edges, Vector3 delta, bool guardWalk)
        {
            Vector3 low = new(float.PositiveInfinity), high = new(float.NegativeInfinity);
            for (int i = 0; i < 4; i++)
            {
                Vector3 shift = i < 2 ? delta : i == 2 ? delta * .5f : Vector3.Zero;
                low = Vector3.Min(low, Vector3.Min(edges[i].Left + shift, edges[i].Right + shift));
                high = Vector3.Max(high, Vector3.Max(edges[i].Left + shift, edges[i].Right + shift));
            }
            if (guardWalk && !ProceduralPineGenerator.ClearOfBasinWalk(low, high))
                return false;
            float clearance = low.Y - .015f;
            if (low.X <= CanyonTerrain.DaisLowerFoot && high.X >= -CanyonTerrain.DaisLowerFoot &&
                low.Z <= CanyonTerrain.DaisZ + CanyonTerrain.DaisLowerFoot && high.Z >= CanyonTerrain.DaisZ - CanyonTerrain.DaisLowerFoot &&
                clearance <= CanyonTerrain.DaisDatum + 1.4f)
                return false;
            float[] xs = CanyonTerrain.LightPatchAxis(true, low.X, high.X);
            float[] zs = CanyonTerrain.LightPatchAxis(false, low.Z, high.Z);
            // Even samples are the enclosing mesh vertices. Every triangle height
            // lies below its greatest corner; the nonplanar dais is guarded above.
            for (int iz = 0; iz < zs.Length; iz += 2)
                for (int ix = 0; ix < xs.Length; ix += 2)
                    if (CanyonTerrain.SampleRenderedHeight(xs[ix], zs[iz]) >= clearance)
                        return false;
            return true;
        }

        // Barycentric interpolation on the emitted two triangles at V=0.5
        // (the atlas spine), including roll; bilinear interpolation is not
        // the triangle surface when a section twists.
        private static Vector3 StemPoint(ReadOnlySpan<(Vector3 Left, Vector3 Right)> edges, float u)
        {
            float pos = Math.Clamp(u, 0f, 1f) * SpraySections;
            int i = Math.Min((int)pos, SpraySections - 1);
            float t = pos - i;
            var (a, d) = edges[i];
            var (b, c) = edges[i + 1];
            return t <= .5f ? a + (c - d) * t + (d - a) * .5f
                            : a + (b - a) * t + (c - b) * .5f;
        }
    }
}
