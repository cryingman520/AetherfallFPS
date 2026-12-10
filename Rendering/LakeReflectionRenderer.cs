using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.World;

namespace AetherfallFPS.Rendering
{
    internal sealed class LakeReflectionRenderer : IDisposable
    {
        private static readonly Matrix Mirror = Matrix.CreateReflection(new Plane(Vector3.Up, -CanyonTerrain.WaterLevel));
        private RenderTarget2D _target;
        private BasicEffect _surfaceEffect;
        private bool _unavailable;

        public bool Render(GraphicsDevice gd, int sceneWidth, int sceneHeight, Vector3 eye,
            Matrix view, Matrix projection, float time, CanyonTerrain terrain, CanyonPropsBuilder props,
            TwilightSkyRenderer sky, AetherfallRendererAssets assets, BasicEffect terrainEffect,
            BasicEffect stoneEffect, BasicEffect foliageEffect, BasicEffect beaconEffect,
            bool storm = false, float lightning = 0f, CanyonWetStone wetStone = null)
        {
            if (_unavailable || eye.Y <= CanyonTerrain.WaterLevel + 0.08f
                || LooksEntirelyAboveLake(eye, view, projection)
                || !terrain.LakeVisible(view * projection))
                return false;

            int width = Math.Max(64, sceneWidth / 2);
            int height = Math.Max(64, sceneHeight / 2);
            if (_target == null || _target.IsContentLost || _target.Width != width || _target.Height != height)
            {
                gd.Textures[0] = null;
                _target?.Dispose();
                _target = null;
                try
                {
                    _target = new RenderTarget2D(gd, width, height, false, SurfaceFormat.Color, DepthFormat.Depth16);
                }
                catch (NotSupportedException)
                {
                    _unavailable = true;
                    return false;
                }
            }

            Matrix reflectedView = Mirror * view;
            Vector3 reflectedEye = Vector3.Transform(eye, Mirror);
            gd.Textures[0] = null;
            gd.SetRenderTarget(_target);
            gd.ScissorRectangle = gd.Viewport.Bounds;
            gd.Clear(ClearOptions.Target | ClearOptions.DepthBuffer, AetherfallRendererAssets.TwilightFogColorRgb, 1f, 0);

            sky.Draw(gd, reflectedEye, reflectedView, projection, time,
                enableHighDetail: true, runtimeCloudTexture: assets.CloudRuntimeTexture, storm: storm, lightning: lightning);

            terrainEffect.World = Matrix.Identity;
            terrainEffect.View = reflectedView;
            terrainEffect.Projection = projection;
            terrainEffect.Alpha = 1f;
            gd.BlendState = BlendState.Opaque;
            gd.DepthStencilState = DepthStencilState.Default;
            gd.RasterizerState = RasterizerState.CullClockwise;
            gd.SamplerStates[0] = SamplerState.LinearWrap;
            foreach (EffectPass pass in terrainEffect.CurrentTechnique.Passes)
            {
                pass.Apply();
                terrain.DrawReflectedTerrain(gd, reflectedView * projection);
            }
            terrain.DrawLoam(gd, terrainEffect, assets.MossAndGravelTexture, reflection: true);
            wetStone?.Prepare(reflectedView, projection, reflectedEye, stoneEffect, storm, lightning);
            props.DrawOpaqueProps(gd, stoneEffect, foliageEffect, beaconEffect, reflectedView, projection, time,
                reflection: true, wetStone: wetStone);
            return true;
        }

        // A planar lake below the camera cannot cover even one pixel if every
        // forward screen ray rises. The four-corner frustum test alone can keep
        // this case alive because different corners are outside different planes.
        private static bool LooksEntirelyAboveLake(Vector3 eye, Matrix view, Matrix projection)
        {
            // The animated surface reaches at most WaterLevel + .085 + .032.
            // Guard for the centred perspective projection used by FpsCamera.
            if (eye.Y <= CanyonTerrain.WaterLevel + 0.20f || projection.M34 != -1f ||
                projection.M44 != 0f || projection.M31 != 0f || projection.M32 != 0f ||
                projection.M11 <= 0f || projection.M22 <= 0f)
                return false;
            // Lower bound over all four corner-ray vertical components (roll safe).
            float minRayY = -view.M23 - MathF.Abs(view.M21) / projection.M11
                - MathF.Abs(view.M22) / projection.M22;
            return minRayY > 0.001f;
        }

        public void DrawSurface(GraphicsDevice gd, Vector3 eye, Matrix view, Matrix projection, CanyonTerrain terrain)
        {
            _surfaceEffect ??= new BasicEffect(gd)
            {
                TextureEnabled = true,
                VertexColorEnabled = true,
                LightingEnabled = false
            };
            _surfaceEffect.World = Matrix.Identity;
            _surfaceEffect.View = view;
            _surfaceEffect.Projection = projection;
            _surfaceEffect.Texture = _target;

            gd.BlendState = BlendState.NonPremultiplied;
            gd.DepthStencilState = DepthStencilState.DepthRead;
            gd.RasterizerState = RasterizerState.CullNone;
            gd.SamplerStates[0] = SamplerState.LinearClamp;
            try
            {
                foreach (EffectPass pass in _surfaceEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    terrain.DrawWaterReflection(gd, eye, view * projection);
                }
            }
            finally
            {
                _surfaceEffect.Texture = null;
                gd.Textures[0] = null;
            }
        }

        public void Dispose()
        {
            _surfaceEffect?.Dispose();
            _surfaceEffect = null;
            _target?.Dispose();
            _target = null;
            _unavailable = false;
        }
    }
}
