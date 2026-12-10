using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.World;

namespace AetherfallFPS.Rendering
{
    // Orthogonal sections of the same baked light field. All sections share one atlas
    // and one draw. A transparent texel contains no scattered light.
    internal sealed class CanyonSunMist : IDisposable
    {
        private static readonly Vector3 Min = new(-41f, 2f, -72f);
        private static readonly Vector3 Size = new(82f, 48f, 164f);
        private const int Step = 4, Width = 85, Height = 55, Columns = 8;
        private readonly BasicEffect _effect;
        private readonly Texture2D _atlas;
        private readonly Section[] _sections;
        // Conservative occupied texel islands per original air sheet. Never re-triangulate the
        // sheets: a changed diagonal changes the rasterizer's interpolants in moving views.
        private readonly BoundingBox[][] _islands;
        private readonly Rectangle[] _clips;
        private readonly RasterizerState _crop = new() { CullMode=CullMode.None, ScissorTestEnable=true };
        private readonly int _airSections;
        private readonly int _usedSections, _sprayEnd;
        // The original 74 tiles leave six empty tiles in the final atlas row.
        // Each fits four isolated spray tiles, with the original air UVs unchanged.
        private const int SprayWidth = Width / 2, SprayHeight = Height / 2;
        private static readonly Vector3 SprayMin = new(10f, CanyonTerrain.WaterLevel, -12f);
        private static readonly Vector3 SpraySize = new(26f, 44f, 15f);
        private readonly VertexPositionColorTexture[] _vertices, _visible;
        private readonly struct Section
        {
            public readonly Vector3 Origin;
            public readonly int Axis;
            public Section(Vector3 origin, int axis) => (Origin, Axis) = (origin, axis);
        }

        public CanyonSunMist(GraphicsDevice gd, CanyonSunShadow shadows)
        {
            int count = 0;
            for (int axis = 0; axis < 3; axis++)
                count += Sections(axis);
            _airSections = count;
            int w = Columns * Width, h = (count + Columns - 1) / Columns * Height;
            for (int axis = 0; axis < 3; axis++)
                count += Sections(SpraySize, axis);
            count += 12; // Four X, three Y and five Z sections in the temple court.
            _sections = new Section[count];
            _islands = new BoundingBox[_airSections][];
            _clips = new Rectangle[count];
            _vertices = new VertexPositionColorTexture[count * 6];
            _visible = new VertexPositionColorTexture[_vertices.Length];
            var pixels = new Color[w * h];
            int slot = 0;
            for (int axis = 0; axis < 3; axis++)
            {
                Vector3 u = axis == 0 ? Vector3.UnitZ * Size.Z : Vector3.UnitX * Size.X;
                Vector3 v = axis == 1 ? Vector3.UnitZ * Size.Z : Vector3.UnitY * Size.Y;
                Vector3 span = axis == 0 ? Vector3.UnitX * Size.X : axis == 1 ? Vector3.UnitY * Size.Y : Vector3.UnitZ * Size.Z;
                int n = Sections(axis);
                for (int k = 0; k < n; k++, slot++)
                {
                    Vector3 origin = Min + span * ((k + 0.5f) / n);
                    _sections[slot] = new Section(origin, axis);
                    int start = (slot / Columns) * Height * w + (slot % Columns) * Width;
                    for (int y = 0; y < Height; y++)
                    for (int x = 0; x < Width; x++)
                    {
                        Vector3 p = origin + u * (x / (Width - 1f)) + v * (y / (Height - 1f));
                        float ground = MathF.Max(CanyonTerrain.WaterLevel, CanyonTerrain.SampleRenderedHeight(p.X, p.Z));
                        float altitude = p.Y - ground;
                        float edge = MathF.Min(MathF.Min(p.X - Min.X, Min.X + Size.X - p.X),
                            MathF.Min(p.Z - Min.Z, Min.Z + Size.Z - p.Z));
                        float taper = MathHelper.SmoothStep(0f, 1f, edge / 10f)
                            * MathHelper.SmoothStep(0f, 1f, (Min.Y + Size.Y - p.Y) / 10f);
                        float air = altitude <= 0f ? 0f : taper * MathF.Min(altitude * 0.9f, 1f)
                            * MathF.Exp(-altitude / 15f);
                        float sun = air <= 0f ? 0f : shadows.Visibility(p);
                        float density = air * sun;
                        // Wind crosses the exposed south saddle before the trail drops into the
                        // basin. Keep the lee shoulders and the distant haze intact, but leave
                        // the player a dark, clear foreground to read them against. Sculpt the
                        // existing world-space field: no camera-relative breathing or extra draw.
                        if (p.Z > 53f && altitude > 0f && altitude < 15f)
                        {
                            float along = MathHelper.SmoothStep(0f, 1f, (p.Z - 53f) / 18f);
                            float cross = MathHelper.SmoothStep(0f, 1f, (20f - MathF.Abs(p.X + (p.Z - 76f) * 0.12f)) / 13f);
                            float low = MathHelper.SmoothStep(0f, 1f, (15f - altitude) / 10f);
                            density *= 1f - 0.84f * along * cross * low;
                        }
                        // A shadow blocks the low sun, not the open sky. At the lake
                        // end of the rocky approach, cool skylight reveals the lightly
                        // suspended air behind the foreground trunks. Mix the two
                        // sources in the existing atlas; never cast light at the eye.
                        float fill = 0f;
                        if (air > 0f && sun < 1f && p.Z > 17f && p.Z < 48f &&
                            p.X > -17f && p.X < 13f && altitude > 1f && altitude < 15f)
                        {
                            float margin = MathF.Min(MathF.Min(p.Z - 17f, 48f - p.Z),
                                MathF.Min(p.X + 17f, 13f - p.X));
                            fill = .72f * (1f - sun) * MathHelper.SmoothStep(0f, 1f, margin / 8f)
                                * MathHelper.SmoothStep(0f, 1f, (altitude - 1f) / 3f)
                                * MathHelper.SmoothStep(0f, 1f, (15f - altitude) / 5f);
                        }
                        if (fill > 0f)
                        {
                            float fraction = fill / (sun + fill);
                            // Counter the warm vertex tint on the ambient component
                            // only. Do not re-tint shafts in direct light.
                            pixels[start + y * w + x] = new Color((int)(255f - 207f * fraction),
                                (int)(255f - 138f * fraction), 255, (int)(255f * air * (sun + fill)));
                        }
                        else
                            pixels[start + y * w + x] = new Color(255, 255, 255, (int)(255f * density));
                    }
                    // Each block encloses every bilinear sample influenced by a nonzero
                    // texel, enlarged by two texel centres to include roundoff at the edges.
                    var bounds = new System.Collections.Generic.List<BoundingBox>();
                    for (int by = 0; by < Height; by += 12)
                    for (int bx = 0; bx < Width; bx += 16)
                    {
                        int l=Width, t=Height, r=-1, b=-1;
                        for (int yy=by; yy<Math.Min(by+12,Height); yy++)
                        for (int xx=bx; xx<Math.Min(bx+16,Width); xx++)
                            if (pixels[start+yy*w+xx].A!=0)
                            { l=Math.Min(l,xx); r=Math.Max(r,xx); t=Math.Min(t,yy); b=Math.Max(b,yy); }
                        if(r<0) continue;
                        var lo = origin+u*(Math.Max(0,l-2)/(Width-1f))+v*(Math.Max(0,t-2)/(Height-1f));
                        var hi = origin+u*(Math.Min(Width-1,r+2)/(Width-1f))+v*(Math.Min(Height-1,b+2)/(Height-1f));
                        bounds.Add(new BoundingBox(lo,hi));
                    }
                    _islands[slot]=bounds.ToArray();
                    Vector2 uv0 = new(((slot % Columns) * Width + 0.5f) / w, ((slot / Columns) * Height + 0.5f) / h);
                    Vector2 uv1 = uv0 + new Vector2((Width - 1f) / w, (Height - 1f) / h);
                    int i = slot * 6;
                    _vertices[i] = new(origin, Color.White, uv0);
                    _vertices[i + 1] = new(origin + u, Color.White, new Vector2(uv1.X, uv0.Y));
                    _vertices[i + 2] = new(origin + v, Color.White, new Vector2(uv0.X, uv1.Y));
                    _vertices[i + 3] = _vertices[i + 2];
                    _vertices[i + 4] = _vertices[i + 1];
                    _vertices[i + 5] = new(origin + u + v, Color.White, uv1);
                }
            }
            _sprayEnd = BakeSpray(pixels, w, h, shadows);
            _usedSections = BakeCourt(pixels, w, h, _sprayEnd, shadows);
            _atlas = new Texture2D(gd, w, h);
            try
            {
                _atlas.SetData(pixels);
                _effect = new BasicEffect(gd) { TextureEnabled = true, VertexColorEnabled = true, Texture = _atlas };
            }
            catch { _atlas.Dispose(); throw; }
        }

        // Rasterize the same field into three intersecting stacks. It follows
        // the rendered bedrock chute's center line and only scatters light
        // above the ground. Sun-shadow visibility masks each sample. Static,
        // additive world sections need neither billboard rotation nor sorting.
        private int BakeSpray(Color[] pixels, int w, int h, CanyonSunShadow shadows)
        {
            // The outflow has thin glassy shelves between its steep whitewater.
            // Read the bed along the same curved centreline as the water sheet,
            // once at each metre. Use a short upstream footprint: droplets lifted
            // over the lip carry a little way down the current before settling.
            Span<float> lift = stackalloc float[27];
            for (int i = 0; i < lift.Length; ++i)
            {
                float x = SprayMin.X + i;
                float lo = MathF.Max(SprayMin.X, x - .5f);
                float hi = MathF.Min(SprayMin.X + SpraySize.X, x + 1.5f);
                float grade = (Bed(hi) - Bed(lo)) / (hi - lo);
                float cascade = MathHelper.SmoothStep(0f, 1f, (grade - .44f) / .85f);
                // Leave the impact plume at the lake mouth intact.
                float reach = MathHelper.SmoothStep(0f, 1f, (x - 15f) / 3f);
                lift[i] = 1f - .88f * reach * (1f - cascade);
            }
            static float Bed(float x)
            {
                float t = (36f - x) / 26f;
                float z = -6f + 2f * t + .38f * MathF.Sin(MathF.Tau * t);
                return CanyonTerrain.SampleRenderedHeight(x, z);
            }
            int slot = _airSections, emitted = _airSections;
            for (int axis = 0; axis < 3; axis++)
            {
                Vector3 u = axis == 0 ? Vector3.UnitZ * SpraySize.Z : Vector3.UnitX * SpraySize.X;
                Vector3 v = axis == 1 ? Vector3.UnitZ * SpraySize.Z : Vector3.UnitY * SpraySize.Y;
                Vector3 span = axis == 0 ? Vector3.UnitX * SpraySize.X
                    : axis == 1 ? Vector3.UnitY * SpraySize.Y : Vector3.UnitZ * SpraySize.Z;
                int n = Sections(SpraySize, axis);
                for (int k = 0; k < n; k++, slot++)
                {
                    Vector3 origin = SprayMin + span * ((k + 0.5f) / n);
                    int sub = slot - _airSections, tile = _airSections + sub / 4;
                    int x0 = (tile % Columns) * Width + (sub % 2) * SprayWidth;
                    int y0 = (tile / Columns) * Height + (sub / 2 % 2) * SprayHeight;
                    int left = SprayWidth, right = -1, top = SprayHeight, bottom = -1;
                    for (int y = 0; y < SprayHeight; y++)
                    for (int x = 0; x < SprayWidth; x++)
                    {
                        Vector3 p = origin + u * (x / (SprayWidth - 1f)) + v * (y / (SprayHeight - 1f));
                        float t = (36f - p.X) / 26f;
                        float axisZ = -6f + 2f * t + 0.38f * MathF.Sin(2f * MathF.PI * t);
                        float a = p.Y - MathF.Max(CanyonTerrain.WaterLevel, CanyonTerrain.SampleRenderedHeight(p.X, p.Z));
                        float side = (p.Z - axisZ) / (2f + 4f * t);
                        float above = (a - (1f + 1.8f * t)) / (2f + 3f * t);
                        float radius = 1f - side * side - above * above;
                        float alpha = 0f;
                        if (radius > 0f && a > 0f)
                        {
                            float ends = MathHelper.SmoothStep(0f, 1f, (36f - p.X) / 4f)
                                * MathHelper.SmoothStep(0f, 1f, (p.X - 10f) / 5f);
                            float cap = MathHelper.SmoothStep(0f, 1f, (SprayMin.Y + SpraySize.Y - p.Y) / 3f);
                            alpha = ends * cap * radius * radius * MathHelper.SmoothStep(0f, 1f, a / 1.3f)
                                * shadows.Visibility(p);
                        }
                        float index = Math.Clamp(p.X - SprayMin.X, 0f, lift.Length - 1f);
                        int i0 = Math.Min((int)index, lift.Length - 2);
                        int quantized = (int)(255f * alpha * MathHelper.Lerp(lift[i0], lift[i0 + 1], index - i0));
                        pixels[(y0 + y) * w + x0 + x] = new Color(255, 255, 255, quantized);
                        if (quantized != 0)
                        {
                            left = Math.Min(left, x); right = Math.Max(right, x);
                            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
                        }
                    }
                    // Don't rasterize empty sheets or transparent rectangles
                    // stretching all the way to the rim. Preserve one zero texel
                    // around nonzero data for the linear filter's footprint.
                    if (right < left) continue;
                    _sections[emitted] = new Section(origin, axis);
                    left = Math.Max(0, left - 1); right = Math.Min(SprayWidth - 1, right + 1);
                    top = Math.Max(0, top - 1); bottom = Math.Min(SprayHeight - 1, bottom + 1);
                    Vector3 corner = origin + u * (left / (SprayWidth - 1f)) + v * (top / (SprayHeight - 1f));
                    Vector3 du = u * ((right - left) / (SprayWidth - 1f));
                    Vector3 dv = v * ((bottom - top) / (SprayHeight - 1f));
                    Vector2 lo = new((x0 + left + 0.5f) / w, (y0 + top + 0.5f) / h);
                    Vector2 hi = new((x0 + right + 0.5f) / w, (y0 + bottom + 0.5f) / h);
                    int i = emitted++ * 6;
                    _vertices[i] = new(corner, Color.White, lo);
                    _vertices[i + 1] = new(corner + du, Color.White, new Vector2(hi.X, lo.Y));
                    _vertices[i + 2] = new(corner + dv, Color.White, new Vector2(lo.X, hi.Y));
                    _vertices[i + 3] = _vertices[i + 2];
                    _vertices[i + 4] = _vertices[i + 1];
                    _vertices[i + 5] = new(corner + du + dv, Color.White, hi);
                }
            }
            return emitted;
        }

        // Warm grazing sunlight catches the high dust above the eastern colonnade.
        // The three stacks sample one fixed volume, including the actual terrain and
        // masonry shadow bake. The walk through the middle and the receiver stay clear.
        // Reuse the remaining bottom 84 × 27 pixels of the last atlas tile; old UVs,
        // atlas dimensions and the single additive pass do not change.
        private int BakeCourt(Color[] pixels, int w, int h, int emitted, CanyonSunShadow shadows)
        {
            Vector3 min = new(3f, CanyonTerrain.DaisDatum + 12.5f, CanyonTerrain.DaisZ - 6f);
            Vector3 size = new(16f, 12f, 20f);
            const int tw = 14, th = 13;
            int tile = 0;
            for (int axis = 0; axis < 3; axis++)
            {
                Vector3 u = axis == 0 ? Vector3.UnitZ * size.Z : Vector3.UnitX * size.X;
                Vector3 v = axis == 1 ? Vector3.UnitZ * size.Z : Vector3.UnitY * size.Y;
                Vector3 span = axis == 0 ? Vector3.UnitX * size.X : axis == 1 ? Vector3.UnitY * size.Y : Vector3.UnitZ * size.Z;
                int n = Sections(size, axis);
                for (int k = 0; k < n; k++, tile++)
                {
                    Vector3 origin = min + span * ((k + 0.5f) / n);
                    int x0 = w - Width + (tile % 6) * tw;
                    int y0 = h - Height + SprayHeight + (tile / 6) * th;
                    bool covered = false;
                    for (int y = 0; y < th; y++)
                    for (int x = 0; x < tw; x++)
                    {
                        Vector3 p = origin + u * (x / (tw - 1f)) + v * (y / (th - 1f));
                        Vector3 q = (p - min) / size * 2f - Vector3.One;
                        float envelope = MathF.Max(0f, 1f - q.LengthSquared());
                        if (envelope <= 0f) { pixels[(y0 + y) * w + x0 + x] = new Color(255,255,255,0); continue; }
                        float clearance = p.Y - CanyonTerrain.SampleRenderedHeight(p.X, p.Z);
                        float density = envelope * MathHelper.SmoothStep(0f, 1f, clearance / 1.5f) * shadows.Visibility(p);
                        byte a = (byte)Math.Clamp((int)(255f * density), 0, 255);
                        pixels[(y0 + y) * w + x0 + x] = new Color(255, 255, 255, (int)a);
                        covered |= a != 0;
                    }
                    if (!covered) continue;
                    _sections[emitted] = new Section(origin, axis);
                    Vector2 lo = new((x0 + 0.5f) / w, (y0 + 0.5f) / h);
                    Vector2 hi = new((x0 + tw - 0.5f) / w, (y0 + th - 0.5f) / h);
                    int i = emitted++ * 6;
                    _vertices[i] = new(origin, Color.White, lo);
                    _vertices[i + 1] = new(origin + u, Color.White, new Vector2(hi.X, lo.Y));
                    _vertices[i + 2] = new(origin + v, Color.White, new Vector2(lo.X, hi.Y));
                    _vertices[i + 3] = _vertices[i + 2];
                    _vertices[i + 4] = _vertices[i + 1];
                    _vertices[i + 5] = new(origin + u + v, Color.White, hi);
                }
            }
            return emitted;
        }

        // Conservatively bound projection of the occupied islands. A box that crosses
        // the eye plane fails open unless entirely outside one homogeneous clip plane.
        private static Rectangle Clip(BoundingBox[] islands, int axis, Matrix vp, Rectangle viewport)
        {
            float l=1f, r=-1f, t=1f, b=-1f;
            foreach(var box in islands)
            {
                Vector3 lo=box.Min, hi=box.Max;
                Vector3 du=axis==0?new Vector3(0,0,hi.Z-lo.Z):new Vector3(hi.X-lo.X,0,0);
                Vector4 a=Vector4.Transform(new Vector4(lo,1),vp), d=Vector4.Transform(new Vector4(hi,1),vp);
                Vector4 x=Vector4.Transform(new Vector4(lo+du,1),vp), y=Vector4.Transform(new Vector4(hi-du,1),vp);
                const float guard=.002f;
                if (MathF.Max(MathF.Max(a.W,x.W),MathF.Max(y.W,d.W)) < -guard ||
                    MathF.Max(MathF.Max(a.X+a.W,x.X+x.W),MathF.Max(y.X+y.W,d.X+d.W)) < -guard ||
                    MathF.Max(MathF.Max(a.W-a.X,x.W-x.X),MathF.Max(y.W-y.X,d.W-d.X)) < -guard ||
                    MathF.Max(MathF.Max(a.Y+a.W,x.Y+x.W),MathF.Max(y.Y+y.W,d.Y+d.W)) < -guard ||
                    MathF.Max(MathF.Max(a.W-a.Y,x.W-x.Y),MathF.Max(y.W-y.Y,d.W-d.Y)) < -guard) continue;
                if(MathF.Min(MathF.Min(a.W,x.W),MathF.Min(y.W,d.W))<=guard) return viewport;
                Acc(a);Acc(x);Acc(y);Acc(d);
                if(l<=-1 && r>=1 && t<=-1 && b>=1) return viewport;
            }
            if(l>r||t>b)return Rectangle.Empty;
            // Convert NDC to top-left viewport coordinates with an extra guard pixel.
            int x0=Math.Max(0,(int)MathF.Floor((Math.Clamp(l,-1f,1f)*.5f+.5f)*viewport.Width)-2),
                x1=Math.Min(viewport.Width,(int)MathF.Ceiling((Math.Clamp(r,-1f,1f)*.5f+.5f)*viewport.Width)+2);
            int y0=Math.Max(0,(int)MathF.Floor((.5f-Math.Clamp(b,-1f,1f)*.5f)*viewport.Height)-2),
                y1=Math.Min(viewport.Height,(int)MathF.Ceiling((.5f-Math.Clamp(t,-1f,1f)*.5f)*viewport.Height)+2);
            return new Rectangle(viewport.X+x0,viewport.Y+y0,x1-x0,y1-y0);
            void Acc(Vector4 p) { float px=p.X/p.W, py=p.Y/p.W;
                l=MathF.Min(l,px);r=MathF.Max(r,px);t=MathF.Min(t,py);b=MathF.Max(b,py); }
        }

        private static int Sections(Vector3 extent, int axis) =>
            (int)MathF.Ceiling((axis == 0 ? extent.X : axis == 1 ? extent.Y : extent.Z) / Step);

        private static int Sections(int axis) => (int)MathF.Ceiling((axis == 0 ? Size.X : axis == 1 ? Size.Y : Size.Z) / Step);

        public void Draw(GraphicsDevice gd, Vector3 eye, Vector3 forward, Matrix view, Matrix projection, bool storm, float flash)
        {
            float alignment = MathF.Max(0f, Vector3.Dot(forward, AetherfallRendererAssets.ToSunDirection));
            float scatter = (0.024f + 0.078f * alignment * alignment) * (storm ? 0.76f : 1f);
            // This field is lit by the storm sky, not by the warm key. Give its
            // blue fill a positive response to the same strike as the terrain;
            // the shared sunlight pass still dims everywhere else. The authored
            // peak keeps these channels within byte range even facing a section.
            Vector3 court = new Vector3(66f, 93f, 121f)
                + new Vector3(136f, 224f, 286f) * flash;
            Rectangle full=gd.Viewport.Bounds;
            Matrix vp=view*projection;
            int count = 0, firstSpray = 0, sprayVertices = 0;
            for (int i = 0; i < _usedSections; i++)
            {
                var s = _sections[i];
                float component = s.Axis == 0 ? forward.X : s.Axis == 1 ? forward.Y : forward.Z;
                Vector3 offset = eye - s.Origin;
                float distance = MathF.Abs(s.Axis == 0 ? offset.X : s.Axis == 1 ? offset.Y : offset.Z);
                // Section intersections per metre scale with |direction|; multiplying by
                // |direction| makes the three families integrate to sum(direction^2) = 1.
                // Keep the smoothly varying, common scattering scale in the effect.
                // Rounding its product into a byte instead snapped whole slice
                // families together during a subpixel turn. Atlas alpha stays
                // independent so this also works with integer-target blending.
                float weight = MathF.Abs(component) * MathHelper.SmoothStep(0f, 1f, distance / 5f);
                int red = (int)MathF.Round(255f * weight);
                if (red == 0) continue;
                Rectangle clip=i<_airSections?Clip(_islands[i],s.Axis,vp,full):full;
                if(clip.Width==0 || clip.Height==0)continue;
                _clips[count/6]=clip;
                Color tint = new(red, (int)MathF.Round((storm ? 186f : 174f) * weight),
                    (int)MathF.Round((storm ? 131f : 96f) * weight), 255);
                // Fine droplets on the east chute scatter a paler light than
                // the golden dust elsewhere. Both keep the same global key
                // intensity, weather attenuation and lightning response.
                if (i >= _airSections && i < _sprayEnd)
                {
                    if (sprayVertices == 0) firstSpray = count;
                    sprayVertices += 6;
                    tint = new Color((int)MathF.Round((storm ? 180f : 234f) * weight),
                        (int)MathF.Round((storm ? 212f : 238f) * weight), red, 255);
                }
                else if (storm && i >= _sprayEnd)
                {
                    // The high eastern court is exposed to the rain. Wash out the
                    // coarse amber dust that is visible there when dry; retain a
                    // little cool skylight in that same occluded volume. Keep the
                    // golden valley air and the separate chute spray untouched.
                    tint = new Color((int)MathF.Round(court.X * weight),
                        (int)MathF.Round(court.Y * weight), (int)MathF.Round(court.Z * weight), 255);
                }
                for (int j = 0; j < 6; j++)
                {
                    var vertex = _vertices[i * 6 + j];
                    vertex.Color = tint;
                    _visible[count++] = vertex;
                }
            }
            if (count == 0) return;
            gd.DepthStencilState = DepthStencilState.DepthRead;
            gd.RasterizerState = RasterizerState.CullNone;
            gd.BlendState = BlendState.Additive;
            gd.SamplerStates[0] = SamplerState.LinearClamp;
            _effect.View = view;
            _effect.Projection = projection;
            _effect.DiffuseColor = Vector3.One * (scatter * (1f - 0.42f * flash));
            foreach (var pass in _effect.CurrentTechnique.Passes)
            {
                pass.Apply();
                var oldClip=gd.ScissorRectangle;
                gd.RasterizerState=_crop;
                for(int at=0;at<count;)
                {
                    var clip=_clips[at/6];
                    int end=Math.Min(at+8*6,count);
                    // Amortize state changes across eight neighboring surviving sheets.
                    for(int j=at+6;j<end;j+=6) clip=Rectangle.Union(clip,_clips[j/6]);
                    while(end<count && clip==full && _clips[end/6]==full) end+=6;
                    gd.ScissorRectangle=clip;
                    gd.DrawUserPrimitives(PrimitiveType.TriangleList,_visible,at,(end-at)/3);
                    at=end;
                }
                gd.RasterizerState=RasterizerState.CullNone;
                gd.ScissorRectangle=oldClip;
            }
            // The cool sky flash also backlights suspended droplets at the falls.
            // The old flash term attenuates warm sunlight; it is not a substitute
            // for light scattered from the storm sky. Reuse only the visible spray
            // sections (already depth-tested, with the original baked coverage).
            // No draw between strikes or for a chute entirely behind the eye.
            if (storm && flash > 0f && sprayVertices > 0 &&
                Vector3.Dot(SprayMin + SpraySize * .5f - eye, forward) >
                    -.5f * (MathF.Abs(forward.X) * SpraySize.X + MathF.Abs(forward.Y) * SpraySize.Y +
                        MathF.Abs(forward.Z) * SpraySize.Z))
            {
                _effect.DiffuseColor = new Vector3(.16f, .27f, .40f) * flash;
                foreach (var pass in _effect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    gd.DrawUserPrimitives(PrimitiveType.TriangleList, _visible, firstSpray, sprayVertices / 3);
                }
            }
        }

        public void Dispose() { _crop.Dispose(); _effect.Dispose(); _atlas.Dispose(); }
    }
}
