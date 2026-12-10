using System;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.World;

namespace AetherfallFPS.Rendering
{
    internal sealed class CanyonValleyFog : IDisposable
    {
        internal const string AssetPath = "Rendering/Shaders/CanyonValleyFog.fxb";
        private static readonly BoundingBox Volume = new(new Vector3(-54f, CanyonTerrain.WaterLevel - 0.12f, -53f),
            new Vector3(54f, CanyonTerrain.WaterLevel + 11.4f, 62f));
        private static readonly Vector3[] Corners = Volume.GetCorners();
        // Fixed box. Keep its two four-corner layers in structure-of-arrays
        // form so even 128-bit machines can test four original corners at a time.
        private static readonly Vector128<float> ClipX0 = CornerAxis(0, 0), ClipX4 = CornerAxis(0, 4),
            ClipY0 = CornerAxis(1, 0), ClipY4 = CornerAxis(1, 4), ClipZ0 = CornerAxis(2, 0), ClipZ4 = CornerAxis(2, 4);
        private static Vector128<float> CornerAxis(int axis, int start)
        {
            Span<float> values = stackalloc float[4];
            for (int i = 0; i < values.Length; i++)
            {
                var p = Corners[start + i];
                values[i] = axis == 0 ? p.X : axis == 1 ? p.Y : p.Z;
            }
            return Vector128.LoadUnsafe(ref values[0]);
        }

        private static readonly int[] Edges = { 0, 1, 1, 2, 2, 3, 3, 0, 4, 5, 5, 6, 6, 7, 7, 4, 0, 4, 1, 5, 2, 6, 3, 7 };
        // Which box edges cross the plane depends only on the eight corner
        // signs. Pack the edge numbers in original order, with zero as sentinel.
        // Checking the corners once avoids classifying both ends of all 12 edges.
        private static readonly ulong[] CrossedEdges = BuildCrossedEdges();
        private static readonly Vector128<float>[] EdgeStart = new Vector128<float>[12], EdgeDelta = new Vector128<float>[12];

        static CanyonValleyFog()
        {
            for (int i = 0; i < 12; i++)
            {
                Vector3 a = Corners[Edges[2 * i]], b = Corners[Edges[2 * i + 1]];
                EdgeStart[i] = Vector128.Create(a.X, a.Y, a.Z, 0f);
                EdgeDelta[i] = Vector128.Create(b.X - a.X, b.Y - a.Y, b.Z - a.Z, 0f);
            }
        }

        private static ulong[] BuildCrossedEdges()
        {
            var table = new ulong[256];
            for (int mask = 0; mask < table.Length; mask++)
                for (int edge = Edges.Length - 2; edge >= 0; edge -= 2)
                    if ((((mask >> Edges[edge]) ^ (mask >> Edges[edge + 1])) & 1) != 0)
                        table[mask] = (table[mask] << 4) | (uint)(edge / 2 + 1);
            return table;
        }

        private const int MaxSlices = 26;
        private static readonly bool BasinLayering = Environment.GetEnvironmentVariable("AETHERFALL_BASIN_LAYERING") != "0";
        private static readonly bool BasinPassage = BasinLayering
            && Environment.GetEnvironmentVariable("AETHERFALL_BASIN_PASSAGE") != "0";
        private static readonly bool PassageFeather = BasinPassage
            && Environment.GetEnvironmentVariable("AETHERFALL_BASIN_PASSAGE_FEATHER") != "0";
        // Match the west stone bypass (roughly x=-0.6..-1.6, z=53.4..29.8).
        private static readonly Vector3 PassageCenter = new(-1.1f, 0f, 41.6f);
        private const float PassageHalfWidth = 6.8f;
        private const float PassageHalfLength = 17f;
        private const float PassageCut = 0.27f;
        private const float PassageShoulder = 0.72f;
        private const float OutsideSlope = 0.5f;
        private const float ShoulderStrength = (1f - PassageShoulder) * OutsideSlope;
        private readonly Effect _effect;
        private readonly float[] _depths = new float[8];
        private readonly Vector3[] _ring = new Vector3[12];
        private readonly Vector2[] _projected = new Vector2[12];
        // Bound each plane using the original expanded-triangle budget. Clipping
        // creates at most 12 fans with passage shoulders, 8 without them, or one
        // outside the passage. The weather ceiling can split each into two bands.
        // A convex band with T triangles has T+2 unique points.
        private static readonly int MaxIndicesPerSlice = PassageFeather ? 162 : BasinPassage ? 114 : 18;
        private static readonly int MaxBandsPerSlice = PassageFeather ? 24 : BasinPassage ? 16 : 2;
        // Offscreen, disabled and short basin views do not need the 26-slice
        // mesh budget. Grow at most twice per renderer; retain the high-water
        // arrays on tier changes so there is no per-frame rent/return churn.
        private const int MediumSlices = 14;
        private int _allocatedSlices;
        private VertexPositionTexture[] _vertices = Array.Empty<VertexPositionTexture>();
        // Keep duplicated boundary vertices between bands; independently clipped
        // coordinates there may differ in their low bits. Only share within a fan.
        private short[] _indices = Array.Empty<short>();

        private void EnsureSliceCapacity(int slices)
        {
            if (slices <= _allocatedSlices) return;
            int bucket = slices <= MediumSlices ? MediumSlices : MaxSlices;
            var vertices = new VertexPositionTexture[bucket * (MaxIndicesPerSlice / 3 + 2 * MaxBandsPerSlice)];
            var indices = new short[bucket * MaxIndicesPerSlice];
            _vertices = vertices;
            _indices = indices;
            _allocatedSlices = bucket;
            // The topology-prefix optimization refers to the previous index
            // array; nothing in a newly allocated array is a reusable prefix.
            _priorIndexCount = 0;
        }

        private int _indexCount, _priorIndexCount;
        // Splitting a convex fan at one horizontal plane adds at most six vertices:
        // 12 passage fans with the feather, 8 without, or one outside the passage.
        private const float PoolDepth = 3.6f;
        private const float PoolTop = CanyonTerrain.WaterLevel + PoolDepth;
        private bool _stillAir;
        private bool _unavailable;

        // Each fog object owns its effect. Resolve names once for this instance;
        // neither another renderer's effect nor a recreated fog can alias its state.
        private readonly EffectParameter _viewProjectionParam, _eyeParam, _keyParam, _tintParam, _atmosphereParam;
        private bool _tintInitialized, _lastStorm;
        private int _lastFlashBits;

        internal CanyonValleyFog(GraphicsDevice device, byte[] bytecode)
        {
            _effect = new Effect(device, bytecode);
            var parameters = _effect.Parameters;
            _viewProjectionParam = parameters["ViewProjection"];
            _eyeParam = parameters["Eye"];
            _keyParam = parameters["ToKey"];
            _tintParam = parameters["FogTint"];
            _atmosphereParam = parameters["Atmosphere"];
        }

        private void BindAtmosphere(Matrix viewProjection, Vector3 eye, float time, bool storm, float flash)
        {
            // A cached mesh has the same camera. These are fields of this
            // instance's private effect, not shared device state. Time/flash
            // can still advance while the player surveys the basin.
            if (_cameraUniformsDirty)
            {
                _viewProjectionParam.SetValue(viewProjection);
                _eyeParam.SetValue(eye);
                _cameraUniformsDirty = false;
            }
            if (!_tintInitialized)
                _keyParam.SetValue(AetherfallRendererAssets.ToSunDirection);

            int flashBits = storm ? BitConverter.SingleToInt32Bits(flash) : 0;
            if (!_tintInitialized || storm != _lastStorm || flashBits != _lastFlashBits)
            {
                _tintParam.SetValue(storm ? new Vector3(0.30f, 0.37f, 0.46f) + new Vector3(0.14f, 0.20f, 0.32f) * flash
                    : new Vector3(0.49f, 0.39f, 0.40f));
                _lastStorm = storm;
                _lastFlashBits = flashBits;
                _tintInitialized = true;
            }
            _atmosphereParam.SetValue(new Vector3(time, storm ? 1f : 0f, CanyonTerrain.WaterLevel));
        }

        internal bool TryDraw(GraphicsDevice device, Vector3 eye, Matrix view, Matrix projection,
            float time, bool storm, float flash, int quality)
        {
            if (_unavailable)
                return false;
            // A calm lake develops a shallow inversion. The prevailing storm wind pushes
            // the wet bank east. Switch profiles even when the camera has not moved.
            bool stillAir = BasinLayering && !storm;
            if (_stillAir != stillAir)
            {
                _stillAir = stillAir;
                _meshVertices = -1;
            }
            int vertices = PrepareVolume(eye, view, projection, quality);
            if (vertices == 0)
                return true;

            var previousBlend = device.BlendState;
            var previousDepth = device.DepthStencilState;
            var previousRaster = device.RasterizerState;
            try
            {
                device.BlendState = BlendState.NonPremultiplied;
                device.DepthStencilState = DepthStencilState.DepthRead;
                device.RasterizerState = RasterizerState.CullNone;
                BindAtmosphere(_meshViewProjection, eye, time, storm, flash);
                _effect.CurrentTechnique.Passes[0].Apply();
                device.DrawUserIndexedPrimitives(PrimitiveType.TriangleList, _vertices, 0, vertices, _indices, 0, _indexCount / 3);
                return true;
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is InvalidOperationException)
            {
                _unavailable = true;
                global::AetherfallFPS.AetherfallFPS.LogDiag($"Basin fog draw unavailable: {ex.Message}");
                return false;
            }
            finally
            {
                device.BlendState = previousBlend;
                device.DepthStencilState = previousDepth;
                device.RasterizerState = previousRaster;
            }
        }

        // Only geometry depends on this key: the shader still receives fresh weather,
        // time on every draw. Cache empty views, including their projection.
        private Matrix _meshView, _meshProjection, _meshViewProjection;
        private bool _cameraUniformsDirty = true;
        private Vector3 _meshEye;
        private int _meshQuality, _meshVertices = -1;

        private int PrepareVolume(Vector3 eye, Matrix view, Matrix projection, int quality)
        {
            if (_meshVertices >= 0 && quality == _meshQuality &&
                SameBits(ref eye, ref _meshEye) && SameBits(ref view, ref _meshView) &&
                SameBits(ref projection, ref _meshProjection))
                return _meshVertices;

            // Use the original projection as the key; multiply once on a
            // miss, not once per frame followed by comparing the product.
            Matrix viewProjection = view * projection;
            _meshProjection = projection;
            _cameraUniformsDirty = true;
            _priorIndexCount = _indexCount;
            _indexCount = 0;
            int count = OutsideView(eye, viewProjection) ? 0 : BuildVolume(eye, view, viewProjection, quality);
            _meshViewProjection = viewProjection;
            _meshEye = eye;
            _meshView = view;
            _meshQuality = quality;
            return _meshVertices = count;
        }

        // A turn on either balcony can leave the whole basin outside a lateral
        // clip plane even though it still has positive forward depth. Reject the
        // enclosing box, never individual wisps. The small guard retains grazing
        // views against floating-point disagreement with the rasterizer.
        private static bool OutsideView(Vector3 eye, Matrix viewProjection)
        {
            if (Volume.Contains(eye) != ContainmentType.Disjoint)
                return false;

            if (Vector128.IsHardwareAccelerated)
            {
                int mask = CommonClipPlanes(ClipX0, ClipY0, ClipZ0, ref viewProjection);
                return mask != 0 && (mask & CommonClipPlanes(ClipX4, ClipY4, ClipZ4, ref viewProjection)) != 0;
            }
            int common = 31;
            for (int i = 0; i < Corners.Length; i++)
            {
                Vector4 p = Vector4.Transform(Corners[i], viewProjection);
                const float pad = 0.002f;
                int sides = (p.X < -p.W - pad ? 1 : 0) | (p.X > p.W + pad ? 2 : 0)
                    | (p.Y < -p.W - pad ? 4 : 0) | (p.Y > p.W + pad ? 8 : 0)
                    | (p.W < -pad ? 16 : 0);
                common &= sides;
                if (common == 0)
                    return false;
            }
            return true;
        }

        // Per group retain only planes on whose outside all four corners lie.
        // Intersect the two masks, never just their booleans: groups rejected by
        // different planes do not prove the fog is invisible. Keep FNA transform
        // evaluation order, padding and strict comparisons; clip Z is unused.
        private static int CommonClipPlanes(Vector128<float> x, Vector128<float> y, Vector128<float> z, ref Matrix m)
        {
            var w = x * m.M14 + y * m.M24 + z * m.M34 + Vector128.Create(m.M44);
            var cx = x * m.M11 + y * m.M21 + z * m.M31 + Vector128.Create(m.M41);
            var cy = x * m.M12 + y * m.M22 + z * m.M32 + Vector128.Create(m.M42);
            var pad = Vector128.Create(.002f);
            var hi = w + pad;
            var lo = -w - pad;
            return (Vector128.LessThanAll(cx, lo) ? 1 : 0) | (Vector128.GreaterThanAll(cx, hi) ? 2 : 0)
                | (Vector128.LessThanAll(cy, lo) ? 4 : 0) | (Vector128.GreaterThanAll(cy, hi) ? 8 : 0)
                | (Vector128.LessThanAll(w, -pad) ? 16 : 0);
        }

        // Do not round a camera pose or collapse IEEE signed zero at the polar seam.
        private static bool SameBits<T>(ref T a, ref T b) where T : unmanaged =>
            MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref a, 1)).SequenceEqual(
                MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref b, 1)));

        private int BuildVolume(Vector3 eye, Matrix view, Matrix viewProjection, int quality)
        {
            Vector3 forward = -new Vector3(view.M13, view.M23, view.M33);
            Vector3 right = new(view.M11, view.M21, view.M31);
            Vector3 up = new(view.M12, view.M22, view.M32);
            float near = float.PositiveInfinity;
            float far = float.NegativeInfinity;
            for (int i = 0; i < Corners.Length; i++)
            {
                float depth = Vector3.Dot(Corners[i] - eye, forward);
                _depths[i] = depth;
                near = MathF.Min(near, depth);
                far = MathF.Max(far, depth);
            }
            near = MathF.Max(0.30f, near);
            if (far <= near)
                return 0;

            // At a 4.25 m threshold, grow a thin final slice instead of rephasing
            // every visible wisp. Saturated views retain their original distribution.
            float intervals = Math.Clamp((far - near) / 4.25f, 1f, quality >= 2 ? MaxSlices : MediumSlices);
            int slices = (int)MathF.Ceiling(intervals);
            int vertices = 0;
            float passageNear = float.PositiveInfinity, passageFar = float.NegativeInfinity;
            if (BasinPassage)
            {
                var center = new Vector3(PassageCenter.X, (Volume.Min.Y + Volume.Max.Y) * 0.5f, PassageCenter.Z);
                float depth = Vector3.Dot(center - eye, forward);
                float xReach = MathF.Abs(forward.X) * PassageHalfWidth;
                float zReach = MathF.Abs(forward.Z) * PassageHalfLength;
                // A diamond's support is max, not the sum of its axial radii.
                // Keep the old broad test in compatibility captures.
                float flatReach = PassageFeather ? MathF.Max(xReach, zReach) : (xReach + zReach);
                float reach = flatReach + MathF.Abs(forward.Y) * (Volume.Max.Y - Volume.Min.Y) * 0.5f;
                passageNear = depth - reach - 0.0001f;
                passageFar = depth + reach + 0.0001f;
            }
            // A slice can intersect the volume but miss the top or bottom of the
            // screen entirely. Clip the depth range of the box against each of
            // those half-spaces separately; their intersection is conservative.
            // Keep the original slice positions and thickness, including gaps.
            float visibleNear = near, visibleFar = far;
            // Near-level travel rarely eliminates enough work to repay the box clip.
            if (MathF.Abs(forward.Y) > 0.22f)
                TightenVerticalRange(viewProjection, ref visibleNear, ref visibleFar);
            // A side-on view of the basin rim often has plenty of fog within
            // forward depth, but its deeper cross-sections lie off the screen.
            // Bound the depths of the box remaining inside each lateral plane;
            // do not change the spacing/order of the surviving slices.
            if (eye.X < Volume.Min.X || eye.X > Volume.Max.X
                || eye.Z < Volume.Min.Z || eye.Z > Volume.Max.Z)
                TightenHorizontalRange(viewProjection, ref visibleNear, ref visibleFar);
            if (visibleNear > visibleFar)
                return 0;
            EnsureSliceCapacity(slices);
            float back = SliceDepth(slices);
            for (int slice = slices - 1; slice >= 0; slice--)
            {
                float front = SliceDepth(slice);
                float depth = (front + back) * 0.5f;
                float thickness = back - front;
                back = front; // The adjoining slice reuses this exact boundary.
                if (depth < visibleNear || depth > visibleFar)
                    continue;
                int count = MakeSlice(depth, right, up);
                if (count < 3)
                    continue;

                if (depth > passageNear && depth < passageFar)
                    EmitPassageSlice(_ring.AsSpan(0, count), thickness, ref vertices);
                else
                    EmitFan(_ring.AsSpan(0, count), thickness, false, ref vertices);
            }
            return vertices;

            float SliceDepth(int i)
            {
                float fraction = MathF.Min(1f, i / intervals);
                return near + (far - near) * fraction * (0.42f + 0.58f * fraction);
            }
        }

        private void TightenHorizontalRange(Matrix vp, ref float near, ref float far)
        {
            Span<float> left = stackalloc float[8], right = stackalloc float[8];
            for (int i = 0; i < Corners.Length; i++)
            {
                Vector3 v = Corners[i];
                float x = v.X * vp.M11 + v.Y * vp.M21 + v.Z * vp.M31 + vp.M41;
                float w = v.X * vp.M14 + v.Y * vp.M24 + v.Z * vp.M34 + vp.M44;
                // Expand clip and depth like the vertical bound; even clipped
                // near-plane points are enclosed by both lateral half-spaces.
                left[i] = w + x + .02f;
                right[i] = w - x + .02f;
            }
            Tighten(left, ref near, ref far);
            Tighten(right, ref near, ref far);
        }

        private void TightenVerticalRange(Matrix vp, ref float near, ref float far)
        {
            Span<float> top = stackalloc float[8], bottom = stackalloc float[8];
            for (int i = 0; i < Corners.Length; i++)
            {
                Vector3 v = Corners[i];
                float y = v.X * vp.M12 + v.Y * vp.M22 + v.Z * vp.M32 + vp.M42;
                float w = v.X * vp.M14 + v.Y * vp.M24 + v.Z * vp.M34 + vp.M44;
                // Expand clip and depth boundaries by substantially more than
                // single-precision interpolation error at canyon scale.
                top[i] = w - y + .02f;
                bottom[i] = w + y + .02f;
            }
            Tighten(top, ref near, ref far);
            Tighten(bottom, ref near, ref far);
        }

        private void Tighten(ReadOnlySpan<float> side, ref float near, ref float far)
        {
            float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
            int kept = 0;
            for (int i = 0; i < side.Length; i++)
                if (side[i] >= 0f)
                {
                    kept |= 1 << i;
                    lo = MathF.Min(lo, _depths[i]);
                    hi = MathF.Max(hi, _depths[i]);
                }
            if (kept == 255) return;
            // The extrema of a linear coordinate on the clipped convex box
            // occur at a retained corner or an intersection on an original edge.
            for (int e = 0; e < Edges.Length; e += 2)
            {
                int a = Edges[e], b = Edges[e + 1];
                if (((kept >> a ^ kept >> b) & 1) == 0) continue;
                float t = side[a] / (side[a] - side[b]);
                float z = _depths[a] + (_depths[b] - _depths[a]) * t;
                lo = MathF.Min(lo, z);
                hi = MathF.Max(hi, z);
            }
            near = MathF.Max(near, lo - .02f);
            far = MathF.Min(far, hi + .02f);
        }

        // The existing effect multiplies density by step.x. Pool the thicker air near
        // the lower, southern/eastern shore; let it thin upward toward the northwestern
        // temple climb. This affine world-space term interpolates identically across
        // the fan triangles as the player turns, with the same slice/triangle budgets.
        // It lies in [0.32, 1.56] throughout Volume; the effect retains its own shoreline
        // and height falloffs, and the existing depth read still lets banks occlude fog.
        private static float BasinThicknessGain(Vector3 position) =>
            1.09f + 0.0055f * position.Z + 0.0022f * position.X
            - 0.031f * (position.Y - CanyonTerrain.WaterLevel);

        private static float PassageStrength(Vector3 position)
        {
            float x = (position.X - PassageCenter.X) / PassageHalfWidth;
            float z = (position.Z - PassageCenter.Z) / PassageHalfLength;
            if (!PassageFeather)
                return MathF.Max(0f, 1f - MathF.Abs(x) - MathF.Abs(z));
            float r = MathF.Abs(x) + MathF.Abs(z);
            // Lift no extra fog: keep the center, make the outer edge approach
            // the undisturbed air with half its former optical-thickness slope.
            return r <= PassageShoulder
                ? 1f - (1f - ShoulderStrength) * r / PassageShoulder
                : OutsideSlope * MathF.Max(0f, 1f - r);
        }

        // Crosswind lifts a low bank of lake mist into the eastern chute. The wet
        // ceiling rises 9 cm/m downwind, crossing the water at x=-25. The old
        // uniform storm column thins above it, so the far rim stays readable.
        // Both sides of this tilted plane are affine in world coordinates.
        private float FogCeiling(float x) => _stillAir ? PoolTop :
            CanyonTerrain.WaterLevel + 2.25f + .09f * x;

        // Each band has one climate and passage classification. Specialize its
        // short inner loop so neither constant flag nor the unused climate
        // expression is tested at each vertex. Keep the scalar arithmetic order.
        private readonly struct Calm { }
        private readonly struct Storm { }
        private readonly struct Notch { }
        private readonly struct Outside { }
        private static void FillBand<TClimate, TZone>(ReadOnlySpan<Vector3> points,
            Span<VertexPositionTexture> dst, float thickness)
            where TClimate : struct where TZone : struct
        {
            for (int i = 0; i < points.Length; i++)
            {
                Vector3 p = points[i];
                float gain = BasinLayering ? BasinThicknessGain(p) : 1f;
                if (typeof(TZone) == typeof(Notch))
                    gain -= PassageCut * PassageStrength(p);
                if (typeof(TClimate) == typeof(Calm))
                {
                    float pool = MathF.Max(0f, (PoolTop - p.Y) / PoolDepth);
                    gain += .94f * (pool - .27182f);
                }
                else if (BasinLayering)
                {
                    float below = MathF.Max(0f, CanyonTerrain.WaterLevel + 2.25f + .09f * p.X - p.Y);
                    gain += .20f * below - .15f;
                }
                dst[i] = new VertexPositionTexture(p, new Vector2(thickness * gain, 0f));
            }
        }

        private void EmitFan(ReadOnlySpan<Vector3> points, float thickness, bool passage, ref int vertices)
        {
            if (points.Length < 3)
                return;
            if (BasinLayering)
            {
                // Clip once at the current ceiling, so both linear density
                // gradients interpolate in world space, independent of camera yaw.
                // The incoming fans have at most 16 vertices (the two band
                // buffers below allow the resulting intersection pair). Classify
                // once and reuse the signed heights on both incident edges.
                Span<float> heights = stackalloc float[16];
                bool below = false, above = false;
                for (int i = 0; i < points.Length; i++)
                {
                    float ceiling = FogCeiling(points[i].X);
                    heights[i] = points[i].Y - ceiling;
                    below |= points[i].Y < ceiling;
                    above |= points[i].Y > ceiling;
                }
                if (below && above)
                {
                    Span<Vector3> low = stackalloc Vector3[18];
                    Span<Vector3> high = stackalloc Vector3[18];
                    int nl = 0, nh = 0;
                    Vector3 a = points[^1];
                    float ay = heights[points.Length - 1];
                    for (int i = 0; i < points.Length; i++)
                    {
                        Vector3 b = points[i];
                        float by = heights[i];
                        if ((ay < 0f && by > 0f) || (ay > 0f && by < 0f))
                        {
                            Vector3 hit = Vector3.Lerp(a, b, ay / (ay - by));
                            hit.Y = FogCeiling(hit.X);
                            low[nl++] = hit;
                            high[nh++] = hit;
                        }
                        if (by <= 0f) low[nl++] = b;
                        if (by >= 0f) high[nh++] = b;
                        a = b;
                        ay = by;
                    }
                    EmitBand(low[..nl], thickness, passage, ref vertices);
                    EmitBand(high[..nh], thickness, passage, ref vertices);
                    return;
                }
            }
            EmitBand(points, thickness, passage, ref vertices);
        }

        private void EmitBand(ReadOnlySpan<Vector3> points, float thickness, bool passage, ref int vertices)
        {
            if (points.Length < 3) return;
            // Each fan owns a contiguous vertex range. Publish the new cursors
            // once, not after every component of every triangle; the implicit
            // first corner and winding are exactly the original triangle fan.
            int n = points.Length;
            int first = vertices;
            Span<VertexPositionTexture> dst = _vertices.AsSpan(first, n);
            if (_stillAir)
            {
                if (passage) FillBand<Calm, Notch>(points, dst, thickness);
                else FillBand<Calm, Outside>(points, dst, thickness);
            }
            else
            {
                if (passage) FillBand<Storm, Notch>(points, dst, thickness);
                else FillBand<Storm, Outside>(points, dst, thickness);
            }
            vertices += n;
            Span<short> triangles = _indices.AsSpan(_indexCount, 3 * (n - 2));
            _indexCount += triangles.Length;
            // A moving plane often keeps the same fan topology. In the previous
            // valid prefix, triangle base indices increase strictly *between*
            // fans and are constant within one. Matching the first triangle's
            // base and second index proves we start at its first triangle;
            // matching the last base proves the requested prefix stays in it.
            // Earlier writes in this build are strictly before this range.
            if (n > 3 && _indexCount <= _priorIndexCount && triangles[0] == first
                && triangles[1] == first + 1 && triangles[^3] == first)
                return;
            for (int j = 0, next = first + 2; j < triangles.Length; j += 3, next++)
            {
                triangles[j] = (short)first;
                triangles[j + 1] = (short)(next - 1);
                triangles[j + 2] = (short)next;
            }
        }

        private void EmitPassageSlice(ReadOnlySpan<Vector3> ring, float thickness, ref int vertices)
        {
            // Clip a slice only around the west cover bypass. The density
            // notch is affine in its four quadrants; sharing those boundaries lets
            // it interpolate in world space without swimming as the player turns.
            Span<Vector3> cur = stackalloc Vector3[14];
            Span<Vector3> next = stackalloc Vector3[14];
            Span<Vector3> outer = stackalloc Vector3[14];
            ring.CopyTo(cur);
            int count = ring.Length;
            for (int side = 0; side < 4; side++)
            {
                float nx = (side < 2 ? 1f : -1f) / PassageHalfWidth;
                float nz = ((side & 1) == 0 ? 1f : -1f) / PassageHalfLength;
                count = Split(cur[..count], next, outer, nx, nz, 1f, out int outsideCount);
                EmitFan(outer[..outsideCount], thickness, false, ref vertices);
                if (count < 3)
                    return;
                Span<Vector3> swap = cur;
                cur = next;
                next = swap;
            }
            int west = Split(cur[..count], next, outer, 1f, 0f, 0f, out int east);
            Span<Vector3> north = stackalloc Vector3[14];
            Span<Vector3> south = stackalloc Vector3[14];
            EmitQuadrants(next[..west], north, south, -1f, thickness, ref vertices);
            EmitQuadrants(outer[..east], north, south, 1f, thickness, ref vertices);
        }

        private void EmitQuadrants(ReadOnlySpan<Vector3> half, Span<Vector3> north, Span<Vector3> south,
            float signX, float thickness, ref int vertices)
        {
            if (half.Length < 3)
                return;
            int northCount = Split(half, north, south, 0f, 1f, 0f, out int southCount);
            EmitSector(north[..northCount], signX, -1f, thickness, ref vertices);
            EmitSector(south[..southCount], signX, 1f, thickness, ref vertices);
        }

        private void EmitSector(ReadOnlySpan<Vector3> sector, float signX, float signZ, float thickness, ref int vertices)
        {
            if (sector.Length < 3)
                return;
            if (!PassageFeather)
            {
                EmitFan(sector, thickness, true, ref vertices);
                return;
            }

            // Split at the field's actual world-space kink: both regions now
            // interpolate the exact piecewise-affine strength with a shared edge.
            Span<Vector3> inside = stackalloc Vector3[16];
            Span<Vector3> outside = stackalloc Vector3[16];
            int core = Split(sector, inside, outside, signX / PassageHalfWidth, signZ / PassageHalfLength,
                PassageShoulder, out int shoulder);
            EmitFan(inside[..core], thickness, true, ref vertices);
            EmitFan(outside[..shoulder], thickness, true, ref vertices);
        }

        private static int Split(ReadOnlySpan<Vector3> source, Span<Vector3> inside, Span<Vector3> outside,
            float nx, float nz, float limit, out int outCount)
        {
            int inCount = 0;
            outCount = 0;
            Vector3 previous = source[^1];
            float oldDist = Distance(previous, nx, nz, limit);
            for (int i = 0; i < source.Length; i++)
            {
                Vector3 p = source[i];
                float dist = Distance(p, nx, nz, limit);
                if ((oldDist <= 0f) != (dist <= 0f))
                {
                    // An exact crossing at an existing corner goes to the opposite
                    // polygon once; the corner's own polygon already has it.
                    if (oldDist == 0f)
                        outside[outCount++] = previous;
                    else if (dist == 0f)
                        outside[outCount++] = p;
                    else
                    {
                        Vector3 hit = Vector3.Lerp(previous, p, oldDist / (oldDist - dist));
                        inside[inCount++] = hit;
                        outside[outCount++] = hit;
                    }
                }
                if (dist <= 0f)
                    inside[inCount++] = p;
                else
                    outside[outCount++] = p;
                previous = p;
                oldDist = dist;
            }
            return inCount;
        }

        private static float Distance(Vector3 point, float nx, float nz, float limit) =>
            (point.X - PassageCenter.X) * nx + (point.Z - PassageCenter.Z) * nz - limit;

        private int MakeSlice(float depth, Vector3 right, Vector3 up)
        {
            int count = 0;
            Vector3 center = Vector3.Zero;
            int mask;
            if (Vector256.IsHardwareAccelerated)
                mask = (int)Vector256.LessThanOrEqual(Vector256.LoadUnsafe(ref _depths[0]), Vector256.Create(depth)).ExtractMostSignificantBits();
            else if (Vector128.IsHardwareAccelerated)
            {
                var d = Vector128.Create(depth);
                mask = (int)(Vector128.LessThanOrEqual(Vector128.LoadUnsafe(ref _depths[0]), d).ExtractMostSignificantBits()
                    | (Vector128.LessThanOrEqual(Vector128.LoadUnsafe(ref _depths[4]), d).ExtractMostSignificantBits() << 4));
            }
            else
                mask = (_depths[0] <= depth ? 1 : 0) | (_depths[1] <= depth ? 2 : 0)
                | (_depths[2] <= depth ? 4 : 0) | (_depths[3] <= depth ? 8 : 0)
                | (_depths[4] <= depth ? 16 : 0) | (_depths[5] <= depth ? 32 : 0)
                | (_depths[6] <= depth ? 64 : 0) | (_depths[7] <= depth ? 128 : 0);
            for (ulong crossed = CrossedEdges[mask]; crossed != 0; crossed >>= 4)
            {
                int edge = ((int)(crossed & 15) - 1) * 2;
                int a = Edges[edge], b = Edges[edge + 1];
                float start = _depths[a], end = _depths[b];
                float t = (depth - start) / (end - start);
                Vector3 point;
                if (Vector128.IsHardwareAccelerated)
                {
                    int i = edge >> 1;
                    var v = EdgeStart[i] + EdgeDelta[i] * t;
                    point = new Vector3(v.GetElement(0), v.GetElement(1), v.GetElement(2));
                }
                else
                    point = Vector3.Lerp(Corners[a], Corners[b], t);
                _ring[count++] = point;
                center += point;
            }
            if (count < 3)
                return 0;

            center /= count;
            // A plane clips a box into at most six corners. Stable insertion sorting
            // their projected directions avoids an atan2 per corner and a general sort.
            for (int i = 0; i < count; i++)
            {
                Vector3 point = _ring[i];
                Vector3 delta = point - center;
                Vector2 projected = new(Vector3.Dot(delta, right), Vector3.Dot(delta, up));
                int at = i;
                while (at > 0 && PolarBefore(projected, _projected[at - 1]))
                {
                    _projected[at] = _projected[at - 1];
                    _ring[at] = _ring[at - 1];
                    at--;
                }
                _projected[at] = projected;
                _ring[at] = point;
            }
            return count;
        }

        private static bool PolarBefore(Vector2 left, Vector2 right)
        {
            // At the branch cut, signed zero matters to atan2. Keep the original
            // rule there and for nearly coincident rays, where a rounded cross
            // product can lose the ordering.
            if (left.Y != 0f && right.Y != 0f)
            {
                bool leftLower = left.Y < 0f;
                if (leftLower != (right.Y < 0f))
                    return leftLower;

                float cross = left.X * right.Y - left.Y * right.X;
                float scale = (MathF.Abs(left.X) + MathF.Abs(left.Y)) * (MathF.Abs(right.X) + MathF.Abs(right.Y));
                if (MathF.Abs(cross) > 0.000002f * scale)
                    return cross > 0f;
            }
            return MathF.Atan2(left.Y, left.X) < MathF.Atan2(right.Y, right.X);
        }

        public void Dispose() => _effect.Dispose();
    }
}
