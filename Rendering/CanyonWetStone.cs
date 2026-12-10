using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AetherfallFPS.Rendering
{
    public sealed class CanyonWetStone : IDisposable
    {
        internal const string AssetPath = "Rendering/Shaders/CanyonWetStone.fxb";
        private readonly GraphicsDevice _device;
        private readonly Effect _effect;
        private readonly EffectPass _pass;
        private readonly EffectParameter _albedo;
        private readonly EffectParameter _surface;
        private readonly EffectParameter _viewProjection, _eye, _cameraForward;
        private readonly EffectParameter _toKey, _keyColor, _ambientColor, _fogColor, _fogRange, _weather;
        private readonly Texture2D _masonry;
        private readonly Texture2D _sandstone;
        private readonly Texture2D _masonrySurface;
        private readonly Texture2D _sandstoneSurface;
        private Vector3 _lastKeyColor, _lastAmbientColor, _lastFogColor;
        private float _lastFogStart, _lastFogEnd, _lastFlash;
        private bool _lastWet;
        private bool _sceneConstantsValid;
        private bool _unavailable;

        internal CanyonWetStone(GraphicsDevice device, byte[] bytecode, AetherfallRendererAssets assets)
        {
            _masonry = assets.StoneRuinTexture;
            _sandstone = assets.TerrainDetailTexture;
            _masonrySurface = assets.StoneSurface(masonry: true);
            _sandstoneSurface = assets.StoneSurface(masonry: false);
            if (_masonrySurface == null || _sandstoneSurface == null)
                throw new NotSupportedException("Procedural stone surface maps are unavailable.");

            var effect = new Effect(device, bytecode);
            try
            {
                _albedo = RequireParameter(effect, "Albedo");
                _surface = RequireParameter(effect, "SurfaceMap");
                _viewProjection = RequireParameter(effect, "ViewProjection");
                _eye = RequireParameter(effect, "Eye");
                _cameraForward = RequireParameter(effect, "CameraForward");
                _toKey = RequireParameter(effect, "ToKey");
                _keyColor = RequireParameter(effect, "KeyColor");
                _ambientColor = RequireParameter(effect, "AmbientColor");
                _fogColor = RequireParameter(effect, "FogColor");
                _fogRange = RequireParameter(effect, "FogRange");
                _weather = RequireParameter(effect, "Weather");
                _pass = effect.CurrentTechnique.Passes[0];
                _device = device;
                _effect = effect;
                _device.DeviceReset += OnDeviceReset;
            }
            catch
            {
                effect.Dispose();
                throw;
            }
        }

        private static EffectParameter RequireParameter(Effect effect, string name) =>
            effect.Parameters[name] ?? throw new InvalidOperationException($"Stone shader has no {name} binding.");

        private void OnDeviceReset(object sender, EventArgs e) => _sceneConstantsValid = false;

        internal void Prepare(Matrix view, Matrix projection, Vector3 eye, BasicEffect lighting, bool wet, float flash)
        {
            // Lake and scene cameras differ even within one frame. Only cache the
            // scene constants on this private Effect, not the current device state.
            _viewProjection.SetValue(view * projection);
            _eye.SetValue(eye);
            _cameraForward.SetValue(-new Vector3(view.M13, view.M23, view.M33));

            if (!_sceneConstantsValid)
                _toKey.SetValue(AetherfallRendererAssets.ToSunDirection);
            SetColor(_keyColor, lighting.DirectionalLight0.DiffuseColor, ref _lastKeyColor);
            SetColor(_ambientColor, lighting.AmbientLightColor, ref _lastAmbientColor);
            SetColor(_fogColor, lighting.FogColor, ref _lastFogColor);

            float start = lighting.FogStart, end = lighting.FogEnd;
            if (!_sceneConstantsValid || !SameBits(start, _lastFogStart) || !SameBits(end, _lastFogEnd))
            {
                _fogRange.SetValue(new Vector2(start, 1f / MathF.Max(1f, end - start)));
                _lastFogStart = start;
                _lastFogEnd = end;
            }
            if (!_sceneConstantsValid || wet != _lastWet || !SameBits(flash, _lastFlash))
            {
                _weather.SetValue(new Vector2(wet ? 1f : 0f, flash));
                _lastWet = wet;
                _lastFlash = flash;
            }
            _sceneConstantsValid = true;
        }

        private void SetColor(EffectParameter parameter, Vector3 value, ref Vector3 previous)
        {
            if (!_sceneConstantsValid || !SameBits(value.X, previous.X) || !SameBits(value.Y, previous.Y)
                || !SameBits(value.Z, previous.Z))
            {
                parameter.SetValue(value);
                previous = value;
            }
        }

        private static bool SameBits(float a, float b) =>
            BitConverter.SingleToInt32Bits(a) == BitConverter.SingleToInt32Bits(b);

        internal bool TryDraw(GraphicsDevice device, StaticGpuMesh mesh, bool masonry) =>
            TryDraw(device, mesh, masonry, 0, mesh.PrimitiveCount);

        internal bool TryDraw(GraphicsDevice device, StaticGpuMesh mesh, bool masonry, int first, int count)
        {
            if (_unavailable)
                return false;
            var previousTexture = device.Textures[1];
            var previousSampler = device.SamplerStates[1];
            try
            {
                device.SamplerStates[1] = device.SamplerStates[0];
                _albedo.SetValue(masonry ? _masonry : _sandstone);
                _surface.SetValue(masonry ? _masonrySurface : _sandstoneSurface);
                _pass.Apply();
                mesh.DrawRange(device, first, count);
                return true;
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is InvalidOperationException)
            {
                _unavailable = true;
                global::AetherfallFPS.AetherfallFPS.LogDiag($"Wet stone draw unavailable: {ex.Message}");
                return false;
            }
            finally
            {
                device.Textures[1] = previousTexture;
                device.SamplerStates[1] = previousSampler;
            }
        }

        public void Dispose()
        {
            _device.DeviceReset -= OnDeviceReset;
            _effect.Dispose();
        }
    }
}
