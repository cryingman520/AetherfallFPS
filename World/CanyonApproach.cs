using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.Rendering;

namespace AetherfallFPS.World
{
    internal sealed class CanyonApproach : IDisposable
    {
        public const float TriggerZ = 77.4f;
        public const float AdvanceZ = 54f;
        public const float WarningSeconds = 1.05f;
        public static readonly Vector2 FirstScout = new(-3.8f, 66.6f);
        public static readonly Vector2 SecondScout = new(4.7f, 62.7f);

        public static bool OnApproach(float x, float z, float radius) =>
            z + radius > AdvanceZ && z - radius < 87f && MathF.Abs(x) < 1.8f + radius;

        internal static float NeedleReach(Vector3 root, Vector3 axis, Vector3 width)
        {
            Vector3 first = root - axis * 0.064f;
            Vector3 last = root + axis * 1.078f;
            if (MathF.Max(first.Z, last.Z) + MathF.Abs(width.Z) < AdvanceZ - 3f ||
                MathF.Min(first.Z, last.Z) - MathF.Abs(width.Z) > 89f)
                return 1f;

            float side = MathF.Sign(root.X);
            float outerEdge = MathF.Min(first.X * side, last.X * side) - MathF.Abs(width.X);
            const float clearHalfWidth = 2.20f;
            if (outerEdge >= clearHalfWidth)
                return 1f;

            float inward = MathF.Abs(root.X) - outerEdge;
            return Math.Clamp((MathF.Abs(root.X) - clearHalfWidth) / MathF.Max(0.001f, inward), 0f, 1f);
        }

        private StaticGpuMesh _lampGlass;
        private StaticGpuMesh _securedGlass;
        private StaticGpuMesh _pools;
        private StaticGpuMesh _litStone;
        private readonly (Vector3 Emitter, CanyonLampOcclusion Occlusion)[] _lamps = new (Vector3, CanyonLampOcclusion)[2];
        private const float LightRadius = 6.4f;

        public void Build(GraphicsDevice gd, MeshBuilder stones, MeshBuilder foliage, MeshBuilder sandstone, MeshBuilder shadows,
            System.Collections.Generic.List<CylinderCollider> colliders)
        {
            var glass = new MeshBuilder();
            var securedGlass = new MeshBuilder();
            var pools = new MeshBuilder();
            var litStone = new MeshBuilder();
            var emitters = new Vector3[2];
            for (int i = 0; i < 2; i++)
            {
                float side = i == 0 ? -1f : 1f;
                float x = side * 3.45f;
                float z = i == 0 ? 76.9f : 75.6f;
                float y = CanyonTerrain.SampleRenderedHeight(x, z);
                var basePosition = new Vector3(x, y - 0.31f, z);
                var dark = new Color(62, 60, 65);
                var slate = new Color(108, 105, 103);

                // A recessed foundation supports the projecting gate plinth on its
                // downhill side. The buried foot and the upper shoulder both stay
                // inside the existing post's gameplay cylinder and ray floor.
                stones.AddTaperedCylinder(basePosition - Vector3.Up * 0.195f, 0.65f, 0.885f, 0.205f, 7,
                    new Color(63, 58, 61), dark, capTop: false, yawOffset: side * 0.20f, sideUvRepeats: 1);
                // Cap the old plinth's open soffit only in its original plane.
                // Without this return the sky/ground shows through into the post
                // just above the new recessed course when looking up the slope.
                for (int j = 0; j < 7; j++)
                {
                    Vector3 a = Rim(j), b = Rim((j + 1) % 7);
                    stones.AddQuad(basePosition + a * 1.11f, basePosition + b * 1.11f,
                        basePosition + b * 0.85f, basePosition + a * 0.85f, Vector3.Down,
                        dark, dark, dark, dark, Uv(a, 1.11f), Uv(b, 1.11f), Uv(b, 0.85f), Uv(a, 0.85f));
                }
                Vector3 Rim(int j)
                {
                    float a = side * 0.20f + (j / 7f) * MathF.Tau;
                    return new Vector3(MathF.Cos(a), 0f, MathF.Sin(a));
                }
                static Vector2 Uv(Vector3 v, float r) => new Vector2(v.X, v.Z) * (r * 0.4f);

                stones.AddTaperedCylinder(basePosition, 1.11f, 0.91f, 0.48f, 7, dark, slate, yawOffset: side * 0.20f);
                stones.AddTaperedCylinder(basePosition + Vector3.Up * 0.37f, 0.88f, 0.72f, 2.18f, 7, dark, slate);
                stones.AddTaperedCylinder(basePosition + Vector3.Up * 2.48f, 0.82f, 0.68f, 0.26f, 7,
                    new Color(77, 72, 67), new Color(137, 124, 101));
                colliders.Add(new CylinderCollider(basePosition, 0.89f, 2.68f));
                AddGateContact(shadows, x, z);

                Vector3 offset = new(-side * 0.34f, 2.37f, 0.53f);
                Vector3 lamp = basePosition + offset;
                var metal = new Color(51, 45, 41);
                stones.AddBox(lamp - Vector3.UnitY * 0.34f, new Vector3(0.67f, 0.13f, 0.53f), 0f, metal, slate);
                stones.AddTaperedCylinder(lamp + Vector3.Up * 0.24f, 0.41f, 0.29f, 0.21f, 6, metal, new Color(108, 91, 66));
                for (int edge = -1; edge <= 1; edge += 2)
                {
                    stones.AddBox(lamp + new Vector3(edge * 0.25f, -0.01f, 0.23f), new Vector3(0.055f, 0.52f, 0.060f),
                        0f, metal, new Color(95, 78, 55));
                }
                // Keep the two phases on identical depth-tested faces. Tinting amber
                // glass with teal cannot recover its missing blue channel on the dark faces.
                BakeGlass(glass, new Color(233, 87, 30), new Color(255, 217, 150),
                    new Color(255, 190, 99), new Color(255, 232, 169));
                BakeGlass(securedGlass, new Color(46, 114, 103), new Color(140, 231, 211),
                    new Color(109, 208, 187), new Color(152, 244, 223));

                void BakeGlass(MeshBuilder target, Color foot, Color crown, Color core, Color tip)
                {
                    target.AddBox(lamp, new Vector3(0.47f, 0.48f, 0.40f), 0f, foot, crown);
                    target.AddOctahedron(lamp + Vector3.UnitZ * 0.09f, 0.16f, 0.245f, core, tip);
                }

                emitters[i] = lamp + Vector3.UnitZ * 0.27f;
                AddCover(stones, colliders, side * 4.8f, z + 1.15f, side);
                AddCover(stones, colliders, side * 5.5f, z - 0.07f, side);
            }
            for (int i = 0; i < emitters.Length; i++)
            {
                Vector3 emitter = emitters[i];
                var occlusion = new CanyonLampOcclusion(emitter, LightRadius);
                stones.CollectLampCasters(occlusion);
                foliage.CollectLampCasters(occlusion);
                sandstone.CollectLampCasters(occlusion);
                _lamps[i] = (emitter, occlusion);
                BuildPool(pools, emitter, occlusion);
                stones.CollectLampReceivers(occlusion, (a, b, c) => BuildStoneLight(litStone, emitter, occlusion, a, b, c));
            }
            _lampGlass = glass.BuildGpuMesh(gd);
            _securedGlass = securedGlass.BuildUnlitGpuMesh(gd);
            _pools = pools.BuildGpuMesh(gd);
            _litStone = litStone.BuildGpuMesh(gd);
        }

        // Project the two gate-post contacts onto their own slopes. Keep the old
        // ten-sided outline and centre-to-rim opacity ramp, not a flat decal
        // that cuts the uphill face and hangs in the air on the downhill side.
        private static void AddGateContact(MeshBuilder mesh, float x, float z)
        {
            const int sectors = 10, divisions = 3;
            const float radius = 1.8f, lift = 0.0065f;
            for (int sector = 0; sector < sectors; sector++)
            {
                Vector2 a = Rim(sector), b = Rim((sector + 1) % sectors);
                for (int j = 0; j < divisions; j++)
                    for (int k = 0; j + k < divisions; k++)
                    {
                        var p = Receiver(j, k);
                        var q = Receiver(j + 1, k);
                        var r = Receiver(j, k + 1);
                        mesh.AddTriangle(p, q, r);
                        if (j + k + 2 <= divisions)
                            mesh.AddTriangle(q, Receiver(j + 1, k + 1), r);
                    }

                VertexPositionNormalColorTexture Receiver(int j, int k)
                {
                    Vector2 p = new Vector2(x, z) + (a * j + b * k) / divisions;
                    float h = CanyonTerrain.SampleRenderedHeight(p.X, p.Y) + lift;
                    int alpha = (115 * (divisions - j - k) + divisions / 2) / divisions;
                    return new VertexPositionNormalColorTexture(new Vector3(p.X, h, p.Y), Vector3.Up,
                        new Color(18, 15, 25, alpha), Vector2.Zero);
                }
            }

            static Vector2 Rim(int i)
            {
                float t = (i / (float)sectors) * MathF.Tau;
                return radius * new Vector2(MathF.Cos(t), MathF.Sin(t));
            }
        }

        // The approach's movement proxies only have cylindrical sides. Keep walking
        // behavior unchanged, but give visibility queries the actual four cover tops.
        private readonly System.Collections.Generic.List<(Vector3 Center, Vector2[] Rim)> _coverCaps = new(4);
        internal bool RaycastCoverCaps(Vector3 origin, Vector3 direction, ref float best)
        {
            if (!(direction.Y < 0f)) return false; // only the exposed upper surface
            bool hit = false;
            foreach (var (center, rim) in _coverCaps)
            {
                double t = ((double)center.Y - origin.Y) / direction.Y;
                if (!(t > 0.05f && t < best)) continue;
                double x = origin.X + direction.X * t, z = origin.Z + direction.Z * t;
                // The slack covers float rounding of the emitted world-space rim.
                if (!(Math.Abs(x - center.X) <= CoverTopRadius + 0.00001 &&
                    Math.Abs(z - center.Z) <= CoverTopRadius + 0.00001)) continue;
                bool inside = true;
                Vector2 a = rim[rim.Length - 1];
                foreach (var b in rim)
                {
                    if (((double)b.X - a.X) * (z - a.Y) - ((double)b.Y - a.Y) * (x - a.X) < 0d)
                    {
                        inside = false;
                        break;
                    }
                    a = b;
                }
                if (inside) { best = (float)t; hit = true; }
            }
            return hit;
        }

        private const float CoverTopRadius = 0.76f;
        private void AddCover(MeshBuilder mesh, System.Collections.Generic.List<CylinderCollider> colliders,
            float x, float z, float side)
        {
            var a = new Vector3(x, CanyonTerrain.SampleRenderedHeight(x, z) - 0.30f, z);
            var dark = new Color(56, 53, 57);
            var light = new Color(118, 109, 97);
            mesh.AddTaperedCylinder(a, 0.86f, 0.79f, 1.37f, 7, dark, light, yawOffset: side * 0.13f);
            var upperBase = a + Vector3.Up * 1.21f;
            const int sides = 7;
            const float height = 0.23f;
            mesh.AddTaperedCylinder(upperBase, 0.90f, CoverTopRadius, height, sides, new Color(74, 70, 65), light);
            var center = upperBase + Vector3.Up * height;
            var rim = new Vector2[sides];
            for (int i = 0; i < sides; i++)
            {
                float angle = (i / (float)sides) * MathF.Tau;
                rim[i] = new Vector2(center.X + MathF.Cos(angle) * CoverTopRadius,
                    center.Z + MathF.Sin(angle) * CoverTopRadius);
            }
            _coverCaps.Add((center, rim));
            colliders.Add(new CylinderCollider(a, 0.81f, 1.43f));
        }

        private static void BuildPool(MeshBuilder mesh, Vector3 center, CanyonLampOcclusion occlusion)
        {
            float[] axisX = CanyonTerrain.LightPatchAxis(true, center.X - LightRadius, center.X + LightRadius);
            float[] axisZ = CanyonTerrain.LightPatchAxis(false, center.Z - LightRadius, center.Z + LightRadius);
            var vertices = new (Vector3 Point, Color Color)[axisX.Length, axisZ.Length];
            for (int iz = 0; iz < axisZ.Length; iz++)
            {
                for (int ix = 0; ix < axisX.Length; ix++)
                {
                    float x = axisX[ix];
                    float z = axisZ[iz];
                    Vector3 point = new(x, CanyonTerrain.SampleRenderedHeight(x, z) + 0.004f, z);
                    float light = LightAt(point, CanyonTerrain.SampleNormal(x, z), center, occlusion);
                    vertices[ix, iz] = (point, new Color(250, 157, 81, (int)(light * 42f)));
                }
            }

            for (int z = 0; z < axisZ.Length - 1; z++)
            {
                for (int x = 0; x < axisX.Length - 1; x++)
                {
                    var a = vertices[x, z];
                    var b = vertices[x + 1, z];
                    var c = vertices[x + 1, z + 1];
                    var d = vertices[x, z + 1];
                    if ((a.Color.A | b.Color.A | c.Color.A | d.Color.A) == 0)
                        continue;
                    mesh.AddQuad(a.Point, b.Point, c.Point, d.Point, Vector3.Up,
                        a.Color, b.Color, c.Color, d.Color, Vector2.Zero, Vector2.Zero, Vector2.Zero, Vector2.Zero);
                }
            }
        }

        private static void BuildStoneLight(MeshBuilder mesh, Vector3 center, CanyonLampOcclusion occlusion,
            VertexPositionNormalColorTexture a, VertexPositionNormalColorTexture b, VertexPositionNormalColorTexture c)
        {
            const float sampleSpacingSquared = 0.28f * 0.28f;
            // Retain the source UVs and split long edges so the light follows the masonry.
            float ab = Vector3.DistanceSquared(a.Position, b.Position);
            float bc = Vector3.DistanceSquared(b.Position, c.Position);
            float ca = Vector3.DistanceSquared(c.Position, a.Position);
            if (MathF.Max(ab, MathF.Max(bc, ca)) > sampleSpacingSquared)
            {
                if (bc >= ab && bc >= ca)
                    (a, b, c) = (b, c, a);
                else if (ca >= ab && ca >= bc)
                    (a, b, c) = (c, a, b);

                var middle = new VertexPositionNormalColorTexture((a.Position + b.Position) * 0.5f,
                    (a.Normal + b.Normal) * 0.5f, Color.Lerp(a.Color, b.Color, 0.5f), (a.TextureCoordinate + b.TextureCoordinate) * 0.5f);
                if (occlusion.Overlaps(a.Position, middle.Position, c.Position))
                    BuildStoneLight(mesh, center, occlusion, a, middle, c);
                if (occlusion.Overlaps(middle.Position, b.Position, c.Position))
                    BuildStoneLight(mesh, center, occlusion, middle, b, c);
                return;
            }

            a = Shade(a);
            b = Shade(b);
            c = Shade(c);
            if ((a.Color.A | b.Color.A | c.Color.A) != 0)
                mesh.AddTriangle(a, b, c);

            VertexPositionNormalColorTexture Shade(VertexPositionNormalColorTexture vertex)
            {
                Vector3 normal = Vector3.Normalize(vertex.Normal);
                float light = LightAt(vertex.Position + normal * 0.014f, normal, center, occlusion);
                float albedo = 0.28f + vertex.Color.ToVector3().X * 0.72f;
                vertex.Position += normal * 0.004f;
                vertex.Color = new Color(1f, 0.66f, 0.35f, Math.Clamp(light * albedo * 0.26f, 0f, 1f));
                return vertex;
            }
        }

        private static float LightAt(Vector3 point, Vector3 normal, Vector3 center, CanyonLampOcclusion occlusion)
        {
            Vector3 toLight = center - point;
            float distanceSquared = toLight.LengthSquared();
            float incidence = MathF.Max(0f, Vector3.Dot(normal, toLight / MathF.Sqrt(MathF.Max(distanceSquared, 0.000001f))));
            float cutoff = Math.Clamp(1f - distanceSquared / (LightRadius * LightRadius), 0f, 1f);
            float strength = cutoff * cutoff * incidence / (1f + distanceSquared * 0.23f);
            // r2 integrated three unit-weight taps. Preserve its full-light exposure
            // while replacing the one-dimensional line source with an area emitter.
            return strength > 0.002f ? (3f * strength) * ApertureTransmission(point, center, occlusion) : 0f;
        }

        // A deterministic stratified pattern over the 0.47 x 0.48 glass face.
        // Each axis has nine distinct midpoints, every coarse 3x3 cell has a tap,
        // and opposite pairs straddle the exact centre. No random per-frame noise.
        private static readonly Vector2[] LampFaceTaps =
        {
            new(-4, 1), new(-3, -3), new(-2, 4), new(-1, -2), Vector2.Zero,
            new(1, 2), new(2, -4), new(3, 3), new(4, -1)
        };

        internal static float ApertureTransmission(Vector3 point, Vector3 center, CanyonLampOcclusion occlusion)
        {
            int visible = 0;
            foreach (Vector2 tap in LampFaceTaps)
            {
                Vector3 emitter = center + new Vector3(tap.X * (0.47f / 9f), tap.Y * (0.48f / 9f), 0f);
                Vector3 delta = emitter - point;
                float distance = delta.Length();
                if (distance >= 0.001f && !occlusion.Blocks(point, emitter) &&
                    !CanyonTerrain.RaycastTerrain(point, delta / distance, distance, out _))
                    visible++;
            }
            return visible / (float)LampFaceTaps.Length;
        }

        internal void AddLampBloom(RuntimeAtmosphereBloom bloom, Vector3 eye, Vector3 forward, float time, bool warning, bool secured, bool storm = false)
        {
            Color tint = warning ? new Color(255, 94, 66) : secured ? new Color(123, 227, 208) : new Color(255, 185, 112);
            float pulse = LampPulse(time, warning);
            for (int i = 0; i < _lamps.Length; i++)
            {
                var lamp = _lamps[i];
                Vector3 delta = lamp.Emitter - eye;
                float distance = delta.Length();
                if (lamp.Occlusion == null || distance < 0.3f || distance >= LightRadius || Vector3.Dot(delta, forward) <= 0f)
                    continue;
                float fade = MathHelper.SmoothStep(1f, 0f, (distance - 4.5f) / (LightRadius - 4.5f));
                float visible = ApertureTransmission(eye, lamp.Emitter, lamp.Occlusion);
                // Rain spreads a visible glass aperture into a wider, softer halo.
                // Keep the scatter inside our caster bake: beyond LightRadius we
                // cannot rule out a foreground branch and must not extend the glow.
                float radius = 0.19f, gain = 0.54f * pulse * fade * visible;
                if (storm && visible > 0f)
                {
                    float path = MathHelper.SmoothStep(0f, 1f, (distance - 0.65f) / 4.5f);
                    float spread = 1f + 0.92f * path;
                    radius *= spread;
                    // Redistribute the existing light instead of raising the exposure.
                    gain /= spread * spread;
                }
                bloom.AddAuthoredPointGlow(lamp.Emitter, tint, radius, gain,
                    CanyonLightBloom.FirstGateLampPulseSlot + i);
            }
        }

        internal float ViewmodelLight(Vector3 eye, float time, bool warning, out Vector3 travel)
        {
            travel = Vector3.Down;
            float best = 0f;
            foreach (var lamp in _lamps)
            {
                Vector3 delta = eye - lamp.Emitter;
                float d2 = delta.LengthSquared();
                if (lamp.Occlusion == null || d2 > LightRadius * LightRadius || d2 < 0.0001f) continue;
                float d = MathF.Sqrt(d2);
                float falloff = MathF.Max(0f, 1f - d2 / (LightRadius * LightRadius));
                float gain = falloff * falloff / (1f + 0.23f * d2);
                if (gain <= best) continue;
                // Reject light through the post, cover, or ground.
                if (lamp.Occlusion.Blocks(eye, lamp.Emitter) ||
                    CanyonTerrain.RaycastTerrain(eye, -delta / d, d, out _)) continue;
                best = gain;
                travel = delta / d;
            }
            return best * LampPulse(time, warning);
        }

        private static float LampPulse(float time, bool warning) => warning
            ? 0.67f + 0.30f * MathF.Sin(time * 21f)
            : 0.91f + 0.07f * MathF.Sin(time * 3.8f);

        public void Draw(GraphicsDevice gd, BasicEffect effect, Matrix view, Matrix projection, float time, bool warning, bool secured,
            Texture2D stoneTexture)
        {
            if (_lampGlass == null || _pools == null)
                return;

            float pulse = LampPulse(time, warning);
            Vector3 original = effect.DiffuseColor;
            effect.World = Matrix.Identity;
            effect.View = view;
            effect.Projection = projection;

            gd.DepthStencilState = DepthStencilState.Default;
            gd.BlendState = BlendState.Opaque;
            gd.RasterizerState = RasterizerState.CullCounterClockwise;
            effect.Alpha = 1f;
            effect.DiffuseColor = (warning ? new Vector3(1f, 0.43f, 0.39f) : Vector3.One) *
                // Retain an ember in the warning glass between peaks. Nearby
                // stone, light pools and bloom still follow the unmodified pulse.
                (warning ? MathHelper.Lerp(pulse, 0.97f, 0.12f) : pulse);
            foreach (EffectPass pass in effect.CurrentTechnique.Passes)
            {
                pass.Apply();
                (secured && !warning ? _securedGlass : _lampGlass).Draw(gd);
            }

            gd.DepthStencilState = DepthStencilState.DepthRead;
            gd.BlendState = BlendState.Additive;
            gd.RasterizerState = RasterizerState.CullNone;
            effect.Alpha = pulse;
            effect.DiffuseColor = warning ? new Vector3(1f, 0.56f, 0.47f) :
                secured ? new Vector3(0.29f, 1.13f, 1.93f) : Vector3.One;
            foreach (EffectPass pass in effect.CurrentTechnique.Passes)
            {
                pass.Apply();
                _pools.Draw(gd);
            }
            if (_litStone != null)
            {
                gd.RasterizerState = RasterizerState.CullCounterClockwise;
                gd.SamplerStates[0] = SamplerState.LinearWrap;
                effect.TextureEnabled = true;
                effect.Texture = stoneTexture;
                foreach (EffectPass pass in effect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _litStone.Draw(gd);
                }
                effect.Texture = null;
                effect.TextureEnabled = false;
            }
            effect.DiffuseColor = original;
            effect.Alpha = 1f;
        }

        public void Dispose()
        {
            _lampGlass?.Dispose();
            _lampGlass = null;
            _securedGlass?.Dispose();
            _securedGlass = null;
            _pools?.Dispose();
            _pools = null;
            _litStone?.Dispose();
            _litStone = null;
            _coverCaps.Clear();
            Array.Clear(_lamps);
        }
    }
}
