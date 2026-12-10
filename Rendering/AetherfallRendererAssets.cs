using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.World;

namespace AetherfallFPS.Rendering
{
    /// <summary>
    /// 36-byte vertex format supporting BasicEffect with Lighting + VertexColor + Texture + Fog
    /// simultaneously on Android ARM64 / FNA OpenGL ES 3.2.
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct VertexPositionNormalColorTexture : IVertexType
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Color Color;
        public Vector2 TextureCoordinate;

        public static readonly VertexDeclaration StaticDeclaration = new(
            new VertexElement(0, VertexElementFormat.Vector3, VertexElementUsage.Position, 0),
            new VertexElement(12, VertexElementFormat.Vector3, VertexElementUsage.Normal, 0),
            new VertexElement(24, VertexElementFormat.Color, VertexElementUsage.Color, 0),
            new VertexElement(28, VertexElementFormat.Vector2, VertexElementUsage.TextureCoordinate, 0)
        );

        public VertexDeclaration VertexDeclaration => StaticDeclaration;

        public VertexPositionNormalColorTexture(Vector3 position, Vector3 normal, Color color, Vector2 texCoord)
        {
            Position = position;
            Normal = normal;
            Color = color;
            TextureCoordinate = texCoord;
        }
    }

    /// <summary>
    /// Holds shared twilight lighting constants and runtime CPU-generated procedural 256x256 tileable textures
    /// so M1/M2 require zero external texture content pipeline dependencies on tMLMobile Android.
    /// </summary>
    public sealed class AetherfallRendererAssets : IDisposable
    {
        private const int ProceduralTextureSize = 256;
        private const int SandstoneSeed = 104729;
        private const int TempleStoneSeed = 224737;
        private const int MossAndGravelSeed = 350377;

        /// <summary>
        /// Unit vector pointing FROM the world TOWARD the low golden twilight sun in the WNW canyon gap.
        /// Shared by TwilightSkyRenderer, CanyonTerrain shadow baking, and BasicEffect directional lights.
        /// </summary>
        public static readonly Vector3 ToSunDirection = Vector3.Normalize(new Vector3(-0.46f, 0.27f, -0.85f));

        /// <summary>
        /// Direction light rays travel (for XNA/FNA BasicEffect.DirectionalLight0.Direction).
        /// </summary>
        public static readonly Vector3 SunLightTravelDirection = -ToSunDirection;

        public static readonly Color TwilightFogColorRgb = new(78, 56, 78);
        public static readonly Vector3 TwilightFogColorVec = new(78f / 255f, 56f / 255f, 78f / 255f);

        private RuntimeMaterialFactory _materialFactory;
        private RuntimeStoneAndGroundMaterials _stoneGroundMaterials;
        private RuntimeWaterAndCloudAnimator _dynamicMaterialAnimator;

        private bool _ownsWaterSurfaceTexture;
        private bool _ownsTerrainDetailTexture;
        private bool _ownsStoneRuinTexture;
        private bool _ownsMossAndGravelTexture;

        public Texture2D WhitePixel { get; private set; }
        public Texture2D LensFalloff { get; private set; }
        public Texture2D TerrainDetailTexture { get; private set; }
        public Texture2D WaterSurfaceTexture { get; private set; }
        public Texture2D StoneRuinTexture { get; private set; }
        public Texture2D MossAndGravelTexture { get; private set; }

        internal Texture2D StoneSurface(bool masonry) => masonry
            ? _stoneGroundMaterials?.GetTempleSurface(ProceduralTextureSize, TempleStoneSeed)
            : _materialFactory?.GetSandstoneSurface(ProceduralTextureSize, SandstoneSeed);

        public Texture2D CloudRuntimeTexture
        {
            get
            {
                RuntimeWaterAndCloudAnimator animator = _dynamicMaterialAnimator;
                if (animator == null || animator.IsDisposed)
                    return null;

                Texture2D cloud = animator.CloudTexture;
                return (cloud != null && !cloud.IsDisposed) ? cloud : null;
            }
        }

        public void Build(GraphicsDevice gd)
        {
            if (gd == null)
                throw new ArgumentNullException(nameof(gd));

            Dispose();

            try
            {
                WhitePixel = new Texture2D(gd, 1, 1, false, SurfaceFormat.Color);
                WhitePixel.SetData(new[] { Color.White });
                LensFalloff = new Texture2D(gd, 128, 128);
                LensFalloff.SetData(CreateLensFalloffPixels(LensFalloff.Width));

                bool dynamicMaterialsActive = false;
                try
                {
                    _dynamicMaterialAnimator = new RuntimeWaterAndCloudAnimator(gd, 2);
                    Texture2D dynamicWater = _dynamicMaterialAnimator.WaterTexture;
                    if (dynamicWater == null || dynamicWater.IsDisposed)
                        throw new InvalidOperationException("RuntimeWaterAndCloudAnimator returned an invalid water texture.");

                    WaterSurfaceTexture = dynamicWater;
                    _ownsWaterSurfaceTexture = false;
                    dynamicMaterialsActive = true;
                }
                catch
                {
                    SafeDisposeFactory(ref _dynamicMaterialAnimator);
                    WaterSurfaceTexture = CreateWaterSurfaceTexture(gd, ProceduralTextureSize);
                    _ownsWaterSurfaceTexture = true;
                }

                try
                {
                    _materialFactory = new RuntimeMaterialFactory(gd);
                    Texture2D sandstone = _materialFactory.GetSandstone(ProceduralTextureSize, SandstoneSeed);
                    if (sandstone == null || sandstone.IsDisposed)
                        throw new InvalidOperationException("RuntimeMaterialFactory returned an invalid sandstone texture.");

                    TerrainDetailTexture = sandstone;
                    _ownsTerrainDetailTexture = false;
                }
                catch
                {
                    SafeDisposeFactory(ref _materialFactory);
                    TerrainDetailTexture = CreateTerrainDetailTexture(gd, ProceduralTextureSize);
                    _ownsTerrainDetailTexture = true;
                }

                bool stoneFactoryReady = false;
                try
                {
                    _stoneGroundMaterials = new RuntimeStoneAndGroundMaterials(gd);
                    stoneFactoryReady = true;
                }
                catch
                {
                    SafeDisposeFactory(ref _stoneGroundMaterials);
                }

                if (stoneFactoryReady)
                {
                    try
                    {
                        Texture2D templeStone = _stoneGroundMaterials.GetTempleStone(ProceduralTextureSize, TempleStoneSeed);
                        if (templeStone == null || templeStone.IsDisposed)
                            throw new InvalidOperationException("RuntimeStoneAndGroundMaterials returned an invalid temple stone texture.");

                        StoneRuinTexture = templeStone;
                        _ownsStoneRuinTexture = false;
                    }
                    catch
                    {
                        StoneRuinTexture = CreateStoneRuinTexture(gd, ProceduralTextureSize);
                        _ownsStoneRuinTexture = true;
                    }

                    try
                    {
                        Texture2D mossAndGravel = _stoneGroundMaterials.GetMossAndGravel(ProceduralTextureSize, MossAndGravelSeed);
                        if (mossAndGravel == null || mossAndGravel.IsDisposed)
                            throw new InvalidOperationException("RuntimeStoneAndGroundMaterials returned an invalid moss and gravel texture.");

                        MossAndGravelTexture = mossAndGravel;
                        _ownsMossAndGravelTexture = false;
                    }
                    catch
                    {
                        MossAndGravelTexture = TerrainDetailTexture;
                        _ownsMossAndGravelTexture = false;
                    }

                    if (_stoneGroundMaterials != null && _stoneGroundMaterials.CachedCount == 0)
                    {
                        SafeDisposeFactory(ref _stoneGroundMaterials);
                    }
                }
                else
                {
                    StoneRuinTexture = CreateStoneRuinTexture(gd, ProceduralTextureSize);
                    _ownsStoneRuinTexture = true;
                    MossAndGravelTexture = TerrainDetailTexture;
                    _ownsMossAndGravelTexture = false;
                }

                global::AetherfallFPS.AetherfallFPS.LogDiag($"RuntimeMaterials M2: sandstoneCached={_materialFactory?.CachedTextureCount ?? 0}, stoneGroundCached={_stoneGroundMaterials?.CachedCount ?? 0}, terrainFallback={_ownsTerrainDetailTexture}, stoneFallback={_ownsStoneRuinTexture}, mossFallback={_ownsMossAndGravelTexture}");
                global::AetherfallFPS.AetherfallFPS.LogDiag(dynamicMaterialsActive
                    ? $"RuntimeDynamicMaterials: active=True, size={_dynamicMaterialAnimator.TextureSize}, tier={_dynamicMaterialAnimator.ActiveQualityTier}, cloudReady={CloudRuntimeTexture != null}"
                    : "RuntimeDynamicMaterials: active=False, fallback=True");
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>
        /// Must be called on the OpenGL/FNA main thread before 3D world passes.
        /// Updates dynamic water/cloud textures in-place on a staggered low-frequency schedule without recreating GPU textures.
        /// </summary>
        public void UpdateDynamicMaterials(float totalSeconds, int qualityTier)
        {
            RuntimeWaterAndCloudAnimator animator = _dynamicMaterialAnimator;
            if (animator == null || animator.IsDisposed)
                return;

            animator.SetRefreshQualityTier(qualityTier);
            animator.Update(totalSeconds);
        }

        public static BasicEffect CreateLitWorldEffect(GraphicsDevice gd, Texture2D texture, bool textured)
        {
            var effect = new BasicEffect(gd)
            {
                VertexColorEnabled = true,
                TextureEnabled = textured && texture != null,
                Texture = textured ? texture : null,
                LightingEnabled = true,
                PreferPerPixelLighting = false,
                AmbientLightColor = new Vector3(0.40f, 0.34f, 0.44f),
                FogEnabled = true,
                FogColor = TwilightFogColorVec,
                FogStart = 58f,
                FogEnd = 225f
            };

            // Key light: warm golden sunset raking across canyon cliffs, trees, and temple stone
            effect.DirectionalLight0.Enabled = true;
            effect.DirectionalLight0.Direction = SunLightTravelDirection;
            effect.DirectionalLight0.DiffuseColor = new Vector3(1.08f, 0.78f, 0.50f);
            effect.DirectionalLight0.SpecularColor = new Vector3(0.18f, 0.12f, 0.08f);

            // Fill light: cool indigo-violet zenith sky bounce into shadow faces
            effect.DirectionalLight1.Enabled = true;
            effect.DirectionalLight1.Direction = Vector3.Normalize(new Vector3(0.42f, -0.78f, 0.46f));
            effect.DirectionalLight1.DiffuseColor = new Vector3(0.28f, 0.34f, 0.50f);
            effect.DirectionalLight1.SpecularColor = Vector3.Zero;

            // Subtle warm horizon rim from the canyon floor bounce
            effect.DirectionalLight2.Enabled = true;
            effect.DirectionalLight2.Direction = Vector3.Normalize(new Vector3(0.15f, 0.55f, 0.82f));
            effect.DirectionalLight2.DiffuseColor = new Vector3(0.16f, 0.12f, 0.10f);
            effect.DirectionalLight2.SpecularColor = Vector3.Zero;

            return effect;
        }

        private static Color[] CreateLensFalloffPixels(int size)
        {
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float v = 2f * (y + 0.5f) / size - 1f;
                for (int x = 0; x < size; x++)
                {
                    float u = 2f * (x + 0.5f) / size - 1f;
                    float radius = MathF.Sqrt(u * u * 0.70f + v * v * 0.92f);
                    float t = Math.Clamp((radius - 0.48f) / 0.76f, 0f, 1f);
                    float alpha = t * t * (3f - 2f * t);
                    pixels[y * size + x] = new Color(alpha, alpha, alpha, alpha);
                }
            }
            return pixels;
        }

        private static Texture2D CreateTerrainDetailTexture(GraphicsDevice gd, int size)
        {
            var tex = new Texture2D(gd, size, size, false, SurfaceFormat.Color);
            var pixels = new Color[size * size];

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;

                    // Tileable multi-octave sandstone strata + granular rock noise centered near bright neutral (~0.92)
                    float strata = MathF.Sin(v * MathF.Tau * 6f + MathF.Sin(u * MathF.Tau * 2f) * 0.45f) * 0.5f + 0.5f;
                    float fineStrata = MathF.Sin(v * MathF.Tau * 18f + MathF.Cos(u * MathF.Tau * 4f) * 0.6f) * 0.5f + 0.5f;
                    float n1 = TileValueNoise(u, v, 8, 17);
                    float n2 = TileValueNoise(u, v, 24, 53);
                    float n3 = TileValueNoise(u, v, 64, 131);

                    float lum = 0.78f + strata * 0.11f + fineStrata * 0.05f + (n1 - 0.5f) * 0.16f + (n2 - 0.5f) * 0.13f + (n3 - 0.5f) * 0.10f;
                    float crack = (n2 < 0.18f && fineStrata < 0.28f) ? -0.11f : 0f;

                    float r = Math.Clamp(lum + crack + (strata - 0.5f) * 0.04f, 0.58f, 1.0f);
                    float g = Math.Clamp(lum + crack, 0.56f, 1.0f);
                    float b = Math.Clamp(lum + crack - (strata - 0.5f) * 0.03f, 0.54f, 1.0f);

                    pixels[y * size + x] = new Color(r, g, b, 1f);
                }
            }

            tex.SetData(pixels);
            return tex;
        }

        private static Texture2D CreateWaterSurfaceTexture(GraphicsDevice gd, int size)
        {
            var tex = new Texture2D(gd, size, size, false, SurfaceFormat.Color);
            var pixels = new Color[size * size];

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;

                    float w1 = MathF.Sin(u * MathF.Tau * 5f + v * MathF.Tau * 3f);
                    float w2 = MathF.Cos(u * MathF.Tau * 3f - v * MathF.Tau * 7f + 0.9f);
                    float w3 = MathF.Sin((u + v) * MathF.Tau * 11f) * 0.4f;
                    float ridge = MathF.Abs(w1 * 0.45f + w2 * 0.45f + w3 * 0.25f);
                    float caustic = MathF.Pow(1f - Math.Clamp(ridge, 0f, 1f), 2.4f);

                    float sparkle = TileValueNoise(u, v, 32, 97);
                    float baseR = 0.72f + caustic * 0.28f + (sparkle - 0.5f) * 0.06f;
                    float baseG = 0.84f + caustic * 0.18f + (sparkle - 0.5f) * 0.05f;
                    float baseB = 0.88f + caustic * 0.14f;

                    pixels[y * size + x] = new Color(
                        Math.Clamp(baseR, 0.5f, 1f),
                        Math.Clamp(baseG, 0.65f, 1f),
                        Math.Clamp(baseB, 0.72f, 1f),
                        1f);
                }
            }

            tex.SetData(pixels);
            return tex;
        }

        private static Texture2D CreateStoneRuinTexture(GraphicsDevice gd, int size)
        {
            var tex = new Texture2D(gd, size, size, false, SurfaceFormat.Color);
            var pixels = new Color[size * size];

            for (int y = 0; y < size; y++)
            {
                float v = (float)y / size;
                int row = (int)(v * 4f);
                float rowLocalV = (v * 4f) - row;

                for (int x = 0; x < size; x++)
                {
                    float u = (float)x / size;
                    float shiftedU = (u + (row % 2) * 0.25f) % 1f;
                    float colLocalU = (shiftedU * 2f) % 1f;

                    bool mortarH = rowLocalV < 0.045f || rowLocalV > 0.955f;
                    bool mortarV = colLocalU < 0.03f || colLocalU > 0.97f;

                    float n1 = TileValueNoise(u, v, 16, 41);
                    float n2 = TileValueNoise(u, v, 48, 89);
                    float stone = 0.84f + (n1 - 0.5f) * 0.16f + (n2 - 0.5f) * 0.10f;

                    if (mortarH || mortarV)
                        stone *= 0.66f;

                    // Subtle carved bevel highlight along top edge of each block
                    if (rowLocalV >= 0.045f && rowLocalV < 0.09f)
                        stone = Math.Min(1f, stone + 0.08f);

                    // Faint teal-gold weathered patina in select crevices
                    float mossTint = (mortarH && n1 > 0.58f) ? 0.08f : 0f;
                    pixels[y * size + x] = new Color(
                        Math.Clamp(stone - mossTint * 0.5f, 0.45f, 1f),
                        Math.Clamp(stone + mossTint * 0.2f, 0.46f, 1f),
                        Math.Clamp(stone + mossTint * 0.4f, 0.48f, 1f),
                        1f);
                }
            }

            tex.SetData(pixels);
            return tex;
        }

        private static float TileValueNoise(float u, float v, int freq, int seed)
        {
            float fx = u * freq;
            float fy = v * freq;
            int x0 = ((int)MathF.Floor(fx)) % freq;
            int y0 = ((int)MathF.Floor(fy)) % freq;
            if (x0 < 0) x0 += freq;
            if (y0 < 0) y0 += freq;

            int x1 = (x0 + 1) % freq;
            int y1 = (y0 + 1) % freq;

            float tx = fx - MathF.Floor(fx);
            float ty = fy - MathF.Floor(fy);
            tx = tx * tx * (3f - 2f * tx);
            ty = ty * ty * (3f - 2f * ty);

            float v00 = Hash2D(x0, y0, seed);
            float v10 = Hash2D(x1, y0, seed);
            float v01 = Hash2D(x0, y1, seed);
            float v11 = Hash2D(x1, y1, seed);

            float a = MathHelper.Lerp(v00, v10, tx);
            float b = MathHelper.Lerp(v01, v11, tx);
            return MathHelper.Lerp(a, b, ty);
        }

        private static float Hash2D(int x, int y, int seed)
        {
            unchecked
            {
                uint h = (uint)(x * 374761393 + y * 668265263 + seed * 1442695041);
                h = (h ^ (h >> 13)) * 1274126177u;
                h ^= h >> 16;
                return (h & 0x00FFFFFFu) / 16777215f;
            }
        }

        private static void SafeDisposeTexture(Texture2D texture)
        {
            if (texture == null || texture.IsDisposed)
                return;

            try
            {
                texture.Dispose();
            }
            catch
            {
                // Ignore teardown errors during context-loss cleanup or deferred unload.
            }
        }

        private static void SafeDisposeFactory<T>(ref T factory) where T : class, IDisposable
        {
            T instance = factory;
            factory = null;
            if (instance == null)
                return;

            try
            {
                instance.Dispose();
            }
            catch
            {
                // Ignore teardown errors during fallback or context-loss cleanup.
            }
        }

        public void Dispose()
        {
            Texture2D whitePixel = WhitePixel;
            Texture2D lensFalloff = LensFalloff;
            Texture2D waterTexture = _ownsWaterSurfaceTexture ? WaterSurfaceTexture : null;
            Texture2D terrainTexture = _ownsTerrainDetailTexture ? TerrainDetailTexture : null;
            Texture2D stoneTexture = _ownsStoneRuinTexture ? StoneRuinTexture : null;
            Texture2D mossTexture = _ownsMossAndGravelTexture ? MossAndGravelTexture : null;

            WhitePixel = null;
            LensFalloff = null;
            WaterSurfaceTexture = null;
            TerrainDetailTexture = null;
            StoneRuinTexture = null;
            MossAndGravelTexture = null;

            _ownsWaterSurfaceTexture = false;
            _ownsTerrainDetailTexture = false;
            _ownsStoneRuinTexture = false;
            _ownsMossAndGravelTexture = false;

            SafeDisposeTexture(whitePixel);
            SafeDisposeTexture(lensFalloff);
            SafeDisposeTexture(waterTexture);
            SafeDisposeTexture(terrainTexture);
            SafeDisposeTexture(stoneTexture);
            SafeDisposeTexture(mossTexture);

            SafeDisposeFactory(ref _dynamicMaterialAnimator);
            SafeDisposeFactory(ref _materialFactory);
            SafeDisposeFactory(ref _stoneGroundMaterials);
        }
    }

    /// <summary>
    /// Reusable geometry batch builder producing static VertexBuffer/IndexBuffer meshes
    /// with automatic XNA/FNA clockwise front-face winding validation.
    /// </summary>
    public sealed class MeshBuilder
    {
        private readonly List<VertexPositionNormalColorTexture> _verts = new(1024);
        private readonly List<int> _indices = new(2048);

        public int VertexCount => _verts.Count;
        public int PrimitiveCount => _indices.Count / 3;

        // Reserve known append counts without adding vertices, clearing previous
        // batches, or shrinking storage already reused by a builder.
        internal void ReserveAdditional(int vertexCount, int indexCount)
        {
            _verts.EnsureCapacity(checked(_verts.Count + vertexCount));
            _indices.EnsureCapacity(checked(_indices.Count + indexCount));
        }

        // Runs only while baking the static forest, not on the draw path.
        internal BoundingBox BoundsSince(int firstVertex)
        {
            var min = _verts[firstVertex].Position;
            var max = min;
            for (int i = firstVertex + 1; i < _verts.Count; ++i)
            {
                min = Vector3.Min(min, _verts[i].Position);
                max = Vector3.Max(max, _verts[i].Position);
            }
            return new BoundingBox(min - new Vector3(0.08f), max + new Vector3(0.08f));
        }

        // Contiguous blocks in the actual index stream, not a model-space estimate.
        // Cached before uploading write-only buffers; no readbacks during rendering.
        internal BoundingBox[] IndexedBlockBounds(int triangles)
        {
            int stride = checked(triangles * 3);
            var boxes = new BoundingBox[(_indices.Count + stride - 1) / stride];
            Vector3 pad = new(0.08f);
            for (int b = 0; b < boxes.Length; b++)
            {
                int first = b * stride, end = Math.Min(first + stride, _indices.Count);
                Vector3 lo = _verts[_indices[first]].Position, hi = lo;
                for (int i = first + 1; i < end; i++)
                {
                    Vector3 p = _verts[_indices[i]].Position;
                    lo = Vector3.Min(lo, p);
                    hi = Vector3.Max(hi, p);
                }
                boxes[b] = new BoundingBox(lo - pad, hi + pad);
            }
            return boxes;
        }

        internal void CastShadows(CanyonSunShadow shadow)
        {
            for (int i = 0; i < _indices.Count; i += 3)
                shadow.AddTriangle(_verts[_indices[i]].Position, _verts[_indices[i + 1]].Position, _verts[_indices[i + 2]].Position);
        }

        internal void CollectLampCasters(CanyonLampOcclusion occlusion)
        {
            for (int i = 0; i < _indices.Count; i += 3)
                occlusion.AddTriangle(_verts[_indices[i]].Position, _verts[_indices[i + 1]].Position, _verts[_indices[i + 2]].Position);
        }

        internal void CollectLampReceivers(CanyonLampOcclusion occlusion,
            Action<VertexPositionNormalColorTexture, VertexPositionNormalColorTexture, VertexPositionNormalColorTexture> add)
        {
            for (int i = 0; i < _indices.Count; i += 3)
            {
                var a = _verts[_indices[i]];
                var b = _verts[_indices[i + 1]];
                var c = _verts[_indices[i + 2]];
                if (occlusion.Overlaps(a.Position, b.Position, c.Position))
                    add(a, b, c);
            }
        }

        internal void ReceiveShadows(CanyonSunShadow shadow)
        {
            for (int i = 0; i < _verts.Count; i++)
            {
                VertexPositionNormalColorTexture vertex = _verts[i];
                vertex.Color = shadow.Shade(vertex);
                _verts[i] = vertex;
            }
        }

        public void Clear()
        {
            _verts.Clear();
            _indices.Clear();
        }

        public void AddTriangle(
            Vector3 p0, Vector3 p1, Vector3 p2,
            Vector3 outwardNormal,
            Color c0, Color c1, Color c2,
            Vector2 uv0, Vector2 uv1, Vector2 uv2)
        {
            Vector3 n = outwardNormal.LengthSquared() > 1e-6f
                ? Vector3.Normalize(outwardNormal)
                : Vector3.Up;

            AddTriangle(new VertexPositionNormalColorTexture(p0, n, c0, uv0),
                new VertexPositionNormalColorTexture(p1, n, c1, uv1),
                new VertexPositionNormalColorTexture(p2, n, c2, uv2));
        }

        internal void AddTriangle(VertexPositionNormalColorTexture a, VertexPositionNormalColorTexture b,
            VertexPositionNormalColorTexture c)
        {
            Vector3 cross = Vector3.Cross(b.Position - a.Position, c.Position - a.Position);
            if (Vector3.Dot(cross, a.Normal + b.Normal + c.Normal) > 0f)
                (b, c) = (c, b);

            int baseIdx = _verts.Count;
            _verts.Add(a);
            _verts.Add(b);
            _verts.Add(c);

            _indices.Add(baseIdx);
            _indices.Add(baseIdx + 1);
            _indices.Add(baseIdx + 2);
        }

        public void AddQuad(
            Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
            Vector3 outwardNormal,
            Color color,
            float uvScaleU = 1f,
            float uvScaleV = 1f)
        {
            AddQuad(
                p0, p1, p2, p3,
                outwardNormal,
                color, color, color, color,
                new Vector2(0f, uvScaleV),
                new Vector2(uvScaleU, uvScaleV),
                new Vector2(uvScaleU, 0f),
                new Vector2(0f, 0f));
        }

        public void AddQuad(
            Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
            Vector3 outwardNormal,
            Color c0, Color c1, Color c2, Color c3,
            Vector2 uv0, Vector2 uv1, Vector2 uv2, Vector2 uv3)
        {
            AddTriangle(p0, p1, p2, outwardNormal, c0, c1, c2, uv0, uv1, uv2);
            AddTriangle(p0, p2, p3, outwardNormal, c0, c2, c3, uv0, uv2, uv3);
        }

        // Retain the single-normal-per-edge helper for existing callers.
        internal void AddNeedleQuad(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
            Vector3 outwardNormal, Vector3 startNormal, Vector3 endNormal, Color start, Color end, float u0, float u1)
            => AddNeedleQuad(p0, p1, p2, p3, outwardNormal, startNormal, endNormal, endNormal,
                startNormal, start, end, end, start, u0, u1);

        // Within a pine ribbon section both triangles share two identical UV/color
        // corners. Keep face winding independent of the four smooth shading normals.
        internal void AddNeedleQuad(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
            Vector3 outwardNormal, Vector3 n0, Vector3 n1, Vector3 n2, Vector3 n3,
            Color c0, Color c1, Color c2, Color c3, float u0, float u1)
        {
            Vector3 n = outwardNormal.LengthSquared() > 1e-6f
                ? Vector3.Normalize(outwardNormal) : Vector3.Up;
            int i = _verts.Count;
            _verts.Add(new VertexPositionNormalColorTexture(p0, n0, c0, new Vector2(u0, 0f)));
            _verts.Add(new VertexPositionNormalColorTexture(p1, n1, c1, new Vector2(u1, 0f)));
            _verts.Add(new VertexPositionNormalColorTexture(p2, n2, c2, new Vector2(u1, 1f)));
            _verts.Add(new VertexPositionNormalColorTexture(p3, n3, c3, new Vector2(u0, 1f)));

            // Preserve AddTriangle's per-triangle winding even on twisted sections.
            Vector3 normals = n + n + n;
            bool flip0 = Vector3.Dot(Vector3.Cross(p1 - p0, p2 - p0), normals) > 0f;
            bool flip1 = Vector3.Dot(Vector3.Cross(p2 - p0, p3 - p0), normals) > 0f;
            _indices.Add(i); _indices.Add(i + (flip0 ? 2 : 1)); _indices.Add(i + (flip0 ? 1 : 2));
            _indices.Add(i); _indices.Add(i + (flip1 ? 3 : 2)); _indices.Add(i + (flip1 ? 2 : 3));
        }

        // Flat-lit ground-cover strip. Keep the existing four indexed corners.
        internal void AddGroundCoverQuad(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
            Vector3 outwardNormal, Color baseColor, Color tipColor)
        {
            Vector3 n = outwardNormal.LengthSquared() > 1e-6f
                ? Vector3.Normalize(outwardNormal) : Vector3.Up;
            AddGroundCoverQuad(p0, p1, p2, p3, n, baseColor, tipColor, n, n);
        }

        // Smooth receiver normals can vary along a blade without affecting the
        // original triangle winding or duplicating either shared corner.
        internal void AddGroundCoverQuad(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3,
            Vector3 outwardNormal, Color baseColor, Color tipColor, Vector3 baseNormal, Vector3 tipNormal)
        {
            int i = _verts.Count;
            _verts.Add(new VertexPositionNormalColorTexture(p0, baseNormal, baseColor, Vector2.Zero));
            _verts.Add(new VertexPositionNormalColorTexture(p1, baseNormal, baseColor, Vector2.Zero));
            _verts.Add(new VertexPositionNormalColorTexture(p2, tipNormal, tipColor, Vector2.Zero));
            _verts.Add(new VertexPositionNormalColorTexture(p3, tipNormal, tipColor, Vector2.Zero));

            // Match AddTriangle's winding independently, including nonplanar strips.
            Vector3 normals = outwardNormal + outwardNormal + outwardNormal;
            bool flip0 = Vector3.Dot(Vector3.Cross(p1 - p0, p2 - p0), normals) > 0f;
            bool flip1 = Vector3.Dot(Vector3.Cross(p2 - p0, p3 - p0), normals) > 0f;
            _indices.Add(i); _indices.Add(i + (flip0 ? 2 : 1)); _indices.Add(i + (flip0 ? 1 : 2));
            _indices.Add(i); _indices.Add(i + (flip1 ? 3 : 2)); _indices.Add(i + (flip1 ? 2 : 3));
        }

        public void AddBox(Vector3 center, Vector3 size, float yawRad, Color bottomColor, Color topColor, float uvTile = 0.5f)
        {
            Vector3 half = size * 0.5f;
            Matrix rot = Matrix.CreateRotationY(yawRad);

            Vector3 Transform(float x, float y, float z) => center + Vector3.Transform(new Vector3(x, y, z), rot);
            Vector3 RotNorm(Vector3 n) => Vector3.Normalize(Vector3.TransformNormal(n, rot));

            Vector3 b00 = Transform(-half.X, -half.Y, -half.Z);
            Vector3 b10 = Transform(half.X, -half.Y, -half.Z);
            Vector3 b11 = Transform(half.X, -half.Y, half.Z);
            Vector3 b01 = Transform(-half.X, -half.Y, half.Z);

            Vector3 t00 = Transform(-half.X, half.Y, -half.Z);
            Vector3 t10 = Transform(half.X, half.Y, -half.Z);
            Vector3 t11 = Transform(half.X, half.Y, half.Z);
            Vector3 t01 = Transform(-half.X, half.Y, half.Z);

            float uX = MathF.Max(0.25f, size.X * uvTile);
            float uZ = MathF.Max(0.25f, size.Z * uvTile);
            float vY = MathF.Max(0.25f, size.Y * uvTile);

            // Top & Bottom
            AddQuad(t00, t10, t11, t01, RotNorm(Vector3.Up), topColor, uX, uZ);
            AddQuad(b00, b01, b11, b10, RotNorm(Vector3.Down), bottomColor, uX, uZ);

            // 4 Side faces with vertical AO gradient (bottomColor -> topColor)
            AddQuad(b01, b11, t11, t01, RotNorm(Vector3.Backward),
                bottomColor, bottomColor, topColor, topColor,
                new Vector2(0f, vY), new Vector2(uX, vY), new Vector2(uX, 0f), new Vector2(0f, 0f));

            AddQuad(b10, b00, t00, t10, RotNorm(Vector3.Forward),
                bottomColor, bottomColor, topColor, topColor,
                new Vector2(0f, vY), new Vector2(uX, vY), new Vector2(uX, 0f), new Vector2(0f, 0f));

            AddQuad(b11, b10, t10, t11, RotNorm(Vector3.Right),
                bottomColor, bottomColor, topColor, topColor,
                new Vector2(0f, vY), new Vector2(uZ, vY), new Vector2(uZ, 0f), new Vector2(0f, 0f));

            AddQuad(b00, b01, t01, t00, RotNorm(Vector3.Left),
                bottomColor, bottomColor, topColor, topColor,
                new Vector2(0f, vY), new Vector2(uZ, vY), new Vector2(uZ, 0f), new Vector2(0f, 0f));
        }

        // Preserve the CLR entry point used by already compiled 0.2.50 consumers.
        // Source callers that omit parameters still use the defaulted overload below.
        public void AddTaperedCylinder(
            Vector3 baseCenter,
            float bottomRadius,
            float topRadius,
            float height,
            int sides,
            Color bottomColor,
            Color topColor,
            bool capTop,
            float yawOffset,
            float uvScale,
            Vector2[] bakedRim,
            float capTilesPerMetre) =>
            AddTaperedCylinder(baseCenter, bottomRadius, topRadius, height, sides, bottomColor, topColor,
                capTop, yawOffset, uvScale, bakedRim, capTilesPerMetre, 0);

        public void AddTaperedCylinder(
            Vector3 baseCenter,
            float bottomRadius,
            float topRadius,
            float height,
            int sides,
            Color bottomColor,
            Color topColor,
            bool capTop = true,
            float yawOffset = 0f,
            float uvScale = 0.4f,
            Vector2[] bakedRim = null,
            float capTilesPerMetre = 0f,
            int sideUvRepeats = 0)
        {
            int segs = Math.Max(3, sides);
            Vector3 topCenter = baseCenter + new Vector3(0f, height, 0f);

            float sideRepeat = sideUvRepeats > 0 ? sideUvRepeats : MathF.Max(1f, bottomRadius * 4f * uvScale);

            for (int i = 0; i < segs; i++)
            {
                float a0 = yawOffset + (i / (float)segs) * MathF.Tau;
                float a1 = bakedRim != null && i + 1 == segs ? yawOffset : yawOffset + ((i + 1) / (float)segs) * MathF.Tau;

                float c0 = MathF.Cos(a0), s0 = MathF.Sin(a0);
                float c1 = MathF.Cos(a1), s1 = MathF.Sin(a1);

                Vector3 pB0 = baseCenter + new Vector3(c0 * bottomRadius, 0f, s0 * bottomRadius);
                Vector3 pB1 = baseCenter + new Vector3(c1 * bottomRadius, 0f, s1 * bottomRadius);
                if (bakedRim != null) bakedRim[i] = new Vector2(pB0.X, pB0.Z);
                Vector3 pT0 = topCenter + new Vector3(c0 * topRadius, 0f, s0 * topRadius);
                Vector3 pT1 = topCenter + new Vector3(c1 * topRadius, 0f, s1 * topRadius);

                // The wrapped seam reuses the first vertex, not its angle for lighting.
                float midA = bakedRim != null && i + 1 == segs ? a0 + MathF.PI / segs : (a0 + a1) * 0.5f;
                float slopeY = (bottomRadius - topRadius) / MathF.Max(0.1f, height);
                Vector3 sideNorm = Vector3.Normalize(new Vector3(MathF.Cos(midA), slopeY, MathF.Sin(midA)));

                float u0 = (i / (float)segs) * sideRepeat;
                float u1 = ((i + 1) / (float)segs) * sideRepeat;
                float vH = MathF.Max(0.3f, height * uvScale);

                if (topRadius > 0.01f)
                {
                    AddQuad(
                        pB0, pB1, pT1, pT0,
                        sideNorm,
                        bottomColor, bottomColor, topColor, topColor,
                        new Vector2(u0, vH), new Vector2(u1, vH), new Vector2(u1, 0f), new Vector2(u0, 0f));

                    if (capTop)
                    {
                        float uvRadius = capTilesPerMetre > 0f ? topRadius * capTilesPerMetre : 0.5f;
                        AddTriangle(
                            topCenter, pT0, pT1,
                            Vector3.Up,
                            topColor, topColor, topColor,
                            new Vector2(0.5f, 0.5f), new Vector2(c0 * uvRadius + 0.5f, s0 * uvRadius + 0.5f), new Vector2(c1 * uvRadius + 0.5f, s1 * uvRadius + 0.5f));
                    }
                }
                else
                {
                    AddTriangle(
                        pB0, pB1, topCenter,
                        sideNorm,
                        bottomColor, bottomColor, topColor,
                        new Vector2(u0, vH), new Vector2(u1, vH), new Vector2((u0 + u1) * 0.5f, 0f));
                }
            }
        }

        public void AddOctahedron(Vector3 center, float radiusXZ, float halfHeight, Color coreColor, Color tipColor)
        {
            Vector3 top = center + new Vector3(0f, halfHeight, 0f);
            Vector3 bottom = center + new Vector3(0f, -halfHeight, 0f);
            Vector3[] ring =
            {
                center + new Vector3(radiusXZ, 0f, 0f),
                center + new Vector3(0f, 0f, radiusXZ),
                center + new Vector3(-radiusXZ, 0f, 0f),
                center + new Vector3(0f, 0f, -radiusXZ)
            };

            for (int i = 0; i < 4; i++)
            {
                Vector3 a = ring[i];
                Vector3 b = ring[(i + 1) & 3];
                // Use each triangle's plane, not a vector toward its corners.
                // A wide, flat crystal has nearly upward/downward facets.
                Vector3 nTop = FaceNormal(Vector3.Cross(top - a, b - a), halfHeight);
                Vector3 nBot = FaceNormal(Vector3.Cross(b - a, bottom - a), -halfHeight);

                Vector3 FaceNormal(Vector3 cross, float signedHeight)
                {
                    float areaSq = cross.LengthSquared();
                    if (halfHeight != 0f && areaSq > 0f && float.IsFinite(areaSq))
                        return Vector3.Normalize(halfHeight < 0f ? -cross : cross);
                    // Degenerate or overflowed input: retain the legacy fallback.
                    return Vector3.Normalize((a - center) + (b - center) + new Vector3(0f, signedHeight, 0f));
                }

                AddTriangle(a, b, top, nTop, coreColor, coreColor, tipColor, Vector2.Zero, Vector2.UnitX, new Vector2(0.5f, 1f));
                AddTriangle(b, a, bottom, nBot, coreColor, coreColor, tipColor, Vector2.UnitX, Vector2.Zero, new Vector2(0.5f, 1f));
            }
        }

        public void AddGroundShadowDisc(Vector3 center, float radius, int sides, Color centerShadow)
        {
            int segs = Math.Max(6, sides);
            Color edge = new(centerShadow.R, centerShadow.G, centerShadow.B, (byte)0);

            for (int i = 0; i < segs; i++)
            {
                float a0 = (i / (float)segs) * MathF.Tau;
                float a1 = ((i + 1) / (float)segs) * MathF.Tau;

                Vector3 p0 = center + new Vector3(MathF.Cos(a0) * radius, 0.04f, MathF.Sin(a0) * radius);
                Vector3 p1 = center + new Vector3(MathF.Cos(a1) * radius, 0.04f, MathF.Sin(a1) * radius);

                AddTriangle(center + new Vector3(0f, 0.05f, 0f), p0, p1, Vector3.Up,
                    centerShadow, edge, edge,
                    new Vector2(0.5f, 0.5f), Vector2.Zero, Vector2.UnitX);
            }
        }

        public StaticGpuMesh BuildGpuMesh(GraphicsDevice gd) => BuildGpuMesh(gd, false);

        // AlphaTestEffect consumes position, color and UV, but never the lighting normal.
        internal StaticGpuMesh BuildUnlitGpuMesh(GraphicsDevice gd) => BuildGpuMesh(gd, true);

        private StaticGpuMesh BuildGpuMesh(GraphicsDevice gd, bool omitNormals)
        {
            if (_verts.Count == 0 || _indices.Count == 0)
                return new StaticGpuMesh(null, null, 0);

            VertexBuffer vb;
            if (omitNormals)
            {
                var packed = new VertexPositionColorTexture[_verts.Count];
                for (int i = 0; i < packed.Length; i++)
                {
                    var v = _verts[i];
                    packed[i] = new VertexPositionColorTexture(v.Position, v.Color, v.TextureCoordinate);
                }
                vb = new VertexBuffer(gd, typeof(VertexPositionColorTexture), packed.Length, BufferUsage.WriteOnly);
                vb.SetData(packed);
            }
            else
            {
                vb = new VertexBuffer(gd, VertexPositionNormalColorTexture.StaticDeclaration, _verts.Count, BufferUsage.WriteOnly);
                vb.SetData(_verts.ToArray());
            }

            IndexBuffer ib;
            if (_verts.Count <= ushort.MaxValue)
            {
                var idx16 = new ushort[_indices.Count];
                for (int i = 0; i < _indices.Count; i++)
                    idx16[i] = (ushort)_indices[i];

                ib = new IndexBuffer(gd, IndexElementSize.SixteenBits, idx16.Length, BufferUsage.WriteOnly);
                ib.SetData(idx16);
            }
            else
            {
                var idx32 = _indices.ToArray();
                ib = new IndexBuffer(gd, IndexElementSize.ThirtyTwoBits, idx32.Length, BufferUsage.WriteOnly);
                ib.SetData(idx32);
            }

            return new StaticGpuMesh(vb, ib, _indices.Count / 3);
        }
    }

    public sealed class StaticGpuMesh : IDisposable
    {
        public VertexBuffer VertexBuffer { get; private set; }
        public IndexBuffer IndexBuffer { get; private set; }
        public int PrimitiveCount { get; private set; }

        public StaticGpuMesh(VertexBuffer vb, IndexBuffer ib, int primitiveCount)
        {
            VertexBuffer = vb;
            IndexBuffer = ib;
            PrimitiveCount = primitiveCount;
        }

        internal void DrawRange(GraphicsDevice gd, int first, int count)
        {
            if (first == 0 && count == PrimitiveCount) { Draw(gd); return; }
            if (VertexBuffer == null || IndexBuffer == null || count <= 0) return;
            gd.SetVertexBuffer(VertexBuffer);
            gd.Indices = IndexBuffer;
            gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, VertexBuffer.VertexCount, first * 3, count);
        }

        public void Draw(GraphicsDevice gd)
        {
            if (VertexBuffer == null || IndexBuffer == null || PrimitiveCount <= 0)
                return;

            gd.SetVertexBuffer(VertexBuffer);
            gd.Indices = IndexBuffer;
            gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, VertexBuffer.VertexCount, 0, PrimitiveCount);
        }

        public void Dispose()
        {
            VertexBuffer?.Dispose();
            VertexBuffer = null;

            IndexBuffer?.Dispose();
            IndexBuffer = null;
            PrimitiveCount = 0;
        }
    }
}
