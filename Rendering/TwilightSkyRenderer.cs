using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.World;

namespace AetherfallFPS.Rendering
{
    /// <summary>
    /// M2 upgraded Twilight Canyon sky &amp; atmospheric renderer built exclusively on FNA BasicEffect (GLES 3.2):
    /// - Smooth zenith-to-horizon twilight scattering dome + subtle upper-sky dusk stars
    /// - Golden sun disc + multi-ring atmospheric corona + additive crepuscular sunbeam shafts
    /// - Dual-altitude drifting sunset cloud decks sampling runtime procedural CloudRuntimeTexture (with untextured fallback)
    /// - Two-depth distant mountain silhouettes + translucent canyon valley mist over the waterfall lake basin
    /// </summary>
    public sealed class TwilightSkyRenderer : IDisposable
    {
        private BasicEffect _skyEffect;
        private BasicEffect _cloudEffect;
        private BasicEffect _mistEffect;

        private VertexBuffer _domeVb, _rainSkyVb;
        private IndexBuffer _domeIb;
        private int _domePrimCount;

        private VertexBuffer _starVb;
        private IndexBuffer _starIb;
        private int _starPrimCount;

        private VertexBuffer _sunVb;
        private IndexBuffer _sunIb;
        private static readonly Vector3 MoonSight = Vector3.Normalize(new Vector3(.73f, .54f, -.49f));
        private int _sunPrimCount, _lowMoonPrimCount, _upperHaloPrimCount, _clearIcePrimCount;
        private int _overcastSunStart, _overcastSunPrimitives, _lowOvercastStart, _lowOvercastPrimitives;
        private const int SunLimbProfiles = 6;
        private const float SunCoreDistance = 246f * 0.99f;
        private const float WidestLimbHalfWidth = 0.44f;

        private VertexBuffer _sunShaftVb;
        private IndexBuffer _sunShaftIb;
        private int _sunShaftPrimCount;

        // One static, depth-free sky mesh; both representations of the lower
        // cumulus bank share its rotation. This is distant rain, not local drops.
        private VertexBuffer _rainCurtainVb;
        private IndexBuffer _rainCurtainIb;
        private int _rainCurtainPrimitives;

        private VertexBuffer _cloudLowVb;
        private IndexBuffer _cloudLowIb;
        private int _cloudLowPrimCount;

        private VertexBuffer _cloudHighVb;
        private IndexBuffer _cloudHighIb;
        private int _cloudHighPrimCount;

        private VertexBuffer _cloudLowFallbackVb;
        private IndexBuffer _cloudLowFallbackIb;
        private int _cloudLowFallbackPrimCount;

        private VertexBuffer _cloudHighFallbackVb;
        private IndexBuffer _cloudHighFallbackIb;
        private int _cloudHighFallbackPrimCount;

        private VertexBuffer _ridgeVb;
        private VertexBuffer _wetRidgeVb;
        private IndexBuffer _ridgeIb;
        private int _ridgePrimCount;
        private Vector3[][] _ridgeSummits;

        private VertexBuffer _valleyMistVb;
        private IndexBuffer _valleyMistIb;
        private int _valleyMistPrimCount;

        // -1 = unlogged, 0 = untextured vertex-color fallback, 1 = runtime procedural cloud texture
        private int _lastCloudSamplingMode = -1;
        private bool _lastEnableHighDetail = true;

        public void Build(GraphicsDevice gd)
        {
            if (gd == null)
                throw new ArgumentNullException(nameof(gd));

            Dispose();

            try
            {
                _skyEffect = new BasicEffect(gd)
                {
                    VertexColorEnabled = true,
                    TextureEnabled = false,
                    LightingEnabled = false,
                    FogEnabled = false
                };

                _cloudEffect = new BasicEffect(gd)
                {
                    VertexColorEnabled = true,
                    TextureEnabled = true,
                    LightingEnabled = false,
                    FogEnabled = false
                };

                _mistEffect = new BasicEffect(gd)
                {
                    VertexColorEnabled = true,
                    TextureEnabled = false,
                    LightingEnabled = false,
                    FogEnabled = true,
                    FogColor = AetherfallRendererAssets.TwilightFogColorVec,
                    FogStart = 45f,
                    FogEnd = 215f
                };

                BuildSkyDome(gd);
                BuildZenithStars(gd);
                BuildSunAndHalo(gd);
                BuildCrepuscularSunShafts(gd);
                BuildDistantRainCurtains(gd);
                BuildTexturedCloudDeck(gd, out _cloudLowVb, out _cloudLowIb, out _cloudLowPrimCount, highDeck: false);
                BuildTexturedCloudDeck(gd, out _cloudHighVb, out _cloudHighIb, out _cloudHighPrimCount, highDeck: true);
                BuildFallbackCloudDeck(gd, out _cloudLowFallbackVb, out _cloudLowFallbackIb, out _cloudLowFallbackPrimCount, highDeck: false);
                BuildFallbackCloudDeck(gd, out _cloudHighFallbackVb, out _cloudHighFallbackIb, out _cloudHighFallbackPrimCount, highDeck: true);
                BuildHorizonRidgeRings(gd);
                BuildValleyMistRibbons(gd);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Draw(
            GraphicsDevice gd,
            Vector3 cameraPosition,
            Matrix view,
            Matrix projection,
            float elapsedTime,
            bool enableHighDetail = true,
            Texture2D runtimeCloudTexture = null,
            bool storm = false,
            float lightning = 0f)
        {
            if (gd == null || gd.IsDisposed || _skyEffect == null || _skyEffect.IsDisposed)
                return;

            _lastEnableHighDetail = enableHighDetail;
            Matrix skyOrigin = Matrix.CreateTranslation(cameraPosition);
            Vector3 wetSky = new Vector3(0.71f, 0.71f, 0.85f);
            Vector3 skyTint = storm ? wetSky + new Vector3(lightning * 0.58f) : Vector3.One;

            gd.DepthStencilState = DepthStencilState.None;
            gd.RasterizerState = RasterizerState.CullNone;

            // 1. Opaque twilight atmospheric gradient dome
            gd.BlendState = BlendState.Opaque;
            _skyEffect.World = skyOrigin;
            _skyEffect.View = view;
            _skyEffect.Projection = projection;
            _skyEffect.Alpha = 1f;
            _skyEffect.DiffuseColor = skyTint;
            ApplyAndDraw(gd, _skyEffect, storm ? _rainSkyVb : _domeVb, _domeIb, _domePrimCount);

            // 2. Subtle high-zenith twilight stars
            if (enableHighDetail && !storm)
            {
                gd.BlendState = BlendState.Additive;
                // A steady exposure keeps the entire celestial field from blinking in unison.
                _skyEffect.Alpha = 0.67f;
                ApplyAndDraw(gd, _skyEffect, _starVb, _starIb, _starPrimCount);
                _skyEffect.Alpha = 1f;
            }

            // Paint the sun behind the clouds and the world-anchored horizon.
            gd.BlendState = BlendState.Additive;
            _skyEffect.Alpha = storm ? 0.27f : 1f;
            // Lightning illuminates the atmosphere, not the distant sun. Keep
            // the direct solar disc and its additive halo at their storm baseline.
            bool separateSolarTint = storm && lightning != 0f;
            if (separateSolarTint) _skyEffect.DiffuseColor = wetSky;
            // Keep the solar limb under one pixel at the active render resolution.
            // Reflection and main targets can differ; both use their own focal length.
            float halfWidthPx = WidestLimbHalfWidth / SunCoreDistance
                * (gd.Viewport.Height * 0.5f * MathF.Abs(projection.M22));
            int sunProfile = 0;
            while (halfWidthPx > 0.37f && sunProfile < SunLimbProfiles - 1)
            {
                halfWidthPx *= 0.5f;
                sunProfile++;
            }
            // Dry profiles share the optional ice prefix; both wet tiers use
            // the scattered solar profile without changing its weather exposure.
            int skip = enableHighDetail ? 0 : _upperHaloPrimCount;
            if (storm)
                ApplyAndDraw(gd, _skyEffect, _sunVb, _sunIb,
                    enableHighDetail ? _overcastSunPrimitives : _lowOvercastPrimitives,
                    enableHighDetail ? _overcastSunStart : _lowOvercastStart);
            else
                ApplyAndDraw(gd, _skyEffect, _sunVb, _sunIb,
                    _sunPrimCount - skip + (!enableHighDetail && MoonMayBeVisible(cameraPosition, view, projection) ? _lowMoonPrimCount : 0),
                    (sunProfile * (_sunPrimCount + _lowMoonPrimCount) + skip) * 3);
            if (separateSolarTint) _skyEffect.DiffuseColor = skyTint;
            _skyEffect.Alpha = 1f;

            if (enableHighDetail && !storm)
            {
                // Drift and reveal come from the overlying moving cloud decks. Do not
                // pulse every unobstructed ray in lockstep from a global clock.
                // BasicEffect/additive applies alpha twice: preserve mean radiance.
                _skyEffect.Alpha = 0.723464f;
                ApplyAndDraw(gd, _skyEffect, _sunShaftVb, _sunShaftIb, _sunShaftPrimCount);
                _skyEffect.Alpha = 1f;
            }

            // The same lightning event that lights the canyon briefly reveals its
            // source inside the upper cirrus. Draw *behind* both clouds and the
            // opaque ridge: even a bright channel cannot shine through mountains.
            bool flashing = storm && lightning > 0f;
            int strikeCard = flashing ? StrikeCard(elapsedTime) : DischargeCard;
            Matrix strikeRotation = flashing ? StrikeRotation(elapsedTime, strikeCard) : Matrix.Identity;
            if (flashing && (enableHighDetail || SkySphereMayBeVisible(cameraPosition +
                Vector3.TransformNormal(FlashGeometry.Junction, strikeRotation), 37f, view, projection)))
            {
                gd.BlendState = BlendState.Additive;
                _skyEffect.World = strikeRotation * skyOrigin;
                _skyEffect.DiffuseColor = Vector3.One;
                // BasicEffect premultiplies by Alpha, then Additive weights by
                // source alpha. Undo that square to keep the original envelope.
                _skyEffect.Alpha = MathF.Sqrt(lightning);
                var channel = CloudChannel(strikeCard);
                // Low tier omits the cirrus ice halo but retains the fork that
                // identifies the source of the audible roll. No cloud pass or
                // new buffer: skip the fan at the front of the same channel.
                int first = enableHighDetail ? 0 : FlashHaloSegments * 3;
                foreach (EffectPass pass in _skyEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    gd.DrawUserPrimitives(PrimitiveType.TriangleList, channel, first, (channel.Length - first) / 3);
                }
                _skyEffect.Alpha = 1f;
                _skyEffect.DiffuseColor = skyTint;
            }

            // The rain shafts are behind their host cumulus, behind both cloud
            // representations, and behind the opaque mountain horizon. Their bases
            // dissolve into the far basin rather than crossing the foreground.
            if (storm && enableHighDetail)
            {
                gd.BlendState = BlendState.AlphaBlend;
                _skyEffect.World = Matrix.CreateRotationY(elapsedTime * 0.0075f) * skyOrigin;
                _skyEffect.DiffuseColor = wetSky + new Vector3(0.40f, 0.45f, 0.54f) * lightning;
                DrawRainCurtains(gd, elapsedTime, lightning, strikeCard);
                _skyEffect.DiffuseColor = skyTint;
            }

            // Both transparent paths paint far-to-near: every cirrus card lies beyond the entire cumulus deck.
            bool useRuntimeCloudTex =
                runtimeCloudTexture != null &&
                !runtimeCloudTexture.IsDisposed &&
                _cloudEffect != null &&
                !_cloudEffect.IsDisposed &&
                _cloudLowVb != null &&
                !_cloudLowVb.IsDisposed;

            Vector3 cloudTint = storm ? new Vector3(0.54f, 0.62f, 0.78f) + new Vector3(lightning * 0.68f) : Vector3.One;
            if (useRuntimeCloudTex)
            {
                if (_lastCloudSamplingMode != 1)
                {
                    _lastCloudSamplingMode = 1;
                    global::AetherfallFPS.AetherfallFPS.LogDiag(
                        $"TwilightSkyRenderer: cloudSampling=RuntimeTexture ({runtimeCloudTexture.Width}x{runtimeCloudTexture.Height})");
                }

                SamplerState prevSampler0 = gd.SamplerStates[0];
                try
                {
                    // RuntimeWaterAndCloudAnimator generates premultiplied RGBA cloud pixels; vertex colors are premultiplied too.
                    gd.BlendState = BlendState.AlphaBlend;
                    gd.SamplerStates[0] = SamplerState.LinearWrap;

                    _cloudEffect.TextureEnabled = true;
                    _cloudEffect.Texture = runtimeCloudTexture;
                    _cloudEffect.View = view;
                    _cloudEffect.Projection = projection;
                    _cloudEffect.DiffuseColor = cloudTint;

                    // Upper thin cirrus streaks drifting at a different speed (High/Med tier)
                    if (enableHighDetail && _cloudHighVb != null && !_cloudHighVb.IsDisposed)
                    {
                        _cloudEffect.World = UpperCirrusRotation(elapsedTime) * skyOrigin;
                        _cloudEffect.Alpha = 0.78f;
                        DrawUpperCirrus(gd, _cloudEffect, _cloudHighVb, _cloudHighIb, _cloudHighPrimCount, cloudTint, storm ? lightning : 0f, strikeCard);
                    }

                    // Lower sunlit twilight cumulus deck
                    _cloudEffect.World = Matrix.CreateRotationY(elapsedTime * 0.0075f) * skyOrigin;
                    _cloudEffect.Alpha = 0.94f;
                    DrawLowerClouds(gd, _cloudEffect, _cloudLowVb, _cloudLowIb, _cloudLowPrimCount,
                        cloudTint, enableHighDetail && storm ? lightning : 0f, elapsedTime, strikeCard);
                }
                finally
                {
                    _cloudEffect.Alpha = 1f;
                    _cloudEffect.Texture = null;
                    gd.SamplerStates[0] = prevSampler0;
                }
            }
            else
            {
                if (_lastCloudSamplingMode != 0)
                {
                    _lastCloudSamplingMode = 0;
                    global::AetherfallFPS.AetherfallFPS.LogDiag(
                        "TwilightSkyRenderer: cloudSampling=VertexColorFallback (runtimeCloudTexture unavailable)");
                }

                // Texture loss changes the cloud representation, not its weather lighting.
                _skyEffect.DiffuseColor = cloudTint;
                // Fallback: untextured dual-altitude sunset clouds
                gd.BlendState = BlendState.NonPremultiplied;
                if (enableHighDetail)
                {
                    _skyEffect.World = UpperCirrusRotation(elapsedTime) * skyOrigin;
                    _skyEffect.Alpha = 0.72f;
                    DrawUpperCirrus(gd, _skyEffect, _cloudHighFallbackVb, _cloudHighFallbackIb, _cloudHighFallbackPrimCount, cloudTint, storm ? lightning : 0f, strikeCard);
                }

                _skyEffect.World = Matrix.CreateRotationY(elapsedTime * 0.0075f) * skyOrigin;
                _skyEffect.Alpha = 0.90f;
                DrawLowerClouds(gd, _skyEffect, _cloudLowFallbackVb, _cloudLowFallbackIb, _cloudLowFallbackPrimCount,
                        cloudTint, enableHighDetail && storm ? lightning : 0f, elapsedTime, strikeCard);
                _skyEffect.DiffuseColor = skyTint; // the opaque ridge still samples the sky tint
            }

            gd.BlendState = BlendState.Opaque;
            _skyEffect.World = Matrix.Identity;
            _skyEffect.Alpha = 1f;
            ApplyAndDraw(gd, _skyEffect, storm && _wetRidgeVb != null ? _wetRidgeVb : _ridgeVb, _ridgeIb, _ridgePrimCount);
            _skyEffect.DiffuseColor = Vector3.One;
        }

        /// <summary>
        /// Draws soft drifting golden-violet canyon mist ribbons hovering over the lake basin
        /// after opaque terrain and water so depth testing naturally wraps mist around cliffs and trees.
        /// </summary>
        public void DrawValleyMist(GraphicsDevice gd, Matrix view, Matrix projection, float elapsedTime, bool? enableHighDetail = null,
            bool storm = false, float lightning = 0f)
        {
            if (gd == null || gd.IsDisposed ||
                _mistEffect == null || _mistEffect.IsDisposed ||
                _valleyMistVb == null || _valleyMistVb.IsDisposed ||
                _valleyMistIb == null || _valleyMistIb.IsDisposed ||
                _valleyMistPrimCount <= 0)
                return;

            bool highDetail = enableHighDetail ?? _lastEnableHighDetail;
            BlendState prevBlend = gd.BlendState;
            DepthStencilState prevDepth = gd.DepthStencilState;
            RasterizerState prevRaster = gd.RasterizerState;
            Vector3 prevDiffuse = _mistEffect.DiffuseColor;
            float prevAlpha = _mistEffect.Alpha;
            Vector3 prevFog = _mistEffect.FogColor;
            Matrix prevWorld = _mistEffect.World;
            try
            {
                // Premultiplied AlphaBlend matches BasicEffect fog math and prevents additive overexposure.
                gd.BlendState = BlendState.AlphaBlend;
                gd.DepthStencilState = DepthStencilState.DepthRead;
                gd.RasterizerState = RasterizerState.CullNone;
                _mistEffect.View = view;
                _mistEffect.Projection = projection;

                // Keep the fallback ribbons in the same weather as the basin volume.
                // Preserve the baked clear-sunset colors and geometry; tint both
                // sheets and the distance haze, not their alpha or coverage.
                Vector3 scatter = storm
                    ? new Vector3(0.51f, 0.72f, 0.90f) + new Vector3(0.38f, 0.44f, 0.53f) * lightning
                    : Vector3.One;
                if (storm)
                    _mistEffect.FogColor = new Vector3(0.30f, 0.37f, 0.46f) + new Vector3(0.14f, 0.20f, 0.32f) * lightning;

                // Primary drifting warm-dusk canyon mist (single pass on low GPU tier)
                float driftX1 = MathF.Sin(elapsedTime * 0.18f) * 2.5f;
                float driftZ1 = MathF.Cos(elapsedTime * 0.14f) * 1.35f;
                float bobY1 = MathF.Cos(elapsedTime * 0.35f) * 0.24f;
                _mistEffect.DiffuseColor = new Vector3(1.0f, 0.94f, 0.93f) * scatter;
                _mistEffect.World = Matrix.CreateRotationY(MathF.Sin(elapsedTime * 0.08f) * 0.055f) * Matrix.CreateTranslation(driftX1, bobY1, driftZ1);
                _mistEffect.Alpha = (highDetail ? 0.56f : 0.68f) + 0.06f * MathF.Sin(elapsedTime * 0.42f);
                ApplyAndDraw(gd, _mistEffect, _valleyMistVb, _valleyMistIb, _valleyMistPrimCount);

                // High/Med tier: counter-drifting elevated twilight violet veil (capped at 2 passes to limit mobile overdraw)
                if (highDetail)
                {
                    float driftX2 = -MathF.Sin(elapsedTime * 0.13f + 1.2f) * 3.0f;
                    float driftZ2 = MathF.Sin(elapsedTime * 0.11f + 0.6f) * 1.65f;
                    float bobY2 = 1.0f + MathF.Sin(elapsedTime * 0.27f + 0.9f) * 0.26f;
                    _mistEffect.DiffuseColor = new Vector3(0.86f, 0.80f, 0.98f) * scatter;
                    _mistEffect.World = Matrix.CreateScale(1.10f, 1f, 1.08f) * Matrix.CreateRotationY(-MathF.Cos(elapsedTime * 0.06f) * 0.07f) * Matrix.CreateTranslation(driftX2, bobY2, driftZ2);
                    _mistEffect.Alpha = 0.34f + 0.05f * MathF.Cos(elapsedTime * 0.31f + 1.1f);
                    ApplyAndDraw(gd, _mistEffect, _valleyMistVb, _valleyMistIb, _valleyMistPrimCount);
                }
            }
            finally
            {
                if (!_mistEffect.IsDisposed)
                {
                    _mistEffect.World = prevWorld;
                    _mistEffect.DiffuseColor = prevDiffuse;
                    _mistEffect.FogColor = prevFog;
                    _mistEffect.Alpha = prevAlpha;
                }

                if (!gd.IsDisposed)
                {
                    gd.BlendState = prevBlend ?? BlendState.Opaque;
                    gd.DepthStencilState = prevDepth ?? DepthStencilState.Default;
                    gd.RasterizerState = prevRaster ?? RasterizerState.CullCounterClockwise;
                }
            }
        }

        private const int UpperCardCount = 22, DischargeCard = 14;

        private static void DrawUpperCirrus(GraphicsDevice gd, BasicEffect effect, VertexBuffer vb,
            IndexBuffer ib, int primitives, Vector3 skyLight, float flash, int strikeCard)
        {
            if (flash <= 0f) { ApplyAndDraw(gd, effect, vb, ib, primitives); return; }
            // The fork lives inside this cirrus bank. The sky receives the diffuse
            // fill, but ice immediately surrounding the discharge also transmits
            // a short, blue-white pulse. Its existing density/alpha feathers the
            // light; do not overlay a second silhouette or brighten foreground clouds.
            int perCard = primitives / UpperCardCount, first = strikeCard * perCard;
            ApplyAndDraw(gd, effect, vb, ib, first);
            effect.DiffuseColor = skyLight + new Vector3(.72f, 1.10f, 1.65f) * flash;
            ApplyAndDraw(gd, effect, vb, ib, perCard, first * 3);
            effect.DiffuseColor = skyLight;
            ApplyAndDraw(gd, effect, vb, ib, primitives - first - perCard, (first + perCard) * 3);
        }

        // A nearby low bank catches the same cold return stroke as the cirrus and
        // its falling veil. Light falls off in world space, not screen space; the
        // opposite horizon and the gap between strokes retain their original fill.
        private static readonly Vector3[] LowBankCenters = BuildLowBankCenters();
        private static Vector3[] BuildLowBankCenters()
        {
            var centers = new Vector3[30];
            for (int slot = 0; slot < centers.Length; slot++)
            {
                var (az, el, dist) = LowCloudCell(LowCardOrder[slot]);
                centers[slot] = new Vector3(MathF.Cos(az) * MathF.Cos(el), MathF.Sin(el),
                    MathF.Sin(az) * MathF.Cos(el)) * dist;
            }
            return centers;
        }

        private static Vector3 FlashInLowDeck(float time, int card)
        {
            Vector3 junction = Vector3.TransformNormal(FlashGeometry.Junction, StrikeRotation(time, card));
            return Vector3.TransformNormal(junction, Matrix.CreateRotationY(-time * .0075f));
        }

        private static void DrawLowerClouds(GraphicsDevice gd, BasicEffect effect, VertexBuffer vb,
            IndexBuffer ib, int primitives, Vector3 ambient, float flash, float time, int card)
        {
            if (flash <= 0f) { ApplyAndDraw(gd, effect, vb, ib, primitives); return; }
            Vector3 junction = FlashInLowDeck(time, card);
            int batch = 0, per = primitives / LowBankCenters.Length;
            const float reach = 96f;
            for (int i = 0; i < LowBankCenters.Length; i++)
            {
                float scatter = 1f - Vector3.DistanceSquared(junction, LowBankCenters[i]) / (reach * reach);
                if (scatter <= 0f) continue;
                // Preserve the original back-to-front order, texture density and alpha.
                ApplyAndDraw(gd, effect, vb, ib, (i - batch) * per, batch * per * 3);
                effect.DiffuseColor = ambient + new Vector3(.50f, 2.35f, 5.15f) * (flash * scatter * scatter);
                ApplyAndDraw(gd, effect, vb, ib, per, i * per * 3);
                effect.DiffuseColor = ambient;
                batch = i + 1;
            }
            ApplyAndDraw(gd, effect, vb, ib, primitives - batch * per, batch * per * 3);
        }

        private static void ApplyAndDraw(GraphicsDevice gd, BasicEffect effect, VertexBuffer vb, IndexBuffer ib, int primCount, int startIndex = 0)
        {
            if (vb == null || ib == null || vb.IsDisposed || ib.IsDisposed || vb.VertexCount <= 0 || primCount <= 0)
                return;

            foreach (EffectPass pass in effect.CurrentTechnique.Passes)
            {
                pass.Apply();
                gd.SetVertexBuffer(vb);
                gd.Indices = ib;
                // FNA strictly requires the 6-argument DrawIndexedPrimitives overload.
                gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, vb.VertexCount, startIndex, primCount);
            }
        }

        private void BuildSkyDome(GraphicsDevice gd)
        {
            const int slices = 36;
            const int rings = 16;
            const float radius = 265f;

            Vector3 sunDir = AetherfallRendererAssets.ToSunDirection;

            Color nadirColor = new(34, 24, 48);
            Color horizonCool = new(108, 72, 102);
            Color horizonAmber = new(252, 152, 86);
            Color midDusk = new(82, 54, 98);
            Color upperTwilight = new(32, 28, 68);
            Color zenithIndigo = new(12, 14, 38);

            var verts = new List<VertexPositionColor>((rings + 1) * (slices + 1));
            var rainVerts = new List<VertexPositionColor>((rings + 1) * (slices + 1));
            var indices = new List<ushort>(rings * slices * 6);

            for (int r = 0; r <= rings; r++)
            {
                float t = r / (float)rings;
                float elev = MathHelper.Lerp(-0.42f, MathHelper.PiOver2, t);
                float cosE = MathF.Cos(elev);
                float sinE = MathF.Sin(elev);

                for (int s = 0; s <= slices; s++)
                {
                    float azim = (s / (float)slices) * MathF.Tau;
                    Vector3 dir = new(MathF.Cos(azim) * cosE, sinE, MathF.Sin(azim) * cosE);

                    Color bandCol;
                    if (sinE < 0f)
                    {
                        float belowT = Math.Clamp(-sinE / 0.42f, 0f, 1f);
                        bandCol = Color.Lerp(horizonCool, nadirColor, belowT);
                    }
                    else if (sinE < 0.20f)
                    {
                        float lowT = sinE / 0.20f;
                        bandCol = Color.Lerp(horizonCool, midDusk, lowT);
                    }
                    else if (sinE < 0.56f)
                    {
                        float midT = (sinE - 0.20f) / 0.36f;
                        bandCol = Color.Lerp(midDusk, upperTwilight, midT);
                    }
                    else
                    {
                        float highT = (sinE - 0.56f) / 0.44f;
                        bandCol = Color.Lerp(upperTwilight, zenithIndigo, highT);
                    }

                    float sunAlign = Math.Clamp(Vector3.Dot(dir, sunDir), 0f, 1f);
                    float horizonBand = MathF.Exp(-MathF.Abs(sinE - 0.06f) * 4.5f);
                    float warmWeight = Math.Clamp(
                        MathF.Pow(sunAlign, 2.0f) * 0.80f + MathF.Pow(sunAlign, 1.05f) * horizonBand * 0.62f,
                        0f,
                        0.94f);

                    Color finalCol = Color.Lerp(bandCol, horizonAmber, warmWeight);

                    // Golden twilight core bloom around the sun
                    float coreGlow = MathF.Pow(sunAlign, 12f) * 0.62f;
                    finalCol = Color.Lerp(finalCol, new Color(255, 232, 162), coreGlow);

                    // Looking away from the sunset, the former clamped sun term left
                    // half the sky with the very same vertical gradient. Separate the
                    // cool low haze from the violet-lit layer above it behind the ridge.
                    // Shape the band in world space, not in screen or exposure space.
                    float opposite = -(MathF.Cos(azim) * sunDir.X + MathF.Sin(azim) * sunDir.Z);
                    float back = MathHelper.SmoothStep(0f, 1f, (opposite - .32f) / .64f);
                    float crest = .245f + .045f * back;
                    float violet = 1f - MathHelper.SmoothStep(0f, 1f, MathF.Abs(sinE - crest) / .205f);
                    float cool = 1f - MathHelper.SmoothStep(0f, 1f, MathF.Abs(sinE - .055f) / .155f);
                    Color clear = Color.Lerp(finalCol, new Color(58, 75, 136), back * cool * .68f);
                    clear = Color.Lerp(clear, new Color(115, 95, 164), back * violet * .44f);
                    verts.Add(new VertexPositionColor(dir * radius, clear));
                    // Looking into driving rain, multiple scattering suppresses
                    // the direct amber component of the sky around the sun.
                    // Keep its luminance and the separately drawn solar disc:
                    // a silver opening behind moving clouds, not a grey screen.
                    // Smoothly limit this to the sunward sector. Unlit sky,
                    // ground and cloud meshes should not be recoloured.
                    float sunwardRain = MathHelper.SmoothStep(0f, 1f, (sunAlign - .32f) / .66f);
                    Color rainy = finalCol;
                    if (sunwardRain > 0f)
                    {
                        Vector3 c = finalCol.ToVector3();
                        float luma = Vector3.Dot(c, new Vector3(.2126f, .7152f, .0722f));
                        // Neutral scattering retains a trace of the dusk source.
                        // The existing wet tint then supplies the cool sky fill.
                        rainy = new Color(Vector3.Lerp(c, new Vector3(luma), .67f * sunwardRain));
                    }
                    rainVerts.Add(new VertexPositionColor(dir * radius, rainy));
                }
            }

            int stride = slices + 1;
            for (int r = 0; r < rings; r++)
            {
                for (int s = 0; s < slices; s++)
                {
                    ushort i00 = (ushort)(r * stride + s);
                    ushort i10 = (ushort)(i00 + 1);
                    ushort i01 = (ushort)(i00 + stride);
                    ushort i11 = (ushort)(i01 + 1);

                    indices.Add(i00);
                    indices.Add(i01);
                    indices.Add(i11);

                    indices.Add(i00);
                    indices.Add(i11);
                    indices.Add(i10);
                }
            }

            _domeVb = new VertexBuffer(gd, typeof(VertexPositionColor), verts.Count, BufferUsage.WriteOnly);
            _domeVb.SetData(verts.ToArray());
            _rainSkyVb = new VertexBuffer(gd, typeof(VertexPositionColor), rainVerts.Count, BufferUsage.WriteOnly);
            _rainSkyVb.SetData(rainVerts.ToArray());
            _domeIb = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
            _domeIb.SetData(indices.ToArray());
            _domePrimCount = indices.Count / 3;
        }

        private static readonly (VertexPositionColor[] Mesh, Vector3 Junction) FlashGeometry = BuildCloudFlash();
        private static readonly VertexPositionColor[] CloudFlash = FlashGeometry.Mesh;
        // The return stroke follows the ionised path of its first stroke, but
        // separate cells should not all carry a rotated copy of the same fork.
        // All channels meet the existing optical/acoustic junction (2,0).
        private static readonly VertexPositionColor[] WestFlash = BuildCloudFlash(8).Mesh;
        private static readonly VertexPositionColor[] EastFlash = BuildCloudFlash(20).Mesh;
        private static readonly VertexPositionColor[] NorthFlash = BuildCloudFlash(5).Mesh;
        private static VertexPositionColor[] CloudChannel(int card) => card switch {
            8 => WestFlash, 20 => EastFlash, 5 => NorthFlash, _ => CloudFlash
        };
        private static Matrix UpperCirrusRotation(float elapsedTime) => Matrix.CreateRotationY(-elapsedTime * 0.0045f);

        // A travelling storm discharges at different cells, not at the same spot
        // every 17 seconds. Hosts share the authored fork's elevation. Both strokes
        // of a flash, its cloud illumination and its delayed thunder use one cell.
        private static int StrikeCard(float time) => ((int)MathF.Floor((time + 3f) / 17f) & 3) switch
        {
            1 => 8, 2 => 20, 3 => 5, _ => DischargeCard
        };

        private static Matrix StrikeRotation(float time, int card) => card == DischargeCard
            ? UpperCirrusRotation(time)
            : Matrix.CreateRotationY((DischargeCard - card) * (MathF.Tau / UpperCardCount) - time * .0045f);

        // Both the rendered fork and the delayed roll use the same junction and
        // moving cirrus deck. Only a horizontal heading is needed for stereo.
        internal static Vector3 LightningDirection(float strikeTime) =>
            Vector3.Normalize(Vector3.TransformNormal(FlashGeometry.Junction, StrikeRotation(strikeTime, StrikeCard(strikeTime))));

        internal static Vector3 LightningBearing(float strikeTime)
        {
            Vector3 p = Vector3.TransformNormal(FlashGeometry.Junction, StrikeRotation(strikeTime, StrikeCard(strikeTime)));
            return Vector3.Normalize(new Vector3(p.X, 0f, p.Z));
        }

        private const int FlashHaloSegments = 16;

        private static (VertexPositionColor[] Mesh, Vector3 Junction) BuildCloudFlash(int host = DischargeCard)
        {
            // Local coordinates within upper cloud card 14. The ribbon rotates
            // with that deck, including in the lake reflection. Never chase the eye.
            const int card = DischargeCard;
            float az = card * MathF.Tau / UpperCardCount + .35f, el = .28f + card % 3 * .11f;
            Vector3 dir = new(MathF.Cos(az)*MathF.Cos(el), MathF.Sin(el), MathF.Sin(az)*MathF.Cos(el));
            Vector3 right = Vector3.Normalize(new Vector3(-dir.Z, 0, dir.X));
            Vector3 up = Vector3.Cross(right, dir);
            Vector3 Position(Vector2 p) => dir * 222f + right*p.X + up*p.Y;
            var mesh = new List<VertexPositionColor>(240);
            void Put(Vector2 p, Color c) => mesh.Add(new VertexPositionColor(Position(p), c));
            // Scattered light in ice around the fork, not a new full-screen flash.
            Vector2 root = new(2,0);
            for (int j=0;j<FlashHaloSegments;j++)
            {
                Vector2 Rim(int k)
                {
                    float a=k*MathF.Tau/FlashHaloSegments;
                    return root+new Vector2(22*MathF.Cos(a),5.5f*MathF.Sin(a)+2*MathF.Cos(a));
                }
                Put(root,new Color(153,178,242,46)); Put(Rim(j),Color.Transparent); Put(Rim(j+1),Color.Transparent);
            }
            void Channel(ReadOnlySpan<Vector3> points, byte intensity)
            {
                var core = new Color((byte)205,(byte)225,(byte)255,intensity);
                Vector2 last=default, prev=default;
                for (int i=0;i<points.Length;i++)
                {
                    var q=points[i]; var p=new Vector2(q.X,q.Y);
                    var d=points[Math.Min(i+1,points.Length-1)]-points[Math.Max(i-1,0)];
                    var s=Vector2.Normalize(new Vector2(-d.Y,d.X))*q.Z;
                    if(i>0)
                    {
                        Put(last-prev,Color.Transparent); Put(last,core); Put(p,core);
                        Put(last-prev,Color.Transparent); Put(p,core); Put(p-s,Color.Transparent);
                        Put(last,core); Put(last+prev,Color.Transparent); Put(p+s,Color.Transparent);
                        Put(last,core); Put(p+s,Color.Transparent); Put(p,core);
                    }
                    last=p; prev=s;
                }
            }
            if (host == 8)
            {
                // Broad, shallow shelf: the long leader doubles back near the
                // lower rim before a short return reaches into the deck.
                Channel(stackalloc Vector3[]{new(-33,-3,0),new(-26,-2,.32f),new(-23,1.2f,.43f),
                    new(-18,.7f,.50f),new(-8,3.6f,.50f),new(-7,1.6f,.50f),new(2,0,.46f),
                    new(6,-2.4f,.40f),new(9,-1.6f,.35f),new(17,-4.7f,.23f),new(19,-4.4f,.18f),new(27,-5.6f,0)},226);
                Channel(stackalloc Vector3[]{new(2,0,.26f),new(-.8f,-3,.23f),new(1,-4.3f,.19f),
                    new(-4.7f,-6.3f,.14f),new(-7.9f,-8.2f,0)},148);
            }
            else if (host == 20)
            {
                // A descending fork splits at the same true emission point.
                Channel(stackalloc Vector3[]{new(27,7,0),new(23,4.4f,.32f),new(18,5.4f,.43f),
                    new(14,2.1f,.50f),new(8,3.1f,.50f),new(9,.8f,.50f),new(2,0,.46f),
                    new(1,-3.4f,.40f),new(-6,-3.8f,.35f),new(-9,-6.1f,.23f),new(-14,-5.5f,.18f),new(-20,-7.9f,0)},226);
                Channel(stackalloc Vector3[]{new(2,0,.26f),new(-4,3.2f,.23f),new(-10,2.8f,.19f),
                    new(-13,5.5f,.14f),new(-18,5.8f,0)},148);
            }
            else if (host == 5)
            {
                // Two long lateral arms turn upward on opposite sides.
                Channel(stackalloc Vector3[]{new(-27,6.8f,0),new(-24,4.1f,.32f),new(-17,4.3f,.43f),
                    new(-14,1.1f,.50f),new(-8,-.9f,.50f),new(-4,1.6f,.50f),new(2,0,.46f),
                    new(7,2.2f,.40f),new(12,1.7f,.35f),new(14,4.1f,.23f),new(22,4.5f,.18f),new(28,6.2f,0)},226);
                Channel(stackalloc Vector3[]{new(2,0,.26f),new(5,-3.1f,.23f),new(3.7f,-4.5f,.19f),
                    new(7,-6.0f,.14f),new(7.9f,-8.9f,0)},148);
            }
            else
            {
                Channel(stackalloc Vector3[]{new(-29,8,0),new(-22,4,.32f),new(-19,4.8f,.43f),
                    new(-13,1,.50f),new(-8,2.4f,.50f),new(-9,.2f,.50f),new(2,0,.46f),
                    new(1,-2.7f,.40f),new(9,-4,.35f),new(12,-3.1f,.23f),new(19,-6,.18f),new(24,-6.7f,0)},226);
                Channel(stackalloc Vector3[]{new(2,0,.26f),new(7,4,.23f),new(11,3.4f,.19f),
                    new(14,6,.14f),new(18,6.6f,0)},148);
            }
            return (mesh.ToArray(), Position(root));
        }

        private void BuildZenithStars(GraphicsDevice gd)
        {
            var rng = new Random(90210);
            var verts = new List<VertexPositionColor>(256);
            var indices = new List<ushort>(384);

            Vector3 sunDir = AetherfallRendererAssets.ToSunDirection;

            for (int i = 0; i < 42; i++)
            {
                float azim = (float)(rng.NextDouble() * MathF.Tau);
                float elev = MathHelper.Lerp(0.42f, 1.45f, (float)rng.NextDouble());
                Vector3 dir = new(MathF.Cos(azim) * MathF.Cos(elev), MathF.Sin(elev), MathF.Sin(azim) * MathF.Cos(elev));

                // Keep the authored catalogue and its RNG sequence.
                float sunFade = 1f - Math.Clamp(Vector3.Dot(dir, sunDir), 0f, 1f);
                if (sunFade < 0.25f)
                    continue;

                Vector3 center = dir * 252f;
                Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.Up, dir));
                if (right.LengthSquared() < 1e-4f)
                    right = Vector3.Right;
                Vector3 up = Vector3.Normalize(Vector3.Cross(dir, right));

                float size = 0.65f + (float)rng.NextDouble() * 0.95f;
                byte alpha = (byte)(110 + rng.Next(120));
                // A star just outside the bright sunset opening used to have
                // full contrast while its neighbour inside disappeared. Approach
                // that same cutoff continuously; this is a visibility contrast,
                // not a rotation or recolouring of the star field. Low stars
                // also travel through more atmospheric column than high ones.
                // The catalogue starts at 24 degrees, where secant air mass is
                // well behaved. Keep high, dark-sky stars at authored intensity.
                float glare = MathHelper.SmoothStep(0f, 1f, (sunFade - .25f) / .42f);
                float column = MathF.Max(0f, 1f / dir.Y - 1.1547005f); // relative to 60 degrees
                float transmission = MathF.Exp(-.40f * column);
                alpha = (byte)MathF.Round(alpha * glare * transmission);
                Color starCol = (i % 3 == 0)
                    ? new Color(255, 232, 198, alpha)
                    : new Color(210, 228, 255, alpha);

                // Feather each unresolved point to zero at its boundary. The linear
                // diamond has one third the integral of the old flat quad, so
                // scale its radius by sqrt(3) to preserve its ideal integrated coverage.
                size *= 1.7320508f;
                Color edge = new(starCol.R, starCol.G, starCol.B, (byte)0);
                ushort baseIdx = (ushort)verts.Count;
                verts.Add(new VertexPositionColor(center, starCol));
                verts.Add(new VertexPositionColor(center + up * size, edge));
                verts.Add(new VertexPositionColor(center + right * size, edge));
                verts.Add(new VertexPositionColor(center - up * size, edge));
                verts.Add(new VertexPositionColor(center - right * size, edge));
                for (int k = 0; k < 4; k++)
                {
                    indices.Add(baseIdx);
                    indices.Add((ushort)(baseIdx + 1 + k));
                    indices.Add((ushort)(baseIdx + 1 + ((k + 1) % 4)));
                }
            }

            AddDuskMoon(verts, indices, sunDir);

            _starVb = new VertexBuffer(gd, typeof(VertexPositionColor), verts.Count, BufferUsage.WriteOnly);
            _starVb.SetData(verts.ToArray());
            _starIb = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
            _starIb.SetData(indices.ToArray());
            _starPrimCount = indices.Count / 3;
        }

        // A waxing moon in the eastern gap gives the clear dusk a fixed second
        // bearing. Project the actual solar key into its sky tangent plane: the
        // bright limb faces the sun and the terminator has the corresponding
        // phase, rather than painting a rotated crescent onto the viewport.
        private static void AddDuskMoon(List<VertexPositionColor> verts, List<ushort> indices, Vector3 sun, bool compact = false)
        {
            Vector3 sight = MoonSight;
            float alignment = Vector3.Dot(sight, sun);
            Vector3 litAxis = Vector3.Normalize(sun - sight * alignment);
            Vector3 pole = Vector3.Normalize(Vector3.Cross(sight, litAxis));
            int rows = compact ? 12 : 32, cols = compact ? 5 : 10;
            const float radius = 3.15f;
            int first = verts.Count;
            for (int j = 0; j <= rows; j++)
            {
                // Equal angular slices stay smooth at the two horns.
                float ring = MathHelper.Pi * j / rows;
                float y = -MathF.Cos(ring), chord = MathF.Sin(ring);
                for (int k = 0; k <= cols; k++)
                {
                    float u = k / (float)cols;
                    float x = chord * MathHelper.Lerp(alignment, 1f, u);
                    float z = MathF.Sqrt(MathF.Max(0f, 1f - x*x - y*y));
                    float incidence = MathF.Max(0f, x * MathF.Sqrt(1f - alignment*alignment) - z*alignment);
                    float albedo = .90f + .07f * MathF.Sin(5.5f*x + 3.1f*y) * MathF.Cos(3.7f*x - 2.4f*y);
                    // Feather the solar key into the bright twilight sky.
                    float feather = Math.Clamp((1f-u)*10f, 0f, 1f) * Math.Clamp(chord * 13f, 0f, 1f);
                    byte a = (byte)MathF.Round(230f * MathF.Sqrt(incidence) * albedo * feather);
                    if (j == 0 || j == rows || k == 0 || k == cols) a = 0;
                    verts.Add(new VertexPositionColor(sight*250f + (litAxis*x + pole*y)*radius,
                        new Color((byte)230, (byte)222, (byte)205, a)));
                    if (j == 0 || k == 0) continue;
                    ushort d = (ushort)(first+j*(cols+1)+k), b = (ushort)(d-cols-1);
                    indices.Add((ushort)(b-1)); indices.Add(b); indices.Add(d);
                    indices.Add((ushort)(b-1)); indices.Add(d); indices.Add((ushort)(d-1));
                }
            }

            // A faint cool, limb-darkened layer under the solar key makes the
            // earth-lit face readable without a hard edge at the terminator.
            // Static geometry in the same additive sky batch; zero at the limb.
            int sectors = compact ? 12 : 24;
            const int rings = 3;
            int nightStart = verts.Count;
            var tint = new Color((byte)144, (byte)166, (byte)195, (byte)46);
            verts.Add(new VertexPositionColor(sight * 250f, tint));
            for (int ring = 0; ring < rings; ring++)
            {
                float r = ring == 0 ? .60f : ring == 1 ? .90f : 1f;
                tint.A = (byte)MathF.Round(46f * MathF.Sqrt(1f - r*r));
                for (int k = 0; k < sectors; k++)
                {
                    float theta = MathHelper.TwoPi * k / sectors;
                    Vector3 offset = litAxis * MathF.Cos(theta) + pole * MathF.Sin(theta);
                    verts.Add(new VertexPositionColor(sight * 250f + offset * (r * radius), tint));
                    ushort a = (ushort)(nightStart + 1 + ring*sectors + k);
                    ushort b = (ushort)(nightStart + 1 + ring*sectors + (k+1)%sectors);
                    if (ring == 0) { indices.Add((ushort)nightStart); indices.Add(a); indices.Add(b); }
                    else
                    {
                        indices.Add((ushort)(a-sectors)); indices.Add(a); indices.Add(b);
                        indices.Add((ushort)(a-sectors)); indices.Add(b); indices.Add((ushort)(b-sectors));
                    }
                }
            }
        }

        // Conservative sphere test in the active view, also valid for a mirrored
        // eye. Do not pay even the compact index count when looking away.
        private static bool MoonMayBeVisible(Vector3 eye, Matrix view, Matrix projection)
            => SkySphereMayBeVisible(eye + MoonSight * 250f, 3.17f, view, projection);

        private static bool SkySphereMayBeVisible(Vector3 worldCenter, float bound, Matrix view, Matrix projection)
        {
            Vector3 center = Vector3.Transform(worldCenter, view);
            float depth = -center.Z + bound;
            return depth > 0f
                && (MathF.Abs(center.X) - bound) * MathF.Abs(projection.M11) <= depth
                && (MathF.Abs(center.Y) - bound) * MathF.Abs(projection.M22) <= depth;
        }

        private void BuildSunAndHalo(GraphicsDevice gd)
        {
            Vector3 sunDir = AetherfallRendererAssets.ToSunDirection;
            Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.Up, sunDir));
            Vector3 up = Vector3.Normalize(Vector3.Cross(sunDir, right));
            Vector3 sunCenter = sunDir * 246f;

            var verts = new List<VertexPositionColor>(760);
            var indices = new List<ushort>(SunLimbProfiles * 816);
            var halo = new List<ushort>(384);
            // A broken upper ice halo separates the sunward sky from the north rim.
            // Its radius is angular, not a screen-space lens effect: both eyes and
            // the lake reflection use the same sky geometry. Clouds and the mountain
            // range are drawn later and interrupt it naturally. The existing storm
            // treatment of sunlight also attenuates the arc without a new pass.
            // Two broken, horizontal ice glints belong to the same high haze as
            // the upper arc, but direct light is lost under a storm deck.
            AddIceGlints(verts, halo, sunDir);
            AddUpperSunPillar(verts, halo, sunDir);
            _clearIcePrimCount = halo.Count / 3;
            AddUpperIceHalo(verts, halo, sunDir, right, up);
            _upperHaloPrimCount = halo.Count / 3;
            AddBillboardDisc(verts, halo, sunCenter, right, up, 64f, 40,
                new Color(255, 130, 58, 68), new Color(255, 106, 48, 0));
            AddBillboardDisc(verts, halo, sunCenter * 0.995f, right, up, 23f, 40,
                new Color(255, 196, 104, 122), new Color(255, 156, 78, 0));
            int outerHaloStart = halo.Count;
            AddBillboardDisc(verts, halo, sunCenter * 0.99f, right, up, 9.3f, 48,
                new Color(255, 226, 156, 90), new Color(255, 202, 126, 0));

            // Low tier drops the optional star field, but the eastern moon is a
            // navigational landmark. Append a compact surface to each clear solar
            // index range (one shared vertex set and no additional draw). Fold
            // the star pass's .67 modulation into its vertices for this batch.
            var lowMoon = new List<ushort>(576);
            int moonStart = verts.Count;
            AddDuskMoon(verts, lowMoon, sunDir, compact: true);
            for (int n = moonStart; n < verts.Count; n++)
            {
                var v = verts[n];
                verts[n] = new VertexPositionColor(v.Position, v.Color * .67f);
            }
            _lowMoonPrimCount = lowMoon.Count / 3;

            // Alternative soft-limb rings share the three original halo meshes
            // and preserve their additive draw order. Only one range draws.
            for (int profile = 0; profile < SunLimbProfiles; profile++)
            {
                float half = WidestLimbHalfWidth / (1 << profile);
                float radius = 8.5f - half;
                Color center = new(255, 244, 208, 242), edge = new(255, 220, 147, 204);
                for (int i = 0; i < outerHaloStart; i++) indices.Add(halo[i]);
                AddBillboardDisc(verts, indices, sunCenter * 0.99f, right, up, radius, 48,
                    center, Color.Lerp(center, edge, radius / 8.5f), featherWidth: 2f * half);
                for (int i = outerHaloStart; i < halo.Count; i++) indices.Add(halo[i]);
                indices.AddRange(lowMoon);
            }

            _sunPrimCount = indices.Count / (3 * SunLimbProfiles) - _lowMoonPrimCount;
            _overcastSunStart = indices.Count;
            // Keep the existing wet air halos and their draw order; no clear-sky ice arc.
            // In a rain deck the solar core is diffused over a few degrees: it
            // should not read as a sharply edged sunset disc painted on the cloud.
            for (int i = _clearIcePrimCount * 3; i < outerHaloStart; i++) indices.Add(halo[i]);
            int wetPole = verts.Count;
            AddOvercastCore(verts, indices, sunCenter * .99f, right, up);
            for (int i = outerHaloStart; i < halo.Count; i++) indices.Add(halo[i]);
            _overcastSunPrimitives = (indices.Count - _overcastSunStart) / 3;

            // Previously lowering quality exposed the hard clear-sky sun through
            // a rain deck. Sample four of the same wet rings, at every other
            // sector. Reuse the vertices and halos, without adding the ice arc:
            // one draw and 140 core triangles instead of the old disc's 144.
            _lowOvercastStart = indices.Count;
            for (int i = _upperHaloPrimCount * 3; i < outerHaloStart; i++) indices.Add(halo[i]);
            int previous = -1;
            foreach (int ring in (ReadOnlySpan<int>)stackalloc int[] { 1, 3, 4, 6 })
            {
                int start = wetPole + 1 + ring * OvercastSides;
                for (int j = 0; j < OvercastSides; j += 2)
                {
                    int next = (j + 2) % OvercastSides;
                    if (previous < 0) indices.Add((ushort)wetPole);
                    else
                    {
                        indices.Add((ushort)(previous + j)); indices.Add((ushort)(start + j)); indices.Add((ushort)(start + next));
                        indices.Add((ushort)(previous + j)); indices.Add((ushort)(start + next)); indices.Add((ushort)(previous + next));
                        continue;
                    }
                    indices.Add((ushort)(start + j)); indices.Add((ushort)(start + next));
                }
                previous = start;
            }
            for (int i = outerHaloStart; i < halo.Count; i++) indices.Add(halo[i]);
            _lowOvercastPrimitives = (indices.Count - _lowOvercastStart) / 3;

            _sunVb = new VertexBuffer(gd, typeof(VertexPositionColor), verts.Count, BufferUsage.WriteOnly);
            _sunVb.SetData(verts.ToArray());
            _sunIb = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
            _sunIb.SetData(indices.ToArray());
        }

        private const int OvercastSides = 40;

        private static void AddOvercastCore(List<VertexPositionColor> verts, List<ushort> indices,
            Vector3 center, Vector3 right, Vector3 up)
        {
            // Low-frequency radial extinction, tabulated once; no new texture,
            // per-frame vertex generation, lightning gain or image-space blur.
            ReadOnlySpan<float> radii = stackalloc float[] { .35f, .70f, 1.05f, 1.40f, 1.80f, 2.30f, 2.60f };
            ReadOnlySpan<byte> alpha = stackalloc byte[] { 151, 116, 72, 36, 13, 3, 0 };
            const int sides = OvercastSides;
            ushort pole = (ushort)verts.Count;
            verts.Add(new VertexPositionColor(center, new Color(255, 228, 166, 167)));
            for (int r = 0; r < radii.Length; r++)
            {
                ushort start = (ushort)verts.Count;
                for (int j = 0; j < sides; j++)
                {
                    float t = j * MathF.Tau / sides;
                    Vector3 circle = right * MathF.Cos(t) + up * MathF.Sin(t);
                    verts.Add(new VertexPositionColor(center + circle * (8.5f * radii[r]),
                        new Color((byte)255, (byte)228, (byte)166, alpha[r])));
                    ushort next = (ushort)(start + (j + 1) % sides);
                    ushort current = (ushort)(start + j);
                    if (r == 0) { indices.Add(pole); indices.Add(current); indices.Add(next); }
                    else
                    {
                        indices.Add((ushort)(current - sides)); indices.Add(current); indices.Add(next);
                        indices.Add((ushort)(current - sides)); indices.Add(next); indices.Add((ushort)(next - sides));
                    }
                }
            }
        }

        // An upright reflection from near-horizontal ice plates. Build on the solar
        // meridian rather than on screen Y so the pillar also mirrors correctly in
        // the lake. Start outside the luminous disc, taper into open air, and let
        // the later clouds interrupt it. Shares the dry, detailed sundog index
        // range; no allocations, state changes or new draw calls during play.
        private static void AddUpperSunPillar(List<VertexPositionColor> verts, List<ushort> indices, Vector3 sun)
        {
            Vector3 meridian = Vector3.Normalize(new Vector3(sun.X, 0f, sun.Z));
            Vector3 east = new(-meridian.Z, 0f, meridian.X);
            float baseElevation = MathF.Asin(sun.Y);
            ReadOnlySpan<float> heights = stackalloc float[] { 2.2f, 3.9f, 6.5f, 9.4f, 13.3f, 17.5f };
            ReadOnlySpan<float> widths = stackalloc float[] { .57f, .67f, .86f, 1.01f, 1.16f, 1.34f };
            ReadOnlySpan<byte> levels = stackalloc byte[] { 0, 32, 47, 33, 15, 0 };
            int first = verts.Count;
            for (int j = 0; j < heights.Length; j++)
            {
                float e = baseElevation + MathHelper.ToRadians(heights[j]);
                Vector3 axis = meridian * MathF.Cos(e) + Vector3.Up * MathF.Sin(e);
                for (int k = -2; k <= 2; k++)
                {
                    float u = k * .5f;
                    Vector3 d = Vector3.Normalize(axis + east * MathF.Tan(MathHelper.ToRadians(widths[j] * u)));
                    byte a = (byte)MathF.Round(levels[j] * (k == 0 ? 1f : Math.Abs(k) == 1 ? .40f : 0f));
                    verts.Add(new VertexPositionColor(d * 246f, new Color((byte)255, (byte)191, (byte)127, a)));
                    if (j == 0 || k == -2) continue;
                    ushort c = (ushort)(first + 5*j + k + 2), b = (ushort)(c - 5);
                    indices.Add((ushort)(b-1)); indices.Add(b); indices.Add(c);
                    indices.Add((ushort)(b-1)); indices.Add(c); indices.Add((ushort)(c-1));
                }
            }
        }

        private static void AddIceGlints(List<VertexPositionColor> verts, List<ushort> indices, Vector3 sun)
        {
            // Keep each sundog at the sun's true elevation rather than measuring
            // 22 degrees horizontally on the screen (which changes with FOV).
            float elevation = MathF.Asin(sun.Y), azimuth = MathF.Atan2(sun.Z, sun.X);
            float latitude = MathF.Cos(elevation);
            float separation = MathF.Acos(Math.Clamp(
                (MathF.Cos(MathHelper.ToRadians(22.6f)) - sun.Y * sun.Y) / (latitude * latitude), -1f, 1f));
            // Tight warm edge toward the sun; a fading, paler horizontal tail
            // away from it. Invisible perimeter vertices avoid a cutout edge.
            ReadOnlySpan<float> distances = stackalloc float[] { -1.15f, -.48f, 0f, .82f, 2.3f, 5.4f };
            ReadOnlySpan<Color> colours = stackalloc Color[] {
                new(232,108,68,0), new(255,143,69,31), new(255,203,125,60),
                new(249,223,182,53), new(200,213,235,27), new(177,196,226,0)
            };
            for (int side = -1; side <= 1; side += 2)
            {
                int first = verts.Count;
                for (int j = 0; j < distances.Length; j++)
                {
                    float a = azimuth + side * (separation + MathHelper.ToRadians(distances[j]));
                    float width = j <= 2 ? 1.35f : 1.35f - (j - 2) * .21f;
                    for (int k = -2; k <= 2; k++)
                    {
                        float e = elevation + MathHelper.ToRadians(k * width * .5f);
                        float r = MathF.Cos(e);
                        Color c = colours[j];
                        c.A = (byte)MathF.Round(c.A * (k == 0 ? 1f : Math.Abs(k) == 1 ? .40f : 0f)
                            * (side < 0 ? .83f : 1f));
                        verts.Add(new VertexPositionColor(new Vector3(MathF.Cos(a)*r, MathF.Sin(e), MathF.Sin(a)*r)*246f, c));
                        if (j == 0 || k == -2) continue;
                        ushort d = (ushort)(first + j * 5 + k + 2), b = (ushort)(d - 5);
                        indices.Add((ushort)(b-1)); indices.Add(b); indices.Add(d);
                        indices.Add((ushort)(b-1)); indices.Add(d); indices.Add((ushort)(d-1));
                    }
                }
            }
        }

        private static void AddUpperIceHalo(List<VertexPositionColor> verts, List<ushort> indices,
            Vector3 sun, Vector3 right, Vector3 up)
        {
            const int segments = 32;
            // Sharper amber inner lip, broader pearly outer falloff. Incomplete sides
            // leave the horizon well clear of anything resembling a targeting circle.
            ReadOnlySpan<float> degrees = stackalloc float[] { 20.8f, 21.8f, 22.55f, 23.9f, 25.5f };
            ReadOnlySpan<Color> bands = stackalloc Color[] {
                new(236, 137, 99, 0), new(255, 170, 114, 36), new(244, 211, 175, 29),
                new(200, 216, 235, 12), new(195, 205, 222, 0)
            };
            int first = verts.Count, stride = degrees.Length;
            for (int i = 0; i <= segments; i++)
            {
                float side = i * 2f / segments - 1f;
                float phi = MathHelper.ToRadians(76f * side);
                Vector3 radial = right * MathF.Sin(phi) + up * MathF.Cos(phi);
                float fade = MathHelper.SmoothStep(0f, 1f, 1f - side * side);
                for (int j = 0; j < stride; j++)
                {
                    float r = MathHelper.ToRadians(degrees[j]);
                    Vector3 dir = sun * MathF.Cos(r) + radial * MathF.Sin(r);
                    Color c = bands[j];
                    c.A = (byte)MathF.Round(c.A * fade);
                    verts.Add(new VertexPositionColor(dir * 246f, c));
                    if (i == 0 || j == 0) continue;
                    ushort d = (ushort)(first + i * stride + j), b = (ushort)(d - stride);
                    indices.Add((ushort)(b - 1)); indices.Add(b); indices.Add(d);
                    indices.Add((ushort)(b - 1)); indices.Add(d); indices.Add((ushort)(d - 1));
                }
            }
        }

        private void BuildCrepuscularSunShafts(GraphicsDevice gd)
        {
            Vector3 sunDir = AetherfallRendererAssets.ToSunDirection;
            Vector3 right = Vector3.Normalize(Vector3.Cross(Vector3.Up, sunDir));
            Vector3 up = Vector3.Normalize(Vector3.Cross(sunDir, right));
            Vector3 sunCenter = sunDir * 238f;

            // A dusty shaft emerging from the aureole has no hard transverse cut.
            // Give the inner extinction ramp an actual dark perimeter: the old first
            // row was its brightest sample and began all seven beams on a sharp ring.
            // The lateral penumbra is rounded, rather than two flat gradients joined
            // at a centre crease. Bake it once in solar tangent space for both views.
            ReadOnlySpan<float> depths = stackalloc float[] { 0f, .055f, .15f, .32f, .55f, .78f, 1f };
            ReadOnlySpan<byte> energy = stackalloc byte[] { 0, 36, 94, 117, 87, 33, 0 };
            ReadOnlySpan<float> across = stackalloc float[] { -1f, -.50f, 0f, .50f, 1f };
            // Different clear gaps transmit different amounts of the low key;
            // two longer shafts survive the haze rather than a uniform radial fan.
            ReadOnlySpan<float> throughput = stackalloc float[] { .46f, .88f, .47f, 1f, .70f, .41f, .57f };
            var verts = new List<VertexPositionColor>(7 * depths.Length * across.Length);
            var indices = new List<ushort>(7 * (depths.Length-1) * (across.Length-1) * 6);
            float[] angles = { -0.85f, -0.42f, -0.10f, 0.26f, 0.62f, 1.05f, 2.55f };
            float[] lengths = { 96f, 128f, 112f, 134f, 108f, 92f, 82f };
            float[] halfWidths = { 10f, 15f, 12f, 16f, 11f, 9f, 10f };

            for (int i = 0; i < angles.Length; i++)
            {
                float a = angles[i];
                Vector3 ray = right * MathF.Cos(a) + up * MathF.Sin(a);
                Vector3 side = -right * MathF.Sin(a) + up * MathF.Cos(a);
                int first = verts.Count;
                for (int j = 0; j < depths.Length; j++)
                {
                    float t = depths[j];
                    Vector3 centre = sunCenter + ray * MathHelper.Lerp(3f, lengths[i], t);
                    float width = halfWidths[i] * MathHelper.Lerp(.22f, 1f, t);
                    Color tint = Color.Lerp(new Color(255, 206, 126), new Color(255, 167, 82), t);
                    for (int k = 0; k < across.Length; k++)
                    {
                        float x = across[k], u = 1f - x*x;
                        tint.A = (byte)MathF.Round(energy[j] * throughput[i] * u*u);
                        verts.Add(new VertexPositionColor(centre + side * (width*x), tint));
                        if (j == 0 || k == 0) continue;
                        ushort d = (ushort)(first + j * across.Length + k);
                        ushort b = (ushort)(d - across.Length);
                        indices.Add((ushort)(b-1)); indices.Add(b); indices.Add(d);
                        indices.Add((ushort)(b-1)); indices.Add(d); indices.Add((ushort)(d-1));
                    }
                }
            }

            _sunShaftVb = new VertexBuffer(gd, typeof(VertexPositionColor), verts.Count, BufferUsage.WriteOnly);
            _sunShaftVb.SetData(verts.ToArray());
            _sunShaftIb = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
            _sunShaftIb.SetData(indices.ToArray());
            _sunShaftPrimCount = indices.Count / 3;
        }

        private static void AddBillboardDisc(
            List<VertexPositionColor> verts,
            List<ushort> indices,
            Vector3 center,
            Vector3 right,
            Vector3 up,
            float radius,
            int segments,
            Color centerCol,
            Color edgeCol,
            float featherWidth = 0f)
        {
            ushort centerIdx = (ushort)verts.Count;
            verts.Add(new VertexPositionColor(center, centerCol));

            for (int i = 0; i <= segments; i++)
            {
                float a = (i / (float)segments) * MathF.Tau;
                Vector3 pos = center + (right * MathF.Cos(a) + up * MathF.Sin(a)) * radius;
                verts.Add(new VertexPositionColor(pos, edgeCol));
            }

            for (int i = 0; i < segments; i++)
            {
                indices.Add(centerIdx);
                indices.Add((ushort)(centerIdx + 1 + i));
                indices.Add((ushort)(centerIdx + 2 + i));
            }

            if (featherWidth <= 0f)
                return;

            ushort outer = (ushort)verts.Count;
            Color clearEdge = new(edgeCol.R, edgeCol.G, edgeCol.B, (byte)0);
            for (int i = 0; i <= segments; i++)
            {
                float a = i / (float)segments * MathF.Tau;
                Vector3 pos = center + (right * MathF.Cos(a) + up * MathF.Sin(a)) * (radius + featherWidth);
                verts.Add(new VertexPositionColor(pos, clearEdge));
                if (i == 0) continue;
                ushort before = (ushort)(centerIdx + i), after = (ushort)(before + 1);
                ushort outerAfter = (ushort)(outer + i), outerBefore = (ushort)(outerAfter - 1);
                indices.Add(before); indices.Add(outerBefore); indices.Add(outerAfter);
                indices.Add(before); indices.Add(outerAfter); indices.Add(after);
            }
        }

        // Shared anchor for the textured/fallback lower decks and their precipitation.
        private static (float angle, float elev, float dist) LowCloudCell(int i) => (
            i / 30f * MathF.Tau + MathF.Sin(i * 2.7f) * 0.12f,
            0.12f + (i % 4) * 0.08f + MathF.Cos(i * 1.9f) * 0.03f,
            198f - (i % 3) * 10f);

        // Cloud and shower meshes counter-drift. Evaluate the actual discharge in
        // the shower deck's local coordinates, not against a fixed azimuth or the
        // player's view. Only nearby veils transmit a blue-white component.
        // Keep calm frames as one draw; batch contiguous unlit veils during flashes.
        private readonly Vector3[] _curtainSources = new Vector3[7];

        private void DrawRainCurtains(GraphicsDevice gd, float time, float flash, int card)
        {
            if (flash <= 0f)
            {
                ApplyAndDraw(gd, _skyEffect, _rainCurtainVb, _rainCurtainIb, _rainCurtainPrimitives);
                return;
            }
            Vector3 junction = FlashInLowDeck(time, card);
            Vector3 ambient = _skyEffect.DiffuseColor;
            int batch = 0, per = _rainCurtainPrimitives / _curtainSources.Length;
            for (int i = 0; i < _curtainSources.Length; i++)
            {
                const float reach = 112f;
                float d2 = Vector3.DistanceSquared(junction, _curtainSources[i]);
                if (d2 >= reach * reach) continue;
                float trans = 1f - d2 / (reach * reach);
                ApplyAndDraw(gd, _skyEffect, _rainCurtainVb, _rainCurtainIb, (i - batch) * per, batch * per * 3);
                _skyEffect.DiffuseColor = ambient + new Vector3(.62f, .95f, 1.37f) * (flash * trans * trans);
                ApplyAndDraw(gd, _skyEffect, _rainCurtainVb, _rainCurtainIb, per, i * per * 3);
                _skyEffect.DiffuseColor = ambient;
                batch = i + 1;
            }
            ApplyAndDraw(gd, _skyEffect, _rainCurtainVb, _rainCurtainIb,
                _rainCurtainPrimitives - batch * per, batch * per * 3);
        }

        private void BuildDistantRainCurtains(GraphicsDevice gd)
        {
            // Sparse storm cells below specific low cumulus. Work in the host's
            // tangent plane, rather than screen space: turning, FOV and the lake
            // mirror see the same descending, wind-sheared veil. No per-frame mesh.
            var mesh = new List<VertexPositionColor>();
            var indices = new List<ushort>();
            int source = 0;
            foreach (int i in new[] { 2, 6, 11, 17, 20, 23, 27 })
            {
                var (angle, elev, dist) = LowCloudCell(i);
                Vector3 radial = new(MathF.Cos(angle), 0f, MathF.Sin(angle));
                Vector3 tangent = new(-radial.Z, 0f, radial.X);
                Vector3 center = (radial * MathF.Cos(elev) + Vector3.Up * MathF.Sin(elev)) * dist;
                _curtainSources[source++] = center;
                float half = (32f + i % 5 * 10f) * 0.60f;
                // The same prevailing drift for all cells, projected onto their
                // tangents: looking across the valley must not reverse the wind.
                float shear = Vector3.Dot(tangent, new Vector3(9f, 0f, 2.5f));
                float depth = 30f + (i % 4) * 7f;
                // The source is wide under the cloud and breaks into finer
                // filaments downwind. Soft edges/ends do not draw a hard cone.
                const int across = 23, down = 5;
                int first = mesh.Count;
                for (int y = 0; y <= down; y++)
                {
                    float v = y / (float)down;
                    for (int x = 0; x <= across; x++)
                    {
                        float u = x / (float)across, w = u * 2f - 1f;
                        float cell = .5f + .5f * MathF.Cos(3.5f * MathF.PI * u + i);
                        float strand = .5f + .5f * MathF.Sin(11f * MathF.PI * u + i * 1.7f + .45f * v);
                        float side = MathF.Sin(MathF.PI * u);
                        float length = depth * (.75f + .25f * cell);
                        float opacity = x == 0 || x == across || y == 0 || y == down ? 0f :
                            (.32f + .20f * cell) * side * MathF.Sin(MathF.PI * v) * (.63f + .37f * strand);
                        Vector3 pos = center + tangent * (half * w * (1f - .12f * v) + v * v * shear * (.9f + .2f * cell))
                            - Vector3.Up * (1.5f + v * length);
                        Color air = Color.Lerp(new Color(69, 79, 102), new Color(145, 153, 160), v);
                        mesh.Add(new VertexPositionColor(pos, PremultiplyColor(air, opacity)));
                    }
                }
                for (int y = 0; y < down; y++)
                    for (int x = 0; x < across; x++)
                    {
                        ushort a = (ushort)(first + y * (across + 1) + x), b = (ushort)(a + across + 1);
                        indices.Add(a); indices.Add((ushort)(a + 1)); indices.Add(b);
                        indices.Add(b); indices.Add((ushort)(a + 1)); indices.Add((ushort)(b + 1));
                    }
            }
            _rainCurtainVb = new VertexBuffer(gd, typeof(VertexPositionColor), mesh.Count, BufferUsage.WriteOnly);
            _rainCurtainVb.SetData(mesh.ToArray());
            _rainCurtainIb = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
            _rainCurtainIb.SetData(indices.ToArray());
            _rainCurtainPrimitives = indices.Count / 3;
        }

        // Alpha compositing within the lower bank also needs far-to-near order.
        // Authored cells at 178–198 m overlap in projection; azimuth order can
        // paint a farther card over a nearer one. This shared order was derived
        // by clipping both card silhouettes in ray space. Where the two planes
        // actually cross, retain the original tie order instead of swapping a
        // whole cloud on the basis of its centre. Common deck rotation leaves
        // every relative depth unchanged, including in the lake mirror.
        private static ReadOnlySpan<byte> LowCardOrder => new byte[]
        {
            0, 1, 3, 2, 4, 6, 7, 9, 8, 5, 10, 12, 13, 18, 15,
            14, 11, 16, 19, 17, 21, 22, 20, 23, 24, 25, 27, 28, 26, 29
        };

        private static void BuildTexturedCloudDeck(
            GraphicsDevice gd,
            out VertexBuffer vb,
            out IndexBuffer ib,
            out int primCount,
            bool highDeck)
        {
            const int segs = 12;
            const float innerRatio = 0.62f;

            Vector3 sunDir = AetherfallRendererAssets.ToSunDirection;
            int count = highDeck ? UpperCardCount : 30;

            var verts = new List<VertexPositionColorTexture>(count * (1 + (segs + 1) * 2));
            var indices = new List<ushort>(count * segs * 9);

            for (int slot = 0; slot < count; slot++)
            {
                int i = highDeck ? slot : LowCardOrder[slot];
                var (angle, elev, dist) = highDeck
                    ? (i / (float)count * MathF.Tau + 0.35f, 0.28f + (i % 3) * 0.11f, 222f)
                    : LowCloudCell(i);

                Vector3 dir = new(MathF.Cos(angle) * MathF.Cos(elev), MathF.Sin(elev), MathF.Sin(angle) * MathF.Cos(elev));
                Vector3 center = dir * dist;
                Vector3 tangent = Vector3.Normalize(new Vector3(-dir.Z, 0f, dir.X));
                // Note: Cross(dir, tangent) has negative Y, so sinA > 0 points downward (cloud belly -> larger V),
                // matching RuntimeWaterAndCloudAnimator's sunset under-lighting orientation.
                Vector3 bitangent = Vector3.Normalize(Vector3.Cross(dir, tangent));

                float width = highDeck ? (60f + (i % 4) * 16f) : (44f + (i % 5) * 12f);
                float thickness = highDeck ? (9.5f + (i % 2) * 3.5f) : (15f + (i % 3) * 5.0f);

                // Deterministic tileable UV patch per cloud card so decks look organic without visible repetition
                float uSpan = highDeck ? (1.10f + (i % 3) * 0.22f) : (0.74f + (i % 3) * 0.16f);
                float vSpan = highDeck ? (0.44f + (i % 2) * 0.12f) : (0.62f + (i % 2) * 0.14f);
                float uOrigin = (i * 0.371f + (highDeck ? 0.41f : 0.07f)) % 1f;
                float vOrigin = (i * 0.293f + (highDeck ? 0.19f : 0.53f)) % 1f;

                // Bright directional modulation preserves CloudRuntimeTexture's baked rose/amber/violet detail
                float sunLit = Math.Clamp(Vector3.Dot(dir, sunDir) * 0.5f + 0.5f, 0f, 1f);
                Color sunlitTint = Color.Lerp(
                    new Color(208, 194, 224),
                    new Color(255, 246, 226),
                    MathF.Pow(sunLit, 1.15f));
                Color lowerTint = Color.Lerp(
                    new Color(224, 202, 224),
                    new Color(255, 238, 204),
                    MathF.Pow(sunLit, 1.1f));
                Color upperTint = Color.Lerp(
                    new Color(188, 180, 214),
                    new Color(246, 222, 214),
                    sunLit);

                float coreAlpha = highDeck ? 0.86f : 0.96f;
                float innerAlpha = highDeck ? 0.72f : 0.84f;

                ushort centerIdx = (ushort)verts.Count;
                Vector2 centerUv = new(uOrigin + 0.5f * uSpan, vOrigin + 0.5f * vSpan);
                verts.Add(new VertexPositionColorTexture(center, PremultiplyColor(sunlitTint, coreAlpha), centerUv));

                ushort innerStart = (ushort)verts.Count;
                for (int k = 0; k <= segs; k++)
                {
                    float a = (k / (float)segs) * MathF.Tau;
                    float cosA = MathF.Cos(a);
                    float sinA = MathF.Sin(a);

                    Vector3 p = center + tangent * (cosA * width * innerRatio) + bitangent * (sinA * thickness * innerRatio);
                    Vector2 uv = new(
                        uOrigin + (0.5f + 0.5f * innerRatio * cosA) * uSpan,
                        vOrigin + (0.5f + 0.5f * innerRatio * sinA) * vSpan);
                    Color rimTint = Color.Lerp(upperTint, lowerTint, sinA * 0.5f + 0.5f);
                    verts.Add(new VertexPositionColorTexture(p, PremultiplyColor(rimTint, innerAlpha), uv));
                }

                ushort outerStart = (ushort)verts.Count;
                for (int k = 0; k <= segs; k++)
                {
                    float a = (k / (float)segs) * MathF.Tau;
                    float cosA = MathF.Cos(a);
                    float sinA = MathF.Sin(a);

                    Vector3 p = center + tangent * (cosA * width) + bitangent * (sinA * thickness);
                    Vector2 uv = new(
                        uOrigin + (0.5f + 0.5f * cosA) * uSpan,
                        vOrigin + (0.5f + 0.5f * sinA) * vSpan);
                    verts.Add(new VertexPositionColorTexture(p, Color.Transparent, uv));
                }

                for (int k = 0; k < segs; k++)
                {
                    ushort i0 = (ushort)(innerStart + k);
                    ushort i1 = (ushort)(innerStart + k + 1);
                    ushort o0 = (ushort)(outerStart + k);
                    ushort o1 = (ushort)(outerStart + k + 1);

                    // Core fan
                    indices.Add(centerIdx);
                    indices.Add(i0);
                    indices.Add(i1);

                    // Feathered outer skirt
                    indices.Add(i0);
                    indices.Add(o0);
                    indices.Add(o1);

                    indices.Add(i0);
                    indices.Add(o1);
                    indices.Add(i1);
                }
            }

            vb = new VertexBuffer(gd, typeof(VertexPositionColorTexture), verts.Count, BufferUsage.WriteOnly);
            vb.SetData(verts.ToArray());
            ib = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
            ib.SetData(indices.ToArray());
            primCount = indices.Count / 3;
        }

        private static void BuildFallbackCloudDeck(
            GraphicsDevice gd,
            out VertexBuffer vb,
            out IndexBuffer ib,
            out int primCount,
            bool highDeck)
        {
            var verts = new List<VertexPositionColor>(256);
            var indices = new List<ushort>(384);

            Vector3 sunDir = AetherfallRendererAssets.ToSunDirection;
            int count = highDeck ? UpperCardCount : 30;

            for (int slot = 0; slot < count; slot++)
            {
                int i = highDeck ? slot : LowCardOrder[slot];
                var (angle, elev, dist) = highDeck
                    ? (i / (float)count * MathF.Tau + 0.35f, 0.28f + (i % 3) * 0.11f, 222f)
                    : LowCloudCell(i);

                Vector3 dir = new(MathF.Cos(angle) * MathF.Cos(elev), MathF.Sin(elev), MathF.Sin(angle) * MathF.Cos(elev));
                Vector3 center = dir * dist;
                Vector3 tangent = Vector3.Normalize(new Vector3(-dir.Z, 0f, dir.X));
                Vector3 bitangent = Vector3.Normalize(Vector3.Cross(dir, tangent));

                float width = highDeck ? (46f + (i % 4) * 14f) : (32f + (i % 5) * 10f);
                float thickness = highDeck ? (5.5f + (i % 2) * 2.5f) : (9f + (i % 3) * 3.8f);

                float sunLit = Math.Clamp(Vector3.Dot(dir, sunDir) * 0.5f + 0.5f, 0f, 1f);
                Color goldenUnderbelly = Color.Lerp(
                    new Color(164, 112, 138, highDeck ? (byte)120 : (byte)175),
                    new Color(255, 204, 132, highDeck ? (byte)155 : (byte)215),
                    MathF.Pow(sunLit, 1.25f));
                Color violetTop = Color.Lerp(
                    new Color(68, 52, 86, highDeck ? (byte)95 : (byte)155),
                    new Color(188, 108, 92, highDeck ? (byte)125 : (byte)175),
                    sunLit);

                ushort cIdx = (ushort)verts.Count;
                verts.Add(new VertexPositionColor(center, Color.Lerp(violetTop, goldenUnderbelly, 0.58f)));

                for (int k = 0; k <= 8; k++)
                {
                    float a = (k / 8f) * MathF.Tau;
                    float cx = MathF.Cos(a) * width;
                    float cy = MathF.Sin(a) * thickness;
                    Vector3 p = center + tangent * cx + bitangent * cy;
                    // Positive cy follows the downward bitangent, just as in the textured deck.
                    // A continuous signed latitude also makes the ring seam unambiguous.
                    Color baseCol = Color.Lerp(violetTop, goldenUnderbelly, 0.5f + 0.5f * MathF.Sin(a));
                    verts.Add(new VertexPositionColor(p, new Color(baseCol.R, baseCol.G, baseCol.B, (byte)0)));
                }

                for (int k = 0; k < 8; k++)
                {
                    indices.Add(cIdx);
                    indices.Add((ushort)(cIdx + 1 + k));
                    indices.Add((ushort)(cIdx + 2 + k));
                }
            }

            vb = new VertexBuffer(gd, typeof(VertexPositionColor), verts.Count, BufferUsage.WriteOnly);
            vb.SetData(verts.ToArray());
            ib = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
            ib.SetData(indices.ToArray());
            primCount = indices.Count / 3;
        }

        private static Color PremultiplyColor(Color c, float alpha)
        {
            float a = Math.Clamp(alpha, 0f, 1f);
            byte ab = (byte)Math.Clamp((int)MathF.Round(a * 255f), 0, 255);
            byte r = (byte)Math.Clamp((int)MathF.Round(c.R * a), 0, ab);
            byte g = (byte)Math.Clamp((int)MathF.Round(c.G * a), 0, ab);
            byte b = (byte)Math.Clamp((int)MathF.Round(c.B * a), 0, ab);
            return new Color(r, g, b, ab);
        }

        // CPU-baked once. Only the distant mountain mesh receives this tint;
        // near terrain, HDR exposure and the depth silhouette remain unchanged.
        private static Color DuskRidgeColor(float height, float nearLayer, float forwardScatter,
            float direct, float foldedFace)
        {
            // On the side away from the key the rock receives cool sky fill. Keep the
            // fold field subordinate to actual surface orientation, not a painted ridge stripe.
            Color fill = Color.Lerp(new Color(104, 112, 137), new Color(76, 76, 101), nearLayer);
            Color sunward = Color.Lerp(new Color(165, 141, 135), new Color(169, 114, 94), nearLayer);
            float key = MathHelper.SmoothStep(0f, 1f, Math.Clamp((direct - 0.05f) / 0.83f, 0f, 1f));
            float skyBounce = 0.82f + 0.18f * foldedFace;
            Color face = Color.Lerp(new Color(fill.ToVector3() * skyBounce), sunward, key);

            // A longer, low-lying air column hides more of the rock. Suspended dust
            // catches warm forward-scattered dusk only in the sector facing the shared sun.
            float opticalDepth = 0.22f + 0.58f * (1f - nearLayer) + 0.66f * (1f - height);
            float airAmount = 1f - MathF.Exp(-opticalDepth * (1f + 0.24f * forwardScatter));
            Color air = Color.Lerp(new Color(131, 132, 157), new Color(204, 151, 128), forwardScatter);
            return Color.Lerp(face, air, airAmount);
        }

        private void BuildHorizonRidgeRings(GraphicsDevice gd)
        {
            const int segs = 384;
            const int slopeSteps = 13;
            Vector3 sunDir = AetherfallRendererAssets.ToSunDirection;
            bool directionalAir = Environment.GetEnvironmentVariable("AETHERFALL_DUSK_RIDGES") != "0";
            Vector2 sunAzimuth = Vector2.Normalize(new Vector2(sunDir.X, sunDir.Z));

            var verts = new List<VertexPositionColor>((segs + 1) * (slopeSteps + 1) * 3);
            var wetVerts = directionalAir ? new VertexPositionColor[(segs + 1) * (slopeSteps + 1) * 3] : null;
            var indices = new List<ushort>(segs * slopeSteps * 18);
            _ridgeSummits = new Vector3[3][];

            // On clear evenings the actual crests, not just the local normal,
            // determine where the low sun can reach. Keep an unlit endpoint for
            // each baked vertex; the overcast palette stays independent.
            var leeColors = directionalAir ? new List<Color>(verts.Capacity) : null;

            // Relative row height stretches with each individual peak. A horizontal
            // layer of storm air must instead thin at the same world elevation
            // on a tall summit and in the neighbouring saddle. Sample in 4 m
            // bands, interpolating across them so no contour bands are introduced.
            const float fogBottom = -29f, fogStep = 4f;
            Span<float> wetTransmission = stackalloc float[37];
            // The three fixed ranges have different parallax. Paint the farthest first.
            for (int layer = 0; layer < 3; layer++)
            {
                float radius = 410f - 62f * layer;
                float phase = 0.8f + 1.54f * layer;
                float distanceBlend = layer / 2f;
                if (wetVerts != null)
                    for (int band = 0; band < wetTransmission.Length; band++)
                    {
                        // Keep the old middle-range attenuation at the foot and at
                        // its nominal summit (+56 m); retain each range's air depth.
                        float altitude = band * fogStep / 85f;
                        wetTransmission[band] = MathF.Exp(-(0.16f + 0.82f * (1f - distanceBlend)) * (1.28f - 0.55f * altitude));
                    }
                Color rock = Color.Lerp(new Color(152, 118, 134), new Color(98, 70, 91), distanceBlend);
                Color skyScatter = Color.Lerp(new Color(191, 140, 141), new Color(147, 112, 132), distanceBlend);
                ushort baseStart = (ushort)verts.Count;
                Vector3[] summit = _ridgeSummits[layer] = new Vector3[segs + 1];

                Vector3 SlopePoint(float azimuth, float heightT)
                {
                    float massif = MathF.Sin(azimuth * (5 + layer) + phase) * 0.54f
                        + MathF.Cos(azimuth * 11f - phase) * 0.27f
                        + MathF.Sin(azimuth * 21f + phase * 2f) * 0.15f
                        + MathF.Cos(azimuth * 37f + phase) * 0.07f;
                    float spur = 1f - MathF.Abs(MathF.Sin(azimuth * 28f + phase + (1f - heightT) * 1.12f));
                    float summit = (71f - 15f * layer) + massif * (39f - 5f * layer);
                    float run = radius - (1f - heightT) * (62f + 21f * spur)
                        + MathF.Sin(azimuth * 17f + phase) * 8f;
                    float altitude = MathHelper.Lerp(-29f, summit, heightT)
                        + MathF.Sin(heightT * MathF.PI) * (3f + 8f * spur);
                    // Branching gullies converge downslope. Taper them out at both ends
                    // so the crest still matches the horizon used by the sun visibility test.
                    float drainage = azimuth * 49f + phase + 1.8f * heightT
                        + 0.72f * MathF.Sin(azimuth * 11f - 2.6f * heightT + phase);
                    float channel = 1f - MathF.Abs(MathF.Sin(drainage));
                    run += 10.5f * MathF.Sin(heightT * MathF.PI) * channel * channel;
                    return new Vector3(MathF.Cos(azimuth) * run, altitude, MathF.Sin(azimuth) * run);
                }

                // The old wet skylight knew the local facet normal, but not whether
                // rock rose on BOTH sides of it. Measure short cross-slope horizons
                // from this ring's actual geometry once; never darken the storm air.
                int rows = slopeSteps + 1;
                // Reuse the outgoing vertex array rather than allocating a second mesh.
                if (wetVerts != null)
                    for (int i = 0; i <= segs; i++)
                        for (int row = 0; row < rows; row++)
                            wetVerts[baseStart + i * rows + row].Position = SlopePoint(i * MathF.Tau / segs, row / (float)slopeSteps);

                for (int i = 0; i <= segs; i++)
                {
                    float angle = i * MathF.Tau / segs;
                    float intoSun = MathF.Cos(angle) * sunAzimuth.X + MathF.Sin(angle) * sunAzimuth.Y;
                    float forwardScatter = MathHelper.SmoothStep(0f, 1f, Math.Clamp((intoSun - 0.18f) / 0.80f, 0f, 1f));
                    Color stormAir = wetVerts != null
                        ? Color.Lerp(new Color(108, 133, 138), new Color(147, 145, 145), forwardScatter) : default;
                    for (int row = 0; row <= slopeSteps; row++)
                    {
                        float h = row / (float)slopeSteps;
                        Vector3 p = wetVerts == null ? SlopePoint(angle, h) : wetVerts[baseStart + i * rows + row].Position;
                        if (row == slopeSteps)
                            summit[i] = p;
                        Vector3 crossSlope = SlopePoint(angle + 0.006f, h) - SlopePoint(angle - 0.006f, h);
                        Vector3 climb = SlopePoint(angle, MathF.Min(1f, h + 0.05f))
                            - SlopePoint(angle, MathF.Max(0f, h - 0.05f));
                        Vector3 normal = Vector3.Normalize(Vector3.Cross(crossSlope, climb));
                        float direct = MathF.Max(0f, Vector3.Dot(sunDir, normal));
                        float foldedFace = 0.5f + 0.5f * MathF.Cos(angle * 26f + phase + h * 2.5f);
                        Color mineral = Color.Lerp(rock, new Color(201, 132, 109), direct * 0.37f + foldedFace * 0.09f);
                        float haze = 0.63f - h * 0.40f + (1f - distanceBlend) * 0.13f;
                        // Grazing skylight separates adjacent faces on a backlit ridge.
                        foldedFace = Math.Clamp(0.5f + Vector3.Dot(normal, new Vector3(0.74f, 0.35f, -0.43f)) * 0.5f, 0f, 1f);
                        Color ridgeColor = directionalAir
                            ? DuskRidgeColor(h, distanceBlend, forwardScatter, direct, foldedFace)
                            : Color.Lerp(mineral, skyScatter, haze);
                        if (wetVerts != null)
                        {
                            // Rain extinguishes distant relief before nearby rock. Bake a
                            // shallow, world-anchored layer so turning the camera cannot
                            // move a veil across a fixed summit. The normal sky/flash tint
                            // is still applied at draw time; the clear palette is untouched.
                            // The cool air tends toward the basin storm tint after modulation.
                            float band = Math.Clamp((p.Y - fogBottom) / fogStep, 0f, wetTransmission.Length - 1f);
                            int lower = Math.Min((int)band, wetTransmission.Length - 2);
                            float transmission = MathHelper.Lerp(wetTransmission[lower], wetTransmission[lower + 1], band - lower);
                            // Under a closed cloud deck the illuminating hemisphere is
                            // overhead, not the orange directional key used on dry rock.
                            // Integrate sky exposure over the face normal; the palette
                            // describes damp stone before the existing layer of wet air.
                            float skyView = Math.Clamp(.5f + .5f * normal.Y, 0f, 1f);
                            Color shadedStone = new(77, 78, 94), skyLitStone = new(153, 150, 161);
                            Color wetRock = Color.Lerp(shadedStone, skyLitStone, skyView * skyView);
                            float blocked = ShelteredSky(wetVerts, baseStart, segs, rows, i, row, p);
                            if (blocked > 0f)
                            {
                                // Round the lost radiance: an infinitesimal rise of a
                                // neighbouring shoulder must not darken a full code.
                                float loss = .42f * blocked;
                                wetRock.R -= (byte)MathF.Round(wetRock.R * loss);
                                wetRock.G -= (byte)MathF.Round(wetRock.G * loss);
                                wetRock.B -= (byte)MathF.Round(wetRock.B * loss);
                            }
                            wetVerts[verts.Count] = new VertexPositionColor(p, Color.Lerp(stormAir, wetRock, transmission));
                        }
                        if (leeColors != null)
                            leeColors.Add(DuskRidgeColor(h, distanceBlend, forwardScatter, 0f, foldedFace));
                        verts.Add(new VertexPositionColor(p, ridgeColor));
                    }
                }

                int stride = slopeSteps + 1;
                for (int i = 0; i < segs; i++)
                {
                    for (int row = 0; row < slopeSteps; row++)
                    {
                        ushort b0 = (ushort)(baseStart + i * stride + row);
                        ushort t0 = (ushort)(b0 + 1);
                        ushort b1 = (ushort)(b0 + stride);
                        ushort t1 = (ushort)(b1 + 1);
                        indices.Add(b0);
                        indices.Add(t0);
                        indices.Add(t1);
                        indices.Add(b0);
                        indices.Add(t1);
                        indices.Add(b1);
                    }
                }
            }

            if (leeColors != null)
                BakeRidgeLee(verts, indices, leeColors, sunDir);
            _ridgeVb = new VertexBuffer(gd, typeof(VertexPositionColor), verts.Count, BufferUsage.WriteOnly);
            _ridgeVb.SetData(verts.ToArray());
            if (wetVerts != null)
            {
                _wetRidgeVb = new VertexBuffer(gd, typeof(VertexPositionColor), wetVerts.Length, BufferUsage.WriteOnly);
                _wetRidgeVb.SetData(wetVerts);
            }
            _ridgeIb = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
            _ridgeIb.SetData(indices.ToArray());
            _ridgePrimCount = indices.Count / 3;
        }

        // Sin²(elevation) is the cosine-weighted sky fraction below a horizon.
        // Use the lesser of the two lateral horizons: flat faces, oblique ramps
        // and projecting spurs with even one open side keep their old exposure.
        // This is a bounded local sky-view approximation, not a baked black line.
        private static float ShelteredSky(VertexPositionColor[] profile, int first, int segments, int rows, int i, int row, Vector3 p)
        {
            float left = 0f, right = 0f;
            for (int stride = 1; stride <= 16; stride *= 2)
            {
                Vector3 a = profile[first + ((i + segments - stride) % segments) * rows + row].Position - p;
                Vector3 b = profile[first + ((i + stride) % segments) * rows + row].Position - p;
                if (a.Y > 0f) left = MathF.Max(left, a.Y * a.Y / a.LengthSquared());
                if (b.Y > 0f) right = MathF.Max(right, b.Y * b.Y / b.LengthSquared());
            }
            return MathF.Min(left, right);
        }

        // Build a short-lived solar-space grid over the actual indexed mountain
        // triangles. A crest-only test invents blockers beyond a range's foot.
        // No depth-map texture, per-frame ray tracing or additional draw pass.
        private static void BakeRidgeLee(List<VertexPositionColor> mesh, List<ushort> indices,
            List<Color> lee, Vector3 sun)
        {
            // Bucket the receivers, not the faces. Each live receiver belongs
            // to just one cell. Once a face blocks its ray, unlink it for
            // the rest of that tap; blocker identity is not part of the bake.
            const int nx = 128, ny = 64;
            var first = new int[nx * ny];
            var next = new int[mesh.Count];
            var projected = new Vector3[mesh.Count];
            var samples = new byte[mesh.Count];
            Vector3 side = Vector3.Normalize(new Vector3(-sun.Z, 0f, sun.X));
            Vector3 rise = Vector3.Cross(side, sun);
            // Reject a false centre shadow first; near the silhouette the upper
            // and lower rays span the visible dusk sun, softening its boundary.
            for (int tap = 0; tap < 3; tap++)
            {
                Vector3 light = tap == 0 ? sun :
                    Vector3.Normalize(sun + rise * (tap == 1 ? .010f : -.010f));
                Vector3 up = Vector3.Cross(side, light);
                float xmin = float.MaxValue, ymin = float.MaxValue;
                float xmax = float.MinValue, ymax = float.MinValue;
                for (int j = 0; j < mesh.Count; j++)
                {
                    Vector3 v = mesh[j].Position;
                    var p = new Vector3(Vector3.Dot(v, side), Vector3.Dot(v, up), Vector3.Dot(v, light));
                    projected[j] = p;
                    xmin = MathF.Min(xmin, p.X); xmax = MathF.Max(xmax, p.X);
                    ymin = MathF.Min(ymin, p.Y); ymax = MathF.Max(ymax, p.Y);
                }
                float sx = nx / (xmax - xmin), sy = ny / (ymax - ymin);
                int X(float x) => Math.Clamp((int)((x - xmin) * sx), 0, nx - 1);
                int Y(float y) => Math.Clamp((int)((y - ymin) * sy), 0, ny - 1);
                Array.Fill(first, -1);
                for (int j = 0; j < mesh.Count; j++)
                {
                    if (lee[j] == mesh[j].Color || (tap != 0 && samples[j] == 0)) continue;
                    Vector3 p = projected[j];
                    int cell = Y(p.Y) * nx + X(p.X);
                    next[j] = first[cell];
                    first[cell] = j;
                }
                for (int k = 0; k < indices.Count; k += 3)
                {
                    Vector3 a = projected[indices[k]], pb = projected[indices[k + 1]], pc = projected[indices[k + 2]];
                    Vector3 b = pb - a, c = pc - a;
                    float det = b.X * c.Y - b.Y * c.X;
                    if (MathF.Abs(det) < .0001f) continue;
                    int x0 = X(MathF.Min(a.X, MathF.Min(pb.X, pc.X))), x1 = X(MathF.Max(a.X, MathF.Max(pb.X, pc.X)));
                    int y0 = Y(MathF.Min(a.Y, MathF.Min(pb.Y, pc.Y))), y1 = Y(MathF.Max(a.Y, MathF.Max(pb.Y, pc.Y)));
                    for (int y = y0; y <= y1; y++)
                        for (int cell = y * nx + x0, end = y * nx + x1; cell <= end; cell++)
                        {
                            int prev = -1;
                            for (int j = first[cell]; j >= 0; j = next[j])
                            {
                                Vector3 q = projected[j] - a;
                                float u = (q.X * c.Y - q.Y * c.X) / det, v = (b.X * q.Y - b.Y * q.X) / det;
                                if (u >= 0f && v >= 0f && u + v <= 1f && u * b.Z + v * c.Z > q.Z + 1f)
                                {
                                    samples[j]++;
                                    if (prev < 0) first[cell] = next[j];
                                    else next[prev] = next[j];
                                }
                                else prev = j;
                            }
                        }
                }
            }
            for (int j = 0; j < mesh.Count; j++)
                if (samples[j] != 0)
                {
                    var v = mesh[j];
                    v.Color = Color.Lerp(v.Color, lee[j], samples[j] / 3f);
                    mesh[j] = v;
                }
        }

        internal float SunVisibility(Vector3 eye, Vector3 direction)
        {
            if (_ridgeSummits == null)
                return 1f;

            float visibility = 1f;
            foreach (Vector3[] ridge in _ridgeSummits)
            {
                for (int i = 0; i < ridge.Length - 1; i++)
                {
                    Vector3 fromEye = ridge[i] - eye;
                    Vector3 segment = ridge[i + 1] - ridge[i];
                    float determinant = CrossXZ(direction, segment);
                    if (MathF.Abs(determinant) < 1e-5f)
                        continue;
                    float onRay = CrossXZ(fromEye, segment) / determinant;
                    float onEdge = CrossXZ(fromEye, direction) / determinant;
                    if (onRay <= 0f || onEdge < 0f || onEdge > 1f)
                        continue;

                    // Account for the finite size of the sun as it slides behind the crest.
                    float clearance = direction.Y * onRay - (fromEye.Y + segment.Y * onEdge);
                    float sunRadius = onRay * 0.007f;
                    visibility = MathF.Min(visibility, MathHelper.SmoothStep(0f, 1f,
                        Math.Clamp((clearance + sunRadius) / (2f * sunRadius), 0f, 1f)));
                    break;
                }
            }
            return visibility;
        }

        private static float CrossXZ(Vector3 a, Vector3 b) => a.X * b.Z - a.Z * b.X;

        private void BuildValleyMistRibbons(GraphicsDevice gd)
        {
            var verts = new List<VertexPositionColor>(640);
            var indices = new List<ushort>(3500);

            // Soft layered horizontal mist sheets hovering over the central waterfall lake basin
            (float x, float y, float z, float rx, float rz, Color col)[] sheets =
            {
                (0f, CanyonTerrain.WaterLevel + 1.35f, 8f, 26f, 16f, new Color(235, 176, 138, 56)),
                (-6f, CanyonTerrain.WaterLevel + 2.30f, -8f, 28f, 18f, new Color(176, 146, 178, 50)),
                (14f, CanyonTerrain.WaterLevel + 1.80f, -4f, 18f, 14f, new Color(196, 224, 232, 62)), // Waterfall spray mist
                (2f, CanyonTerrain.WaterLevel + 3.40f, -34f, 24f, 15f, new Color(224, 166, 136, 44)),
                (-16f, CanyonTerrain.WaterLevel + 1.55f, 16f, 22f, 15f, new Color(164, 138, 192, 48)),
                (8f, CanyonTerrain.WaterLevel + 2.85f, -20f, 25f, 17f, new Color(242, 162, 132, 46))
            };

            const int segs = 24;
            const int rings = 4;
            for (int s = 0; s < sheets.Length; s++)
            {
                var sh = sheets[s];
                ushort center = (ushort)verts.Count;
                float opacity = sh.col.A / 255f * 0.73f;
                float bulge = 0.65f + 0.23f * (s % 3);
                verts.Add(new VertexPositionColor(new Vector3(sh.x, sh.y + bulge, sh.z),
                    PremultiplyColor(sh.col, opacity)));

                // Rounded, feathered lobes avoid the straight bands a single
                // semitransparent plane produces near eye height.
                for (int ring = 1; ring <= rings; ring++)
                {
                    float r = ring / (float)rings;
                    float envelope = 1f - r * r;
                    for (int i = 0; i < segs; i++)
                    {
                        float a = i * MathF.Tau / segs;
                        float lobe = 0.91f + 0.09f * MathF.Cos(a * 3f + s * 1.3f + r);
                        float wave = MathF.Sin(a * 2f + s + r * 1.7f) * r * 0.70f;
                        Vector3 p = new(sh.x + MathF.Cos(a) * sh.rx * lobe * r,
                            sh.y + bulge * envelope + wave,
                            sh.z + MathF.Sin(a) * sh.rz * lobe * r);
                        float feather = envelope * envelope * (0.87f + 0.13f * MathF.Cos(a * 5f - r * 3f + s));
                        verts.Add(new VertexPositionColor(p, PremultiplyColor(sh.col, opacity * feather)));
                    }
                }

                for (int i = 0; i < segs; i++)
                {
                    int next = (i + 1) % segs;
                    indices.Add(center);
                    indices.Add((ushort)(center + 1 + i));
                    indices.Add((ushort)(center + 1 + next));
                    for (int ring = 1; ring < rings; ring++)
                    {
                        int inner = center + 1 + (ring - 1) * segs;
                        int outer = inner + segs;
                        indices.Add((ushort)(inner + i));
                        indices.Add((ushort)(outer + i));
                        indices.Add((ushort)(outer + next));
                        indices.Add((ushort)(inner + i));
                        indices.Add((ushort)(outer + next));
                        indices.Add((ushort)(inner + next));
                    }
                }
            }

            _valleyMistVb = new VertexBuffer(gd, typeof(VertexPositionColor), verts.Count, BufferUsage.WriteOnly);
            _valleyMistVb.SetData(verts.ToArray());
            _valleyMistIb = new IndexBuffer(gd, IndexElementSize.SixteenBits, indices.Count, BufferUsage.WriteOnly);
            _valleyMistIb.SetData(indices.ToArray());
            _valleyMistPrimCount = indices.Count / 3;
        }

        public void Dispose()
        {
            _lastCloudSamplingMode = -1;

            _skyEffect?.Dispose();
            _skyEffect = null;

            if (_cloudEffect != null)
            {
                if (!_cloudEffect.IsDisposed)
                {
                    _cloudEffect.Texture = null;
                    _cloudEffect.Dispose();
                }
                _cloudEffect = null;
            }

            _mistEffect?.Dispose();
            _mistEffect = null;

            _domeVb?.Dispose(); _domeVb = null;
            _rainSkyVb?.Dispose(); _rainSkyVb = null;
            _domeIb?.Dispose(); _domeIb = null;
            _domePrimCount = 0;

            _starVb?.Dispose(); _starVb = null;
            _starIb?.Dispose(); _starIb = null;
            _starPrimCount = 0;

            _sunVb?.Dispose(); _sunVb = null;
            _sunIb?.Dispose(); _sunIb = null;
            _sunPrimCount = 0;

            _sunShaftVb?.Dispose(); _sunShaftVb = null;
            _sunShaftIb?.Dispose(); _sunShaftIb = null;
            _sunShaftPrimCount = 0;

            _rainCurtainVb?.Dispose(); _rainCurtainVb = null;
            _rainCurtainIb?.Dispose(); _rainCurtainIb = null;
            _rainCurtainPrimitives = 0;
            _cloudLowVb?.Dispose(); _cloudLowVb = null;
            _cloudLowIb?.Dispose(); _cloudLowIb = null;
            _cloudLowPrimCount = 0;

            _cloudHighVb?.Dispose(); _cloudHighVb = null;
            _cloudHighIb?.Dispose(); _cloudHighIb = null;
            _cloudHighPrimCount = 0;

            _cloudLowFallbackVb?.Dispose(); _cloudLowFallbackVb = null;
            _cloudLowFallbackIb?.Dispose(); _cloudLowFallbackIb = null;
            _cloudLowFallbackPrimCount = 0;

            _cloudHighFallbackVb?.Dispose(); _cloudHighFallbackVb = null;
            _cloudHighFallbackIb?.Dispose(); _cloudHighFallbackIb = null;
            _cloudHighFallbackPrimCount = 0;

            _ridgeVb?.Dispose(); _ridgeVb = null;
            _wetRidgeVb?.Dispose(); _wetRidgeVb = null;
            _ridgeIb?.Dispose(); _ridgeIb = null;
            _ridgePrimCount = 0;
            _ridgeSummits = null;

            _valleyMistVb?.Dispose(); _valleyMistVb = null;
            _valleyMistIb?.Dispose(); _valleyMistIb = null;
            _valleyMistPrimCount = 0;
        }
    }
}
