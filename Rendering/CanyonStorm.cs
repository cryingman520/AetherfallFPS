using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.World;

namespace AetherfallFPS.Rendering
{
    internal sealed class CanyonStorm : IDisposable
    {
        private const int DropCount = 780;
        private const int RippleCount = 112;
        private const int Segments = 12;
        private const float Span = 54f;
        private const float HorizontalFadeBand = 1.8f;
        private const float WindBase = 3.1f;
        private const float WindGust = 1.4f;
        private const float WindRate = 1.8f;
        // DrawWaterAnimated's two wave amplitudes sum to 0.117 m.
        private const float RippleWaveBound = 0.12f;
        private const float RippleSurfaceLift = 0.010f;
        private const float ImpactScatter = 1.15f;
        private const float RippleFullDepth = 0.42f;
        private const float RippleFadeEndDepth = 0.08f;
        private static readonly Vector3[] RippleDirections = BuildRippleDirections();
        // A face midpoint lies just inside a true circle. Use fixed world-space
        // directions so subdivision never swims when the player turns.
        private static readonly Vector3[] RippleMidDirections = BuildRippleMidDirections();
        private readonly Vector4[] _drops = new Vector4[DropCount];
        private readonly Vector3[] _ripples = new Vector3[RippleCount];
        private readonly bool[] _canScatter = new bool[RippleCount];
        private readonly ushort[] _shoreArcs = new ushort[RippleCount];
        private readonly bool[] _ripplesNearShore = new bool[RippleCount];
        private const int EaveOutletCount = 8, TempleOutletCount = 6;
        private readonly Vector3[] _eaveOutlets = new Vector3[EaveOutletCount];
        private readonly float[] _shoreFallTimes = new float[EaveOutletCount];
        private readonly Vector3[] _shoreSplashEnds = new Vector3[EaveOutletCount * SplashFan];
        private readonly Vector3[] _templeOutlets = new Vector3[TempleOutletCount];
        // The impact clock is independent of the next bead gathering at the lip:
        // a late splashlet can still be falling when the roof clock wraps.
        private const int SplashFan = 4;
        private readonly float[] _templeFallTimes = new float[TempleOutletCount];
        private readonly Vector3[] _templeSplashEnds = new Vector3[TempleOutletCount * SplashFan];
        private readonly float[] _templePeriods = new float[TempleOutletCount];
        private readonly VertexPositionColor[] _rainVertices = new VertexPositionColor[(DropCount + EaveOutletCount * (2 + SplashFan) + TempleOutletCount * (1 + SplashFan)) * 6];
        private readonly VertexPositionColor[] _rippleVertices;
        private readonly BasicEffect _effect;

        private readonly CanyonTerrain _terrain;
        private readonly CanyonPropsBuilder _props;

        private readonly BoundingBox _shoreLintel, _templeLintel;

        public CanyonStorm(GraphicsDevice gd, CanyonTerrain terrain, CanyonPropsBuilder props)
        {
            _terrain = terrain;
            _props = props;
            _shoreLintel = props.ShoreRainLintel;
            _templeLintel = props.TempleRainLintel;
            // The four inner mortar joints of the shore arch end at these X
            // offsets on its soffit (AddShoreArchLintel). Avoid both pillars.
            ReadOnlySpan<float> joints = stackalloc float[] { -2.86f, -.72f, .72f, 2.86f };
            for (int i = 0; i < EaveOutletCount; i++)
            {
                float x = (_shoreLintel.Min.X + _shoreLintel.Max.X) * .5f + joints[i % 4];
                float z = i < 4 ? _shoreLintel.Min.Z : _shoreLintel.Max.Z;
                float floor = CanyonTerrain.SampleRenderedHeight(x, z);
                if (_terrain.TryLakeSurfaceHeight(x, z, out _))
                    floor = MathF.Max(floor, CanyonTerrain.WaterLevel + RippleWaveBound);
                _eaveOutlets[i] = new Vector3(x, floor, z);
                // Concentrated roof drops strike the gravel between the flagstone
                // rows. Do not use a hard-ground splash over the animated lake.
                bool dryBed = !_terrain.TryLakeSurfaceHeight(x, z, out _) ||
                    floor > CanyonTerrain.WaterLevel + RippleWaveBound;
                _shoreFallTimes[i] = dryBed
                    ? MathF.Sqrt(MathF.Max(0f, _shoreLintel.Min.Y - .004f - floor) / 4.9f) : -1f;
                for (int k = 0; k < SplashFan; k++)
                {
                    // Keep the landing fan narrow across the gaps between pavers.
                    float angle = .42f + i * 1.63f + k * MathHelper.PiOver2;
                    float run = (.81f + .10f * ((i + k) % 3)) * SplashLife(i, k);
                    float ex = x + run * MathF.Cos(angle), ez = z + run * MathF.Sin(angle);
                    _shoreSplashEnds[i * SplashFan + k] = new Vector3(ex, CanyonTerrain.SampleRenderedHeight(ex, ez), ez);
                }
            }
            // The meridian lintel's central panel is 3.26 m across. Collect at
            // its two seams on both lips and at the two outer approach corners;
            // keep the threshold open instead of raining through its overhead slab.
            for (int i = 0; i < TempleOutletCount; ++i)
            {
                float side = (i & 1) == 0 ? -1f : 1f;
                float halfX = (_templeLintel.Max.X - _templeLintel.Min.X) * .5f;
                float x = (_templeLintel.Min.X + _templeLintel.Max.X) * .5f + side * (i < 4 ? 1.63f : halfX - .08f);
                float z = i < 2 ? _templeLintel.Min.Z : _templeLintel.Max.Z;
                float floor = CanyonTerrain.SampleRenderedHeight(x, z);
                _templeOutlets[i] = new Vector3(x, floor, z);
                _templeFallTimes[i] = MathF.Sqrt(MathF.Max(0f, _templeLintel.Min.Y - .004f - floor) / 4.9f);
                for (int k = 0; k < SplashFan; k++)
                {
                    float angle = i * 1.37f + k * MathHelper.PiOver2 + .26f * ((i + k) % 3);
                    float run = (.96f + .14f * ((i + k) % 3)) * SplashLife(i, k);
                    float ex = x + run * MathF.Cos(angle), ez = z + run * MathF.Sin(angle);
                    _templeSplashEnds[i * SplashFan + k] = new Vector3(ex, CanyonTerrain.SampleRenderedHeight(ex, ez), ez);
                }
                // Give every drop time to reach the sloping apron before the
                // next bead gathers. A shared timer would reset some in midair.
                _templePeriods[i] = MathF.Sqrt(MathF.Max(0f, _templeLintel.Min.Y - floor) / 4.9f)
                    + .18f + ((i * 5) % 7) * .047f;
            }
            var random = new Random(8149);
            for (int i = 0; i < _drops.Length; i++)
                _drops[i] = new Vector4(random.NextSingle() * Span, random.NextSingle(),
                    random.NextSingle() * Span, random.NextSingle());
            int count = 0;
            for (int attempt = 0; attempt < 2200 && count < _ripples.Length; attempt++)
            {
                float x = random.NextSingle() * 48f - 24f;
                float z = random.NextSingle() * 48f - 24f;
                if (CanyonTerrain.SampleHeight(x, z) < CanyonTerrain.WaterLevel - 0.08f)
                {
                    float seed = random.NextSingle();
                    _ripples[count] = new Vector3(x, seed, z);
                    float reach = 0.07f + (0.64f + seed * 0.27f);
                    _ripplesNearShore[count] = RippleTouchesShallowBed(x, z, reach);
                    if (_ripplesNearShore[count])
                        _shoreArcs[count] = ShoreArcMask(x, z, reach);
                    _canScatter[count] = !_ripplesNearShore[count] &&
                        !RippleTouchesShallowBed(x, z, reach + ImpactScatter);
                    count++;
                }
            }

            int deepCount = 0;
            for (int i = 0; i < count; i++)
                if (!_ripplesNearShore[i]) deepCount++;
            _rippleVertices = new VertexPositionColor[(count + deepCount) * Segments * 6];

            _effect = new BasicEffect(gd) { VertexColorEnabled = true };
        }

        public static float Lightning(float time)
        {
            float cycle = Wrap(time + 3f, 17f);
            return Strike(cycle, 8.2f, 0.28f) * 0.52f
                + Strike(cycle, 8.58f, 0.42f) * 0.29f;
        }

        private static float Strike(float cycle, float onset, float duration)
        {
            float age = cycle - onset;
            if (age < 0f || age >= duration)
                return 0f;
            float envelope = 1f - age / duration;
            return MathF.Min(age * 55f, 1f) * envelope * envelope;
        }

        public static void LightSurface(BasicEffect effect, bool wet, float flash, Vector3 ambient,
            float fogStart, float fogEnd, Vector3 fog) =>
            ApplySurfaceLight(effect, wet, flash, ambient, fogStart, fogEnd, fog, false);

        private static void ApplySurfaceLight(BasicEffect effect, bool wet, float flash, Vector3 ambient,
            float fogStart, float fogEnd, Vector3 fog, bool overcastKey)
        {
            effect.FogStart = wet ? fogStart * 0.54f : fogStart;
            effect.FogEnd = wet ? fogEnd * 0.81f : fogEnd;
            effect.FogColor = wet ? new Vector3(0.31f + flash * 0.18f, 0.35f + flash * 0.17f, 0.43f + flash * 0.17f) : fog;
            effect.AmbientLightColor = wet ? new Vector3(0.37f, 0.40f, 0.48f) + new Vector3(0.45f, 0.50f, 0.66f) * flash : ambient;
            // In the rain a bright break in the overcast lights the cut, not
            // the orange direct sun. Preserve key luminance (within 0.1%) and
            // facet contrast; do not recolour the albedo, shadows or sky.
            effect.DirectionalLight0.DiffuseColor = !wet ? new Vector3(1.08f, 0.78f, 0.50f)
                : overcastKey ? new Vector3(.53f, .55f, .62f) : new Vector3(.72f, .52f, .36f);
        }

        public static void LightStone(BasicEffect effect, bool wet, float flash, bool qualitySupportsSpecular,
            Vector3 ambient, float fogStart, float fogEnd, Vector3 fog, bool ground)
        {
            // The same broad break in the overcast illuminates the ground AND
            // the masonry touching it. Preserve the material albedo and warm
            // local gate lights; do not apply a second sunset to the rock key.
            // The high-tier wet-stone shader reads this very BasicEffect color.
            ApplySurfaceLight(effect, wet, flash, ambient, fogStart, fogEnd, fog, qualitySupportsSpecular);
            // The canyon's distant contours remain visible through storm haze.
            if (ground)
            {
                if (wet) effect.FogEnd = fogEnd * 1.25f;
                // The storm sky lights upward-facing ledges more strongly than
                // the lee side of the cut. Move part of the original, uniform
                // flash into the existing cool sky-fill lobe. Do not brighten
                // even a normal facing that light above the old flash envelope.
                // Restore the fill on the next frame, including a dry toggle.
                Vector3 skyFill = new(0.28f, 0.34f, 0.50f);
                if (wet && qualitySupportsSpecular)
                {
                    // An overcast shelf still receives more light from the open
                    // sky than the opposite cut. Transfer some uniform ambient
                    // into the existing sky lobe. Mean cosine across its lit
                    // hemisphere is 1/2: facing and grazing facets gain/lose
                    // equal amounts, while a level path still catches the sky.
                    // World normals drive this, not view direction or height.
                    Vector3 skylight = new(0.14f, 0.17f, 0.20f);
                    effect.AmbientLightColor -= skylight * 0.5f;
                    skyFill += skylight;
                }
                if (wet && flash > 0f)
                {
                    Vector3 directed = new Vector3(0.34f, 0.38f, 0.50f) * flash;
                    effect.AmbientLightColor -= directed;
                    skyFill += directed;
                }
                effect.DirectionalLight1.DiffuseColor = skyFill;
            }
            effect.PreferPerPixelLighting = wet && qualitySupportsSpecular;
            effect.DiffuseColor = wet ? new Vector3(0.78f, 0.81f, 0.87f) : Vector3.One;
            effect.SpecularPower = wet ? 54f : 16f;
            effect.SpecularColor = wet ? new Vector3(0.62f, 0.55f, 0.47f) : ground ? Vector3.Zero : Vector3.One;
            // A sky discharge should sweep the wet facets facing the cool sky,
            // not strengthen the low sunset glint on a different facet.
            // Keep the original warm base and the exact flash energy per channel;
            // reuse the existing sky lobe and clear it after a strike or dry cut.
            effect.DirectionalLight0.SpecularColor = wet
                ? new Vector3(0.53f, 0.36f, 0.24f)
                : new Vector3(0.18f, 0.12f, 0.08f);
            effect.DirectionalLight1.SpecularColor = wet && flash > 0f
                ? new Vector3(0.25f, 0.36f, 0.52f) * flash : Vector3.Zero;
        }

        public void Draw(GraphicsDevice gd, Matrix view, Matrix projection, Vector3 eye, float time, float flash, int quality)
        {
            gd.DepthStencilState = DepthStencilState.DepthRead;
            gd.RasterizerState = RasterizerState.CullNone;
            gd.BlendState = BlendState.NonPremultiplied;
            _effect.View = view;
            _effect.Projection = projection;

            Matrix viewProjection = view * projection;
            int rain = FillRain(view, viewProjection, eye, time, flash, quality);
            if (quality >= 1)
            {
                rain = AppendEaveRunoff(viewProjection, eye, time, flash, rain, false);
                rain = AppendEaveRunoff(viewProjection, eye, time, flash, rain, true);
            }
            int ripples = quality >= 1 ? FillRipples(eye, time, viewProjection, flash) : 0;
            foreach (EffectPass pass in _effect.CurrentTechnique.Passes)
            {
                pass.Apply();
                if (ripples > 0)
                    gd.DrawUserPrimitives(PrimitiveType.TriangleList, _rippleVertices, 0, ripples / 3);
                if (rain > 0)
                    gd.DrawUserPrimitives(PrimitiveType.TriangleList, _rainVertices, 0, rain / 3);
            }
        }

        private int FillRain(Matrix view, Matrix viewProjection, Vector3 eye, float time, float flash, int quality)
        {
            var right = new Vector3(view.M11, view.M21, view.M31);
            var forward = -new Vector3(view.M13, view.M23, view.M33);
            // Bound the entire streak about its original tip, including both billboard
            // widths. At <= 34m: width <= .030m, height <= .78m, |wind.X| <= 4.5,
            // wind.Z = .75 and fallSpeed >= 13. Shore clipping only shortens it.
            const float dx = 0.34f, dy = 0.82f, dz = 0.10f;
            float padW = dx * MathF.Abs(viewProjection.M14) + dy * MathF.Abs(viewProjection.M24)
                + dz * MathF.Abs(viewProjection.M34) + 0.01f;
            float padX = padW + dx * MathF.Abs(viewProjection.M11) + dy * MathF.Abs(viewProjection.M21) + dz * MathF.Abs(viewProjection.M31);
            float padY = padW + dx * MathF.Abs(viewProjection.M12) + dy * MathF.Abs(viewProjection.M22) + dz * MathF.Abs(viewProjection.M32);
            float gustPhase = time * WindRate;
            var wind = new Vector2(WindBase + MathF.Sin(gustPhase) * WindGust, 0.75f);
            float travelX = IntegratedTravelX(time, gustPhase);
            bool nearShoreArch = NearLintel(_shoreLintel, eye), nearTempleArch = NearLintel(_templeLintel, eye);
            float gustCos = nearShoreArch || nearTempleArch ? MathF.Cos(gustPhase) : 0f;
            // A small amber key on rain passing the suspended west waystone.
            // Match the rendered crystal's hover; never warm the whole rain field.
            Vector3 lamp = _props.WaypointWorldPosition;
            const float lightRange = 6f;
            bool nearLamp = quality >= 1 && Vector3.DistanceSquared(eye, lamp) < 41f * 41f;
            if (nearLamp) lamp.Y += MathF.Sin(time * 2.4f + 1.1f) * .28f;
            // The floating sanctuary receiver lights only drops in its immediate
            // vicinity. It can move .55 m vertically, so keep a conservative
            // eye-to-rest-centre gate outside the 34 m rain cutoff plus the 7 m shell.
            Vector3 temple = _props.BeaconWorldPosition;
            const float templeRange = 7f;
            bool nearTemple = quality >= 1 && Vector3.DistanceSquared(eye, temple) < 42f * 42f;
            if (nearTemple) temple.Y += MathF.Sin(time * 1.9f) * .55f;
            // The signal lamps already light the stone and the viewmodel; let rain
            // crossing their visible apertures take that same red/amber/teal key.
            // Broad phase only: the source's actual radius, falloff, phase pulse and
            // occlusion come from the same lookup as the viewmodel, not this box.
            bool nearGate = quality >= 1 && MathF.Abs(eye.Z - CanyonApproach.TriggerZ) < 42f &&
                MathF.Abs(eye.X) < 45f;
            int cursor = 0;
            int count = quality == 0 ? 240 : quality == 1 ? 460 : DropCount;
            // Look through the drops toward the actual discharge and its light is
            // scattered forward. On the opposite bank only its diffuse sky fill
            // remains. Use the world-space sightline to each drop, not camera yaw:
            // panning cannot change the brightness of a stationary drop.
            bool useFlashPhase = flash > 0f && quality >= 1;
            Vector3 strike = useFlashPhase ? TwilightSkyRenderer.LightningDirection(time) : Vector3.Zero;

            for (int i = 0; i < count; i++)
            {
                Vector4 seed = _drops[i];
                float fallSpeed = 13f + seed.W * 6f;
                float fall = Wrap(seed.Y * 12f - time * fallSpeed - eye.Y, 12f);
                var offset = new Vector3(Wrap(seed.X + travelX - eye.X, Span) - Span * 0.5f,
                    fall - 3.2f, Wrap(seed.Z + wind.Y * time - eye.Z, Span) - Span * 0.5f);
                float distance = Vector3.Dot(offset, forward);
                if (distance <= 0f || distance > 34f)
                    continue;

                Vector3 tip = eye + offset;
                Vector4 clip = Vector4.Transform(tip, viewProjection);
                if (MathF.Abs(clip.X) > clip.W + padX || MathF.Abs(clip.Y) > clip.W + padY)
                    continue;

                // The view-space depth controls width on the projection plane, but
                // turning the camera does not bring this raindrop closer to the eye.
                // Fade distant rain by world-space range, not by its screen position.
                float rangeSq = offset.LengthSquared();
                if (rangeSq >= 34f * 34f)
                    continue;
                float farFade = rangeSq <= 12f * 12f ? 1f : (34f - MathF.Sqrt(rangeSq)) / 22f;
                // Use the same physical eye distance at both ends of the field.
                // A streak at the side of a wide view is no nearer than when
                // looked at directly. Keep a short projection guard only for
                // tips in front of the eye but inside the nominal near plane.
                const float fullNear = .65f + 1f / 1.2f;
                float nearFade = rangeSq >= fullNear * fullNear ? 1f
                    : Math.Clamp((MathF.Sqrt(rangeSq) - .65f) * 1.2f, 0f, 1f);
                if (distance < .25f) nearFade *= distance * 4f;
                float fade = nearFade
                    * farFade
                    * Math.Clamp(MathF.Min(fall, 12f - fall) * 1.5f, 0f, 1f);
                fade *= HorizontalRecycleFade(offset.X, offset.Z);
                float dropFlash = flash;
                if (useFlashPhase)
                {
                    float cosine = Vector3.Dot(offset, strike) / MathF.Sqrt(MathF.Max(rangeSq, 1e-8f));
                    float phase = Math.Clamp((cosine + 0.25f) / 1.10f, 0f, 1f);
                    dropFlash *= 0.35f + 0.65f * (phase * phase * (3f - 2f * phase));
                }
                byte opacity = (byte)((28f + 22f * seed.W + dropFlash * 46f) * fade);
                if (opacity < 3)
                    continue;

                // Keep the authored streak height, but follow this seed's actual
                // trajectory. Fast drops travel less sideways per vertical metre.
                float streakHeight = 15f * (0.023f + seed.W * 0.029f);
                float streakTime = streakHeight / fallSpeed;
                Vector3 tail = tip + new Vector3(-wind.X * streakTime, streakHeight, -wind.Y * streakTime);
                // Follow the drop upstream to the actual top of an opaque lintel. Wind
                // shifts the sheltered strip downwind; the open space beside it stays wet.
                float roof = nearShoreArch && HitsLintel(_shoreLintel, tip, fallSpeed, gustPhase, gustCos)
                    ? _shoreLintel.Max.Y : nearTempleArch && HitsLintel(_templeLintel, tip, fallSpeed, gustPhase, gustCos)
                    ? _templeLintel.Max.Y : float.NegativeInfinity;
                // Preserve the original waterline and roof-contact ribbons. Their
                // horizontal width can't put a new rain corner under the surface.
                Vector3 across = right;
                if (tip.Y > CanyonTerrain.WaterLevel + RippleWaveBound + 0.035f && tip.Y >= roof)
                {
                    // Oblique and upward views can turn horizon-wide streaks edge-on.
                    // The perspective tangent is proportional to d*Z - p*dZ.
                    Vector3 axis = tail - tip;
                    Vector3 side = Vector3.Cross(forward, axis * distance - offset * Vector3.Dot(axis, forward));
                    float sideSq = side.LengthSquared();
                    if (sideSq > 1e-10f) across = side / MathF.Sqrt(sideSq);
                }
                Vector3 width = across * (0.004f + distance * 0.00075f);
                var bright = new Color((byte)178, (byte)205, (byte)230, opacity);
                var dim = new Color(152, 179, 204, 0);
                if (nearLamp)
                {
                    Vector3 delta = tip - lamp;
                    float d2 = delta.LengthSquared();
                    if (d2 < lightRange * lightRange)
                    {
                        // Only a handful of visible, close drops need the stone/terrain
                        // test. The source itself is non-solid. Outside this sphere the
                        // original blue-grey alpha, trajectory and coverage stay exact.
                        float d = MathF.Sqrt(d2);
                        if (d < .01f || (!_props.RaycastSolids(lamp, delta / d, d, out _) &&
                            !CanyonTerrain.RaycastTerrain(lamp, delta / d, d, out _)))
                        {
                            float t = 1f - d2 / (lightRange * lightRange);
                            float key = t * t * (1f - .65f * flash);
                            bright = Color.Lerp(bright, new Color(255, 186, 100,
                                Math.Min(255, opacity * 3)), key);
                            dim = Color.Lerp(dim, new Color(232, 158, 76, 0), key);
                        }
                    }
                }
                if (nearTemple)
                {
                    Vector3 delta = tip - temple;
                    float d2 = delta.LengthSquared();
                    if (d2 < templeRange * templeRange)
                    {
                        // This convex shell lies in the clear air above the upper
                        // dais: even at lowest hover its bottom is datum +4.25,
                        // above the altar cap (+4.0); pillars stand 17.8 m out.
                        // No solid can divide this short source-to-drop segment.
                        float falloff = 1f - d2 / (templeRange * templeRange);
                        float key = falloff * falloff * (1f - .65f * flash);
                        Color tint = _terrain.LightBloom?.TempleRainTint ?? CanyonLightBloom.WetTempleMint;
                        tint.A = (byte)Math.Min(255, opacity * 3);
                        bright = Color.Lerp(bright, tint, key);
                        tint.A = 0;
                        dim = Color.Lerp(dim, tint, key);
                    }
                }
                if (nearGate && MathF.Abs(tip.Z - CanyonApproach.TriggerZ) < 9f && MathF.Abs(tip.X) < 11f)
                {
                    var light = _terrain.LightBloom;
                    float gain = _props.Approach.ViewmodelLight(tip, time, light?.GateWarning ?? false, out _);
                    if (gain > 0f)
                    {
                        // A thin specular streak reads farther than diffuse stone.
                        // Keep the soft cutoff, wind, depth and zero-alpha tail.
                        float key = MathF.Sqrt(gain) * (1f - 0.65f * flash);
                        Color tint = light?.GateRainTint ?? CanyonLightBloom.GateAmber;
                        tint.A = (byte)Math.Min(255, opacity * 3);
                        bright = Color.Lerp(bright, tint, key);
                        tint.A = 0;
                        dim = Color.Lerp(dim, tint, key);
                    }
                }
                Vector3 tailWidth = width * 0.4f;
                if (tip.Y < roof)
                {
                    if (tail.Y <= roof) continue;
                    float cut = (roof - tip.Y) / streakHeight;
                    tip = Vector3.Lerp(tip, tail, cut);
                    width = Vector3.Lerp(width, tailWidth, cut);
                    bright = Color.Lerp(bright, dim, cut);
                }
                // Do not paint falling streaks through the translucent lake. The animated
                // mesh displaces by at most 0.117 m; almost all drops skip both lookups.
                if (tip.Y <= CanyonTerrain.WaterLevel + 0.12f &&
                    _terrain.TryLakeSurfaceHeight(tip.X, tip.Z, out float tipSurface) && tip.Y < tipSurface &&
                    _terrain.TryLakeSurfaceHeight(tail.X, tail.Z, out float tailSurface))
                {
                    float below = tipSurface - tip.Y, above = tail.Y - tailSurface;
                    if (above <= 0f)
                        continue;
                    float cut = below / (below + above);
                    tip = Vector3.Lerp(tip, tail, cut);
                    width = Vector3.Lerp(width, tailWidth, cut);
                    bright = Color.Lerp(bright, dim, cut);
                }
                Quad(_rainVertices, ref cursor, tip - width, tip + width, tail + tailWidth, tail - tailWidth,
                    bright, bright, dim, dim);
            }
            return cursor;
        }

        // Wind-driven field rain is rightly shadowed under a roof. Concentrated
        // runoff is a different source: it leaves the wet stone at fixed joints,
        // initially stationary, then stretches as gravity takes it past the eye.
        private int AppendEaveRunoff(Matrix vp, Vector3 eye, float time, float flash, int cursor, bool temple)
        {
            BoundingBox b = temple ? _templeLintel : _shoreLintel;
            if (b.Max.X <= b.Min.X || eye.X < b.Min.X - 22f || eye.X > b.Max.X + 22f ||
                eye.Z < b.Min.Z - 22f || eye.Z > b.Max.Z + 22f) return cursor;
            // The maximum horizontal half-width is .025m. Pad each clip plane
            // by its projected support rather than assuming a particular FOV.
            float padW = .0251f * (MathF.Abs(vp.M14) + MathF.Abs(vp.M34));
            float padX = padW + .0251f * (MathF.Abs(vp.M11) + MathF.Abs(vp.M31));
            float padY = padW + .0251f * (MathF.Abs(vp.M12) + MathF.Abs(vp.M32));
            var outlets = temple ? _templeOutlets : _eaveOutlets;
            for (int i = 0; i < outlets.Length; i++)
            {
                Vector3 outlet = outlets[i];
                float shorePeriod = 1.43f + (i * 7 % 11) * .051f;
                float age = temple ? Wrap(time + .381f + i * .689f, _templePeriods[i])
                    : Wrap(time + i * .537f, shorePeriod);
                if (!temple)
                {
                    // While the previous drop has already landed, a capillary
                    // bead grows from the mortar, then rides the next falling
                    // tip until its existing streak has formed. It uses that
                    // joint's own cycle, not a second unsynchronised emitter.
                    const float gather = .16f, handover = .15f;
                    float untilRelease = shorePeriod - age;
                    if (untilRelease < gather || age < handover)
                    {
                        bool attached = untilRelease < gather;
                        float size = attached ? MathHelper.SmoothStep(0f, 1f, 1f - untilRelease / gather)
                            : 1f - MathHelper.SmoothStep(0f, 1f, age / handover);
                        float lip = b.Min.Y - .004f;
                        float drop = attached ? 0f : 4.9f * age * age;
                        Vector3 neck = new(outlet.X, lip - drop, outlet.Z);
                        Vector3 toEye = eye - neck;
                        float sq = toEye.LengthSquared();
                        if (sq < 14f * 14f && size > .001f)
                        {
                            float range = sq <= 7f * 7f ? 1f : (14f - MathF.Sqrt(sq)) / 7f;
                            Vector3 right = new(-toEye.Z, 0f, toEye.X);
                            float beadWidthSq = right.LengthSquared();
                            if (beadWidthSq > .000001f)
                            {
                                right *= .032f * size / MathF.Sqrt(beadWidthSq);
                                Vector3 belly = neck - Vector3.Up * (.052f * size);
                                Vector3 tipOfBead = neck - Vector3.Up * (.090f * size);
                                byte aBead = (byte)((162f + 76f * flash) * size * range);
                                if (aBead > 0)
                                    Quad(_rainVertices, ref cursor, neck, belly + right, tipOfBead, belly - right,
                                        new Color(134, 161, 181, (int)(aBead / 4)),
                                        new Color(201, 220, 235, (int)aBead), new Color(228, 239, 247, (int)aBead),
                                        new Color(156, 189, 215, (int)(aBead * 2 / 3)));
                            }
                        }
                    }
                }
                float fallTime = temple ? _templeFallTimes[i] : _shoreFallTimes[i];
                if (fallTime >= 0f)
                {
                    float sinceContact = age - fallTime;
                    if (sinceContact < 0f) sinceContact += temple ? _templePeriods[i] : shorePeriod;
                    if (sinceContact < .33f)
                        cursor = AppendApronSplash(eye, outlet, i, sinceContact, flash, cursor,
                            temple ? _templeSplashEnds : _shoreSplashEnds);
                }
                float y = b.Min.Y - .004f - 4.9f * age * age;
                if (y <= outlet.Y) continue;
                var tip = new Vector3(outlet.X, y, outlet.Z);
                Vector3 offset = tip - eye;
                float r2 = offset.LengthSquared();
                if (r2 >= 22f * 22f) continue;
                var tail = tip + Vector3.Up * MathF.Min(b.Min.Y - y, .025f + .30f * age);
                Vector4 clip = Vector4.Transform(tip, vp);
                // Clip only when the entire ribbon (including its upper end)
                // cannot contribute; near-plane clipping is left to the rasterizer.
                Vector4 end = Vector4.Transform(tail, vp);
                float w = MathF.Max(clip.W, end.W);
                if (w + padW <= 0f || MathF.Min(clip.X, end.X) > w + padX ||
                    MathF.Max(clip.X, end.X) < -w - padX || MathF.Min(clip.Y, end.Y) > w + padY ||
                    MathF.Max(clip.Y, end.Y) < -w - padY) continue;
                float fade = Math.Clamp((22f - MathF.Sqrt(r2)) / 6f, 0f, 1f) *
                    Math.Clamp((y - outlet.Y) * 4f, 0f, 1f) * Math.Clamp(age * 25f, 0f, 1f);
                byte a = (byte)((152f + 92f * flash) * fade);
                Vector3 side = new(offset.Z, 0f, -offset.X);
                float sideSq = side.LengthSquared();
                if (a == 0 || sideSq < 1e-6f) continue;
                side *= (.020f + .005f * ((i & 1) == 0 ? 1f : 0f)) / MathF.Sqrt(sideSq);
                var head = new Color((byte)193, (byte)216, (byte)236, a);
                var back = new Color(170, 200, 223, 0);
                Quad(_rainVertices, ref cursor, tip - side, tip + side,
                    tail + side * .40f, tail - side * .40f, head, head, back, back);
            }
            return cursor;
        }

        private static float SplashLife(int i, int k) => .24f + .03f * ((i + k) % 4);

        // A concentrated eave drop strikes a sloping stone apron, unlike the
        // diffuse field rain. Four short, differently directed splashlets leave
        // that same contact and land on the local grade. Depth-read ribbons
        // share the existing rain stream; no particles or clocks survive a cut.
        private int AppendApronSplash(Vector3 eye, Vector3 origin, int i, float age, float flash, int cursor, Vector3[] ends)
        {
            float rangeSq = Vector3.DistanceSquared(eye, origin);
            if (rangeSq >= 196f || age <= 0f) return cursor;
            float range = rangeSq <= 64f ? 1f : (14f - MathF.Sqrt(rangeSq)) / 6f;
            for (int k = 0; k < SplashFan; k++)
            {
                float life = SplashLife(i, k);
                if (age >= life) continue;
                float fade = Math.Clamp(age / .025f, 0f, 1f) * Math.Clamp((life - age) / .065f, 0f, 1f);
                byte opacity = (byte)((177f + 65f * flash) * range * fade);
                if (opacity < 2) continue;
                Vector3 end = ends[i * SplashFan + k];
                Vector3 head = Arc(age), back = Arc(MathF.Max(0f, age - .058f));
                Vector3 side = Vector3.Cross(head - eye, head - back);
                float len2 = side.LengthSquared();
                if (len2 < 1e-10f) continue;
                side *= .010f / MathF.Sqrt(len2);
                // A pointed leading edge reads as a bead rather than a flat
                // arrowhead. Taper the waist into the impact and back to ground.
                Vector3 waist = Vector3.Lerp(back, head, .71f);
                side *= Math.Clamp(age * 34f, 0f, 1f) * Math.Clamp((life - age) * 34f, 0f, 1f);
                var lead = new Color((byte)202, (byte)224, (byte)245, opacity);
                var edge = new Color((byte)177, (byte)208, (byte)230, (byte)(opacity * 3 / 4));
                var tail = new Color(137, 177, 203, 0);
                Quad(_rainVertices, ref cursor, head, waist + side, back, waist - side, lead, edge, tail, edge);

                Vector3 Arc(float t)
                {
                    Vector3 point = Vector3.Lerp(origin, end, t / life);
                    point.Y += 4.9f * t * (life - t);
                    return point;
                }
            }
            return cursor;
        }

        private static bool NearLintel(BoundingBox b, Vector3 eye)
        {
            // All tips lie within ±Span/2 horizontally and above eye.Y - 3.2.
            float maxAge = (b.Max.Y - (eye.Y - 3.2f)) / 13f;
            return maxAge > 0f && eye.Z + Span * .5f >= b.Min.Z &&
                eye.Z - Span * .5f <= b.Max.Z + .75f * maxAge &&
                eye.X + Span * .5f >= b.Min.X && eye.X - Span * .5f <= b.Max.X + (WindBase + WindGust) * maxAge;
        }

        private static bool HitsLintel(BoundingBox b, Vector3 tip, float fallSpeed, float gustPhase, float gustCos)
        {
            if (tip.Y >= b.Max.Y) return false;
            float age = (b.Max.Y - tip.Y) / fallSpeed;
            float z = tip.Z - .75f * age;
            if (z < b.Min.Z || z > b.Max.Z || tip.X < b.Min.X + (WindBase - WindGust) * age ||
                tip.X > b.Max.X + (WindBase + WindGust) * age) return false;
            float x = tip.X - (WindBase * age + (WindGust / WindRate) * (MathF.Cos(gustPhase - age * WindRate) - gustCos));
            return x >= b.Min.X && x <= b.Max.X;
        }

        private int FillRipples(Vector3 eye, float time, Matrix viewProjection, float flash)
        {
            // A complete ring, including its animated mesh height and fallback, fits
            // in ±1m X/Z, ±0.26m Y about the seed centre. Conservatively pad both
            // W and the respective clip component; straddling rings still draw whole.
            float padW = MathF.Abs(viewProjection.M14) + 0.26f * MathF.Abs(viewProjection.M24)
                + MathF.Abs(viewProjection.M34) + 0.01f;
            float padX = padW + MathF.Abs(viewProjection.M11) + 0.26f * MathF.Abs(viewProjection.M21) + MathF.Abs(viewProjection.M31);
            float padY = padW + MathF.Abs(viewProjection.M12) + 0.26f * MathF.Abs(viewProjection.M22) + MathF.Abs(viewProjection.M32);
            // All emitters are in [-24, 24] on both axes, and even deep-water
            // scatter adds at most ImpactScatter. Reject the entire centre sheet
            // before evaluating 112 independent impact clocks. Use the same padded
            // clip planes as the exact ring tests; uncertainty keeps the old path.
            const float reach = 24f + ImpactScatter + 0.01f;
            float farX = MathF.Max(0f, MathF.Abs(eye.X) - reach);
            float farZ = MathF.Max(0f, MathF.Abs(eye.Z) - reach);
            float centerY = CanyonTerrain.WaterLevel + 0.125f;
            float farY = eye.Y - centerY;
            if (farX * farX + farY * farY + farZ * farZ > 58.01f * 58.01f)
                return 0;

            Vector4 origin = Vector4.Transform(new Vector3(0f, centerY, 0f), viewProjection);
            // For a plane expression (+/-clip axis - W), the maximum variation
            // across the XZ square is reach * (abs(d/dx) + abs(d/dz)).
            // Apply a scale-dependent roundoff allowance before rejecting.
            bool Outside(float distance, float x, float z, float pad)
            {
                float extent = reach * (MathF.Abs(x) + MathF.Abs(z)) + pad;
                float guard = 0.01f + 0.00001f * (MathF.Abs(origin.W) + MathF.Abs(distance) + extent);
                return distance > extent + guard;
            }
            if (Outside(origin.X - origin.W, viewProjection.M11 - viewProjection.M14, viewProjection.M31 - viewProjection.M34, padX) ||
                Outside(-origin.X - origin.W, viewProjection.M11 + viewProjection.M14, viewProjection.M31 + viewProjection.M34, padX) ||
                Outside(origin.Y - origin.W, viewProjection.M12 - viewProjection.M14, viewProjection.M32 - viewProjection.M34, padY) ||
                Outside(-origin.Y - origin.W, viewProjection.M12 + viewProjection.M14, viewProjection.M32 + viewProjection.M34, padY))
                return 0;
            // The crest scatters the same brief sky flash as the falling streaks.
            // Tint the entire thin band uniformly: age, shoreline coverage and
            // range control its opacity exactly as they do between strikes.
            float light = Math.Clamp(flash * 1.8f, 0f, 1f);
            var clear = new Color(167 + (int)MathF.Round(81f * light),
                205 + (int)MathF.Round(47f * light), 224 + (int)MathF.Round(31f * light), 0);
            // Lightning is an elevated, moving source in the cirrus, not a
            // second sunset. Evaluate its incident direction once per flash draw.
            Vector3 discharge = light > 0f ? TwilightSkyRenderer.LightningDirection(time) : Vector3.Zero;
            int cursor = 0;
            for (int i = 0; i < _ripples.Length; i++)
            {
                Vector3 p = _ripples[i];
                if (p.Y == 0f)
                    continue;
                float phase = ImpactAge(time, p.Y, i, out uint impact);
                if (phase < 0f || phase > 0.66f)
                    continue;
                var center = new Vector3(p.X, CanyonTerrain.WaterLevel + 0.125f, p.Z);
                if (_canScatter[i])
                {
                    // A new drop does not always land on the preceding drop. Its
                    // position is a function of the impact, never of frame time.
                    // Only entirely deep swept footprints can move; the detailed
                    // shoreline coverage and its original anchors remain untouched.
                    uint spot = unchecked(impact * 0x9e3779b9u + 0x6d2b79f5u);
                    center.X += ((spot & 65535u) * (2f / 65535f) - 1f) * ImpactScatter;
                    center.Z += ((spot >> 16) * (2f / 65535f) - 1f) * ImpactScatter;
                }
                float distanceSq = Vector3.DistanceSquared(center, eye);
                if (distanceSq > 58f * 58f)
                    continue;
                Vector4 clip = Vector4.Transform(center, viewProjection);
                if (MathF.Abs(clip.X) > clip.W + padX || MathF.Abs(clip.Y) > clip.W + padY)
                    continue;
                float age = phase / 0.66f;
                float radius = 0.07f + age * (0.64f + p.Y * 0.27f);
                float inner = radius - 0.036f;
                Color highlight = clear;
                highlight.A = (byte)(44f * (1f - age) * MathF.Min(1f, age * 9f));
                // Recycle distant low-contrast rings without a last-frame silhouette pop.
                // Near rings keep their original colour, shape and full lifetime.
                if (distanceSq > 56f * 56f)
                {
                    float remaining = (58f * 58f - distanceSq) / (58f * 58f - 56f * 56f);
                    highlight.A = (byte)(highlight.A * MathHelper.SmoothStep(0f, 1f, remaining));
                }
                // A zero-alpha ripple does not contribute with DepthRead and NonPremultiplied.
                if (highlight.A == 0)
                    continue;
                bool shore = _ripplesNearShore[i];
                // Only large, nearby open-water impacts need the second chord.
                // Ease its midpoint out of the old chord instead of switching
                // silhouette abruptly; leave shallow-bank coverage untouched.
                // A rain crest has two sloping faces. In the open lake, the
                // outer face toward the bright bank of sky returns a stronger
                // highlight; the far side stays legible in ambient overcast.
                // Use the horizontal part of the sky/listener half-vector,
                // without normalizing it through the opposed-direction pole.
                // Paired directions keep the mean coverage of the ring intact.
                Vector2 crestKey = Vector2.Zero, strokeFacet = Vector2.Zero;
                float strokeGain = 0f;
                // A shore impact catches the same side light as a deep-water crest.
                // Its shallow-water mask still owns coverage and topology.
                if (distanceSq < 26f * 26f)
                {
                    Vector3 toEye = (eye - center) / MathF.Sqrt(MathF.Max(distanceSq, .01f));
                    Vector3 key = AetherfallRendererAssets.ToSunDirection + toEye;
                    float near = 1f - MathHelper.SmoothStep(0f, 1f, (distanceSq - 16f * 16f) / (26f * 26f - 16f * 16f));
                    crestKey = new Vector2(key.X, key.Z) * (.40f * near * (1f - .65f * light));
                    if (light > 0f)
                    {
                        // The outer slope whose normal faces the light/view
                        // half-vector picks up a short silver return. Keep the
                        // opposite arc at its existing diffuse storm exposure.
                        Vector3 h = discharge + toEye;
                        float inv = 1f / MathF.Sqrt(MathF.Max(.0001f, h.LengthSquared()));
                        strokeFacet = new Vector2(h.X, h.Z) * inv;
                        strokeGain = 2.65f * light * near;
                    }
                }
                Color Crest(Vector3 dir, Color c)
                {
                    float gain = 1f + crestKey.X * dir.X + crestKey.Y * dir.Z;
                    if (strokeGain > 0f)
                    {
                        float facing = MathF.Max(0f, strokeFacet.X * dir.X + strokeFacet.Y * dir.Z);
                        gain += strokeGain * (facing * facing);
                    }
                    c.A = (byte)MathF.Round(c.A * gain);
                    return c;
                }
                float refine = 0f;
                if (!shore && radius * radius > 0.0016f * distanceSq)
                {
                    float apparent = radius / MathF.Sqrt(MathF.Max(distanceSq, 0.01f));
                    refine = MathHelper.SmoothStep(0f, 1f, (apparent - 0.04f) / 0.08f);
                }
                Vector3 outerA = center + RippleDirections[0] * radius;
                // Keep the rim on the same moving triangles as the rain contacts.
                // Inner/outer vertices share the outer sample across the 3.6 cm band.
                // Distance and shore coverage use this impact’s fixed centre.
                outerA.Y = RippleRimHeight(outerA);
                float firstHeight = outerA.Y;
                ushort shoreArcs = _shoreArcs[i];
                float wetA = (shoreArcs & 1) != 0 ? RippleWaterCoverage(outerA) : 1f;
                for (int j = 0; j < Segments; j++)
                {
                    Vector3 dirA = RippleDirections[j], dirB = RippleDirections[j + 1];
                    Vector3 outerB = center + dirB * radius;
                    outerB.Y = j + 1 == Segments ? firstHeight : RippleRimHeight(outerB);
                    Color rimA = highlight, rimB = highlight;
                    if ((shoreArcs & (1 << j)) != 0)
                    {
                        float wetB = RippleWaterCoverage(outerB);
                        // Respect the chord as well as its ends so an expanded
                        // arc cannot light across an interposed shallow rock.
                        Vector3 chord = Vector3.Lerp(outerA, outerB, 0.5f);
                        // An arc may cross a mesh edge; averaging its end heights
                        // is not necessarily the lake height at its midpoint.
                        chord.Y = RippleRimHeight(chord);
                        float wetChord = RippleWaterCoverage(chord);
                        rimA.A = (byte)(highlight.A * MathF.Min(wetA, wetChord));
                        rimB.A = (byte)(highlight.A * MathF.Min(wetB, wetChord));
                        wetA = wetB;
                    }
                    else
                    {
                        // The full arc sweep (including both endpoint rays) is
                        // deeper than the maximum wave trough and fade band.
                        wetA = 1f;
                    }
                    // Shallow-bank coverage can make both ends of the arc invisible.
                    if (shore && rimA.A == 0 && rimB.A == 0)
                    {
                        outerA = outerB;
                        continue;
                    }
                    // Modulate the surviving band only. A dry endpoint stays
                    // transparent; the old all-dry chord rejection stays exact.
                    if (crestKey != Vector2.Zero || strokeGain > 0f)
                    {
                        rimA = Crest(dirA, rimA);
                        rimB = Crest(dirB, rimB);
                    }
                    Vector3 innerA = center + dirA * inner, innerB = center + dirB * inner;
                    innerA.Y = outerA.Y;
                    innerB.Y = outerB.Y;
                    if (refine > 0f)
                    {
                        Vector3 outerChord = (outerA + outerB) * 0.5f;
                        Vector3 innerChord = (innerA + innerB) * 0.5f;
                        Vector3 arc = center + RippleMidDirections[j] * radius;
                        arc.Y = RippleRimHeight(arc);
                        Vector3 outerMid = Vector3.Lerp(outerChord, arc, refine);
                        Vector3 innerMid = Vector3.Lerp(innerChord, center + RippleMidDirections[j] * inner, refine);
                        innerMid.Y = outerMid.Y;
                        Color midRim = highlight;
                        if (crestKey != Vector2.Zero || strokeGain > 0f)
                            midRim.A = (byte)MathF.Round(MathHelper.Lerp((rimA.A + rimB.A) * .5f,
                                Crest(RippleMidDirections[j], highlight).A, refine));
                        Quad(_rippleVertices, ref cursor, innerA, innerMid,
                            outerMid, outerA, clear, clear, midRim, rimA);
                        Quad(_rippleVertices, ref cursor, innerMid, innerB,
                            outerB, outerMid, clear, clear, rimB, midRim);
                    }
                    else
                        Quad(_rippleVertices, ref cursor, innerA, innerB,
                            outerB, outerA, clear, clear, rimB, rimA);
                    outerA = outerB;
                }
            }
            return cursor;
        }

        // One drop per nominal interval, but not at the same instant in every
        // interval. Only the silent gap changes: crest speed and 0.66 lifetime
        // stay fixed. The <= 0.30 delay leaves room before the next impact.
        private static float ImpactAge(float time, float seed, int emitter, out uint impact)
        {
            float clock = time * 0.78f + seed;
            float cycle = MathF.Floor(clock);
            uint h = unchecked((uint)emitter * 0x85ebca6bu + (uint)(int)cycle * 0x9e3779b9u);
            h ^= h >> 16;
            h = unchecked(h * 0x7feb352du);
            h ^= h >> 15;
            impact = h;
            float onset = (h >> 16) * (0.30f / 65535f);
            return (clock - cycle) - onset;
        }

        private float RippleRimHeight(Vector3 rim) =>
            _terrain.TryLakeSurfaceHeight(rim.X, rim.Z, out float surface)
                ? surface + RippleSurfaceLift : rim.Y;

        private static Vector3[] BuildRippleMidDirections()
        {
            var mid = new Vector3[Segments];
            for (int i = 0; i < Segments; i++)
                mid[i] = Vector3.Normalize(RippleDirections[i] + RippleDirections[i + 1]);
            return mid;
        }

        private static Vector3[] BuildRippleDirections()
        {
            var directions = new Vector3[Segments + 1];
            for (int i = 0; i <= Segments; i++)
            {
                float angle = i * MathF.Tau / Segments;
                directions[i] = new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle));
            }
            return directions;
        }

        // A shore emitter never scatters. Along one of its original 12 chords,
        // every possible rim point lies in the sector bounded by the centre and
        // the two maximum-radius endpoints. Keep the exact per-frame path only
        // for sectors whose swept box could meet a shallow terrain triangle.
        private static ushort ShoreArcMask(float x, float z, float reach)
        {
            ushort mask = 0;
            for (int j = 0; j < Segments; j++)
            {
                Vector3 a = RippleDirections[j] * reach, b = RippleDirections[j + 1] * reach;
                const float margin = .002f;
                if (ShallowBox(x + MathF.Min(0f, MathF.Min(a.X, b.X)) - margin,
                    x + MathF.Max(0f, MathF.Max(a.X, b.X)) + margin,
                    z + MathF.Min(0f, MathF.Min(a.Z, b.Z)) - margin,
                    z + MathF.Max(0f, MathF.Max(a.Z, b.Z)) + margin))
                    mask |= (ushort)(1 << j);
            }
            return mask;
        }

        private static bool RippleTouchesShallowBed(float x, float z, float radius) =>
            ShallowBox(x - radius, x + radius, z - radius, z + radius);

        private static bool ShallowBox(float x0, float x1, float z0, float z1)
        {
            // Check the enclosing terrain mesh cells, not just the emitter's
            // center. An entirely deep footprint never needs per-frame sampling.
            float[] xx = CanyonTerrain.LightPatchAxis(true, x0, x1);
            float[] zz = CanyonTerrain.LightPatchAxis(false, z0, z1);
            foreach (float zSample in zz)
                foreach (float xSample in xx)
                    if (CanyonTerrain.SampleRenderedHeight(xSample, zSample) >= CanyonTerrain.WaterLevel - RippleWaveBound - RippleFullDepth)
                        return true;
            return false;
        }

        private static float RippleWaterCoverage(Vector3 rim)
        {
            float bed = CanyonTerrain.SampleRenderedHeight(rim.X, rim.Z);
            // Coverage follows the rendered water, not the static reference plane:
            // a receding wave can uncover the bank under an otherwise bright rim.
            float depth = rim.Y - RippleSurfaceLift - bed;
            return MathHelper.SmoothStep(0f, 1f, Math.Clamp((depth - RippleFadeEndDepth) /
                (RippleFullDepth - RippleFadeEndDepth), 0f, 1f));
        }

        private static void Quad(VertexPositionColor[] buffer, ref int i, Vector3 a, Vector3 b, Vector3 c, Vector3 d,
            Color ca, Color cb, Color cc, Color cd)
        {
            buffer[i++] = new VertexPositionColor(a, ca);
            buffer[i++] = new VertexPositionColor(b, cb);
            buffer[i++] = new VertexPositionColor(c, cc);
            buffer[i++] = new VertexPositionColor(a, ca);
            buffer[i++] = new VertexPositionColor(c, cc);
            buffer[i++] = new VertexPositionColor(d, cd);
        }

        // The horizontal rain box wraps around the eye; at wide FOV either
        // side can be on-screen. Dissolve the tip before it leaves one boundary
        // and reappears at the opposite one, leaving the interior rain untouched.
        private static float HorizontalRecycleFade(float x, float z)
        {
            float edge = MathF.Max(MathF.Abs(x), MathF.Abs(z));
            float inward = (Span * 0.5f - edge) / HorizontalFadeBand;
            return inward >= 1f ? 1f : MathHelper.SmoothStep(0f, 1f, MathF.Max(0f, inward));
        }

        // Integrate the same wind used for the streak's tilt. Multiplying the
        // instantaneous gust by elapsed time accidentally adds t * gust'(t)
        // to the particle speed, producing bigger lateral jumps later in play.
        private static float IntegratedTravelX(float time, float gustPhase) =>
            WindBase * time + (WindGust / WindRate) * (1f - MathF.Cos(gustPhase));

        private static float Wrap(float x, float length) => x - MathF.Floor(x / length) * length;

        public void Dispose() => _effect.Dispose();
    }
}
