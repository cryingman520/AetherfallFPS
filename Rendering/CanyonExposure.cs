using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AetherfallFPS.Rendering
{
    internal sealed class CanyonExposure : IDisposable
    {
        internal const string AssetPath = "Rendering/Shaders/CanyonExposure.fxb";
        private static readonly VertexPositionTexture[] Screen =
        {
            new(new Vector3(-1f,  1f, 0f), new Vector2(0f, 0f)),
            new(new Vector3( 1f,  1f, 0f), new Vector2(1f, 0f)),
            new(new Vector3(-1f, -1f, 0f), new Vector2(0f, 1f)),
            new(new Vector3( 1f, -1f, 0f), new Vector2(1f, 1f))
        };
        private readonly Effect _effect;

        // Keep a real one-fetch grading fallback; setting a blend weight to zero in
        // the original shader still executed all of its neighboring texture reads.
        private readonly bool _allowEdges = Environment.GetEnvironmentVariable("AETHERFALL_EDGE_FILTER") != "0";
        private readonly EffectTechnique _edgeTechnique;
        private readonly EffectTechnique _fastTechnique;
        internal CanyonExposure(GraphicsDevice device, byte[] bytecode)
        {
            _effect = new Effect(device, bytecode);
            _edgeTechnique = _effect.CurrentTechnique;
            // An r2 effect can still be loaded for like-for-like captures.
            foreach (var technique in _effect.Techniques)
                if (technique.Name == "ExposureGradeFast") _fastTechnique = technique;
        }

        internal void Draw(GraphicsDevice device, Texture2D source, bool storm, float flash, bool filterEdges = true)
        {
            var previousBlend = device.BlendState;
            var previousDepth = device.DepthStencilState;
            var previousRaster = device.RasterizerState;
            var previousSampler = device.SamplerStates[0];
            var previousTexture = device.Textures[0];
            try
            {
                device.BlendState = BlendState.Opaque;
                device.DepthStencilState = DepthStencilState.None;
                device.RasterizerState = RasterizerState.CullNone;
                device.SamplerStates[0] = SamplerState.LinearClamp;
                _effect.Parameters["SceneColor"].SetValue(source);
                float gain = (storm ? 1.20f : 1.08f) - 0.13f * flash;
                _effect.Parameters["Exposure"].SetValue(new Vector2(gain, storm ? 1f : 0.40f));
                filterEdges = filterEdges && _allowEdges;
                _effect.CurrentTechnique = filterEdges || _fastTechnique == null ? _edgeTechnique : _fastTechnique;
                _effect.Parameters["Sampling"].SetValue(new Vector3(1f / source.Width, 1f / source.Height, filterEdges ? 1f : 0f));
                _effect.CurrentTechnique.Passes[0].Apply();
                device.DrawUserPrimitives(PrimitiveType.TriangleStrip, Screen, 0, 2);
            }
            finally
            {
                device.BlendState = previousBlend;
                device.DepthStencilState = previousDepth;
                device.RasterizerState = previousRaster;
                device.SamplerStates[0] = previousSampler;
                device.Textures[0] = previousTexture;
            }
        }

        public void Dispose() => _effect.Dispose();
    }
}
