using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AetherfallFPS.Combat
{
    internal sealed class CanyonMuzzleFlash : IDisposable
    {
        private readonly Texture2D _plasma;
        private readonly BasicEffect _effect;
        private readonly VertexPositionColorTexture[] _quad = new VertexPositionColorTexture[6];

        public CanyonMuzzleFlash(GraphicsDevice gd)
        {
            const int size = 80;
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size * 2f - 1f;
                    float v = (y + 0.5f) / size * 2f - 1f;
                    float radius = MathF.Sqrt(u * u + v * v);
                    float turbulent = MathF.Sin(u * 13f + v * 18f) * MathF.Cos(v * 21f - u * 7f);
                    float cutoff = 1f - Math.Clamp(radius + turbulent * 0.045f, 0f, 1f);
                    float core = MathF.Exp(-8.2f * radius * radius);
                    float heat = core * 0.62f + cutoff * cutoff * 0.38f;
                    pixels[y * size + x] = new Color(1f, 0.51f + core * 0.47f, 0.18f + core * 0.74f, heat * cutoff);
                }
            }
            _plasma = new Texture2D(gd, size, size);
            _plasma.SetData(pixels);
            _effect = new BasicEffect(gd)
            {
                TextureEnabled = true, Texture = _plasma, VertexColorEnabled = true
            };
        }

        public void Draw(GraphicsDevice gd, Matrix weapon, Matrix projection, float pulse)
        {
            _effect.Projection = projection;
            gd.DepthStencilState = DepthStencilState.DepthRead;
            gd.BlendState = BlendState.Additive;
            gd.RasterizerState = RasterizerState.CullNone;
            gd.SamplerStates[0] = SamplerState.LinearClamp;

            Vector3 center = Vector3.Transform(new Vector3(0f, 0.032f, -0.72f), weapon);
            var right = new Vector3(0.20f, 0.034f, 0f);
            var up = new Vector3(-0.019f, 0.105f, 0f);
            DrawBillboard(center, right, up, new Color(1f, 0.78f, 0.48f, pulse * 0.61f));
            Vector3 innerCenter = Vector3.Transform(new Vector3(0f, 0.031f, -0.657f), weapon);
            DrawBillboard(innerCenter, Vector3.Right * 0.076f, Vector3.Up * 0.073f,
                new Color(1f, 1f, 0.93f, pulse * 0.97f));

            void DrawBillboard(Vector3 p, Vector3 r, Vector3 u, Color color)
            {
                var a = new VertexPositionColorTexture(p - r + u, color, new Vector2(0f, 0f));
                var b = new VertexPositionColorTexture(p + r + u, color, new Vector2(1f, 0f));
                var c = new VertexPositionColorTexture(p + r - u, color, new Vector2(1f, 1f));
                var d = new VertexPositionColorTexture(p - r - u, color, new Vector2(0f, 1f));
                _quad[0] = a; _quad[1] = b; _quad[2] = c;
                _quad[3] = a; _quad[4] = c; _quad[5] = d;
                foreach (EffectPass pass in _effect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    gd.DrawUserPrimitives(PrimitiveType.TriangleList, _quad, 0, 2);
                }
            }
        }

        public void Dispose()
        {
            _effect.Dispose();
            _plasma.Dispose();
        }
    }
}
