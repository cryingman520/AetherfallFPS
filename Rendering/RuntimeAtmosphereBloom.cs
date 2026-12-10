using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AetherfallFPS.Rendering
{
    /// <summary>
    /// Classifies explicitly registered emissive light sources for tailored glow and bloom synthesis.
    /// </summary>
    public enum AtmosphereEmitterKind
    {
        /// <summary>Standard soft spherical glow (plasma orbs, sentinel cores, rune crystals).</summary>
        PointGlow = 0,

        /// <summary>Slow-breathing sanctuary/temple core aura with subtle horizontal light bleed.</summary>
        TempleCore = 1,

        /// <summary>High-energy transient weapon muzzle flash with crisp core and kinetic streak.</summary>
        MuzzleFlash = 2,

        /// <summary>Wide, low-opacity atmospheric mist/basin illumination.</summary>
        MistGlow = 3,

        /// <summary>Horizontal water specular shimmer or sunset reflection strip.</summary>
        SunGlint = 4
    }

    /// <summary>
    /// Per-frame camera, lighting, and quality parameters supplied to <see cref="RuntimeAtmosphereBloom"/>.
    /// </summary>
    public struct AtmosphereFrameParams
    {
        /// <summary>0 = Off (zero draw calls), 1 = Lightweight direct atmosphere, 2 = High (explicit low-res RT bloom + full atmosphere).</summary>
        public int QualityTier;

        /// <summary>Monotonically increasing world simulation time in seconds.</summary>
        public float ElapsedSeconds;

        /// <summary>Optional frame delta time in seconds. If &lt;= 0, derived automatically from <see cref="ElapsedSeconds"/>.</summary>
        public float DeltaSeconds;

        /// <summary>World-space camera eye position.</summary>
        public Vector3 CameraPosition;

        /// <summary>Active 3D camera view matrix.</summary>
        public Matrix View;

        /// <summary>Active 3D camera projection matrix.</summary>
        public Matrix Projection;

        /// <summary>Unit vector pointing FROM the world TOWARD the sun. Defaults to twilight sun direction if zero.</summary>
        public Vector3 ToSunDirection;

        /// <summary>Master intensity multiplier for sun scattering and crepuscular rays (default 1.0).</summary>
        public float SunIntensity;

        /// <summary>Master intensity multiplier for explicit emissive bloom (default 1.0).</summary>
        public float BloomIntensity;

        /// <summary>Master intensity multiplier for horizon and distant valley twilight haze (default 1.0).</summary>
        public float MistIntensity;

        /// <summary>Master intensity multiplier for floating canyon dust motes and aether embers (default 1.0).</summary>
        public float DustIntensity;

        /// <summary>Normalized [0..1] first-person weapon muzzle flash pulse for subtle foreground bounce light.</summary>
        public float MuzzleFlashPulse;

        /// <summary>Optional override: use explicit screen-space coordinates for the sun instead of projecting <see cref="ToSunDirection"/>.</summary>
        public bool UseExplicitSunScreenPos;

        /// <summary>Explicit sun screen position in destination viewport pixels when <see cref="UseExplicitSunScreenPos"/> is true.</summary>
        public Vector2 ExplicitSunScreenPos;

        /// <summary>
        /// Creates a pre-populated parameter set tuned for Aetherfall's Twilight Canyon palette.
        /// </summary>
        public static AtmosphereFrameParams CreateDefault(
            int qualityTier,
            float elapsedSeconds,
            Vector3 cameraPosition,
            Matrix view,
            Matrix projection)
        {
            return new AtmosphereFrameParams
            {
                QualityTier = qualityTier,
                ElapsedSeconds = elapsedSeconds,
                DeltaSeconds = 0f,
                CameraPosition = cameraPosition,
                View = view,
                Projection = projection,
                ToSunDirection = AetherfallRendererAssets.ToSunDirection,
                SunIntensity = 1.0f,
                BloomIntensity = 1.0f,
                MistIntensity = 1.0f,
                DustIntensity = 1.0f,
                MuzzleFlashPulse = 0f,
                UseExplicitSunScreenPos = false,
                ExplicitSunScreenPos = Vector2.Zero
            };
        }
    }

    /// <summary>
    /// Mobile-first runtime procedural atmospheric lighting, twilight scattering, floating dust motes,
    /// and explicit-emitter low-resolution screen-space bloom for FNA / OpenGL ES 3.2 (Adreno 830, 1280x720 60FPS).
    ///
    /// Design notes &amp; FNA shader-free bloom boundary:
    /// - Zero offline PNG/SVG assets, zero file/network I/O, zero custom HLSL shaders required.
    /// - All radial falloff, anamorphic streak, crepuscular ray, wispy horizon mist, and dust bokeh textures are
    ///   generated once on the main graphics thread via Color[] / Texture2D.SetData and cached on the GPU.
    /// - Limitation without a custom HLSL bright-pass threshold shader: this class intentionally does NOT blur the
    ///   full 3D scene RenderTarget (which would wash out twilight contrast and turn the sky milky). Instead,
    ///   QualityTier 2 renders ONLY explicit emissive sources (sun scatter core, temple beacons, plasma orbs,
    ///   muzzle flashes, horizon glint) into a 1/4-resolution RenderTarget2D pair and applies a 5+5 bilinear
    ///   separable multi-tap SpriteBatch blur before premultiplied additive compositing.
    /// - Uses its own dedicated SpriteBatch and restores all GraphicsDevice render states. Callers MUST ensure
    ///   any external SpriteBatch (such as Terraria's Main.spriteBatch) has already called End() before invoking
    ///   <see cref="PrepareBloomPass"/> or <see cref="DrawComposite"/>.
    /// </summary>
    public sealed class RuntimeAtmosphereBloom : IDisposable
    {
        private const int MaxEmitters = 48;
        private const int MaxDustMotes = 42;
        private const int LightweightDustCount = 18;

        private const int RadialTexSize = 128;
        private const int StreakTexWidth = 128;
        private const int StreakTexHeight = 64;
        private const int SunRayTexSize = 128;
        private const int MistTexWidth = 128;
        private const int MistTexHeight = 64;
        private const int DustTexSize = 32;

        // Fractional bilinear tap offsets (in quarter-res texels) & normalized Gaussian weights (sum = 1.0)
        private static readonly float[] BlurTapOffsets = { -2.45f, -1.20f, 0.0f, 1.20f, 2.45f };
        private static readonly float[] BlurTapWeights = { 0.12f, 0.23f, 0.30f, 0.23f, 0.12f };

        // Twilight canyon color palette aligned with AetherfallRendererAssets
        private static readonly Color SunCoreGold = new(255, 232, 178, 255);
        private static readonly Color SunInnerAmber = new(255, 174, 98, 255);
        private static readonly Color SunOuterCoral = new(238, 126, 86, 255);
        private static readonly Color HorizonWarmPeach = new(232, 146, 98, 255);
        private static readonly Color HorizonTwilightPlum = new(118, 78, 122, 255);
        private static readonly Color ValleyDeepMist = new(74, 54, 84, 255);
        private static readonly Color DuskCornerShade = new(20, 14, 28, 255);
        private static readonly Color WarmDustColor = new(255, 224, 164, 255);
        private static readonly Color AetherEmberColor = new(126, 238, 255, 255);
        private static readonly Color MuzzleBounceColor = new(144, 232, 255, 255);

        private struct EmitterRecord
        {
            public bool IsWorldSpace;
            public Vector3 WorldPosition;
            public Vector2 ScreenPosition;
            public Color Color;
            public float Radius;
            public float Intensity;
            public AtmosphereEmitterKind Kind;
            public int? PulseSlot;
            public bool AnamorphicStreak;
        }

        private struct DustMote
        {
            public float NormX;
            public float NormY;
            public float Depth;
            public float DriftX;
            public float DriftY;
            public float BaseSizePx;
            public float Phase;
            public float Speed;
            public float TwinkleRate;
            public bool IsAetherEmber;
        }

        private struct ProjectedSunState
        {
            public bool HasDirection;
            public bool IsInFront;
            public Vector2 ScreenPos;
            public float ViewAlignment;   // Dot(camForward, toSun)
            public float ForwardFactor;   // Smooth [0..1] factor when facing toward sun hemisphere
            public float OffscreenFade;   // Smooth [0..1] fade as sun moves outside frame margin
            public float HorizonNormY;    // Projected horizon Y in [0..1] viewport space
        }

        private readonly EmitterRecord[] _emitters = new EmitterRecord[MaxEmitters];
        private readonly DustMote[] _motes = new DustMote[MaxDustMotes];

        private GraphicsDevice _boundDevice;
        private SpriteBatch _spriteBatch;

        private Texture2D _radialGlowTex;
        private Texture2D _anamorphicStreakTex;
        private Texture2D _sunRayFanTex;
        private Texture2D _horizonMistTex;
        private Texture2D _dustMoteTex;

        private RenderTarget2D _bloomTargetA;
        private RenderTarget2D _bloomTargetB;
        private bool _bloomTargetsAvailable = true;
        private bool _bloomPreparedThisFrame;
        private bool _preparedMaskIsEmpty;

        private BlendState _additiveCompositeBlend;
        private BlendState _additiveMaskBlend;
        private RasterizerState _blurScissor;
        private bool _collectMaskBounds;
        private Rectangle _preparedMaskBounds;
        private float _maskMinX, _maskMinY, _maskMaxX, _maskMaxY;
        private BlendState _softAlphaCompositeBlend;

        private int _emitterCount;
        private bool _hasPrevCameraBasis;
        private Vector3 _prevCamForward;
        private float _prevElapsedSeconds;
        private bool _isDisposed;

        public bool IsInitialized =>
            !_isDisposed &&
            _boundDevice != null &&
            !_boundDevice.IsDisposed &&
            _spriteBatch != null &&
            !_spriteBatch.IsDisposed &&
            _radialGlowTex != null &&
            !_radialGlowTex.IsDisposed;

        public bool IsDisposed => _isDisposed;
        public int ActiveEmitterCount => _emitterCount;
        public int LastDrawCallCount { get; private set; }
        public int BloomTargetWidth => (_bloomTargetA != null && !_bloomTargetA.IsDisposed) ? _bloomTargetA.Width : 0;
        public int BloomTargetHeight => (_bloomTargetA != null && !_bloomTargetA.IsDisposed) ? _bloomTargetA.Height : 0;

        public RuntimeAtmosphereBloom()
        {
            InitializeDustPool();
        }

        /// <summary>
        /// Explicitly initializes GPU textures, blend states, and dedicated SpriteBatch on the main graphics thread.
        /// Calling this ahead of time avoids first-frame texture generation stutter; safe to call repeatedly.
        /// </summary>
        public void Initialize(GraphicsDevice gd)
        {
            if (gd == null || gd.IsDisposed)
                return;

            _isDisposed = false;
            EnsureCoreGpuResources(gd);
        }

        /// <summary>
        /// Resets per-frame explicit emitters and bloom readiness flags. Call once per frame before submitting emitters.
        /// </summary>
        public void BeginFrame()
        {
            _emitterCount = 0;
            _bloomPreparedThisFrame = false;
            LastDrawCallCount = 0;
        }

        /// <summary>
        /// Clears all queued emitters without heap allocation.
        /// </summary>
        public void ClearEmitters()
        {
            _emitterCount = 0;
        }

        /// <summary>
        /// Registers a 3D world-space luminous emitter (temple core, beacon, plasma orb, rune, fire glow)
        /// that will be projected to screen space and fed into the explicit bloom &amp; glow pass.
        /// </summary>
        public void AddWorldEmitter(
            Vector3 worldPosition,
            Color color,
            float worldRadius,
            float intensity = 1.0f,
            AtmosphereEmitterKind kind = AtmosphereEmitterKind.PointGlow,
            bool anamorphicStreak = false)
            => AddWorldEmitterCore(worldPosition, color, worldRadius, intensity, kind, anamorphicStreak, null);

        // Authored lights retain their phase even when visibility compacts the submitted list.
        internal void AddAuthoredPointGlow(Vector3 worldPosition, Color color, float worldRadius, float intensity, int pulseSlot)
            => AddWorldEmitterCore(worldPosition, color, worldRadius, intensity, AtmosphereEmitterKind.PointGlow, false, pulseSlot);

        private void AddWorldEmitterCore(Vector3 worldPosition, Color color, float worldRadius, float intensity,
            AtmosphereEmitterKind kind, bool anamorphicStreak, int? pulseSlot)
        {
            if (_emitterCount >= MaxEmitters || worldRadius <= 0.001f || intensity <= 0.001f)
                return;

            _emitters[_emitterCount++] = new EmitterRecord
            {
                IsWorldSpace = true,
                PulseSlot = pulseSlot,
                WorldPosition = worldPosition,
                ScreenPosition = Vector2.Zero,
                Color = color,
                Radius = worldRadius,
                Intensity = Math.Clamp(intensity, 0f, 3.0f),
                Kind = kind,
                AnamorphicStreak = anamorphicStreak
            };
        }

        /// <summary>
        /// Registers a direct screen-space luminous emitter (HUD-aligned weapon flash, screen glint, etc.).
        /// </summary>
        public void AddScreenEmitter(
            Vector2 screenPosition,
            Color color,
            float radiusPx,
            float intensity = 1.0f,
            AtmosphereEmitterKind kind = AtmosphereEmitterKind.PointGlow,
            bool anamorphicStreak = false)
        {
            if (_emitterCount >= MaxEmitters || radiusPx <= 0.5f || intensity <= 0.001f)
                return;

            _emitters[_emitterCount++] = new EmitterRecord
            {
                IsWorldSpace = false,
                WorldPosition = Vector3.Zero,
                ScreenPosition = screenPosition,
                Color = color,
                Radius = radiusPx,
                Intensity = Math.Clamp(intensity, 0f, 3.0f),
                Kind = kind,
                AnamorphicStreak = anamorphicStreak
            };
        }

        /// <summary>
        /// Projects a 3D world coordinate into 2D screen coordinates within <paramref name="viewportRect"/>.
        /// Returns false when the point lies behind the camera plane.
        /// </summary>
        public static bool TryProjectWorldToScreen(
            Vector3 worldPos,
            in Matrix viewProjection,
            Rectangle viewportRect,
            out Vector2 screenPos,
            out float clipW,
            out float ndcDepth)
        {
            Vector4 clip = Vector4.Transform(new Vector4(worldPos, 1f), viewProjection);
            clipW = clip.W;

            if (clip.W <= 0.05f)
            {
                screenPos = Vector2.Zero;
                ndcDepth = 1f;
                return false;
            }

            float invW = 1f / clip.W;
            float ndcX = clip.X * invW;
            float ndcY = clip.Y * invW;
            ndcDepth = clip.Z * invW;

            screenPos = new Vector2(
                viewportRect.X + (ndcX * 0.5f + 0.5f) * viewportRect.Width,
                viewportRect.Y + (0.5f - ndcY * 0.5f) * viewportRect.Height);

            return true;
        }

        /// <summary>
        /// Prepares the low-resolution explicit emissive bloom buffer (QualityTier 2 only).
        ///
        /// IMPORTANT CALL CONTRACT:
        /// 1. Must be called on the main graphics thread when NO external SpriteBatch is active.
        /// 2. Must NOT be called while a DiscardContents RenderTarget (such as _sceneTarget) is still mid-pass
        ///    and expected to preserve its contents afterward. Call either before binding _sceneTarget or after
        ///    _sceneTarget rendering has finished and RenderTargets have been restored.
        /// </summary>
        public void PrepareBloomPass(GraphicsDevice gd, Rectangle targetViewportRect, in AtmosphereFrameParams frame)
        {
            _bloomPreparedThisFrame = false;

            if (_isDisposed || gd == null || gd.IsDisposed)
                return;

            int quality = Math.Clamp(frame.QualityTier, 0, 2);
            if (quality < 2 || targetViewportRect.Width < 16 || targetViewportRect.Height < 16)
                return;

            if (!EnsureCoreGpuResources(gd))
                return;

            int bloomW = Math.Clamp(targetViewportRect.Width / 4, 64, 512);
            int bloomH = Math.Clamp(targetViewportRect.Height / 4, 64, 512);

            if (!EnsureBloomRenderTargets(gd, bloomW, bloomH))
                return;

            Matrix viewProj = frame.View * frame.Projection;
            ProjectedSunState sun = ComputeSunState(targetViewportRect, in frame, in viewProj);

            float scaleX = (float)bloomW / Math.Max(1, targetViewportRect.Width);
            float scaleY = (float)bloomH / Math.Max(1, targetViewportRect.Height);
            // The 64-texel floor and integer division can give the two axes
            // different pixel densities. A screen-pixel footprint must use both
            // scales or a round light becomes an ellipse after compositing.
            float quarterStepX = 4f * scaleX, quarterStepY = 4f * scaleY;
            float bloomMaster = Math.Clamp(frame.BloomIntensity <= 0f ? 0f : frame.BloomIntensity, 0f, 2.0f);
            float sunMaster = Math.Clamp(frame.SunIntensity, 0f, 2.0f);
            bool hasMaskSun = sun.HasDirection && sunMaster > 0.001f &&
                sun.ForwardFactor > 0.01f && sun.OffscreenFade > 0.01f;
            // When no source can submit a sprite, even binding and clearing the
            // quarter-resolution target is redundant. Keep the logical empty
            // result (never sample a previous frame's mask or use direct fallback).
            // Retain resource validation above, including resize / context loss.
            if (!(bloomMaster > 0.001f) ||
                (!hasMaskSun && !(frame.MuzzleFlashPulse > 0.01f) &&
                 !MayTouchEmitterMask(targetViewportRect, in viewProj, frame.Projection.M22, scaleX, scaleY)))
            {
                _preparedMaskIsEmpty = true;
                _bloomPreparedThisFrame = true;
                return;
            }

            RenderTargetBinding[] prevTargets = gd.GetRenderTargets();
            Viewport prevViewport = gd.Viewport;
            Rectangle prevScissor = gd.ScissorRectangle;
            BlendState prevBlend = gd.BlendState;
            DepthStencilState prevDepth = gd.DepthStencilState;
            RasterizerState prevRaster = gd.RasterizerState;
            SamplerState prevSampler0 = gd.SamplerStates[0];

            int drawCount = 0;

            try
            {
                // Pass 1: Render ONLY explicit glowing sources into quarter-res _bloomTargetA
                gd.SetRenderTarget(_bloomTargetA);
                gd.Viewport = new Viewport(0, 0, bloomW, bloomH);
                gd.ScissorRectangle = new Rectangle(0, 0, bloomW, bloomH);
                gd.Clear(Color.Transparent);

                _spriteBatch.Begin(
                    SpriteSortMode.Deferred,
                    _additiveMaskBlend,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    RasterizerState.CullCounterClockwise,
                    null,
                    Matrix.Identity);

                _maskMinX = _maskMinY = float.PositiveInfinity;
                _maskMaxX = _maskMaxY = float.NegativeInfinity;
                _collectMaskBounds = true;
                try
                {
                    if (bloomMaster > 0.001f)
                    {
                        // 1a. Sun core & narrow horizon scattering peak into bloom mask
                        if (hasMaskSun)
                        {
                            float breath = 0.96f + 0.04f * MathF.Sin(frame.ElapsedSeconds * 0.85f);
                            float sunVis = sun.ForwardFactor * sun.OffscreenFade * sunMaster * bloomMaster * breath;

                            Vector2 sunBloomPos = new(
                                (sun.ScreenPos.X - targetViewportRect.X) * scaleX,
                                (sun.ScreenPos.Y - targetViewportRect.Y) * scaleY);

                            // Tight golden-white sun kernel (elliptically soft along canyon gap)
                            float coreDiam = bloomH * 0.42f;
                            DrawCenteredSprite(
                                _radialGlowTex,
                                sunBloomPos,
                                coreDiam * (scaleX / scaleY) * 1.18f,
                                coreDiam * 0.92f,
                                0f,
                                ScalePremultipliedRgb(SunCoreGold, 0.52f * sunVis));
                            drawCount++;

                            // Soft horizontal horizon light bleed around sun gap
                            DrawCenteredSprite(
                                _anamorphicStreakTex,
                                sunBloomPos,
                                bloomW * 0.62f,
                                bloomH * 0.28f,
                                0f,
                                ScalePremultipliedRgb(SunInnerAmber, 0.34f * sunVis));
                            drawCount++;
                        }

                        // 1b. Explicitly registered world & screen emitters (temple core, beacons, orbs, muzzle flash)
                        drawCount += DrawEmittersToBatch(
                            targetViewportRect,
                            in frame,
                            in viewProj,
                            scaleX,
                            scaleY,
                            bloomMaster,
                            forBloomMask: true);

                        // 1c. Subtle weapon muzzle flash bloom contribution in bottom-right foreground
                        if (frame.MuzzleFlashPulse > 0.01f)
                        {
                            float mp = Math.Clamp(frame.MuzzleFlashPulse, 0f, 1f);
                            float punch = mp * mp * bloomMaster;
                            Vector2 muzzleBloomPos = new(bloomW * 0.72f, bloomH * 0.73f);

                            DrawCenteredSprite(
                                _radialGlowTex,
                                muzzleBloomPos,
                                bloomH * (scaleX / scaleY) * 0.48f,
                                bloomH * 0.42f,
                                0f,
                                ScalePremultipliedRgb(MuzzleBounceColor, 0.44f * punch));
                            drawCount++;

                            DrawCenteredSprite(
                                _anamorphicStreakTex,
                                muzzleBloomPos,
                                bloomW * 0.44f,
                                bloomH * 0.16f,
                                -0.18f,
                                ScalePremultipliedRgb(SunCoreGold, 0.28f * punch));
                            drawCount++;
                        }
                    }
                }
                finally
                {
                    _collectMaskBounds = false;
                    _spriteBatch.End();
                }

                // No source submitted: both additive blur passes would only read
                // transparent black. Keep the high-quality composite semantics
                // (no direct-halo fallback), but do not sample that zero mask.
                _preparedMaskIsEmpty = drawCount == 0;
                if (_preparedMaskIsEmpty)
                {
                    _bloomPreparedThisFrame = true;
                    return;
                }

                // A full clear keeps texels outside the scissor transparent. The original
                // full-size sprites / UVs are untouched; only empty blur fragments are excluded.
                int padX = (int)MathF.Ceiling(MathF.Abs(BlurTapOffsets[0]) * quarterStepX) + 2;
                int padY = (int)MathF.Ceiling(MathF.Abs(BlurTapOffsets[0]) * quarterStepY) + 2;
                var horizontalBounds = BlurWorkRect(bloomW, bloomH, padX, 0);
                var verticalBounds = BlurWorkRect(bloomW, bloomH, padX, padY);
                _preparedMaskBounds = verticalBounds;
                _blurScissor ??= new RasterizerState
                {
                    CullMode = CullMode.CullCounterClockwiseFace,
                    ScissorTestEnable = true
                };

                // Pass 2: Horizontal 5-tap bilinear Gaussian blur (_bloomTargetA -> _bloomTargetB)
                gd.SetRenderTarget(_bloomTargetB);
                gd.Viewport = new Viewport(0, 0, bloomW, bloomH);
                gd.ScissorRectangle = new Rectangle(0, 0, bloomW, bloomH);
                gd.Clear(Color.Transparent);
                gd.ScissorRectangle = horizontalBounds;

                _spriteBatch.Begin(
                    SpriteSortMode.Deferred,
                    _additiveMaskBlend,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    _blurScissor,
                    null,
                    Matrix.Identity);

                try
                {
                    for (int i = 0; i < BlurTapOffsets.Length; i++)
                    {
                        Vector2 pos = new(BlurTapOffsets[i] * quarterStepX, 0f);
                        Color weightCol = ScaleGrayscale(BlurTapWeights[i]);
                        _spriteBatch.Draw(_bloomTargetA, pos, weightCol);
                        drawCount++;
                    }
                }
                finally
                {
                    _spriteBatch.End();
                }

                // Pass 3: Vertical 5-tap bilinear Gaussian blur (_bloomTargetB -> _bloomTargetA)
                gd.SetRenderTarget(_bloomTargetA);
                gd.Viewport = new Viewport(0, 0, bloomW, bloomH);
                gd.ScissorRectangle = new Rectangle(0, 0, bloomW, bloomH);
                gd.Clear(Color.Transparent);
                gd.ScissorRectangle = verticalBounds;

                _spriteBatch.Begin(
                    SpriteSortMode.Deferred,
                    _additiveMaskBlend,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    _blurScissor,
                    null,
                    Matrix.Identity);

                try
                {
                    for (int i = 0; i < BlurTapOffsets.Length; i++)
                    {
                        Vector2 pos = new(0f, BlurTapOffsets[i] * quarterStepY);
                        Color weightCol = ScaleGrayscale(BlurTapWeights[i]);
                        _spriteBatch.Draw(_bloomTargetB, pos, weightCol);
                        drawCount++;
                    }
                }
                finally
                {
                    _spriteBatch.End();
                }

                _bloomPreparedThisFrame = true;
                LastDrawCallCount += drawCount;
            }
            catch
            {
                _bloomPreparedThisFrame = false;
            }
            finally
            {
                if (prevTargets != null && prevTargets.Length > 0)
                    gd.SetRenderTargets(prevTargets);
                else
                    gd.SetRenderTarget(null);

                gd.Viewport = prevViewport;
                gd.ScissorRectangle = prevScissor;
                gd.BlendState = prevBlend;
                gd.DepthStencilState = prevDepth;
                gd.RasterizerState = prevRaster;
                gd.SamplerStates[0] = prevSampler0;
            }
        }

        /// <summary>
        /// Composites runtime atmospheric scattering, horizon twilight mist glow, explicit bloom,
        /// emitter light cores, and floating canyon dust motes directly onto the currently bound target
        /// inside <paramref name="destinationRect"/>.
        ///
        /// IMPORTANT CALL CONTRACT:
        /// - Never changes the active RenderTarget (safe on both backbuffer and RenderTarget2D).
        /// - Must be called when any external SpriteBatch (e.g., Main.spriteBatch) is ENDED.
        /// - QualityTier 0 exits immediately with zero GPU work.
        /// </summary>
        public void DrawComposite(GraphicsDevice gd, Rectangle destinationRect, in AtmosphereFrameParams frame)
        {
            if (_isDisposed || gd == null || gd.IsDisposed)
                return;

            int quality = Math.Clamp(frame.QualityTier, 0, 2);
            if (quality <= 0 || destinationRect.Width < 16 || destinationRect.Height < 16)
                return;

            if (!EnsureCoreGpuResources(gd))
                return;

            Viewport prevViewport = gd.Viewport;
            Rectangle prevScissor = gd.ScissorRectangle;
            BlendState prevBlend = gd.BlendState;
            DepthStencilState prevDepth = gd.DepthStencilState;
            RasterizerState prevRaster = gd.RasterizerState;
            SamplerState prevSampler0 = gd.SamplerStates[0];

            Matrix viewProj = frame.View * frame.Projection;
            ProjectedSunState sun = ComputeSunState(destinationRect, in frame, in viewProj);

            float dt = ResolveDeltaSeconds(in frame);
            UpdateDustMotes(dt, in frame.View);

            float sunMaster = Math.Clamp(frame.SunIntensity, 0f, 2.0f);
            float bloomMaster = Math.Clamp(frame.BloomIntensity, 0f, 2.0f);
            float mistMaster = Math.Clamp(frame.MistIntensity, 0f, 2.0f);
            float dustMaster = Math.Clamp(frame.DustIntensity, 0f, 2.0f);
            bool isHigh = quality >= 2;
            bool usePreparedBloom = isHigh &&
                                    _bloomPreparedThisFrame &&
                                    _bloomTargetA != null &&
                                    !_bloomTargetA.IsDisposed &&
                                    !_bloomTargetA.IsContentLost;

            int drawCount = 0;

            try
            {
                // Layer 1: Soft alpha-blended twilight canyon depth mist & subtle cinematic edge framing
                if (mistMaster > 0.001f)
                {
                    _spriteBatch.Begin(
                        SpriteSortMode.Deferred,
                        _softAlphaCompositeBlend,
                        SamplerState.LinearClamp,
                        DepthStencilState.None,
                        RasterizerState.CullCounterClockwise,
                        null,
                        Matrix.Identity);

                    try
                    {
                        drawCount += DrawHorizonMistAndFraming(destinationRect, in frame, in sun, mistMaster, isHigh);
                    }
                    finally
                    {
                        _spriteBatch.End();
                    }
                }

                // Layer 2: Premultiplied additive light synthesis. Keep the original
                // full-size sprites/UVs, but avoid sampling transparent black twice
                // across the entire scene when the prepared mask is spatially sparse.
                bool hasBloom = usePreparedBloom && !_preparedMaskIsEmpty && bloomMaster > 0.001f;
                Rectangle expandedRect = default, clip = default;
                bool clipBloom = false;
                if (hasBloom)
                {
                    int padX = Math.Max(4, destinationRect.Width / 48);
                    int padY = Math.Max(3, destinationRect.Height / 48);
                    expandedRect = new Rectangle(destinationRect.X - padX, destinationRect.Y - padY,
                        destinationRect.Width + padX * 2, destinationRect.Height + padY * 2);
                    clipBloom = TryGetCompositeClip(prevViewport, destinationRect, expandedRect, out clip);
                }
                if (clipBloom)
                {
                    gd.ScissorRectangle = clip;
                    _spriteBatch.Begin(SpriteSortMode.Deferred, _additiveCompositeBlend, SamplerState.LinearClamp,
                        DepthStencilState.None, _blurScissor, null, Matrix.Identity);
                    try { DrawMaskPair(); }
                    finally { _spriteBatch.End(); }
                }

                void DrawMaskPair()
                {
                    float strength = Math.Clamp(0.88f * bloomMaster, 0f, 1.35f);
                    _spriteBatch.Draw(_bloomTargetA, destinationRect, ScaleGrayscale(strength));
                    _spriteBatch.Draw(_bloomTargetA, expandedRect, ScaleGrayscale(0.32f * strength));
                    drawCount += 2;
                }

                _spriteBatch.Begin(
                    SpriteSortMode.Deferred,
                    _additiveCompositeBlend,
                    SamplerState.LinearClamp,
                    DepthStencilState.None,
                    RasterizerState.CullCounterClockwise,
                    null,
                    Matrix.Identity);

                try
                {
                    if (hasBloom && !clipBloom) DrawMaskPair();

                    // 2b. Procedural twilight sun scattering, crepuscular shafts & warm horizon airglow
                    if (sun.HasDirection && sunMaster > 0.001f)
                    {
                        drawCount += DrawSunAtmosphericScattering(destinationRect, in frame, in sun, sunMaster, isHigh);
                    }

                    // 2c. Explicit emitter crisp inner cores (and direct lightweight halo fallback if RT bloom wasn't used)
                    if (_emitterCount > 0 && bloomMaster > 0.001f)
                    {
                        drawCount += DrawEmittersToBatch(
                            destinationRect,
                            in frame,
                            in viewProj,
                            scaleX: 1f,
                            scaleY: 1f,
                            bloomMaster: bloomMaster,
                            forBloomMask: !usePreparedBloom);
                    }

                    // 2d. Foreground weapon muzzle flash soft air-bounce (when not already covered or as crisp inner highlight)
                    if (frame.MuzzleFlashPulse > 0.01f)
                    {
                        float mp = Math.Clamp(frame.MuzzleFlashPulse, 0f, 1f);
                        float punch = mp * mp;
                        Vector2 muzzlePos = new(
                            destinationRect.X + destinationRect.Width * 0.72f,
                            destinationRect.Y + destinationRect.Height * 0.73f);

                        float haloScale = usePreparedBloom ? 0.20f : 0.34f;
                        DrawCenteredSprite(
                            _radialGlowTex,
                            muzzlePos,
                            destinationRect.Height * 0.36f,
                            destinationRect.Height * 0.30f,
                            0f,
                            ScalePremultipliedRgb(MuzzleBounceColor, haloScale * punch));
                        drawCount++;
                    }

                    // 2e. Floating sunlit canyon dust motes & subtle rising cyan aether embers
                    if (dustMaster > 0.001f)
                    {
                        int moteCount = isHigh ? MaxDustMotes : LightweightDustCount;
                        drawCount += DrawDustMotes(destinationRect, in frame, in sun, dustMaster, moteCount);
                    }
                }
                finally
                {
                    _spriteBatch.End();
                }

                LastDrawCallCount += drawCount;
            }
            catch
            {
                // Fail gracefully without breaking Terraria UI or 3D scene presentation.
            }
            finally
            {
                gd.Viewport = prevViewport;
                gd.ScissorRectangle = prevScissor;
                gd.BlendState = prevBlend;
                gd.DepthStencilState = prevDepth;
                gd.RasterizerState = prevRaster;
                gd.SamplerStates[0] = prevSampler0;
            }
        }

        private int DrawHorizonMistAndFraming(
            Rectangle dest,
            in AtmosphereFrameParams frame,
            in ProjectedSunState sun,
            float mistMaster,
            bool isHigh)
        {
            int draws = 0;
            float t = frame.ElapsedSeconds;
            float horizonY = dest.Y + Math.Clamp(sun.HorizonNormY, -0.15f, 1.15f) * dest.Height;

            // Slow horizontal drift of distant valley twilight mist
            float drift1 = MathF.Sin(t * 0.17f) * dest.Width * 0.045f;
            float drift2 = MathF.Cos(t * 0.11f + 1.3f) * dest.Width * 0.06f;

            // Deep valley dusk veil hovering slightly below the horizon line
            float valleyBandH = dest.Height * (isHigh ? 0.36f : 0.28f);
            float valleyAlpha = (isHigh ? 0.14f : 0.10f) * mistMaster;
            DrawCenteredSprite(
                _horizonMistTex,
                new Vector2(dest.X + dest.Width * 0.50f + drift1, horizonY + dest.Height * 0.04f),
                dest.Width * 1.28f,
                valleyBandH,
                0f,
                ScalePremultipliedAlpha(ValleyDeepMist, valleyAlpha));
            draws++;

            if (isHigh)
            {
                // Secondary tinted mist ribbon shifting warm-peach near sun direction and plum away from sun
                float warmBias = Math.Clamp(sun.ForwardFactor, 0f, 1f);
                Color mistTint = Color.Lerp(HorizonTwilightPlum, HorizonWarmPeach, warmBias * 0.55f);
                float ribbonAlpha = (0.08f + 0.05f * warmBias) * mistMaster;

                DrawCenteredSprite(
                    _horizonMistTex,
                    new Vector2(dest.X + dest.Width * 0.50f + drift2, horizonY - dest.Height * 0.01f),
                    dest.Width * 1.35f,
                    dest.Height * 0.24f,
                    0f,
                    ScalePremultipliedAlpha(mistTint, ribbonAlpha));
                draws++;
            }

            // Ultra-soft cinematic twilight edge framing at top & bottom (replaces harsh flat bars)
            float edgeAlpha = (isHigh ? 0.18f : 0.12f) * mistMaster;
            DrawCenteredSprite(
                _horizonMistTex,
                new Vector2(dest.X + dest.Width * 0.5f, dest.Y + dest.Height * 0.02f),
                dest.Width * 1.35f,
                dest.Height * 0.18f,
                0f,
                ScalePremultipliedAlpha(DuskCornerShade, edgeAlpha));
            draws++;

            DrawCenteredSprite(
                _horizonMistTex,
                new Vector2(dest.X + dest.Width * 0.5f, dest.Y + dest.Height * 0.98f),
                dest.Width * 1.35f,
                dest.Height * 0.16f,
                0f,
                ScalePremultipliedAlpha(DuskCornerShade, edgeAlpha * 0.85f));
            draws++;

            return draws;
        }

        private int DrawSunAtmosphericScattering(
            Rectangle dest,
            in AtmosphereFrameParams frame,
            in ProjectedSunState sun,
            float sunMaster,
            bool isHigh)
        {
            int draws = 0;
            float t = frame.ElapsedSeconds;
            float breath = 0.94f + 0.06f * MathF.Sin(t * 0.75f);

            // 1. Directional horizon airglow wash (present gently even when sun is slightly off-edge)
            if (sun.ForwardFactor > 0.01f)
            {
                float clampedSunX = Math.Clamp(sun.ScreenPos.X, dest.X - dest.Width * 0.20f, dest.X + dest.Width * 1.20f);
                float clampedSunY = Math.Clamp(sun.ScreenPos.Y, dest.Y - dest.Height * 0.18f, dest.Y + dest.Height * 0.85f);

                // Wide, restrained elliptical twilight scatter along the canyon gap (never a harsh circle)
                float broadIntensity = (isHigh ? 0.19f : 0.15f) * sun.ForwardFactor * sun.OffscreenFade * sunMaster * breath;
                if (broadIntensity > 0.004f)
                {
                    DrawCenteredSprite(
                        _radialGlowTex,
                        new Vector2(clampedSunX, clampedSunY),
                        dest.Width * 0.82f,
                        dest.Height * 0.54f,
                        0f,
                        ScalePremultipliedRgb(SunOuterCoral, broadIntensity));
                    draws++;
                }

                // 2. Soft rotating crepuscular sunbeams (High quality, smoothly gated by forward alignment)
                float rayGate = SmoothStep(0.32f, 0.92f, sun.ViewAlignment) * sun.OffscreenFade;
                if (isHigh && rayGate > 0.01f)
                {
                    float rayIntensity = 0.16f * rayGate * sunMaster * breath;
                    float rayRot = MathF.Sin(t * 0.12f) * 0.07f;
                    float raySize = dest.Height * 1.12f;

                    DrawCenteredSprite(
                        _sunRayFanTex,
                        sun.ScreenPos,
                        raySize * 1.18f,
                        raySize * 0.95f,
                        rayRot,
                        ScalePremultipliedRgb(SunInnerAmber, rayIntensity));
                    draws++;

                    // Secondary counter-drifting subtle warm shaft layer for organic depth
                    DrawCenteredSprite(
                        _sunRayFanTex,
                        sun.ScreenPos,
                        raySize * 0.88f,
                        raySize * 0.78f,
                        -rayRot * 1.35f + 0.52f,
                        ScalePremultipliedRgb(SunCoreGold, rayIntensity * 0.55f));
                    draws++;
                }

                // 3. Delicate horizontal twilight anamorphic streak & crisp sun core
                float coreGate = SmoothStep(0.45f, 0.96f, sun.ViewAlignment) * sun.OffscreenFade;
                if (coreGate > 0.01f)
                {
                    float streakStrength = (isHigh ? 0.15f : 0.11f) * coreGate * sunMaster * breath;
                    DrawCenteredSprite(
                        _anamorphicStreakTex,
                        sun.ScreenPos,
                        dest.Width * 0.54f,
                        dest.Height * 0.16f,
                        0f,
                        ScalePremultipliedRgb(SunInnerAmber, streakStrength));
                    draws++;

                }
            }

            return draws;
        }

        private int DrawEmittersToBatch(
            Rectangle viewportRect,
            in AtmosphereFrameParams frame,
            in Matrix viewProj,
            float scaleX,
            float scaleY,
            float bloomMaster,
            bool forBloomMask)
        {
            int draws = 0;
            float t = frame.ElapsedSeconds;
            float projScaleY = MathF.Abs(frame.Projection.M22);
            if (projScaleY < 0.1f)
                projScaleY = 1.37f;

            float halfViewportH = viewportRect.Height * 0.5f;
            float marginX = viewportRect.Width * 0.28f;
            float marginY = viewportRect.Height * 0.28f;

            for (int i = 0; i < _emitterCount; i++)
            {
                ref readonly EmitterRecord em = ref _emitters[i];
                Vector2 screenPos;
                float radiusPx;
                float distFade = 1f;

                if (em.IsWorldSpace)
                {
                    if (!TryProjectWorldToScreen(em.WorldPosition, in viewProj, viewportRect, out screenPos, out float clipW, out _))
                        continue;

                    if (screenPos.X < viewportRect.X - marginX || screenPos.X > viewportRect.Right + marginX ||
                        screenPos.Y < viewportRect.Y - marginY || screenPos.Y > viewportRect.Bottom + marginY)
                    {
                        continue;
                    }

                    radiusPx = (em.Radius * projScaleY / MathF.Max(0.45f, clipW)) * halfViewportH;
                    // Gentle distance atmospheric attenuation matching world fog (~58..225)
                    distFade = 1f - SmoothStep(95f, 260f, clipW) * 0.55f;
                }
                else
                {
                    screenPos = em.ScreenPosition;
                    radiusPx = em.Radius;
                }

                // Prevent gigantic screen-blinding circles when walking close to an emitter
                float maxRadiusPx = em.Kind == AtmosphereEmitterKind.MistGlow
                    ? viewportRect.Height * 0.42f
                    : viewportRect.Height * 0.24f;
                radiusPx = Math.Clamp(radiusPx, 3f, maxRadiusPx);

                int phaseSlot = em.PulseSlot ?? i;
                float pulse = em.Kind switch
                {
                    AtmosphereEmitterKind.TempleCore => 0.90f + 0.10f * MathF.Sin(t * 2.1f + phaseSlot * 1.17f),
                    AtmosphereEmitterKind.SunGlint => 0.86f + 0.14f * MathF.Sin(t * 3.2f + phaseSlot * 2.03f),
                    AtmosphereEmitterKind.MistGlow => 0.94f + 0.06f * MathF.Sin(t * 0.65f + phaseSlot * 0.83f),
                    _ => 0.96f + 0.04f * MathF.Sin(t * 4.0f + phaseSlot * 1.71f)
                };

                float strength = em.Intensity * distFade * pulse * bloomMaster;
                if (strength <= 0.005f)
                    continue;

                Vector2 drawPos = forBloomMask
                    ? new Vector2((screenPos.X - viewportRect.X) * scaleX, (screenPos.Y - viewportRect.Y) * scaleY)
                    : screenPos;
                float drawRadiusX = radiusPx * scaleX;
                float drawRadiusY = radiusPx * scaleY;

                if (forBloomMask)
                {
                    // Wider energy deposition for bloom RT or Tier-1 direct halo
                    float haloFactor = em.Kind == AtmosphereEmitterKind.MistGlow ? 3.2f : 2.6f;
                    float haloAlpha = em.Kind switch
                    {
                        AtmosphereEmitterKind.MistGlow => 0.22f,
                        AtmosphereEmitterKind.TempleCore => 0.52f,
                        AtmosphereEmitterKind.MuzzleFlash => 0.62f,
                        AtmosphereEmitterKind.SunGlint => 0.34f,
                        _ => 0.44f
                    };

                    float aspectW = em.Kind == AtmosphereEmitterKind.SunGlint ? 2.4f :
                                    em.Kind == AtmosphereEmitterKind.MistGlow ? 1.8f : 1.0f;
                    float aspectH = em.Kind == AtmosphereEmitterKind.SunGlint ? 0.45f :
                                    em.Kind == AtmosphereEmitterKind.MistGlow ? 0.72f : 1.0f;

                    DrawCenteredSprite(
                        em.Kind == AtmosphereEmitterKind.SunGlint ? _anamorphicStreakTex : _radialGlowTex,
                        drawPos,
                        drawRadiusX * haloFactor * aspectW,
                        drawRadiusY * haloFactor * aspectH,
                        0f,
                        ScalePremultipliedRgb(em.Color, haloAlpha * strength));
                    draws++;

                    if (em.AnamorphicStreak || em.Kind == AtmosphereEmitterKind.TempleCore || em.Kind == AtmosphereEmitterKind.MuzzleFlash)
                    {
                        DrawCenteredSprite(
                            _anamorphicStreakTex,
                            drawPos,
                            drawRadiusX * 4.4f,
                            drawRadiusY * 1.15f,
                            0f,
                            ScalePremultipliedRgb(em.Color, 0.34f * strength));
                        draws++;
                    }
                }
                else
                {
                    // Crisp inner highlight core layered over the blurred bloom aura
                    float coreDiam = radiusPx * (em.Kind == AtmosphereEmitterKind.MistGlow ? 2.2f : 1.15f);
                    float coreAlpha = em.Kind switch
                    {
                        AtmosphereEmitterKind.MistGlow => 0.10f,
                        AtmosphereEmitterKind.TempleCore => 0.30f,
                        AtmosphereEmitterKind.MuzzleFlash => 0.48f,
                        AtmosphereEmitterKind.SunGlint => 0.22f,
                        _ => 0.26f
                    };

                    Color coreTint = Color.Lerp(em.Color, Color.White, em.Kind == AtmosphereEmitterKind.MistGlow ? 0.05f : 0.38f);
                    DrawCenteredSprite(
                        em.Kind == AtmosphereEmitterKind.SunGlint ? _anamorphicStreakTex : _radialGlowTex,
                        drawPos,
                        em.Kind == AtmosphereEmitterKind.SunGlint ? coreDiam * 2.2f : coreDiam,
                        em.Kind == AtmosphereEmitterKind.SunGlint ? coreDiam * 0.55f : coreDiam,
                        0f,
                        ScalePremultipliedRgb(coreTint, coreAlpha * strength));
                    draws++;
                }
            }

            return draws;
        }

        private int DrawDustMotes(
            Rectangle dest,
            in AtmosphereFrameParams frame,
            in ProjectedSunState sun,
            float dustMaster,
            int count)
        {
            int draws = 0;
            float t = frame.ElapsedSeconds;
            float centerX = dest.X + dest.Width * 0.5f;
            float centerY = dest.Y + dest.Height * 0.5f;
            float crosshairClearRadius = Math.Min(dest.Width, dest.Height) * 0.14f;
            float scaleRef = dest.Height / 720f;
            int clampedCount = Math.Clamp(count, 0, MaxDustMotes);

            for (int i = 0; i < clampedCount; i++)
            {
                ref readonly DustMote m = ref _motes[i];
                float px = dest.X + m.NormX * dest.Width;
                float py = dest.Y + m.NormY * dest.Height;

                // Softly fade dust motes out near the center FPS crosshair so aiming stays crystal clear
                float dxCenter = px - centerX;
                float dyCenter = py - centerY;
                float distCenter = MathF.Sqrt(dxCenter * dxCenter + dyCenter * dyCenter);
                float aimClearFade = SmoothStep(crosshairClearRadius * 0.45f, crosshairClearRadius * 1.25f, distCenter);
                if (aimClearFade <= 0.02f)
                    continue;

                // Smooth life-cycle pulse & edge margin fade
                float edgeX = MathF.Min(m.NormX, 1f - m.NormX);
                float edgeY = MathF.Min(m.NormY, 1f - m.NormY);
                float edgeFade = SmoothStep(0.01f, 0.09f, MathF.Min(edgeX, edgeY));
                float shimmer = 0.55f + 0.45f * MathF.Sin(t * m.TwinkleRate + m.Phase);

                // Sunlit dust motes brighten subtly when near the sunset side of the view
                float sunBoost = 1.0f;
                if (!m.IsAetherEmber && sun.ForwardFactor > 0.05f)
                {
                    float sunDx = (px - sun.ScreenPos.X) / Math.Max(1f, dest.Width);
                    float sunDy = (py - sun.ScreenPos.Y) / Math.Max(1f, dest.Height);
                    float sunDist = MathF.Sqrt(sunDx * sunDx + sunDy * sunDy);
                    sunBoost = 1.0f + (1f - SmoothStep(0.08f, 0.72f, sunDist)) * 0.65f * sun.ForwardFactor;
                }

                float baseAlpha = m.IsAetherEmber ? 0.34f : 0.26f;
                float alpha = baseAlpha * (0.45f + 0.55f * m.Depth) * shimmer * edgeFade * aimClearFade * sunBoost * dustMaster;
                if (alpha <= 0.012f)
                    continue;

                float sizePx = m.BaseSizePx * (0.65f + 0.55f * m.Depth) * scaleRef;
                Color moteColor = m.IsAetherEmber ? AetherEmberColor : WarmDustColor;

                DrawCenteredSprite(
                    _dustMoteTex,
                    new Vector2(px, py),
                    sizePx,
                    sizePx,
                    0f,
                    ScalePremultipliedRgb(moteColor, alpha));
                draws++;
            }

            return draws;
        }

        private ProjectedSunState ComputeSunState(Rectangle dest, in AtmosphereFrameParams frame, in Matrix viewProj)
        {
            var state = new ProjectedSunState();

            Vector3 sunDir = frame.ToSunDirection;
            if (sunDir.LengthSquared() < 1e-5f)
                sunDir = AetherfallRendererAssets.ToSunDirection;
            else
                sunDir = Vector3.Normalize(sunDir);

            // Extract world-space camera basis from XNA/FNA View matrix
            Vector3 camForward = new(-frame.View.M13, -frame.View.M23, -frame.View.M33);
            if (camForward.LengthSquared() < 1e-5f)
                camForward = Vector3.Forward;
            else
                camForward = Vector3.Normalize(camForward);

            // Project horizontal forward direction to obtain dynamic pitch-tracked horizon Y
            Vector3 flatFwd = new(camForward.X, 0f, camForward.Z);
            if (flatFwd.LengthSquared() < 1e-5f)
                flatFwd = Vector3.Forward;
            else
                flatFwd = Vector3.Normalize(flatFwd);

            if (TryProjectWorldToScreen(frame.CameraPosition + flatFwd * 240f, in viewProj, dest, out Vector2 horizonPt, out _, out _))
            {
                state.HorizonNormY = (horizonPt.Y - dest.Y) / Math.Max(1f, dest.Height);
            }
            else
            {
                // Looking nearly straight up or down
                state.HorizonNormY = camForward.Y > 0f ? 1.15f : -0.15f;
            }

            state.HasDirection = true;
            state.ViewAlignment = Vector3.Dot(camForward, sunDir);
            state.ForwardFactor = SmoothStep(-0.10f, 0.78f, state.ViewAlignment);

            if (frame.UseExplicitSunScreenPos)
            {
                state.IsInFront = true;
                state.ScreenPos = frame.ExplicitSunScreenPos;
                state.ViewAlignment = MathF.Max(state.ViewAlignment, 0.85f);
                state.ForwardFactor = 1.0f;
                state.OffscreenFade = ComputeOffscreenFade(state.ScreenPos, dest);
                return state;
            }

            Vector3 farSunWorld = frame.CameraPosition + sunDir * 520f;
            if (TryProjectWorldToScreen(farSunWorld, in viewProj, dest, out Vector2 projectedSun, out _, out _))
            {
                state.IsInFront = true;
                state.ScreenPos = projectedSun;
                state.OffscreenFade = ComputeOffscreenFade(projectedSun, dest);
            }
            else
            {
                state.IsInFront = false;
                state.ScreenPos = new Vector2(dest.X + dest.Width * 0.5f, dest.Y + dest.Height * 0.5f);
                state.OffscreenFade = 0f;
            }

            return state;
        }

        private static float ComputeOffscreenFade(Vector2 pos, Rectangle dest)
        {
            float nx = (pos.X - dest.X) / Math.Max(1f, dest.Width);
            float ny = (pos.Y - dest.Y) / Math.Max(1f, dest.Height);

            float overX = nx < 0f ? -nx : (nx > 1f ? nx - 1f : 0f);
            float overY = ny < 0f ? -ny : (ny > 1f ? ny - 1f : 0f);
            float over = MathF.Sqrt(overX * overX + overY * overY);

            return 1f - SmoothStep(0.02f, 0.62f, over);
        }

        private float ResolveDeltaSeconds(in AtmosphereFrameParams frame)
        {
            float dt;
            if (frame.DeltaSeconds > 0f)
            {
                dt = frame.DeltaSeconds;
            }
            else
            {
                dt = frame.ElapsedSeconds - _prevElapsedSeconds;
                if (dt < 0f || dt > 0.25f)
                    dt = 1f / 60f;
            }

            _prevElapsedSeconds = frame.ElapsedSeconds;
            return Math.Clamp(dt, 0.001f, 0.05f);
        }

        private void UpdateDustMotes(float dt, in Matrix view)
        {
            Vector3 camRight = new(view.M11, view.M21, view.M31);
            Vector3 camUp = new(view.M12, view.M22, view.M32);
            Vector3 camForward = new(-view.M13, -view.M23, -view.M33);

            if (camForward.LengthSquared() > 1e-5f)
                camForward = Vector3.Normalize(camForward);
            if (camRight.LengthSquared() > 1e-5f)
                camRight = Vector3.Normalize(camRight);
            if (camUp.LengthSquared() > 1e-5f)
                camUp = Vector3.Normalize(camUp);

            float parallaxX = 0f;
            float parallaxY = 0f;

            if (_hasPrevCameraBasis)
            {
                Vector3 fwdDelta = camForward - _prevCamForward;
                // Camera turning right shifts floating particles smoothly left across the viewport
                parallaxX = -Math.Clamp(Vector3.Dot(fwdDelta, camRight), -0.22f, 0.22f) * 0.72f;
                parallaxY = Math.Clamp(Vector3.Dot(fwdDelta, camUp), -0.22f, 0.22f) * 0.95f;
            }

            _prevCamForward = camForward;
            _hasPrevCameraBasis = true;

            for (int i = 0; i < MaxDustMotes; i++)
            {
                ref DustMote m = ref _motes[i];
                float depthWeight = 0.38f + 0.62f * m.Depth;

                float swirlX = MathF.Sin(m.Phase + _prevElapsedSeconds * m.Speed) * 0.011f;
                m.NormX += (m.DriftX + swirlX) * dt + parallaxX * depthWeight;
                m.NormY += m.DriftY * dt + parallaxY * depthWeight;

                m.NormX -= MathF.Floor(m.NormX);
                m.NormY -= MathF.Floor(m.NormY);
            }
        }

        private void InitializeDustPool()
        {
            for (int i = 0; i < MaxDustMotes; i++)
            {
                float h0 = Hash01(i * 7 + 11);
                float h1 = Hash01(i * 13 + 29);
                float h2 = Hash01(i * 17 + 47);
                float h3 = Hash01(i * 23 + 71);
                float h4 = Hash01(i * 31 + 97);

                bool isEmber = (i % 4) == 0;
                _motes[i] = new DustMote
                {
                    NormX = h0,
                    NormY = h1,
                    Depth = 0.20f + h2 * 0.80f,
                    DriftX = isEmber ? (h3 - 0.5f) * 0.016f : 0.008f + h3 * 0.016f,
                    DriftY = isEmber ? -(0.020f + h4 * 0.022f) : -(0.005f + h4 * 0.010f),
                    BaseSizePx = isEmber ? (4.5f + h2 * 4.5f) : (3.5f + h2 * 5.0f),
                    Phase = h4 * MathF.Tau,
                    Speed = 0.55f + h3 * 0.95f,
                    TwinkleRate = isEmber ? (1.9f + h2 * 1.8f) : (0.9f + h3 * 1.3f),
                    IsAetherEmber = isEmber
                };
            }
        }

        private bool EnsureCoreGpuResources(GraphicsDevice gd)
        {
            if (gd == null || gd.IsDisposed)
                return false;

            if (_boundDevice != null && _boundDevice != gd)
            {
                ReleaseGpuResourcesOnly();
            }

            _boundDevice = gd;

            if (_spriteBatch == null || _spriteBatch.IsDisposed)
            {
                _spriteBatch = new SpriteBatch(gd);
            }

            if (_additiveCompositeBlend == null || _additiveCompositeBlend.IsDisposed)
            {
                _additiveCompositeBlend = new BlendState
                {
                    ColorSourceBlend = Blend.One,
                    ColorDestinationBlend = Blend.One,
                    ColorBlendFunction = BlendFunction.Add,
                    AlphaSourceBlend = Blend.Zero,
                    AlphaDestinationBlend = Blend.One,
                    AlphaBlendFunction = BlendFunction.Add
                };
            }

            if (_additiveMaskBlend == null || _additiveMaskBlend.IsDisposed)
            {
                _additiveMaskBlend = new BlendState
                {
                    ColorSourceBlend = Blend.One,
                    ColorDestinationBlend = Blend.One,
                    ColorBlendFunction = BlendFunction.Add,
                    AlphaSourceBlend = Blend.One,
                    AlphaDestinationBlend = Blend.One,
                    AlphaBlendFunction = BlendFunction.Add
                };
            }

            if (_softAlphaCompositeBlend == null || _softAlphaCompositeBlend.IsDisposed)
            {
                _softAlphaCompositeBlend = new BlendState
                {
                    ColorSourceBlend = Blend.One,
                    ColorDestinationBlend = Blend.InverseSourceAlpha,
                    ColorBlendFunction = BlendFunction.Add,
                    AlphaSourceBlend = Blend.Zero,
                    AlphaDestinationBlend = Blend.One,
                    AlphaBlendFunction = BlendFunction.Add
                };
            }

            bool needTextures =
                _radialGlowTex == null || _radialGlowTex.IsDisposed ||
                _anamorphicStreakTex == null || _anamorphicStreakTex.IsDisposed ||
                _sunRayFanTex == null || _sunRayFanTex.IsDisposed ||
                _horizonMistTex == null || _horizonMistTex.IsDisposed ||
                _dustMoteTex == null || _dustMoteTex.IsDisposed;

            if (needTextures)
            {
                BuildProceduralTextures(gd);
            }

            return _radialGlowTex != null && !_radialGlowTex.IsDisposed;
        }

        private bool EnsureBloomRenderTargets(GraphicsDevice gd, int width, int height)
        {
            if (!_bloomTargetsAvailable)
                return false;

            bool needA = _bloomTargetA == null || _bloomTargetA.IsDisposed || _bloomTargetA.IsContentLost ||
                         _bloomTargetA.Width != width || _bloomTargetA.Height != height;
            bool needB = _bloomTargetB == null || _bloomTargetB.IsDisposed || _bloomTargetB.IsContentLost ||
                         _bloomTargetB.Width != width || _bloomTargetB.Height != height;

            if (!needA && !needB)
                return true;

            SafeDispose(ref _bloomTargetA);
            SafeDispose(ref _bloomTargetB);

            try
            {
                _bloomTargetA = new RenderTarget2D(
                    gd,
                    width,
                    height,
                    mipMap: false,
                    preferredFormat: SurfaceFormat.Color,
                    preferredDepthFormat: DepthFormat.None,
                    preferredMultiSampleCount: 0,
                    usage: RenderTargetUsage.DiscardContents);

                _bloomTargetB = new RenderTarget2D(
                    gd,
                    width,
                    height,
                    mipMap: false,
                    preferredFormat: SurfaceFormat.Color,
                    preferredDepthFormat: DepthFormat.None,
                    preferredMultiSampleCount: 0,
                    usage: RenderTargetUsage.DiscardContents);

                return true;
            }
            catch
            {
                SafeDispose(ref _bloomTargetA);
                SafeDispose(ref _bloomTargetB);
                _bloomTargetsAvailable = false;
                return false;
            }
        }

        private void BuildProceduralTextures(GraphicsDevice gd)
        {
            SafeDispose(ref _radialGlowTex);
            SafeDispose(ref _anamorphicStreakTex);
            SafeDispose(ref _sunRayFanTex);
            SafeDispose(ref _horizonMistTex);
            SafeDispose(ref _dustMoteTex);

            _radialGlowTex = CreateRadialSoftGlowTexture(gd, RadialTexSize);
            _anamorphicStreakTex = CreateAnamorphicStreakTexture(gd, StreakTexWidth, StreakTexHeight);
            _sunRayFanTex = CreateSunRayFanTexture(gd, SunRayTexSize);
            _horizonMistTex = CreateHorizonMistTexture(gd, MistTexWidth, MistTexHeight);
            _dustMoteTex = CreateDustMoteTexture(gd, DustTexSize);
        }

        private static Texture2D CreateRadialSoftGlowTexture(GraphicsDevice gd, int size)
        {
            var tex = new Texture2D(gd, size, size, false, SurfaceFormat.Color);
            var pixels = new Color[size * size];
            float invHalf = 2f / (size - 1);

            for (int y = 0; y < size; y++)
            {
                float ny = y * invHalf - 1f;
                // Swapping X/Y swaps only the two summands of r². Evaluate the
                // expensive radial envelope once per pair, but dither the two
                // texels at their actual locations (the Bayer pattern is asymmetric).
                for (int x = 0; x <= y; x++)
                {
                    float nx = x * invHalf - 1f;
                    float r = MathF.Sqrt(nx * nx + ny * ny);

                    float val = 0f;
                    if (r < 1f)
                    {
                        // Smooth dual-lobe atmospheric scatter profile: tight Gaussian core + soft cubic outer halo
                        float edgeWindow = 1f - SmoothStep(0.68f, 1.0f, r);
                        float core = MathF.Exp(-r * r * 11.5f) * 0.62f;
                        float halo = MathF.Pow(1f - r, 2.85f) * 0.38f;
                        val = (core + halo) * edgeWindow;
                    }

                    byte b = ToByte(ApplySubtleDither(val, x, y));
                    pixels[y * size + x] = new Color(b, b, b, b);
                    if (x != y)
                    {
                        byte t = ToByte(ApplySubtleDither(val, y, x));
                        pixels[x * size + y] = new Color(t, t, t, t);
                    }
                }
            }

            tex.SetData(pixels);
            return tex;
        }

        private static Texture2D CreateAnamorphicStreakTexture(GraphicsDevice gd, int width, int height)
        {
            var tex = new Texture2D(gd, width, height, false, SurfaceFormat.Color);
            var pixels = new Color[width * height];
            float invHalfW = 2f / (width - 1);
            float invHalfH = 2f / (height - 1);

            for (int y = 0; y < height; y++)
            {
                float ny = y * invHalfH - 1f;
                float ay = MathF.Abs(ny);
                float vertCore = MathF.Exp(-ny * ny * 16.0f);
                float vertSoft = MathF.Pow(MathF.Max(0f, 1f - ay), 2.6f);
                float vertFade = 1f - SmoothStep(0.70f, 1.0f, ay);

                for (int x = 0; x < width; x++)
                {
                    float nx = x * invHalfW - 1f;
                    float ax = MathF.Abs(nx);

                    float val = 0f;
                    if (ax < 1f && ay < 1f)
                    {
                        float horizFade = 1f - SmoothStep(0.65f, 1.0f, ax);
                        float horiz = MathF.Exp(-nx * nx * 4.4f);
                        float pinCore = MathF.Exp(-(nx * nx * 18.0f + ny * ny * 20.0f)) * 0.35f;
                        val = ((horiz * (vertCore * 0.72f + vertSoft * 0.28f)) + pinCore) * horizFade * vertFade;
                        val = ApplySubtleDither(val, x, y);
                    }

                    byte b = ToByte(val);
                    pixels[y * width + x] = new Color(b, b, b, b);
                }
            }

            tex.SetData(pixels);
            return tex;
        }

        private static Texture2D CreateSunRayFanTexture(GraphicsDevice gd, int size)
        {
            var tex = new Texture2D(gd, size, size, false, SurfaceFormat.Color);
            var pixels = new Color[size * size];
            float invHalf = 2f / (size - 1);

            for (int y = 0; y < size; y++)
            {
                float ny = y * invHalf - 1f;
                for (int x = 0; x < size; x++)
                {
                    float nx = x * invHalf - 1f;
                    float r = MathF.Sqrt(nx * nx + ny * ny);

                    float val = 0f;
                    if (r < 1f)
                    {
                        float ang = MathF.Atan2(ny, nx);

                        // Layered irregular harmonics produce organic crepuscular shafts rather than uniform spokes
                        float s1 = MathF.Sin(ang * 5f + 0.4f) * 0.5f + 0.5f;
                        float s2 = MathF.Sin(ang * 9f - 1.15f) * 0.5f + 0.5f;
                        float s3 = MathF.Cos(ang * 13f + 2.1f) * 0.5f + 0.5f;
                        float rays = MathF.Pow(s1 * 0.52f + s2 * 0.30f + s3 * 0.18f, 1.9f);

                        // Soft center suppression + smooth outer attenuation
                        float centerSoft = SmoothStep(0.03f, 0.28f, r);
                        float outerFade = MathF.Pow(1f - r, 2.15f) * (1f - SmoothStep(0.75f, 1.0f, r));
                        float innerGlow = MathF.Exp(-r * r * 14f) * 0.22f;

                        val = (rays * centerSoft * outerFade * 0.88f) + innerGlow;
                        val = ApplySubtleDither(val, x, y);
                    }

                    byte b = ToByte(val);
                    pixels[y * size + x] = new Color(b, b, b, b);
                }
            }

            tex.SetData(pixels);
            return tex;
        }

        private static Texture2D CreateHorizonMistTexture(GraphicsDevice gd, int width, int height)
        {
            var tex = new Texture2D(gd, width, height, false, SurfaceFormat.Color);
            var pixels = new Color[width * height];

            for (int y = 0; y < height; y++)
            {
                float v = (float)y / (height - 1);
                float dy = MathF.Abs(v * 2f - 1f);
                float verticalBell = MathF.Pow(MathF.Max(0f, 1f - dy), 2.0f) * (1f - SmoothStep(0.68f, 1.0f, dy));

                for (int x = 0; x < width; x++)
                {
                    float u = (float)x / (width - 1);
                    float dx = MathF.Abs(u * 2f - 1f);
                    float horizFade = 1f - SmoothStep(0.55f, 1.0f, dx);

                    // Gentle low-frequency wispy haze modulation
                    float w1 = MathF.Sin(u * MathF.Tau * 2.0f + MathF.Sin(v * MathF.PI * 2f) * 0.6f) * 0.5f + 0.5f;
                    float w2 = MathF.Cos(u * MathF.Tau * 5.0f - v * MathF.PI * 3f + 0.8f) * 0.5f + 0.5f;
                    float wisp = 0.72f + (w1 * 0.18f + w2 * 0.10f);

                    float val = ApplySubtleDither(verticalBell * horizFade * wisp, x, y);
                    byte b = ToByte(val);
                    pixels[y * width + x] = new Color(b, b, b, b);
                }
            }

            tex.SetData(pixels);
            return tex;
        }

        private static Texture2D CreateDustMoteTexture(GraphicsDevice gd, int size)
        {
            var tex = new Texture2D(gd, size, size, false, SurfaceFormat.Color);
            var pixels = new Color[size * size];
            float invHalf = 2f / (size - 1);

            for (int y = 0; y < size; y++)
            {
                float ny = y * invHalf - 1f;
                for (int x = 0; x < size; x++)
                {
                    float nx = x * invHalf - 1f;
                    float r = MathF.Sqrt(nx * nx + ny * ny);

                    float val = 0f;
                    if (r < 1f)
                    {
                        float core = MathF.Exp(-r * r * 7.5f) * 0.75f;
                        float softHalo = MathF.Pow(1f - r, 2.2f) * 0.25f;
                        val = (core + softHalo) * (1f - SmoothStep(0.75f, 1.0f, r));
                    }

                    byte b = ToByte(val);
                    pixels[y * size + x] = new Color(b, b, b, b);
                }
            }

            tex.SetData(pixels);
            return tex;
        }

        // A registered source can be in front of the eye yet entirely beyond
        // the screen. An empty quarter-size mask must not trigger blur/composite.
        // Test a conservative envelope of every sprite deposited by that emitter;
        // expand by two MASK texels for raster/rounding on small or inset targets.
        private bool MayTouchEmitterMask(Rectangle vp, in Matrix viewProj, float projectionY,
            float scaleX, float scaleY)
        {
            float proj = MathF.Abs(projectionY);
            if (proj < .1f) proj = 1.37f;
            float halfH = .5f * vp.Height;
            float guardX = 2f / scaleX, guardY = 2f / scaleY;
            for (int i = 0; i < _emitterCount; i++)
            {
                ref readonly var em = ref _emitters[i];
                Vector2 p = em.ScreenPosition;
                float r = em.Radius;
                if (em.IsWorldSpace)
                {
                    if (!TryProjectWorldToScreen(em.WorldPosition, in viewProj, vp, out p, out float w, out _))
                        continue;
                    r = (r * proj / MathF.Max(.45f,w)) * halfH;
                }
                r = Math.Clamp(r, 3f, vp.Height * (em.Kind == AtmosphereEmitterKind.MistGlow ? .42f : .24f));
                // Largest half widths: sun glint 3.12r, mist 2.88r,
                // point 1.3r and any anamorphic companion 2.2r.
                float wx = em.Kind == AtmosphereEmitterKind.SunGlint ? 3.13f :
                    em.Kind == AtmosphereEmitterKind.MistGlow ? 2.89f :
                    (em.AnamorphicStreak || em.Kind == AtmosphereEmitterKind.TempleCore ||
                     em.Kind == AtmosphereEmitterKind.MuzzleFlash) ? 2.21f : 1.31f;
                float dx = r * wx + guardX, dy = r * 1.31f + guardY;
                if (!(p.X + dx < vp.Left || p.X - dx > vp.Right ||
                      p.Y + dy < vp.Top || p.Y - dy > vp.Bottom))
                    return true;
            }
            return false;
        }

        private void DrawCenteredSprite(
            Texture2D tex,
            Vector2 centerPos,
            float widthPx,
            float heightPx,
            float rotation,
            Color color)
        {
            if (tex == null || tex.IsDisposed || widthPx <= 0.5f || heightPx <= 0.5f)
                return;
            if (color.R == 0 && color.G == 0 && color.B == 0 && color.A == 0)
                return;

            if (_collectMaskBounds)
            {
                // The mask sprites are unrotated except the muzzle streak. A square
                // with half-extent (width+height)/2 encloses it at any rotation.
                float hx = widthPx * .5f, hy = heightPx * .5f;
                if (rotation != 0f) hx = hy = hx + hy;
                _maskMinX = MathF.Min(_maskMinX, centerPos.X - hx);
                _maskMaxX = MathF.Max(_maskMaxX, centerPos.X + hx);
                _maskMinY = MathF.Min(_maskMinY, centerPos.Y - hy);
                _maskMaxY = MathF.Max(_maskMaxY, centerPos.Y + hy);
            }

            Vector2 origin = new(tex.Width * 0.5f, tex.Height * 0.5f);
            Vector2 scale = new(widthPx / tex.Width, heightPx / tex.Height);

            _spriteBatch.Draw(
                tex,
                centerPos,
                null,
                color,
                rotation,
                origin,
                scale,
                SpriteEffects.None,
                0f);
        }

        private bool TryGetCompositeClip(Viewport viewport, Rectangle dest, Rectangle wide, out Rectangle clip)
        {
            clip = default;
            // The game draws to a zero-origin viewport. Leave unusual subviewports
            // on the unmodified path rather than assuming a backend's scissor origin.
            if (viewport.X != 0 || viewport.Y != 0 || _preparedMaskBounds.IsEmpty ||
                _preparedMaskBounds == _bloomTargetA.Bounds)
                return false;

            var bounds = _preparedMaskBounds;
            // Expand in SOURCE texels for the final bilinear reconstruction, then
            // round outwards in DESTINATION pixels for rasterization/half-pixel rules.
            var regular = Project(dest);
            var expanded = Project(wide);
            clip = Rectangle.Intersect(viewport.Bounds, Rectangle.Union(regular, expanded));
            var footprint = Rectangle.Intersect(viewport.Bounds, wide);
            // Avoid adding a sprite batch split when the scissor would save little.
            return clip.Width > 0 && clip.Height > 0 &&
                (long)clip.Width * clip.Height * 4 < (long)footprint.Width * footprint.Height * 3;

            Rectangle Project(Rectangle r)
            {
                double sx = r.Width / (double)_bloomTargetA.Width;
                double sy = r.Height / (double)_bloomTargetA.Height;
                int x0 = r.X + (int)Math.Floor((bounds.Left - 2) * sx) - 2;
                int y0 = r.Y + (int)Math.Floor((bounds.Top - 2) * sy) - 2;
                int x1 = r.X + (int)Math.Ceiling((bounds.Right + 2) * sx) + 2;
                int y1 = r.Y + (int)Math.Ceiling((bounds.Bottom + 2) * sy) + 2;
                return new Rectangle(x0, y0, x1 - x0, y1 - y0);
            }
        }

        private Rectangle BlurWorkRect(int width, int height, int padX, int padY)
        {
            var full = new Rectangle(0, 0, width, height);
            if (!float.IsFinite(_maskMinX) || !float.IsFinite(_maskMaxX) ||
                !float.IsFinite(_maskMinY) || !float.IsFinite(_maskMaxY))
                return full;

            // Clamp before integer conversion (public screen emitters can be offscreen).
            // One mask texel at either edge also covers rasterization/rounding conventions;
            // the pass pads add tap travel and a bilinear texel on the active axis.
            int x0 = (int)MathF.Floor(Math.Clamp(_maskMinX - padX - 1, 0f, width));
            int y0 = (int)MathF.Floor(Math.Clamp(_maskMinY - padY - 1, 0f, height));
            int x1 = (int)MathF.Ceiling(Math.Clamp(_maskMaxX + padX + 1, 0f, width));
            int y1 = (int)MathF.Ceiling(Math.Clamp(_maskMaxY + padY + 1, 0f, height));
            return x1 > x0 && y1 > y0 ? new Rectangle(x0, y0, x1 - x0, y1 - y0) : full;
        }

        private static Color ScalePremultipliedRgb(Color color, float intensity)
        {
            if (intensity <= 0.0005f || color.A == 0)
                return Color.Transparent;

            float scale = Math.Clamp(intensity * (color.A * (1f / 255f)), 0f, 1.5f);
            byte r = (byte)Math.Clamp((int)MathF.Round(color.R * scale), 0, 255);
            byte g = (byte)Math.Clamp((int)MathF.Round(color.G * scale), 0, 255);
            byte b = (byte)Math.Clamp((int)MathF.Round(color.B * scale), 0, 255);
            return new Color(r, g, b, (byte)255);
        }

        private static Color ScalePremultipliedAlpha(Color color, float alpha)
        {
            float a = Math.Clamp(alpha * (color.A * (1f / 255f)), 0f, 1f);
            if (a <= 0.0005f)
                return Color.Transparent;

            byte r = (byte)Math.Clamp((int)MathF.Round(color.R * a), 0, 255);
            byte g = (byte)Math.Clamp((int)MathF.Round(color.G * a), 0, 255);
            byte b = (byte)Math.Clamp((int)MathF.Round(color.B * a), 0, 255);
            byte ba = (byte)Math.Clamp((int)MathF.Round(255f * a), 0, 255);
            return new Color(r, g, b, ba);
        }

        private static Color ScaleGrayscale(float factor)
        {
            byte v = ToByte(factor);
            return new Color(v, v, v, v);
        }

        private static byte ToByte(float v)
        {
            return (byte)Math.Clamp((int)MathF.Round(v * 255f), 0, 255);
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            if (MathF.Abs(edge1 - edge0) < 1e-6f)
                return x < edge0 ? 0f : 1f;

            float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static float ApplySubtleDither(float value, int x, int y)
        {
            if (value <= 0f)
                return 0f;

            // Ordered 2x2 micro-dither (+/-0.35 LSB) reduces 8-bit banding across smooth dusk gradients
            int idx = ((x & 1) | ((y & 1) << 1));
            float offset = idx switch
            {
                0 => -0.35f / 255f,
                1 => 0.15f / 255f,
                2 => 0.35f / 255f,
                _ => -0.15f / 255f
            };
            return Math.Clamp(value + offset, 0f, 1f);
        }

        private static float Hash01(int seed)
        {
            unchecked
            {
                uint h = (uint)(seed * 747796405 + 2891336453);
                h = ((h >> ((int)(h >> 28) + 4)) ^ h) * 277803737u;
                h = (h >> 22) ^ h;
                return (h & 0x00FFFFFFu) / 16777215f;
            }
        }

        private static void SafeDispose<T>(ref T resource) where T : class, IDisposable
        {
            T instance = resource;
            resource = null;
            if (instance == null)
                return;

            try
            {
                instance.Dispose();
            }
            catch
            {
                // Ignore deferred unload or GLES context-loss teardown errors.
            }
        }

        private void ReleaseGpuResourcesOnly()
        {
            _bloomPreparedThisFrame = false;
            _bloomTargetsAvailable = true;

            SafeDispose(ref _bloomTargetA);
            SafeDispose(ref _bloomTargetB);
            SafeDispose(ref _radialGlowTex);
            SafeDispose(ref _anamorphicStreakTex);
            SafeDispose(ref _sunRayFanTex);
            SafeDispose(ref _horizonMistTex);
            SafeDispose(ref _dustMoteTex);
            SafeDispose(ref _additiveCompositeBlend);
            SafeDispose(ref _additiveMaskBlend);
            SafeDispose(ref _blurScissor);
            SafeDispose(ref _softAlphaCompositeBlend);
            SafeDispose(ref _spriteBatch);

            _boundDevice = null;
        }

        public void Dispose()
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            _emitterCount = 0;
            _hasPrevCameraBasis = false;
            ReleaseGpuResourcesOnly();
        }
    }
}
