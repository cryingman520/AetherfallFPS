using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.World;

namespace AetherfallFPS.Rendering
{
    internal sealed class CanyonDust : IDisposable
    {
        private const int Count = 320;
        private readonly (Vector3 Position, float Phase, float Size, float Sun)[] _motes = new (Vector3, float, float, float)[Count];
        private readonly VertexPositionColorTexture[] _vertices = new VertexPositionColorTexture[Count * 4];
        private readonly short[] _indices = new short[Count * 6];
        private BasicEffect _effect;
        private Texture2D _kernel;

        public CanyonDust(GraphicsDevice gd, CanyonSunShadow shadows)
        {
            var rng = new Random(64997);
            for (int i = 0; i < Count; i++)
            {
                float z = MathHelper.Lerp(-104f, 112f, rng.NextSingle());
                float x = MathF.Sin(z * 0.028f) * 14f + MathHelper.Lerp(-32f, 32f, rng.NextSingle());
                float ground = MathF.Max(CanyonTerrain.WaterLevel, CanyonTerrain.SampleHeight(x, z));
                float height = ground + MathHelper.Lerp(0.45f, 6.2f, rng.NextSingle());
                var p = new Vector3(x, height, z);
                var probe = new VertexPositionNormalColorTexture(p, AetherfallRendererAssets.ToSunDirection, Color.White, Vector2.Zero);
                float light = Math.Clamp((shadows.Shade(probe).R / 255f - 0.53f) / 0.47f, 0f, 1f);
                _motes[i] = (p, rng.NextSingle() * MathF.Tau, MathHelper.Lerp(0.045f, 0.115f, rng.NextSingle()), light);

                short v = (short)(i * 4);
                int at = i * 6;
                _indices[at] = v;
                _indices[at + 1] = (short)(v + 1);
                _indices[at + 2] = (short)(v + 2);
                _indices[at + 3] = v;
                _indices[at + 4] = (short)(v + 2);
                _indices[at + 5] = (short)(v + 3);
            }

            const int side = 24;
            var pixels = new Color[side * side];
            for (int y = 0; y < side; y++)
            for (int x = 0; x < side; x++)
            {
                float dx = (2f * x + 1f - side) / side;
                float dy = (2f * y + 1f - side) / side;
                float transmission = MathF.Max(0f, 1f - dx * dx - dy * dy);
                pixels[y * side + x] = new Color(1f, 1f, 1f, transmission * transmission * transmission);
            }

            _kernel = new Texture2D(gd, side, side);
            _kernel.SetData(pixels);
            _effect = new BasicEffect(gd)
            {
                Texture = _kernel,
                TextureEnabled = true,
                VertexColorEnabled = true,
                FogEnabled = false
            };
        }

        public void Draw(GraphicsDevice gd, Vector3 eye, Matrix view, Matrix projection, float elapsed)
        {
            var right = new Vector3(view.M11, view.M21, view.M31);
            var up = new Vector3(view.M12, view.M22, view.M32);
            var backward = new Vector3(view.M13, view.M23, view.M33);
            float forwardScatter = MathF.Max(0f, Vector3.Dot(-backward, AetherfallRendererAssets.ToSunDirection));
            int count = 0;
            foreach (var mote in _motes)
            {
                float f = elapsed * 0.53f + mote.Phase;
                Vector3 p = mote.Position + new Vector3(MathF.Sin(f) * 0.72f, MathF.Sin(f * 0.7f) * 0.39f,
                    MathF.Cos(f * 0.75f) * 0.9f);
                Vector3 relative = p - eye;
                float range = -Vector3.Dot(relative, backward);
                float distanceSq = relative.LengthSquared();
                if (range < 0.9f || range > 53f || distanceSq > 53f * 53f)
                    continue;

                float fade = Math.Clamp((range - 0.9f) / 3.2f, 0f, 1f) * Math.Clamp((53f - range) / 40f, 0f, 1f);
                // The draw cutoff is spherical, not just a forward-depth limit.
                // A peripheral mote can still be bright when crossing that sphere.
                // Ease out only the final two metres; keep the interior unchanged.
                if (distanceSq > 51f * 51f)
                {
                    float remaining = (53f * 53f - distanceSq) / (53f * 53f - 51f * 51f);
                    fade *= MathHelper.SmoothStep(0f, 1f, Math.Clamp(remaining, 0f, 1f));
                }
                float glow = fade * (0.08f + mote.Sun * (0.13f + forwardScatter * 0.12f));
                Color shade = Color.Lerp(new Color(132, 144, 154), new Color(242, 200, 126), mote.Sun);
                shade.A = (byte)(glow * 255f);
                Vector3 r = right * mote.Size;
                Vector3 u = up * mote.Size;
                int first = count++ * 4;
                _vertices[first] = new VertexPositionColorTexture(p - r + u, shade, new Vector2(0f, 0f));
                _vertices[first + 1] = new VertexPositionColorTexture(p + r + u, shade, new Vector2(1f, 0f));
                _vertices[first + 2] = new VertexPositionColorTexture(p + r - u, shade, new Vector2(1f, 1f));
                _vertices[first + 3] = new VertexPositionColorTexture(p - r - u, shade, new Vector2(0f, 1f));
            }
            if (count == 0)
                return;

            _effect.View = view;
            _effect.Projection = projection;
            gd.BlendState = BlendState.Additive;
            gd.DepthStencilState = DepthStencilState.DepthRead;
            gd.RasterizerState = RasterizerState.CullNone;
            gd.SamplerStates[0] = SamplerState.LinearClamp;
            foreach (EffectPass pass in _effect.CurrentTechnique.Passes)
            {
                pass.Apply();
                gd.DrawUserIndexedPrimitives(PrimitiveType.TriangleList, _vertices, 0, count * 4, _indices, 0, count * 2);
            }
        }

        public void Dispose()
        {
            _effect?.Dispose();
            _kernel?.Dispose();
        }
    }
}
