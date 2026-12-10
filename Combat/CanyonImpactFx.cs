using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AetherfallFPS.Combat
{
    internal sealed class CanyonImpactFx : IDisposable
    {
        private struct Particle
        {
            public Vector3 Position;
            public Vector3 Velocity;
            public Color Color;
            public float Life;
            public float Duration;
            public float Size;
            public bool Spark;
        }

        private const int Capacity = 240;
        private readonly Particle[] _particles = new Particle[Capacity];
        private readonly VertexPositionColorTexture[] _vertices = new VertexPositionColorTexture[Capacity * 6];
        private readonly Random _random = new(54601);
        private readonly Texture2D _glow;
        private readonly BasicEffect _effect;
        private int _cursor;

        public CanyonImpactFx(GraphicsDevice gd)
        {
            const int size = 24;
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float dx = (2f * x + 1f) / size - 1f;
                    float dy = (2f * y + 1f) / size - 1f;
                    float core = MathF.Max(0f, 1f - dx * dx - dy * dy);
                    pixels[y * size + x] = new Color(1f, 1f, 1f, core * core);
                }
            }
            _glow = new Texture2D(gd, size, size);
            _glow.SetData(pixels);
            _effect = new BasicEffect(gd) { TextureEnabled = true, Texture = _glow, VertexColorEnabled = true };
        }

        public void Spawn(Vector3 position, Vector3 direction, bool metal, bool heavy = false)
        {
            int count = heavy ? 26 : metal ? 17 : 11;
            for (int i = 0; i < count; i++)
            {
                bool spark = i < (metal ? count * 3 / 4 : count / 3);
                Vector3 spread = new(_random.NextSingle() - 0.5f, _random.NextSingle() - 0.38f, _random.NextSingle() - 0.5f);
                float life = spark ? 0.21f + _random.NextSingle() * 0.36f : 0.54f + _random.NextSingle() * 0.48f;
                float speed = spark ? 5f + _random.NextSingle() * 10f : 0.64f + _random.NextSingle() * 1.8f;
                var color = spark ? (metal ? new Color(255, 192, 108) : new Color(143, 210, 240))
                    : (metal ? new Color(136, 146, 154) : new Color(147, 129, 108));
                _particles[_cursor] = new Particle
                {
                    Position = position + direction * 0.07f,
                    Velocity = (direction * 0.48f + spread) * speed,
                    Color = color,
                    Life = life,
                    Duration = life,
                    Size = spark ? 0.045f + _random.NextSingle() * 0.035f : 0.16f + _random.NextSingle() * 0.16f,
                    Spark = spark
                };
                _cursor = (_cursor + 1) % _particles.Length;
            }
        }

        public void Update(float elapsed)
        {
            for (int i = 0; i < _particles.Length; i++)
            {
                ref Particle p = ref _particles[i];
                if (p.Life <= 0f)
                    continue;
                p.Life -= elapsed;
                p.Position += p.Velocity * elapsed;
                p.Velocity.Y += (p.Spark ? -8.8f : 0.25f) * elapsed;
            }
        }

        public void Draw(GraphicsDevice gd, Matrix view, Matrix projection)
        {
            var right = new Vector3(view.M11, view.M21, view.M31);
            var up = new Vector3(view.M12, view.M22, view.M32);
            gd.DepthStencilState = DepthStencilState.DepthRead;
            gd.RasterizerState = RasterizerState.CullNone;
            gd.SamplerStates[0] = SamplerState.LinearClamp;
            _effect.View = view;
            _effect.Projection = projection;

            DrawLayer(false, BlendState.NonPremultiplied);
            DrawLayer(true, BlendState.Additive);

            void DrawLayer(bool sparks, BlendState blend)
            {
                int v = 0;
                foreach (Particle particle in _particles)
                {
                    if (particle.Life <= 0f || particle.Spark != sparks)
                        continue;
                    float life = particle.Life / particle.Duration;
                    float size = sparks ? particle.Size : particle.Size * MathHelper.Lerp(2.2f, 0.6f, life);
                    Color color = particle.Color;
                    color.A = (byte)((sparks ? 225f : 90f) * life);
                    Vector3 r = right * size;
                    Vector3 u = up * size;
                    if (sparks)
                    {
                        Vector3 trail = particle.Velocity * 0.014f;
                        float vx = Vector3.Dot(trail, right);
                        float vy = Vector3.Dot(trail, up);
                        if (vx * vx + vy * vy > 0.00005f)
                        {
                            u = (right * vx + up * vy) + Vector3.Normalize(right * vx + up * vy) * size;
                            r = Vector3.Normalize(right * vy - up * vx) * size;
                        }
                    }

                    Vector3 p = particle.Position;
                    var a = new VertexPositionColorTexture(p - r + u, color, new Vector2(0f, 0f));
                    var b = new VertexPositionColorTexture(p + r + u, color, new Vector2(1f, 0f));
                    var c = new VertexPositionColorTexture(p + r - u, color, new Vector2(1f, 1f));
                    var d = new VertexPositionColorTexture(p - r - u, color, new Vector2(0f, 1f));
                    _vertices[v++] = a; _vertices[v++] = b; _vertices[v++] = c;
                    _vertices[v++] = a; _vertices[v++] = c; _vertices[v++] = d;
                }
                if (v == 0)
                    return;
                gd.BlendState = blend;
                foreach (EffectPass pass in _effect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    gd.DrawUserPrimitives(PrimitiveType.TriangleList, _vertices, 0, v / 3);
                }
            }
        }

        public void Clear()
        {
            Array.Clear(_particles);
            _cursor = 0;
        }

        public void Dispose()
        {
            _effect.Dispose();
            _glow.Dispose();
        }
    }
}
