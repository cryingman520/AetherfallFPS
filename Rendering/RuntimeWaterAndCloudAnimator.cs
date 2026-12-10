using System;
using System.Runtime.InteropServices;
using FloatLanes = System.Numerics.Vector<float>;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AetherfallFPS.Rendering
{
    public sealed class RuntimeWaterAndCloudAnimator : IDisposable
    {
        private const int LowQualitySize = 128;
        private const int HighQualitySize = 256;
        private const float LowUpdateIntervalSeconds = 0.40f;
        private const float HighUpdateIntervalSeconds = 0.12f;
        private const float WaterUvScrollSpeed = 0.042f;
        private const float CloudUvScrollSpeed = 0.014f;
        private const int HighRefreshRows = 64;
        private const int LowRefreshRows = 32;

        private readonly GraphicsDevice _gd;
        private readonly int _size;
        private readonly int _mask;
        private readonly float _invSize;

        // Both GPU textures retain their own last completed frame. Only one
        // CPU image is ever in flight; a rewind abandons it and restarts at row 0.
        private readonly Color[] _refreshPixels;

        private readonly float[] _waterNoiseA;
        private readonly float[] _waterNoiseB;
        private readonly float[] _cloudNoiseBase;
        private readonly float[] _cloudNoiseDetail;

        private float _updateIntervalSeconds;
        private float _lastTotalSeconds;
        private float _nextWaterUpdateTime;
        private float _nextCloudUpdateTime;
        private bool _lastUpdatedWater;
        private int _refreshRow = -1;
        private float _refreshSampleTime;
        private bool _refreshingWater;
        private bool _disposed;

        // F8 re-entry rebuilds renderer assets on the same live graphics device.
        // Keep only deterministic CPU seed fields and frame zero, never a GPU
        // texture, an advancing clock, or the scratch image of an active animator.
        private sealed class StartFrame
        {
            public float[] WaterA, WaterB, CloudBase, CloudDetail;
            public Color[] Water, Cloud;
        }
        private sealed class DeviceStarts { public StartFrame Low, High; }
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GraphicsDevice, DeviceStarts> Starts = new();

        private static DeviceStarts CreateDeviceStarts(GraphicsDevice device)
        {
            device.Disposing += OnDeviceDisposing;
            return new DeviceStarts();
        }

        private static void OnDeviceDisposing(object sender, EventArgs args)
        {
            if (sender is GraphicsDevice device)
            {
                device.Disposing -= OnDeviceDisposing;
                Starts.Remove(device);
            }
        }

        public RuntimeWaterAndCloudAnimator(GraphicsDevice gd, int qualityTier = 2)
        {
            _gd = gd ?? throw new ArgumentNullException(nameof(gd));
            if (_gd.IsDisposed)
            {
                throw new ObjectDisposedException(nameof(GraphicsDevice));
            }

            ActiveQualityTier = qualityTier <= 1 ? 1 : 2;
            _size = ActiveQualityTier <= 1 ? LowQualitySize : HighQualitySize;
            _mask = _size - 1;
            _invSize = 1f / _size;
            _updateIntervalSeconds = ActiveQualityTier <= 1 ? LowUpdateIntervalSeconds : HighUpdateIntervalSeconds;

            int pixelCount = _size * _size;
            _refreshPixels = new Color[pixelCount];

            // Construction and SetData are main graphics-thread operations.
            var starts = Starts.GetValue(_gd, CreateDeviceStarts);
            var frame = ActiveQualityTier == 1 ? starts.Low : starts.High;
            _waterNoiseA = frame?.WaterA ?? BuildTileableFbmTable(_size, 4, 4, 3, 104729);
            _waterNoiseB = frame?.WaterB ?? BuildTileableFbmTable(_size, 8, 8, 2, 224737);
            _cloudNoiseBase = frame?.CloudBase ?? BuildTileableFbmTable(_size, 3, 3, 4, 350377);
            _cloudNoiseDetail = frame?.CloudDetail ?? BuildTileableFbmTable(_size, 8, 8, 3, 479909);

            WaterTexture = new Texture2D(_gd, _size, _size, false, SurfaceFormat.Color);
            CloudTexture = new Texture2D(_gd, _size, _size, false, SurfaceFormat.Color);

            if (frame == null)
            {
                RenderWater(0f, 0, _size);
                WaterTexture.SetData(_refreshPixels);
                var firstWater = (Color[])_refreshPixels.Clone();
                RenderCloud(0f, 0, _size);
                CloudTexture.SetData(_refreshPixels);
                frame = new StartFrame { WaterA = _waterNoiseA, WaterB = _waterNoiseB,
                    CloudBase = _cloudNoiseBase, CloudDetail = _cloudNoiseDetail,
                    Water = firstWater, Cloud = (Color[])_refreshPixels.Clone() };
                if (ActiveQualityTier == 1) starts.Low = frame; else starts.High = frame;
            }
            else
            {
                WaterTexture.SetData(frame.Water);
                CloudTexture.SetData(frame.Cloud);
            }

            // Stagger updates by half an interval so water and cloud never share a frame budget
            _lastTotalSeconds = 0f;
            _nextWaterUpdateTime = _updateIntervalSeconds * 0.5f;
            _nextCloudUpdateTime = _updateIntervalSeconds;
            _lastUpdatedWater = false;
        }

        public Texture2D WaterTexture { get; }

        public Texture2D CloudTexture { get; }

        public float WaterUvPhase { get; private set; }

        public float CloudUvPhase { get; private set; }

        public int ActiveQualityTier { get; private set; }

        public int TextureSize => _size;

        public bool IsDisposed => _disposed;

        public void SetRefreshQualityTier(int qualityTier)
        {
            ActiveQualityTier = qualityTier <= 1 ? 1 : 2;
            _updateIntervalSeconds = ActiveQualityTier <= 1 ? LowUpdateIntervalSeconds : HighUpdateIntervalSeconds;
        }

        public void Update(float totalSeconds)
        {
            if (_disposed || _gd.IsDisposed || WaterTexture.IsDisposed || CloudTexture.IsDisposed)
            {
                return;
            }

            if (!float.IsFinite(totalSeconds))
            {
                return;
            }

            if (totalSeconds < _lastTotalSeconds)
            {
                _nextWaterUpdateTime = totalSeconds;
                _nextCloudUpdateTime = totalSeconds + _updateIntervalSeconds * 0.5f;
                _refreshRow = -1;
            }

            _lastTotalSeconds = totalSeconds;

            WaterUvPhase = Wrap01(totalSeconds * WaterUvScrollSpeed);
            CloudUvPhase = Wrap01(totalSeconds * CloudUvScrollSpeed);

            if (_refreshRow < 0)
            {
                bool waterDue = totalSeconds >= _nextWaterUpdateTime;
                bool cloudDue = totalSeconds >= _nextCloudUpdateTime;
                if (!waterDue && !cloudDue)
                    return;

                _refreshingWater = waterDue && (!cloudDue || !_lastUpdatedWater);
                _refreshSampleTime = totalSeconds;
                _refreshRow = 0;
            }

            // Every row samples the same time. Keep the previous texture visible
            // until every row of the next frame has been generated.
            int batch = ActiveQualityTier == 2 ? HighRefreshRows : LowRefreshRows;
            int endRow = Math.Min(_size, _refreshRow + batch);
            if (_refreshingWater)
                RenderWater(_refreshSampleTime, _refreshRow, endRow);
            else
                RenderCloud(_refreshSampleTime, _refreshRow, endRow);

            _refreshRow = endRow;
            if (endRow < _size)
                return;

            if (_refreshingWater)
            {
                WaterTexture.SetData(_refreshPixels);
                _nextWaterUpdateTime = _refreshSampleTime + _updateIntervalSeconds;
            }
            else
            {
                CloudTexture.SetData(_refreshPixels);
                _nextCloudUpdateTime = _refreshSampleTime + _updateIntervalSeconds;
            }
            _lastUpdatedWater = _refreshingWater;
            _refreshRow = -1;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            if (WaterTexture != null && !WaterTexture.IsDisposed)
            {
                WaterTexture.Dispose();
            }

            if (CloudTexture != null && !CloudTexture.IsDisposed)
            {
                CloudTexture.Dispose();
            }

            _disposed = true;
        }

        private void RenderWater(float time, int startRow, int endRow)
        {
            // Keep the scalar JIT loop separate: extra SIMD spans and temporaries
            // would otherwise affect register allocation even without hardware lanes.
            if (System.Numerics.Vector.IsHardwareAccelerated && _size % FloatLanes.Count == 0
                && float.IsFinite(time * -2.15f))
                RenderWaterVector(time, startRow, endRow);
            else
                RenderWaterScalar(time, startRow, endRow);
        }

        private void RenderWaterScalar(float time, int startRow, int endRow)
        {
            Vector3 colDeep = new Vector3(0.075f, 0.310f, 0.380f);
            Vector3 colMid = new Vector3(0.145f, 0.560f, 0.610f);
            Vector3 colCaustic = new Vector3(0.575f, 0.960f, 0.945f);
            Vector3 colSunset = new Vector3(0.995f, 0.800f, 0.515f);
            Vector3 colGlint = new Vector3(1.000f, 0.965f, 0.840f);

            float driftA_U = time * 0.052f;
            float driftA_V = time * 0.031f;
            float driftB_U = -time * 0.041f;
            float driftB_V = time * 0.058f;
            float phase1 = time * 1.65f;
            float phase2 = -time * 2.15f;
            float phase3 = time * 1.15f;

            // The first caustic lookup's X address is constant down a column;
            // both lookups' Y addresses are constant across each row. Retain the
            // original wrapped coordinates and X-then-Y interpolation exactly.
            Span<(int A, int B, float T)> columns = stackalloc (int, int, float)[_size];
            for (int x = 0; x < _size; ++x)
                columns[x] = NoiseAxis(x * _invSize + driftA_U, 1);

            for (int y = startRow; y < endRow; y++)
            {
                float v = y * _invSize;
                int rowOffset = y * _size;
                float vBase1 = v * 4f * MathF.Tau + phase1;
                float vBase2 = v * 7f * MathF.Tau + phase2;
                var rowA = NoiseAxis(v + driftA_V, _size);
                var rowB = NoiseAxis(v + driftB_V, _size);
                for (int x = 0; x < _size; x++)
                {
                    float u = x * _invSize;

                    float n1 = SampleNoise(_waterNoiseA, columns[x], rowA);
                    var columnB = NoiseAxis(u + driftB_U + (n1 - 0.5f) * 0.08f, 1);
                    float n2 = SampleNoise(_waterNoiseB, columnB, rowB);

                    // Strictly periodic multi-directional water ripples
                    float wave1 = MathF.Sin(vBase1 + u * MathF.Tau + (n1 - 0.5f) * 2.2f);
                    float wave2 = MathF.Sin(vBase2 - u * 2f * MathF.Tau + (n2 - 0.5f) * 1.9f);
                    float wave3 = MathF.Sin((u * 3f + v * 2f) * MathF.Tau + phase3 + n1 * 1.6f);
                    float waveHeight = wave1 * 0.52f + wave2 * 0.31f + wave3 * 0.17f;

                    // Dual-layer refracted caustic interference web
                    float ridge1 = 1f - MathF.Abs(2f * n1 - 1f);
                    float ridge2 = 1f - MathF.Abs(2f * n2 - 1f);
                    float causticNet = ridge1 * ridge2;
                    causticNet = causticNet * causticNet * 1.35f;
                    float causticMask = Math.Clamp(causticNet, 0f, 1f);

                    // Base turquoise water body with basin depth shading
                    float depthBlend = SmoothStep(0.22f, 0.80f, n1 * 0.65f + n2 * 0.35f);
                    Vector3 color = Vector3.Lerp(colDeep, colMid, depthBlend);
                    // Crest and trough transfer curves have disjoint nonzero
                    // intervals. A flat texel needs neither remap, and the
                    // omitted zero-weight Lerp is exactly the input color. Use
                    // ordered exclusions so NaN retains the original fallback.
                    if (!(waveHeight >= -0.20f))
                    {
                        float troughMask = SmoothStep(0.20f, 0.92f, -waveHeight);
                        color = Vector3.Lerp(color, colDeep * 0.78f, troughMask * 0.45f);
                    }

                    // Bright cyan underwater caustics
                    color = Vector3.Lerp(color, colCaustic, causticMask * 0.64f);

                    // A flat or trough texel has no crest contribution. Its sparkle
                    // input is then at most ridge1 * .48 <= .48, below the .68
                    // threshold, so all three remaining mixes are exact identities.
                    if (!(waveHeight <= 0.28f))
                    {
                        float crestMask = SmoothStep(0.28f, 0.92f, waveHeight);
                        // Cyan-white foam/refraction rim on wave crests
                        color = Vector3.Lerp(color, colCaustic, crestMask * 0.32f);

                        // Warm twilight sunset sky glint along crests
                        float sunsetFactor = crestMask * (0.36f + 0.42f * SmoothStep(0.30f, 0.85f, n2));
                        color = Vector3.Lerp(color, colSunset, sunsetFactor * 0.62f);

                        // Crisp sunlit specular sparkle at peak wave-caustic intersections
                        float sparkle = SmoothStep(0.68f, 0.96f, crestMask * 0.62f + ridge1 * 0.48f);
                        color = Vector3.Lerp(color, colGlint, sparkle * 0.78f);
                    }

                    _refreshPixels[rowOffset + x] = ToOpaqueColor(color);
                }
            }
        }

        private void RenderWaterVector(float time, int startRow, int endRow)
        {
            Vector3 colDeep = new Vector3(0.075f, 0.310f, 0.380f);
            Vector3 colMid = new Vector3(0.145f, 0.560f, 0.610f);
            Vector3 colCaustic = new Vector3(0.575f, 0.960f, 0.945f);
            Vector3 colSunset = new Vector3(0.995f, 0.800f, 0.515f);
            Vector3 colGlint = new Vector3(1.000f, 0.965f, 0.840f);

            float driftA_U = time * 0.052f;
            float driftA_V = time * 0.031f;
            float driftB_U = -time * 0.041f;
            float driftB_V = time * 0.058f;
            float phase1 = time * 1.65f;
            float phase2 = -time * 2.15f;
            float phase3 = time * 1.15f;

            // The first caustic lookup's X address is constant down a column;
            // both lookups' Y addresses are constant across each row. Retain the
            // original wrapped coordinates and X-then-Y interpolation exactly.
            Span<(int A, int B, float T)> columns = stackalloc (int, int, float)[_size];
            for (int x = 0; x < _size; ++x)
                columns[x] = NoiseAxis(x * _invSize + driftA_U, 1);

            // The caustic lattice shifts by one row for each output row. A
            // row's upper horizontal interpolation is usually the preceding
            // row's lower one. Reuse that exact float, never reassociate X/Y.
            // Compare actual wrapped offsets: long-running clocks can repeat
            // or skip cells, and a slice may start anywhere after a rewind.
            int vectorSize = _size;
            Span<float> lastBottom = stackalloc float[vectorSize];
            Span<float> topRow = stackalloc float[vectorSize];
            Span<float> fractions = stackalloc float[vectorSize];
            bool consecutive = true;
            for (int x = 0; x < vectorSize; x++)
            {
                fractions[x] = columns[x].T;
                consecutive &= columns[x].A == ((columns[0].A + x) & _mask);
            }
            // Keep noise sampling and the three original sine phases scalar, but
            // shade a whole row of independent texels together. The authored
            // widths (128/256) divide the vector width on supported backends.
            Span<float> densityA = stackalloc float[_size];
            Span<float> densityB = stackalloc float[_size];
            Span<float> heights = stackalloc float[_size];
            // Split the water's warped second lookup into a regular row transform
            // and irregular scalar table loads. Integer offsets and lerp weights
            // are materialized per row, never retained across clocks or slices.
            Span<int> warpedCell = stackalloc int[_size];
            Span<float> warpedWeight = stackalloc float[_size];
            Span<float> driftU = stackalloc float[_size];
            for (int x = 0; x < driftU.Length; x++)
                driftU[x] = x * _invSize + driftB_U;
            int previousBottom = -1;
            for (int y = startRow; y < endRow; y++)
            {
                float v = y * _invSize;
                int rowOffset = y * _size;
                float vBase1 = v * 4f * MathF.Tau + phase1;
                float vBase2 = v * 7f * MathF.Tau + phase2;
                var rowA = NoiseAxis(v + driftA_V, _size);
                var rowB = NoiseAxis(v + driftB_V, _size);
                if (rowA.A == previousBottom)
                {
                    Span<float> temp = topRow;
                    topRow = lastBottom;
                    lastBottom = temp;
                }
                else
                    FillWaterHorizontal(rowA.A, columns, fractions, consecutive, topRow);
                FillWaterHorizontal(rowA.B, columns, fractions, consecutive, lastBottom);
                previousBottom = rowA.B;
                // Retain top + (bottom - top) * t (not an FMA) and
                // X-then-Y order. When wrap rounds to one exactly, cell
                // == size masks to zero and the interpolant is zero.
                for (int j = 0; j < _size; j += FloatLanes.Count)
                {
                    var top = new FloatLanes(topRow.Slice(j));
                    var n = top + (new FloatLanes(lastBottom.Slice(j)) - top) * rowA.T;
                    n.CopyTo(densityA.Slice(j));
                    var u0 = new FloatLanes(driftU.Slice(j)) + (n - new FloatLanes(.5f)) * .08f;
                    var g = (u0 - System.Numerics.Vector.Floor(u0)) * _size;
                    var cell = System.Numerics.Vector.ConvertToInt32(g);
                    (cell & new System.Numerics.Vector<int>(_mask)).CopyTo(warpedCell.Slice(j));
                    (g - System.Numerics.Vector.ConvertToSingle(cell)).CopyTo(warpedWeight.Slice(j));
                }
                if (FloatLanes.Count >= 8)
                    FillWaterWaves(rowB.A, rowB.B, rowB.T, densityA, warpedCell, warpedWeight,
                        densityB, heights, v, vBase1, vBase2, phase3);
                else for (int x = 0; x < _size; x++)
                {
                    float u = x * _invSize;

                    float n1 = densityA[x];
                    int j = warpedCell[x];
                    float n2 = SampleNoise(_waterNoiseB, (j, (j + 1) & _mask, warpedWeight[x]), rowB);

                    // Strictly periodic multi-directional water ripples
                    float wave1 = MathF.Sin(vBase1 + u * MathF.Tau + (n1 - 0.5f) * 2.2f);
                    float wave2 = MathF.Sin(vBase2 - u * 2f * MathF.Tau + (n2 - 0.5f) * 1.9f);
                    float wave3 = MathF.Sin((u * 3f + v * 2f) * MathF.Tau + phase3 + n1 * 1.6f);
                    float waveHeight = wave1 * 0.52f + wave2 * 0.31f + wave3 * 0.17f;

                    densityB[x] = n2;
                    heights[x] = waveHeight;
                }
                ShadeWaterRow(rowOffset, densityA, densityB, heights, colDeep, colMid, colCaustic, colSunset, colGlint);
            }
        }

        // Use the original scalar MathF.Sin for every ripple. Grouping its inputs
        // exposes the two bilinear lerps and independent phase terms to SIMD without
        // approximating the trig or changing the order of floating-point operations.
        private void FillWaterWaves(int top, int bottom, float ty, Span<float> noiseA, Span<int> cells,
            Span<float> weights, Span<float> noiseB, Span<float> heights, float v, float phase1,
            float phase2, float phase3)
        {
            int lanes = FloatLanes.Count;
            Span<float> lo = stackalloc float[lanes], hi = stackalloc float[lanes];
            Span<float> lo1 = stackalloc float[lanes], hi1 = stackalloc float[lanes];
            Span<float> p = stackalloc float[lanes], q = stackalloc float[lanes], r = stackalloc float[lanes];
            Span<float> coord = stackalloc float[lanes];
            for (int k = 0; k < lanes; k++) coord[k] = k;
            var indices = new FloatLanes(coord);
            for (int x = 0; x < _size; x += lanes)
            {
                for (int k = 0; k < lanes; ++k)
                {
                    int j = cells[x+k], j1 = (j + 1) & _mask;
                    lo[k] = _waterNoiseB[top + j]; lo1[k] = _waterNoiseB[top + j1];
                    hi[k] = _waterNoiseB[bottom + j]; hi1[k] = _waterNoiseB[bottom + j1];
                }
                var f = new FloatLanes(weights.Slice(x));
                var a = new FloatLanes(lo); a += (new FloatLanes(lo1) - a) * f;
                var b = new FloatLanes(hi); b += (new FloatLanes(hi1) - b) * f;
                var n2 = a + (b - a) * ty;
                var n1 = new FloatLanes(noiseA.Slice(x));
                n2.CopyTo(noiseB.Slice(x));
                var u = (new FloatLanes(x) + indices) * _invSize;
                (new FloatLanes(phase1) + u * MathF.Tau + (n1 - new FloatLanes(.5f)) * 2.2f).CopyTo(p);
                (new FloatLanes(phase2) - u * 2f * MathF.Tau + (n2 - new FloatLanes(.5f)) * 1.9f).CopyTo(q);
                ((u * 3f + new FloatLanes(v * 2f)) * MathF.Tau + new FloatLanes(phase3) + n1 * 1.6f).CopyTo(r);
                for (int k = 0; k < lanes; k++)
                    heights[x + k] = MathF.Sin(p[k]) * .52f + MathF.Sin(q[k]) * .31f + MathF.Sin(r[k]) * .17f;
            }
        }

        // All mask weights are finite in the bounded procedural fields. A zero
        // weight is an exact identity, including where scalar shading skips a mix.
        // Keep the original multiply/add and division order before byte rounding.
        private void ShadeWaterRow(int offset, Span<float> densityA, Span<float> densityB, Span<float> heights,
            Vector3 deep, Vector3 mid, Vector3 cyan, Vector3 sun, Vector3 glint)
        {
            var dst = System.Runtime.InteropServices.MemoryMarshal.Cast<Color, int>(
                _refreshPixels.AsSpan(offset, _size));
            for (int i = 0; i < _size; i += FloatLanes.Count)
            {
                var a = new FloatLanes(densityA.Slice(i));
                var b = new FloatLanes(densityB.Slice(i));
                var h = new FloatLanes(heights.Slice(i));
                var ridge = FloatLanes.One - System.Numerics.Vector.Abs(a * 2f - FloatLanes.One);
                var net = ridge * (FloatLanes.One - System.Numerics.Vector.Abs(b * 2f - FloatLanes.One));
                var caustic = System.Numerics.Vector.Min(FloatLanes.One, net * net * 1.35f) * .64f;
                var depth = WaterMask(a * .65f + b * .35f, .22f, .80f);
                var trough = WaterMask(-h, .20f, .92f) * .45f;
                // A flat/trough-only SIMD group never contributes a crest or glint:
                // sparkle is then at most .48, below .68. Keep exactly the same
                // depth, trough, and caustic operations as the mixed-group path.
                if (System.Numerics.Vector.LessThanOrEqualAll(h, new FloatLanes(.28f)))
                {
                    var r = FlatWaterChannel(deep.X, mid.X, cyan.X, depth, trough, caustic);
                    var g = FlatWaterChannel(deep.Y, mid.Y, cyan.Y, depth, trough, caustic);
                    var b0 = FlatWaterChannel(deep.Z, mid.Z, cyan.Z, depth, trough, caustic);
                    (r | (g << 8) | (b0 << 16) | new System.Numerics.Vector<int>(unchecked((int)0xff000000))).CopyTo(dst.Slice(i));
                    continue;
                }
                var crest = WaterMask(h, .28f, .92f);
                var rim = crest * .32f;
                var sunset = (crest * (new FloatLanes(.36f) + WaterMask(b, .30f, .85f) * .42f)) * .62f;
                var sparkle = WaterMask(crest * .62f + ridge * .48f, .68f, .96f) * .78f;
                var red = WaterChannel(deep.X, mid.X, cyan.X, sun.X, glint.X, depth,trough,caustic,rim,sunset,sparkle);
                var green = WaterChannel(deep.Y, mid.Y, cyan.Y, sun.Y, glint.Y, depth,trough,caustic,rim,sunset,sparkle);
                var blue = WaterChannel(deep.Z, mid.Z, cyan.Z, sun.Z, glint.Z, depth,trough,caustic,rim,sunset,sparkle);
                // FNA Color has the numeric PackedValue layout AABBGGRR.
                var rgba = red | (green << 8) | (blue << 16) | new System.Numerics.Vector<int>(unchecked((int)0xff000000));
                rgba.CopyTo(dst.Slice(i));
            }
        }

        private static FloatLanes WaterMask(FloatLanes value, float lo, float hi)
        {
            var t = System.Numerics.Vector.Min(FloatLanes.One, System.Numerics.Vector.Max(
                FloatLanes.Zero, (value - new FloatLanes(lo)) / (hi - lo)));
            return t * t * (new FloatLanes(3f) - t * 2f);
        }

        private static System.Numerics.Vector<int> FlatWaterChannel(float deep, float mid, float cyan,
            FloatLanes depth, FloatLanes trough, FloatLanes caustic)
        {
            var c = new FloatLanes(deep) + new FloatLanes(mid - deep) * depth;
            c += (new FloatLanes(deep * .78f) - c) * trough;
            c += (new FloatLanes(cyan) - c) * caustic;
            return System.Numerics.Vector.ConvertToInt32(c * 255f + new FloatLanes(.5f));
        }

        private static System.Numerics.Vector<int> WaterChannel(float deep, float mid, float cyan, float sun, float glint,
            FloatLanes depth, FloatLanes trough, FloatLanes caustic, FloatLanes rim, FloatLanes sunset, FloatLanes sparkle)
        {
            var c = new FloatLanes(deep) + new FloatLanes(mid - deep) * depth;
            c += (new FloatLanes(deep * .78f) - c) * trough;
            c += (new FloatLanes(cyan) - c) * caustic;
            c += (new FloatLanes(cyan) - c) * rim;
            c += (new FloatLanes(sun) - c) * sunset;
            c += (new FloatLanes(glint) - c) * sparkle;
            return System.Numerics.Vector.ConvertToInt32(c * 255f + new FloatLanes(.5f));
        }

        private void FillWaterHorizontal(int row, Span<(int A, int B, float T)> columns,
            Span<float> fractions, bool consecutive, Span<float> result)
        {
            for (int x = 0; x < _size;)
            {
                int a = columns[x].A;
                // Never read across either the X wrap or the last SIMD group.
                if (consecutive && x <= _size - FloatLanes.Count && a < _size - FloatLanes.Count)
                {
                    var left = new FloatLanes(_waterNoiseA, row + a);
                    var right = new FloatLanes(_waterNoiseA, row + a + 1);
                    (left + (right - left) * new FloatLanes(fractions.Slice(x))).CopyTo(result.Slice(x));
                    x += FloatLanes.Count;
                }
                else
                {
                    float left = _waterNoiseA[row + a];
                    result[x] = left + (_waterNoiseA[row + columns[x].B] - left) * columns[x].T;
                    ++x;
                }
            }
        }

        private void RenderCloud(float time, int startRow, int endRow)
        {
            // Twilight canyon cloud palette: dusky violet crown -> rose mid -> sunset amber -> golden rim
            Vector3 colShadowTop = new Vector3(0.295f, 0.230f, 0.405f);
            Vector3 colMidRose = new Vector3(0.640f, 0.355f, 0.425f);
            Vector3 colWarmOrange = new Vector3(0.925f, 0.555f, 0.345f);
            Vector3 colGoldBelly = new Vector3(1.000f, 0.885f, 0.645f);

            float driftBaseU = time * 0.016f;
            float driftBaseV = time * 0.005f;
            float driftDetailU = time * 0.029f;
            float driftDetailV = -time * 0.008f;
            float morphPhase = time * 0.22f;

            // Base density and the two fixed sunset-light taps are separable.
            // Cache their original wrapped X and Y addresses; the detail warp
            // varies per pixel and must still use both original coordinates.
            Span<(int A, int B, float T)> baseX = stackalloc (int, int, float)[_size];
            Span<(int A, int B, float T)> belowX = stackalloc (int, int, float)[_size];
            Span<(int A, int B, float T)> aboveX = stackalloc (int, int, float)[_size];
            for (int x = 0; x < _size; x++)
            {
                float sampleU = x * _invSize + driftBaseU;
                baseX[x] = NoiseAxis(sampleU, 1);
                belowX[x] = NoiseAxis(sampleU - 0.018f, 1);
                aboveX[x] = NoiseAxis(sampleU + 0.015f, 1);
            }

            // The detail sine uses MathF at every width. Keep the scalar renderer
            // on platforms without hardware vectors and for nonfinite phases.
            bool vectorShade = System.Numerics.Vector.IsHardwareAccelerated
                && _size % FloatLanes.Count == 0 && float.IsFinite(morphPhase);
            int rowSize = vectorShade ? _size : 0;
            Span<float> bases = stackalloc float[rowSize], densities = stackalloc float[rowSize];
            Span<float> below = stackalloc float[rowSize], above = stackalloc float[rowSize];
            // These three taps traverse the same noise field in parallel rows. Resolve
            // the exact wrapped X addresses once, then interpolate contiguous runs
            // in lanes. Large clock values may repeat cells: keep the scalar sampler
            // whenever a run is not the expected period.
            Span<float> xWeights = stackalloc float[rowSize * 3];
            bool regularBase = vectorShade && CloudAxisWeights(baseX, xWeights.Slice(0, rowSize));
            bool regularBelow = vectorShade && CloudAxisWeights(belowX, xWeights.Slice(rowSize, rowSize));
            bool regularAbove = vectorShade && CloudAxisWeights(aboveX, xWeights.Slice(rowSize * 2));
            bool batchBase = regularBase && regularBelow && regularAbove;
            // Consecutive Y samples usually share a lattice row. Keep that row's
            // exact horizontal interpolation for each independently wrapped X tap.
            // The cache lasts only this slice; compare actual source addresses,
            // not elapsed time, so rewinds and coarse long-running clocks are safe.
            Span<float> lastRows = stackalloc float[batchBase ? 3 * rowSize : 0];
            // Batching the doubly warped addresses pays off on wide vectors.
            // Four-lane platforms retain the original sampling loop.
            bool batchDetail = batchBase && FloatLanes.Count >= 8;
            Span<float> detailU = stackalloc float[batchDetail ? rowSize : 0];
            for (int x = 0; x < detailU.Length; ++x)
                detailU[x] = x * _invSize + driftDetailU;
            int lastBase = -1, lastBelow = -1, lastAbove = -1;
            for (int y = startRow; y < endRow; y++)
            {
                float v = y * _invSize;
                int rowOffset = y * _size;

                float sampleV = v + driftBaseV;
                var baseY = NoiseAxis(sampleV, _size);
                var belowY = NoiseAxis(sampleV + 0.052f, _size);
                var aboveY = NoiseAxis(sampleV - 0.048f, _size);
                if (batchBase)
                {
                    FillCloudTap(baseX[0].A, xWeights.Slice(0, rowSize), baseY, bases, lastRows.Slice(0, rowSize), lastBase == baseY.A);
                    FillCloudTap(belowX[0].A, xWeights.Slice(rowSize, rowSize), belowY, below, lastRows.Slice(rowSize, rowSize), lastBelow == belowY.A);
                    FillCloudTap(aboveX[0].A, xWeights.Slice(rowSize * 2), aboveY, above, lastRows.Slice(rowSize * 2), lastAbove == aboveY.A);
                    lastBase = baseY.B; lastBelow = belowY.B; lastAbove = aboveY.B;
                    if (batchDetail)
                    {
                        FillWarpedCloudDensity(detailU, v + driftDetailV, morphPhase, bases, densities);
                        ShadeCloudRow(rowOffset, bases, densities, below, above, colShadowTop, colMidRose, colWarmOrange, colGoldBelly);
                        continue;
                    }
                }

                for (int x = 0; x < _size; x++)
                {
                    float u = x * _invSize;

                    float baseN = batchBase ? bases[x] : SampleNoise(_cloudNoiseBase, baseX[x], baseY);
                    float warpU = (baseN - 0.5f) * 0.14f;
                    float warpV = (MathF.Sin(baseN * MathF.Tau + morphPhase) * 0.5f) * 0.06f;

                    float detailN = SampleTileableBilinear(_cloudNoiseDetail, u + driftDetailU + warpU, v + driftDetailV + warpV);
                    float density = baseN * 0.67f + detailN * 0.33f;

                    if (vectorShade)
                    {
                        densities[x] = density;
                        if (!batchBase)
                        {
                            bases[x] = baseN;
                            below[x] = SampleNoise(_cloudNoiseBase, belowX[x], belowY);
                            above[x] = SampleNoise(_cloudNoiseBase, aboveX[x], aboveY);
                        }
                        continue;
                    }

                    // Smooth wispy alpha curve without abrupt cutout steps
                    float rawAlpha = SmoothStep(0.38f, 0.78f, density);
                    float alpha = rawAlpha * rawAlpha * (1.55f - 0.55f * rawAlpha);
                    alpha = Math.Clamp(alpha * 0.94f, 0f, 0.94f);

                    if (alpha < 0.004f)
                    {
                        _refreshPixels[rowOffset + x] = Color.Transparent;
                        continue;
                    }

                    // Directional sunset under-lighting (low sun below horizon illuminates lower cloud bellies)
                    float densityBelow = SampleNoise(_cloudNoiseBase, belowX[x], belowY);
                    float densityAbove = SampleNoise(_cloudNoiseBase, aboveX[x], aboveY);

                    float underlit = Math.Clamp((baseN - densityBelow) * 3.1f + (1f - alpha) * 0.48f, 0f, 1f);
                    float topShade = Math.Clamp((densityAbove - baseN) * 2.4f + SmoothStep(0.42f, 0.86f, density) * 0.62f, 0f, 1f);

                    Vector3 rgb = Vector3.Lerp(colMidRose, colShadowTop, topShade * (1f - underlit * 0.60f));
                    // Both remaps have exact zero intervals. A shadowed texel
                    // below .20 needs neither warm mix; the gold rim cannot
                    // contribute until .54. Keep all active operations in order.
                    if (underlit > 0.20f)
                    {
                        rgb = Vector3.Lerp(rgb, colWarmOrange, SmoothStep(0.20f, 0.78f, underlit) * 0.78f);
                        if (underlit > 0.54f)
                        {
                            float rimGlow = SmoothStep(0.54f, 0.96f, underlit) * (0.42f + 0.50f * SmoothStep(0.08f, 0.58f, alpha));
                            rgb = Vector3.Lerp(rgb, colGoldBelly, rimGlow * 0.85f);
                        }
                    }

                    // Premultiply RGB by alpha for clean XNA/FNA AlphaBlend without bright edge flashing
                    _refreshPixels[rowOffset + x] = ToPremultipliedColor(rgb, alpha);
                }
                if (vectorShade)
                    ShadeCloudRow(rowOffset, bases, densities, below, above, colShadowTop, colMidRose, colWarmOrange, colGoldBelly);
            }
        }

        private void FillWarpedCloudDensity(Span<float> driftU, float driftV, float phase,
            Span<float> bases, Span<float> densities)
        {
            // Bounded spans fit one SIMD group. Address wrapping and the original X-then-Y interpolation
            // order stay identical, including when a wrapped axis rounds to one.
            int lanes = FloatLanes.Count;
            Span<float> sine = stackalloc float[lanes];
            Span<float> a = stackalloc float[lanes], b = stackalloc float[lanes],
                c = stackalloc float[lanes], d = stackalloc float[lanes];
            var mask = new System.Numerics.Vector<int>(_mask);
            for (int x = 0; x < _size; x += lanes)
            {
                var n = new FloatLanes(bases.Slice(x));
                (n * MathF.Tau + new FloatLanes(phase)).CopyTo(sine);
                for (int j = 0; j < lanes; ++j)
                    sine[j] = MathF.Sin(sine[j]);
                var u = new FloatLanes(driftU.Slice(x)) + (n - new FloatLanes(.5f)) * .14f;
                var v = new FloatLanes(driftV) + (new FloatLanes(sine) * .5f) * .06f;
                var gx = (u - System.Numerics.Vector.Floor(u)) * _size;
                var gy = (v - System.Numerics.Vector.Floor(v)) * _size;
                var ix = System.Numerics.Vector.ConvertToInt32(gx);
                var iy = System.Numerics.Vector.ConvertToInt32(gy);
                var fx = gx - System.Numerics.Vector.ConvertToSingle(ix);
                var fy = gy - System.Numerics.Vector.ConvertToSingle(iy);
                var x0 = ix & mask;
                var x1 = (ix + System.Numerics.Vector<int>.One) & mask;
                var r0 = (iy & mask) * _size;
                var r1 = ((iy + System.Numerics.Vector<int>.One) & mask) * _size;
                for (int j = 0; j < lanes; ++j)
                {
                    a[j] = _cloudNoiseDetail[r0[j] + x0[j]]; b[j] = _cloudNoiseDetail[r0[j] + x1[j]];
                    c[j] = _cloudNoiseDetail[r1[j] + x0[j]]; d[j] = _cloudNoiseDetail[r1[j] + x1[j]];
                }
                var top = new FloatLanes(a) + (new FloatLanes(b) - new FloatLanes(a)) * fx;
                var bot = new FloatLanes(c) + (new FloatLanes(d) - new FloatLanes(c)) * fx;
                (n * .67f + (top + (bot - top) * fy) * .33f).CopyTo(densities.Slice(x));
            }
        }

        private bool CloudAxisWeights(Span<(int A, int B, float T)> columns, Span<float> weights)
        {
            int start = columns[0].A;
            for (int x = 0; x < weights.Length; x++)
            {
                if (columns[x].A != ((start + x) & _mask))
                    return false;
                weights[x] = columns[x].T;
            }
            return true;
        }

        private void FillCloudTap(int start, Span<float> weights, (int A, int B, float T) row, Span<float> dest, Span<float> last, bool reuse)
        {
            var table = _cloudNoiseBase;
            if (reuse)
            {
                // Two contiguous runs and exactly one toroidal seam. Validate the
                // spans up front; the inner vector loop has no address masking.
                var lower = table.AsSpan(row.B, _size);
                int seam = _size - 1 - start;
                CachedCloudRun(lower.Slice(start), weights.Slice(0, seam),
                    dest.Slice(0, seam), last.Slice(0, seam), row.T);
                float prev = last[seam];
                float next = lower[_size - 1] + (lower[0] - lower[_size - 1]) * weights[seam];
                last[seam] = next;
                dest[seam] = prev + (next - prev) * row.T;
                CachedCloudRun(lower, weights.Slice(seam + 1), dest.Slice(seam + 1),
                    last.Slice(seam + 1), row.T);
                return;
            }
            var t = new FloatLanes(row.T);
            for (int x = 0; x < _size;)
            {
                int a = (start + x) & _mask;
                if (a < _size - FloatLanes.Count && x <= _size - FloatLanes.Count)
                {
                    var f = new FloatLanes(weights.Slice(x));
                    var u = new FloatLanes(table, row.A + a);
                    u += (new FloatLanes(table, row.A + a + 1) - u) * f;
                    var v = new FloatLanes(table, row.B + a);
                    v += (new FloatLanes(table, row.B + a + 1) - v) * f;
                    v.CopyTo(last.Slice(x));
                    (u + (v - u) * t).CopyTo(dest.Slice(x));
                    x += FloatLanes.Count;
                }
                else
                {
                    int b = (a + 1) & _mask;
                    float f = weights[x], u = table[row.A + a];
                    u += (table[row.A + b] - u) * f;
                    float v = table[row.B + a];
                    v += (table[row.B + b] - v) * f;
                    last[x] = v;
                    dest[x] = u + (v - u) * row.T;
                    ++x;
                }
            }
        }

        private static void CachedCloudRun(Span<float> source, Span<float> weights, Span<float> dest, Span<float> last, float t)
        {
            int n = weights.Length;
            var left = System.Runtime.InteropServices.MemoryMarshal.Cast<float, FloatLanes>(source.Slice(0, n));
            var right = System.Runtime.InteropServices.MemoryMarshal.Cast<float, FloatLanes>(source.Slice(1, n));
            var frac = System.Runtime.InteropServices.MemoryMarshal.Cast<float, FloatLanes>(weights);
            var cache = System.Runtime.InteropServices.MemoryMarshal.Cast<float, FloatLanes>(last);
            var output = System.Runtime.InteropServices.MemoryMarshal.Cast<float, FloatLanes>(dest);
            var ty = new FloatLanes(t);
            for (int i = 0; i < frac.Length; i++)
            {
                var prev = cache[i];
                var next = left[i] + (right[i] - left[i]) * frac[i];
                cache[i] = next;
                output[i] = prev + (next - prev) * ty;
            }
            for (int i = frac.Length * FloatLanes.Count; i < n; i++)
            {
                float prev = last[i], next = source[i] + (source[i + 1] - source[i]) * weights[i];
                last[i] = next;
                dest[i] = prev + (next - prev) * t;
            }
        }

        private void ShadeCloudRow(int offset, Span<float> bases, Span<float> densities, Span<float> below,
            Span<float> above, Vector3 shadow, Vector3 rose, Vector3 orange, Vector3 gold)
        {
            var dst = System.Runtime.InteropServices.MemoryMarshal.Cast<Color, int>(_refreshPixels.AsSpan(offset, _size));
            for (int x = 0; x < _size; x += FloatLanes.Count)
            {
                var n = new FloatLanes(bases.Slice(x));
                var density = new FloatLanes(densities.Slice(x));
                var raw = WaterMask(density, .38f, .78f);
                var alpha = raw * raw * (new FloatLanes(1.55f) - raw * .55f) * .94f;
                alpha = System.Numerics.Vector.Min(new FloatLanes(.94f), alpha);
                // All channels are masked to transparent below the authored alpha
                // cutoff. A wholly invisible lane group needs no sun taps or palette
                // work; mixed groups still follow the original per-texel mask.
                if (System.Numerics.Vector.LessThanAll(alpha, new FloatLanes(.004f)))
                {
                    System.Numerics.Vector<int>.Zero.CopyTo(dst.Slice(x));
                    continue;
                }
                var under = System.Numerics.Vector.Min(FloatLanes.One, System.Numerics.Vector.Max(FloatLanes.Zero,
                    (n - new FloatLanes(below.Slice(x))) * 3.1f + (FloatLanes.One - alpha) * .48f));
                var shade = System.Numerics.Vector.Min(FloatLanes.One, System.Numerics.Vector.Max(FloatLanes.Zero,
                    (new FloatLanes(above.Slice(x)) - n) * 2.4f + WaterMask(density, .42f, .86f) * .62f));
                shade *= FloatLanes.One - under * .60f;
                var warm = WaterMask(under, .20f, .78f) * .78f;
                // A whole SIMD group on the unlit side has exactly zero gold-rim
                // weight. Keep both earlier palette mixes and the original byte rounding.
                if (System.Numerics.Vector.LessThanOrEqualAll(under, new FloatLanes(.54f)))
                {
                    var rb = CloudBodyChannel(rose.X, shadow.X, orange.X, shade, warm, alpha);
                    var gb = CloudBodyChannel(rose.Y, shadow.Y, orange.Y, shade, warm, alpha);
                    var bb = CloudBodyChannel(rose.Z, shadow.Z, orange.Z, shade, warm, alpha);
                    var abody = System.Numerics.Vector.ConvertToInt32(alpha * 255f + new FloatLanes(.5f));
                    var mask = System.Numerics.Vector.GreaterThanOrEqual(alpha, new FloatLanes(.004f));
                    ((rb | (gb << 8) | (bb << 16) | (abody << 24)) & mask).CopyTo(dst.Slice(x));
                    continue;
                }
                var rim = WaterMask(under, .54f, .96f) * (new FloatLanes(.42f) + WaterMask(alpha, .08f, .58f) * .50f) * .85f;
                var r = CloudChannel(rose.X, shadow.X, orange.X, gold.X, shade, warm, rim, alpha);
                var g = CloudChannel(rose.Y, shadow.Y, orange.Y, gold.Y, shade, warm, rim, alpha);
                var b = CloudChannel(rose.Z, shadow.Z, orange.Z, gold.Z, shade, warm, rim, alpha);
                var ab = System.Numerics.Vector.ConvertToInt32(alpha * 255f + new FloatLanes(.5f));
                var visible = System.Numerics.Vector.GreaterThanOrEqual(alpha, new FloatLanes(.004f));
                ((r | (g << 8) | (b << 16) | (ab << 24)) & visible).CopyTo(dst.Slice(x));
            }
        }

        private static System.Numerics.Vector<int> CloudBodyChannel(float rose, float shadow, float orange,
            FloatLanes shade, FloatLanes warm, FloatLanes alpha)
        {
            var c = new FloatLanes(rose) + new FloatLanes(shadow - rose) * shade;
            c += (new FloatLanes(orange) - c) * warm;
            return System.Numerics.Vector.ConvertToInt32(c * alpha * 255f + new FloatLanes(.5f));
        }

        private static System.Numerics.Vector<int> CloudChannel(float rose, float shadow, float orange, float gold,
            FloatLanes shade, FloatLanes warm, FloatLanes rim, FloatLanes alpha)
        {
            var c = new FloatLanes(rose) + new FloatLanes(shadow - rose) * shade;
            c += (new FloatLanes(orange) - c) * warm;
            c += (new FloatLanes(gold) - c) * rim;
            return System.Numerics.Vector.ConvertToInt32(c * alpha * 255f + new FloatLanes(.5f));
        }

        private (int A, int B, float T) NoiseAxis(float coord, int stride)
        {
            float g = Wrap01(coord) * _size;
            int cell = (int)g;
            int a = cell & _mask;
            return (a * stride, ((a + 1) & _mask) * stride, g - cell);
        }

        private static float SampleNoise(float[] table, (int A, int B, float T) x, (int A, int B, float T) y)
        {
            float n00 = table[y.A + x.A], n10 = table[y.A + x.B];
            float n01 = table[y.B + x.A], n11 = table[y.B + x.B];
            float nx0 = n00 + (n10 - n00) * x.T;
            float nx1 = n01 + (n11 - n01) * x.T;
            return nx0 + (nx1 - nx0) * y.T;
        }

        private float SampleTileableBilinear(float[] table, float u, float v)
        {
            // Coalesce Wrap01's rounded-to-one case with the periodic index:
            // when u - floor(u) rounds to 1, gx == size, its masked index
            // is zero and its fractional weight is exactly zero. No clamps
            // or extra branch per axis are needed; lerp order is unchanged.
            float gx = (u - MathF.Floor(u)) * _size;
            float gy = (v - MathF.Floor(v)) * _size;
            int ix = (int)gx, iy = (int)gy;
            int x0 = ix & _mask, x1 = (ix + 1) & _mask;
            int row0 = (iy & _mask) * _size, row1 = ((iy + 1) & _mask) * _size;
            float fx = gx - ix, fy = gy - iy;
            float n00 = table[row0 + x0], n10 = table[row0 + x1];
            float n01 = table[row1 + x0], n11 = table[row1 + x1];

            float nx0 = n00 + (n10 - n00) * fx;
            float nx1 = n01 + (n11 - n01) * fx;
            return nx0 + (nx1 - nx0) * fy;
        }

        private static float[] BuildTileableFbmTable(int size, int basePeriodX, int basePeriodY, int octaves, int seed)
        {
            // The authored 128²/256² fields have 2–4 octaves. Bound fused
            // scratch (lattice rows and X weights) at 16 KiB and retain the general, low-stack scalar fallback.
            if (System.Numerics.Vector.IsHardwareAccelerated && size <= 256 && octaves >= 2 && octaves <= 4)
                return BuildFusedFbmTable(size, basePeriodX, basePeriodY, octaves, seed);

            var table = new float[size * size];
            float inv = 1f / size;

            // A lattice row only changes when an octave crosses its next cell in Y.
            // Reuse its horizontal interpolation, preserving the original X-then-Y
            // order and per-texel octave accumulation. No extra texture or GPU state.
            Span<float> top = size <= 256 ? stackalloc float[size] : new float[size];
            Span<float> bottom = size <= 256 ? stackalloc float[size] : new float[size];
            float amp = 0.5f, norm = 0f;
            int px = basePeriodX, py = basePeriodY;
            for (int i = 0; i < octaves; i++, px <<= 1, py <<= 1)
            {
                int octaveSeed = unchecked(seed + i * 1013);
                int current = -1;
                for (int y = 0; y < size; y++)
                {
                    float gy = (y * inv) * py;
                    int iy = (int)gy;
                    if (iy != current)
                    {
                        if (current >= 0 && iy == current + 1)
                        {
                            Span<float> swap = top;
                            top = bottom;
                            bottom = swap;
                        }
                        else
                            FillNoiseRow(top, inv, px, iy % py, octaveSeed);
                        FillNoiseRow(bottom, inv, px, (iy + 1) % py, octaveSeed);
                        current = iy;
                    }
                    float sy = Fade(gy - iy);
                    int offset = y * size;
                    int x = 0;
                    // Independent texels; retain the scalar subtraction, multiply,
                    // add, multiply, add order in each hardware lane (no fused op).
                    if (System.Numerics.Vector.IsHardwareAccelerated)
                    {
                        var syLanes = new FloatLanes(sy);
                        var ampLanes = new FloatLanes(amp);
                        for (; x <= size - FloatLanes.Count; x += FloatLanes.Count)
                        {
                            var a = new FloatLanes(top.Slice(x));
                            var b = new FloatLanes(bottom.Slice(x));
                            var previous = new FloatLanes(table, offset + x);
                            (previous + (a + (b - a) * syLanes) * ampLanes).CopyTo(table, offset + x);
                        }
                    }
                    for (; x < size; x++)
                        table[offset + x] += (top[x] + (bottom[x] - top[x]) * sy) * amp;
                }
                norm += amp;
                amp *= 0.5f;
            }
            if (norm > 0f)
            {
                // Normalize independent FBM texels in full SIMD groups. Use real
                // division (not a reciprocal multiply) to preserve the scalar bits.
                int j = 0;
                if (System.Numerics.Vector.IsHardwareAccelerated)
                {
                    var divisor = new FloatLanes(norm);
                    for (; j <= table.Length - FloatLanes.Count; j += FloatLanes.Count)
                        (new FloatLanes(table, j) / divisor).CopyTo(table, j);
                }
                for (; j < table.Length; j++)
                    table[j] /= norm;
            }
            return table;
        }

        private static float[] BuildFusedFbmTable(int size, int basePeriodX, int basePeriodY, int octaves, int seed)
        {
            var table = new float[size * size];
            float inv = 1f / size;

            // All four authored fields use two to four octaves. Keep just the two
            // lattice rows of each octave on the stack and stream the output once,
            // rather than revisiting the whole table once per octave and again to
            // normalize it. A row's horizontal differences are constant until its
            // cell changes. Do not reassociate interpolation or normalize by a
            // reciprocal: both would change a few generated float bits.
            Span<float> rows = stackalloc float[size * octaves * 3];
            // Reuse typed spans over each contiguous row. These views do not
            // allocate or change alignment; an incomplete vector is handled by
            // the scalar tail. Keeping them outside the Y loop avoids constructing
            // two sliced spans for every octave of every vector of texels.
            var a0 = VectorRow(rows, 0, size); var d0 = VectorRow(rows, 2, size);
            var a1 = VectorRow(rows, 3, size); var d1 = VectorRow(rows, 5, size);
            var a2 = octaves >= 3 ? VectorRow(rows, 6, size) : default;
            var d2 = octaves >= 3 ? VectorRow(rows, 8, size) : default;
            var a3 = octaves == 4 ? VectorRow(rows, 9, size) : default;
            var d3 = octaves == 4 ? VectorRow(rows, 11, size) : default;
            // For the two authored texture dimensions lattice X and its quintic
            // fade repeat on every Y row. Build one exact horizontal basis per
            // octave, then interpolate each contiguous lattice cell in lanes.
            bool useCells = (size == LowQualitySize || size == HighQualitySize)
                && basePeriodX >= 1 && basePeriodX <= (size >> (octaves - 1));
            Span<float> cellFades = stackalloc float[useCells ? size * octaves : 0];
            if (useCells)
                for (int o = 0; o < octaves; o++)
                {
                    int period = basePeriodX << o;
                    for (int x = 0; x < size; x++)
                    {
                        float gx = (x * inv) * period;
                        cellFades[o * size + x] = Fade(gx - (int)gx);
                    }
                }
            Span<int> last = stackalloc int[octaves];
            Span<float> fades = stackalloc float[octaves];
            last.Fill(-1);
            float amp = .5f, norm = 0f;
            for (int o = 0; o < octaves; o++) { norm += amp; amp *= .5f; }
            for (int y = 0; y < size; y++)
            {
                for (int o = 0; o < octaves; o++)
                {
                    int px = basePeriodX << o, py = basePeriodY << o;
                    float gy = (y * inv) * py;
                    int iy = (int)gy;
                    int j = 3 * size * o;
                    Span<float> top = rows.Slice(j, size), bottom = rows.Slice(j + size, size);
                    Span<float> delta = rows.Slice(j + 2 * size, size);
                    if (iy != last[o])
                    {
                        int octaveSeed = unchecked(seed + o * 1013);
                        // Fold the binary octave gain into the lattice knots. Scaling
                        // commutes exactly with the rounded interpolation operations:
                        // all values are bounded normalized floats or zero here.
                        float octaveGain = 1f / (2 << o);
                        if (useCells)
                        {
                            var weights = cellFades.Slice(o * size, size);
                            if (last[o] >= 0 && iy == last[o] + 1)
                                bottom.CopyTo(top);
                            else
                                FillCellNoiseRow(top, weights, px, iy % py, octaveSeed, octaveGain);
                            FillCellNoiseRow(bottom, weights, px, (iy + 1) % py, octaveSeed, octaveGain);
                        }
                        else
                        {
                            if (last[o] >= 0 && iy == last[o] + 1)
                                bottom.CopyTo(top);
                            else
                                FillNoiseRow(top, inv, px, iy % py, octaveSeed, octaveGain);
                            FillNoiseRow(bottom, inv, px, (iy + 1) % py, octaveSeed, octaveGain);
                        }
                        int q = 0;
                        for (; q <= size - FloatLanes.Count; q += FloatLanes.Count)
                            (new FloatLanes(bottom.Slice(q)) - new FloatLanes(top.Slice(q))).CopyTo(delta.Slice(q));
                        for (; q < size; q++) delta[q] = bottom[q] - top[q];
                        last[o] = iy;
                    }
                    fades[o] = Fade(gy - iy);
                }

                int offset = y * size;
                var output = MemoryMarshal.Cast<float, FloatLanes>(table.AsSpan(offset, size));
                var v0 = new FloatLanes(fades[0]); var v1 = new FloatLanes(fades[1]);
                var v2 = octaves >= 3 ? new FloatLanes(fades[2]) : default;
                var v3 = octaves == 4 ? new FloatLanes(fades[3]) : default;
                var divisor = new FloatLanes(norm);
                if (octaves == 2)
                {
                    for (int n = 0; n < output.Length; n++)
                        output[n] = ((a0[n] + d0[n] * v0) + (a1[n] + d1[n] * v1)) / divisor;
                }
                else
                {
                    if (octaves == 3)
                    {
                        for (int n = 0; n < output.Length; n++)
                            output[n] = ((a0[n] + d0[n] * v0) + (a1[n] + d1[n] * v1)
                                + (a2[n] + d2[n] * v2)) / divisor;
                    }
                    else
                    {
                        for (int n = 0; n < output.Length; n++)
                            output[n] = ((a0[n] + d0[n] * v0) + (a1[n] + d1[n] * v1)
                                + (a2[n] + d2[n] * v2) + (a3[n] + d3[n] * v3)) / divisor;
                    }
                }
                int k = output.Length * FloatLanes.Count;
                for (; k < size; k++)
                {
                    float value = 0f;
                    for (int o = 0; o < octaves; o++)
                    {
                        int j = o * 3 * size + k;
                        value += (rows[j] + rows[j + 2 * size] * fades[o]);
                    }
                    table[offset + k] = value / norm;
                }
            }
            return table;
        }

        private static Span<FloatLanes> VectorRow(Span<float> rows, int row, int size) =>
            MemoryMarshal.Cast<float, FloatLanes>(rows.Slice(row * size, size));

        private static void FillNoiseRow(Span<float> row, float invSize, int period, int latticeY, int seed, float gain = 1f)
        {
            int current = -1;
            float left = 0f, right = 0f;
            for (int x = 0; x < row.Length; x++)
            {
                float gx = (x * invSize) * period;
                int ix = (int)gx;
                if (ix != current)
                {
                    left = current >= 0 && ix == current + 1 ? right : Hash01(ix % period, latticeY, seed) * gain;
                    right = Hash01((ix + 1) % period, latticeY, seed) * gain;
                    current = ix;
                }
                row[x] = left + (right - left) * Fade(gx - ix);
            }
        }

        private static void FillCellNoiseRow(Span<float> row, ReadOnlySpan<float> weights,
            int period, int latticeY, int seed, float gain)
        {
            // With size 128/256 and period <= size the original (x/size)*period
            // is an exact binary fraction. The next lattice cell begins at
            // ceil((cell + 1)*size/period); shares its left knot with this cell.
            int x = 0;
            float first = Hash01(0, latticeY, seed) * gain, left = first;
            for (int cell = 0; cell < period; cell++)
            {
                float right = cell + 1 == period ? first : Hash01(cell + 1, latticeY, seed) * gain;
                int end = ((cell + 1) * row.Length + period - 1) / period;
                float delta = right - left;
                var a = new FloatLanes(left); var d = new FloatLanes(delta);
                for (; x <= end - FloatLanes.Count; x += FloatLanes.Count)
                    (a + d * new FloatLanes(weights.Slice(x))).CopyTo(row.Slice(x));
                for (; x < end; x++) row[x] = left + delta * weights[x];
                left = right;
            }
        }

        private static float Fade(float t)
        {
            return t * t * t * (t * (t * 6f - 15f) + 10f);
        }

        private static float SmoothStep(float edge0, float edge1, float x)
        {
            float denom = edge1 - edge0;
            if (MathF.Abs(denom) < 1e-6f)
            {
                return x < edge0 ? 0f : 1f;
            }

            float t = Math.Clamp((x - edge0) / denom, 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static float Wrap01(float value)
        {
            float r = value - MathF.Floor(value);
            return r >= 1f || r < 0f ? 0f : r;
        }

        private static float Hash01(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)seed;
                h ^= (uint)x * 374761393u;
                h = (h << 13) | (h >> 19);
                h ^= (uint)y * 668265263u;
                h *= 1274126177u;
                h ^= h >> 16;
                return (h & 0x00FFFFFFu) * (1f / 16777215f);
            }
        }

        private static Color ToOpaqueColor(Vector3 rgb)
        {
            // Water palettes are in [0,1]. Every transfer in RenderWater is a
            // convex mix: even a rounded endpoint stays far inside the next
            // byte bin. Rounding gives 0..255, so saturation is redundant.
            byte r = (byte)(int)(rgb.X * 255f + 0.5f);
            byte g = (byte)(int)(rgb.Y * 255f + 0.5f);
            byte b = (byte)(int)(rgb.Z * 255f + 0.5f);
            return new Color(r, g, b, (byte)255);
        }

        private static Color ToPremultipliedColor(Vector3 rgb, float alpha)
        {
            // Private cloud palette mixes keep every component in [0,1], and
            // RenderCloud bounds alpha to [0,.94]. Positive float multiply,
            // rounding and truncation are monotone: no RGB byte can exceed A.
            byte ab = (byte)(int)(alpha * 255f + 0.5f);
            byte r = (byte)(int)(rgb.X * alpha * 255f + 0.5f);
            byte g = (byte)(int)(rgb.Y * alpha * 255f + 0.5f);
            byte b = (byte)(int)(rgb.Z * alpha * 255f + 0.5f);
            return new Color(r, g, b, ab);
        }
    }
}
