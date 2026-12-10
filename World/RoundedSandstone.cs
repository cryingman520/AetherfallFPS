using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using AetherfallFPS.Rendering;

namespace AetherfallFPS.World
{
    internal static class RoundedSandstone
    {
        // A descent uses upper-facing triangles; the underside uses the original
        // low bands. Bin the authored faces for inexpensive local queries; the
        // graphics mesh, static overlap queries and combat rays remain untouched.
        internal sealed class Soffit
        {
            private const int N = 6;
            private readonly List<(Vector3 A, Vector3 U, Vector3 V, float Inv)> _faces = new();
            private readonly List<int>[] _bins = new List<int>[N*N];
            private readonly float _xmin, _zmin, _scale, _base;
            internal Soffit(float cx, float cz, float radius, float bottom)
            { _xmin = cx - 2f*radius; _zmin = cz - 2f*radius; _scale = N/(4f*radius); _base = bottom; }
            private int Cell(float p, float start) => Math.Clamp((int)((p-start)*_scale), 0, N-1);
            internal void Add(Vector3 a, Vector3 b, Vector3 c)
            {
                Vector3 u=b-a, v=c-a;
                float det=u.X*v.Z-u.Z*v.X;
                if (MathF.Abs(det)<1e-9f || (det >= 0f && MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) >= _base)) return;
                int index = _faces.Count;
                _faces.Add((a,u,v,1f/det));
                int x0=Cell(MathF.Min(a.X,MathF.Min(b.X,c.X)),_xmin), x1=Cell(MathF.Max(a.X,MathF.Max(b.X,c.X)),_xmin);
                int z0=Cell(MathF.Min(a.Z,MathF.Min(b.Z,c.Z)),_zmin), z1=Cell(MathF.Max(a.Z,MathF.Max(b.Z,c.Z)),_zmin);
                for (int j=z0;j<=z1;j++) for (int i=x0;i<=x1;i++)
                    (_bins[j*N+i]??=new()).Add(index);
            }
            internal float Height(float x,float z) => Surface(x, z, false);
            internal float Crown(float x,float z) => Surface(x, z, true);
            private float Surface(float x,float z,bool upper)
            {
                float roof=upper ? float.NegativeInfinity : _base;
                var bin=_bins[Cell(z,_zmin)*N+Cell(x,_xmin)];
                if (bin==null) return roof;
                foreach (int index in bin)
                {
                    var f = _faces[index];
                    float dx=x-f.A.X, dz=z-f.A.Z;
                    float u=(dx*f.V.Z-dz*f.V.X)*f.Inv, v=(dz*f.U.X-dx*f.U.Z)*f.Inv;
                    if (u >= -1e-5f && v >= -1e-5f && u+v <= 1.00001f)
                        {
                            float y = f.A.Y + u*f.U.Y + v*f.V.Y;
                            roof = upper ? MathF.Max(roof,y) : MathF.Min(roof,y);
                        }
                }
                return roof;
            }
        }

        public static void Add(MeshBuilder mesh, Vector3 ground, float radius, float height, float yaw, Color baseColor, Color crownColor, Soffit soffit = null)
        {
            int slices = radius >= 1.45f ? 28 : 20;
            int bands = radius >= 1.45f ? 14 : 10;
            var vertices = new VertexPositionNormalColorTexture[(bands - 1) * slices + 2];
            Vector3 Vertex(float a, float b)
            {
                float y = MathF.Sin(b);
                float round = MathF.Pow(MathF.Max(0f, MathF.Cos(b)), 0.64f);
                float erosion = 1f + (MathF.Cos(a * 3f + yaw * 2.1f + b) * 0.12f
                    + MathF.Sin(a * 5f - b * 1.8f + yaw) * 0.055f
                    + MathF.Sin(b * 23f + MathF.Sin(a * 2f + yaw) * 1.9f) * 0.022f) * round;
                float shift = round * MathF.Sin(y * 1.7f + yaw) * radius * 0.19f;
                return ground + new Vector3(MathF.Cos(a + yaw) * radius * round * erosion + shift,
                    height * (0.40f + y * 0.60f), MathF.Sin(a + yaw) * radius * round * erosion * 0.78f);
            }

            VertexPositionNormalColorTexture Shaded(Vector3 point, Vector3 normal)
            {
                float h = (point.Y - ground.Y) / height;
                float bandsOfSilt = MathF.Sin(point.Y * 13f + point.X * 0.53f - point.Z * 0.51f) * 0.06f;
                float exposure = Math.Clamp(0.35f + h * 0.45f + bandsOfSilt, 0f, 1f);
                var uv = new Vector2(point.X * 0.31f - point.Z * 0.18f, point.Y * 0.45f + point.Z * 0.27f);
                return new VertexPositionNormalColorTexture(point, normal, Color.Lerp(baseColor, crownColor, exposure), uv);
            }

            for (int row = 1; row < bands; row++)
            {
                float b = (row / (float)bands - 0.5f) * MathF.PI;
                for (int col = 0; col < slices; col++)
                {
                    float a = col / (float)slices * MathF.Tau;
                    vertices[(row - 1) * slices + col] = Shaded(Vertex(a, b), Vector3.Zero);
                }
            }

            int bottom = vertices.Length - 2, top = vertices.Length - 1;
            vertices[bottom] = Shaded(ground - Vector3.Up * (height * 0.20f), Vector3.Zero);
            vertices[top] = Shaded(ground + Vector3.Up * height, Vector3.Zero);

            // The baked mesh only samples 10 or 14 latitude bands. The continuous
            // erosion function oscillates much faster: its derivative used to light
            // ridges that did not exist on these triangles. Accumulate the area
            // vectors of the actual facets before posting the same mesh to the GPU.
            Faces(false);
            for (int i = 0; i < vertices.Length; i++)
                vertices[i].Normal = Vector3.Normalize(vertices[i].Normal);
            Faces(true);

            void Faces(bool emit)
            {
                for (int col = 0; col < slices; col++)
                {
                    int next = (col + 1) % slices;
                    Face(bottom, col, next);
                    for (int row = 1; row < bands - 1; row++)
                    {
                        int lo = (row - 1) * slices, hi = row * slices;
                        Face(lo + col, hi + col, hi + next);
                        Face(lo + col, hi + next, lo + next);
                    }
                    int end = (bands - 2) * slices;
                    Face(end + col, top, end + next);
                }

                void Face(int ai, int bi, int ci)
                {
                    ref var a = ref vertices[ai]; ref var b = ref vertices[bi]; ref var c = ref vertices[ci];
                    if (emit)
                    {
                        mesh.AddTriangle(a, b, c);
                        soffit?.Add(a.Position, b.Position, c.Position);
                        return;
                    }
                    Vector3 area = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
                    a.Normal += area; b.Normal += area; c.Normal += area;
                }
            }
        }
    }
}
