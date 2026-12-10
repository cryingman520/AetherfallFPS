using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace AetherfallFPS.World
{
    // Keep only opaque triangles near the aperture. The same caps, edges and rocks the
    // player sees cast the shadows, including the back of the lamp's own mounting post.
    internal sealed class CanyonLampOcclusion
    {
        private readonly BoundingBox _region;
        private readonly List<Triangle> _triangles = new();

        // Built lazily after source geometry has been collected. Retain the exact
        // triangle segment test; the tree only excludes non-overlapping bounds.
        private const int LeafSize = 8;
        private readonly List<Node> _nodes = new();
        private static readonly IComparer<Triangle>[] AxisOrder =
        {
            Comparer<Triangle>.Create((a,b) => (a.Bounds.Min.X + a.Bounds.Max.X).CompareTo(b.Bounds.Min.X + b.Bounds.Max.X)),
            Comparer<Triangle>.Create((a,b) => (a.Bounds.Min.Y + a.Bounds.Max.Y).CompareTo(b.Bounds.Min.Y + b.Bounds.Max.Y)),
            Comparer<Triangle>.Create((a,b) => (a.Bounds.Min.Z + a.Bounds.Max.Z).CompareTo(b.Bounds.Min.Z + b.Bounds.Max.Z))
        };

        public CanyonLampOcclusion(Vector3 emitter, float radius)
        {
            Vector3 padding = new(radius + 0.2f);
            _region = new BoundingBox(emitter - padding, emitter + padding);
        }

        public void AddTriangle(Vector3 a, Vector3 b, Vector3 c)
        {
            var bounds = new BoundingBox(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
            if (_region.Intersects(bounds))
            {
                _triangles.Add(new Triangle(a, b - a, c - a, bounds));
                if (_nodes.Count != 0) _nodes.Clear();
            }
        }

        public bool Overlaps(Vector3 a, Vector3 b, Vector3 c) =>
            _region.Intersects(new BoundingBox(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c))));

        public bool Blocks(Vector3 receiver, Vector3 emitter)
        {
            Vector3 segment = emitter - receiver;
            var bounds = new BoundingBox(Vector3.Min(receiver, emitter), Vector3.Max(receiver, emitter));
            if (_triangles.Count <= LeafSize)
                return BlocksLeaf(receiver, segment, bounds, 0, _triangles.Count);

            if (_nodes.Count == 0) BuildNode(0, _triangles.Count);
            return BlocksNode(receiver, segment, bounds, 0);
        }

        private int BuildNode(int start, int count)
        {
            BoundingBox bounds = _triangles[start].Bounds;
            for (int i = start + 1; i < start + count; i++)
            {
                BoundingBox next = _triangles[i].Bounds;
                bounds = new BoundingBox(Vector3.Min(bounds.Min, next.Min), Vector3.Max(bounds.Max, next.Max));
            }
            int index = _nodes.Count;
            _nodes.Add(default);
            if (count <= LeafSize)
                _nodes[index] = new Node(bounds, start, count, -1, -1);
            else
            {
                Vector3 d = bounds.Max - bounds.Min;
                int axis = d.X >= d.Y && d.X >= d.Z ? 0 : (d.Y >= d.Z ? 1 : 2);
                _triangles.Sort(start, count, AxisOrder[axis]);
                int half = count / 2;
                int left = BuildNode(start, half);
                int right = BuildNode(start + half, count - half);
                _nodes[index] = new Node(bounds, 0, 0, left, right);
            }
            return index;
        }

        private bool BlocksNode(Vector3 receiver, Vector3 segment, BoundingBox bounds, int index)
        {
            Node node = _nodes[index];
            if (!bounds.Intersects(node.Bounds)) return false;
            if (node.Count != 0)
                return BlocksLeaf(receiver, segment, bounds, node.Start, node.Count);
            return BlocksNode(receiver, segment, bounds, node.Left) ||
                   BlocksNode(receiver, segment, bounds, node.Right);
        }

        private bool BlocksLeaf(Vector3 receiver, Vector3 segment, BoundingBox bounds, int start, int count)
        {
            for (int i = start; i < start + count; i++)
            {
                Triangle triangle = _triangles[i];
                if (!bounds.Intersects(triangle.Bounds))
                    continue;
                Vector3 p = Vector3.Cross(segment, triangle.Edge2);
                float determinant = Vector3.Dot(triangle.Edge1, p);
                if (MathF.Abs(determinant) < 0.000001f)
                    continue;
                float inverse = 1f / determinant;
                Vector3 fromVertex = receiver - triangle.Origin;
                float u = Vector3.Dot(fromVertex, p) * inverse;
                if (u < -0.00001f || u > 1.00001f)
                    continue;
                Vector3 q = Vector3.Cross(fromVertex, triangle.Edge1);
                float v = Vector3.Dot(segment, q) * inverse;
                if (v < -0.00001f || u + v > 1.00001f)
                    continue;
                float t = Vector3.Dot(triangle.Edge2, q) * inverse;
                if (t > 0.0001f && t < 0.9999f)
                    return true;
            }
            return false;
        }

        private readonly record struct Node(BoundingBox Bounds, int Start, int Count, int Left, int Right);
        private readonly record struct Triangle(Vector3 Origin, Vector3 Edge1, Vector3 Edge2, BoundingBox Bounds);
    }
}
