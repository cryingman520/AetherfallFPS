using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.Rendering;

namespace AetherfallFPS.Combat
{
    internal static class CanyonScoutModel
    {
        public static (StaticGpuMesh Armor, StaticGpuMesh Lights) Build(GraphicsDevice device)
        {
            var armor = new MeshBuilder();
            var lights = new MeshBuilder();
            Color underbody = new(44, 50, 58);
            Color enamel = new(107, 122, 128);
            Color edge = new(145, 158, 151);
            Color brass = new(187, 138, 84);
            Color gasket = new(31, 35, 40);
            Color warm = new(255, 99, 24);
            Color hot = new(255, 209, 136);

            // Positive Z is the front. A recessed sensor marks the center of the hit volume.
            AddHull(armor, Vector3.Zero, 0.49f, new Vector2(0.60f, 0.38f), new Vector2(0.42f, 0.24f), underbody, enamel);
            AddHull(armor, new Vector3(0f, 0.36f, -0.07f), 0.52f, new Vector2(0.49f, 0.11f),
                new Vector2(0.32f, 0.055f), enamel, edge);
            AddHull(armor, new Vector3(0f, -0.36f, -0.15f), 0.46f, new Vector2(0.43f, 0.17f),
                new Vector2(0.26f, 0.08f), gasket, underbody);
            armor.AddBox(new Vector3(0f, 0.017f, 0.494f), new Vector3(0.66f, 0.30f, 0.072f), 0f, gasket, underbody);
            armor.AddBox(new Vector3(0f, 0.015f, 0.530f), new Vector3(0.49f, 0.13f, 0.025f), 0f, brass, edge);
            lights.AddBox(new Vector3(0f, 0.015f, 0.548f), new Vector3(0.40f, 0.052f, 0.019f), 0f, warm, hot);
            lights.AddOctahedron(new Vector3(0f, 0.015f, 0.565f), 0.071f, 0.081f, hot, Color.White);

            for (int side = -1; side <= 1; side += 2)
            {
                armor.AddBox(new Vector3(side * 0.54f, -0.07f, -0.02f), new Vector3(0.46f, 0.25f, 0.31f),
                    side * -0.19f, gasket, underbody);
                AddHull(armor, new Vector3(side * 0.83f, -0.08f, -0.12f), 0.48f, new Vector2(0.26f, 0.25f),
                    new Vector2(0.145f, 0.116f), underbody, enamel);
                armor.AddBox(new Vector3(side * 0.83f, 0.16f, -0.17f), new Vector3(0.175f, 0.095f, 0.47f), 0f, enamel, edge);
                armor.AddBox(new Vector3(side * 0.77f, -0.12f, 0.368f), new Vector3(0.14f, 0.13f, 0.04f), 0f, gasket, brass);
                lights.AddBox(new Vector3(side * 0.77f, -0.12f, 0.395f), new Vector3(0.064f, 0.043f, 0.019f), 0f, warm, hot);
                lights.AddBox(new Vector3(side * 0.84f, -0.14f, -0.607f), new Vector3(0.17f, 0.098f, 0.020f),
                    0f, warm, hot);

                for (int fin = 0; fin < 4; fin++)
                {
                    armor.AddBox(new Vector3(side * 1.041f, -0.08f, -0.32f + fin * 0.11f),
                        new Vector3(0.025f, 0.12f, 0.041f), 0f, gasket, brass);
                }
            }

            return (armor.BuildGpuMesh(device), lights.BuildGpuMesh(device));
        }

        private static void AddHull(MeshBuilder mesh, Vector3 center, float depth, Vector2 waist, Vector2 ends,
            Color lower, Color upper)
        {
            Vector3[] back = Ring(center, -depth, ends);
            Vector3[] middle = Ring(center, -depth * 0.19f, waist);
            Vector3[] front = Ring(center, depth, ends);
            for (int i = 0; i < middle.Length; i++)
            {
                int next = (i + 1) % middle.Length;
                Vector3 face = (middle[i] + middle[next]) * 0.5f - center;
                var outward = new Vector3(face.X, face.Y, 0f);
                Color finish = Color.Lerp(lower, upper, 0.48f + 0.42f * Vector3.Normalize(outward).Y);
                AddSide(back[i], back[next], middle[next], middle[i], outward, finish);
                AddSide(middle[i], middle[next], front[next], front[i], outward, finish);
                AddCap(back[i], back[next], center - Vector3.UnitZ * depth, Vector3.Forward, lower);
                AddCap(front[i], front[next], center + Vector3.UnitZ * depth, Vector3.Backward, lower);
            }

            void AddSide(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 outward, Color color)
            {
                Vector3 normal = Vector3.Cross(b - a, c - a);
                if (Vector3.Dot(normal, outward) < 0f)
                    normal = -normal;
                mesh.AddQuad(a, b, c, d, normal, color);
            }

            void AddCap(Vector3 a, Vector3 b, Vector3 c, Vector3 normal, Color color) =>
                mesh.AddTriangle(a, b, c, normal, color, color, color, Vector2.Zero, Vector2.One, Vector2.UnitY);
        }

        private static Vector3[] Ring(Vector3 center, float z, Vector2 size) => new[]
        {
            center + new Vector3(-size.X * 0.68f, size.Y, z),
            center + new Vector3( size.X * 0.68f, size.Y, z),
            center + new Vector3( size.X, size.Y * 0.53f, z),
            center + new Vector3( size.X, -size.Y * 0.53f, z),
            center + new Vector3( size.X * 0.68f, -size.Y, z),
            center + new Vector3(-size.X * 0.68f, -size.Y, z),
            center + new Vector3(-size.X, -size.Y * 0.53f, z),
            center + new Vector3(-size.X, size.Y * 0.53f, z)
        };
    }
}
