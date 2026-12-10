using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AetherfallFPS.Rendering
{
    public sealed class RuntimeMaterialFactory : IDisposable
    {
        private const int MinTextureSize = 32;
        private const int MaxTextureSize = 1024;
        private const int MaxCachedTextures = 32;
        private static readonly bool SeparateWetFilm =
            Environment.GetEnvironmentVariable("AETHERFALL_SANDSTONE_WET_FILM") != "0";
        private static readonly bool PreserveMipWetness =
            Environment.GetEnvironmentVariable("AETHERFALL_SANDSTONE_MIP_WETNESS") != "0";

        private readonly GraphicsDevice _graphicsDevice;
        private readonly Dictionary<TextureCacheKey, Texture2D> _cache = new();
        private readonly Queue<TextureCacheKey> _insertionOrder = new();
        // Keep only the companion map for the last albedo requested. Late wet-shader
        // startup then reuses the actual fracture/strata solve without a second noise pass.
        private TextureCacheKey _pendingKey;
        private Color[] _pendingSurface;
        private bool _disposed;

        public RuntimeMaterialFactory(GraphicsDevice graphicsDevice)
        {
            _graphicsDevice = graphicsDevice ?? throw new ArgumentNullException(nameof(graphicsDevice));
        }

        public bool IsDisposed => _disposed;

        public int CachedTextureCount => _cache.Count;

        public Texture2D GetSandstone(int size, int seed) => GetRockMap(size, seed, surface: false);

        internal Texture2D GetSandstoneSurface(int size, int seed) => GetRockMap(size, seed, surface: true);

        private Texture2D GetRockMap(int size, int seed, bool surface)
        {
            ThrowIfDisposed();

            if (_graphicsDevice.IsDisposed)
            {
                throw new ObjectDisposedException(nameof(GraphicsDevice));
            }

            int clampedSize = ClampTextureSize(size);
            var key = new TextureCacheKey(surface ? MaterialSlot.Surface : MaterialSlot.Sandstone, clampedSize, seed);

            if (_cache.TryGetValue(key, out Texture2D existing))
            {
                if (existing != null && !existing.IsDisposed)
                {
                    return existing;
                }

                _cache.Remove(key);
            }

            EnsureCacheCapacity();

            Color[] pixels;
            if (surface && _pendingSurface != null && _pendingKey.Equals(key))
            {
                pixels = _pendingSurface;
                _pendingSurface = null;
            }
            else
            {
                Color[] albedo = GenerateSandstonePixels(clampedSize, seed, out Color[] packed);
                pixels = surface ? packed : albedo;
                if (!surface)
                {
                    _pendingKey = new TextureCacheKey(MaterialSlot.Surface, clampedSize, seed);
                    _pendingSurface = packed;
                }
            }
            var texture = new Texture2D(_graphicsDevice, clampedSize, clampedSize, true, SurfaceFormat.Color);
            try
            {
                texture.SetData(pixels);
                int width = clampedSize;
                bool preserveAlpha = surface && PreserveMipWetness;
                for (int level = 1; level < texture.LevelCount; level++)
                {
                    int nextWidth = width / 2;
                    var next = new Color[nextWidth * nextWidth];
                    for (int y = 0; y < nextWidth; y++)
                    {
                        for (int x = 0; x < nextWidth; x++)
                        {
                            int i = 2 * (y * width + x);
                            Color a = pixels[i];
                            Color b = pixels[i + 1];
                            Color c = pixels[i + width];
                            Color d = pixels[i + width + 1];
                            // Surface map alpha stores local moisture, not opacity.
                            // The RGB-only Color constructor used to turn every
                            // minified layer into a uniform, fully soaked surface.
                            next[y * nextWidth + x] = new Color(
                                (a.R + b.R + c.R + d.R + 2) / 4,
                                (a.G + b.G + c.G + d.G + 2) / 4,
                                (a.B + b.B + c.B + d.B + 2) / 4,
                                preserveAlpha ? (a.A + b.A + c.A + d.A + 2) / 4 : 255);
                        }
                    }
                    texture.SetData(level, null, next, 0, next.Length);
                    pixels = next;
                    width = nextWidth;
                }
            }
            catch
            {
                texture.Dispose();
                throw;
            }

            _cache[key] = texture;
            _insertionOrder.Enqueue(key);
            return texture;
        }

        public void ClearCache()
        {
            foreach (Texture2D texture in _cache.Values)
            {
                if (texture != null && !texture.IsDisposed)
                {
                    texture.Dispose();
                }
            }

            _pendingSurface = null;
            _cache.Clear();
            _insertionOrder.Clear();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            ClearCache();
            _disposed = true;
        }

        private void EnsureCacheCapacity()
        {
            while (_cache.Count >= MaxCachedTextures && _insertionOrder.Count > 0)
            {
                TextureCacheKey oldestKey = _insertionOrder.Dequeue();
                if (_cache.Remove(oldestKey, out Texture2D oldestTex) && oldestTex != null && !oldestTex.IsDisposed)
                {
                    oldestTex.Dispose();
                }
            }
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(RuntimeMaterialFactory));
            }
        }

        private static int ClampTextureSize(int requestedSize)
        {
            int size = Math.Clamp(requestedSize, MinTextureSize, MaxTextureSize);
            int powerOfTwo = MinTextureSize;
            while (powerOfTwo < size && powerOfTwo < MaxTextureSize)
            {
                powerOfTwo <<= 1;
            }

            return powerOfTwo;
        }

        private static Color[] GenerateSandstonePixels(int size, int seed, out Color[] packed)
        {
            int totalPixels = size * size;
            var pixels = new Color[totalPixels];
            packed = new Color[totalPixels];
            var heightMap = new float[totalPixels];
            var strataMap = new float[totalPixels];
            var crackMap = new float[totalPixels];
            var weatherMap = new float[totalPixels];

            float invSize = 1f / size;
            int mask = size - 1;

            // Desaturated twilight canyon sandstone palette (avoids garish orange stripes and crushed black lines)
            Vector3 colDeepCrevice = new Vector3(0.205f, 0.130f, 0.145f);
            Vector3 colUmberShadow = new Vector3(0.365f, 0.235f, 0.215f);
            Vector3 colWeatheredIron = new Vector3(0.515f, 0.325f, 0.255f);
            Vector3 colSandstoneMid = new Vector3(0.655f, 0.455f, 0.335f);
            Vector3 colPaleOchre = new Vector3(0.775f, 0.595f, 0.425f);
            Vector3 colDustyTaupe = new Vector3(0.540f, 0.435f, 0.395f);
            Vector3 colDesertVarnish = new Vector3(0.380f, 0.265f, 0.250f);
            Vector3 colSunlitDust = new Vector3(0.845f, 0.695f, 0.520f);
            Vector3 colQuartzFleck = new Vector3(0.895f, 0.775f, 0.610f);

            int sWarpA = unchecked(seed * 73856093 ^ 19349663);
            int sWarpB = unchecked(seed * 83492791 ^ 297121507);
            int sBlockA = unchecked(seed * 15485863 ^ 32452843);
            int sBlockB = unchecked(seed * 49979687 ^ 67867967);
            int sStrataA = unchecked(seed * 98245165 ^ 1299709);
            int sStrataB = unchecked(seed * 27644437 ^ 524287);
            int sCrack = unchecked(seed * 16777619 ^ 8191);
            int sWeather = unchecked(seed * 65537 ^ 2147483647);
            int sGrain = unchecked(seed * 31337 ^ 104729);

            // A tilted point visits the same nine periodic fracture sites as its
            // neighbours. Bake their relative coordinates once per brick, not their
            // distances: fractional offsets and nearest/runner-up order stay per pixel.
            // The 4x3 and 8x6 domains need 6,480 bytes of bounded scratch in total.
            Span<Vector3> macroSites = stackalloc Vector3[4 * 3 * 9];
            Span<Vector3> mediumSites = stackalloc Vector3[8 * 6 * 9];
            BuildFaultSites(macroSites, 4, 3, sBlockA);
            BuildFaultSites(mediumSites, 8, 6, sBlockB);

            // PASS 1: Coherent tileable geological heightfield, fault blocks, eroded bedding & weathering masks
            for (int y = 0; y < size; y++)
            {
                float v = y * invSize;
                int rowOffset = y * size;

                for (int x = 0; x < size; x++)
                {
                    float u = x * invSize;
                    int idx = rowOffset + x;

                    // Multi-scale organic domain warp (breaks horizontal and vertical periodicity)
                    float warpUx = GradFbmTileable(u, v, 2, 2, 3, sWarpA) - 0.5f;
                    float warpVy = GradFbmTileable(u, v, 2, 2, 3, sWarpA + 97) - 0.5f;
                    float fineWarpU = GradFbmTileable(u, v, 6, 6, 2, sWarpB) - 0.5f;
                    float fineWarpV = GradFbmTileable(u, v, 6, 6, 2, sWarpB + 53) - 0.5f;

                    float uBlock = u + warpUx * 0.14f + fineWarpU * 0.045f;
                    float vBlock = v + warpVy * 0.14f + fineWarpV * 0.045f;

                    // Macro fractured sandstone slabs (Voronoi cellular cleavage with organic warped borders)
                    WorleyTileable(uBlock, vBlock, 4, 3, 0.86f, 1.18f, macroSites,
                        out float macroEdge, out float macroCellId);

                    // Secondary medium rock fractures & chipped blocks
                    WorleyTileable(u + fineWarpU * 0.07f, v + fineWarpV * 0.07f, 8, 6, 0.90f, 1.12f, mediumSites,
                        out float medEdge, out float medCellId);

                    // Low-frequency spatial mask so fractures cluster naturally instead of tiling uniformly
                    float fractureZone = SmoothStep(0.28f, 0.78f, GradFbmTileable(u, v, 2, 2, 3, sCrack));

                    // Major tectonic fault crevices & secondary hairline cracks
                    float faultContinuity = 0.43f + 0.57f * SmoothStep(0.28f, 0.72f, fractureZone);
                    float majorFault = (1f - SmoothStep(0.010f, 0.075f, macroEdge)) * faultContinuity;
                    float secondaryCrack = (1f - SmoothStep(0.006f, 0.045f, medEdge)) * (0.22f + 0.60f * fractureZone);

                    float ridgedHairline = RidgedGradTileable(u + fineWarpU * 0.09f, v + fineWarpV * 0.06f, 5, 4, 3, sCrack + 131);
                    float hairlineCrack = SmoothStep(0.76f, 0.94f, ridgedHairline) * (0.28f + 0.52f * fractureZone);

                    float combinedCrack = Math.Clamp(
                        MathF.Max(majorFault * 0.92f, MathF.Max(secondaryCrack * 0.68f, hairlineCrack * 0.52f)),
                        0f, 1f);

                    // Non-periodic eroded sedimentary strata (fault-shifted per slab so bands break realistically)
                    float faultStep = (macroCellId - 0.5f) * 0.095f * SmoothStep(0.02f, 0.14f, macroEdge);
                    float uStrata = u + warpUx * 0.18f;
                    float vStrata = v + warpVy * 0.13f + fineWarpV * 0.028f + faultStep;

                    // Broad geological beds + subtle pinched-out thin laminations (no regular sine striping)
                    float bedMacro = GradFbmTileable(uStrata, vStrata, 2, 5, 3, sStrataA);
                    float bedFine = GradFbmTileable(uStrata * 1.0f, vStrata, 3, 11, 2, sStrataB);
                    float strataErosionMask = SmoothStep(0.25f, 0.80f, GradFbmTileable(u, v, 3, 3, 2, sStrataB + 41));

                    float strataRaw = bedMacro * 0.74f + bedFine * 0.26f * (0.45f + 0.55f * strataErosionMask);
                    // Gentle shelf terracing (softened to prevent corrugated zebra banding)
                    float strataShelf = strataRaw + MathF.Sin(strataRaw * MathF.Tau * 3f) * 0.022f;
                    strataShelf = Math.Clamp(strataShelf, 0f, 1f);

                    // Vertical wind/rainwater runoff erosion gullies that cut across horizontal bedding
                    float runoffWash = GradFbmTileable(u + warpUx * 0.08f, v, 6, 2, 3, sWeather);
                    float broadWeather = GradFbmTileable(u, v, 3, 3, 3, sWeather + 73);

                    // Multi-scale sandstone surface roughness & rocky micro-bump
                    float rockyChunk = GradFbmTileable(u, v, 12, 12, 3, sGrain);
                    float microGrain = GradFbmTileable(u, v, 32, 32, 2, sGrain + 61);

                    // Unified surface elevation in [0, 1]
                    float slabRelief = (macroCellId - 0.5f) * 0.16f + (medCellId - 0.5f) * 0.07f;
                    float h = 0.52f
                        + (strataShelf - 0.5f) * 0.30f
                        + slabRelief
                        + (rockyChunk - 0.5f) * 0.20f
                        + (microGrain - 0.5f) * 0.06f
                        - (1f - runoffWash) * 0.08f
                        - combinedCrack * 0.21f;

                    heightMap[idx] = Math.Clamp(h, 0f, 1f);
                    strataMap[idx] = strataShelf;
                    crackMap[idx] = combinedCrack;
                    weatherMap[idx] = Math.Clamp(broadWeather * 0.62f + runoffWash * 0.38f, 0f, 1f);
                }
            }

            // PASS 2: Resolution-invariant finite-difference normals, multi-radius diffuse AO, weathering & mineral grit
            // Twilight key light direction from upper-left (in texture space: +X right, +Y down, +Z out)
            Vector3 lightDir = Vector3.Normalize(new Vector3(-0.48f, -0.64f, 0.60f));
            float gradScale = size * 0.125f;
            int rNear = Math.Max(1, size >> 7);
            int rFar = Math.Max(2, size >> 5);

            for (int y = 0; y < size; y++)
            {
                int rowOffset = y * size;
                int yUp = (y - 1) & mask;
                int yDown = (y + 1) & mask;
                int yNearUp = (y - rNear) & mask;
                int yNearDown = (y + rNear) & mask;
                int yFarUp = (y - rFar) & mask;
                int yFarDown = (y + rFar) & mask;

                int rowUp = yUp * size;
                int rowDown = yDown * size;
                int rowNearUp = yNearUp * size;
                int rowNearDown = yNearDown * size;
                int rowFarUp = yFarUp * size;
                int rowFarDown = yFarDown * size;

                float v = y * invSize;

                for (int x = 0; x < size; x++)
                {
                    int idx = rowOffset + x;
                    int xLeft = (x - 1) & mask;
                    int xRight = (x + 1) & mask;
                    int xNearLeft = (x - rNear) & mask;
                    int xNearRight = (x + rNear) & mask;
                    int xFarLeft = (x - rFar) & mask;
                    int xFarRight = (x + rFar) & mask;

                    float hC = heightMap[idx];
                    float hL = heightMap[rowOffset + xLeft];
                    float hR = heightMap[rowOffset + xRight];
                    float hU = heightMap[rowUp + x];
                    float hD = heightMap[rowDown + x];

                    // Surface normal derived directly from the unified heightfield
                    float nx = (hL - hR) * gradScale;
                    float ny = (hU - hD) * gradScale;
                    float invLen = 1f / MathF.Sqrt(nx * nx + ny * ny + 1f);
                    Vector3 normal = new Vector3(nx * invLen, ny * invLen, invLen);

                    // Multi-radius cavity / ambient occlusion approximation (seamless wrap)
                    float nearAvg = (heightMap[rowNearUp + x] + heightMap[rowNearDown + x]
                                   + heightMap[rowOffset + xNearLeft] + heightMap[rowOffset + xNearRight]) * 0.25f;
                    float farAvg = (heightMap[rowFarUp + xFarLeft] + heightMap[rowFarUp + xFarRight]
                                  + heightMap[rowFarDown + xFarLeft] + heightMap[rowFarDown + xFarRight]) * 0.25f;
                    float localMean = nearAvg * 0.56f + farAvg * 0.44f;

                    float cavityAo = Math.Clamp((localMean - hC) * 4.4f, 0f, 1f);
                    float ridgeConvex = Math.Clamp((hC - localMean) * 3.6f, 0f, 1f);

                    float strata = strataMap[idx];
                    float crack = crackMap[idx];
                    float weather = weatherMap[idx];
                    float u = x * invSize;

                    // The wet shader subtracts encoded positive height gradients along its
                    // tangent frame. Encode finite differences of this *same* slab field,
                    // not a separately seeded normal texture. Bound steep crack walls
                    // smoothly to avoid clipped normal-map plateaux.
                    float slopeU = (hR - hL) * (size * 0.074f);
                    float slopeV = (hD - hU) * (size * 0.074f);
                    float slopeGain = 0.5f / MathF.Sqrt(1f + slopeU * slopeU + slopeV * slopeV);
                    float basin = SmoothStep(-0.055f, 0.08f, localMean - hC);
                    float runoffBand = SmoothStep(0.40f, 0.60f, 1f - weather);
                    float film, rough;
                    if (SeparateWetFilm)
                    {
                        // Recesses hold two distinct moisture states: a smooth runoff
                        // film in connected hollows, and dark but still rough capillary
                        // moisture in porous cracks. Use the existing height samples
                        // so material boundaries stay fixed to the carved rock.
                        float hollow = SmoothStep(0.005f, 0.07f, farAvg - hC);
                        float lip = SmoothStep(0.01f, 0.063f, hC - localMean);
                        float pores = SmoothStep(0.015f, 0.065f, nearAvg - hC);
                        float poreFracture = SmoothStep(0.14f, 0.67f, crack) * basin;
                        float sheet = runoffBand * (0.54f + 0.24f * hollow) * (1f - 0.76f * lip);
                        float capillary = 0.13f * pores + 0.36f * poreFracture + 0.10f * hollow;
                        film = Math.Clamp(0.085f + sheet + capillary - 0.15f * lip, 0f, 1f);
                        rough = Math.Clamp(0.60f + 0.20f * strata + 0.15f * lip + 0.20f * poreFracture
                            - 0.55f * sheet - 0.08f * capillary, 0.14f, 0.95f);
                    }
                    else
                    {
                        // Preserve the previous packed map exactly for same-frame A/B.
                        film = Math.Clamp(0.04f + 0.40f * runoffBand + 0.38f * basin
                            + 0.36f * crack - 0.25f * ridgeConvex, 0f, 1f);
                        rough = Math.Clamp(0.63f + 0.20f * strata + 0.19f * ridgeConvex
                            + 0.14f * crack - 0.51f * film, 0.14f, 0.95f);
                    }
                    packed[idx] = new Color(0.5f + slopeU * slopeGain, 0.5f + slopeV * slopeGain, rough, film);

                    // 1. Base layered sandstone color (subtle natural strata palette)
                    Vector3 baseColor = EvaluateWeatheredStrataColor(
                        strata, colWeatheredIron, colSandstoneMid, colPaleOchre);

                    // 2. Macro weathering blotches: cool dusty-taupe mineral patina & dark desert varnish wash
                    float taupePatch = SmoothStep(0.46f, 0.84f, GradFbmTileable(u, v, 3, 3, 2, sWeather + 199));
                    baseColor = Vector3.Lerp(baseColor, colDustyTaupe, taupePatch * 0.34f);

                    float varnishStreak = SmoothStep(0.52f, 0.88f, 1f - weather);
                    baseColor = Vector3.Lerp(baseColor, colDesertVarnish, varnishStreak * 0.26f);

                    // 3. Upward-facing ledge dust accumulation (normal.Y < 0 faces up in texture space)
                    float upwardFacing = Math.Clamp(-normal.Y * 1.15f + 0.15f, 0f, 1f);
                    float ledgeDust = upwardFacing * SmoothStep(0.32f, 0.82f, weather + ridgeConvex * 0.35f) * (1f - crack * 0.8f);
                    baseColor = Vector3.Lerp(baseColor, colSunlitDust, ledgeDust * 0.30f);

                    // 4. Subtle baked twilight directional shading (harmonizes with runtime BasicEffect lighting)
                    float ndotl = Math.Clamp(Vector3.Dot(normal, lightDir), -1f, 1f);
                    float diffuseShade = 0.92f + 0.17f * ndotl;
                    Vector3 shaded = baseColor * diffuseShade;

                    // Warm sunlit catch on exposed convex rock edges
                    float rimHighlight = ridgeConvex * SmoothStep(0.10f, 0.78f, ndotl) * (1f - crack);
                    shaded = Vector3.Lerp(shaded, colSunlitDust, rimHighlight * 0.24f);

                    // 5. Soft diffuse AO in cavities, overhangs & fracture crevices (preserves warm-violet dusk depth)
                    float underHang = Math.Clamp(normal.Y * 0.85f, 0f, 1f);
                    float totalOcclusion = Math.Clamp(cavityAo * 0.50f + underHang * 0.19f + crack * 0.55f, 0f, 0.76f);
                    Vector3 aoTint = Vector3.Lerp(colUmberShadow, colDeepCrevice, SmoothStep(0.25f, 0.82f, totalOcclusion));
                    shaded = Vector3.Lerp(shaded, aoTint, totalOcclusion * 0.63f);

                    // 6. Mineral grain, fine quartz sparkles & wind-eroded micro-pores
                    float grainFine = Hash01(x, y, sGrain + 223);
                    float grainCoarse = Hash01(x >> 1, y >> 1, sGrain + 311);
                    float mineralNoise = (grainFine - 0.5f) * 0.068f + (grainCoarse - 0.5f) * 0.052f;
                    shaded += new Vector3(mineralNoise * 1.04f, mineralNoise * 0.94f, mineralNoise * 0.82f);

                    // Occasional bright quartz/mica crystal speck or dark iron-oxide pit
                    if (grainFine > 0.958f && crack < 0.35f)
                    {
                        float glint = (grainFine - 0.958f) * 11.5f * (0.45f + 0.55f * SmoothStep(-0.1f, 0.8f, ndotl));
                        shaded = Vector3.Lerp(shaded, colQuartzFleck, Math.Clamp(glint, 0f, 0.42f));
                    }
                    else if (grainFine < 0.042f)
                    {
                        float pore = (0.042f - grainFine) * 10.5f;
                        shaded = Vector3.Lerp(shaded, colDeepCrevice, Math.Clamp(pore, 0f, 0.38f));
                    }

                    byte r = (byte)Math.Clamp((int)(shaded.X * 255f + 0.5f), 0, 255);
                    byte g = (byte)Math.Clamp((int)(shaded.Y * 255f + 0.5f), 0, 255);
                    byte b = (byte)Math.Clamp((int)(shaded.Z * 255f + 0.5f), 0, 255);

                    pixels[idx] = new Color(r, g, b, (byte)255);
                }
            }

            return pixels;
        }

        private static Vector3 EvaluateWeatheredStrataColor(float h, Vector3 ironstone, Vector3 sandstone, Vector3 paleOchre)
        {
            if (h < 0.52f)
            {
                return Vector3.Lerp(ironstone, sandstone, SmoothStep(0.08f, 0.55f, h));
            }

            return Vector3.Lerp(sandstone, paleOchre, SmoothStep(0.48f, 0.92f, h));
        }

        private static void BuildFaultSites(Span<Vector3> sites, int periodX, int periodY, int seed)
        {
            int at = 0;
            for (int iy = 0; iy < periodY; iy++)
                for (int ix = 0; ix < periodX; ix++)
                    for (int oy = -1; oy <= 1; oy++)
                        for (int ox = -1; ox <= 1; ox++)
                        {
                            int cx = PositiveMod(ix + ox, periodX), cy = PositiveMod(iy + oy, periodY);
                            sites[at++] = new Vector3(ox + .14f + Hash01(cx, cy, seed) * .72f,
                                oy + .14f + Hash01(cx, cy, unchecked(seed + 4099)) * .72f,
                                Hash01(cx, cy, unchecked(seed + 7919)));
                        }
        }

        private static void WorleyTileable(
            float u,
            float v,
            int periodX,
            int periodY,
            float scaleX,
            float scaleY,
            ReadOnlySpan<Vector3> sites,
            out float edgeDistance,
            out float cellId)
        {
            float gx = u * periodX;
            float gy = v * periodY;
            int ix = (int)MathF.Floor(gx);
            int iy = (int)MathF.Floor(gy);
            float fx = gx - ix;
            float fy = gy - iy;

            float f1Sq = 100f;
            float f2Sq = 100f;
            float closestId = 0.5f;

            int first = 9 * (PositiveMod(iy, periodY) * periodX + PositiveMod(ix, periodX));
            foreach (Vector3 site in sites.Slice(first, 9))
            {
                float dx = (site.X - fx) * scaleX, dy = (site.Y - fy) * scaleY;
                float dSq = dx * dx + dy * dy;
                if (dSq < f1Sq)
                {
                    f2Sq = f1Sq;
                    f1Sq = dSq;
                    closestId = site.Z;
                }
                else if (dSq < f2Sq)
                    f2Sq = dSq;
            }

            edgeDistance = MathF.Max(0f, MathF.Sqrt(f2Sq) - MathF.Sqrt(f1Sq));
            cellId = closestId;
        }

        private static float GradFbmTileable(float u, float v, int basePeriodX, int basePeriodY, int octaves, int seed)
        {
            float sum = 0f;
            float amplitude = 0.5f;
            float norm = 0f;
            int px = basePeriodX;
            int py = basePeriodY;

            for (int i = 0; i < octaves; i++)
            {
                sum += GradNoiseTileable(u, v, px, py, unchecked(seed + i * 1013)) * amplitude;
                norm += amplitude;
                amplitude *= 0.5f;
                px <<= 1;
                py <<= 1;
            }

            return norm > 0f ? sum / norm : 0.5f;
        }

        private static float RidgedGradTileable(float u, float v, int basePeriodX, int basePeriodY, int octaves, int seed)
        {
            float sum = 0f;
            float amplitude = 0.55f;
            float norm = 0f;
            int px = basePeriodX;
            int py = basePeriodY;

            for (int i = 0; i < octaves; i++)
            {
                float n = GradNoiseTileable(u, v, px, py, unchecked(seed + i * 2029));
                float ridge = 1f - MathF.Abs(2f * n - 1f);
                ridge *= ridge;
                sum += ridge * amplitude;
                norm += amplitude;
                amplitude *= 0.45f;
                px <<= 1;
                py <<= 1;
            }

            return norm > 0f ? sum / norm : 0f;
        }

        private static float GradNoiseTileable(float u, float v, int periodX, int periodY, int seed)
        {
            float gx = u * periodX;
            float gy = v * periodY;

            int ix = (int)MathF.Floor(gx);
            int iy = (int)MathF.Floor(gy);
            float fx = gx - ix;
            float fy = gy - iy;

            int x0 = PositiveMod(ix, periodX);
            int y0 = PositiveMod(iy, periodY);
            int x1 = x0 + 1;
            if (x1 >= periodX) x1 -= periodX;
            int y1 = y0 + 1;
            if (y1 >= periodY) y1 -= periodY;

            float sx = Fade(fx);
            float sy = Fade(fy);

            float n00 = GradDot(x0, y0, fx, fy, seed);
            float n10 = GradDot(x1, y0, fx - 1f, fy, seed);
            float n01 = GradDot(x0, y1, fx, fy - 1f, seed);
            float n11 = GradDot(x1, y1, fx - 1f, fy - 1f, seed);

            float nx0 = n00 + (n10 - n00) * sx;
            float nx1 = n01 + (n11 - n01) * sx;
            float val = nx0 + (nx1 - nx0) * sy;

            return Math.Clamp(val * 0.74f + 0.5f, 0f, 1f);
        }

        private static float GradDot(int ix, int iy, float dx, float dy, int seed)
        {
            const float invSqrt2 = 0.70710678f;
            unchecked
            {
                uint h = (uint)seed;
                h ^= (uint)ix * 374761393u;
                h = (h << 13) | (h >> 19);
                h ^= (uint)iy * 668265263u;
                h *= 1274126177u;
                h ^= h >> 16;

                return (h & 7u) switch
                {
                    0u => (dx + dy) * invSqrt2,
                    1u => (-dx + dy) * invSqrt2,
                    2u => (dx - dy) * invSqrt2,
                    3u => (-dx - dy) * invSqrt2,
                    4u => dx,
                    5u => -dx,
                    6u => dy,
                    _ => -dy
                };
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

        private static int PositiveMod(int value, int period)
        {
            int m = value % period;
            return m < 0 ? m + period : m;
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

        private enum MaterialSlot : byte
        {
            Sandstone = 1,
            Surface = 2
        }

        private readonly struct TextureCacheKey : IEquatable<TextureCacheKey>
        {
            private readonly MaterialSlot _slot;
            private readonly int _size;
            private readonly int _seed;

            public TextureCacheKey(MaterialSlot slot, int size, int seed)
            {
                _slot = slot;
                _size = size;
                _seed = seed;
            }

            public bool Equals(TextureCacheKey other)
            {
                return _slot == other._slot && _size == other._size && _seed == other._seed;
            }

            public override bool Equals(object obj)
            {
                return obj is TextureCacheKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine((int)_slot, _size, _seed);
            }
        }
    }
}
