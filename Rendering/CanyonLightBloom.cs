using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.World;

namespace AetherfallFPS.Rendering
{
    internal sealed class CanyonLightBloom : IDisposable
    {
        // Keep the all-visible phase order: temple, waypoint, then the authored gate lamps.
        internal const int FirstGateLampPulseSlot = 2;
        private static readonly bool WetBeaconScatter = Environment.GetEnvironmentVariable("AETHERFALL_WET_BEACON") != "0";
        internal static readonly bool SanctuaryBeaconPurify = Environment.GetEnvironmentVariable("AETHERFALL_SANCTUARY_BEACON") != "0";
        private static readonly Color SanctuaryIvory = new(252, 220, 164);
        internal static readonly Color WetTempleMint = new(150, 245, 221);
        internal Color TempleRainTint { get; private set; } = WetTempleMint;
        private static readonly Color LegacyBeaconColor = new(168, 242, 236);
        private readonly RuntimeAtmosphereBloom _bloom = new();
        private AtmosphereFrameParams _frame;
        // Rain draws after the gate. Use the same frame's phase, including replay.
        internal bool GateWarning { get; private set; }
        internal static readonly Color GateAmber = new(255, 185, 112);
        internal Color GateRainTint { get; private set; } = GateAmber;

        private float _sun;
        private float _previousTime;
        private bool _hasFrame;

        // Replay and respawn cut the camera but keep the weather clock running.
        // Seed the next sun sample at the new eye rather than easing from the old view.
        internal void ResetCameraHistory() => _hasFrame = false;

        public void Prepare(GraphicsDevice gd, Rectangle viewport, Vector3 eye, Matrix view, Matrix projection,
            int quality, float time, CanyonPropsBuilder props, TwilightSkyRenderer sky, float muzzlePulse = 0f, bool storm = false,
            bool gateWarning = false, bool gateSecured = false, float sanctuaryPurify = 0f)
        {
            GateWarning = gateWarning;
            GateRainTint = gateWarning ? new Color(255, 94, 66) : gateSecured ? new Color(123, 227, 208) : GateAmber;
            _frame = AtmosphereFrameParams.CreateDefault(quality, time, eye, view, projection);
            if (quality == 0)
            {
                // No visibility samples on this tier: seed the next active frame
                // from its own sky and geometry, not the last high-tier camera.
                _hasFrame = false;
                return;
            }

            Vector3 toSun = AetherfallRendererAssets.ToSunDirection;
            Vector3 forward = -new Vector3(view.M13, view.M23, view.M33);
            // A terrain ray stops on leaving the canyon bounds. Start with the
            // whole heightfield diagonal so a far rim cannot let bloom leak through.
            float horizonDistance = CanyonTerrain.HalfWorld * 2.83f;
            float targetSun = 0f;
            if (!storm && Vector3.Dot(forward, toSun) > 0.07f)
            {
                float visible = CachedTerrainSunFraction(eye, toSun, horizonDistance);
                if (visible > 0f && !props.RaycastSolids(eye, toSun, horizonDistance, out _))
                {
                    float open = MathF.Min(visible, sky.SunVisibility(eye, toSun));
                    if (open > 0f)
                    {
                        // The sanctuary crossbeam spans a walk-through entrance; its stone
                        // body intentionally isn't part of the gameplay ray colliders.
                        open = MathF.Min(open, LintelSunVisibility(eye, toSun, props));
                    }
                    targetSun = .59f * open;
                }
            }
            float elapsed = Math.Clamp(time - _previousTime, 0f, 0.2f);
            // Weather changes the sky immediately. Do not carry a dry sun into
            // a storm, even when the frame clock is paused. Keep the normal
            // occlusion response and gradual return of sunlight on dry frames.
            _sun = !storm && _hasFrame && time >= _previousTime
                ? MathHelper.Lerp(_sun, targetSun, 1f - MathF.Exp(-elapsed * 8f))
                : targetSun;
            _previousTime = time;
            _hasFrame = true;

            _frame.SunIntensity = _sun;
            _frame.BloomIntensity = 0.62f;
            _frame.MistIntensity = 0f;
            _frame.DustIntensity = 0f;
            _frame.MuzzleFlashPulse = Math.Clamp(muzzlePulse * 0.53f, 0f, 1f);

            float purify = SanctuaryBeaconPurify && float.IsFinite(sanctuaryPurify)
                ? Math.Clamp(sanctuaryPurify, 0f, 1f)
                : 0f;
            // Local droplets receive the crystal’s near-field colour, not the
            // camera-dependent colour of its halo after crossing the basin.
            if (storm) TempleRainTint = Color.Lerp(WetTempleMint, SanctuaryIvory, purify);
            _bloom.BeginFrame();
            AddBeacon(props.BeaconWorldPosition + Vector3.Up * (MathF.Sin(time * 1.9f) * 0.55f), 1.45f, 0.85f, temple: true);
            AddBeacon(props.WaypointWorldPosition + Vector3.Up * (MathF.Sin(time * 2.4f + 1.1f) * 0.28f),
                0.67f, 0.59f, temple: false);
            props.Approach.AddLampBloom(_bloom, eye, forward, time, gateWarning, gateSecured, storm);
            _bloom.PrepareBloomPass(gd, viewport, _frame);

            void AddBeacon(Vector3 position, float radius, float intensity, bool temple)
            {
                Vector3 delta = position - eye;
                float distance = delta.Length();
                if (distance < 0.1f || distance > 215f || Vector3.Dot(delta, forward) <= 0f)
                    return;
                // A broad air halo is not a broader source: test the same visible
                // emitter segment before changing its optical profile.
                bool centreVisible = Visible(eye, delta / distance, MathF.Max(0f, distance - radius), props);
                float coverage = centreVisible ? 1f : 0f;
                if (!temple && distance < 38f)
                    coverage = CrystalCoverage(eye, delta, radius, props, centreVisible, ref position,
                        .66f, 1.10f, 1f - MathHelper.SmoothStep(0f, 1f, (distance - 26f) / 12f));
                else if (temple && distance < 52f)
                {
                    float blend = TemplePierWeight(eye, delta, props) *
                        (1f - MathHelper.SmoothStep(0f, 1f, (distance - 37f) / 15f));
                    if (blend > 0f)
                        coverage = CrystalCoverage(eye, delta, radius, props, centreVisible, ref position,
                            1.15f, 2.65f, blend);
                }
                // The southern crossbeam is walked under, not a gameplay collider.
                // It can occult the elevated receiver from all the way across the lake.
                // Weight the finite luminous opening; a centre-ray cut would pop on the lip.
                if (temple && coverage > 0f)
                    coverage = MathF.Min(coverage, 1f - ReceiverArchesCover(eye, delta, props));
                if (coverage <= 0f)
                    return;
                (Color Tint, float Radius, float Intensity) emitter = (LegacyBeaconColor, radius, intensity);
                // In clear air the observatory and the distant sanctuary used to
                // throw identical cyan halos. At route-reading distance carry the
                // observatory's gilt prongs into its halo, as on a wet approach;
                // walking up to it reveals the shared blue crystal again. Tint
                // only this existing emitter, not the mesh or the glow footprint.
                if (!temple && !storm && delta.Z < 0f && centreVisible && coverage > .5f)
                {
                    // This is an approach cue on the southern face, not a brighter
                    // objective from every bearing. Keep the return/wooded side
                    // exact; ease out as a prong hides the source or we walk past.
                    float guide = MathHelper.SmoothStep(0f, 1f, (distance - 6f) / 10f)
                        * MathHelper.SmoothStep(0f, 1f, (-delta.Z / distance - .35f) / .45f)
                        * MathHelper.SmoothStep(0f, 1f, (coverage - .5f) * 2f);
                    emitter.Tint = Color.Lerp(LegacyBeaconColor, new Color(255, 160, 54), guide);
                    // Restrict the extra warm energy to the same finite source.
                    // Radius, coverage and therefore blur/mask bounds stay put.
                    emitter.Intensity *= 1f + 1.35f * guide;
                }
                if (WetBeaconScatter && storm)
                    emitter = WetBeaconProfile(eye, delta, distance, radius, intensity, temple);
                if (temple && purify > 0f)
                    emitter = PurifiedTempleProfile(emitter, distance, radius, intensity, purify);
                _bloom.AddAuthoredPointGlow(position, emitter.Tint, emitter.Radius, emitter.Intensity * coverage, temple ? 0 : 1);
            }
        }

        // Most views look through the open court. Only spend the extra temple
        // rays near a standing pier, where it can divide the apparent crystal.
        // Contact footprints conservatively surround the physical occluders.
        private static float TemplePierWeight(Vector3 eye, Vector3 delta, CanyonPropsBuilder props)
        {
            Vector2 start = new(eye.X, eye.Z), line = new(delta.X, delta.Z);
            float length2 = line.LengthSquared();
            if (length2 < .000001f) return 0f;
            float weight = 0f;
            foreach (var contact in props.TempleContacts)
            {
                Vector2 toPier = contact.Center - start;
                float t = Math.Clamp(Vector2.Dot(toPier, line) / length2, 0f, 1f);
                float gap2 = (toPier - line * t).LengthSquared();
                float outer2 = contact.Radius * contact.Radius;
                if (gap2 >= outer2) continue;
                float inner = contact.Radius - .65f;
                if (gap2 <= inner * inner) return 1f;
                weight = MathF.Max(weight, (outer2 - gap2) / (outer2 - inner * inner));
            }
            return MathHelper.SmoothStep(0f, 1f, weight);
        }

        // Both the temple and the close observatory crystal have finite area.
        // Its halo should follow the visible facets when a pier crosses the
        // source, not pop at the frame its centre ray happens to hit the pier.
        // The nine taps sample a diamond inside the crystal; the basis follows
        // the sightline, not camera roll/yaw. No state leaks across a camera cut.
        private static float CrystalCoverage(Vector3 eye, Vector3 delta, float radius,
            CanyonPropsBuilder props, bool centreVisible, ref Vector3 position, float sideRadius, float verticalRadius, float blend)
        {
            float horizontal = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
            if (horizontal < .001f)
                return centreVisible ? 1f : 0f;
            Vector3 side = new Vector3(-delta.Z / horizontal, 0f, delta.X / horizontal) * sideRadius;
            Vector3 up = Vector3.Up * verticalRadius;
            int weight = centreVisible ? 1 : 0;
            Vector3 offset = Vector3.Zero;
            // Stagger the projected coordinates as well as the heights: a
            // straight pier edge should not switch a whole row of taps at once.
            Pair(.066f, .646f); Pair(.209f, -.388f);
            Pair(.388f, -.066f); Pair(.646f, .209f);
            float fraction = weight / 9f;
            if (fraction == (centreVisible ? 1f : 0f))
                return fraction;
            if (weight > 0)
                position += offset * (blend / weight);
            return MathHelper.Lerp(centreVisible ? 1f : 0f, fraction, blend);

            void Pair(float x, float y)
            {
                Vector3 o = side * x + up * y;
                Sample(o); Sample(-o);
            }

            void Sample(Vector3 sampleOffset)
            {
                Vector3 toSample = delta + sampleOffset;
                float length = toSample.Length();
                if (length > .01f && Visible(eye, toSample / length, MathF.Max(0f, length - radius), props))
                {
                    ++weight;
                    offset += sampleOffset;
                }
            }
        }

        private static (Color Tint, float Radius, float Intensity) WetBeaconProfile(
            Vector3 eye, Vector3 delta, float distance, float radius, float intensity, bool temple)
        {
            float scatter = 1f - MathF.Exp(-BasinOpticalDepth(eye, delta, distance));
            // A single bounded sprite approximates the broadened point spread:
            // thicker wet air widens it and reduces its peak, rather than lifting
            // the entire frame or letting a close light dominate the screen.
            float approach = MathHelper.SmoothStep(0f, 1f, Math.Clamp((distance - 7f) / 24f, 0f, 1f));
            float spread = MathHelper.Lerp(0.72f, 1f, approach) + scatter * (temple ? 0.62f : 0.33f);
            float strength = MathHelper.Lerp(0.67f, 1f, approach) * (1f - 0.30f * scatter);
            Color tint = temple
                ? Color.Lerp(WetTempleMint, new Color(180, 237, 244), scatter)
                : Color.Lerp(new Color(242, 171, 96), new Color(244, 196, 150), scatter);
            return (tint, radius * spread, intensity * strength);
        }

        private static (Color Tint, float Radius, float Intensity) PurifiedTempleProfile(
            (Color Tint, float Radius, float Intensity) before, float distance, float sourceRadius, float sourceIntensity, float purify)
        {
            // As the wet aura clears, energy concentrates into a warmer, tighter temple
            // highlight. The dry/clear target stays inside the original source peak,
            // even close to the crystal. No changes to fog, sun, or nearby emitters.
            float approach = MathHelper.SmoothStep(0f, 1f, Math.Clamp((distance - 7f) / 24f, 0f, 1f));
            float clearRadius = sourceRadius * MathHelper.Lerp(0.66f, 0.96f, approach);
            float clearPeak = sourceIntensity * MathHelper.Lerp(0.62f, 0.99f, approach);
            return (Color.Lerp(before.Tint, SanctuaryIvory, purify),
                MathHelper.Lerp(before.Radius, clearRadius, purify),
                MathHelper.Lerp(before.Intensity, clearPeak, purify));
        }

        private static float BasinOpticalDepth(Vector3 eye, Vector3 delta, float distance)
        {
            // Only the segment within the low basin air column contributes. Use
            // a bounded four-point quadrature of its stratified moisture, with
            // shoreline rolloff and an extinction law rather than a screen-space ring.
            float water = CanyonTerrain.WaterLevel;
            float enter = 0f, exit = 1f;
            if (!ClipAxis(eye.X, delta.X, -54f, 54f, ref enter, ref exit)
                || !ClipAxis(eye.Z, delta.Z, -53f, 62f, ref enter, ref exit)
                || !ClipAxis(eye.Y, delta.Y, water - 0.12f, water + 11.4f, ref enter, ref exit))
                return 0f;

            // The midpoint can lie in the wet core while the two ends traverse
            // dry banks, or on a dry shoulder while one end enters the mist.
            // Four Gauss samples integrate the existing field along the clipped
            // sightline. This is at most two visible beacons, only in rain.
            float mid = (enter + exit) * 0.5f, half = (exit - enter) * 0.5f;
            float outer = half * 0.86113631f, inner = half * 0.33998104f;
            float mean = 0.17392742f * (Moisture(mid - outer) + Moisture(mid + outer))
                       + 0.32607258f * (Moisture(mid - inner) + Moisture(mid + inner));
            return 0.037f * distance * (exit - enter) * mean;

            float Moisture(float t)
            {
                Vector3 p = eye + delta * t;
                float coastX = MathF.Abs(p.X + 5f * MathF.Sin(0.027f * p.Z));
                float wetness = 1f - MathHelper.SmoothStep(0f, 1f, Math.Clamp((coastX - 25f) / 22f, 0f, 1f));
                return wetness * MathF.Exp(-MathF.Max(0f, p.Y - water) * 0.13f);
            }
        }

        private static bool ClipAxis(float origin, float delta, float min, float max, ref float enter, ref float exit)
        {
            if (MathF.Abs(delta) < 0.00001f)
                return origin >= min && origin <= max;
            float a = (min - origin) / delta, b = (max - origin) / delta;
            enter = MathF.Max(enter, MathF.Min(a, b));
            exit = MathF.Min(exit, MathF.Max(a, b));
            return exit > enter;
        }

        public void Draw(GraphicsDevice gd, Rectangle viewport) => _bloom.DrawComposite(gd, viewport, _frame);

        // Terrain and key direction never animate. A stationary player turning
        // the camera can reuse even a fully occluded result; moving an epsilon
        // recomputes. Props, ridge visibility and temporal easing stay live.
        private Vector3 _terrainSunEye;
        private bool _hasTerrainSun;
        private float _terrainSun;
        private float CachedTerrainSunFraction(Vector3 eye, Vector3 sun, float distance)
        {
            if (!_hasTerrainSun || eye != _terrainSunEye)
            {
                _terrainSun = TerrainSunFraction(eye, sun, distance);
                _terrainSunEye = eye;
                _hasTerrainSun = true;
            }
            return _terrainSun;
        }

        // The local rim clips the finite solar disc, not just its centre pixel.
        // Walk the same centreline and grid cadence as the old terrain test;
        // express the closest skyline clearance in solar radii. Past the limb
        // the exact fully-lit/fully-covered endpoints are retained. Keep props
        // as separate hard occluders and never alter the terrain collision API.
        private static float TerrainSunFraction(Vector3 eye, Vector3 sun, float distance)
        {
            // Vertical tangent at the authored sun elevation: the 8.5-unit
            // radius disc is centred .99 * 246 units away in the sky mesh.
            const float verticalTangent = .0362f;
            float edge = 1f;
            const float step = .55f;
            for (float t = step; t <= distance; t += step)
            {
                Vector3 p = eye + sun * t;
                if (MathF.Abs(p.X) > CanyonTerrain.HalfWorld || MathF.Abs(p.Z) > CanyonTerrain.HalfWorld)
                    break;
                float gap = p.Y - CanyonTerrain.SampleRenderedHeight(p.X, p.Z);
                float radius = verticalTangent * t;
                if (gap <= -radius) return 0f;
                if (gap < edge * radius) edge = gap / radius;
            }
            if (edge >= 1f) return 1f;
            // Exact area above a straight edge of a unit disc. The terrain
            // profile is sampled vertically; no extra screen draws or rays.
            return .5f + (MathF.Asin(edge) + edge * MathF.Sqrt(1f - edge * edge)) / MathF.PI;
        }

        // Project the sun's finite disc against the sanctuary's solid architrave. Clip in ray
        // space instead of sampling a handful of directions: a slowly crossed edge
        // then changes coverage continuously, even with a paused weather clock.
        private static readonly Vector2[] SolarLimb = MakeSolarLimb();
        private const int LimbCount = 24;
        private static Vector2[] MakeSolarLimb()
        {
            var ring = new Vector2[LimbCount];
            for (int i = 0; i < ring.Length; i++)
            {
                float angle = MathF.Tau * i / ring.Length;
                ring[i] = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            }
            return ring;
        }
        private static readonly float SolarDoubleArea = LimbCount * MathF.Sin(MathF.Tau / LimbCount);
        private static readonly float SunTangent = 8.5f / (.99f * 246f);
        private static readonly Vector3 SunRight = Vector3.Normalize(Vector3.Cross(AetherfallRendererAssets.ToSunDirection, Vector3.Up)) * SunTangent;
        private static readonly Vector3 SunUp = Vector3.Normalize(Vector3.Cross(SunRight, AetherfallRendererAssets.ToSunDirection)) * SunTangent;
        private Vector3 _roofEye;
        private bool _hasRoofEye;
        private float _roofVisibility;

        private float LintelSunVisibility(Vector3 eye, Vector3 sun, CanyonPropsBuilder props)
        {
            if (_hasRoofEye && _roofEye == eye) return _roofVisibility;
            float templeCover = CoveredDisc(eye, sun, props.TempleRainLintel);
            _roofEye = eye;
            _hasRoofEye = true;
            return _roofVisibility = 1f - templeCover;
        }

        private static float CoveredDisc(Vector3 eye, Vector3 sun, BoundingBox box)
        {
            Vector3 lo = box.Min - eye, hi = box.Max - eye, center = (lo + hi) * .5f;
            Vector3 half = (hi - lo) * .5f;
            float far = Vector3.Dot(center, sun) + MathF.Abs(sun.X) * half.X +
                MathF.Abs(sun.Y) * half.Y + MathF.Abs(sun.Z) * half.Z;
            if (far <= 0f) return 0f;
            var pad = new Vector3(SunTangent * far + .001f);
            if (!new BoundingBox(lo - pad, hi + pad).Intersects(new Ray(Vector3.Zero, sun)).HasValue)
                return 0f;
            // A convex box's silhouette edges separate an eye-facing face and a
            // back face. Their planes through the eye bound its full shadow cone.
            // Clipping a convex 24-gon by six such planes adds at most six vertices.
            Span<Vector2> ring = stackalloc Vector2[LimbCount + 8];
            Span<Vector2> next = stackalloc Vector2[LimbCount + 8];
            SolarLimb.AsSpan().CopyTo(ring);
            return CoveredShape(lo, hi, center, sun, SunRight, SunUp, ring, next, LimbCount, SolarDoubleArea);
        }

        // Both roofs cross the playable approach, but neither slab blocks gameplay rays.
        // Clip the luminous receiver diamond, not its centre ray. Where their silhouettes
        // overlap, inclusion-exclusion prevents both a spurious gap and double attenuation.
        private static float ReceiverArchesCover(Vector3 eye, Vector3 delta, CanyonPropsBuilder props)
        {
            BoundingBox far = props.TempleRainLintel, near = props.ShoreRainLintel;
            float farCover = ReceiverLintelCover(eye, delta, far);
            if (farCover >= 1f || eye.Z <= near.Min.Z) return farCover;
            float nearCover = ReceiverLintelCover(eye, delta, near);
            if (nearCover <= 0f || farCover <= 0f || nearCover >= 1f) return MathF.Max(nearCover, farCover);
            // Both broad phases succeeded: clip once against both shadow cones.
            float shared = ReceiverCoverCore(eye, delta, near, new BoundingBox(far.Min - eye, far.Max - eye));
            return Math.Clamp(farCover + nearCover - shared, MathF.Max(farCover, nearCover), 1f);
        }

        private static float ReceiverLintelCover(Vector3 eye, Vector3 delta, BoundingBox box)
            => ReceiverCoverCore(eye, delta, box, null);

        private static float ReceiverCoverCore(Vector3 eye, Vector3 delta, BoundingBox box, BoundingBox? second)
        {
            // The receiver lies permanently on the north side, well beyond the slab.
            if (eye.Z <= box.Min.Z || eye.Z + delta.Z + 1.15f >= box.Min.Z) return 0f;
            float span = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
            if (span < .001f) return 0f;
            Vector3 side = new Vector3(-delta.Z, 0f, delta.X) * (1.15f / span);
            Vector3 up = Vector3.Up * 2.65f;
            // A ray to the centre need not touch, but it must cross the box
            // expanded by the most any point on the inner crystal can diverge.
            Vector3 pad = new(MathF.Abs(side.X) + .001f, up.Y + .001f, MathF.Abs(side.Z) + .001f);
            Vector3 lo = box.Min - eye, hi = box.Max - eye;
            if (!new BoundingBox(lo - pad, hi + pad).Intersects(new Ray(Vector3.Zero, delta)).HasValue) return 0f;
            // Four diamond vertices plus at most six silhouette planes per box.
            Span<Vector2> ring = stackalloc Vector2[16];
            Span<Vector2> next = stackalloc Vector2[16];
            ring[0] = Vector2.UnitX; ring[1] = Vector2.UnitY;
            ring[2] = -Vector2.UnitX; ring[3] = -Vector2.UnitY;
            return CoveredShape(lo, hi, (lo + hi) * .5f, delta, side, up, ring, next, 4, 4f, second);
        }

        // Clip either luminous silhouette in its local 2D coordinates. The
        // homogeneous half-planes stay continuous even close to the beam.
        private static float CoveredShape(Vector3 lo, Vector3 hi, Vector3 center, Vector3 aim,
            Vector3 right, Vector3 up, Span<Vector2> ring, Span<Vector2> next, int count, float doubleArea, BoundingBox? second = null)
        {
            bool clipped = false;
            for (int face = 0, end = second.HasValue ? 6 : 3; face < end; face++)
            {
                if (face == 3)
                {
                    var box = second.GetValueOrDefault();
                    lo = box.Min; hi = box.Max; center = (lo + hi) * .5f;
                }
                int axis = face < 3 ? face : face - 3;
                int j = (axis + 1) % 3, k = (axis + 2) % 3;
                for (int side = 0; side < 4; side++)
                {
                    bool jMax = (side & 1) != 0, kMax = (side & 2) != 0;
                    bool jFront = jMax ? Component(hi, j) < 0f : Component(lo, j) > 0f;
                    bool kFront = kMax ? Component(hi, k) < 0f : Component(lo, k) > 0f;
                    if (jFront == kFront) continue;
                    int bits = (jMax ? 1 << j : 0) | (kMax ? 1 << k : 0);
                    Vector3 a = new((bits & 1) != 0 ? hi.X : lo.X,
                        (bits & 2) != 0 ? hi.Y : lo.Y, (bits & 4) != 0 ? hi.Z : lo.Z);
                    Vector3 edge = axis == 0 ? Vector3.UnitX : axis == 1 ? Vector3.UnitY : Vector3.UnitZ;
                    Vector3 n = Vector3.Cross(a, edge);
                    if (Vector3.Dot(n, center) < 0f) n = -n;
                    Vector2 slope = new(Vector3.Dot(n, right), Vector3.Dot(n, up));
                    float intercept = Vector3.Dot(n, aim), bound = slope.Length();
                    if (intercept >= bound) continue;
                    if (intercept <= -bound) return 0f;
                    clipped = true;
                    int written = 0;
                    Vector2 prev = ring[count - 1];
                    float before = intercept + Vector2.Dot(slope, prev);
                    for (int i = 0; i < count; i++)
                    {
                        Vector2 cur = ring[i];
                        float after = intercept + Vector2.Dot(slope, cur);
                        if (before * after < 0f)
                            next[written++] = Vector2.Lerp(prev, cur, before / (before - after));
                        if (after >= 0f) next[written++] = cur;
                        prev = cur; before = after;
                    }
                    if (written < 3) return 0f;
                    count = written;
                    var swap = ring; ring = next; next = swap;
                }
            }
            if (!clipped) return 1f;
            float area = 0f;
            for (int i = 0, j = count - 1; i < count; j = i++)
                area += ring[j].X * ring[i].Y - ring[j].Y * ring[i].X;
            return Math.Clamp(area / doubleArea, 0f, 1f);
            static float Component(Vector3 v, int axis) => axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;
        }

        private static bool Visible(Vector3 origin, Vector3 direction, float distance, CanyonPropsBuilder props) =>
            !CanyonTerrain.RaycastTerrain(origin, direction, distance, out _)
            && !props.RaycastSolids(origin, direction, distance, out _);

        public void Dispose() => _bloom.Dispose();
    }
}
