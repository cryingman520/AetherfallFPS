using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.Rendering;

namespace AetherfallFPS.World
{
    /// <summary>
    /// M1 Twilight Canyon heightfield terrain &amp; subdivided twilight lake water mesh.
    /// Upgrades M0 with procedural detail UVs, CPU-baked directional canyon sun shadows,
    /// crevice ambient occlusion, higher-contrast stratified sandstone colors, and shoreline water foam.
    /// </summary>
    public class CanyonTerrain : IDisposable
    {
        public const int GridCells = 112;
        public const float CellSize = 2.4f;
        public const float HalfWorld = GridCells * CellSize * 0.5f; // ~134.4m half-extent
        public const float WaterLevel = 2.2f;

        private const int WaterGridCells = 40;
        private const float LakeMinX = -46f;
        private const float LakeMaxX = 46f;
        private const float LakeMinZ = -48f;
        private const float LakeMaxZ = 44f;
        private const int RenderGridCells = 224;
        private const float RenderCellSize = 2f * HalfWorld / RenderGridCells;
        private static readonly float[] RenderX = BuildDetailAxis(-32f, 38f, 3);
        private static readonly float[] RenderZ = BuildDetailAxis(-107f, 109f, 2);
        // A metre bin identifies a lower mesh-cell bound on each nonuniform axis.
        // Keep the real coordinates for the final comparisons and interpolation:
        // exact knots and adjacent representable floats must still hit the same cell.
        private const int BinRadius = (int)HalfWorld + 1;
        private static readonly int[] XCellBins = BuildCellBins(RenderX), ZCellBins = BuildCellBins(RenderZ);
        // Survey datum is independent of the graded terrain built from it.
        internal const float DaisZ = -92f, DaisLowerFoot = 15.5f, DaisLowerTop = 15f,
            DaisUpperFoot = 12.32f, DaisUpperTop = 9.2f, DaisExcavation = 4.6f;
        internal static readonly float DaisDatum = SampleHeightCore(0f, DaisZ, true) - DaisExcavation;
        private static readonly float[] RenderHeights = BuildRenderHeights();

        public VertexBuffer TerrainVertexBuffer { get; private set; }
        public IndexBuffer TerrainIndexBuffer { get; private set; }
        public int TerrainPrimitiveCount { get; private set; }
        internal LakeReflectionRenderer Reflection { get; } = new();
        internal CanyonDust Dust { get; private set; }
        internal CanyonLightBloom LightBloom { get; private set; }
        internal CanyonStorm Storm { get; private set; }
        internal CanyonSunShadow SunShadow { get; private set; }
        private CanyonSunMist _sunMist;
        private bool _mistUnavailable;
        internal void DrawSunMist(GraphicsDevice gd, Vector3 eye, Vector3 forward, Matrix view, Matrix projection, bool storm, float flash)
        {
            if (_mistUnavailable) return;
            try
            {
                _sunMist ??= new CanyonSunMist(gd, SunShadow);
                _sunMist.Draw(gd, eye, forward, view, projection, storm, flash);
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is InvalidOperationException)
            {
                _mistUnavailable = true;
                global::AetherfallFPS.AetherfallFPS.LogDiag($"Sun mist unavailable: {ex.Message}");
            }
        }

        private BoundingBox[] _mainTerrainBounds;
        private IndexBuffer _reflectionTerrainIndices;
        private int _reflectionTerrainTriangles;
        // A 512-triangle row block can span a large fraction of the canyon.
        // Refine only the endpoints of its conservative dry-terrain draw. The
        // visible stream stays contiguous and retains the original order.
        private const int ReflectionLeafIndices = 3 * 32;
        private BoundingBox[] _reflectionTerrainBounds, _reflectionTerrainLeaves;
        private VertexBuffer _loamVertices;
        private IndexBuffer _loamIndices;
        private IndexBuffer _reflectionLoamIndices;
        private DepthStencilState _loamDepth;
        // Loam triangles are already ordered south/north by terrain row. Trim only
        // complete unseen end blocks, retaining the original order and one draw.
        private const int LoamBlockIndices = 3 * 512;
        private BoundingBox[] _loamBounds, _reflectionLoamBounds;

        public VertexBuffer WaterVertexBuffer { get; private set; }
        public IndexBuffer WaterIndexBuffer { get; private set; }
        public int WaterPrimitiveCount { get; private set; }

        public Vector3 SpawnPosition { get; private set; }

        private VertexPositionNormalColorTexture[] _animatedWaterVerts;
        private short[] _animatedWaterIndices;
        // The grid uses exactly the same unshifted UV coordinates on both axes.
        // Store those once; the animated stream must still contain every UV pair.
        private float[] _waterUvAxis;
        private VertexPositionColorTexture[] _reflectedWaterVerts;
        private float[] _shoreReflection;
        private short[] _reflectionWaterSource, _reflectionWaterIndices;
        private float _wetMinX, _wetMaxX, _wetMinZ, _wetMaxZ;

        public void Build(GraphicsDevice gd, CanyonPropsBuilder props)
        {
            Dispose();

            int width = RenderX.Length;
            int height = RenderZ.Length;
            var vertices = new VertexPositionNormalColorTexture[RenderHeights.Length];
            var loam = new VertexPositionNormalColorTexture[vertices.Length];
            var ambient = CanyonAmbientBake.Enabled
                ? new CanyonAmbientBake(SampleRenderedHeight, AetherfallRendererAssets.ToSunDirection, WaterLevel)
                : null;

            for (int gz = 0; gz < height; gz++)
            {
                for (int gx = 0; gx < width; gx++)
                {
                    float wx = RenderX[gx];
                    float wz = RenderZ[gz];
                    int vertex = gz * width + gx;
                    float h = RenderHeights[vertex];
                    Vector3 normal = SampleNormal(wx, wz, out float neighborAvg);

                    // Sample at a fixed world-space radius so the contact shading is continuous at grid transitions.
                    float ao = Math.Clamp(1f - MathF.Max(0f, neighborAvg - h) * 0.62f, 0.64f, 1.0f);

                    Color col = EvaluateBiomeColor(wx, wz, h, normal, ao);

                    // Rotate and gently warp the continuous UV field across the entire canyon.
                    // The height term keeps the material from stretching along uphill slopes.
                    float uvU = wx * 0.094f - wz * 0.046f + MathF.Sin(wz * 0.059f + wx * 0.034f) * 0.19f;
                    float uvV = wz * 0.097f + wx * 0.043f + h * 0.12f
                        + MathF.Sin(wx * 0.063f - wz * 0.038f) * 0.17f;

                    vertices[vertex] = new VertexPositionNormalColorTexture(
                        new Vector3(wx, h, wz),
                        normal,
                        col,
                        new Vector2(uvU, uvV));
                    loam[vertex] = CreateLoamVertex(vertices[vertex]);
                    if (ambient != null)
                    {
                        Vector3 gain = ambient.Gain(wx, wz, h, normal, WaterLevel);
                        vertices[vertex].Color = CanyonAmbientBake.Apply(col, gain);
                        loam[vertex].Color = CanyonAmbientBake.Apply(loam[vertex].Color, gain);
                    }
                }
            }

            var indices = new int[(width - 1) * (height - 1) * 6];
            int idx = 0;
            for (int gz = 0; gz < height - 1; gz++)
            {
                for (int gx = 0; gx < width - 1; gx++)
                {
                    int i00 = gz * width + gx;
                    int i10 = i00 + 1;
                    int i01 = i00 + width;
                    int i11 = i01 + 1;

                    // Clockwise winding in XNA/FNA right-handed space
                    indices[idx++] = i00;
                    indices[idx++] = i10;
                    indices[idx++] = i11;

                    indices[idx++] = i00;
                    indices[idx++] = i11;
                    indices[idx++] = i01;
                }
            }

            var sunShadow = SunShadow = new CanyonSunShadow();
            sunShadow.AddTerrainGrid(vertices, width, height);
            props.Build(gd, sunShadow);
            foreach (var contact in props.TempleContacts)
                BakeStoneContact(contact.Center, contact.Radius, 118, vertices, loam);
            foreach (var contact in props.RuinContacts)
                BakeStoneContact(contact.Center, contact.Radius, 110, vertices, loam);
            foreach (var contact in props.SunspireContacts)
                BakeStoneContact(contact.Center, contact.Radius, 114, vertices, loam);
            foreach (var contact in props.PineContacts)
                BakeStoneContact(contact.Center, contact.Radius, 102, vertices, loam);
            foreach (var contact in props.BoulderContacts)
                BakeStoneContact(contact.Center, contact.Radius, 102, vertices, loam);
            bool faceLight = Environment.GetEnvironmentVariable("AETHERFALL_SLAB_LIGHT") != "0";
            for (int gz = 0; gz < height; gz++)
            {
                float z = RenderZ[gz];
                float axis = MathF.Sin(z * 0.028f) * 14f;
                float along = SmoothRange(9f, 25f, z) * (1f - SmoothRange(95f, 111f, z));
                for (int gx = 0; gx < width; gx++)
                {
                    int i = gz * width + gx;
                    if (faceLight && along > 0f && gx > 0 && gx < width - 1 && gz > 0 && gz < height - 1)
                    {
                        Vector3 p = vertices[i].Position;
                        float bank = MathF.Abs(p.X - axis);
                        float flank = SmoothRange(16f, 24f, bank) * (1f - SmoothRange(37f, 50f, bank));
                        float dry = SmoothRange(WaterLevel + 2.8f, WaterLevel + 6.5f, p.Y);
                        if (flank > 0f && dry > 0f)
                        {
                            Vector3 face = SlabNormal(vertices, i, width);
                            float weight = along * flank * dry * SmoothRange(0.075f, 0.30f, 1f - face.Y);
                            if (weight > 0f)
                            {
                                BakeSlabLight(ref vertices[i], ref loam[i], face, weight, sunShadow);
                                continue;
                            }
                        }
                    }

                    sunShadow.ShadeTerrainPair(ref vertices[i], ref loam[i]);
                }
            }
            Dust = new CanyonDust(gd, sunShadow);
            LightBloom = new CanyonLightBloom();
            Storm = new CanyonStorm(gd, this, props);

            TerrainVertexBuffer = new VertexBuffer(gd, VertexPositionNormalColorTexture.StaticDeclaration, vertices.Length, BufferUsage.WriteOnly);
            TerrainVertexBuffer.SetData(vertices);

            TerrainIndexBuffer = new IndexBuffer(gd, IndexElementSize.ThirtyTwoBits, indices.Length, BufferUsage.WriteOnly);
            TerrainIndexBuffer.SetData(indices);
            TerrainPrimitiveCount = indices.Length / 3;
            // Snapshot the opaque mesh bounds before this scratch is compacted into
            // separate dry/loam streams. Bounds match the unmodified GPU index order.
            _mainTerrainBounds = BuildLoamBounds(vertices, indices, indices.Length);

            // SetData consumes its source before returning. All three filtered
            // GPU buffers can therefore share the already allocated grid scratch.
            // Compact dry faces first; each source triangle is read before writes.
            // Record just one byte per triangle. Both loam streams can then be
            // emitted by reading contiguous flags instead of scanning the vertex
            // arrays for alpha and elevation a second time.
            var surfaces = new byte[indices.Length / 3];
            int dryCount = 0;
            for (int i = 0; i < indices.Length; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                bool hasLoam = (loam[a].Color.A | loam[b].Color.A | loam[c].Color.A) != 0;
                bool dry = !(MathF.Min(vertices[a].Position.Y, MathF.Min(vertices[b].Position.Y, vertices[c].Position.Y)) < WaterLevel);
                surfaces[i / 3] = hasLoam ? (dry ? (byte)3 : (byte)1) : (byte)0;
                if (!dry) continue;
                indices[dryCount++] = a;
                indices[dryCount++] = b;
                indices[dryCount++] = c;
            }
            _reflectionTerrainIndices = BuildSurfaceIndices(gd, indices, dryCount);
            _reflectionTerrainTriangles = dryCount / 3;
            // Build bounds while the dry triangle order still occupies the grid scratch.
            _reflectionTerrainLeaves = BuildLoamBounds(vertices, indices, dryCount, ReflectionLeafIndices);
            const int leavesPerBlock = LoamBlockIndices / ReflectionLeafIndices;
            _reflectionTerrainBounds = new BoundingBox[(_reflectionTerrainLeaves.Length + leavesPerBlock - 1) / leavesPerBlock];
            for (int i = 0; i < _reflectionTerrainLeaves.Length; ++i)
            {
                int group = i / leavesPerBlock;
                _reflectionTerrainBounds[group] = i % leavesPerBlock == 0 ? _reflectionTerrainLeaves[i]
                    : BoundingBox.CreateMerged(_reflectionTerrainBounds[group], _reflectionTerrainLeaves[i]);
            }
            int mainCount = WriteLoam(1);
            // Only referenced grid vertices need GPU storage. The reflection
            // stream is a subset of main loam; both use this same compact map.
            // Copy forward in source order, so the build scratch packs in place.
            // WriteLoam(2) never emits more indices than WriteLoam(1). Borrow
            // the dead tail of the main index scratch for old->compact IDs when
            // it fits. Dense future masks fall back to a dedicated zeroed map.
            int mapStart = indices.Length - loam.Length;
            int[] loamMap;
            if (mapStart >= mainCount)
            {
                loamMap = indices;
                Array.Clear(loamMap, mapStart, loam.Length);
            }
            else
            {
                loamMap = new int[loam.Length];
                mapStart = 0;
            }
            for (int i = 0; i < mainCount; i++)
                loamMap[mapStart + indices[i]] = 1;
            int used = 0;
            for (int old = 0; old < loam.Length; old++)
            {
                if (loamMap[mapStart + old] == 0) continue;
                loamMap[mapStart + old] = used;
                loam[used++] = loam[old];
            }
            if (used > 0)
            {
                _loamVertices = new VertexBuffer(gd, VertexPositionNormalColorTexture.StaticDeclaration, used, BufferUsage.WriteOnly);
                _loamVertices.SetData(loam, 0, used);
            }
            // Current canyon fits 16-bit local IDs. Keep the 32-bit fallback
            // if a future terrain references more than 65,536 loam vertices.
            ushort[] shortScratch = used <= ushort.MaxValue + 1 ? new ushort[mainCount] : null;
            RemapLoam(mainCount);
            _loamBounds = BuildLoamBounds(loam, indices, mainCount);
            _loamIndices = UploadLoam(mainCount);
            int mirrorCount = WriteLoam(2);
            RemapLoam(mirrorCount);
            _reflectionLoamBounds = BuildLoamBounds(loam, indices, mirrorCount);
            _reflectionLoamIndices = UploadLoam(mirrorCount);

            void RemapLoam(int count)
            {
                for (int i = 0; i < count; i++)
                    indices[i] = loamMap[mapStart + indices[i]];
            }

            IndexBuffer UploadLoam(int count)
            {
                if (count == 0) return null;
                if (shortScratch == null) return BuildSurfaceIndices(gd, indices, count);
                for (int i = 0; i < count; i++)
                    shortScratch[i] = (ushort)indices[i];
                var buffer = new IndexBuffer(gd, IndexElementSize.SixteenBits, count, BufferUsage.WriteOnly);
                buffer.SetData(shortScratch, 0, count);
                return buffer;
            }

            int WriteLoam(int mask)
            {
                int count = 0, t = 0;
                for (int gz = 0; gz < height - 1; gz++)
                {
                    int rowEnd = (gz + 1) * width - 1;
                    for (int a = gz * width; a < rowEnd; a++)
                    {
                        int d = a + width + 1;
                        if ((surfaces[t++] & mask) != 0)
                        {
                            indices[count++] = a; indices[count++] = a + 1; indices[count++] = d;
                        }
                        if ((surfaces[t++] & mask) != 0)
                        {
                            indices[count++] = a; indices[count++] = d; indices[count++] = d - 1;
                        }
                    }
                }
                return count;
            }
            _loamDepth = new DepthStencilState { DepthBufferEnable = true, DepthBufferWriteEnable = false, DepthBufferFunction = CompareFunction.Equal };

            BuildLakeWaterMesh(gd);

            // Spawn on the southern overlook ridge looking north toward the lake, waterfall, and temple arena
            float spawnX = 0f;
            float spawnZ = 88f;
            SpawnPosition = new Vector3(spawnX, SampleRenderedHeight(spawnX, spawnZ) + 0.05f, spawnZ);
        }

        // Six incident triangles from the rendered split, not a synthetic height gradient.
        // Cross products weight each face by area; winding is reversed for an upward normal.
        // The quick edge guards are in Build, where their order matches the index buffer.
        private static Vector3 SlabNormal(VertexPositionNormalColorTexture[] vertices, int i, int stride)
        {
            Vector3 p = vertices[i].Position;
            Vector3 north = vertices[i - stride].Position - p;
            Vector3 south = vertices[i + stride].Position - p;
            Vector3 west = vertices[i - 1].Position - p;
            Vector3 east = vertices[i + 1].Position - p;
            Vector3 nw = vertices[i - stride - 1].Position - p;
            Vector3 se = vertices[i + stride + 1].Position - p;
            return Vector3.Normalize(Vector3.Cross(north, nw) + Vector3.Cross(nw, west)
                + Vector3.Cross(west, south) + Vector3.Cross(south, se)
                + Vector3.Cross(se, east) + Vector3.Cross(east, north));
        }

        private static void BakeSlabLight(ref VertexPositionNormalColorTexture rock,
            ref VertexPositionNormalColorTexture loam, Vector3 face, float weight, CanyonSunShadow sunShadow)
        {
            Vector3 sun = AetherfallRendererAssets.ToSunDirection;
            // Blend in the mesh normal where bedding reads as rock, without introducing
            // hard seams at the edge of the affected area or changing the collision mesh.
            rock.Normal = Vector3.Normalize(Vector3.Lerp(rock.Normal, face, weight * 0.70f));
            loam.Normal = rock.Normal;

            // Ask the existing shadow bake for RGB transmission. A white source exposes
            // its red attenuation directly; rock and loam share position and normal, so
            // they share that result without a second shadow query or any new draw pass.
            var receiver = rock;
            receiver.Color = Color.White;
            Vector3 transmission = sunShadow.Shade(receiver).ToVector3();
            float meshFacing = Vector3.Dot(face, sun);
            float incidence = Vector3.Dot(rock.Normal, sun);
            float maximumRedLoss = 0.64f * MathF.Max(0.08f, incidence) / (0.32f + MathF.Max(0.08f, incidence));
            float lit = 1f - Math.Clamp((1f - transmission.X) / maximumRedLoss, 0f, 1f);
            float key = SmoothRange(0.13f, 0.70f, MathF.Min(meshFacing, incidence)) * lit;
            float fill = SmoothRange(0.08f, 0.84f, 1f - key);

            // Layer-specific color, not exposure: a restrained golden edge on open,
            // exposed slabs and low-chroma sky color on the opposite folds.
            Vector3 tint = Vector3.One + weight * (key * new Vector3(0.19f, 0.085f, 0.025f)
                + fill * new Vector3(-0.045f, 0.005f, 0.13f));
            Vector3 gain = transmission * tint;
            rock.Color = CanyonAmbientBake.Apply(rock.Color, gain);
            loam.Color = CanyonAmbientBake.Apply(loam.Color, gain);
        }

        private static IndexBuffer BuildSurfaceIndices(GraphicsDevice gd, int[] indices, int count)
        {
            var buffer = new IndexBuffer(gd, IndexElementSize.ThirtyTwoBits, count, BufferUsage.WriteOnly);
            buffer.SetData(indices, 0, count);
            return buffer;
        }

        private void BuildLakeWaterMesh(GraphicsDevice gd)
        {
            int vertsPerRow = WaterGridCells + 1;
            _wetMinX = _wetMinZ = float.PositiveInfinity;
            _wetMaxX = _wetMaxZ = float.NegativeInfinity;

            _animatedWaterVerts = new VertexPositionNormalColorTexture[vertsPerRow * vertsPerRow];
            _waterUvAxis = new float[vertsPerRow];
            for (int i = 0; i < vertsPerRow; i++)
                _waterUvAxis[i] = i / (float)WaterGridCells * 5.5f;
            _shoreReflection = new float[_animatedWaterVerts.Length];

            Color deepTeal = new(24, 96, 118, 224);
            Color shallowTurquoise = new(78, 168, 174, 178);
            Color shorelineFoam = new(215, 226, 224, 210);
            Color sunsetGlint = new(238, 174, 122, 205);

            for (int gz = 0; gz < vertsPerRow; gz++)
            {
                float tz = gz / (float)WaterGridCells;
                float wz = MathHelper.Lerp(LakeMinZ, LakeMaxZ, tz);

                for (int gx = 0; gx < vertsPerRow; gx++)
                {
                    float tx = gx / (float)WaterGridCells;
                    float wx = MathHelper.Lerp(LakeMinX, LakeMaxX, tx);

                    float bedH = SampleHeight(wx, wz);
                    float depth = WaterLevel - bedH;

                    Color col;
                    if (depth <= 0.15f)
                    {
                        col = new Color(shorelineFoam.R, shorelineFoam.G, shorelineFoam.B, (byte)115);
                    }
                    else if (depth < 0.75f)
                    {
                        float foamT = Math.Clamp((depth - 0.15f) / 0.60f, 0f, 1f);
                        col = Color.Lerp(shorelineFoam, shallowTurquoise, foamT);
                    }
                    else
                    {
                        float deepT = Math.Clamp((depth - 0.75f) / 3.2f, 0f, 1f);
                        col = Color.Lerp(shallowTurquoise, deepTeal, deepT);
                    }

                    // Warm sunset reflection shimmer lane across the northern-western half of the lake
                    float glintMask = SmoothBump(wx, -6f, 24f) * SmoothBump(wz, -10f, 28f);
                    if (glintMask > 0.02f && depth > 0.4f)
                    {
                        col = Color.Lerp(col, sunsetGlint, glintMask * 0.34f);
                    }

                    int i = gz * vertsPerRow + gx;
                    _shoreReflection[i] = Math.Clamp((depth + 0.04f) / 0.65f, 0f, 1f);
                    // A triangle can reflect only if at least one vertex has positive
                    // shoreline weight. Include its full grid one-ring, plus roundoff.
                    if (_shoreReflection[i] > 0f)
                    {
                        const float padX = (LakeMaxX - LakeMinX) / WaterGridCells + 0.001f;
                        const float padZ = (LakeMaxZ - LakeMinZ) / WaterGridCells + 0.001f;
                        _wetMinX = MathF.Min(_wetMinX, wx - padX);
                        _wetMaxX = MathF.Max(_wetMaxX, wx + padX);
                        _wetMinZ = MathF.Min(_wetMinZ, wz - padZ);
                        _wetMaxZ = MathF.Max(_wetMaxZ, wz + padZ);
                    }
                    Vector2 uv = new(_waterUvAxis[gx], _waterUvAxis[gz]);
                    _animatedWaterVerts[i] = new VertexPositionNormalColorTexture(
                        new Vector3(wx, WaterLevel, wz),
                        Vector3.Up,
                        col,
                        uv);
                }
            }

            _animatedWaterIndices = new short[WaterGridCells * WaterGridCells * 6];
            int idx = 0;
            for (int gz = 0; gz < WaterGridCells; gz++)
            {
                for (int gx = 0; gx < WaterGridCells; gx++)
                {
                    short i00 = (short)(gz * vertsPerRow + gx);
                    short i10 = (short)(i00 + 1);
                    short i01 = (short)(i00 + vertsPerRow);
                    short i11 = (short)(i01 + 1);

                    _animatedWaterIndices[idx++] = i00;
                    _animatedWaterIndices[idx++] = i10;
                    _animatedWaterIndices[idx++] = i11;

                    _animatedWaterIndices[idx++] = i00;
                    _animatedWaterIndices[idx++] = i11;
                    _animatedWaterIndices[idx++] = i01;
                }
            }

            BuildReflectionSurface();
            WaterVertexBuffer = new VertexBuffer(gd, VertexPositionNormalColorTexture.StaticDeclaration, _animatedWaterVerts.Length, BufferUsage.WriteOnly);
            WaterVertexBuffer.SetData(_animatedWaterVerts);
            WaterIndexBuffer = new IndexBuffer(gd, IndexElementSize.SixteenBits, _animatedWaterIndices.Length, BufferUsage.WriteOnly);
            WaterIndexBuffer.SetData(_animatedWaterIndices);
            WaterPrimitiveCount = WaterGridCells * WaterGridCells * 2;
        }

        // The overlay is depth-read-only and blended by source alpha. A triangle
        // whose three shore weights are zero cannot alter a pixel. Keep boundary
        // vertices even if their own weight is zero; their neighbours feather to them.
        // Cover only cells incident to the reflection overlay. One enclosing rectangle
        // also includes dry corners, which can trigger an entire unused mirror pass.
        private BoundingBox[] _reflectionPatches;
        private void BuildReflectionSurface()
        {
            const int block = 4, across = (WaterGridCells + block - 1) / block;
            var patches = new BoundingBox[across * across];
            var occupied = new bool[patches.Length];
            var source = new List<short>();
            var indices = new List<short>();
            var map = new short[_animatedWaterVerts.Length];
            Array.Fill(map, (short)-1);
            for (int t = 0; t < _animatedWaterIndices.Length; t += 3)
            {
                if (_shoreReflection[_animatedWaterIndices[t]] == 0f &&
                    _shoreReflection[_animatedWaterIndices[t + 1]] == 0f &&
                    _shoreReflection[_animatedWaterIndices[t + 2]] == 0f)
                    continue;
                // Each consecutive pair of triangles is one cell in row-major order.
                int cell = t / 6, patch = cell / WaterGridCells / block * across + cell % WaterGridCells / block;
                for (int k = t; k < t + 3; k++)
                {
                    short v = _animatedWaterIndices[k];
                    Vector3 p = _animatedWaterVerts[v].Position;
                    if (!occupied[patch])
                    {
                        patches[patch] = new BoundingBox(p, p);
                        occupied[patch] = true;
                    }
                    else
                    {
                        patches[patch].Min = Vector3.Min(patches[patch].Min, p);
                        patches[patch].Max = Vector3.Max(patches[patch].Max, p);
                    }
                    if (map[v] < 0)
                    {
                        map[v] = (short)source.Count;
                        source.Add(v);
                    }
                    indices.Add(map[v]);
                }
            }
            var compact = new List<BoundingBox>();
            // The largest vertical swell plus wind is .117m. Pad the exact XZ
            // footprint as well, independently of the plane-test roundoff guard.
            var pad = new Vector3(.002f, .120f, .002f);
            for (int i = 0; i < patches.Length; i++)
                if (occupied[i])
                    compact.Add(new BoundingBox(patches[i].Min - pad, patches[i].Max + pad));
            _reflectionPatches = compact.ToArray();
            _reflectionWaterSource = source.ToArray();
            _reflectionWaterIndices = indices.ToArray();
            _reflectedWaterVerts = new VertexPositionColorTexture[source.Count];
        }

        public static float SampleHeight(float x, float z)
        {
            // Moving actors stand on exactly the same built floor as the player.
            if (MathF.Abs(x) < 22f && MathF.Abs(z - DaisZ) < 22f && DaisApothem(x, z) < 22f)
                return SampleRenderedHeight(x, z);
            return SampleHeightCore(x, z, true);
        }

        // Signed section of an octagon whose vertices are rotated by pi/8;
        // using face distance (not distance to center) also matches the corners.
        private static float DaisApothem(float x, float z)
        {
            float ax = MathF.Abs(x), az = MathF.Abs(z - DaisZ);
            return MathF.Max(MathF.Max(ax, az), (ax + az) * 0.7071067812f);
        }

        private const float OctCos = 0.9238795325f;

        private static float SampleEarth(float x, float z)
        {
            float natural = SampleHeightCore(x, z, true);
            if (MathF.Abs(x) >= 22f || MathF.Abs(z - DaisZ) >= 22f) return natural;
            float d = DaisApothem(x, z);
            if (d >= 22f) return natural;
            // Cut and fill only around the sanctuary. Bed the paving on real
            // triangles below the sill; blend back to the existing hillside
            // before reaching the entry arch. No added invisible collision.
            const float collar = 14.5f;
            float run = MathF.Max(0f, d - collar);
            float bedding = DaisDatum + 0.625f - run * 0.28f;
            return MathHelper.Lerp(bedding, natural, SmoothRange(collar, 22f, d));
        }

        private static float WithDais(float x, float z, float earth)
        {
            if (MathF.Abs(x) > DaisLowerFoot || MathF.Abs(z - DaisZ) > DaisLowerFoot)
                return earth;
            float r = DaisApothem(x, z) / OctCos;
            if (r > DaisLowerFoot) return earth;
            float stone;
            if (r > DaisLowerTop)
                stone = DaisDatum + 0.65f - (r - DaisLowerTop) * (1.25f / (DaisLowerFoot - DaisLowerTop));
            else if (r >= DaisUpperFoot)
                stone = DaisDatum + 0.65f;
            else
                stone = DaisDatum + 0.65f + 0.75f * MathF.Min(1f, (DaisUpperFoot - r) / (DaisUpperFoot - DaisUpperTop));
            return MathF.Max(earth, stone);
        }

        // Preserve the seeded forest/cover layout while moving roots to the new relief.
        internal static float SampleLayoutHeight(float x, float z) => SampleHeightCore(x, z, false);

        internal static float LayoutNormalY(float x, float z)
        {
            const float eps = 0.6f;
            return Vector3.Normalize(new Vector3(
                SampleLayoutHeight(x - eps, z) - SampleLayoutHeight(x + eps, z),
                2f * eps,
                SampleLayoutHeight(x, z - eps) - SampleLayoutHeight(x, z + eps))).Y;
        }

        private static float SampleHeightCore(float x, float z, bool includeRelief)
        {
            // Meandering canyon center axis along Z
            float canyonCurve = MathF.Sin(z * 0.028f) * 14f;
            float distFromAxis = MathF.Abs(x - canyonCurve);

            // Layered terraced canyon cliffs rising on east/west flanks
            float cliffT = Math.Clamp((distFromAxis - 15f) / 38f, 0f, 1.4f);
            float smoothCliff = cliffT * cliffT * (3f - 2f * Math.Min(cliffT, 1f)) * 28f;
            // In the flat corridor both the continuous cliff and its terraced
            // counterpart are exactly zero, independent of the bedding phase.
            float cliffHeight = 0f;
            if (smoothCliff != 0f)
            {
                float bedSpacing = 4.8f + MathF.Sin(z * 0.061f) * 0.42f
                    + MathF.Cos(x * 0.085f + z * 0.023f) * 0.26f;
                float bed = smoothCliff / bedSpacing;
                float lowerBed = MathF.Floor(bed);
                float ramp = Math.Clamp((bed - lowerBed - 0.15f) / 0.70f, 0f, 1f);
                float terrace = (lowerBed + ramp * ramp * (3f - 2f * ramp)) * bedSpacing;
                cliffHeight = MathHelper.Lerp(smoothCliff, terrace, 0.40f);
            }

            // Start Overlook Ridge (South: z ~ +70..+110)
            float startPlateau = SmoothBump(z, 86f, 26f) * SmoothBump(distFromAxis, 0f, 26f) * 11.5f;

            // Central Waterfall Lake Basin (z ~ -24..+26)
            float lakeDist = Vector2.Distance(new Vector2(x, z), new Vector2(canyonCurve * 0.5f, 0f));
            float lakeCarve = SmoothBump(lakeDist, 0f, 28f) * -5.2f;

            // Northern Elevated Temple Arena Plateau (z ~ -78..-118)
            float arenaDist = Vector2.Distance(new Vector2(x, z), new Vector2(0f, -92f));
            float arenaPlateau = SmoothBump(arenaDist, 0f, 34f) * 11.2f;

            // Flatten the inner temple arena deck and clear encroaching flank cliffs
            float arenaInnerMask = SmoothBump(arenaDist, 0f, 22f);
            float effectiveCliff = cliffHeight * (1f - arenaInnerMask * 0.78f);
            if (includeRelief)
                effectiveCliff += CanyonRelief.RockShelves(x, z, distFromAxis, smoothCliff);

            // Walkable northern ascent ramp connecting the lake valley to the temple plateau
            float rampProgress = Math.Clamp((-z - 28f) / 48f, 0f, 1f);
            float rampEase = rampProgress * rampProgress * (3f - 2f * rampProgress);
            float rampCorridor = SmoothBump(distFromAxis, 0f, 16f) * SmoothBump(z, -52f, 28f);
            float northernRamp = rampCorridor * rampEase * 6.8f;

            // Walkable southern descent slope from the start ridge down to the valley floor
            float southSlopeCorridor = SmoothBump(distFromAxis, 0f, 18f) * SmoothBump(z, 54f, 24f);
            float southRamp = southSlopeCorridor * 3.4f;

            // Perimeter containment walls near the outer world boundary
            float edgeDist = Math.Max(MathF.Abs(x), MathF.Abs(z));
            float rimT = Math.Clamp((edgeDist - (HalfWorld - 24f)) / 24f, 0f, 1f);
            // Before the perimeter band the rim envelope is zero. Do not
            // evaluate its three crest waves for interior terrain samples.
            float rimWall = 0f;
            if (rimT != 0f)
            {
                float crest = 7.2f * MathF.Sin(x * 0.082f + z * 0.032f)
                    + 4.8f * MathF.Sin(x * 0.181f - z * 0.075f + 0.7f)
                    + 1.7f * MathF.Cos(x * 0.38f + z * 0.29f - 1.3f);
                rimWall = rimT * rimT * (3f - 2f * rimT) * (26f + crest * rimT * rimT * rimT);
            }

            // Multi-octave trigonometric rock and soil detail (damped on the temple deck and deep lakebed)
            float detailDamp = (1f - arenaInnerMask * 0.85f) * (1f - SmoothBump(lakeDist, 0f, 16f) * 0.6f);
            float detail = EvaluateDetailNoise(x, z) * detailDamp;

            float baseFloor = 4.2f;
            float height = baseFloor
                + effectiveCliff
                + startPlateau
                + lakeCarve
                + arenaPlateau
                + northernRamp
                + southRamp
                + rimWall
                + detail;

            // Gently level the central temple arena combat ring for clean footing
            if (arenaInnerMask > 0.001f)
            {
                float targetArenaHeight = baseFloor + 11.2f;
                float flattenWeight = Math.Clamp((arenaInnerMask - 0.35f) / 0.65f, 0f, 1f);
                height = MathHelper.Lerp(height, targetArenaHeight, flattenWeight * 0.85f);
            }

            return height;
        }

        public static Vector3 SampleNormal(float x, float z)
        {
            return SampleNormal(x, z, out _);
        }

        private static Vector3 SampleNormal(float x, float z, out float neighborAverage)
        {
            const float eps = 0.6f;
            float hL = SampleEarth(x - eps, z);
            float hR = SampleEarth(x + eps, z);
            float hD = SampleEarth(x, z - eps);
            float hU = SampleEarth(x, z + eps);
            neighborAverage = (hL + hR + hD + hU) * 0.25f;
            return Vector3.Normalize(new Vector3(hL - hR, 2f * eps, hD - hU));
        }

        private static float[] BuildDetailAxis(float detailMin, float detailMax, int subdivision)
        {
            var axis = new List<float>(RenderGridCells * 2);
            for (int i = 0; i < RenderGridCells; i++)
            {
                float start = i * RenderCellSize - HalfWorld;
                float center = start + RenderCellSize * 0.5f;
                int steps = center >= detailMin && center <= detailMax ? subdivision : 1;
                for (int k = 0; k < steps; k++)
                    axis.Add(start + k * RenderCellSize / steps);
            }
            axis.Add(HalfWorld);
            return axis.ToArray();
        }

        private static float[] BuildRenderHeights()
        {
            var heights = new float[RenderX.Length * RenderZ.Length];
            for (int z = 0; z < RenderZ.Length; z++)
                for (int x = 0; x < RenderX.Length; x++)
                    heights[z * RenderX.Length + x] = SampleEarth(RenderX[x], RenderZ[z]);
            return heights;
        }

        internal static float SampleRenderedHeight(float x, float z)
        {
            int ix = CellAt(RenderX, XCellBins, x, out float u);
            int iz = CellAt(RenderZ, ZCellBins, z, out float v);
            int a = iz * RenderX.Length + ix;
            int next = a + RenderX.Length;
            float earth = u >= v
                ? RenderHeights[a] * (1f - u) + RenderHeights[a + 1] * (u - v) + RenderHeights[next + 1] * v
                : RenderHeights[a] * (1f - v) + RenderHeights[next] * (v - u) + RenderHeights[next + 1] * u;
            return WithDais(x, z, earth);
        }

        // A contact shadow belongs to the ground, not a flat translucent fan
        // floating across the slope. Tint only the nearby existing vertices once.
        private static void BakeStoneContact(Vector2 center, float radius, byte alpha, VertexPositionNormalColorTexture[] ground,
            VertexPositionNormalColorTexture[] loam)
        {
            int x0 = CellAt(RenderX, XCellBins, center.X - radius, out _);
            int x1 = CellAt(RenderX, XCellBins, center.X + radius, out _) + 1;
            int z0 = CellAt(RenderZ, ZCellBins, center.Y - radius, out _);
            int z1 = CellAt(RenderZ, ZCellBins, center.Y + radius, out _) + 1;
            for (int iz = z0; iz <= z1; iz++)
                for (int ix = x0; ix <= x1; ix++)
                {
                    float dx = RenderX[ix] - center.X, dz = RenderZ[iz] - center.Y;
                    float d2 = dx * dx + dz * dz;
                    if (d2 >= radius * radius) continue;
                    float weight = (alpha / 255f) * (1f - MathF.Sqrt(d2) / radius);
                    int i = iz * RenderX.Length + ix;
                    ground[i].Color = Contact(ground[i].Color, weight);
                    loam[i].Color = Contact(loam[i].Color, weight);
                }

            static Color Contact(Color c, float weight) =>
                Color.Lerp(c, new Color((byte)16, (byte)12, (byte)26, c.A), weight);
        }

        internal static float[] LightPatchAxis(bool alongX, float min, float max)
        {
            float[] renderAxis = alongX ? RenderX : RenderZ;
            var bins = alongX ? XCellBins : ZCellBins;
            int first = CellAt(renderAxis, bins, min, out _);
            int last = CellAt(renderAxis, bins, max, out _);
            var samples = new float[(last - first + 1) * 2 + 1];
            for (int i = first; i <= last; i++)
            {
                int index = (i - first) * 2;
                samples[index] = renderAxis[i];
                samples[index + 1] = (renderAxis[i] + renderAxis[i + 1]) * 0.5f;
            }
            samples[^1] = renderAxis[last + 1];
            return samples;
        }

        private static int[] BuildCellBins(float[] axis)
        {
            var starts = new int[2 * BinRadius];
            int cell = 0;
            for (int i = 0; i < starts.Length; ++i)
            {
                int lo = i - BinRadius;
                while (cell < axis.Length - 2 && axis[cell + 1] <= lo) ++cell;
                starts[i] = cell;
            }
            return starts;
        }

        private static int CellAt(float[] coordinates, int[] bins, float value, out float fraction)
        {
            int last = coordinates.Length - 2;
            int cell;
            if (value >= -BinRadius && value < BinRadius)
            {
                cell = bins[(int)MathF.Floor(value) + BinRadius];
                while (cell < last && value >= coordinates[cell + 1]) ++cell;
            }
            else
            {
                // Outside the table (including non-finite inputs), preserve the
                // original mesh lookup and clamping exactly.
                int index = Array.BinarySearch(coordinates, value);
                cell = Math.Clamp(index < 0 ? ~index - 1 : index, 0, last);
            }
            fraction = Math.Clamp((value - coordinates[cell]) / (coordinates[cell + 1] - coordinates[cell]), 0f, 1f);
            return cell;
        }

        /// <summary>
        /// Stepped terrain raymarch for hitscan weapon impacts and enemy projectile explosions.
        /// </summary>
        public static bool RaycastTerrain(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
        {
            const float step = 0.55f;
            float prevT = 0f;

            while (prevT < maxDistance)
            {
                float t = MathF.Min(prevT + step, maxDistance);
                Vector3 p = origin + direction * t;
                if (MathF.Abs(p.X) > HalfWorld || MathF.Abs(p.Z) > HalfWorld)
                    break;

                float delta = p.Y - SampleRenderedHeight(p.X, p.Z);
                if (delta <= 0f)
                {
                    float low = prevT;
                    float high = t;
                    for (int i = 0; i < 7; i++)
                    {
                        float mid = (low + high) * 0.5f;
                        Vector3 hit = origin + direction * mid;
                        if (hit.Y > SampleRenderedHeight(hit.X, hit.Z))
                            low = mid;
                        else
                            high = mid;
                    }
                    hitDistance = high;
                    return true;
                }

                prevT = t;
            }

            hitDistance = maxDistance;
            return false;
        }

        private static float SmoothBump(float value, float center, float radius)
        {
            if (radius <= 0f)
                return 0f;

            float t = Math.Clamp(MathF.Abs(value - center) / radius, 0f, 1f);
            float s = 1f - t;
            return s * s * (3f - 2f * s);
        }

        private static float EvaluateDetailNoise(float x, float z)
        {
            float n1 = MathF.Sin(x * 0.085f + z * 0.062f) * MathF.Cos(z * 0.078f - x * 0.041f);
            float n2 = MathF.Sin(x * 0.21f - z * 0.17f + 1.3f) * 0.45f;
            float n3 = MathF.Cos(x * 0.43f + z * 0.39f - 0.7f) * 0.18f;
            return (n1 + n2 + n3) * 0.85f;
        }

        private static VertexPositionNormalColorTexture CreateLoamVertex(VertexPositionNormalColorTexture surface)
        {
            Vector3 p = surface.Position;
            float axis = MathF.Sin(p.Z * 0.028f) * 14f;
            float openValley = 1f - SmoothRange(19f, 39f, MathF.Abs(p.X - axis));
            float slope = SmoothRange(0.62f, 0.92f, surface.Normal.Y);
            float shore = SmoothRange(WaterLevel - 0.42f, WaterLevel + 0.48f, p.Y);
            Vector3 temple = CanyonPropsBuilder.TempleCenterXZ;
            float sanctuary = 1f - SmoothRange(15f, 25f, new Vector2(p.X - temple.X, p.Z - temple.Z).Length());
            float pathAxis = axis * (1f - 0.90f * SmoothBump(p.Z, 73f, 33f));
            float tread = SmoothBump(MathF.Abs(p.X - pathAxis), 0f, 5.0f);
            float patch = RuntimeStoneAndGroundMaterials.LoamPatch(p.X, p.Z);
            float variation = 0.87f + 0.19f * (patch - 0.5f);
            float alpha = Math.Clamp(openValley * slope * shore * (1f - sanctuary) * (variation + 0.35f * tread), 0f, 0.99f);

            float moss = SmoothRange(0.27f, 0.70f, patch) * (1f - tread * 0.78f);
            Vector3 dirt = Vector3.Lerp(new Vector3(0.80f, 0.73f, 0.62f), new Vector3(0.44f, 0.55f, 0.39f), moss);
            dirt *= new Vector3(0.74f) + 0.31f * surface.Color.ToVector3();
            var uv = new Vector2(p.X * 0.51f - p.Z * 0.23f + MathF.Sin(p.Z * 0.42f + patch * 2f) * 0.22f,
                p.Z * 0.57f + p.X * 0.21f + MathF.Sin(p.X * 0.45f - patch * 1.5f) * 0.19f);
            return new VertexPositionNormalColorTexture(p, surface.Normal, new Color(new Vector4(dirt, alpha)), uv);
        }

        private static float SmoothRange(float low, float high, float value)
        {
            float t = Math.Clamp((value - low) / (high - low), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static Color EvaluateBiomeColor(float x, float z, float h, Vector3 normal, float ao)
        {
            Color deepBedColor = new(26, 52, 64);
            Color wetShoreColor = new(132, 114, 92);
            Color valleyMossColor = new(66, 116, 72);
            Color uplandGrassColor = new(118, 126, 72);
            Color terracottaRock = new(184, 102, 68);
            Color goldenOchreStrata = new(218, 146, 94);
            Color plumShadowRock = new(96, 68, 84);
            Color highMesaCap = new(166, 130, 104);
            Color templeStone = new(156, 162, 174);
            Color templeTrim = new(198, 178, 142);

            float slope = 1f - Math.Clamp(normal.Y, 0f, 1f);
            float strataWave = 0.5f + 0.5f * MathF.Sin(h * 1.65f + MathF.Sin(x * 0.06f + z * 0.06f) * 1.4f);
            float strataSharp = strataWave * strataWave * (3f - 2f * strataWave);
            float microVar = 0.5f + 0.5f * MathF.Sin(x * 0.21f + z * 0.27f);

            // Lush canyon floor transitioning to warm sun-dried upland grass
            float elevationGrassT = Math.Clamp((h - 4.2f) / 9.5f, 0f, 1f);
            Color col = Color.Lerp(valleyMossColor, uplandGrassColor, Math.Clamp(elevationGrassT * 0.72f + microVar * 0.28f, 0f, 1f));

            // Winding ancient stone trail along the canyon axis
            float canyonCurve = MathF.Sin(z * 0.028f) * 14f;
            float pathDist = MathF.Abs(x - canyonCurve);
            float pathMask = SmoothBump(pathDist, 0f, 4.4f) * (1f - Math.Clamp(slope * 3.5f, 0f, 1f));
            if (h > WaterLevel + 0.9f && z > -78f && z < 86f && pathMask > 0.01f)
            {
                col = Color.Lerp(col, new Color(158, 134, 106), pathMask * 0.52f);
            }

            // Shoreline pebble sand & submerged basin
            if (h < WaterLevel + 1.8f)
            {
                float shoreT = Math.Clamp((h - (WaterLevel - 1.9f)) / 3.7f, 0f, 1f);
                Color wetBlend = Color.Lerp(deepBedColor, wetShoreColor, shoreT);
                float aboveWaterMask = Math.Clamp((h - (WaterLevel + 0.25f)) / 1.55f, 0f, 1f);
                col = Color.Lerp(wetBlend, col, aboveWaterMask);
            }

            // Stratified terracotta & ochre canyon cliffs with cool twilight crevices
            Color rockColor = Color.Lerp(terracottaRock, goldenOchreStrata, strataSharp);
            rockColor = Color.Lerp(rockColor, plumShadowRock, Math.Clamp(slope * 0.58f, 0f, 0.62f));
            float rockBlend = Math.Clamp((slope - 0.12f) / 0.26f, 0f, 1f);
            col = Color.Lerp(col, rockColor, rockBlend);

            // Sun-bleached mesa rim cap
            if (h > 19f)
            {
                float highT = Math.Clamp((h - 19f) / 13f, 0f, 1f);
                col = Color.Lerp(col, highMesaCap, highT * (1f - rockBlend * 0.40f));
            }

            // Northern temple arena stone plaza with concentric golden inlay ring
            float arenaDist = Vector2.Distance(new Vector2(x, z), new Vector2(0f, -92f));
            float arenaStoneMask = SmoothBump(arenaDist, 0f, 22f) * (1f - Math.Clamp(slope * 2.2f, 0f, 1f));
            if (arenaStoneMask > 0.01f)
            {
                float ringInlay = SmoothBump(MathF.Abs(arenaDist - 13.5f), 0f, 1.4f);
                Color plaza = Color.Lerp(templeStone, templeTrim, ringInlay * 0.72f + microVar * 0.14f);
                col = Color.Lerp(col, plaza, arenaStoneMask * 0.90f);
            }

            return new Color(col.R / 255f * ao, col.G / 255f * ao, col.B / 255f * ao, 1f);
        }

        public void DrawTerrain(GraphicsDevice gd, bool reflection = false)
        {
            if (TerrainVertexBuffer == null || TerrainIndexBuffer == null || TerrainPrimitiveCount <= 0)
                return;

            gd.SetVertexBuffer(TerrainVertexBuffer);
            gd.Indices = reflection ? _reflectionTerrainIndices : TerrainIndexBuffer;
            int count = reflection ? _reflectionTerrainTriangles : TerrainPrimitiveCount;
            gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, TerrainVertexBuffer.VertexCount, 0, count);
        }

        // Clip only whole end blocks; keep one contiguous draw with the original
        // winding, vertex buffer, and triangle order. Legacy callers without
        // a matching projection retain the public unculled path above.
        internal void DrawTerrain(GraphicsDevice gd, Matrix viewProjection)
        {
            if (_mainTerrainBounds == null || TerrainPrimitiveCount <= 0) return;
            LoamRange(_mainTerrainBounds, viewProjection, TerrainPrimitiveCount * 3, out int first, out int count);
            if (count <= 0) return;
            gd.SetVertexBuffer(TerrainVertexBuffer);
            gd.Indices = TerrainIndexBuffer;
            gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, TerrainVertexBuffer.VertexCount, first, count / 3);
        }

        // The reflected camera needs only the contiguous run of potentially visible
        // dry blocks. Keep the public unculled overload and original winding/order.
        internal void DrawReflectedTerrain(GraphicsDevice gd, Matrix reflectedViewProjection)
        {
            if (_reflectionTerrainBounds == null || _reflectionTerrainTriangles <= 0)
                return;
            int indexCount = _reflectionTerrainTriangles * 3;
            Span<Vector4> planes = stackalloc Vector4[6];
            SetClipPlanes(reflectedViewProjection, planes);
            int start = 0, end = _reflectionTerrainBounds.Length;
            TrimEnds(_reflectionTerrainBounds, planes, ref start, ref end);
            if (start == end) return;
            int leavesPerBlock = LoamBlockIndices / ReflectionLeafIndices;
            start *= leavesPerBlock;
            end = Math.Min(end * leavesPerBlock, _reflectionTerrainLeaves.Length);
            TrimEnds(_reflectionTerrainLeaves, planes, ref start, ref end);
            int first = Math.Min(start * ReflectionLeafIndices, indexCount);
            int count = Math.Min(end * ReflectionLeafIndices, indexCount) - first;
            if (count == 0) return;
            gd.SetVertexBuffer(TerrainVertexBuffer);
            gd.Indices = _reflectionTerrainIndices;
            gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, TerrainVertexBuffer.VertexCount,
                first, count / 3);
        }

        private static BoundingBox[] BuildLoamBounds(VertexPositionNormalColorTexture[] vertices, int[] indices, int count, int blockIndices = LoamBlockIndices)
        {
            var bounds = new BoundingBox[(count + blockIndices - 1) / blockIndices];
            var pad = new Vector3(0.05f); // Guard clipping roundoff at the edge of the frustum.
            for (int block = 0; block < bounds.Length; block++)
            {
                int first = block * blockIndices, end = Math.Min(first + blockIndices, count);
                Vector3 lo = vertices[indices[first]].Position, hi = lo;
                for (int i = first + 1; i < end; i++)
                {
                    Vector3 p = vertices[indices[i]].Position;
                    lo = Vector3.Min(lo, p);
                    hi = Vector3.Max(hi, p);
                }
                bounds[block] = new BoundingBox(lo - pad, hi + pad);
            }
            return bounds;
        }

        private static void LoamRange(BoundingBox[] bounds, Matrix m, int indexCount, out int first, out int count)
        {
            Span<Vector4> planes = stackalloc Vector4[6];
            SetClipPlanes(m, planes);
            int start = 0, end = bounds.Length;
            TrimEnds(bounds, planes, ref start, ref end);
            first = Math.Min(start * LoamBlockIndices, indexCount);
            count = Math.Min(end * LoamBlockIndices, indexCount) - first;
        }

        private static void TrimEnds(BoundingBox[] bounds, ReadOnlySpan<Vector4> planes, ref int start, ref int end)
        {
            while (start < end && OutsideLoam(bounds[start], planes)) start++;
            while (end > start && OutsideLoam(bounds[end - 1], planes)) end--;
        }

        private static void SetClipPlanes(Matrix m, Span<Vector4> planes)
        {
            // Inward-facing clip-space half-planes for XNA's row-vector matrix.
            planes[0] = new(m.M14 + m.M11, m.M24 + m.M21, m.M34 + m.M31, m.M44 + m.M41);
            planes[1] = new(m.M14 - m.M11, m.M24 - m.M21, m.M34 - m.M31, m.M44 - m.M41);
            planes[2] = new(m.M14 + m.M12, m.M24 + m.M22, m.M34 + m.M32, m.M44 + m.M42);
            planes[3] = new(m.M14 - m.M12, m.M24 - m.M22, m.M34 - m.M32, m.M44 - m.M42);
            planes[4] = new(m.M13, m.M23, m.M33, m.M43);
            planes[5] = new(m.M14 - m.M13, m.M24 - m.M23, m.M34 - m.M33, m.M44 - m.M43);
        }

        private static bool OutsideLoam(BoundingBox box, ReadOnlySpan<Vector4> planes)
        {
            foreach (Vector4 p in planes)
            {
                float x = p.X < 0 ? box.Min.X : box.Max.X;
                float y = p.Y < 0 ? box.Min.Y : box.Max.Y;
                float z = p.Z < 0 ? box.Min.Z : box.Max.Z;
                if (p.X * x + p.Y * y + p.Z * z + p.W < -0.001f) return true;
            }
            return false;
        }

        internal void DrawLoam(GraphicsDevice gd, BasicEffect effect, Texture2D texture, bool reflection = false)
        {
            IndexBuffer indices = reflection ? _reflectionLoamIndices : _loamIndices;
            if (_loamVertices == null || indices == null || texture == null || effect.Texture == texture)
                return;

            LoamRange(reflection ? _reflectionLoamBounds : _loamBounds, effect.World * effect.View * effect.Projection,
                indices.IndexCount, out int first, out int count);
            if (count == 0) return;

            Texture2D sandstone = effect.Texture;
            float power = effect.SpecularPower;
            Vector3 specular = effect.SpecularColor;
            DepthStencilState depth = gd.DepthStencilState;
            BlendState blend = gd.BlendState;
            try
            {
                effect.Texture = texture;
                effect.SpecularPower = 26f;
                effect.SpecularColor = specular * 0.27f;
                gd.DepthStencilState = _loamDepth;
                gd.BlendState = BlendState.NonPremultiplied;
                gd.SetVertexBuffer(_loamVertices);
                gd.Indices = indices;
                foreach (EffectPass pass in effect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, _loamVertices.VertexCount, first, count / 3);
                }
            }
            finally
            {
                effect.Texture = sandstone;
                effect.SpecularPower = power;
                effect.SpecularColor = specular;
                gd.DepthStencilState = depth;
                gd.BlendState = blend;
            }
        }

        internal bool LakeVisible(Matrix viewProjection)
        {
            if (_shoreReflection == null || _wetMinX > _wetMaxX) return false;
            // Waves move vertices vertically by at most .085 + .032 metres.
            // Test the occupied volume, not the mostly dry 92x92m grid.
            int commonPlanes = 63;
            for (int corner = 0; corner < 8 && commonPlanes != 0; corner++)
            {
                var world = new Vector3((corner & 1) == 0 ? _wetMinX : _wetMaxX,
                    WaterLevel + ((corner & 2) == 0 ? -0.118f : 0.118f),
                    (corner & 4) == 0 ? _wetMinZ : _wetMaxZ);
                Vector4 clip = Vector4.Transform(world, viewProjection);
                int planes = (clip.X < -clip.W ? 1 : 0) | (clip.X > clip.W ? 2 : 0)
                    | (clip.Y < -clip.W ? 4 : 0) | (clip.Y > clip.W ? 8 : 0)
                    | (clip.Z < 0f ? 16 : 0) | (clip.Z > clip.W ? 32 : 0);
                commonPlanes &= planes;
            }
            if (commonPlanes != 0) return false;
            // Reject only beyond a side plane: the overlay may use an adaptive
            // near plane while the reflected scene uses the ordinary projection.
            Span<Vector4> clipPlanes = stackalloc Vector4[6];
            SetClipPlanes(viewProjection, clipPlanes);
            var sides = clipPlanes.Slice(0, 4);
            foreach (BoundingBox patch in _reflectionPatches)
                if (!OutsideLoam(patch, sides)) return true;
            return false;
        }

        internal void DrawWaterReflection(GraphicsDevice gd, Vector3 eye, Matrix viewProjection)
        {
            if (_reflectionWaterIndices.Length == 0) return;
            // Every projected point lies on the same unperturbed plane. Form the four
            // homogeneous components together, keeping Transform's X,Y,Z,T sum order.
            var rowX = new System.Numerics.Vector4(viewProjection.M11, viewProjection.M12, viewProjection.M13, viewProjection.M14);
            var planeY = new System.Numerics.Vector4(viewProjection.M21, viewProjection.M22, viewProjection.M23, viewProjection.M24) * WaterLevel;
            var rowZ = new System.Numerics.Vector4(viewProjection.M31, viewProjection.M32, viewProjection.M33, viewProjection.M34);
            var shift = new System.Numerics.Vector4(viewProjection.M41, viewProjection.M42, viewProjection.M43, viewProjection.M44);
            for (int compact = 0; compact < _reflectionWaterSource.Length; compact++)
            {
                int i = _reflectionWaterSource[compact];
                ref var water = ref _animatedWaterVerts[i];
                float clipX, clipY, clipW;
                if (System.Numerics.Vector.IsHardwareAccelerated)
                {
                    var clip = rowX * water.Position.X + planeY + rowZ * water.Position.Z + shift;
                    clipX = clip.X; clipY = clip.Y; clipW = clip.W;
                }
                else
                {
                    var clip = Vector4.Transform(new Vector3(water.Position.X, WaterLevel, water.Position.Z), viewProjection);
                    clipX = clip.X; clipY = clip.Y; clipW = clip.W;
                }
                float reciprocal = 0.5f / MathF.Max(clipW, 0.65f);
                // The mirrored camera has the same projection on the plane.
                // Perturb the lookup with the slope of the moving water.
                var uv = new Vector2(0.5f + clipX * reciprocal + water.Normal.X * 0.12f,
                    0.5f - clipY * reciprocal - water.Normal.Z * 0.16f);

                float edge = MathF.Min(MathF.Min(uv.X, 1f - uv.X), MathF.Min(uv.Y, 1f - uv.Y));
                float feather = Math.Clamp((edge + 0.015f) * 23f, 0f, 1f);
                float nearFade = Math.Clamp((clipW - 0.70f) / 2.5f, 0f, 1f);
                // Keep the UV and position even for transparent vertices: their
                // neighbours still interpolate them. Only skip the unused Fresnel term.
                float weight = _shoreReflection[i];
                float opacity = 0f;
                if (weight != 0f && feather != 0f && nearFade != 0f)
                {
                    Vector3 toEye = Vector3.Normalize(eye - water.Position);
                    float incidence = Math.Clamp(Vector3.Dot(water.Normal, toEye), 0f, 1f);
                    float grazing = 1f - incidence;
                    float fresnel = grazing * grazing * grazing;
                    opacity = (0.08f + fresnel * 0.64f) * weight * feather * nearFade;
                }
                _reflectedWaterVerts[compact] = new VertexPositionColorTexture(water.Position,
                    new Color(0.85f, 0.91f, 0.94f, opacity), uv);
            }

            gd.DrawUserIndexedPrimitives(PrimitiveType.TriangleList, _reflectedWaterVerts, 0,
                _reflectedWaterVerts.Length, _reflectionWaterIndices, 0, _reflectionWaterIndices.Length / 3);
        }

        public void DrawWater(GraphicsDevice gd)
        {
            if (WaterVertexBuffer == null || WaterIndexBuffer == null || WaterPrimitiveCount <= 0)
                return;

            gd.SetVertexBuffer(WaterVertexBuffer);
            gd.Indices = WaterIndexBuffer;
            gd.DrawIndexedPrimitives(PrimitiveType.TriangleList, 0, 0, WaterVertexBuffer.VertexCount, 0, WaterPrimitiveCount);
        }

        // Read the very triangles just submitted by DrawWaterAnimated; the translucent
        // lake does not write the depth buffer used by the later rain pass.
        internal bool TryLakeSurfaceHeight(float x, float z, out float height)
        {
            height = WaterLevel;
            if (_animatedWaterVerts == null || x < LakeMinX || x > LakeMaxX || z < LakeMinZ || z > LakeMaxZ)
                return false;
            float u = (x - LakeMinX) * (WaterGridCells / (LakeMaxX - LakeMinX));
            float v = (z - LakeMinZ) * (WaterGridCells / (LakeMaxZ - LakeMinZ));
            int col = Math.Min((int)u, WaterGridCells - 1), row = Math.Min((int)v, WaterGridCells - 1);
            float fx = u - col, fz = v - row;
            int stride = WaterGridCells + 1, i = row * stride + col;
            float a = _animatedWaterVerts[i].Position.Y, d = _animatedWaterVerts[i + stride + 1].Position.Y;
            // Same i00-i11 diagonal as the two indexed water triangles.
            height = fx >= fz ? a + fx * (_animatedWaterVerts[i + 1].Position.Y - a)
                    + fz * (d - _animatedWaterVerts[i + 1].Position.Y)
                : a + fz * (_animatedWaterVerts[i + stride].Position.Y - a)
                    + fx * (d - _animatedWaterVerts[i + stride].Position.Y);
            return true;
        }

        /// <summary>
        /// Draws the subdivided lake surface with gentle animated UV flow &amp; surface wave undulation
        /// via DrawUserIndexedPrimitives (zero GC allocations and zero static VBO stall on mobile GLES).
        /// </summary>
        public void DrawWaterAnimated(GraphicsDevice gd, float elapsedTime)
        {
            if (_animatedWaterVerts == null || _animatedWaterIndices == null || WaterPrimitiveCount <= 0)
            {
                DrawWater(gd);
                return;
            }

            float driftU = elapsedTime * 0.045f;
            float driftV = elapsedTime * 0.070f;

            // Across this regular lake grid, a swell's X phase is shared by a
            // column and its Z phase by a row. Keep their exact coordinates and
            // arithmetic; the diagonal wind ripple still varies per vertex.
            const int stride = WaterGridCells + 1;
            Span<(float Sin, float Cos)> xSwell = stackalloc (float, float)[stride];
            Span<float> shiftedU = stackalloc float[stride];
            for (int col = 0; col < stride; col++)
            {
                xSwell[col] = MathF.SinCos(_animatedWaterVerts[col].Position.X * 0.32f + elapsedTime * 2.1f);
                shiftedU[col] = _waterUvAxis[col] + driftU;
            }

            for (int row = 0; row < stride; row++)
            {
                int start = row * stride;
                float shiftedV = _waterUvAxis[row] + driftV;
                var (sinZ, cosZ) = MathF.SinCos(_animatedWaterVerts[start].Position.Z * 0.28f - elapsedTime * 1.7f);
                for (int col = 0; col < stride; col++)
                {
                    int i = start + col;
                    Vector3 pos = _animatedWaterVerts[i].Position;
                    var (sinX, cosX) = xSwell[col];
                    var (windSin, windCos) = MathF.SinCos(0.55f * pos.X + 0.46f * pos.Z - elapsedTime * 2.5f);
                    const float swell = 0.085f;
                    const float wind = 0.032f;
                    float slopeX = swell * 0.32f * cosX * cosZ + wind * 0.55f * windCos;
                    float slopeZ = -swell * 0.28f * sinX * sinZ + wind * 0.46f * windCos;
                    _animatedWaterVerts[i].Position.Y = WaterLevel + swell * sinX * cosZ + wind * windSin;
                    _animatedWaterVerts[i].Normal = Vector3.Normalize(new Vector3(-slopeX, 1f, -slopeZ));
                    _animatedWaterVerts[i].TextureCoordinate = new Vector2(shiftedU[col], shiftedV);
                }
            }

            gd.DrawUserIndexedPrimitives(
                PrimitiveType.TriangleList,
                _animatedWaterVerts,
                0,
                _animatedWaterVerts.Length,
                _animatedWaterIndices,
                0,
                WaterPrimitiveCount);
        }

        public void Dispose()
        {
            TerrainVertexBuffer?.Dispose();
            TerrainVertexBuffer = null;

            TerrainIndexBuffer?.Dispose();
            TerrainIndexBuffer = null;
            TerrainPrimitiveCount = 0;
            _mainTerrainBounds = null;
            _reflectionTerrainIndices?.Dispose();
            _reflectionTerrainIndices = null;
            _reflectionTerrainTriangles = 0;
            _reflectionTerrainBounds = _reflectionTerrainLeaves = null;
            _loamVertices?.Dispose();
            _loamVertices = null;
            _loamIndices?.Dispose();
            _loamIndices = null;
            _reflectionLoamIndices?.Dispose();
            _reflectionLoamIndices = null;
            _loamBounds = _reflectionLoamBounds = null;
            _loamDepth?.Dispose();
            _loamDepth = null;
            Reflection.Dispose();
            _sunMist?.Dispose();
            _sunMist = null;
            _mistUnavailable = false;
            SunShadow = null;
            Dust?.Dispose();
            Dust = null;
            LightBloom?.Dispose();
            LightBloom = null;
            Storm?.Dispose();
            Storm = null;

            WaterVertexBuffer?.Dispose();
            WaterVertexBuffer = null;

            WaterIndexBuffer?.Dispose();
            WaterIndexBuffer = null;
            WaterPrimitiveCount = 0;

            _animatedWaterVerts = null;
            _animatedWaterIndices = null;
            _waterUvAxis = null;
            _reflectedWaterVerts = null;
            _reflectionWaterSource = _reflectionWaterIndices = null;
            _shoreReflection = null;
        }
    }
}
