using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

namespace AetherfallFPS.Rendering
{
    public sealed class RuntimeStoneAndGroundMaterials : IDisposable
    {
        private const int MinTextureSize = 64;
        private const int MaxTextureSize = 512;
        private const int MaxCachedTextures = 32;
        private static readonly bool ChiseledMasonry =
            Environment.GetEnvironmentVariable("AETHERFALL_TEMPLE_CHISEL") != "0";

        private readonly GraphicsDevice _gd;
        private readonly Dictionary<CacheKey, Texture2D> _cache = new();
        private readonly Queue<CacheKey> _cacheOrder = new();
        private bool _disposed;

        public RuntimeStoneAndGroundMaterials(GraphicsDevice gd)
        {
            _gd = gd ?? throw new ArgumentNullException(nameof(gd));
        }

        public bool IsDisposed => _disposed;

        public int CachedCount => _cache.Count;

        public Texture2D GetTempleStone(int size, int seed)
        {
            return GetOrCreate(MaterialType.TempleStone, size, seed, (width, key) => GenerateTempleStonePixels(width, key, null));
        }

        internal Texture2D GetTempleSurface(int size, int seed) => GetOrCreate(
            MaterialType.TempleSurface, size, seed, GenerateTempleSurfacePixels);

        public Texture2D GetMossAndGravel(int size, int seed)
        {
            return GetOrCreate(MaterialType.MossAndGravel, size, seed, GenerateMossAndGravelPixels);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            foreach (Texture2D tex in _cache.Values)
            {
                if (tex != null && !tex.IsDisposed)
                {
                    tex.Dispose();
                }
            }

            _cache.Clear();
            _cacheOrder.Clear();
            _disposed = true;
        }

        private Texture2D GetOrCreate(MaterialType type, int requestedSize, int seed, Func<int, int, Color[]> generator)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(RuntimeStoneAndGroundMaterials));
            }

            if (_gd.IsDisposed)
            {
                throw new ObjectDisposedException(nameof(GraphicsDevice));
            }

            int size = Math.Clamp(requestedSize, MinTextureSize, MaxTextureSize);
            var key = new CacheKey(type, size, seed);

            if (_cache.TryGetValue(key, out Texture2D cached))
            {
                if (cached != null && !cached.IsDisposed)
                {
                    return cached;
                }

                _cache.Remove(key);
            }

            while (_cache.Count >= MaxCachedTextures && _cacheOrder.Count > 0)
            {
                CacheKey oldest = _cacheOrder.Dequeue();
                if (_cache.Remove(oldest, out Texture2D oldTex) && oldTex != null && !oldTex.IsDisposed)
                {
                    oldTex.Dispose();
                }
            }

            Color[] pixels = generator(size, seed);
            var texture = new Texture2D(_gd, size, size, true, SurfaceFormat.Color);
            try
            {
                int width = size;
                for (int level = 0; level < texture.LevelCount; level++)
                {
                    texture.SetData(level, null, pixels, 0, pixels.Length);
                    if (level == texture.LevelCount - 1)
                        break;
                    int nextWidth = Math.Max(1, width / 2);
                    var mip = new Color[nextWidth * nextWidth];
                    for (int y = 0; y < nextWidth; y++)
                    {
                        for (int x = 0; x < nextWidth; x++)
                        {
                            int i = y * 2 * width + x * 2;
                            Color a = pixels[i], b = pixels[i + 1], c = pixels[i + width], d = pixels[i + width + 1];
                            mip[y * nextWidth + x] = new Color((a.R + b.R + c.R + d.R + 2) / 4,
                                (a.G + b.G + c.G + d.G + 2) / 4, (a.B + b.B + c.B + d.B + 2) / 4,
                                (a.A + b.A + c.A + d.A + 2) / 4);
                        }
                    }
                    pixels = mip;
                    width = nextWidth;
                }
            }
            catch
            {
                texture.Dispose();
                throw;
            }

            _cache[key] = texture;
            _cacheOrder.Enqueue(key);
            return texture;
        }

        private static Color[] GenerateTempleStonePixels(int size, int seed, Vector3[] surface)
        {
            var pixels = new Color[size * size];
            float invSize = 1f / size;

            Vector3 colMortar = new Vector3(0.145f, 0.088f, 0.112f);
            Vector3 colStoneWarm = new Vector3(0.710f, 0.485f, 0.365f);
            Vector3 colStoneCool = new Vector3(0.545f, 0.375f, 0.335f);
            Vector3 colHighlight = new Vector3(0.925f, 0.745f, 0.545f);
            Vector3 colShadow = new Vector3(0.205f, 0.115f, 0.145f);
            Vector3 colAetherGlow = new Vector3(0.320f, 0.805f, 0.815f);
            Vector3 colMossDark = new Vector3(0.245f, 0.335f, 0.175f);
            Vector3 colMossLit = new Vector3(0.455f, 0.555f, 0.275f);
            Vector3 colSpallWarm = new Vector3(0.710f, 0.535f, 0.414f);
            Vector3 colSpallCool = new Vector3(0.548f, 0.426f, 0.377f);

            int sWarp = unchecked(seed * 73856093 ^ 19349663);
            int sCrack = unchecked(seed * 83492791 ^ 297121507);
            int sMoss = unchecked(seed * 49979687 ^ 67867967);
            int sGrain = unchecked(seed * 15485863 ^ 1299709);

            const int rows = 4;

            for (int y = 0; y < size; y++)
            {
                float v = y * invSize;
                int rowOffset = y * size;

                for (int x = 0; x < size; x++)
                {
                    float u = x * invSize;

                    // Subtle chipped edge distortion for ancient masonry seams
                    float edgeWarpU = (FbmTileable(u, v, 8, 8, 2, sWarp) - 0.5f) * 0.014f;
                    float edgeWarpV = (FbmTileable(u, v, 8, 8, 2, sWarp + 31) - 0.5f) * 0.012f;

                    float vShift = Wrap01(v + edgeWarpV);
                    float rowF = vShift * rows;
                    int row = (int)MathF.Floor(rowF);
                    if (row >= rows) row = rows - 1;
                    float lv = rowF - row;

                    // Row 2 is a 4-module carved temple frieze; other rows are 3-column staggered ashlar
                    bool isFrieze = (row == 2);
                    int cols = isFrieze ? 4 : 3;
                    float stagger = row switch
                    {
                        0 => 0.0f,
                        1 => 0.50f,
                        2 => 0.0f,
                        _ => 0.28f
                    };

                    float uShift = Wrap01(u + stagger / cols + edgeWarpU);
                    float colF = uShift * cols;
                    int col = (int)MathF.Floor(colF);
                    if (col >= cols) col = cols - 1;
                    float lu = colF - col;

                    // Horizontal and vertical mortar joint distances
                    float hSeamHalf = isFrieze ? 0.032f : 0.042f;
                    float vSeamHalf = isFrieze ? 0.018f : 0.034f;
                    float distEdgeV = MathF.Min(lv, 1f - lv);
                    float distEdgeU = MathF.Min(lu, 1f - lu);

                    float mortarV = 1f - SmoothStep(hSeamHalf * 0.55f, hSeamHalf * 1.25f, distEdgeV);
                    float mortarU = 1f - SmoothStep(vSeamHalf * 0.55f, vSeamHalf * 1.25f, distEdgeU);
                    float mortarMask = MathF.Max(mortarV, mortarU);

                    // Per-block deterministic stone variation
                    float blockTone = Hash01(col, row, seed + 17);
                    float blockTint = Hash01(col + 13, row + 29, seed + 53);
                    Vector3 color = Vector3.Lerp(colStoneCool, colStoneWarm, blockTone);
                    color *= 0.88f + blockTint * 0.24f;

                    // Broad weathering & sandstone grain across blocks
                    float macroVar = FbmTileable(u, v, 4, 4, 3, sGrain);
                    float fineVar = FbmTileable(u, v, 16, 16, 2, sGrain + 71);
                    color = Vector3.Lerp(color * 0.85f, color * 1.14f, macroVar);
                    color += new Vector3((fineVar - 0.5f) * 0.11f, (fineVar - 0.5f) * 0.095f, (fineVar - 0.5f) * 0.08f);

                    // Bevel highlight (top/left catching twilight sun) & shadow (bottom/right)
                    float topBevel = SmoothStep(hSeamHalf, hSeamHalf + 0.075f, lv) * (1f - SmoothStep(hSeamHalf + 0.075f, hSeamHalf + 0.19f, lv));
                    float leftBevel = SmoothStep(vSeamHalf, vSeamHalf + 0.055f, lu) * (1f - SmoothStep(vSeamHalf + 0.055f, vSeamHalf + 0.14f, lu));
                    float botBevel = SmoothStep(hSeamHalf, hSeamHalf + 0.085f, 1f - lv) * (1f - SmoothStep(hSeamHalf + 0.085f, hSeamHalf + 0.20f, 1f - lv));
                    float rightBevel = SmoothStep(vSeamHalf, vSeamHalf + 0.06f, 1f - lu) * (1f - SmoothStep(vSeamHalf + 0.06f, vSeamHalf + 0.15f, 1f - lu));

                    color = Vector3.Lerp(color, colHighlight, MathF.Max(topBevel, leftBevel * 0.72f) * 0.34f);
                    color = Vector3.Lerp(color, colShadow, MathF.Max(botBevel, rightBevel * 0.75f) * 0.45f);

                    // Carved temple frieze geometry & weathered cyan Aether inlay on row 2
                    float reliefCarve = 0f;
                    if (isFrieze)
                    {
                        // Upper and lower carved cornice bands
                        float corniceTop = 1f - SmoothStep(0.012f, 0.036f, MathF.Abs(lv - 0.13f));
                        float corniceBot = 1f - SmoothStep(0.012f, 0.036f, MathF.Abs(lv - 0.87f));
                        float cornice = MathF.Max(corniceTop, corniceBot);
                        color = Vector3.Lerp(color, colShadow, cornice * 0.59f);
                        reliefCarve += cornice * 0.08f;

                        // Inner panel recessed border
                        float dx = MathF.Abs(lu - 0.5f);
                        float dy = MathF.Abs(lv - 0.5f);
                        // Distance to a rectangle perimeter, not simultaneous proximity
                        // to both edges (which only drew four corner dots).
                        float boxX = dx - 0.36f, boxY = dy - 0.28f;
                        float outsideX = MathF.Max(boxX, 0f), outsideY = MathF.Max(boxY, 0f);
                        float frameDist = MathF.Abs(MathF.Sqrt(outsideX * outsideX + outsideY * outsideY)
                            + MathF.Min(MathF.Max(boxX, boxY), 0f));
                        float groove = 1f - SmoothStep(0.006f, 0.032f, frameDist);
                        color = Vector3.Lerp(color, colShadow, groove * 0.48f);
                        reliefCarve += groove * 0.07f;

                        if (ChiseledMasonry)
                        {
                            // The panel corners are stop-cut from both directions. A
                            // shallow diagonal bite marks where the chisel turned, well
                            // outside the central inlay and inside the recessed frame.
                            float corner = SmoothStep(0.20f, 0.235f, dx) * (1f - SmoothStep(0.29f, 0.33f, dx))
                                * SmoothStep(0.15f, 0.18f, dy) * (1f - SmoothStep(0.24f, 0.27f, dy));
                            float stopCut = corner * (1f - SmoothStep(0.009f, 0.032f, MathF.Abs(dx + dy - 0.47f)));
                            reliefCarve += stopCut * 0.052f;
                            color = Vector3.Lerp(color, colShadow, stopCut * 0.37f);
                        }

                        // Central sacred diamond relief & tarnished Aether rune core
                        float diamond = dx * 1.45f + dy * 1.65f;
                        float outerGroove = 1f - SmoothStep(0.015f, 0.055f, MathF.Abs(diamond - 0.42f));
                        color = Vector3.Lerp(color, colShadow, outerGroove * 0.62f);
                        reliefCarve += outerGroove * 0.10f;

                        if (diamond < 0.26f)
                        {
                            float inlayStrength = (1f - SmoothStep(0.12f, 0.26f, diamond)) * (0.45f + 0.45f * blockTone);
                            float wear = SmoothStep(0.28f, 0.72f, FbmTileable(u, v, 12, 12, 2, sGrain + 109));
                            color = Vector3.Lerp(color, colAetherGlow, inlayStrength * wear * 0.72f);
                        }
                    }

                    // Weathering fracture cracks across stone blocks
                    float crackField = RidgedTileable(u + edgeWarpU * 1.8f, v, 5, 5, 3, sCrack);
                    float crackMask = SmoothStep(0.81f, 0.94f, crackField) * (1f - mortarMask * 0.5f);
                    color = Vector3.Lerp(color, colMortar, crackMask * 0.78f);

                    // Recessed dark mortar blend
                    color = Vector3.Lerp(color, colMortar, mortarMask);

                    // Canyon moss settling into horizontal ledges and recessed crevices
                    float mossField = FbmTileable(u, v, 6, 6, 3, sMoss);
                    float ledgeProximity = 1f - SmoothStep(0.0f, 0.16f, distEdgeV);
                    float mossMask = SmoothStep(0.46f, 0.72f, mossField + ledgeProximity * 0.28f + crackMask * 0.18f) * (ledgeProximity * 0.85f + crackMask * 0.45f);
                    mossMask = Math.Clamp(mossMask, 0f, 0.82f);
                    Vector3 mossCol = Vector3.Lerp(colMossDark, colMossLit, SmoothStep(0.35f, 0.78f, fineVar));
                    color = Vector3.Lerp(color, mossCol, mossMask);

                    float spall = 0f, toolMarks = 0f;
                    if (ChiseledMasonry)
                    {
                        // A tileable breakage field clusters old spalls on exposed
                        // shoulders, especially corners. Keep the central faces and
                        // their inscriptions intact, and fade the detail into mortar.
                        float shoulderV = SmoothStep(hSeamHalf * 0.9f, hSeamHalf + 0.055f, distEdgeV)
                            * (1f - SmoothStep(hSeamHalf + 0.07f, hSeamHalf + 0.19f, distEdgeV));
                        float shoulderU = SmoothStep(vSeamHalf * 0.9f, vSeamHalf + 0.060f, distEdgeU)
                            * (1f - SmoothStep(vSeamHalf + 0.07f, vSeamHalf + 0.20f, distEdgeU));
                        float breaks = FbmTileable(u + edgeWarpU * 1.7f, v + edgeWarpV, 13, 11, 2, sCrack + 233);
                        float cornerExposure = shoulderV * shoulderU;
                        float freshStone = (1f - mortarMask) * (1f - mossMask * 0.75f);
                        spall = SmoothStep(0.47f, 0.75f, breaks + 0.18f * cornerExposure)
                            * MathF.Max(shoulderV, shoulderU) * freshStone * (isFrieze ? 0.46f : 1f);

                        // Tool dressing remains as short grooves along a narrow
                        // horizontal course shoulder, broken up by later spalling.
                        float striae = RidgedTileable(u + edgeWarpU * 1.3f, v, 27, 5, 2, sGrain + 331);
                        toolMarks = SmoothStep(0.61f, 0.88f, striae) * shoulderV
                            * (1f - 0.83f * spall) * freshStone * (isFrieze ? 0.65f : 1f);
                        Vector3 freshlyExposed = Vector3.Lerp(colSpallCool, colSpallWarm, blockTone);
                        color = Vector3.Lerp(color, freshlyExposed, spall * 0.55f);
                        color = Vector3.Lerp(color, colShadow, toolMarks * 0.17f);
                    }

                    // Pits and quartz belong to the stone, not to the output texel
                    // lattice. Bounded, softly edged grains keep their position and
                    // physical footprint when this tile is generated at another size.
                    const int grainsU = 43, grainsV = 47;
                    float gu = u * grainsU, gv = v * grainsV;
                    int cellU = (int)gu, cellV = (int)gv;
                    float mineral = Hash01(cellU, cellV, sGrain + 211);
                    float pit = 0f, quartz = 0f;
                    if (mineral < 0.36f || mineral > 0.74f)
                    {
                        float dx = gu - cellU - (0.32f + 0.36f * Hash01(cellU, cellV, sGrain + 213));
                        float dy = gv - cellV - (0.30f + 0.40f * Hash01(cellU, cellV, sGrain + 215));
                        // The largest footprint stays inside its cell, including on the tile seam.
                        float cross = dy + dx * (mineral - 0.5f) * 0.64f;
                        float radiusSq = dx * dx * 12f + cross * cross * 28f;
                        float coverage = 1f - SmoothStep(0.20f, 1f, radiusSq);
                        if (mineral < 0.36f) pit = coverage; else quartz = coverage;
                        color = mineral < 0.36f
                            ? Vector3.Lerp(color, colShadow, coverage * 0.34f)
                            : Vector3.Lerp(color, colHighlight, coverage * 0.30f);
                    }

                    if (surface != null)
                    {
                        float runoff = FbmTileable(u, v, 19, 3, 2, sWarp + 97);
                        float porous = SmoothStep(0.32f, 0.74f, fineVar);
                        float bead = SmoothStep(0.35f, 0.66f, runoff);
                        float wetness = Math.Clamp(0.06f + bead * 0.57f + mortarMask * 0.29f
                            + crackMask * 0.31f + reliefCarve * 1.3f - mossMask * 0.30f, 0f, 1f);
                        float roughness = Math.Clamp(0.43f + 0.29f * porous + mossMask * 0.44f
                            + mortarMask * 0.17f - wetness * 0.26f, 0.18f, 0.96f);
                        // Soft joint shoulders and recessed carvings read as geometry
                        // in the existing view-dependent wet shader, not painted lines.
                        float lip = SmoothStep(hSeamHalf * 0.9f, hSeamHalf + 0.10f, distEdgeV)
                            * SmoothStep(vSeamHalf * 0.9f, vSeamHalf + 0.08f, distEdgeU);
                        float height = fineVar * 0.14f + macroVar * 0.15f + lip * 0.074f
                            - mortarMask * 0.22f - crackMask * 0.095f - reliefCarve;
                        if (ChiseledMasonry)
                        {
                            // Fragmented spall stays matte under rain; small grooves
                            // retain moisture. Both use the exact masks of the albedo.
                            height -= 0.081f * spall + 0.036f * toolMarks;
                            wetness = Math.Clamp(wetness - 0.15f * spall + 0.14f * toolMarks, 0f, 1f);
                            roughness = Math.Clamp(roughness + 0.21f * spall + 0.08f * toolMarks, 0.18f, 0.96f);
                        }
                        // Use the albedo's existing mineral footprints rather than a
                        // second noise field. Pits recess and retain water; harder
                        // quartz stands proud, sheds it, and has a smoother face.
                        if (pit > 0f || quartz > 0f)
                        {
                            height += 0.027f * quartz - 0.040f * pit;
                            roughness = Math.Clamp(roughness + 0.12f * pit - 0.17f * quartz, 0.18f, 0.96f);
                            wetness = Math.Clamp(wetness + 0.18f * pit - 0.11f * quartz, 0f, 1f);
                        }
                        surface[rowOffset + x] = new Vector3(height, roughness, wetness);
                    }
                    pixels[rowOffset + x] = ToColor(color);
                }
            }

            return pixels;
        }

        private static Color[] GenerateTempleSurfacePixels(int size, int seed)
        {
            var shape = new Vector3[size * size];
            GenerateTempleStonePixels(size, seed, shape);
            var pixels = new Color[shape.Length];
            for (int y = 0; y < size; y++)
            {
                int north = ((y + size - 1) % size) * size;
                int south = ((y + 1) % size) * size;
                int row = y * size;
                for (int x = 0; x < size; x++)
                {
                    int index = row + x;
                    float dx = shape[row + (x + 1) % size].X - shape[row + (x + size - 1) % size].X;
                    float dy = shape[south + x].X - shape[north + x].X;
                    float sx = dx * (size * 0.046f), sy = dy * (size * 0.046f);
                    float scale = 0.5f / MathF.Sqrt(1f + sx * sx + sy * sy);
                    pixels[index] = new Color(0.5f + sx * scale, 0.5f + sy * scale,
                        shape[index].Y, shape[index].Z);
                }
            }
            return pixels;
        }

        private static Color[] GenerateMossAndGravelPixels(int size, int seed)
        {
            var pixels = new Color[size * size];
            float invSize = 1f / size;
            var earth = new Vector3(0.59f, 0.54f, 0.47f);
            var grit = new Vector3(0.94f, 0.91f, 0.85f);
            var contact = new Vector3(0.42f, 0.36f, 0.30f);
            var quartz = new Vector3(0.78f, 0.71f, 0.61f);

            for (int y = 0; y < size; y++)
            {
                float v = y * invSize;
                for (int x = 0; x < size; x++)
                {
                    float u = x * invSize;
                    float aggregation = FbmTileable(u, v, 9, 11, 3, seed + 137);
                    float pores = FbmTileable(u, v, 53, 47, 2, seed + 193);
                    float fineSand = Hash01(x, y, seed + 271);
                    float detail = (aggregation - 0.5f) * 0.115f + (pores - 0.5f) * 0.16f
                        + (fineSand - 0.5f) * 0.076f;
                    Vector3 color = earth + grit * detail;
                    float gravelPatch = 0.21f + SmoothStep(0.29f, 0.78f, aggregation) * 0.44f;
                    ApplyPebbleLayer(u, v, 13, 15, seed + 379, 0.24f, gravelPatch * 0.63f,
                        new Vector3(0.58f, 0.55f, 0.50f), new Vector3(0.70f, 0.62f, 0.52f), contact, quartz, ref color);
                    ApplyPebbleLayer(u, v, 32, 36, seed + 553, 0.28f, gravelPatch,
                        new Vector3(0.64f, 0.59f, 0.52f), new Vector3(0.71f, 0.64f, 0.54f), contact, quartz, ref color);
                    pixels[y * size + x] = ToColor(color);
                }
            }

            return pixels;
        }

        internal static float LoamPatch(float worldX, float worldZ)
        {
            const int lattice = 256;
            const float inverseWorldSpan = 0.22f / lattice;
            return FbmTileable(worldX * inverseWorldSpan, worldZ * inverseWorldSpan, lattice, lattice, 3, 61741);
        }

        private static void ApplyPebbleLayer(
            float u,
            float v,
            int gridX,
            int gridY,
            int seed,
            float maxRadius,
            float visibility,
            Vector3 colCool,
            Vector3 colWarm,
            Vector3 colAo,
            Vector3 colRim,
            ref Vector3 color)
        {
            if (visibility <= 0.01f)
            {
                return;
            }

            float gx = u * gridX;
            float gy = v * gridY;
            int ix = (int)MathF.Floor(gx);
            int iy = (int)MathF.Floor(gy);
            float fx = gx - ix;
            float fy = gy - iy;

            float bestDist = 10f;
            float bestRadius = 0.1f;
            float bestId = 0f;
            float bestDx = 0f;
            float bestDy = 0f;

            // A center is inset at least .18 in each cell, and the Y
            // distance is scaled by at least .72. Reject only neighbors
            // beyond the *largest* possible influence radius, not a cell's
            // own radius: a nearer small pebble may hide a larger one.
            // Slack covers float rounding at wrapped cell boundaries.
            float reach = maxRadius * 1.48f;
            int left = fx + .17f <= reach ? -1 : 0;
            int right = 1.17f - fx <= reach ? 1 : 0;
            int top = (fy + .17f) * .71f <= reach ? -1 : 0;
            int bottom = (1.17f - fy) * .71f <= reach ? 1 : 0;
            for (int oy = top; oy <= bottom; oy++)
            {
                int cy = PositiveMod(iy + oy, gridY);
                for (int ox = left; ox <= right; ox++)
                {
                    int cx = PositiveMod(ix + ox, gridX);

                    // Skip ~42% of cells so pebbles appear naturally clustered rather than uniform
                    float spawn = Hash01(cx, cy, seed);
                    if (spawn < 0.42f)
                    {
                        continue;
                    }

                    float px = ox + 0.18f + Hash01(cx, cy, seed + 19) * 0.64f;
                    float py = oy + 0.18f + Hash01(cx, cy, seed + 37) * 0.64f;
                    float dx = fx - px;
                    float dy = fy - py;

                    // Elliptical pebble aspect ratio
                    float squash = 0.72f + Hash01(cx, cy, seed + 59) * 0.56f;
                    float dist = MathF.Sqrt(dx * dx + (dy * squash) * (dy * squash));
                    float rad = maxRadius * (0.48f + Hash01(cx, cy, seed + 83) * 0.52f);

                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        bestRadius = rad;
                        bestId = spawn;
                        bestDx = dx;
                        bestDy = dy;
                    }
                }
            }

            if (bestDist > bestRadius * 1.48f)
            {
                return;
            }

            // Ground contact shadow offset toward lower-right (opposite upper-left sunset)
            float shadowDist = MathF.Sqrt((bestDx - bestRadius * 0.22f) * (bestDx - bestRadius * 0.22f) +
                                          (bestDy - bestRadius * 0.25f) * (bestDy - bestRadius * 0.25f));
            float aoMask = (1f - SmoothStep(bestRadius * 0.75f, bestRadius * 1.32f, shadowDist)) * visibility;
            color = Vector3.Lerp(color, colAo, aoMask * 0.45f);

            // Pebble body with spherical twilight shading
            float bodyMask = (1f - SmoothStep(bestRadius * 0.78f, bestRadius * 1.04f, bestDist)) * visibility;
            if (bodyMask > 0.001f)
            {
                Vector3 pebbleCol = Vector3.Lerp(colCool, colWarm, (bestId - 0.42f) / 0.58f);
                float ndotl = Math.Clamp((-bestDx * 0.72f - bestDy * 0.72f) / MathF.Max(bestRadius, 0.001f), -1f, 1f);
                pebbleCol = Vector3.Lerp(pebbleCol * 0.68f, colRim, SmoothStep(-0.35f, 0.85f, ndotl) * 0.52f);
                color = Vector3.Lerp(color, pebbleCol, bodyMask);
            }
        }

        private static float FbmTileable(float u, float v, int periodX, int periodY, int octaves, int seed)
        {
            float sum = 0f;
            float amp = 0.5f;
            float norm = 0f;
            int px = periodX;
            int py = periodY;

            for (int i = 0; i < octaves; i++)
            {
                sum += ValueNoiseTileable(u, v, px, py, unchecked(seed + i * 1013)) * amp;
                norm += amp;
                amp *= 0.5f;
                px <<= 1;
                py <<= 1;
            }

            return norm > 0f ? sum / norm : 0f;
        }

        private static float RidgedTileable(float u, float v, int periodX, int periodY, int octaves, int seed)
        {
            float sum = 0f;
            float amp = 0.55f;
            float norm = 0f;
            int px = periodX;
            int py = periodY;

            for (int i = 0; i < octaves; i++)
            {
                float n = ValueNoiseTileable(u, v, px, py, unchecked(seed + i * 2029));
                float r = 1f - MathF.Abs(2f * n - 1f);
                r *= r;
                sum += r * amp;
                norm += amp;
                amp *= 0.45f;
                px <<= 1;
                py <<= 1;
            }

            return norm > 0f ? sum / norm : 0f;
        }

        private static float ValueNoiseTileable(float u, float v, int periodX, int periodY, int seed)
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

            float n00 = Hash01(x0, y0, seed);
            float n10 = Hash01(x1, y0, seed);
            float n01 = Hash01(x0, y1, seed);
            float n11 = Hash01(x1, y1, seed);

            float nx0 = n00 + (n10 - n00) * sx;
            float nx1 = n01 + (n11 - n01) * sx;
            return nx0 + (nx1 - nx0) * sy;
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
            return r >= 1f ? 0f : r;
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

        private static Color ToColor(Vector3 rgb)
        {
            byte r = (byte)Math.Clamp((int)(rgb.X * 255f + 0.5f), 0, 255);
            byte g = (byte)Math.Clamp((int)(rgb.Y * 255f + 0.5f), 0, 255);
            byte b = (byte)Math.Clamp((int)(rgb.Z * 255f + 0.5f), 0, 255);
            return new Color(r, g, b, (byte)255);
        }

        private enum MaterialType : byte
        {
            TempleStone = 1,
            MossAndGravel = 2,
            TempleSurface = 3
        }

        private readonly struct CacheKey : IEquatable<CacheKey>
        {
            private readonly MaterialType _type;
            private readonly int _size;
            private readonly int _seed;

            public CacheKey(MaterialType type, int size, int seed)
            {
                _type = type;
                _size = size;
                _seed = seed;
            }

            public bool Equals(CacheKey other)
            {
                return _type == other._type && _size == other._size && _seed == other._seed;
            }

            public override bool Equals(object obj)
            {
                return obj is CacheKey other && Equals(other);
            }

            public override int GetHashCode()
            {
                return HashCode.Combine((int)_type, _size, _seed);
            }
        }
    }
}
