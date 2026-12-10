using System;
using Microsoft.Xna.Framework;
using AetherfallFPS.Rendering;

namespace AetherfallFPS.World
{
    // The canyon and twilight key light are static. Bake their occlusion into
    // the scene vertices so the desktop and mobile clients share the same pass.
    internal sealed class CanyonSunShadow
    {
        private const int Resolution = 768;
        private const float Span = 400f;
        private const float Texel = Span / Resolution;
        private static readonly Vector3 Sun = AetherfallRendererAssets.ToSunDirection;
        private static readonly Vector3 Right = Vector3.Normalize(Vector3.Cross(Vector3.Up, Sun));
        private static readonly Vector3 Up = Vector3.Cross(Sun, Right);
        private readonly float[] _depth = new float[Resolution * Resolution];

        public CanyonSunShadow()
        {
            Array.Fill(_depth, float.NegativeInfinity);
        }

        public void AddTriangle(Vector3 a, Vector3 b, Vector3 c)
        {
            AddProjectedTriangle(Project(a), Project(b), Project(c));
        }

        // Terrain cells share their four corners; a large bake need only project
        // each vertex once. Keep one row, overwritten left-to-right only after
        // its old value is consumed. Preserve the mesh diagonal and caster order.
        internal void AddTerrainGrid(VertexPositionNormalColorTexture[] vertices, int width, int height)
        {
            var row = new Vector3[width];
            for (int x = 0; x < width; x++)
                row[x] = Project(vertices[x].Position);
            for (int y = 1; y < height; y++)
            {
                int offset = y * width;
                Vector3 upperLeft = row[0];
                Vector3 lowerLeft = row[0] = Project(vertices[offset].Position);
                for (int x = 1; x < width; x++)
                {
                    Vector3 upperRight = row[x];
                    Vector3 lowerRight = row[x] = Project(vertices[offset + x].Position);
                    AddProjectedTriangle(upperLeft, upperRight, lowerRight);
                    AddProjectedTriangle(upperLeft, lowerRight, lowerLeft);
                    upperLeft = upperRight;
                    lowerLeft = lowerRight;
                }
            }
        }

        private void AddProjectedTriangle(Vector3 a, Vector3 b, Vector3 c)
        {

            Vector3 ab = b - a;
            Vector3 ac = c - a;
            float area = ab.X * ac.Y - ab.Y * ac.X;
            if (MathF.Abs(area) < 0.001f)
                return;

            int left = Math.Max(0, (int)MathF.Ceiling(MathF.Min(a.X, MathF.Min(b.X, c.X))));
            int right = Math.Min(Resolution - 1, (int)MathF.Floor(MathF.Max(a.X, MathF.Max(b.X, c.X))));
            int top = Math.Max(0, (int)MathF.Ceiling(MathF.Min(a.Y, MathF.Min(b.Y, c.Y))));
            int bottom = Math.Min(Resolution - 1, (int)MathF.Floor(MathF.Max(a.Y, MathF.Max(b.Y, c.Y))));
            float invArea = 1f / area;

            for (int y = top; y <= bottom; y++)
            {
                for (int x = left; x <= right; x++)
                {
                    float u = ((x - a.X) * ac.Y - (y - a.Y) * ac.X) * invArea;
                    float v = (ab.X * (y - a.Y) - ab.Y * (x - a.X)) * invArea;
                    if (u < -0.0001f || v < -0.0001f || u + v > 1.0001f)
                        continue;

                    int index = y * Resolution + x;
                    _depth[index] = MathF.Max(_depth[index], a.Z + ab.Z * u + ac.Z * v);
                }
            }
        }

        // Bilinear depth comparisons, not interpolated caster depth. A ridge or pine
        // crossing a texel boundary softens the light without moving the occluder.
        internal float Visibility(Vector3 point)
        {
            Vector3 p = Project(point);
            int x = (int)MathF.Floor(p.X), y = (int)MathF.Floor(p.Y);
            if (x < 0 || y < 0 || x >= Resolution - 1 || y >= Resolution - 1) return 1f;
            int i = y * Resolution + x;
            float Lit(int n) => Math.Clamp(1f - (_depth[n] - p.Z - 0.08f) / 0.65f, 0f, 1f);
            return MathHelper.Lerp(MathHelper.Lerp(Lit(i), Lit(i + 1), p.X - x),
                MathHelper.Lerp(Lit(i + Resolution), Lit(i + Resolution + 1), p.X - x), p.Y - y);
        }

        public Color Shade(in VertexPositionNormalColorTexture vertex) =>
            TryReceiverShadow(vertex, out float amount) ? ApplyShadow(vertex.Color, amount) : vertex.Color;

        // The base and loam layers have one receiver position and normal. Reuse
        // the unquantized nine-tap result; apply it to each layer's own RGBA.
        internal void ShadeTerrainPair(ref VertexPositionNormalColorTexture surface,
            ref VertexPositionNormalColorTexture loam)
        {
            if (!TryReceiverShadow(surface, out float amount)) return;
            surface.Color = ApplyShadow(surface.Color, amount);
            loam.Color = ApplyShadow(loam.Color, amount);
        }

        private bool TryReceiverShadow(in VertexPositionNormalColorTexture vertex, out float amount)
        {
            amount = 0f;
            float incidence = Vector3.Dot(vertex.Normal, Sun);
            if (incidence <= 0.035f)
                return false;

            Vector3 p = Project(vertex.Position + vertex.Normal * 0.10f);
            int centerX = (int)MathF.Round(p.X);
            int centerY = (int)MathF.Round(p.Y);
            if (centerX < 1 || centerX >= Resolution - 1 || centerY < 1 || centerY >= Resolution - 1)
                return false;

            // Move depth comparisons along the receiver plane. On sloping
            // rock this keeps neighboring taps from shadowing their own face.
            float normalX = Vector3.Dot(vertex.Normal, Right);
            float normalY = Vector3.Dot(vertex.Normal, Up);
            float inverseSlope = -Texel / MathF.Max(incidence, 0.22f);
            // Quadratic B-spline: neighboring samples have the same value and first
            // derivative when the central texel changes. The original nearest-cell
            // 1:2:1 kernel abruptly changed its weights at half a shadow texel.
            Vector3 weightX = FilterWeights(p.X - centerX);
            Vector3 weightY = FilterWeights(p.Y - centerY);
            float shadow = 0f;
            for (int y = centerY - 1; y <= centerY + 1; y++)
            {
                float wy = y == centerY ? weightY.Y : (y < centerY ? weightY.X : weightY.Z);
                for (int x = centerX - 1; x <= centerX + 1; x++)
                {
                    float slope = inverseSlope * (normalX * (x - p.X) + normalY * (y - p.Y));
                    float depth = p.Z + Math.Clamp(slope, -1.25f, 1.25f);
                    float separation = _depth[y * Resolution + x] - depth;
                    float occlusion = Math.Clamp((separation - 0.26f) / 0.53f, 0f, 1f);
                    float wx = x == centerX ? weightX.Y : (x < centerX ? weightX.X : weightX.Z);
                    shadow += occlusion * wx * wy;
                }
            }

            amount = shadow * (incidence / (0.32f + incidence));
            return true;
        }

        private static Color ApplyShadow(Color c, float amount)
        {
            return new Color(c.R / 255f * (1f - amount * 0.64f),
                c.G / 255f * (1f - amount * 0.52f),
                c.B / 255f * (1f - amount * 0.33f), c.A / 255f);
        }

        private static Vector3 FilterWeights(float phase)
        {
            float a = 0.5f - phase, b = 0.5f + phase;
            return new Vector3(0.5f * a * a, 0.75f - phase * phase, 0.5f * b * b);
        }

        private static Vector3 Project(Vector3 position) =>
            new(Vector3.Dot(position, Right) / Texel + (Resolution - 1) * 0.5f,
                Vector3.Dot(position, Up) / Texel + (Resolution - 1) * 0.5f,
                Vector3.Dot(position, Sun));
    }
}
