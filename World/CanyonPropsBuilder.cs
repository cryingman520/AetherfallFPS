using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.Rendering;
using AetherfallFPS.Camera;

namespace AetherfallFPS.World
{
    public readonly struct CylinderCollider
    {
        public readonly Vector3 BasePosition;
        public readonly float Radius;
        public readonly float Height;

        public CylinderCollider(Vector3 basePosition, float radius, float height)
        {
            BasePosition = basePosition;
            Radius = radius;
            Height = height;
        }
    }

    /// <summary>
    /// Builds and renders all static M1 Twilight Canyon landmarks &amp; environmental props in minimal batched draw calls:
    /// - Northern Ancient Temple Arena (octagonal dais, 8 stone pillars, entrance torii/arch, glowing rotating Aether Beacon)
    /// - Mid-Valley Ruin Archway &amp; Outpost Obelisks
    /// - Cascading Cliffside Waterfall feeding the central lake
    /// - ~85 layered twilight pine trees &amp; ~45 sandstone boulders
    /// - Ground contact shadow discs + cylinder collision list for pillars and large rocks
    /// </summary>
    public sealed class CanyonPropsBuilder : IDisposable, ICameraNearBounds
    {
        private static readonly bool SanctuaryCrown =
            Environment.GetEnvironmentVariable("AETHERFALL_SANCTUARY_CROWN") != "0";
        private static readonly bool SanctuaryInlay =
            Environment.GetEnvironmentVariable("AETHERFALL_SANCTUARY_INLAY") != "0";
        internal static readonly bool BasinBypassEnabled =
            Environment.GetEnvironmentVariable("AETHERFALL_BASIN_BYPASS") != "0";
        private static readonly bool BasinStoneFaces =
            Environment.GetEnvironmentVariable("AETHERFALL_BASIN_STONE_FACES") != "0";
        internal const float BasinBypassStartZ = 53.4f, BasinBypassEndZ = 29.8f;
        public static readonly Vector3 TempleCenterXZ = new(0f, 0f, CanyonTerrain.DaisZ);
        public static readonly Vector3 WaypointCenterXZ = new(MathF.Sin(48f * 0.028f) * 14f, 0f, 48f);

        private const int OpaqueBlockTriangles = 128;
        private BoundingBox[] _stoneBlocks, _woodBlocks, _rockBlocks;
        private StaticGpuMesh _ruinStoneMesh;
        private StaticGpuMesh _foliageMesh;
        private StaticGpuMesh _sandstoneMesh;
        private StaticGpuMesh _pineNeedles;
        private AlphaTestEffect _pineNeedleEffect;
        private readonly List<(int start, int end, BoundingBox box)> _needleTrees = new(86);
        private StaticGpuMesh _shadowDiscMesh;
        private StaticGpuMesh _beaconCrystalMesh;
        private StaticGpuMesh _waterfallMesh;
        private readonly List<(int start, int end, BoundingBox box)> _grassBands = new();
        private StaticGpuMesh _groundCover;
        private BasicEffect _groundCoverEffect;
        internal CanyonApproach Approach { get; } = new();

        internal const float WalkerRadius = 0.58f;
        private readonly ProceduralPineGenerator.GroundFoot[] _pineFeet = new ProceduralPineGenerator.GroundFoot[36];
        private int _firstPineCollider;
        private readonly Dictionary<int, float> _closePineBark = new();
        // Only resolve an exposed lip for a separate stone; a cluster requires a union
        // of all contacting shells rather than letting a newly raised foot hit another side.
        private readonly List<(CylinderCollider Rock, RoundedSandstone.Soffit Mesh)> _clearRockLips = new();
        private int _descendingRock = -1;
        private Vector2 _lastDescentXZ;
        private readonly Dictionary<int, RoundedSandstone.Soffit> _boulderSoffits = new();
        private readonly List<CylinderCollider> _colliders = new(112);

        public Vector3 BeaconWorldPosition { get; private set; }
        public Vector3 WaypointWorldPosition { get; private set; }
        public IReadOnlyList<CylinderCollider> Colliders => _colliders;
        // The original movement cylinders (and their upper-band ray behavior) stay
        // intact. Only the added stone courses contribute these bounded visibility faces.
        private readonly List<(Vector2[] rim, Vector3 min, Vector3 max)> _templeCourses = new(10);
        private readonly (Vector2 Center, float Radius)[] _templeContacts = new (Vector2, float)[10];
        internal ReadOnlySpan<(Vector2 Center, float Radius)> TempleContacts => _templeContacts;

        // Bed the original mid-valley contact shadows into terrain vertex colors.
        // A horizontal translucent disc clips through these steep approaches.
        private readonly List<(Vector2 Center, float Radius)> _ruinContacts = new(13);
        internal IReadOnlyList<(Vector2 Center, float Radius)> RuinContacts => _ruinContacts;

        // Pine roots darken the terrain itself, not a horizontal plane through sloping ground.
        private readonly List<(Vector2 Center, float Radius)> _pineContacts = new(86);
        internal IReadOnlyList<(Vector2 Center, float Radius)> PineContacts => _pineContacts;

        // Bake the boulders' contact shade into the ground and loam, not a flat
        // translucent disk hanging above a downslope or vanishing into the bank.
        private readonly List<(Vector2 Center, float Radius)> _boulderContacts = new(46);
        internal IReadOnlyList<(Vector2 Center, float Radius)> BoulderContacts => _boulderContacts;

        // These contacts have a different authored opacity from the northern ruins.
        // Store them on the same terrain triangles rather than projecting flat fans.
        private readonly List<(Vector2 Center, float Radius)> _sunspireContacts = new(7);
        internal IReadOnlyList<(Vector2 Center, float Radius)> SunspireContacts => _sunspireContacts;

        internal void Build(GraphicsDevice gd, CanyonSunShadow sunShadow)
        {
            Dispose();
            _colliders.Clear();
            _ruinContacts.Clear();
            _pineContacts.Clear();
            _boulderContacts.Clear();
            _sunspireContacts.Clear();

            var stoneBuilder = new MeshBuilder();
            var foliageBuilder = new MeshBuilder();
            var sandstoneBuilder = new MeshBuilder();
            var needles = new MeshBuilder();
            var shadowBuilder = new MeshBuilder();
            var beaconBuilder = new MeshBuilder();
            var waterfallBuilder = new MeshBuilder();

            BuildNorthernTempleSanctuary(stoneBuilder, shadowBuilder, beaconBuilder);
            AddUplinkSocket(stoneBuilder);
            BuildMidValleyRuins(stoneBuilder, shadowBuilder);
            BuildSunspireWaystation(stoneBuilder, shadowBuilder);
            if (BasinBypassEnabled)
                AddBasinBypassStones(stoneBuilder);
            BuildCanyonWaterfall(waterfallBuilder);
            BuildForestAndBoulders(foliageBuilder, sandstoneBuilder, needles, shadowBuilder);
            AddSignalInductionSill(stoneBuilder);
            AddOverlookHearth(sandstoneBuilder, foliageBuilder);
            Approach.Build(gd, stoneBuilder, foliageBuilder, sandstoneBuilder, shadowBuilder, _colliders);
            foreach (var entry in _boulderSoffits)
            {
                var rock = _colliders[entry.Key];
                bool clear = true;
                for (int j = 0; j < _colliders.Count; ++j)
                {
                    if (j == entry.Key) continue;
                    var other = _colliders[j];
                    float dx = rock.BasePosition.X - other.BasePosition.X;
                    float dz = rock.BasePosition.Z - other.BasePosition.Z;
                    float clearance = 2f * rock.Radius + other.Radius + WalkerRadius;
                    if (dx * dx + dz * dz < clearance * clearance) { clear = false; break; }
                }
                if (clear) _clearRockLips.Add((rock, entry.Value));
            }

            stoneBuilder.CastShadows(sunShadow);
            foliageBuilder.CastShadows(sunShadow);
            sandstoneBuilder.CastShadows(sunShadow);
            stoneBuilder.ReceiveShadows(sunShadow);
            foliageBuilder.ReceiveShadows(sunShadow);
            sandstoneBuilder.ReceiveShadows(sunShadow);
            needles.ReceiveShadows(sunShadow);

            var groundBuilder = new MeshBuilder();
            CanyonGroundCover.Build(groundBuilder, _grassBands);
            groundBuilder.ReceiveShadows(sunShadow);
            _groundCover = groundBuilder.BuildGpuMesh(gd);

            _stoneBlocks = stoneBuilder.IndexedBlockBounds(OpaqueBlockTriangles);
            _woodBlocks = foliageBuilder.IndexedBlockBounds(OpaqueBlockTriangles);
            _rockBlocks = sandstoneBuilder.IndexedBlockBounds(OpaqueBlockTriangles);
            _ruinStoneMesh = stoneBuilder.BuildGpuMesh(gd);
            _foliageMesh = foliageBuilder.BuildGpuMesh(gd);
            _sandstoneMesh = sandstoneBuilder.BuildGpuMesh(gd);
            _pineNeedles = needles.BuildUnlitGpuMesh(gd);
            _pineNeedleEffect = new AlphaTestEffect(gd)
            {
                World = Matrix.Identity,
                VertexColorEnabled = true,
                AlphaFunction = CompareFunction.Greater,
                ReferenceAlpha = 95,
                Texture = PineNeedleMaterial.Build(gd)
            };
            _shadowDiscMesh = shadowBuilder.BuildGpuMesh(gd);
            _beaconCrystalMesh = beaconBuilder.BuildGpuMesh(gd);
            _waterfallMesh = waterfallBuilder.BuildGpuMesh(gd);
        }

        // A segmented induction sill marks the line that wakes the Signal Gate.
        // The nested brass traces point down-canyon. These are passive ground
        // contacts, not glowing lamps or an extra barrier on the walking route.
        // A cold watch-fire by the overlook: a broken stone ring, wind-scoured ash
        // and split charcoal. No flame or glow: the Signal Gate remains the first
        // active light. All pieces sit on the shoulder outside the walking lane.
        private static void AddOverlookHearth(MeshBuilder stone, MeshBuilder carbon)
        {
            const float ox = 10.4f, oz = 86.4f;
            var ash = new Color(75,97,116);
            var ashEdge = new Color(107,124,129);
            const int sectors = 45;
            for (int i = 0; i < sectors; i++)
            {
                var a = AshRim(i); var b = AshRim((i + 1) % sectors);
                // A middle band keeps the ash from reading as a uniformly dark disk.
                Ash(P(Vector2.Zero,.019f), P(b*.61f,.018f), P(a*.61f,.018f), ash,ash,ash);
                Ash(P(a*.61f,.018f),P(b*.61f,.018f),P(b,.010f),ash,ash,ashEdge);
                Ash(P(a*.61f,.018f),P(b,.010f),P(a,.010f),ash,ashEdge,ashEdge);
            }
            // The near-side gap and the two displaced stones break the perfect ring.
            for (int i = 0; i < 10; i++)
            {
                if (i == 2 || i == 3) continue;
                float angle = i * MathF.Tau / 10f;
                var c = new Vector2(.68f*MathF.Cos(angle), .57f*MathF.Sin(angle));
                Piece(c,.215f,.147f,.100f + .026f*(i%3), angle+1.40f,
                    new Color(101,87,75),new Color(164-i%3*10,145-i%3*8,119-i%3*5),i);
            }
            Piece(new(.07f,.72f),.18f,.12f,.09f,-.2f,new(98,82,69),new(147,126,99),3);
            Piece(new(-.40f,.69f),.15f,.11f,.07f,.63f,new(95,80,67),new(145,122,98),6);
            Cinder(new(.065f,.12f),.43f,.076f,.083f,.48f,0);
            Cinder(new(-.08f,-.125f),.36f,.075f,.074f,-.61f,1);
            Cinder(new(-.32f,.20f),.17f,.054f,.044f,-.88f,2);

            // A cold fire leaves split charcoal, not three more faceted cobbles.
            // Make the longitudinal cleft part of the surface. Its dark trough
            // and two ash lips share edges, so the split cannot flicker as a decal.
            void Cinder(Vector2 c, float length, float width, float height, float yaw, int seed)
            {
                Vector2 along = new(MathF.Cos(yaw),MathF.Sin(yaw)), across = new(-along.Y,along.X);
                const int edges = 9, spans = 3;
                Vector3 Point(int j,int k)
                {
                    float t = j / (float)spans;
                    Vector2 edge = k switch {
                        0 => new(-.83f,-.23f), 1 => new(-.98f,.23f), 2 => new(-.75f,.74f),
                        3 => new(-.26f,.99f), 4 => new(-.02f,.43f), 5 => new(.27f,.93f),
                        6 => new(.74f,.67f), 7 => new(.95f,.18f), _ => new(.76f,-.23f) };
                    float taper = .82f + .16f * MathF.Sin(t * MathF.PI);
                    // Splintered terminations and a meandering check, not a perfect extrusion.
                    float chipped = j == 0 ? .032f*((k+seed*3)%4) :
                        j == spans ? -.035f*((2*k+seed)%5) : 0f;
                    float crack = k>=3 && k<=5 ? .11f*MathF.Sin(2.4f*j+seed) : 0f;
                    var v = c + along*(length*(-1f+2f*t+chipped)) +
                        across*(width*(edge.X*taper+crack));
                    return P(v,height*edge.Y*(.84f+.12f*MathF.Sin(2.0f*t+seed*.87f)));
                }
                for(int j=0;j<spans;j++) for(int k=0;k<edges;k++)
                {
                    int n=(k+1)%edges;
                    Color shade=k switch {
                        2 => new(131,145,156), 3 => new(62,61,64), 4 => new(50,54,58),
                        5 => new(129,142,151), 1 or 6 => new(73,79,84), _ => new(43,46,50) };
                    var a=Point(j,k); var b=Point(j,n); var d=Point(j+1,k); var e=Point(j+1,n);
                    Skin(a,b,e,shade); Skin(a,e,d,shade);
                }
                for(int side=0;side<=1;side++)
                {
                    int j=side*spans;
                    // Keep each cap's fan centre below the cleft valley.
                    var hub=P(c+along*((side==0?-.926f:.93f)*length),height*.19f);
                    for(int k=0;k<edges;k++)
                    {
                        var a=Point(j,k);var b=Point(j,(k+1)%edges);
                        Color end=k is 3 or 4 ? new(61,54,50) : new(102,87,75);
                        if(side==0) Skin(hub,b,a,end); else Skin(hub,a,b,end);
                    }
                }
                void Skin(Vector3 a,Vector3 b,Vector3 d,Color t)
                {
                    // Use the existing matte granular batch: soot is neither
                    // dressed masonry nor a polished water-collecting slab.
                    Vector2 U(Vector3 w) {
                        var offset = new Vector2(w.X-ox,w.Z-oz)-c;
                        return new(.18f+.9f*Vector2.Dot(offset,along),
                            .15f+1.45f*Vector2.Dot(offset,across));
                    }
                    carbon.AddTriangle(a,b,d,Vector3.Normalize(Vector3.Cross(b-a,d-a)),t,t,t,U(a),U(b),U(d));
                }
            }
            // The ash bed has no masonry units; keep its existing position and
            // feathered tone and use the world-space granular surface instead.
            void Ash(Vector3 a,Vector3 b,Vector3 c,Color ca,Color cb,Color cc)
            {
                static Vector2 U(Vector3 w) => new((w.X-ox)*1.26f, (w.Z-oz)*1.26f);
                Color Soot(Vector3 v,Color ramp) {
                    float x=v.X-ox,z=v.Z-oz;
                    float wave=.5f+.5f*MathF.Sin(12f*x+3.7f*z)*MathF.Cos(9.2f*z-1.1f*x);
                    return Color.Lerp(ramp,new Color(169,182,192),wave*.60f);
                }
                carbon.AddTriangle(a,b,c,Vector3.Cross(b-a,c-a),Soot(a,ca),Soot(b,cb),Soot(c,cc),U(a),U(b),U(c));
            }

            static Vector2 AshRim(int i)
            {
                float a = i * MathF.Tau / sectors;
                // Break the deposit into feathered tongues below the old rim radius.
                float r = .80f + .071f*MathF.Sin(3f*a+.56f) + .047f*MathF.Cos(7f*a+.2f)
                    + .022f*((i*7)%4);
                return new Vector2(.96f*r*MathF.Cos(a),.78f*r*MathF.Sin(a));
            }
            static Vector3 P(Vector2 local, float y)
            {
                float x = ox + local.X, z = oz + local.Y;
                return new(x,CanyonTerrain.SampleRenderedHeight(x,z)+y,z);
            }
            void Piece(Vector2 c,float rx,float rz,float h,float yaw,Color foot,Color worn,int seed)
            {
                float co=MathF.Cos(yaw), si=MathF.Sin(yaw);
                var radial=Vector2.Normalize(c);
                float baseY=CanyonTerrain.SampleRenderedHeight(ox+c.X,oz+c.Y);
                var grainOrigin=new Vector2(.217f*seed,.371f*seed);
                float perimeter=0f;
                for(int k=0;k<6;k++) perimeter+=(Edge((k+1)%6)-Edge(k)).Length();
                int repeats=Math.Max(1,(int)MathF.Round(1.6f*perimeter));
                float course=0f;
                for(int k=0;k<6;k++)
                {
                    var a=Edge(k);var b=Edge((k+1)%6);
                    var topA=P(c+a*.74f,h*.67f);var topB=P(c+b*.74f,h*.67f);
                    var lowA=P(c+a,-.029f);var lowB=P(c+b,-.029f);
                    var ridge=P(c+new Vector2(rx*.13f*co,rx*.13f*si),h);
                    float ua=course*repeats/perimeter;
                    course+=(b-a).Length();
                    float ub=k==5 ? repeats : course*repeats/perimeter;
                    Face(ridge,topB,topA,worn,worn,worn,true,0f,0f,0f);
                    Face(topA,topB,lowB,worn,worn,foot,false,ua,ub,ub);
                    Face(topA,lowB,lowA,worn,foot,foot,false,ua,ub,ua);

                    // Retain the sandstone rain response and its baked shadows.
                    // The side grain follows the circumference and vertical relief instead
                    // of collapsing over steep faces. Only the fire-facing edge is smoked.
                    void Face(Vector3 v0,Vector3 v1,Vector3 v2,Color c0,Color c1,Color c2,bool cap,float u0,float u1,float u2)
                    {
                        Vector2 Local(Vector3 v)=>new(v.X-ox-c.X,v.Z-oz-c.Y);
                        Vector2 UV(Vector3 v,float u) {
                            var q=Local(v);
                            return grainOrigin+(cap ? 1.6f*new Vector2(co*q.X+si*q.Y,co*q.Y-si*q.X)
                                : new Vector2(u,1.6f*(v.Y-baseY)));
                        }
                        Color Patina(Vector3 v,Color original) {
                            float facing=MathHelper.Clamp(.28f-2.7f*Vector2.Dot(Local(v),radial),0f,.72f);
                            return Color.Lerp(original,new Color(68,62,58),facing);
                        }
                        stone.AddTriangle(v0,v1,v2,Vector3.Cross(v1-v0,v2-v0),
                            Patina(v0,c0),Patina(v1,c1),Patina(v2,c2),UV(v0,u0),UV(v1,u1),UV(v2,u2));
                    }
                }
                Vector2 Edge(int k)
                {
                    float a=k*MathF.Tau/6f, r=.91f+.025f*((seed+k*3)%6);
                    float x=rx*r*MathF.Cos(a),z=rz*r*MathF.Sin(a);
                    return new(x*co-z*si,x*si+z*co);
                }
            }
        }

        private static void AddSignalInductionSill(MeshBuilder stone)
        {
            const int sections = 12;
            const float pitch = .465f, joint = .012f;
            ReadOnlySpan<float> v = stackalloc float[] { -.55f, -.49f, -.37f, -.27f,
                -.12f, .14f, .25f, .37f, .49f, .55f };
            ReadOnlySpan<Color> tone = stackalloc Color[] {
                new(74,71,70), new(120,112,97), new(207,167,98), new(79,91,92),
                new(99,137,138), new(79,91,92), new(184,148,92), new(120,112,97), new(74,71,70) };
            for (int j = 0; j < sections; j++)
            {
                float xl = (j - sections / 2) * pitch + joint;
                float xr = xl + pitch - 2f * joint;
                for (int k = 0; k < tone.Length; k++)
                {
                    Vector3 a = Corner(xl,v[k]), b = Corner(xl,v[k+1]),
                        c = Corner(xr,v[k+1]), d = Corner(xr,v[k]);
                    // The two copper buses and the glazed central insulator are laid
                    // into the stone. Their material cannot contain the host's mortar
                    // lines; follow each chevron laterally rather than projecting Z.
                    bool insert = k is 2 or 4 or 6;
                    Tri(a,b,c,tone[k],insert); Tri(a,c,d,tone[k],insert);
                    Bed(a,b); Bed(c,d);
                    if (k == 0) Bed(d,a);
                    if (k + 1 == tone.Length) Bed(b,c);
                }
            }

            // Every exposed joint turns down into the terrain: no sliver of sky or
            // bare soil can show beneath the copper edge at glancing angles.
            void Bed(Vector3 a, Vector3 b)
            {
                Vector3 inset = Vector3.Up * .035f;
                Color dark = new(67,61,58);
                Tri(a,a-inset,b-inset,dark); Tri(a,b-inset,b,dark);
            }

            // The offset follows the graded triangles rather than a flat world plane.
            // Across each joint it breaks cleanly, like separate bedded ceramic blocks.
            static Vector3 Corner(float x, float v)
            {
                float z = CanyonApproach.TriggerZ + (MathF.Abs(x) - 1.4f) * .31f + v;
                return new Vector3(x, CanyonTerrain.SampleRenderedHeight(x,z) + .020f, z);
            }
            static Vector2 Uv(Vector3 p, bool insert)
            {
                if (!insert) return new(p.X * .45f, p.Z * .45f);
                float across = p.Z - CanyonApproach.TriggerZ - (MathF.Abs(p.X) - 1.4f) * .31f;
                return new(.161f + p.X * .028f, .137f + across * .075f);
            }
            void Tri(Vector3 a, Vector3 b, Vector3 c, Color t, bool insert = false)
            {
                Vector3 normal = Vector3.Cross(b-a,c-a);
                stone.AddTriangle(a,b,c,normal,t,t,t,Uv(a,insert),Uv(b,insert),Uv(c,insert));
            }
        }

        internal static float BasinBypassCenterX(float z)
        {
            float u = Math.Clamp((BasinBypassStartZ - z) / (BasinBypassStartZ - BasinBypassEndZ), 0f, 1f);
            // The rock's overhanging visual lobes extend beyond its cylinder.
            // Give that shoulder extra clearance, not just the collision proxy.
            float skirt = CanyonRelief.Smooth(31.5f, 35.0f, z) * (1f - CanyonRelief.Smooth(36.5f, 39.4f, z));
            return -0.72f - 0.95f * MathF.Sin(MathF.PI * u) + 0.18f * u - 0.66f * skirt;
        }

        internal static bool BasinSightlinePine(int seed, Vector3 basePosition)
        {
            if (!BasinBypassEnabled)
                return false;

            // Only these original seeded trunks overlap the marked trail
            // or the two observed recovery sightlines. Verify their XZ anchors as
            // well as IDs so another tree is never cut after a layout change.
            Vector2 anchor;
            switch (seed)
            {
                case 31: anchor = new Vector2(-3.3466f, 53.3366f); break; // Southern entrance to the west bypass.
                case 74: anchor = new Vector2(2.1456f, 25.6585f); break;
                case 78: anchor = new Vector2(-0.0293f, 35.3179f); break;
                case 81: anchor = new Vector2(0.8518f, 34.3091f); break;
                default: return false;
            }
            return Vector2.DistanceSquared(new Vector2(basePosition.X, basePosition.Z), anchor) <= 0.20f * 0.20f;
        }

        private static void AddBasinBypassStones(MeshBuilder stone)
        {
            // The lowest dry lane skirts the west of the Sun-Spire, its fallen
            // stones, and the large initial boulder near (3.3, 36.1). Mark that
            // old footpath without placing new upright silhouettes or cover.
            ReadOnlySpan<float> zs = stackalloc float[] { 53.08f, 50.42f, 47.71f, 44.83f, 42.12f, 39.33f, 36.61f, 33.38f, 30.43f };
            ReadOnlySpan<Vector2> shape = stackalloc Vector2[]
            {
                new(-0.03f, 0.73f), new(0.35f, 0.16f), new(0.32f, -0.35f),
                new(0.09f, -0.58f), new(-0.34f, -0.44f), new(-0.39f, 0.13f)
            };
            Color rim = new(123, 111, 109);
            Color limestone = new(239, 219, 179);
            Color weathered = new(204, 181, 151);
            Color mineral = new(162, 224, 211);
            Color paleNose = new(230, 215, 178);
            for (int i = 0; i < zs.Length; i++)
            {
                float z = zs[i];
                Vector2 forward = Vector2.Normalize(new Vector2(BasinBypassCenterX(z - 0.10f)
                    - BasinBypassCenterX(z + 0.10f), -0.20f));
                Vector2 right = new(-forward.Y, forward.X);
                float stagger = (i % 3 - 1) * 0.22f;
                Vector2 center = new Vector2(BasinBypassCenterX(z), z) + right * stagger;
                float size = 0.84f + ((i * 7) % 5) * 0.064f;
                Color core = i == 0 || i == 5 || i == 8 ? mineral : limestone;
                Color tip = i == 0 || i == 5 || i == 8 ? mineral : paleNose;

                for (int side = 0; side < shape.Length; side++)
                {
                    Vector2 a = Dress(shape[side] * size), b = Dress(shape[(side + 1) % shape.Length] * size);
                    Vector2 midA = a * 0.5f, midB = b * 0.5f, edge = (a + b) * 0.5f;
                    Color colorA = side == 0 ? weathered : rim;
                    Color colorB = side == shape.Length - 1 ? weathered : rim;
                    // These are worn stone faces, not screen-space arrows. A
                    // pale forward shoulder and subdued heel preserve direction
                    // in fog and at a grazing angle without raising the markers.
                    if (BasinStoneFaces)
                    {
                        colorA = Color.Lerp(colorA, tip, Nose(a.Y));
                        colorB = Color.Lerp(colorB, tip, Nose(b.Y));
                    }
                    Color midColorA = Color.Lerp(core, colorA, 0.35f);
                    Color midColorB = Color.Lerp(core, colorB, 0.35f);
                    Color edgeColor = Color.Lerp(colorA, colorB, 0.5f);
                    // Split each patch and sample actual rendered ground (not the
                    // unsnapped terrain equation) for non-floating, flush stones
                    // on the bend. These triangles remain in the ruin stone batch.
                    Facet(Vector2.Zero, midA, midB, core, midColorA, midColorB);
                    Facet(midA, a, edge, midColorA, colorA, edgeColor);
                    Facet(midA, edge, midB, midColorA, edgeColor, midColorB);
                    Facet(midB, edge, b, midColorB, edgeColor, colorB);
                    // The crown sits three centimetres above the path. Bury a
                    // battered edge instead of leaving a sheet of daylight
                    // between the marker and the ground at grazing angles.
                    BedEdge(a, edge, colorA, edgeColor);
                    BedEdge(edge, b, edgeColor, colorB);
                }

                static Vector2 Dress(Vector2 v) =>
                    BasinStoneFaces ? new Vector2(v.X, v.Y * (v.Y > 0f ? 1.16f : 1.04f)) : v;

                static float Nose(float y) => 0.72f * MathHelper.SmoothStep(0f, 1f, Math.Clamp(y / 0.73f, 0f, 1f));

                void Facet(Vector2 a, Vector2 b, Vector2 c, Color ca, Color cb, Color cc)
                {
                    Vector3 pa = Point(a), pb = Point(b), pc = Point(c);
                    Vector3 normal = Vector3.Cross(pb - pa, pc - pa);
                    if (normal.Y < 0f)
                        normal = -normal;
                    stone.AddTriangle(pa, pb, pc, normal, ca, cb, cc, Uv(a), Uv(b), Uv(c));
                }

                Vector3 Point(Vector2 local)
                {
                    Vector2 p = center + right * local.X + forward * local.Y;
                    return new Vector3(p.X, CanyonTerrain.SampleRenderedHeight(p.X, p.Y) + 0.030f, p.Y);
                }

                void BedEdge(Vector2 a, Vector2 b, Color ca, Color cb)
                {
                    Vector3 ta = Point(a), tb = Point(b);
                    // The half-edge subdivision is shared with the top. Sample
                    // its foot on the same rendered terrain, not a tangent plane.
                    Vector3 fa = Point(a * 1.045f) - Vector3.Up * .049f;
                    Vector3 fb = Point(b * 1.045f) - Vector3.Up * .049f;
                    Vector3 outward = (ta + tb) * .5f - Point(Vector2.Zero);
                    outward.Y = 0f;
                    Vector3 normal = Vector3.Cross(tb - ta, fa - ta);
                    if (Vector3.Dot(normal, outward) < 0f) normal = -normal;
                    Color foot = new(105, 96, 90);
                    stone.AddQuad(ta, tb, fb, fa, normal, ca, cb, foot, foot,
                        Uv(a), Uv(b), Uv(b) + new Vector2(0f, .003f),
                        Uv(a) + new Vector2(0f, .003f));
                }

                // Reuse the fine grained interior of an existing ashlar block;
                // avoid repeating its hard mortar joints in foot-sized details.
                static Vector2 Uv(Vector2 local) => new(0.148f + 0.08f * local.X, 0.130f + 0.06f * local.Y);
            }
        }

        // The square plinths project past the round movement padding at their corners.
        // Register the same oriented boxes that are drawn; never widen the player collider.
        private readonly (Vector3 Center, Vector3 Half, Vector3 X, Vector3 Z)[] _nearStoneBoxes =
            new (Vector3, Vector3, Vector3, Vector3)[10];
        private int _nearStoneCount;

        float ICameraNearBounds.LimitNearPlane(Vector3 eye, Vector3 forward, Vector3 right,
            float tanX, float tanY, float nominal)
        {
            float reach = nominal * MathF.Sqrt(1f + tanX * tanX + tanY * tanY);
            // The ring reaches 19.8 m; the entrance piers reach 23.7 m to the south.
            if (MathF.Abs(eye.X - TempleCenterXZ.X) > 20f + reach ||
                MathF.Abs(eye.Z - TempleCenterXZ.Z) > 24f + reach)
                return nominal;

            Vector3 up = Vector3.Cross(right, forward);
            float best = nominal;
            for (int i = 0; i < _nearStoneCount; i++)
            {
                var box = _nearStoneBoxes[i];
                Vector3 offset = eye - box.Center;
                if (MathF.Abs(offset.Y) > box.Half.Y + reach ||
                    MathF.Abs(offset.X) > 2f + reach || MathF.Abs(offset.Z) > 2f + reach)
                    continue;
                // At view depth z, all points of the visible cone are eye + z *
                // (forward +/- right*tanX +/- up*tanY). Any one separated box slab
                // is proof that the entire cone is clear up to its first possible entry.
                float first = MathF.Max(Slab(box.X, box.Half.X), Slab(box.Z, box.Half.Z));
                first = MathF.Max(first, Slab(Vector3.Up, box.Half.Y));
                best = MathF.Min(best, MathF.Max(0.04f, first * 0.998f));

                float Slab(Vector3 axis, float half)
                {
                    float coord = Vector3.Dot(offset, axis);
                    float gap = MathF.Abs(coord) - half;
                    if (gap <= 0f) return 0f;
                    float approach = -MathF.CopySign(1f, coord) * Vector3.Dot(forward, axis) +
                        tanX * MathF.Abs(Vector3.Dot(right, axis)) + tanY * MathF.Abs(Vector3.Dot(up, axis));
                    return approach > 0f ? gap / approach : float.PositiveInfinity;
                }
            }
            return best;
        }

        internal BoundingBox TempleRainLintel { get; private set; }
        internal BoundingBox ShoreRainLintel { get; private set; }
        private static readonly Vector3 ShoreLintelHalf = new(6.8f, 0.80f, 1.20f);

        private void BuildNorthernTempleSanctuary(MeshBuilder stone, MeshBuilder shadows, MeshBuilder beacon)
        {
            float cx = TempleCenterXZ.X;
            float cz = TempleCenterXZ.Z;
            float baseH = CanyonTerrain.DaisDatum;
            _nearStoneCount = 0;

            Color stoneDark = new(108, 114, 128);
            Color stoneMid = new(156, 160, 172);
            Color stoneGold = new(218, 178, 116);

            // Both broad treads use the same world-space masonry pitch. A
            // normalized cap would magnify one texture across the entire plaza.
            const float daisTilesPerMetre = 0.18f;
            // Close the masonry rings at the first corner, without stretching the tread UVs.
            stone.AddTaperedCylinder(new Vector3(cx, baseH - 0.6f, cz), CanyonTerrain.DaisLowerFoot, CanyonTerrain.DaisLowerTop, 1.25f, 8, stoneDark, stoneMid, true, MathF.PI / 8f, 0.25f, capTilesPerMetre: daisTilesPerMetre, sideUvRepeats: 16);
            stone.AddTaperedCylinder(new Vector3(cx, baseH + 0.65f, cz), CanyonTerrain.DaisUpperFoot, CanyonTerrain.DaisUpperTop, 0.75f, 8, stoneMid, stoneGold, true, MathF.PI / 8f, 0.30f, capTilesPerMetre: daisTilesPerMetre, sideUvRepeats: 15);

            // The original low altar and its cover descend with the paved court.
            // The levitating beacon keeps its skyline; leave the Warden's line
            // of sight clear between the crystal and the altar.
            AddSolarAltar(stone, new Vector3(cx, baseH + 1.4f, cz), stoneDark, stoneMid, stoneGold);
            _colliders.Add(new CylinderCollider(new Vector3(cx, baseH, cz), 2.35f, 4.0f));

            BeaconWorldPosition = new Vector3(cx, baseH + CanyonTerrain.DaisExcavation + 7.2f, cz);

            // Rotating crystal built in local space around (0,0,0) so it spins cleanly in Draw()
            AddCutAetherEmitter(beacon);
            AddBeaconReceiverVanes(beacon);

            // 8 Monumental Temple Columns encircling the arena
            const int pillarCount = 8;
            const float ringRadius = 17.8f;

            for (int i = 0; i < pillarCount; i++)
            {
                float angle = (i / (float)pillarCount) * MathF.Tau + MathF.PI / 8f;
                float px = cx + MathF.Cos(angle) * ringRadius;
                float pz = cz + MathF.Sin(angle) * ringRadius;
                float py = CanyonTerrain.SampleHeight(px, pz);

                // Leave two southern pillars intact as a grand frame; weather some side columns for ruin character
                bool broken = (i == 2 || i == 6);
                float height = broken ? 5.8f : 11.4f;

                // Cut the footing beneath every terrain triangle under the old slab.
                const float radius = 1.45f;
                float floor = py;
                float[] xs = CanyonTerrain.LightPatchAxis(true, px - radius, px + radius);
                float[] zs = CanyonTerrain.LightPatchAxis(false, pz - radius, pz + radius);
                for (int iz = 0; iz < zs.Length; iz += 2)
                    for (int ix = 0; ix < xs.Length; ix += 2)
                        floor = MathF.Min(floor, CanyonTerrain.SampleRenderedHeight(xs[ix], zs[iz]));
                floor -= 0.04f;
                float rise = py - floor + 0.02f;
                var rim = new Vector2[32];
                stone.AddTaperedCylinder(new Vector3(px, floor, pz), radius, radius, rise,
                    rim.Length, stoneDark, stoneDark, true, angle, 0.45f, rim);
                _templeCourses.Add((rim, new Vector3(px - radius, floor, pz - radius),
                    new Vector3(px + radius, floor + rise, pz + radius)));
                AddNearStoneBox(new Vector3(px, py + 0.55f, pz), new Vector3(2.8f, 1.1f, 2.8f), angle, 0.45f, i == 1 || i == 2);
                // Two complete masonry repeats close the vertical joint without
                // changing the established course height or the shaft silhouette.
                var shaftFoot = new Vector3(px, py + 1.1f, pz);
                if (i == 1 || i == 2)
                    AddProcessionalShaft(stone, shaftFoot, height, broken ? .96f : .88f, angle, stoneDark, stoneMid);
                else
                    stone.AddTaperedCylinder(shaftFoot, 1.08f, broken ? .96f : .88f, height, 8, stoneDark, stoneMid, true, angle, .35f, sideUvRepeats: 2);

                if (!broken)
                {
                    // Capital + golden rune crown
                    AddSanctuaryCapital(stone, new Vector3(px, py + 1.1f + height, pz), angle, stoneMid, stoneGold);
                }

                else
                {
                    // The short shafts lost different sides of their final course.
                    // Their broken lips never extend beyond the original movement/ray cylinders.
                    AddFracturedCourse(stone, new Vector3(px, py + 1.1f + height, pz), angle, i == 6, stoneMid);
                }

                _templeContacts[i] = (new Vector2(px, pz), 3.4f);
                _colliders.Add(new CylinderCollider(new Vector3(px, py, pz), 1.45f, height + 2.0f));
            }

            // Grand Southern Entrance Archway facing the player across the lake
            float gateZ = cz + 22.5f;
            float leftX = cx - 5.6f;
            float rightX = cx + 5.6f;
            float leftY = CanyonTerrain.SampleHeight(leftX, gateZ);
            float rightY = CanyonTerrain.SampleHeight(rightX, gateZ);
            float lintelY = MathF.Max(leftY, rightY) + 10.6f;

            AddGateCourse(leftX, leftY);
            AddGateCourse(rightX, rightY);
            AddNearStoneBox(new Vector3(leftX, leftY + 5.3f, gateZ), new Vector3(2.4f, 10.8f, 2.4f), 0f, 0.35f, gatePier: true);
            AddNearStoneBox(new Vector3(rightX, rightY + 5.3f, gateZ), new Vector3(2.4f, 10.8f, 2.4f), 0f, 0.35f, gatePier: true);
            // From the basin, these mirrored bronze sun-feathers identify the
            // temple threshold before the receiver itself comes into view.
            AddThresholdFeather(stone, leftX, leftY, gateZ, 1f);
            AddThresholdFeather(stone, rightX, rightY, gateZ, -1f);
            var lintelCenter = new Vector3(cx, lintelY + 1.0f, gateZ);
            var lintelSize = new Vector3(16.4f, 2.1f, 3.0f);
            TempleRainLintel = new BoundingBox(lintelCenter - lintelSize * .5f, lintelCenter + lintelSize * .5f);
            AddMeridianLintel(stone, lintelCenter, lintelSize * 0.5f, stoneMid, stoneGold);
            AddWingedArchitrave(stone, new Vector3(cx, lintelY + 2f, gateZ), stoneDark, stoneMid, stoneGold);
            if (SanctuaryCrown)
                AddBrokenHorizonCrown(stone, new Vector3(cx, lintelY + 3.04f, gateZ));
            if (SanctuaryInlay)
                AddMeridianInlay(stone, new Vector3(cx, baseH, cz));

            // These contacts sit on the same sloped ground as the eight column contacts.
            _templeContacts[pillarCount] = (new Vector2(leftX, gateZ), 3.2f);
            _templeContacts[pillarCount + 1] = (new Vector2(rightX, gateZ), 3.2f);
            _colliders.Add(new CylinderCollider(new Vector3(leftX, leftY, gateZ), 1.55f, 11.5f));
            _colliders.Add(new CylinderCollider(new Vector3(rightX, rightY, gateZ), 1.55f, 11.5f));

            void AddNearStoneBox(Vector3 center, Vector3 size, float yaw, float uvTile, bool processional = false, bool gatePier = false)
            {
                Matrix rotation = Matrix.CreateRotationY(yaw);
                _nearStoneBoxes[_nearStoneCount++] = (center, size * 0.5f, rotation.Right, rotation.Backward);
                if (gatePier)
                    AddStoppedGatePier(stone, center, size, stoneDark, stoneMid, uvTile);
                else if (processional)
                    AddWeatheredPlinth(stone, center, size, yaw, stoneDark, stoneMid, uvTile);
                else
                    stone.AddBox(center, size, yaw, stoneDark, stoneMid, uvTile);
            }

            // Bed each square pier on a recessed square course. Its four corners
            // are inside the original collision cylinder; the opening stays clear.
            void AddGateCourse(float x, float y)
            {
                const float cornerRadius = 1.53f, halfBounds = 1.09f;
                float top = y - 0.08f; // overlap the existing pier bottom by 2 cm
                float floor = top;
                float[] xs = CanyonTerrain.LightPatchAxis(true, x - halfBounds, x + halfBounds);
                float[] zs = CanyonTerrain.LightPatchAxis(false, gateZ - halfBounds, gateZ + halfBounds);
                for (int iz = 0; iz < zs.Length; iz += 2)
                    for (int ix = 0; ix < xs.Length; ix += 2)
                        floor = MathF.Min(floor, CanyonTerrain.SampleRenderedHeight(xs[ix], zs[iz]));
                floor -= 0.04f;
                float rise = top - floor;
                var rim = new Vector2[4];
                stone.AddTaperedCylinder(new Vector3(x, floor, gateZ), cornerRadius, cornerRadius, rise,
                    rim.Length, stoneDark, stoneDark, true, MathF.PI / 4f, 0.35f, rim);
                _templeCourses.Add((rim, new Vector3(x - halfBounds, floor, gateZ - halfBounds),
                    new Vector3(x + halfBounds, floor + rise, gateZ + halfBounds)));
            }
        }

        // A worn hollow course on the two processional plinths. The upper cap,
        // lower bed and all eight outside corners stay registered with the old
        // stones. The chisel-cut throat and drip lip are parts of one closed shell,
        // not decal strips that can flicker across the paving during a walk.
        private static void AddWeatheredPlinth(MeshBuilder stone, Vector3 center, Vector3 size,
            float yaw, Color low, Color high, float pitch)
        {
            Vector3 half = size * .5f;
            Matrix rot = Matrix.CreateRotationY(yaw);
            ReadOnlySpan<float> level = stackalloc float[] { 0f, .15f, .23f, .31f, .39f, .51f, .64f, .75f, .82f, 1f };
            ReadOnlySpan<float> setback = stackalloc float[] { 0f, 0f, .032f, .025f, .125f, .145f, .12f, .055f, 0f, 0f };
            Color edge = Color.Lerp(high, new Color(205,184,150), .52f);
            Color recess = Color.Lerp(low, new Color(95,104,92), .60f);
            ReadOnlySpan<Color> tone = stackalloc Color[] { low, low, high, edge, recess, recess, low, high, edge, high };
            Vector3 At(int k, float y, float inset)
            {
                float x = (k==0 || k==3 ? -1f:1f)*(half.X-inset);
                float z = (k<2 ? -1f:1f)*(half.Z-inset);
                return center + Vector3.Transform(new Vector3(x,y,z),rot);
            }
            float ux = MathF.Max(.25f, size.X*pitch), uz = MathF.Max(.25f, size.Z*pitch);
            stone.AddQuad(At(0,half.Y,0),At(1,half.Y,0),At(2,half.Y,0),At(3,half.Y,0),
                Vector3.Up,high,ux,uz);
            stone.AddQuad(At(0,-half.Y,0),At(3,-half.Y,0),At(2,-half.Y,0),At(1,-half.Y,0),
                Vector3.Down,low,ux,uz);
            for (int side=0;side<4;side++)
            {
                int k=(side+1)&3;
                for(int j=0;j<level.Length-1;j++)
                {
                    float y=-half.Y+size.Y*level[j], h=-half.Y+size.Y*level[j+1];
                    Vector3 a=At(k,y,setback[j]), b=At(side,y,setback[j]),
                        c=At(side,h,setback[j+1]), d=At(k,h,setback[j+1]);
                    Vector3 n=Vector3.Normalize(Vector3.Cross(b-a,d-a));
                    Vector3 outward=(a+b)*.5f-center; outward.Y=0f;
                    if(Vector3.Dot(n,outward)<0f) n=-n;
                    float v0=(1f-level[j])*size.Y*pitch, v1=(1f-level[j+1])*size.Y*pitch;
                    // One wrap per side so the masonry meets on all four mitred corners.
                    stone.AddQuad(a,b,c,d,n,tone[j],tone[j],tone[j+1],tone[j+1],
                        new(0,v0),new(1,v0),new(1,v1),new(0,v1));
                }
            }
        }

        // A stopped chamfer on each upright reveals the threshold's square section
        // when seen obliquely. Leave both ends square to bed the lintel and footing;
        // the feather still keys into the original broad south face.
        private static void AddStoppedGatePier(MeshBuilder stone, Vector3 center, Vector3 size,
            Color low, Color high, float pitch)
        {
            var half = size * .5f;
            var ring = new Vector3[2, 8];
            ReadOnlySpan<float> height = stackalloc float[] { 0f, .70f, 1.17f, size.Y-1.08f, size.Y-.61f, size.Y };
            ReadOnlySpan<float> cut = stackalloc float[] { 0f, 0f, .235f, .235f, 0f, 0f };
            for (int j=0;j<height.Length;j++)
            {
                int r=j&1; float d=cut[j], y=height[j]-half.Y, x=half.X, z=half.Z;
                ring[r,0]=center+new Vector3(-x+d,y,z); ring[r,1]=center+new Vector3(x-d,y,z);
                ring[r,2]=center+new Vector3(x,y,z-d); ring[r,3]=center+new Vector3(x,y,-z+d);
                ring[r,4]=center+new Vector3(x-d,y,-z); ring[r,5]=center+new Vector3(-x+d,y,-z);
                ring[r,6]=center+new Vector3(-x,y,-z+d); ring[r,7]=center+new Vector3(-x,y,z-d);
                if (j==0)
                {
                    stone.AddQuad(ring[r,5],ring[r,0],ring[r,1],ring[r,4],Vector3.Down,low,size.X*pitch,size.Z*pitch);
                    continue;
                }
                if (j==height.Length-1)
                    stone.AddQuad(ring[r,5],ring[r,4],ring[r,1],ring[r,0],Vector3.Up,high,size.X*pitch,size.Z*pitch);
                for (int edge=0;edge<8;edge++)
                {
                    int next=(edge+1)&7;
                    var a=ring[1-r,edge]; var b=ring[1-r,next];
                    var c=ring[r,next]; var e=ring[r,edge];
                    Face(a,b,c); Face(a,c,e);
                    void Face(Vector3 a0,Vector3 b0,Vector3 c0)
                    {
                        Vector3 n=Vector3.Cross(b0-a0,c0-a0);
                        if(n.LengthSquared()<1e-12f)return; // square runout closes in a single triangle
                        n.Normalize();
                        Vector3 ray=(a0+b0+c0)/3f-center;ray.Y=0;
                        if(Vector3.Dot(n,ray)<0f)n=-n;
                        Vector2 U(Vector3 v)
                        {
                            var k=v-center;
                            float u=edge switch {0=>k.X+x,2=>z-k.Z,4=>x-k.X,6=>k.Z+z,
                                _ => .47f + Vector3.Dot(k,Vector3.Normalize(new Vector3(-n.Z,0f,n.X)))};
                            return new Vector2(u*pitch,(half.Y-k.Y)*pitch);
                        }
                        Color C(Vector3 v) => Color.Lerp(low,high,MathHelper.Clamp((v.Y-center.Y+half.Y)/size.Y,0f,1f));
                        stone.AddTriangle(a0,b0,c0,n,C(a0),C(b0),C(c0),U(a0),U(b0),U(c0));
                    }
                }
            }
        }

        // An inlaid stalk with three split vanes on the original south pier face.
        // The backs key into its stone; even the tallest ridge lies inside the
        // established post collision cylinder. No opening or floor geometry moves.
        private static void AddThresholdFeather(MeshBuilder stone, float x, float y, float z, float handed)
        {
            Color patina = new(76, 126, 129), bronze = new(186, 135, 81), sun = new(239, 196, 120);
            // Each chased leaf is a shallow four-sided boss, not stacked transparent quads.
            Leaf(new(-.23f, 2.48f), new(-.34f, 5.3f), new(-.14f, 8.92f), new(-.13f, 5.18f), patina, bronze);
            for (int j = 0; j < 3; j++)
            {
                float root = 3.1f + 1.47f*j, reach = .68f - .09f*j;
                Leaf(new(-.135f, root), new(.095f, root+1.12f), new(reach, root+2.12f),
                    new(reach-.12f, root+1.02f), bronze, sun);
            }
            void Leaf(Vector2 a, Vector2 b, Vector2 c, Vector2 d, Color edge, Color crest)
            {
                // Each hammered leaf folds around a recessed midrib. Both lips
                // lie below the old pyramid's surface; the outline still keys
                // into the pier and there is no floating decal along the fold.
                Vector2 mid = (a+b+c+d)*.25f;
                Vector2 left = Vector2.Lerp(mid,b,.19f), right = Vector2.Lerp(mid,d,.19f);
                var groove = Color.Lerp(patina, new Color(64,78,74), .58f);
                Fan(a); Fan(c);
                void Fan(Vector2 end)
                {
                    Face(end,b,left,-.015f,.107f,edge,crest);
                    Face(end,left,mid,.107f,.045f,crest,groove);
                    Face(end,mid,right,.045f,.107f,groove,crest);
                    Face(end,right,d,.107f,-.015f,crest,edge);
                }
                Vector3 P(Vector2 v,float depth) => new(x+v.X*handed,y+v.Y,z+1.2f+depth);
                // Keep the metal inside one fine mineral tile, not the mortar
                // joints at the scale of the masonry pier immediately behind it.
                Vector2 U(Vector2 v) => new(.146f + v.X*.036f,.136f - (v.Y-5f)*.009f);
                void Face(Vector2 v,Vector2 w,Vector2 t,float dw,float dt,Color cw,Color ct)
                {
                    Vector3 p=P(v,-.015f), q=P(w,dw), r=P(t,dt);
                    Vector3 n=Vector3.Cross(q-p,r-p);
                    if(n.Z<0f) { (q,r)=(r,q); (w,t)=(t,w); (cw,ct)=(ct,cw); n=-n; }
                    stone.AddTriangle(p,q,r,n,edge,cw,ct,U(v),U(w),U(t));
                }
            }
        }

        // The transmission volume and its permanent socket share one survey point.
        // Keep the warm temple crystal distinct from the blue link at the south entrance.
        private const float UplinkX = 1.5f, UplinkZ = -76f;
        internal static Vector3 UplinkReceiver => new(UplinkX,
            CanyonTerrain.SampleRenderedHeight(UplinkX, UplinkZ) + 0.32f, UplinkZ);

        // A flush compass rose bedded into the sloped forecourt. The turquoise
        // ceramic is passive in daylight; the mission still owns the live shaft.
        private static void AddUplinkSocket(MeshBuilder stone)
        {
            const int sides = 24;
            Color slate = new(74, 83, 94), brass = new(211, 177, 107);
            Color enamel = new(86, 155, 161), glass = new(83, 222, 238);
            Span<Vector3> points = stackalloc Vector3[5 * sides];
            for (int j = 0; j < sides; j++)
            {
                float a = j * (MathF.Tau / sides), x = MathF.Sin(a), z = MathF.Cos(a);
                int phase = j % 6;
                // Four dial points, not a continuous bright ring mistaken for the range boundary.
                float outer = phase == 0 ? 1.40f : phase is 1 or 5 ? 1.07f : .96f;
                for (int k = 0; k < 5; k++)
                {
                    float radius = k switch { 0 => .61f, 1 => .75f, 2 => .84f, 3 => outer - .045f, _ => outer };
                    float lift = k switch { 1 or 2 => .031f, 4 => -.009f, _ => .024f };
                    points[k * sides + j] = Ground(UplinkX + radius * x, UplinkZ + radius * z, lift);
                }
            }
            // A passive pickup, not a painted target. The four interrupted copper
            // windings share edges with their dark dielectric bed. The centre is a
            // low, faceted lens; the combat system still owns the live beam.
            const int innerCourses = 8;
            Span<Vector3> pickup = stackalloc Vector3[innerCourses * sides];
            ReadOnlySpan<float> radii = stackalloc float[] { .16f,.225f,.265f,.32f,.395f,.442f,.495f,.555f };
            ReadOnlySpan<float> rises = stackalloc float[] { .076f,.034f,.034f,.029f,.030f,.034f,.029f,.024f };
            Color copper = new(209,155,91), ceramic = new(65,99,101), lip = new(132,219,227);
            Vector3 apex = Ground(UplinkX,UplinkZ,.087f);
            for(int j=0;j<sides;j++)
            {
                float a=j*(MathF.Tau/sides), x=MathF.Sin(a), z=MathF.Cos(a);
                for(int c=0;c<innerCourses;c++)
                {
                    float radius=radii[c];
                    // Six-sided cut glass inside an otherwise round ceramic socket.
                    if(c<2 && j%4!=0)
                        radius *= .8660254f / MathF.Cos((j%4-2)*(MathF.Tau/sides));
                    pickup[c*sides+j]=Ground(UplinkX+x*radius,UplinkZ+z*radius,rises[c]);
                }
            }
            for (int j = 0; j < sides; j++)
            {
                int n = (j + 1) % sides;
                Fine(apex,pickup[j],pickup[n],glass);
                for(int c=0;c<innerCourses;c++)
                {
                    Vector3 a=pickup[c*sides+j], b=pickup[c*sides+n];
                    Vector3 d=c+1<innerCourses?pickup[(c+1)*sides+j]:points[j];
                    Vector3 e=c+1<innerCourses?pickup[(c+1)*sides+n]:points[n];
                    Color tint=c switch {
                        0 => (j/4)%2==0 ? new Color(121,176,171) : new Color(95,153,157),
                        1 => lip,
                        3 or 5 => j%6==0 ? ceramic : copper,
                        4 when j%6==5 => copper,
                        7 => slate,
                        _ => ceramic
                    };
                    Fine(a,b,e,tint); Fine(a,e,d,tint);
                }
                for (int k = 0; k < 4; k++)
                {
                    Vector3 a = points[k*sides+j], b = points[k*sides+n];
                    Vector3 c = points[(k+1)*sides+n], d = points[(k+1)*sides+j];
                    Color tone = k switch { 0 => enamel, 1 => brass,
                        2 when j % 6 is 0 or 5 => enamel, _ => slate };
                    Fine(a,b,c,tone); Fine(a,c,d,tone);
                }
            }
            // Use a continuous patch of the existing fine mineral surface. Full
            // masonry joints make the lens/coil look like a mosaic of bricks.
            void Fine(Vector3 a,Vector3 b,Vector3 c,Color tint)
            {
                Vector2 U(Vector3 p) => new(.145f+(p.X-UplinkX)*.044f,.132f+(p.Z-UplinkZ)*.030f);
                Vector3 n=Vector3.Normalize(Vector3.Cross(b-a,c-a));
                if(n.Y<0f)n=-n;
                stone.AddTriangle(a,b,c,n,tint,tint,tint,U(a),U(b),U(c));
            }
            static Vector3 Ground(float x, float z, float lift) =>
                new(x, CanyonTerrain.SampleRenderedHeight(x, z) + lift, z);
        }

        // The rotating emitter is deliberately unlit: normals alone cannot separate
        // its faces. A gemstone girdle and long clipped corners carry a continuous,
        // subdued body colour; the slender polished planes return a little more
        // light. No time-dependent glint, overlay, texture or second draw.
        private static void AddCutAetherEmitter(MeshBuilder mesh)
        {
            const float halfHeight = 3.1f, radius = 1.65f;
            ReadOnlySpan<float> heights = stackalloc float[] { -1.72f, -.18f, .22f, 1.54f };
            ReadOnlySpan<float> chips = stackalloc float[] { .13f, .19f, .19f, .11f };
            ReadOnlySpan<float> width = stackalloc float[] { .91f, .99f, .99f, .92f };
            Span<Vector3> ring = stackalloc Vector3[32];
            for (int k=0;k<4;k++)
            {
                float y=heights[k], r=radius*(1f-MathF.Abs(y)/halfHeight)*width[k];
                for (int j=0;j<4;j++)
                {
                    Vector3 axis = j==0 ? Vector3.UnitX : j==1 ? Vector3.UnitZ : j==2 ? -Vector3.UnitX : -Vector3.UnitZ;
                    Vector3 next = new Vector3(-axis.Z,0,axis.X), center=axis*(r*(1f-chips[k]))+Vector3.Up*y;
                    ring[8*k+2*j] = center-next*(r*chips[k]);
                    ring[8*k+2*j+1] = center+next*(r*chips[k]);
                }
            }
            Color aqua=new(92,232,255), gold=new(255,236,168);
            Color Shade(int k,bool arris)
            {
                Color body = k switch {
                    0 => Color.Lerp(aqua,gold,.46f), 1 => new Color(84,202,224),
                    2 => aqua, _ => Color.Lerp(aqua,gold,.4f) };
                return arris ? Color.Lerp(body,new Color(210,248,246),.40f)
                    : Color.Lerp(body,new Color(51,151,187),k<2?.23f:.12f);
            }
            for (int i=0;i<8;i++)
            {
                int j=(i+1)&7; bool arris=(i&1)==0;
                Face(ring[j],ring[i],-Vector3.Up*halfHeight,Shade(0,arris),Shade(0,arris),gold);
                for(int k=0;k<3;k++)
                {
                    Vector3 a=ring[8*k+i], b=ring[8*k+j], c=ring[8*k+8+j], d=ring[8*k+8+i];
                    Color lo=Shade(k,arris), hi=Shade(k+1,arris);
                    // The narrow girdle is one cut through the mineral, not an
                    // opaque metal band. It shares all edges with the adjoining cuts.
                    if(k==1){lo=Color.Lerp(lo,new Color(67,167,184),.40f);hi=Color.Lerp(hi,new Color(181,241,237),.33f);}
                    Face(a,b,c,lo,lo,hi); Face(a,c,d,lo,hi,hi);
                }
                Face(ring[24+i],ring[24+j],Vector3.Up*halfHeight,Shade(3,arris),Shade(3,arris),gold);
            }
            void Face(Vector3 a, Vector3 b, Vector3 c, Color ca, Color cb, Color cc)
            {
                Vector3 n=Vector3.Normalize(Vector3.Cross(c-a,b-a));
                mesh.AddTriangle(a,b,c,n,ca,cb,cc,Vector2.Zero,Vector2.UnitX,Vector2.UnitY);
            }
        }

        // Four amber receiver vanes surround the blue emitter instead of passing
        // a solid gold plate through its middle. Keep both landmarks on one mesh;
        // the angular gaps make their rotation readable without a faster flash.
        private static void AddBeaconReceiverVanes(MeshBuilder mesh)
        {
            Color brass = new(234, 166, 85), rim = new(255, 215, 135), shade = new(143, 96, 74);
            for (int arm = 0; arm < 4; arm++)
            {
                // Four short chords form each curved vane; its ends taper down
                // to the narrow cut faces. Keep a 22.5-degree gap between vanes.
                Vector3 Point(int section, int corner)
                {
                    float t = (section - 2) * .5f;
                    float angle = arm * MathF.PI * .5f + t * (MathF.PI * .1875f);
                    float width = 1f - .50f * MathF.Abs(t);
                    float radius = corner switch { 0 => 2.14f - .30f * width,
                        2 => 2.14f + .31f * width, _ => 2.14f };
                    float y = corner switch { 1 => .35f * width, 3 => -.24f * width, _ => 0f };
                    return new Vector3(MathF.Cos(angle) * radius, y, MathF.Sin(angle) * radius);
                }
                for (int s = 0; s < 4; s++)
                    for (int k = 0; k < 4; k++)
                    {
                        int j = (k + 1) & 3;
                        Vector3 a = Point(s,k), b = Point(s+1,k), c = Point(s+1,j), d = Point(s,j);
                        Color ca = Tone(k), cb = Tone(j);
                        // The taper can make these two planes differ slightly.
                        Face(a,b,c,ca,ca,cb,k < 2 ? 1 : -1);
                        Face(a,c,d,ca,cb,cb,k < 2 ? 1 : -1);
                    }
                for (int end = 0; end <= 4; end += 4)
                {
                    Vector3 a = Point(end,0), b = Point(end,1), c = Point(end,2), d = Point(end,3);
                    Vector3 endNormal = Vector3.Normalize(new Vector3(-a.Z,0,a.X)) * (end==0 ? -1f : 1f);
                    mesh.AddQuad(a,b,c,d,endNormal,brass,rim,brass,shade,
                        Vector2.Zero,Vector2.UnitY,Vector2.One,Vector2.UnitX);
                }
            }
            Color Tone(int corner) => corner switch { 1 => rim, 3 => shade, _ => brass };
            void Face(Vector3 a, Vector3 b, Vector3 c, Color ca, Color cb, Color cc, int up)
            {
                Vector3 n = Vector3.Cross(b-a,c-a);
                if (n.Y * up < 0f) n = -n;
                mesh.AddTriangle(a,b,c,n,ca,cb,cc,Vector2.Zero,Vector2.UnitX,Vector2.UnitY);
            }
        }

        // Six twisting flutes carry the light up to the sanctuary beacon. Every
        // ring is carved inside the original tapered hexagon; the base footprint,
        // flat top height, Warden sightline and collision primitive are unchanged.
        private static void AddSolarAltar(MeshBuilder stone, Vector3 foot, Color dark, Color mid, Color gold)
        {
            const int faces = 6, stride = 3, samples = faces * stride;
            const float height = 2.4f;
            ReadOnlySpan<float> y = stackalloc float[] { 0f, .26f, .43f, 1.90f, 2.13f, height };
            ReadOnlySpan<float> cut = stackalloc float[] { 0f, .02f, .25f, .23f, .045f, 0f };
            ReadOnlySpan<float> crest = stackalloc float[] { .25f, .25f, .25f, .66f, .66f, .66f };
            ReadOnlySpan<Color> course = stackalloc Color[] { dark, mid, dark, mid, gold, mid };
            Span<Vector3> rim = stackalloc Vector3[samples * 6];
            Span<Vector2> coords = stackalloc Vector2[samples * 6];
            for (int side = 0; side < faces; side++)
            {
                float a = (float)side / faces * MathF.Tau, b = (float)((side + 1) % faces) / faces * MathF.Tau;
                Vector3 left = new(MathF.Cos(a), 0f, MathF.Sin(a));
                Vector3 right = new(MathF.Cos(b), 0f, MathF.Sin(b));
                for (int k = 0; k < y.Length; k++)
                {
                    float radius = MathHelper.Lerp(2.3f, 1.55f, y[k] / height);
                    for (int station = 0; station < stride; station++)
                    {
                        float u = station == 0 ? 0f : station == 1 ? crest[k] : crest[k] + .17f;
                        float recess = station == 1 ? 1f - cut[k] : 1f;
                        int i = k * samples + side * stride + station;
                        rim[i] = foot + Vector3.Up * y[k] + Vector3.Lerp(left, right, u) * (radius * recess);
                        coords[i] = new Vector2((side + u) * (4f / faces), (height - y[k]) * .45f);
                    }
                }
            }
            for (int k = 0; k + 1 < y.Length; k++)
                for (int j = 0; j < samples; j++)
                {
                    int next = (j + 1) % samples, l = k * samples + j, r = k * samples + next;
                    int ul = l + samples, ur = r + samples;
                    Vector2 uvR = coords[r], uvUr = coords[ur];
                    if (next == 0) { uvR.X = 4f; uvUr.X = 4f; }
                    // Compute each facet normal separately: the rising flute twists
                    // these two triangles out of plane. The narrow return stays dark.
                    Color lo = course[k], hi = course[k+1];
                    if (k == 2 && j % stride == 0) { lo = Color.Lerp(lo, mid, .22f); hi = Color.Lerp(hi, gold, .45f); }
                    Facet(rim[l],rim[r],rim[ur],lo,lo,hi,coords[l],uvR,uvUr);
                    Facet(rim[l],rim[ur],rim[ul],lo,hi,hi,coords[l],uvUr,coords[ul]);
                }

            // One flush, six-rayed brass inlay. It shares its triangle edges with
            // the surrounding paving rather than drawing a coplanar decal.
            Vector3 top = foot + Vector3.Up * height;
            Color setting = Color.Lerp(dark, new Color(55, 71, 94), .76f);
            Color brass = Color.Lerp(gold, new Color(250, 216, 126), .80f);
            for (int j = 0; j < samples; j++)
            {
                int next = (j + 1) % samples;
                Vector3 a = rim[(y.Length - 1) * samples + j], b = rim[(y.Length - 1) * samples + next];
                Vector3 u = Vector3.Lerp(top, a, j % stride == 0 ? .90f : .31f);
                Vector3 v = Vector3.Lerp(top, b, next % stride == 0 ? .90f : .31f);
                Cap(a,b,v,setting); Cap(a,v,u,setting); Cap(u,v,top,brass);
            }

            void Cap(Vector3 a, Vector3 b, Vector3 c, Color tint)
            {
                Vector2 Uv(Vector3 v) => new(.5f + (v.X-top.X)*.34f, .5f + (v.Z-top.Z)*.34f);
                stone.AddTriangle(a,b,c,Vector3.Up,tint,tint,tint,Uv(a),Uv(b),Uv(c));
            }
            void Facet(Vector3 a, Vector3 b, Vector3 c, Color ca, Color cb, Color cc, Vector2 ua, Vector2 ub, Vector2 uc)
            {
                Vector3 n = Vector3.Normalize(Vector3.Cross(c - a,b - a));
                stone.AddTriangle(a,b,c,n,ca,cb,cc,ua,ub,uc);
            }
        }

        // The two southern columns mark the processional entrance. Each broad
        // flute is cut into one face of the old octagon; the uncut arrises, top
        // cap and footing retain their silhouette. No overlapping decal or shell.
        private static void AddProcessionalShaft(MeshBuilder mesh, Vector3 foot, float height,
            float topRadius, float yaw, Color lower, Color upper)
        {
            const int faces = 8;
            for (int face = 0; face < faces; face++)
            {
                Vector3 l = Spoke(face), r = Spoke((face + 1) % faces);
                Vector3 outward = Vector3.Normalize(l + r);
                // (face fraction, metres above footing, metres recessed).
                Vector3 lb = new(0,0,0), rb = new(1,0,0), lt = new(0,height,0), rt = new(1,height,0);
                Vector3 toe = new(.5f,.24f,0), head = new(.5f,height-.24f,0);
                Vector3 ll = new(.16f,.80f,0), rl = new(.84f,.80f,0);
                Vector3 lh = new(.16f,height-.80f,0), rh = new(.84f,height-.80f,0);
                Vector3 bedLo = new(.5f,.92f,.14f), bedHi = new(.5f,height-.92f,.14f);
                Tri(lb,rb,toe); Tri(lt,head,rt);
                Cheek(lb,lt,ll,lh); Cheek(rb,rt,rl,rh);

                var top = foot + Vector3.Up * height;
                mesh.AddTriangle(top,P(lt),P(rt),Vector3.Up,upper,upper,upper,
                    new(.5f,.5f),new(.5f+l.X*.5f,.5f+l.Z*.5f),new(.5f+r.X*.5f,.5f+r.Z*.5f));

                void Cheek(Vector3 bottom, Vector3 crown, Vector3 lipLo, Vector3 lipHi)
                {
                    Tri(bottom,toe,lipLo); Tri(bottom,lipLo,lipHi); Tri(bottom,lipHi,crown); Tri(crown,lipHi,head);
                    Tri(toe,lipLo,bedLo); Tri(lipLo,lipHi,bedHi); Tri(lipLo,bedHi,bedLo); Tri(lipHi,head,bedHi);
                }
                Vector3 P(Vector3 q) => foot + Vector3.Up*q.Y +
                    Vector3.Lerp(l,r,q.X)*MathHelper.Lerp(1.08f,topRadius,q.Y/height) - outward*q.Z;
                Vector2 UV(Vector3 q) => new((face+q.X)*.25f,(height-q.Y)*.35f);
                Color Tint(Vector3 q)
                {
                    Color stone = Color.Lerp(lower,upper,q.Y/height);
                    return q.Z == 0f ? stone : Color.Lerp(stone,new Color(62,76,83),.52f);
                }
                void Tri(Vector3 a,Vector3 b,Vector3 c)
                {
                    Vector3 pa=P(a), pb=P(b), pc=P(c), n=Vector3.Cross(pb-pa,pc-pa);
                    if (Vector3.Dot(n,outward)<0f) n=-n;
                    mesh.AddTriangle(pa,pb,pc,n,Tint(a),Tint(b),Tint(c),UV(a),UV(b),UV(c));
                }
            }
            Vector3 Spoke(int i)
            {
                float a=yaw+i*(MathF.Tau/faces);
                return new(MathF.Cos(a),0f,MathF.Sin(a));
            }
        }

        // A cut-stone bell widens out of the shaft into a gilded lip. Join all
        // courses edge-to-edge, including the diagonal arrises: no stacked boxes,
        // intermediate caps or coplanar trim. Original maximum extents and height remain.
        private static void AddSanctuaryCapital(MeshBuilder stone, Vector3 foot, float yaw,
            Color stoneMid, Color stoneGold)
        {
            var rotation = Matrix.CreateRotationY(yaw);
            ReadOnlySpan<Vector2> corners = stackalloc Vector2[]
            {
                new(-.80f,-1f), new(.80f,-1f), new(1f,-.80f), new(1f,.80f),
                new(.80f,1f), new(-.80f,1f), new(-1f,.80f), new(-1f,-.80f)
            };
            // The second member is the height above the old flat shaft cap.
            ReadOnlySpan<Vector2> profile = stackalloc Vector2[]
            {
                new(.94f,0f), new(.94f,.16f), new(1.02f,.45f),
                new(1.18f,.63f), new(1.35f,.72f), new(1.35f,.90f)
            };
            Color darkNeck = new(102, 109, 122);
            Color honeyStone = new(214, 195, 156);
            ReadOnlySpan<Color> tints = stackalloc Color[]
            {
                darkNeck, darkNeck, stoneMid, honeyStone, stoneGold, stoneGold
            };
            for (int i = 0; i < corners.Length; ++i)
            {
                Vector2 l = corners[i], r = corners[(i + 1) & 7];
                for (int j = 1; j < profile.Length; ++j)
                {
                    Vector2 lo = profile[j - 1], hi = profile[j];
                    Vector3 a = Point(l, lo), b = Point(r, lo), c = Point(r, hi), d = Point(l, hi);
                    Vector3 normal = Vector3.Cross(d - a, b - a);
                    // Planar chart for the whole side, so stone courses don't
                    // restart at the seam between adjoining slopes.
                    float span = Vector2.Distance(l, r) * .45f;
                    float u0 = (.675f - lo.X * span * .5f), u1 = (.675f - hi.X * span * .5f);
                    float v0 = (.9f - lo.Y) * .45f, v1 = (.9f - hi.Y) * .45f;
                    // Neck and lip are continuous cut bands. Sample the unbroken
                    // grain in the existing atlas instead of projecting brick
                    // mortar across the thin upper edge.
                    if (j == 1 || j == profile.Length - 1)
                    {
                        u0 = .147f - lo.X * span * .025f;
                        u1 = .147f - hi.X * span * .025f;
                        span *= .05f;
                        v0 = .137f - lo.Y * .023f;
                        v1 = .137f - hi.Y * .023f;
                    }
                    stone.AddQuad(a,b,c,d,normal,tints[j-1],tints[j-1],tints[j],tints[j],
                        new(u0,v0),new(u0 + span*lo.X,v0),new(u1 + span*hi.X,v1),new(u1,v1));
                }
                Cap(l, r, profile[0], darkNeck, Vector3.Down);
                Cap(l, r, profile[profile.Length-1], stoneGold, Vector3.Up);
            }

            Vector3 Point(Vector2 p, Vector2 section) => foot + Vector3.Transform(
                new Vector3(p.X * section.X, section.Y, p.Y * section.X), rotation);
            void Cap(Vector2 l, Vector2 r, Vector2 section, Color tint, Vector3 normal)
            {
                bool gilt = normal.Y > 0f;
                Vector2 mid = gilt ? new(.147f, .137f) : new(.6075f, .6075f);
                float pitch = section.X * (gilt ? .023f : .45f);
                stone.AddTriangle(Point(Vector2.Zero, section), Point(l, section), Point(r, section),
                    normal, tint,tint,tint, mid,mid + l*pitch,mid + r*pitch);
            }
        }

        // A bronze setting with a blue survey stone repeats the meridian on the
        // temple floor. The design partitions the two broad faces themselves:
        // no decal, coplanar overlap, raised collision or extra material pass.
        private static void AddMeridianLintel(MeshBuilder stone, Vector3 center, Vector3 half,
            Color foot, Color crown)
        {
            const float tile = 0.30f;
            float x = half.X, y = half.Y, z = half.Z;
            Vector3 P(float u, float v, float w) => center + new Vector3(u, v, w);
            stone.AddQuad(P(-x,y,-z), P(x,y,-z), P(x,y,z), P(-x,y,z), Vector3.Up, crown, 2*x*tile, 2*z*tile);
            stone.AddQuad(P(-x,-y,-z), P(-x,-y,z), P(x,-y,z), P(x,-y,-z), Vector3.Down, foot, 2*x*tile, 2*z*tile);
            Color bronze = new(245, 178, 85), coolStone = new(80, 228, 215), patina = new(87, 130, 127);
            Color limestone = new(252, 230, 177);
            for (int sign = -1; sign <= 1; sign += 2)
            {
                stone.AddQuad(P(sign*x,-y,sign*z), P(sign*x,-y,-sign*z), P(sign*x,y,-sign*z), P(sign*x,y,sign*z),
                    new Vector3(sign,0,0), foot,foot,crown,crown, new(0,2*y*tile),new(2*z*tile,2*y*tile),new(2*z*tile,0),Vector2.Zero);

                // The four-ray compass has eight sectors. The ring closes against a
                // rectangular masonry panel; every inner edge has exactly one mate.
                const float panel = 1.63f;
                Vector3 normal = new(0,0,sign);
                for (int i = 0; i < 8; i++)
                {
                    int j = (i + 1) & 7;
                    Vector2 a = Corner(i), b = Corner(j);
                    Vector2 ra = Ray(i), rb = Ray(j);
                    Vector2 ca = Core(i), cb = Core(j);
                    Vector2 pa = Plate(i), pb = Plate(j);
                    Tri(a, b, pb, Stone(a), Stone(b), Stone(pb));
                    Tri(a, pb, pa, Stone(a), Stone(pb), Stone(pa));
                    // Cut the dial into the beam, rather than painting all its rays
                    // on one plane. The bronze rises from the bottom of its socket
                    // to a faceted survey stone; even the lens stays behind the face.
                    const float socket = -.19f, bezel = -.095f, lens = -.025f;
                    Relief(pa, pb, rb, 0f, 0f, socket, patina, patina, patina);
                    Relief(pa, rb, ra, 0f, socket, socket, patina, patina, patina);
                    Color rim = (i & 1) == 0 ? bronze : limestone;
                    Relief(ra, rb, cb, socket, socket, bezel, rim, rim, patina);
                    Relief(ra, cb, ca, socket, bezel, bezel, rim, patina, patina);
                    Relief(Vector2.Zero, ca, cb, lens, bezel, bezel, limestone, coolStone, coolStone);
                }
                // A tapered horizon ray on either side leads the eye to the center.
                for (int arm = -1; arm <= 1; arm += 2)
                {
                    Vector2 u = new(arm * panel, y), v = new(arm * panel, -y);
                    Vector2 a = new(arm * panel, 0f), b = new(arm * 2.38f, .25f);
                    Vector2 c = new(arm * 2.38f,-.25f), d = new(arm * 6.72f, 0f);
                    Vector2 top = new(arm * x, y), bot = new(arm * x, -y);
                    Tri(a,b,u,Stone(a),Stone(b),Stone(u)); Tri(u,b,top,Stone(u),Stone(b),Stone(top));
                    Tri(b,d,top,Stone(b),Stone(d),Stone(top)); Tri(d,bot,top,Stone(d),Stone(bot),Stone(top));
                    Tri(d,c,bot,Stone(d),Stone(c),Stone(bot)); Tri(c,v,bot,Stone(c),Stone(v),Stone(bot));
                    Tri(v,c,a,Stone(v),Stone(c),Stone(a));
                    Tri(a,c,b,patina,bronze,limestone, true); Tri(b,c,d,limestone,bronze,patina, true);
                }

                Vector2 Corner(int i) => new(i is 0 or 1 or 7 ? panel : i is 3 or 4 or 5 ? -panel : 0f,
                    i is 1 or 2 or 3 ? y : i is 5 or 6 or 7 ? -y : 0f);
                Vector2 Plate(int i) => Corner(i) * ((i & 1) == 0 ? .99f : .70f);
                Vector2 Ray(int i) => (i & 1) == 0 ? Corner(i) * .87f : Corner(i) * .28f;
                Vector2 Core(int i) => (i & 1) == 0 ? Corner(i) * .24f : Corner(i) * .17f;
                Color Stone(Vector2 p) => Color.Lerp(foot, crown, (p.Y + y) / (2f * y));
                // Metal and cut mineral sample an unbroken granular part of the stone
                // atlas instead of stamping masonry mortar across the instrument.
                Vector2 UV(Vector2 p, bool inset) => inset ? new(.147f + p.X * .016f, .137f - p.Y * .023f)
                    : new((x + p.X) * tile, (y - p.Y) * tile);
                void Relief(Vector2 a, Vector2 b, Vector2 c, float da, float db, float dc,
                    Color c0, Color c1, Color c2)
                {
                    Vector3 l = P(sign*a.X, a.Y, sign*(z+da)), r = P(sign*b.X, b.Y, sign*(z+db));
                    Vector3 t = P(sign*c.X, c.Y, sign*(z+dc));
                    Vector3 n = Vector3.Cross(r-l, t-l);
                    if (n.Z*sign < 0f) n = -n;
                    stone.AddTriangle(l, r, t, n, c0, c1, c2, UV(a,true), UV(b,true), UV(c,true));
                }
                void Tri(Vector2 a, Vector2 b, Vector2 c, Color c0, Color c1, Color c2, bool inset = false) =>
                    stone.AddTriangle(P(sign*a.X,a.Y,sign*z), P(sign*b.X,b.Y,sign*z), P(sign*c.X,c.Y,sign*z),
                        normal, c0,c1,c2, UV(a,inset),UV(b,inset),UV(c,inset));
            }
        }

        private static void AddFracturedCourse(MeshBuilder stone, Vector3 baseTop, float yaw, bool opposite, Color shell)
        {
            // Keep the original 0.96 m shaft cap as a narrow, worn shoulder.
            // A single oblique break has a tall surviving edge and a chipped notch,
            // rather than placing eight identical teeth around the rim.
            ReadOnlySpan<float> lift = stackalloc float[] { 0.12f, 0.19f, 0.42f, 0.78f, 0.61f, 0.33f, 0.49f, 0.16f };
            Span<Vector3> rim = stackalloc Vector3[8];
            Span<Vector3> low = stackalloc Vector3[8];
            for (int k = 0; k < 8; ++k)
            {
                float a = yaw + k * (MathF.Tau / 8f);
                Vector3 spoke = new(MathF.Cos(a), 0f, MathF.Sin(a));
                int j = opposite ? (11 - k) & 7 : k;
                low[k] = baseTop + 0.94f * spoke - 0.025f * Vector3.Up;
                rim[k] = baseTop + (j == 5 ? 0.74f : 0.90f) * spoke + lift[j] * Vector3.Up;
            }
            Vector3 core = baseTop + new Vector3(opposite ? -0.14f : 0.14f, 0.33f, 0.09f);
            Color edge = Color.Lerp(shell, new Color(179, 165, 144), 0.32f);
            Color inside = Color.Lerp(shell, new Color(217, 192, 158), 0.57f);
            for (int k = 0; k < 8; ++k)
            {
                int j = (k + 1) & 7;
                // The chipped rim leans in unevenly; its two triangles need not be
                // coplanar. Light each actual stone facet, keeping the UV cut intact.
                Vector2 uv0 = new(k * 0.25f, 1f), uv1 = new((k + 1) * 0.25f, 1f);
                Vector2 uv2 = new(uv1.X, 1f - (rim[j].Y - baseTop.Y) * 0.35f);
                Vector2 uv3 = new(uv0.X, 1f - (rim[k].Y - baseTop.Y) * 0.35f);
                Vector3 diagonal = rim[j] - low[k];
                stone.AddTriangle(low[k], low[j], rim[j], Vector3.Cross(diagonal, low[j] - low[k]),
                    shell, shell, edge, uv0, uv1, uv2);
                stone.AddTriangle(low[k], rim[j], rim[k], Vector3.Cross(rim[k] - low[k], diagonal),
                    shell, edge, edge, uv0, uv2, uv3);
                Vector3 face = Vector3.Normalize(Vector3.Cross(rim[j] - core, rim[k] - core));
                stone.AddTriangle(core, rim[k], rim[j], face, inside, edge, edge,
                    FaceUv(core, baseTop), FaceUv(rim[k], baseTop), FaceUv(rim[j], baseTop));
            }
            static Vector2 FaceUv(Vector3 p, Vector3 o) =>
                new(0.5f + (p.X - o.X) * 0.27f, 0.5f + (p.Z - o.Z) * 0.27f);
        }

        // A pair of swept, bronze-edged stone wings frames the old broken dial.
        // The broad central bearing stays level below both feet of the dial. Each
        // wing tapers in depth as well as elevation, cut from one continuous course.
        private static void AddWingedArchitrave(MeshBuilder mesh, Vector3 origin, Color dark, Color mid, Color gold)
        {
            ReadOnlySpan<float> x = stackalloc float[] { 0f, 5.48f, 6.20f, 6.89f, 7.49f, 7.91f, 8.08f };
            ReadOnlySpan<float> low = stackalloc float[] { 0f, 0f, .07f, .29f, .79f, 1.57f, 2.54f };
            ReadOnlySpan<float> high = stackalloc float[] { 1.10f, 1.10f, 1.23f, 1.57f, 2.16f, 2.82f, 3.03f };
            ReadOnlySpan<float> depth = stackalloc float[] { 1.10f, 1.10f, .98f, .83f, .62f, .36f, .18f };
            // Unroll each cut along the actual rising profile. A horizontal projection
            // stretched the last 0.98 m of soffit into just 0.17 m of stone grain.
            // Keep the flat bearing, depth coordinate and vertical faces in their old phase.
            Span<float> crownArc = stackalloc float[x.Length], soffitArc = stackalloc float[x.Length];
            crownArc[0] = soffitArc[0] = 0f;
            for (int j = 1; j < x.Length; j++)
            {
                float run = x[j] - x[j-1], rise = high[j] - high[j-1], lift = low[j] - low[j-1];
                crownArc[j] = crownArc[j-1] + MathF.Sqrt(run*run + rise*rise);
                soffitArc[j] = soffitArc[j-1] + MathF.Sqrt(run*run + lift*lift);
            }
            Color lip = Color.Lerp(gold, new Color(252, 206, 120), .68f);
            Color face = Color.Lerp(mid, new Color(174, 181, 176), .38f);
            Color under = Color.Lerp(dark, new Color(68, 81, 87), .48f);
            int last = 2 * (x.Length - 1);
            Span<Vector3> sections = stackalloc Vector3[(2 * x.Length - 1) * 6];
            for (int i=0; i<=last; i++)
            {
                int signed = i - x.Length + 1, j = Math.Abs(signed);
                float u = x[j] * Math.Sign(signed), h = high[j] - low[j], z = depth[j];
                int k = 6*i;
                sections[k]   = origin + new Vector3(u,low[j], .78f*z);
                sections[k+1] = origin + new Vector3(u,low[j]+h*.19f,z);
                sections[k+2] = origin + new Vector3(u,high[j],.88f*z);
                sections[k+3] = origin + new Vector3(u,high[j],-.88f*z);
                sections[k+4] = origin + new Vector3(u,low[j]+h*.19f,-z);
                sections[k+5] = origin + new Vector3(u,low[j],-.78f*z);
            }
            for (int i=0; i<last; i++)
                for (int k=0; k<6; k++)
                {
                    int n = (k+1)%6;
                    Vector3 a=sections[6*i+k], b=sections[6*(i+1)+k], c=sections[6*(i+1)+n], d=sections[6*i+n];
                    int left = i - x.Length + 1, right = left + 1;
                    float u0 = a.X-origin.X, u1 = b.X-origin.X;
                    if (k==2 || k==5)
                    {
                        var arc = k==2 ? crownArc : soffitArc;
                        u0 = Math.Sign(left)*arc[Math.Abs(left)];
                        u1 = Math.Sign(right)*arc[Math.Abs(right)];
                    }
                    Face(a,b,c,Tone(k),Tone(k),Tone(n),k,u0,u1,u1);
                    Face(a,c,d,Tone(k),Tone(n),Tone(n),k,u0,u1,u0);
                }
            for (int end=0; end<=last; end+=last)
            {
                int start=6*end;
                Vector3 center=(sections[start]+sections[start+2]+sections[start+3]+sections[start+5])*.25f;
                for(int k=0;k<6;k++)
                {
                    int n=(k+1)%6;
                    if(end==last) Face(center,sections[start+n],sections[start+k],face,Tone(n),Tone(k),6);
                    else Face(center,sections[start+k],sections[start+n],face,Tone(k),Tone(n),6);
                }
            }
            Color Tone(int k) => k == 1 || k == 4 ? face : k == 2 || k == 3 ? lip : under;
            void Face(Vector3 a,Vector3 b,Vector3 c,Color ca,Color cb,Color cc,int side,float u0=0f,float u1=0f,float u2=0f)
            {
                Vector3 n=Vector3.Cross(b-a,c-a);
                Vector2 UV(Vector3 p,float u)
                {
                    Vector3 q=p-origin;
                    return side==6 ? new Vector2(q.Z,-q.Y)*.32f :
                        new Vector2(u,side==2 || side==5 ? q.Z : -q.Y)*.32f;
                }
                mesh.AddTriangle(a,b,c,n,ca,cb,cc,UV(a,u0),UV(b,u1),UV(c,u2));
            }
        }

        private static void AddBrokenHorizonCrown(MeshBuilder stone, Vector3 origin)
        {
            // The crown sits on top of the existing lintel. This keeps the walking
            // footprint and the ground-level aperture identical, and its furthest
            // piece stays inside the sanctuary's 25 m landmark reservation.
            Color slate = new(134, 148, 163);
            Color weatheredFace = new(172, 179, 184);
            Color cutLimestone = new(227, 190, 142);
            Color bronze = new(204, 157, 108);
            Color mineral = new(119, 230, 239);
            const float outerWidth = 5.45f, outerRise = 5.1f;
            const float innerWidth = 4.05f, innerRise = 3.59f;
            const int blocksPerSide = 5;

            for (int side = -1; side <= 1; side += 2)
            {
                // A broken sun dial: the east arm has lost its upper course. The
                // gap reads at distance instead of blending into another full arch.
                // Carry the masonry phase across each arm. The block tint still marks
                // each joint, but the texture no longer restarts on every wedge.
                float courseU = 0f;
                float arc = side < 0 ? 1.41f : 1.12f;
                for (int block = 0; block < blocksPerSide; block++)
                {
                    float begin = arc * block / blocksPerSide;
                    float finish = arc * (block + 1) / blocksPerSide;
                    const float lipDepth = 0.84f;
                    Vector3 o0 = Point(begin, outerWidth, outerRise), o1 = Point(finish, outerWidth, outerRise);
                    Vector3 i0 = Point(begin, innerWidth, innerRise), i1 = Point(finish, innerWidth, innerRise);
                    Vector3 front = Vector3.Backward * lipDepth, back = -front;
                    // The outer and inner rings have different ellipse axes. Their
                    // chords, and the cut across the surviving tip, are not normal
                    // to a circle at the midpoint. Light each actual stone plane.
                    Vector3 outer = Outward(o1 - o0), inner = Outward(i1 - i0);
                    float tileU = 0.43f * Vector3.Distance(o0, o1);
                    Color face = Color.Lerp(slate, weatheredFace, block % 2 == 0 ? 0.92f : 0.68f);

                    AddCourseQuad(o0 + front, o1 + front, i1 + front, i0 + front,
                        Vector3.Backward, face, 0.47f);
                    AddCourseQuad(i0 + back, i1 + back, o1 + back, o0 + back,
                        Vector3.Forward, slate, 0.47f);
                    AddCourseQuad(o0 + front, o1 + front, o1 + back, o0 + back,
                        outer, weatheredFace, 0.52f);
                    AddCourseQuad(i0 + back, i1 + back, i1 + front, i0 + front,
                        -inner, cutLimestone, 0.48f);
                    if (block == 0)
                        stone.AddQuad(o0 + back, o0 + front, i0 + front, i0 + back,
                            Outward(o0 - i0), slate, 0.48f, 0.46f);
                    if (block == blocksPerSide - 1)
                        stone.AddQuad(i1 + back, i1 + front, o1 + front, o1 + back,
                            -Outward(o1 - i1), cutLimestone, 0.48f, 0.46f);

                    void AddCourseQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d,
                        Vector3 normal, Color tint, float tileV)
                    {
                        float endU = courseU + tileU;
                        stone.AddQuad(a, b, c, d, normal, tint, tint, tint, tint,
                            new Vector2(courseU, tileV), new Vector2(endU, tileV),
                            new Vector2(endU, 0f), new Vector2(courseU, 0f));
                    }
                    courseU += tileU;
                }

                Vector3 Outward(Vector3 edge) => new(side * edge.Y, -side * edge.X, 0f);
                Vector3 Point(float angle, float width, float rise) => origin
                    + new Vector3(side * width * MathF.Cos(angle), rise * MathF.Sin(angle), 0f);
            }

            // The small blue mineral needle indicates the centerline of the old
            // observatory. It uses the same opaque masonry batch, not the rotating
            // central beacon mesh or a new light/particle pass.
            stone.AddBox(origin + new Vector3(0f, 0.15f, 0f), new Vector3(2.34f, 0.38f, 1.54f),
                0f, slate, bronze, 0.42f);
            stone.AddTaperedCylinder(origin + new Vector3(0f, 0.30f, 0f), 0.72f, 0.44f, 0.68f,
                6, slate, bronze, true, MathF.PI / 6f, 0.42f);
            stone.AddOctahedron(origin + new Vector3(0f, 1.75f, 0f), 0.48f, 0.84f, mineral, cutLimestone);
        }

        private static void AddMeridianInlay(MeshBuilder stone, Vector3 center)
        {
            // Observers marked the eight directions in bronze and dyed stone.
            // The south and north markers link the entrance and beacon in one view.
            // No rise or new collider: keep the layer within the existing cap, and
            // bias it off the cap/fascia planes to avoid fighting the original mesh.
            const float separation = 0.024f;
            float lower = center.Y + 0.65f + separation;
            float upper = center.Y + 0.65f + 0.75f + separation;
            Color bronze = new(188, 154, 116);
            Color parchment = new(237, 213, 169);
            Color aetherStone = new(115, 224, 219);
            Color patina = new(131, 171, 172);
            const float sectorSpan = MathF.PI / 4f;
            for (int mark = 0; mark < 8; mark++)
            {
                float a = mark * sectorSpan;
                bool cardinal = (mark & 1) == 0;
                bool meridian = mark == 2 || mark == 6;
                // Break the bands at each datum. Broad, matte segments remain
                // readable in perspective, without a high-frequency texture grid.
                Band(upper, 7.47f, 7.88f, a + 0.105f, a + sectorSpan - 0.105f, 5,
                    cardinal ? parchment : bronze);
                Band(upper, 4.59f, 4.82f, a + 0.12f, a + sectorSpan - 0.12f, 4,
                    cardinal ? patina : bronze);

                float tip = meridian ? 5.19f : 5.92f;
                float halfWidth = meridian ? 0.48f : 0.27f;
                Vector3 outside = Point(7.28f, a, upper), inside = Point(tip, a, upper);
                Vector3 mid = Point((7.28f + tip) * 0.5f, a, upper);
                Vector3 tangent = new(-MathF.Sin(a), 0f, MathF.Cos(a));
                SetNeedle(outside, mid + tangent * halfWidth, inside, mid - tangent * halfWidth,
                    meridian ? aetherStone : cardinal ? parchment : bronze);

                if (cardinal)
                    Band(lower, 12.51f, 12.92f, a - 0.14f, a + 0.14f, 3, meridian ? patina : bronze);
            }

            // Four small register bands on the existing sloped riser are also
            // visible at ground-level camera height. Their corners are sampled
            // from the same two octagonal rings as the upper dais.
            const float slopeBottom = CanyonTerrain.DaisUpperFoot, slopeTop = CanyonTerrain.DaisUpperTop;
            for (int side = 1; side < 8; side += 2)
            {
                float a0 = MathF.PI / 8f + side * sectorSpan, a1 = a0 + sectorSpan;
                float mid = (a0 + a1) * 0.5f;
                Vector3 normal = Vector3.Normalize(new Vector3(MathF.Cos(mid),
                    (slopeBottom - slopeTop) * MathF.Cos(sectorSpan * 0.5f) / 0.75f, MathF.Sin(mid)));
                Color register = side == 1 || side == 5 ? aetherStone : parchment;
                MarkRiser(0.16f, 0.37f, patina);
                MarkRiser(0.39f, 0.61f, register);
                MarkRiser(0.63f, 0.84f, patina);

                Vector3 Tag(float u, float t)
                {
                    float radius = MathHelper.Lerp(slopeBottom, slopeTop, t);
                    float y = center.Y + 0.65f + t * 0.75f;
                    return Vector3.Lerp(Point(radius, a0, y), Point(radius, a1, y), u) + normal * separation;
                }

                void MarkRiser(float u0, float u1, Color color) =>
                    stone.AddQuad(Tag(u0, 0.55f), Tag(u1, 0.55f), Tag(u1, 0.86f), Tag(u0, 0.86f), normal,
                        color, color, color, color,
                        new Vector2(0.12f, 0.17f), new Vector2(0.20f, 0.17f),
                        new Vector2(0.20f, 0.11f), new Vector2(0.12f, 0.11f));
            }

            Vector3 Point(float radius, float angle, float y) =>
                new(center.X + radius * MathF.Cos(angle), y, center.Z + radius * MathF.Sin(angle));

            // Reuse a full-rank patch inside one ashlar block; no mortar grid,
            // separate map or additional draw is needed for the inlaid metal.
            Vector2 InlayUv(Vector3 p) => new(0.148f + (p.X - center.X) * 0.006f,
                0.136f + (p.Z - center.Z) * 0.006f);

            // A fitted, two-piece survey needle rather than a flat diamond hovering
            // above the tread. Keep its old footprint and crest; the narrow bronze
            // edge keys into the tile, and neither cheek projects above the old mark.
            void SetNeedle(Vector3 tail, Vector3 left, Vector3 nose, Vector3 right, Color body)
            {
                Vector3 mid = (tail + nose) * .5f;
                Span<Vector3> edge = stackalloc Vector3[] {tail,left,nose,right};
                Span<Vector3> inner = stackalloc Vector3[4];
                for (int k=0; k<4; k++)
                {
                    inner[k] = Vector3.Lerp(mid,edge[k],k % 2==0 ? .86f : .71f);
                    // The spine stays at the former elevation; both outer shoulders fall away.
                    if ((k & 1)!=0) inner[k].Y -= .012f;
                    edge[k].Y -= .014f;
                }
                for (int k=0; k<4; k++)
                {
                    int n=(k+1)&3;
                    Vector3 a=edge[k],b=edge[n],c=inner[n],d=inner[k];
                    Color rim = new(192,143,81);
                    Upper(a,b,c,rim); Upper(a,c,d,rim);
                    Vector3 low=a-Vector3.Up*.016f, other=b-Vector3.Up*.016f;
                    Vector3 along = b-a;
                    Vector3 outward = new(along.Z,0f,-along.X);
                    if (Vector3.Dot(outward,(a+b)*.5f-mid)<0f) outward=-outward;
                    Vector2 wallDepth = new(0f,.016f*.006f);
                    stone.AddQuad(low,other,b,a,outward,new Color(104,83,65),
                        new Color(104,83,65),rim,rim,InlayUv(low)+wallDepth,InlayUv(other)+wallDepth,InlayUv(b),InlayUv(a));
                }
                Upper(inner[0],inner[1],inner[2],Color.Lerp(body,new Color(245,228,179),.18f));
                Upper(inner[0],inner[2],inner[3],Color.Lerp(body,new Color(59,76,86),.34f));

                void Upper(Vector3 a,Vector3 b,Vector3 c,Color tint)
                {
                    Vector3 normal=Vector3.Cross(b-a,c-a);
                    if(normal.Y<0f)normal=-normal;
                    stone.AddTriangle(a,b,c,normal,tint,tint,tint,InlayUv(a),InlayUv(b),InlayUv(c));
                }
            }

            void Face(Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3, Color color) =>
                stone.AddQuad(p0, p1, p2, p3, Vector3.Up, color, color, color, color,
                    InlayUv(p0), InlayUv(p1), InlayUv(p2), InlayUv(p3));

            void Band(float y, float inside, float outside, float first, float last, int segments, Color color)
            {
                for (int i = 0; i < segments; i++)
                {
                    float a0 = MathHelper.Lerp(first, last, (float)i / segments);
                    float a1 = MathHelper.Lerp(first, last, (float)(i + 1) / segments);
                    Face(Point(inside, a0, y), Point(outside, a0, y),
                        Point(outside, a1, y), Point(inside, a1, y), color);
                }
            }
        }

        // Cut one, two, then three tally strokes into the approach faces. Two
        // opposing bevels meet below the stone, so the mark catches grazing
        // light without a floating decal or an emissive navigation aid.
        private static void AddMilestoneShaft(MeshBuilder stone, Vector3 foot, float h, float yaw,
            int count, Color low, Color high)
        {
            const float r0=.72f, r1=.56f, scale=.42f;
            // One complete repeat around the dressed perimeter. U grows in proportion
            // to edge length on the broad faces and on the narrower corner flats.
            const float trim = .12f;
            float vSpan=MathF.Max(.3f,h*scale), sideU=.25f/(1f-2f*trim+1.41421356f*trim);
            Vector3 Axis(int i)
            {
                float theta=yaw+(i&3)*.25f*MathF.Tau;
                return new Vector3(MathF.Cos(theta),0f,MathF.Sin(theta));
            }
            Vector3 top=foot+Vector3.Up*h;
            for(int side=0;side<4;side++)
            {
                float a=yaw+side*.25f*MathF.Tau,b=yaw+(side+1)*.25f*MathF.Tau;
                Vector3 l=Axis(side), r=Axis(side+1), next=Axis(side+2);
                float m=(a+b)*.5f;
                Vector3 outside=new(MathF.Cos(m),0f,MathF.Sin(m));
                Vector3 normal=Vector3.Normalize(outside+Vector3.Up*((r0-r1)*.70710678f/h));
                Vector3 P(float u,float v,float cut=0f) => foot+
                    Vector3.Lerp(l,r,u)*MathHelper.Lerp(r0,r1,v)+Vector3.Up*(h*v)-outside*cut;
                Vector2 U(float u,float v) => new((side+.5f)*.25f+(u-.5f)*sideU,(1f-v)*vSpan);
                Color C(float v) => Color.Lerp(low,high,v);
                if(outside.Z<=0f)
                    stone.AddQuad(P(trim,0),P(1-trim,0),P(1-trim,1),P(trim,1),normal,
                        low,low,high,high,U(trim,0),U(1-trim,0),U(1-trim,1),U(trim,1));
                else
                    for(int mark=0;mark<count;mark++)
                    {
                        // Fixed stroke width in face space; spacing, not the gauge
                        // of each chisel, distinguishes the three landmarks.
                        float mid=.5f+(mark-(count-1)*.5f)*.245f;
                        float Edge(int k)=>k==0?trim:k==count?1f-trim:.5f+(k-count*.5f)*.245f;
                        float first=Edge(mark),last=Edge(mark+1);
                        Vector2 sw=new(first,0),se=new(last,0),nw=new(first,1),ne=new(last,1);
                        Vector2 toe=new(mid,.225f), crown=new(mid,.78f);
                        Vector2 ll=new(mid-.072f,.28f),lr=new(mid+.072f,.28f);
                        Vector2 ul=new(mid-.072f,.725f),ur=new(mid+.072f,.725f);
                        Tri(sw,se,toe); Tri(se,lr,toe); Tri(sw,toe,ll);
                        Quad(sw,ll,ul,nw); Quad(lr,se,ne,ur);
                        Tri(nw,ul,crown); Tri(ur,ne,crown); Tri(crown,ne,nw);
                        Vector2 ridge0=new(mid,.30f),ridge1=new(mid,.705f);
                        const float depth=.055f;
                        Tri(toe,lr,ridge0,0,0,depth); Tri(toe,ridge0,ll,0,depth,0);
                        Tri(ll,ridge0,ridge1,0,depth,depth); Tri(ll,ridge1,ul,0,depth,0);
                        Tri(ridge0,lr,ur,depth,0,0); Tri(ridge0,ur,ridge1,depth,0,depth);
                        Tri(ul,ridge1,crown,0,depth,0); Tri(ridge1,ur,crown,depth,0,0);
                    }

                // Connect the shortened faces by a single worn arris. Both
                // neighboring edges share the same position and wrapped U.
                Vector3 lead=Vector3.Lerp(l,r,trim), tail=Vector3.Lerp(l,r,1f-trim);
                Vector3 turn=Vector3.Lerp(r,next,trim);
                Vector3 nFlat=Vector3.Normalize(r+Vector3.Up*((r0-r1)*(1f-trim)/h));
                float nextU=(side+1.5f)*.25f+(trim-.5f)*sideU;
                stone.AddQuad(foot+tail*r0,foot+turn*r0,top+turn*r1,top+tail*r1,nFlat,low,low,high,high,
                    U(1f-trim,0f),new(nextU,vSpan),new(nextU,0f),U(1f-trim,1f));
                Vector2 Lid(Vector3 k)=>new(.5f+k.X*.5f,.5f+k.Z*.5f);
                stone.AddTriangle(top,top+lead*r1,top+tail*r1,Vector3.Up,high,high,high,
                    new(.5f,.5f),Lid(lead),Lid(tail));
                stone.AddTriangle(top,top+tail*r1,top+turn*r1,Vector3.Up,high,high,high,
                    new(.5f,.5f),Lid(tail),Lid(turn));
                // The square lantern above still projects over this little corner:
                // close its exposed underside, not a second layer over the shaft.
                stone.AddTriangle(top+turn*r1,top+r*r1,top+tail*r1,Vector3.Down,high,high,high,
                    Lid(turn),Lid(r),Lid(tail));
                void Quad(Vector2 p,Vector2 q,Vector2 r2,Vector2 s)
                { Tri(p,q,r2); Tri(p,r2,s); }
                void Tri(Vector2 p,Vector2 q,Vector2 t,float dp=0f,float dq=0f,float dt=0f)
                {
                    Vector3 x=P(p.X,p.Y,dp),y=P(q.X,q.Y,dq),z=P(t.X,t.Y,dt);
                    Vector3 n=Vector3.Cross(y-x,z-x);
                    if(Vector3.Dot(n,outside)<0f)n=-n;
                    // The cutting tool exposes warm sandstone under the dark rind.
                    // A host brick joint cannot continue across those fresh facets.
                    bool cut=dp!=0f||dq!=0f||dt!=0f;
                    Color Tint(float v,float d)=>!cut?C(v):
                        (d==0f?new Color(216,180,133):new Color(125,96,77));
                    Vector2 UV(Vector2 v)=>cut?new Vector2(.158f+.05f*v.X,.141f+.045f*v.Y):U(v.X,v.Y);
                    stone.AddTriangle(x,y,z,n,Tint(p.Y,dp),Tint(q.Y,dq),Tint(t.Y,dt),
                        UV(p),UV(q),UV(t));
                }
            }
        }

        // The intact trail markers carry a closed, cut-stone lantern. Each of the four
        // faces is split into a turquoise kite and its surrounding brass ribs, rather
        // than layering decals on a coplanar shell. Keep the original finial datum.
        // Intact trail lanterns carry a cut lens in a brass socket. Keep both
        // original axial tips and the four shoulder arrises; the extra corners
        // cut material away, never outside the old octahedral silhouette.
        private static void AddTrailFinial(MeshBuilder stone, Vector3 center, Color brass, Color lens)
        {
            const float radius = .32f, height = .60f;
            Color socket = Color.Lerp(brass, new Color(74, 64, 57), .65f);
            Color lip = Color.Lerp(brass, new Color(249, 225, 162), .55f);
            Color deep = Color.Lerp(lens, new Color(38, 92, 110), .65f);
            Color pale = Color.Lerp(lens, new Color(235, 251, 234), .57f);
            ReadOnlySpan<Vector3> rim = stackalloc Vector3[]
                { Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitX, -Vector3.UnitZ };
            for (int i = 0; i < 4; ++i)
            {
                Vector3 a = rim[i] * radius, b = rim[(i + 1) & 3] * radius;
                Vector3 tangent = Vector3.Normalize(b - a);
                Vector3 loA = a * .76f - Vector3.Up * (.24f * height);
                Vector3 loB = b * .76f - Vector3.Up * (.24f * height);
                // A narrow rolled lip catches light above the dark socket.
                Vector3 hiA = a * .94f - Vector3.Up * (.06f * height);
                Vector3 hiB = b * .94f - Vector3.Up * (.06f * height);
                Vector3 bottom = -Vector3.Up * height, tip = Vector3.Up * height;
                Face(bottom,loB,loA,socket,brass,brass);
                Face(loA,loB,hiB,brass,brass,lip);
                Face(loA,hiB,hiA,brass,lip,lip);
                Face(hiA,hiB,b,lip,lip,deep);
                Face(hiA,b,a,lip,deep,deep);
                // Split the crown along an inset cleavage edge instead of
                // painting the blockwork atlas across the face of the crystal.
                Vector3 shoulder = (a+b)*.5f*.51f + Vector3.Up*(height*.40f);
                Face(a,b,shoulder,deep,deep,lens);
                Face(a,shoulder,tip,deep,lens,pale);
                Face(shoulder,b,tip,lens,Color.Lerp(deep,lens,.4f),pale);
                void Face(Vector3 p,Vector3 q,Vector3 r,Color cp,Color cq,Color cr)
                {
                    Vector3 n = Vector3.Cross(q-p,r-p);
                    if (Vector3.Dot(n,(p+q+r)/3f)<0f) n = -n;
                    Vector2 U(Vector3 v) => new(.148f+Vector3.Dot(v,tangent)*.082f,.146f-v.Y*.066f);
                    stone.AddTriangle(center+p,center+q,center+r,n,cp,cq,cr,U(p),U(q),U(r));
                }
            }
        }

        private static void AddTrailLantern(MeshBuilder stone, Vector3 center, float height, float yaw,
            Color foot, Color brass, Color glass)
        {
            const int sides = 4;
            float throat = height * .15f, shoulder = height * .48f;
            Color patina = Color.Lerp(foot, brass, .34f);
            Color deep = Color.Lerp(foot, glass, .35f);
            Vector3 Ring(int side, float r, float h)
            {
                float a = yaw + (side % sides) * MathF.PI * .5f;
                return center + new Vector3(r * MathF.Cos(a), h, r * MathF.Sin(a));
            }
            for (int k = 0; k < sides; k++)
            {
                int j = k + 1;
                Vector3 a = Ring(k, .36f, throat), b = Ring(j, .36f, throat);
                Vector3 c = Ring(k, .75f, shoulder), d = Ring(j, .75f, shoulder);
                Vector3 e = Ring(k, .22f, height), f = Ring(j, .22f, height);
                Vector3 midLow = (a + b) * .5f, midHigh = (e + f) * .5f;
                Vector3 left = Vector3.Lerp(c,d,.14f), right = Vector3.Lerp(c,d,.86f);
                Vector3 face = (c+d)*.5f - center; face.Y=0f;
                Vector3 tangent = Vector3.Normalize(d-c);
                Vector2 Uv(Vector3 p) => new(.5f+Vector3.Dot(p-center,tangent)*.68f,(center.Y-p.Y)*.68f);
                void Tri(Vector3 p,Vector3 q,Vector3 r,Color x,Color y,Color z)
                {
                    Vector3 n=Vector3.Cross(q-p,r-p);
                    if(Vector3.Dot(n,face)<0f)n=-n;
                    stone.AddTriangle(p,q,r,n,x,y,z,Uv(p),Uv(q),Uv(r));
                }
                void Panel(Vector3 p,Vector3 q,Vector3 r,Vector3 t,Color low,Color high)
                {
                    Tri(p,q,r,low,low,high); Tri(p,r,t,low,high,high);
                }
                // Above the old square shaft (.56 m), the stone narrows, then flares
                // to a single horizontal shoulder. No gaps or hollow sightlines.
                Panel(Ring(k,.56f,0),Ring(j,.56f,0),b,a,foot,brass);
                Panel(a,midLow,left,c,patina,brass);
                Panel(midLow,b,d,right,patina,brass);
                // Seat the cut lens behind a closed brass rebate. Each inner
                // corner begins on the old two-plane kite, then steps in along
                // the face bearing; the shoulder is still one continuous fold.
                Vector3 shoulderMid=(left+right)*.5f;
                Vector3 sunk=Vector3.Normalize(face)*.061f;
                Vector3 Inner(Vector3 v) => Vector3.Lerp(v,shoulderMid,.19f)-sunk;
                Vector3 lo=Inner(midLow), hi=Inner(midHigh), li=Inner(left), ri=Inner(right);
                void Lip(Vector3 p, Vector3 q, Vector3 iq, Vector3 ip)
                {
                    Tri(p,q,iq,brass,brass,patina);
                    Tri(p,iq,ip,brass,patina,patina);
                }
                Lip(midLow,right,ri,lo); Lip(left,midLow,lo,li);
                Lip(right,midHigh,hi,ri); Lip(midHigh,left,li,hi);
                // Preserve the cool glass facet and its seam, not the host
                // masonry's dark grout lines on the face of the lens.
                void Lens(Vector3 p, Vector3 q, Vector3 r, Color x, Color y, Color z)
                {
                    Vector3 n=Vector3.Cross(q-p,r-p);
                    if(Vector3.Dot(n,face)<0f)n=-n;
                    Vector2 GlassUv(Vector3 v) => new(.16f+Vector3.Dot(v-center,tangent)*.034f,
                        .148f+(center.Y+shoulder-v.Y)*.025f);
                    stone.AddTriangle(p,q,r,n,x,y,z,GlassUv(p),GlassUv(q),GlassUv(r));
                }
                // A narrow arris under the outer shoulder catches sidelight.
                // It remains recessed: 61 mm seat minus the 52 mm cut-glass crown.
                Vector3 crown=shoulderMid-Vector3.Normalize(face)*.009f;
                Color glint=Color.Lerp(glass,new Color(224,247,241),.57f);
                Lens(lo,ri,crown,deep,glass,glint);
                Lens(lo,crown,li,deep,glint,glass);
                Panel(c,left,midHigh,e,brass,patina);
                Panel(right,d,f,midHigh,brass,patina);
                Lens(li,crown,hi,glass,glint,deep);
                Lens(crown,ri,hi,glint,glass,deep);
                // Only the top is exposed. Lower rim aligns exactly with the shaft.
                stone.AddTriangle(center+Vector3.Up*height,e,f,Vector3.Up,brass,brass,brass,
                    new(.5f,.5f),new(.5f+(e.X-center.X)*.68f,.5f+(e.Z-center.Z)*.68f),
                    new(.5f+(f.X-center.X)*.68f,.5f+(f.Z-center.Z)*.68f));
            }
        }

        // Snap the waystone along its own four-sided shaft. The taller torn lip and
        // pale shear plane frame the surviving gem, rather than seating it on two
        // intersecting square blocks. Everything stays inside the old solid envelope.
        private static void AddBrokenLanternBed(MeshBuilder mesh, Vector3 foot, float yaw,
            int marker, int hand, Color weathered, Color sandstone, Color ochre)
        {
            const int turns = 8;
            Span<Vector3> bottom = stackalloc Vector3[turns];
            Span<Vector3> rim = stackalloc Vector3[turns];
            Span<Vector3> seam = stackalloc Vector3[turns];
            ReadOnlySpan<float> cleft = stackalloc float[] { .72f,.41f,.18f,.11f,.51f,.26f,.90f,.38f };
            Color exposed = Color.Lerp(sandstone, new Color(243,219,170), .58f);
            Color rind = Color.Lerp(weathered, new Color(86,92,105), .44f);
            // A short mineral band is embedded in the high side of the break,
            // not overlaid on it. Follow the length of each of the four original faces.
            for (int j=0; j<turns; j++)
            {
                int side = j/2;
                float a = yaw + side * MathF.PI * .5f, b = yaw + (side+1) * MathF.PI * .5f;
                Vector3 v = new(MathF.Cos(a),0f,MathF.Sin(a));
                if ((j & 1)!=0)
                    v = Vector3.Lerp(v,new Vector3(MathF.Cos(b),0f,MathF.Sin(b)),.46f);
                float height = cleft[(j+2*marker)&7];
                bottom[j] = foot + v*.60f;
                rim[j] = foot + v*(.60f-height*.13f) + Vector3.Up*height;
                seam[j] = Vector3.Lerp(bottom[j],rim[j],.70f);
            }
            Vector3 socket = foot + new Vector3(-.05f*hand,.38f,-.08f);
            for (int j=0; j<turns; j++)
            {
                int k=(j+1)&7;
                Vector3 face=bottom[j]+bottom[k]-2f*foot;
                Color band=cleft[(j+2*marker)&7]>.48f ? ochre : sandstone;
                Face(bottom[j],bottom[k],seam[k],face,weathered,weathered,rind);
                Face(bottom[j],seam[k],seam[j],face,weathered,rind,rind);
                Face(seam[j],seam[k],rim[k],face,band,band,exposed);
                Face(seam[j],rim[k],rim[j],face,band,exposed,exposed);
                Face(rim[j],rim[k],socket,Vector3.Up,exposed,exposed,rind);
            }
            void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 facing, Color ca, Color cb, Color cc)
            {
                Vector3 n=Vector3.Cross(b-a,c-a);
                if (Vector3.Dot(n,facing)<0f) n=-n;
                Vector2 UV(Vector3 v) => new(.32f+(v.X-foot.X)*.28f+(v.Z-foot.Z)*.15f,
                    .42f-(v.Y-foot.Y)*.37f+(v.Z-foot.Z)*.19f);
                mesh.AddTriangle(a,b,c,n,ca,cb,cc,UV(a),UV(b),UV(c));
            }
        }

        // A bronze dovetail ties a drifting split across the overlook waystone's
        // approach face. The key, chipped arris and host stone partition one plane:
        // no decal offset, hidden backing surface, new obstacle or extra draw.
        private static void AddKeyedPlinth(MeshBuilder stone, Vector3 center, float height,
            float yaw, Color low, Color high)
        {
            const float span = 2.15f, half = span * .5f;
            Matrix rot = Matrix.CreateRotationY(yaw);
            float hy = height * .5f, u = span * .42f, v = MathF.Max(.25f, height * .42f);
            Vector3 P(float x, float y, float z) => center + Vector3.Transform(new Vector3(x, y, z), rot);
            Vector3 N(Vector3 n) => Vector3.Normalize(Vector3.TransformNormal(n, rot));
            Vector3 a=P(-half,-hy,-half), b=P(half,-hy,-half), c=P(half,-hy,half), d=P(-half,-hy,half);
            Vector3 e=P(-half,hy,-half), f=P(half,hy,-half), g=P(half,hy,half), h=P(-half,hy,half);
            stone.AddQuad(e,f,g,h,N(Vector3.Up),high,u,u);
            stone.AddQuad(a,d,c,b,N(Vector3.Down),low,u,u);
            Side(b,a,e,f,Vector3.Forward); Side(c,b,f,g,Vector3.Right); Side(a,d,h,e,Vector3.Left);

            // Coordinates are fractions of the original flat panel. Its surface UVs
            // stay continuous through the mend; only the metal and rock edge change tint.
            ReadOnlySpan<float> row = stackalloc float[] {0f,.32f,.67f,.88f,1f};
            ReadOnlySpan<float> joint = stackalloc float[] {.32f,.42f,.48f,.53f,.61f};
            Color verdigris = new(75,126,118), burnished = new(157,161,126), cut = new(57,54,51);
            Vector3 outward = N(Vector3.Backward);
            for (int j=0;j<4;j++)
                for (int k=0;k<6;k++)
                {
                    Vector2 p0=At(k,j,joint[j],row[j]), p1=At(k+1,j,joint[j],row[j]);
                    Vector2 p2=At(k+1,j+1,joint[j+1],row[j+1]), p3=At(k,j+1,joint[j+1],row[j+1]);
                    bool key = j==2 && k>=1 && k<=4, seam=k==3;
                    Color Tint(Vector2 p,bool top)
                    {
                        if (key) return top ? burnished : verdigris;
                        if (seam) return cut;
                        return Color.Lerp(low,high,p.Y);
                    }
                    stone.AddQuad(Point(p0),Point(p1),Point(p2),Point(p3),outward,
                        Tint(p0,false),Tint(p1,false),Tint(p2,true),Tint(p3,true),Uv(p0),Uv(p1),Uv(p2),Uv(p3));
                }
            static Vector2 At(int k,int j,float line,float y)
            {
                // Flared ends taper into the narrow middle of a single forged key.
                float x=k switch {0=>0f,1=>.265f,2=>line-.047f,3=>line-.009f,4=>line+.009f,5=>.748f,_=>1f};
                if (j==2 && k>=2 && k<=4) y+=.066f;
                if (j==3 && k>=2 && k<=4) y-=.055f;
                return new(x,y);
            }
            Vector3 Point(Vector2 p) => P(-half + span*p.X,-hy + height*p.Y,half);
            Vector2 Uv(Vector2 p) => new(u*p.X,v*(1f-p.Y));
            void Side(Vector3 p0,Vector3 p1,Vector3 p2,Vector3 p3,Vector3 facing) =>
                stone.AddQuad(p0,p1,p2,p3,N(facing),low,low,high,high,new(0,v),new(u,v),new(u,0),new(0,0));
        }

        private void BuildMidValleyRuins(MeshBuilder stone, MeshBuilder shadows)
        {
            Color stoneDark = new(106, 108, 120);
            Color stoneMid = new(156, 152, 162);
            Color stoneWarm = new(208, 164, 114);

            // Weathered & fractured waystone obelisks flanking the canyon trail without blocking sightlines or trees
            Color stoneWeathered = new(82, 86, 100);
            Color stoneMoss = new(96, 114, 102);
            Color stoneGold = new(224, 184, 122);
            Color waystoneRune = new(118, 224, 240);

            (float x, float z, float h, int side, bool fractured)[] obelisks =
            {
                (-5.2f, 79.2f, 5.4f, -1, false),
                (MathF.Sin(68.5f * 0.028f) * 14f + 5.5f, 68.5f, 4.8f, 1, true),
                (MathF.Sin(33.5f * 0.028f) * 14f - 5.5f, 33.5f, 5.6f, -1, true),
                (MathF.Sin(31.5f * 0.028f) * 14f + 5.5f, 31.5f, 5.8f, 1, false),
                (MathF.Sin(-43.5f * 0.028f) * 14f - 5.5f, -43.5f, 6.4f, -1, false),
                (MathF.Sin(-39.5f * 0.028f) * 14f + 5.6f, -39.5f, 5.2f, 1, true)
            };

            for (int i = 0; i < obelisks.Length; i++)
            {
                var (x, z, h, side, fractured) = obelisks[i];
                float y = CanyonTerrain.SampleHeight(x, z);
                if (y < CanyonTerrain.WaterLevel + 0.15f)
                    continue;

                float yW = CanyonTerrain.SampleHeight(x - 1.05f, z);
                float yE = CanyonTerrain.SampleHeight(x + 1.05f, z);
                float yN = CanyonTerrain.SampleHeight(x, z - 1.05f);
                float yS = CanyonTerrain.SampleHeight(x, z + 1.05f);
                float minY = MathF.Min(y, MathF.Min(MathF.Min(yW, yE), MathF.Min(yN, yS)));
                float maxY = MathF.Max(y, MathF.Max(MathF.Max(yW, yE), MathF.Max(yN, yS)));

                float yaw = side * 0.18f + (i % 2 == 0 ? 0.08f : -0.10f);
                float baseY = minY - 0.42f;
                float plinthTopY = MathF.Max(y + 0.62f, maxY + 0.22f);
                float plinthH = plinthTopY - baseY;
                float collarH = 0.36f;
                float shaftBaseY = plinthTopY + collarH;

                // Grounded two-tier ruin plinth with mossy footing
                if (i == 0)
                    AddKeyedPlinth(stone, new Vector3(x, baseY + plinthH * 0.5f, z), plinthH, yaw, stoneWeathered, stoneMoss);
                else if (fractured)
                    AddSpalledTrailFoot(stone, new Vector3(x, baseY + plinthH * .5f, z),
                        plinthH, yaw, side, i, stoneWeathered, stoneMoss);
                else
                    stone.AddBox(new Vector3(x, baseY + plinthH * 0.5f, z), new Vector3(2.15f, plinthH, 2.15f), yaw, stoneWeathered, stoneMoss, 0.42f);
                stone.AddBox(new Vector3(x, plinthTopY + collarH * 0.5f, z), new Vector3(1.62f, collarH, 1.62f), yaw, stoneDark, stoneMid, 0.44f);
                _ruinContacts.Add((new Vector2(x, z), 2.35f));
                _colliders.Add(new CylinderCollider(new Vector3(x, baseY, z), 1.14f, shaftBaseY - baseY));

                if (!fractured)
                {
                    // Intact weathered waystone: stepped shaft, gilded rune lantern band, shifted spire, and apex finial
                    float lowerH = h * 0.52f;
                    float upperH = h * 0.36f;
                    float bandBaseY = shaftBaseY + lowerH;
                    float upperBaseY = bandBaseY + 0.64f;
                    float spireTopY = upperBaseY + upperH;

                    // The intact milestones count upward along the trail from the overlook.
                    AddMilestoneShaft(stone, new Vector3(x, shaftBaseY, z), lowerH, yaw,
                        i == 0 ? 1 : i == 3 ? 2 : 3, stoneDark, stoneMid);
                    AddTrailLantern(stone, new Vector3(x, bandBaseY, z), spireTopY - bandBaseY,
                        yaw, stoneDark, stoneGold, waystoneRune);
                    AddTrailFinial(stone, new Vector3(x, spireTopY + 0.52f, z), stoneGold, waystoneRune);
                    _colliders.Add(new CylinderCollider(new Vector3(x, shaftBaseY, z), 0.76f, (spireTopY + 1.12f) - shaftBaseY));
                }
                else
                {
                    // Fractured ruin waystone: jagged snapped stump, glowing fracture shard, and fallen northward block
                    float stumpH = h * 0.46f;
                    float breakY = shaftBaseY + stumpH;

                    AddShearedWaystone(stone, new Vector3(x, shaftBaseY, z), stumpH, yaw, side, stoneDark, stoneMid);
                    AddBrokenLanternBed(stone, new Vector3(x, breakY, z), yaw, i, side,
                        stoneMid, stoneWarm, stoneGold);
                    AddBrokenLensShard(stone, new Vector3(x - side * 0.05f, breakY + 0.68f, z - 0.08f), i, side, stoneGold, waystoneRune);
                    _colliders.Add(new CylinderCollider(new Vector3(x, shaftBaseY, z), 0.78f, (breakY + 1.06f) - shaftBaseY));

                    float fz = z - 1.75f;
                    float fx = MathF.Sin(fz * 0.028f) * 14f + side * 5.55f;
                    float fy = CanyonTerrain.SampleHeight(fx, fz);
                    if (fy >= CanyonTerrain.WaterLevel + 0.15f)
                    {
                        float fMinY = MathF.Min(fy, MathF.Min(CanyonTerrain.SampleHeight(fx - 0.55f, fz), CanyonTerrain.SampleHeight(fx + 0.55f, fz)));
                        float fBaseY = fMinY - 0.24f;
                        float fH = MathF.Max(0.76f, (fy + 0.64f) - fBaseY);
                        float fYaw = side * -0.28f;
                        if (i == 1)
                            AddFallenLanternCore(stone, new Vector3(fx, fBaseY, fz), fH, fYaw);
                        else
                            AddFallenSplitDrum(stone, new Vector3(fx, fBaseY, fz), fH, fYaw, stoneWeathered, stoneWarm);
                        _ruinContacts.Add((new Vector2(fx, fz), 1.35f));
                        _colliders.Add(new CylinderCollider(new Vector3(fx, fBaseY, fz), 0.74f, fH + 0.15f));
                    }
                }
            }

            // Valley Crossing Ruin Arch on the north shore of the lake (leading onto the ramp)
            float archZ = -32f;
            float archCenterX = MathF.Sin(archZ * 0.028f) * 14f;
            float pLx = archCenterX - 5.2f;
            float pRx = archCenterX + 5.2f;
            float pLy = CanyonTerrain.SampleHeight(pLx, archZ);
            float pRy = CanyonTerrain.SampleHeight(pRx, archZ);
            float topY = MathF.Max(pLy, pRy) + 7.8f;

            float leftBaseY = pLy - 0.35f;
            float rightBaseY = pRy - 0.35f;
            float leftH = (topY + 0.05f) - leftBaseY;
            float rightH = (topY + 0.05f) - rightBaseY;
            AddShorePier(stone, new Vector3(pLx, leftBaseY, archZ), leftH, 0.06f, stoneDark, stoneMid);
            AddShorePier(stone, new Vector3(pRx, rightBaseY, archZ), rightH, -0.05f, stoneDark, stoneMid, riverStaff: true);
            var shoreLintelCenter = new Vector3(archCenterX, topY + 0.7f, archZ);
            ShoreRainLintel = new BoundingBox(shoreLintelCenter - ShoreLintelHalf, shoreLintelCenter + ShoreLintelHalf);
            AddShoreArchLintel(stone, shoreLintelCenter, stoneMid, stoneWarm);

            _ruinContacts.Add((new Vector2(pLx, archZ), 2.8f));
            _ruinContacts.Add((new Vector2(pRx, archZ), 2.8f));
            _colliders.Add(new CylinderCollider(new Vector3(pLx, leftBaseY, archZ), 1.30f, leftH + 1.45f));
            _colliders.Add(new CylinderCollider(new Vector3(pRx, rightBaseY, archZ), 1.30f, rightH + 1.45f));

            // Unified arch crown: corbels, stepped cornice, twin finials, flanking crests, and poised keystone
            Color keystoneGlow = new(118, 224, 240);
            AddShoreCorbel(stone, new Vector3(pLx, topY - 1.05f, archZ), 1, stoneDark, stoneMid);
            AddShoreCorbel(stone, new Vector3(pRx, topY - 1.05f, archZ), -1, stoneDark, stoneMid);
            AddShoreRiverFrieze(stone, new Vector3(archCenterX, topY + 1.90f, archZ), stoneDark, stoneWarm);
            AddShoreTideHorn(stone, new Vector3(pLx, topY + 1.50f, archZ), -1, 0.06f, stoneDark, stoneWarm);
            AddShoreTideHorn(stone, new Vector3(pRx, topY + 1.50f, archZ), 1, -0.05f, stoneDark, stoneWarm);
            AddShoreCrests(stone, new Vector3(archCenterX, topY + 2.30f, archZ), stoneDark, stoneWarm);
            stone.AddTaperedCylinder(new Vector3(archCenterX, topY + 2.30f, archZ), 0.92f, 0.48f, 1.45f, 6, stoneMid, stoneWarm, true, MathF.PI / 6f, 0.36f);
            AddRiverKeystone(stone, new Vector3(archCenterX, topY + 5.05f, archZ), stoneWarm, keystoneGlow);

            // Flush grounded threshold flagstones guiding along the unobstructed central arch path
            for (int s = -2; s <= 2; s++)
            {
                float gz = archZ + s * 2.4f;
                float gx = MathF.Sin(gz * 0.028f) * 14f;
                float slabWidth = s == 0 ? 4.4f : 3.2f;
                AddThresholdSlab(stone, gx, gz, slabWidth, s * 0.04f, stoneDark, s == 0 ? stoneWarm : stoneMid, riverSeal: s == 0);
            }

            // Flanking mid-valley vista guide markers with matching colliders (10.8m clear corridor)
            float guideZ = -12f;
            float guideCenterX = MathF.Sin(guideZ * 0.028f) * 14f;
            float guideSpan = 6.2f;
            for (int side = -1; side <= 1; side += 2)
            {
                float gx = guideCenterX + side * guideSpan;
                float gy = CanyonTerrain.SampleHeight(gx, guideZ);
                if (gy < CanyonTerrain.WaterLevel + 0.15f)
                    continue;
                float gBaseY = gy - 0.25f;
                float plinthH = (gy + 0.70f) - gBaseY;
                stone.AddBox(new Vector3(gx, gBaseY + plinthH * 0.5f, guideZ), new Vector3(1.5f, plinthH, 1.5f), side * 0.12f, stoneDark, stoneMid, 0.40f);
                stone.AddTaperedCylinder(new Vector3(gx, gy + 0.70f, guideZ), 0.48f, 0.24f, 2.4f, 6, stoneMid, stoneWarm, true, side * 0.12f, 0.40f);
                _ruinContacts.Add((new Vector2(gx, guideZ), 1.7f));
                _colliders.Add(new CylinderCollider(new Vector3(gx, gBaseY, guideZ), 0.80f, plinthH + 2.4f));
            }
        }

        // These three broken lamps retain the bottom of the old survey lens, not
        // a second intact finial. Slice its upper pyramid with one oblique plane:
        // the fracture has an actual silhouette and cannot flicker like a decal.
        private static void AddBrokenLensShard(MeshBuilder mesh, Vector3 center, int marker, int hand,
            Color retainingBronze, Color crystal)
        {
            const float r = .28f, h = .38f;
            Span<Vector3> rim = stackalloc Vector3[4];
            Span<Vector3> cut = stackalloc Vector3[4];
            float sx = hand * .53f, sz = marker == 1 ? .39f : marker == 2 ? -.46f : -.18f;
            float datum = marker == 2 ? .155f : .175f;
            var pointed = new Vector3(0,h,0);
            for (int i=0; i<4; i++)
            {
                Vector3 edge = i switch { 0 => Vector3.UnitX, 1 => Vector3.UnitZ,
                    2 => -Vector3.UnitX, _ => -Vector3.UnitZ };
                rim[i] = edge*r;
                float slope = sx*rim[i].X + sz*rim[i].Z;
                cut[i] = Vector3.Lerp(rim[i],pointed,(datum+slope)/(h+slope));
            }
            Color root = Color.Lerp(retainingBronze,new Color(81,120,127),.53f);
            Color vein = Color.Lerp(crystal,new Color(218,247,224),.73f);
            Color cutShade = Color.Lerp(crystal,new Color(91,139,155),.48f);
            for (int i=0;i<4;i++)
            {
                int j=(i+1)&3;
                Vector3 along=Vector3.Normalize(rim[j]-rim[i]);
                Face(rim[j],rim[i],-pointed,root,root,retainingBronze,along,false);
                Face(rim[i],rim[j],cut[j],root,root,crystal,along,false);
                Face(rim[i],cut[j],cut[i],root,crystal,crystal,along,false);
            }
            // Two domains in the same break face. Keep UVs continuous across
            // their common edge; the brightness step describes a mineral twin.
            Face(cut[0],cut[1],cut[2],vein,vein,crystal,Vector3.Zero,true);
            Face(cut[0],cut[2],cut[3],cutShade,cutShade,crystal,Vector3.Zero,true);
            void Face(Vector3 a,Vector3 b,Vector3 c,Color ca,Color cb,Color cc,Vector3 along,bool cap)
            {
                Vector3 n=Vector3.Cross(c-a,b-a);
                Vector2 UV(Vector3 v) => cap
                    ? new(.157f+v.X*.09f,.139f+v.Z*.09f)
                    : new(.157f+Vector3.Dot(v,along)*.09f,.139f-v.Y*.09f);
                mesh.AddTriangle(center+a,center+b,center+c,n,ca,cb,cc,UV(a),UV(b),UV(c));
            }
        }

        // The three snapped waystones took a corner off the lower footing. Cut the
        // existing volume rather than overlaying a cracked decal. The intact collar
        // above still bears on a full square, and the old collision radius is kept.
        private static void AddSpalledTrailFoot(MeshBuilder mesh, Vector3 center, float height,
            float yaw, int side, int marker, Color baseTint, Color capTint)
        {
            const float half=1.075f, tile=.42f;
            Matrix turn=Matrix.CreateRotationY(yaw);
            int hand=-side;
            float v=MathF.Max(.25f,height*tile);
            float bite=marker==1?.43f:marker==2?.48f:.40f;
            float split=marker==2?.76f:marker==5?.70f:.73f;
            // Canonical damaged corner is (+X,+Z); mirror it to face the path.
            Vector3 L(int j,int course)
            {
                float t=course==0?0:course==1?split:course==2?split+.095f:1;
                if ((j==2 || j==3) && (course==1 || course==2)) t+=j==2?-.075f:.075f;
                float w=course==0?.055f:course==1?bite*.52f:course==2?bite*.85f:bite;
                Vector2 c=j switch { 0=>new(-half,-half),1=>new(half,-half),
                    2=>new(half,half-w),3=>new(half-w*.88f,half),_=>new(-half,half) };
                return new(hand*c.X,(t-.5f)*height,c.Y);
            }
            Vector3 World(Vector3 p)=>center+Vector3.Transform(p,turn);
            Color Tint(Vector3 p)=>Color.Lerp(baseTint,capTint,MathHelper.Clamp(.5f+p.Y/height,0f,1f));
            Vector2 Uv(Vector3 p,int j)
            {
                float s=j switch {0=>half-p.X,1=>half-hand*p.Z,3=>p.X+half,_=>half+hand*p.Z};
                if(j==2) return new(.145f+p.Z*.038f,.14f+.032f*p.Y); // continuous unjointed fracture
                if(j==5) return new((p.X+half)*tile,(half-p.Z)*tile);
                if(j==6) return new((p.Z+half)*tile,(half-p.X)*tile);
                return new(s*tile,(.5f-p.Y/height)*v);
            }
            void Tri(Vector3 a,Vector3 b,Vector3 c,int j,int band)
            {
                Vector3 n=Vector3.Cross(b-a,c-a);
                if(j==5)n=Vector3.Up;else if(j==6)n=Vector3.Down;
                else if(Vector3.Dot(n,new Vector3((a.X+b.X+c.X)/3f,0,(a.Z+b.Z+c.Z)/3f))<0f)n=-n;
                Color C(Vector3 p)=>j!=2?Tint(p):band==1?new Color(247,224,179):
                    Color.Lerp(new Color(125,142,143),new Color(183,172,152),.5f+p.Y/height);
                mesh.AddTriangle(World(a),World(b),World(c),Vector3.TransformNormal(n,turn),
                    C(a),C(b),C(c),Uv(a,j),Uv(b,j),Uv(c,j));
            }
            for(int j=0;j<5;j++)
            {
                int next=(j+1)%5;
                // Keep the undamaged back and outside walls unsplit. Only the two
                // adjoining faces and the fracture itself need the intermediate ledges.
                int step=j==0||j==4?3:1;
                for(int k=0;k<3;k+=step)
                {
                    Vector3 a=L(j,k),b=L(next,k),c=L(next,k+step),d=L(j,k+step);
                    if(j!=2){Tri(a,b,c,j,k);Tri(a,c,d,j,k);continue;}
                    // A split rock exposes two rough planes. Leave both boundary
                    // edges in their original face and draw the pale tilted bed
                    // through the common cleft, not over it as a floating stripe.
                    Vector3 Crease(int row)
                    {
                        Vector3 p=Vector3.Lerp(L(2,row),L(3,row),row==1?.38f:row==2?.56f:.48f);
                        if(row==1||row==2) p-=new Vector3(hand*.046f,0,.049f);
                        return p;
                    }
                    Vector3 lo=Crease(k), hi=Crease(k+step);
                    Tri(a,lo,hi,j,k);Tri(a,hi,d,j,k);
                    Tri(lo,b,c,j,k);Tri(lo,c,hi,j,k);
                }
            }
            for(int j=1;j<=3;j++)
            {
                Tri(L(0,3),L(j,3),L(j+1,3),5,0);
                Tri(L(0,0),L(j+1,0),L(j,0),6,0);
            }
        }

        // Broken waystones expose a single oblique mineral bed. The lower lip,
        // dark recess and pale sheared face share edges; nothing is overlaid on
        // the shaft. Both end rims still meet the old collar and lantern bed.
        private static void AddShearedWaystone(MeshBuilder stone, Vector3 foot,
            float height, float yaw, int hand, Color baseStone, Color cutStone)
        {
            Color shale = new(62, 67, 73), mineral = new(200, 172, 125);
            Color lip = Color.Lerp(cutStone, mineral, .48f);
            // Eight samples along the existing square: the four side midpoints
            // give the break a distinct turn without widening the old silhouette.
            Vector3 Corner(int j)
            {
                float a = yaw + (j & 3) * (MathF.PI * .5f);
                return new Vector3(MathF.Cos(a), 0f, MathF.Sin(a));
            }
            Vector3 Axis(int j) => (j & 1) == 0 ? Corner((j & 7) / 2)
                : (Corner((j & 7) / 2) + Corner((j & 7) / 2 + 1)) * .5f;
            float Break(int j) => ((hand > 0 ? j : 8 - j) & 7) switch
            {
                0 => .69f, 1 => .51f, 2 => .55f, 3 => .38f,
                4 => .31f, 5 => .45f, 6 => .47f, _ => .65f
            };
            Vector3 Point(int j, float fraction, float inset)
                => Axis(j) * ((.74f - .14f * fraction) * inset) + Vector3.Up * (fraction * height);
            for (int j = 0; j < 8; j++)
            {
                int k = (j + 1) & 7;
                Vector3 a = Point(j, 0f, 1f), b = Point(k, 0f, 1f);
                Vector3 outward = Axis(j) + Axis(k);
                float u0 = j / 8f, u1 = (j + 1) / 8f;
                void Tri(Vector3 p, Vector3 q, Vector3 r, Color cp, Color cq, Color cr, float up, float uq, float ur)
                {
                    Vector3 n = Vector3.Normalize(Vector3.Cross(r - p, q - p));
                    if (Vector3.Dot(n, outward) < 0f) n = -n;
                    stone.AddTriangle(foot+p, foot+q, foot+r, n, cp, cq, cr,
                        new Vector2(up, -p.Y * .42f), new Vector2(uq, -q.Y * .42f), new Vector2(ur, -r.Y * .42f));
                }
                void Strip(float fj, float fk, float shrink, Color lo, Color hi)
                {
                    Vector3 c = Point(k, fk, shrink), d = Point(j, fj, shrink);
                    Tri(a,b,c,lo,lo,hi,u0,u1,u1); Tri(a,c,d,lo,hi,hi,u0,u1,u0);
                    a = d; b = c;
                }
                float fj = Break(j), fk = Break(k);
                Strip(fj - .06f, fk - .06f, 1f, baseStone, lip);
                Strip(fj - .025f, fk - .025f, .88f, lip, shale);
                Strip(fj + .015f, fk + .015f, .88f, shale, shale);
                Strip(fj + .065f, fk + .065f, 1f, mineral, mineral);
                Strip(1f, 1f, 1f, cutStone, cutStone);
            }
        }

        // Two toppled trail drums have cleaved along a pale bed. The old boxes
        // had corners outside their interaction cylinders. Break back both
        // ends and model the split into the crown itself, not as a dark decal.
        private static void AddFallenSplitDrum(MeshBuilder mesh, Vector3 foot, float h,
            float yaw, Color weathered, Color ochre)
        {
            const int last = 6;
            float co = MathF.Cos(yaw), si = MathF.Sin(yaw);
            Vector3 Rot(Vector3 p) => new(co*p.X+si*p.Z, p.Y, -si*p.X+co*p.Z);
            static float Along(int j) => j switch { 0=>-.73f,1=>-.60f,2=>-.41f,
                3=>-.08f,4=>.38f,5=>.60f,_=>.73f };
            static float Width(int j) => j switch { 0 or last => 0f, 1=>.38f,5=>.36f,_=>.52f };
            static float Fault(int j) => j switch { 1=>-.11f,2=>-.04f,3=>.105f,4=>.06f,5=>.13f,_=>0f };
            Vector3 Crown(int j, int k)
            {
                float w=Width(j), z=Along(j), f=Fault(j), gap=w*.105f;
                float x=k switch { 0=>-w,1=>f-gap,2=>f,3=>f+gap,_=>w };
                float lift=j==3 ? .15f : .04f-.11f*z;
                float y=h+lift-.15f*MathF.Abs(x-f)-(k==2 ? .30f*w : 0f);
                return new(x,y,z);
            }
            Color rind=new(124,132,128), bedding=new(114,115,124);
            Color pale=new(228,212,171), split=new(61,66,74), face=new(176,170,151);
            Color CapTint(int j,int k)
            {
                // Fresh powder remains on the lower ledge of the cleft. On a
                // split block it follows the lip, not the repeating wall mortar.
                if(k==2)return split;
                if(k==1 || k==3)return j is 2 or 3 or 4 ? pale : face;
                return Color.Lerp(rind,face,(j==2 || j==5) ? .65f : .18f);
            }
            for(int j=0;j<last;j++)
            {
                for(int k=0;k<4;k++)
                {
                    var a=Crown(j,k);var b=Crown(j+1,k);var c=Crown(j+1,k+1);var d=Crown(j,k+1);
                    Tri(a,b,c,Vector3.Up,CapTint(j,k),CapTint(j+1,k),CapTint(j+1,k+1));
                    Tri(a,c,d,Vector3.Up,CapTint(j,k),CapTint(j+1,k+1),CapTint(j,k+1));
                }
                Wall(Crown(j,0),Crown(j+1,0)); Wall(Crown(j+1,4),Crown(j,4));
                Vector3 aa=Crown(j,0),bb=Crown(j+1,0),cc=Crown(j+1,4),dd=Crown(j,4);
                aa.Y=bb.Y=cc.Y=dd.Y=0f;
                Tri(aa,cc,bb,Vector3.Down,weathered,weathered,weathered);
                Tri(aa,dd,cc,Vector3.Down,weathered,weathered,weathered);
            }
            void Wall(Vector3 a,Vector3 b)
            {
                Vector3 Layer(Vector3 p,int k)
                {
                    float bed=h*.61f+.12f*p.Z-.045f*p.X;
                    p.Y=k switch { 0=>0f,1=>bed,2=>bed+.038f,_=>p.Y };
                    return p;
                }
                for(int k=0;k<3;k++)
                {
                    var p=Layer(a,k);var q=Layer(b,k);var r=Layer(b,k+1);var s=Layer(a,k+1);
                    Color lo=k==1?pale:k==0?weathered:bedding,hi=k==1?face:k==0?rind:Color.Lerp(rind,ochre,.38f);
                    Vector3 outDir=new(a.X+b.X,0f,a.Z+b.Z);
                    Tri(p,q,r,outDir,lo,lo,hi);Tri(p,r,s,outDir,lo,hi,hi);
                }
            }
            void Tri(Vector3 a,Vector3 b,Vector3 c,Vector3 outDir,Color ca,Color cb,Color cc)
            {
                // Each end contracts to a single corner, like a broken prow.
                if(a==b || b==c || c==a)return;
                Vector3 n=Vector3.Cross(b-a,c-a);
                if(Vector3.Dot(n,outDir)<0f){(b,c)=(c,b);(cb,cc)=(cc,cb);n=-n;}
                // Orient the old ruin-stone grain along the long bed; keep the
                // freshly exposed flat and fissure walls inside one stone tile.
                Vector2 U(Vector3 p) => MathF.Abs(outDir.Y)>.5f
                    ? new(.169f+p.X*.21f+p.Z*.007f,.125f+p.Z*.128f)
                    : new(.17f+p.X*.105f+p.Z*.14f,.22f-.18f*p.Y/(h+.15f));
                mesh.AddTriangle(foot+Rot(a),foot+Rot(b),foot+Rot(c),Rot(n),ca,cb,cc,U(a),U(b),U(c));
            }
        }

        // A length of the entrance lantern's broken conductor, left in its bed.
        // The bronze ferrule and both ends share one closed stone shell. The split
        // faces expose a mineral seam, not another glowing objective or halo.
        private static void AddFallenLanternCore(MeshBuilder mesh, Vector3 foot, float h, float yaw)
        {
            float co = MathF.Cos(yaw), si = MathF.Sin(yaw);
            Vector3 Rotate(Vector3 v) => new(v.X * co + v.Z * si, v.Y, -v.X * si + v.Z * co);
            Vector2 Corner(int j) => (j & 7) switch
            {
                0 => new(-.32f,0f), 1 => new(.32f,0f), 2 => new(.52f,.17f),
                3 => new(.52f,.78f), 4 => new(.31f,1f), 5 => new(-.31f,1f),
                6 => new(-.52f,.78f), _ => new(-.52f,.17f)
            };
            Vector3 Ring(int j, float z, float spread, float raise)
            {
                Vector2 k = Corner(j);
                return new(k.X * spread, h * k.Y + raise * k.Y, z);
            }
            float Break(int j,int end) => end * (.73f - ((j * 7 + (end > 0 ? 3 : 1)) % 8) * .014f);
            Color shale = new(105,100,92), edge = new(172,154,123);
            Color bronze = new(199,148,84), patina = new(75,111,102);
            Color quartz = new(179,201,172), ore = new(78,189,180);
            for (int k = 0; k < 8; k++)
            {
                int j = (k + 1) & 7;
                Vector3 side = new((Corner(k).X + Corner(j).X), Corner(k).Y + Corner(j).Y - 1f, 0);
                Vector3 left = Ring(k,Break(k,-1),.93f,0), right = Ring(j,Break(j,-1),.93f,0);
                Band(-.37f,.93f,0,shale,edge); Band(-.32f,1f,.15f,patina,bronze);
                Band(-.10f,1f,.15f,bronze,bronze); Band(-.05f,.93f,0,patina,shale);
                Strip(left,right,Ring(j,Break(j,1),.93f,0),Ring(k,Break(k,1),.93f,0),side,shale,edge);
                Cap(-1); Cap(1);
                void Band(float z,float spread,float rise,Color a,Color b)
                {
                    Vector3 nextL = Ring(k,z,spread,rise), nextR = Ring(j,z,spread,rise);
                    Strip(left,right,nextR,nextL,side,a,b);
                    left = nextL; right = nextR;
                }
                void Cap(int end)
                {
                    Vector3 lipA=Ring(k,Break(k,end),.93f,0), lipB=Ring(j,Break(j,end),.93f,0);
                    Vector3 centre=new(.07f,h*.60f,end*.60f);
                    Vector3 innerA=Vector3.Lerp(centre,lipA,.59f), innerB=Vector3.Lerp(centre,lipB,.59f);
                    Vector3 gemA=Vector3.Lerp(centre,lipA,.43f), gemB=Vector3.Lerp(centre,lipB,.43f);
                    innerA.Z=innerB.Z=end*.52f; gemA.Z=gemB.Z=end*.515f;
                    Vector3 facing=new(0,0,end);
                    Strip(lipA,lipB,innerB,innerA,facing,edge,shale);
                    Strip(innerA,innerB,gemB,gemA,facing,quartz,quartz);
                    Tri(gemA,gemB,centre,facing,ore,ore,new Color(152,217,202));
                }
            }
            void Strip(Vector3 a,Vector3 b,Vector3 c,Vector3 d,Vector3 outDir,Color lo,Color hi)
            {
                Tri(a,b,c,outDir,lo,lo,hi); Tri(a,c,d,outDir,lo,hi,hi);
            }
            void Tri(Vector3 a,Vector3 b,Vector3 c,Vector3 outDir,Color ca,Color cb,Color cc)
            {
                // The former rectangular fragment's end corners protruded past
                // its cylinder. Clip the convex hull inside it before face normals.
                static Vector3 RoundEnd(Vector3 v)
                {
                    float r2=v.X*v.X+v.Z*v.Z;
                    if(r2>.734f*.734f)
                    {
                        float scale=.734f/MathF.Sqrt(r2);
                        v.X*=scale; v.Z*=scale;
                    }
                    return v;
                }
                a=RoundEnd(a); b=RoundEnd(b); c=RoundEnd(c);
                Vector3 n=Vector3.Cross(b-a,c-a);
                if(Vector3.Dot(n,outDir)<0f)n=-n;
                Vector2 Uv(Vector3 v) => MathF.Abs(outDir.Z)>.5f ? new(v.X*.42f,-v.Y*.42f)
                    : MathF.Abs(outDir.Y)>MathF.Abs(outDir.X) ? new(v.X*.42f,v.Z*.42f) : new(v.Z*.42f,-v.Y*.42f);
                mesh.AddTriangle(foot+Rotate(a),foot+Rotate(b),foot+Rotate(c),Rotate(n),ca,cb,cc,Uv(a),Uv(b),Uv(c));
            }
        }

        // Two split tide horns mark the river crossing, not another lit objective.
        // Their deeper tines open towards their own banks. A real sky notch reads
        // from either approach without a cutout texture or a second stone batch.
        // The raised river marker is a cut mineral in a narrow bronze binding,
        // not eight triangular panels of brickwork. Cut the shoulders inward
        // while retaining its four compass points, both tips and old envelope.
        private static void AddRiverKeystone(MeshBuilder stone, Vector3 center, Color bronze, Color glint)
        {
            const float radius = .76f, height = 1.15f;
            Vector3 tip = Vector3.Up * height;
            ReadOnlySpan<Vector3> compass = stackalloc Vector3[]
                { Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitX, -Vector3.UnitZ };
            Color deep = new(81,148,164), milk = Color.Lerp(glint, Color.White, .46f);
            Color paleVein = Color.Lerp(glint, new Color(229,243,219), .72f);
            Color shadow = Color.Lerp(bronze, new Color(75,79,77), .52f);
            for (int i=0; i<4; ++i)
            {
                Vector3 a=compass[i]*radius, b=compass[(i+1)&3]*radius;
                Vector3 tangent=Vector3.Normalize(b-a);
                for (int hand=-1; hand<=1; hand+=2)
                {
                    float y=hand*.078f;
                    Vector3 lipA=a*(1f-.078f/height)+Vector3.Up*y;
                    Vector3 lipB=b*(1f-.078f/height)+Vector3.Up*y;
                    // A split facet catches a separate reflection. Inset just
                    // the middle shoulder, leaving the original tip and arrises.
                    Vector3 shoulder=(a+b)*.5f*.43f+Vector3.Up*(hand*.47f);
                    Vector3 apex=tip*hand;
                    Face(a,b,lipB,bronze,bronze,shadow);
                    Face(a,lipB,lipA,bronze,shadow,shadow);
                    Face(lipA,lipB,shoulder,deep,deep,glint);
                    Face(lipA,shoulder,apex,deep,glint,milk);
                    // A pale mineral cleavage plane runs from shoulder to tip;
                    // this stays readable with the sun behind the marker.
                    Face(shoulder,lipB,apex,paleVein,Color.Lerp(deep,paleVein,.60f),milk);
                }
                void Face(Vector3 a0,Vector3 b0,Vector3 c0,Color ca,Color cb,Color cc)
                {
                    Vector3 n=Vector3.Cross(b0-a0,c0-a0);
                    if(Vector3.Dot(n,(a0+b0+c0)/3f)<0f) n=-n;
                    // One joint-free patch per face, consistent on both
                    // halves of the narrow setting and across the split facets.
                    Vector2 U(Vector3 v)=>new(.149f+Vector3.Dot(v,tangent)*.050f,.133f-v.Y*.050f);
                    stone.AddTriangle(center+a0,center+b0,center+c0,n,ca,cb,cc,U(a0),U(b0),U(c0));
                }
            }
        }

        private static void AddShoreTideHorn(MeshBuilder stone, Vector3 bed, int hand,
            float yaw, Color foot, Color crown)
        {
            // Local X goes from the river side to the bank side. The rectangular
            // sole and every bevel stay inside the original 0.62 m corner radius.
            ReadOnlySpan<Vector2> profile = stackalloc Vector2[] {
                new(-.53f,.68f), new(-.40f,1.58f), new(-.26f,1.45f),
                new(-.075f,.79f), new(.09f,.87f), new(.37f,1.95f), new(.53f,1.66f) };
            var rotation = Matrix.CreateRotationY(yaw);
            Color shoulder = Color.Lerp(foot,crown,.81f);
            Vector3 Local(Vector2 section,int k) => new(hand * section.X,
                k is 0 or 4 ? 0f : k == 2 ? section.Y : section.Y-.10f,
                k switch { 0 => -.22f, 1 => -.17f, 2 => 0f, 3 => .17f, _ => .22f });
            Vector3 World(Vector3 p) => bed + Vector3.Transform(p,rotation);
            Color Shade(int k) => k is 0 or 4 ? foot : k == 2 ? crown : shoulder;
            void Face(Vector3 a,Vector3 b,Vector3 c,Vector3 facing,Color ca,Color cb,Color cc)
            {
                var n=Vector3.Cross(b-a,c-a);
                if(Vector3.Dot(n,facing)<0f) n=-n;
                Vector2 Uv(Vector3 p) => MathF.Abs(facing.X)>.9f ? new(p.Z*.40f,-p.Y*.40f)
                    : facing.Y!=0f ? new(p.X*.40f,p.Z*.40f) : new(p.X*.40f,-p.Y*.40f);
                stone.AddTriangle(World(a),World(b),World(c),Vector3.TransformNormal(n,rotation),
                    ca,cb,cc,Uv(a),Uv(b),Uv(c));
            }
            for(int j=0;j<profile.Length-1;j++)
            {
                for(int k=0;k<5;k++)
                {
                    int l=(k+1)%5;
                    Vector3 a=Local(profile[j],k), b=Local(profile[j+1],k);
                    Vector3 c=Local(profile[j+1],l), d=Local(profile[j],l);
                    Vector3 outward=k switch { 0 => Vector3.Forward, 3 => Vector3.Backward,
                        4 => Vector3.Down, _ => Vector3.Up };
                    Face(a,b,c,outward,Shade(k),Shade(k),Shade(l));
                    Face(a,c,d,outward,Shade(k),Shade(l),Shade(l));
                }
            }
            for(int end=0;end<2;end++)
            {
                var section=profile[end*(profile.Length-1)];
                var outward=Vector3.UnitX*(hand*(2*end-1));
                for(int k=1;k<4;k++)
                    Face(Local(section,0),Local(section,k),Local(section,k+1),outward,
                        Shade(0),Shade(k),Shade(k+1));
            }
        }

        // Twin stone wave crests frame the hanging crystal from both shores.
        // Their springers sit on the existing cornice. The light slots underneath
        // are open geometry, with closed soffits, not alpha cutouts or painted black.
        private static void AddShoreCrests(MeshBuilder stone, Vector3 bed, Color shade, Color sunstone)
        {
            // Distance from the crystal axis; underside height; weathered ridge height.
            ReadOnlySpan<Vector3> section = stackalloc Vector3[] {
                new(1.02f,-.015f,2.14f), new(1.28f,-.015f,2.46f),
                new(1.62f,.71f,2.13f), new(2.22f,1.02f,1.72f),
                new(2.94f,.85f,1.27f), new(3.58f,-.015f,.77f),
                new(4.16f,-.015f,.28f) };
            Color rim = Color.Lerp(sunstone, new Color(228,203,151), .48f);
            Color cut = Color.Lerp(shade, sunstone, .64f);
            for (int side = -1; side <= 1; side += 2)
            {
                for (int j = 0; j < section.Length-1; ++j)
                {
                    Vector3 a=section[j], b=section[j+1];
                    Vector3 P(Vector3 s, int k)
                    {
                        float y = k==0 || k==5 ? s.Y : k==1 || k==4 ? s.Z-.11f : s.Z;
                        float z = k switch { 0 or 1 => -.48f, 2 => -.35f, 3 => .35f, _ => .48f };
                        return bed + new Vector3(side*s.X,y,z);
                    }
                    // Front / rear masonry is projected in one continuous elevation.
                    // The crown and soffit use continuous horizontal stone grain.
                    for (int k=0; k<6; ++k)
                    {
                        int next=(k+1)%6;
                        Vector3 p=P(a,k), q=P(b,k), r=P(b,next), s=P(a,next);
                        Vector3 n=Vector3.Cross(s-p,q-p)*side;
                        Color lo=k switch { 0 => shade, 1 or 4 => cut, 2 or 3 => rim, _ => shade };
                        Color hi=k switch { 0 or 3 => cut, 1 or 2 => rim, _ => shade };
                        Vector2 Uv(Vector3 v) => k==0 || k==4
                            ? new((v.X-bed.X)*.34f,(bed.Y-v.Y)*.34f)
                            : new((v.X-bed.X)*.34f,(v.Z-bed.Z)*.34f);
                        stone.AddQuad(p,q,r,s,n,lo,lo,hi,hi,Uv(p),Uv(q),Uv(r),Uv(s));
                    }
                    if (j==0) End(a,-side);
                    if (j+2==section.Length) End(b,side);
                    void End(Vector3 sec,int nx)
                    {
                        Vector3 n=new(nx,0,0);
                        for(int k=1;k<5;++k)
                        {
                            Vector3 p=P(sec,0),q=P(sec,k),r=P(sec,k+1);
                            Vector2 Uv(Vector3 v)=>new((v.Z-bed.Z)*.34f,(bed.Y-v.Y)*.34f);
                            stone.AddTriangle(p,q,r,n,cut,cut,cut,Uv(p),Uv(q),Uv(r));
                        }
                    }
                }
            }
        }

        // Paired processional niches: the outer stone envelope still supports the
        // arch exactly as before. Each lancet is cut into the pier, not painted
        // on it. Two canted back planes meet on a spine that can catch side light.
        private static void AddShorePier(MeshBuilder stone, Vector3 foot, float height,
            float yaw, Color lower, Color upper, bool riverStaff = false)
        {
            Matrix rotation = Matrix.CreateRotationY(yaw);
            Vector3 P(float x, float y, float z) =>
                foot + Vector3.Transform(new Vector3(x, y, z), rotation);
            Vector3 N(Vector3 v) => Vector3.TransformNormal(v, rotation);
            Color Course(float y) => Color.Lerp(lower, upper, y / height);
            const float tile = .38f;
            stone.AddQuad(P(-1,height,-1),P(1,height,-1),P(1,height,1),P(-1,height,1),
                Vector3.Up,upper,2*tile,2*tile);
            stone.AddQuad(P(-1,0,-1),P(-1,0,1),P(1,0,1),P(1,0,-1),
                Vector3.Down,lower,2*tile,2*tile);

            float sill=height*.18f, shoulder=height*.65f, peak=height*.86f;
            const float width=.62f;
            ReadOnlySpan<Vector2> opening=stackalloc Vector2[]{
                new(-width,sill),new(width,sill),new(width,shoulder),new(0,peak),new(-width,shoulder)};
            ReadOnlySpan<Vector2> back=stackalloc Vector2[]{
                new(-.46f,sill+.16f),new(.46f,sill+.16f),new(.46f,shoulder-.06f),
                new(0,peak-.32f),new(-.46f,shoulder-.06f)};

            void AddRiverStaff()
            {
                // UVs and the outer planes continue the original side face. Each
                // mark has two long facets and two tapered ends; nothing extrudes.
                const float first = .96f, step = .36f, half = .064f, start = -.70f;
                const int marks = 7;
                Vector3 face = N(Vector3.Left);
                Vector3 Pt(float z, float h, float depth = 0f) => P(-1f + depth, h, z);
                Vector2 Tex(float z, float h) => new((z+1f)*tile, (height-h)*tile);
                void Field(float a,float b,float lo,float hi) => stone.AddQuad(
                    Pt(a,lo),Pt(b,lo),Pt(b,hi),Pt(a,hi),face,
                    Course(lo),Course(lo),Course(hi),Course(hi),Tex(a,lo),Tex(b,lo),Tex(b,hi),Tex(a,hi));
                void Facet(Vector2 a, float da, Vector2 b, float db, Vector2 c, float dc, Color tint)
                {
                    Vector3 u=Pt(a.X,a.Y,da),v=Pt(b.X,b.Y,db),w=Pt(c.X,c.Y,dc);
                    Vector3 n=Vector3.Cross(v-u,w-u); if(Vector3.Dot(n,face)<0f) n=-n;
                    stone.AddTriangle(u,v,w,n,tint,tint,tint,Tex(a.X,a.Y),Tex(b.X,b.Y),Tex(c.X,c.Y));
                }
                float bottom = 0f;
                for(int i=0;i<marks;i++)
                {
                    float h=first+step*i, end=i%3==0?.68f:i%3==1?-.04f:.18f;
                    float lo=h-half,hi=h+half; Field(-1f,1f,bottom,lo);
                    Field(-1f,start,lo,hi);Field(end,1f,lo,hi);
                    Vector2 a=new(start,lo),b=new(end,lo),c=new(end,hi),d=new(start,hi);
                    Vector2 left=new(start+.074f,h),right=new(end-.074f,h);
                    const float cut=.055f;
                    Color bed=new(94,98,98),lip=new(184,172,141);
                    Facet(a,0,b,0,right,cut,lip); Facet(a,0,right,cut,left,cut,lip);
                    Facet(d,0,left,cut,right,cut,bed); Facet(d,0,right,cut,c,0,bed);
                    Facet(a,0,left,cut,d,0,bed); Facet(b,0,c,0,right,cut,bed);
                    bottom=hi;
                }
                Field(-1f,1f,bottom,height);
            }

            for (int side=-1; side<=1; side+=2)
            {
                // A river staff is chiseled into the east pier's inward face. The
                // wide recesses are datum marks; the short ones split the intervals.
                // Replace the surface itself so neither decals nor protrusions
                // can flicker against the original silhouette at a grazing angle.
                if (riverStaff && side == -1)
                    AddRiverStaff();
                else
                    stone.AddQuad(P(side,0,side),P(side,0,-side),P(side,height,-side),P(side,height,side),
                        N(new Vector3(side,0,0)),lower,lower,upper,upper,
                        new(0,height*tile),new(2*tile,height*tile),new(2*tile,0),Vector2.Zero);

                // Front and back share a carved profile with a broad sill, upright
                // cheeks and a high point that visually carries the overhanging lintel.
                Vector3 Q(float x,float h,float depth=0f) => P(x,h,side*(1f-depth));
                Vector3 outward=N(new Vector3(0,0,side));
                // Local metre UVs stay continuous across the untouched face and the cut.
                Vector2 UV(Vector3 p)
                {
                    Vector3 d=p-foot;
                    float u=Vector3.Dot(d,N(Vector3.UnitX));
                    return new((1f+side*u)*tile,(height-d.Y)*tile);
                }
                void Face(Vector3 a,Vector3 b,Vector3 c,Vector3 d) =>
                    stone.AddQuad(a,b,c,d,outward,Course(a.Y-foot.Y),Course(b.Y-foot.Y),
                        Course(c.Y-foot.Y),Course(d.Y-foot.Y),UV(a),UV(b),UV(c),UV(d));
                Face(Q(-1,0),Q(1,0),Q(1,sill),Q(-1,sill));
                Face(Q(-1,sill),Q(-width,sill),Q(-width,shoulder),Q(-1,shoulder));
                Face(Q(width,sill),Q(1,sill),Q(1,shoulder),Q(width,shoulder));
                Face(Q(-1,shoulder),Q(-width,shoulder),Q(0,peak),Q(-1,peak));
                Face(Q(width,shoulder),Q(1,shoulder),Q(1,peak),Q(0,peak));
                Face(Q(-1,peak),Q(1,peak),Q(1,height),Q(-1,height));

                Color shade=Color.Lerp(lower,new Color(72,77,84),.58f);
                Color ridge=Color.Lerp(upper,new Color(183,149,112),.35f);
                for (int j=0;j<5;j++)
                {
                    int k=(j+1)%5; Vector2 a=opening[j], b=opening[k], c=back[k],d=back[j];
                    Vector3 pa=Q(a.X,a.Y),pb=Q(b.X,b.Y),pc=Q(c.X,c.Y,.30f),pd=Q(d.X,d.Y,.30f);
                    // At the pointed head the inset outline has a different slope;
                    // shade each return triangle by its own plane, not the quad average.
                    Vector3 n1=Vector3.Cross(pb-pa,pc-pa), n2=Vector3.Cross(pc-pa,pd-pa);
                    if(Vector3.Dot(n1,outward)<0f)n1=-n1;
                    if(Vector3.Dot(n2,outward)<0f)n2=-n2;
                    float u=Vector2.Distance(a,b)*tile, v=.32f*tile;
                    stone.AddTriangle(pa,pb,pc,n1,Course(a.Y),Course(b.Y),shade,
                        Vector2.Zero,new(u,0),new(u,v));
                    stone.AddTriangle(pa,pc,pd,n2,Course(a.Y),shade,shade,
                        Vector2.Zero,new(u,v),new(0,v));
                }
                Vector3 tip=Q(0,back[3].Y,.30f),crest=Q(0,back[2].Y,.12f),baseSpine=Q(0,back[0].Y,.12f);
                for(int hand=-1;hand<=1;hand+=2)
                {
                    Vector3 lo=Q(hand*.46f,back[0].Y,.30f),hi=Q(hand*.46f,back[2].Y,.30f);
                    Vector3 n=Vector3.Cross(hi-lo,baseSpine-lo);
                    if(Vector3.Dot(n,outward)<0f)n=-n;
                    stone.AddQuad(lo,hi,crest,baseSpine,n,shade,shade,ridge,ridge,UV(lo),UV(hi),UV(crest),UV(baseSpine));
                    n=Vector3.Cross(crest-hi,tip-hi); if(Vector3.Dot(n,outward)<0f)n=-n;
                    stone.AddTriangle(hi,crest,tip,n,shade,ridge,ridge,UV(hi),UV(crest),UV(tip));
                }
                // The projecting central spine also has a visible bottom return.
                stone.AddTriangle(Q(-.46f,back[0].Y,.30f),Q(.46f,back[0].Y,.30f),baseSpine,
                    Vector3.Down,shade,shade,ridge,new(0,0),new(.92f*tile,0),new(.46f*tile,.18f*tile));
            }
        }

        // A band of pale river-stone curls set into dark green tesserae crowns the
        // crossing. The pattern is actual face partitioning, not a coplanar decal.
        // A run of identical tiles shares one quad so there is no extra stone draw.
        private static void AddShoreRiverFrieze(MeshBuilder mesh, Vector3 center, Color foot, Color crown)
        {
            const float x = 4.4f, y = .40f, z = .95f, tile = .32f;
            Vector3 P(float a,float b,float c) => center + new Vector3(a,b,c);
            mesh.AddQuad(P(-x,y,-z),P(x,y,-z),P(x,y,z),P(-x,y,z),Vector3.Up,crown,2*x*tile,2*z*tile);
            mesh.AddQuad(P(-x,-y,-z),P(-x,-y,z),P(x,-y,z),P(x,-y,-z),Vector3.Down,foot,2*x*tile,2*z*tile);
            // A square spiral partitioned into 16 disjoint rectangles on a 10 x 7
            // grid: (left, bottom, width, height). The first nine are pale stone.
            ReadOnlySpan<(int x, int y, int w, int h)> stones = stackalloc (int,int,int,int)[] {
                (0,0,7,1),(8,0,1,7),(2,6,6,1),(6,1,1,4),(2,2,1,4),(4,2,1,3),
                (9,0,1,1),(3,2,1,1),(5,4,1,1),
                (0,1,2,6),(7,0,1,6),(9,1,1,6),(2,1,4,1),(3,5,4,1),(5,2,1,2),(3,3,1,2)
            };
            for (int side = -1; side <= 1; side += 2)
            {
                mesh.AddQuad(P(side*x,-y,side*z),P(side*x,-y,-side*z),P(side*x,y,-side*z),P(side*x,y,side*z),
                    new Vector3(side,0,0),foot,foot,crown,crown,new(0,2*y*tile),new(2*z*tile,2*y*tile),new(2*z*tile,0),Vector2.Zero);
                const int cols = 10, repeats = 5;
                const float edge = 3.96f, low = -.265f, high = .265f;
                Color green = new(57,105,106), pale = new(229,187,123);
                Color Shade(float h) => Color.Lerp(foot,crown,(h+y)/(2*y));
                void Band(float l,float r,float b,float t,bool neutral,Color ink)
                {
                    var lo=neutral?Shade(b):ink;var hi=neutral?Shade(t):ink;
                    Vector2 Uv(float a,float h) => new((a+x)*tile,(y-h)*tile);
                    mesh.AddQuad(P(side*l,b,side*z),P(side*r,b,side*z),P(side*r,t,side*z),P(side*l,t,side*z),
                        new Vector3(0,0,side),lo,lo,hi,hi,Uv(l,b),Uv(r,b),Uv(r,t),Uv(l,t));
                }
                Band(-x,x,-y,low,true,default); Band(-x,x,high,y,true,default);
                Band(-x,-edge,low,high,true,default); Band(edge,x,low,high,true,default);
                for (int rep=0; rep<repeats; ++rep)
                {
                    float X(int k) => MathHelper.Lerp(-edge,edge,(rep*cols+k)/(float)(cols*repeats));
                    static float Y(int k) => MathHelper.Lerp(low,high,k/7f);
                    for (int i=0; i<stones.Length; ++i)
                    {
                        var r = stones[i];
                        Band(X(r.x),X(r.x+r.w),Y(r.y),Y(r.y+r.h),false,i<9?pale:green);
                    }
                }
            }
        }

        // Section of the two springing brackets, looking across the opening. The
        // heel is bedded into the jamb; the cove opens toward the river passage.
        // The three courses share their edges (including the recessed bed) so the
        // profile reads from underneath without overlays or coincident stone faces.
        private static void AddShoreCorbel(MeshBuilder stone, Vector3 heel, int hand, Color dark, Color mid)
        {
            // height, projection from pier axis, half width. Both brackets stay
            // inside the old 1.50 x 1.00 x 1.90 m dress-stone envelope.
            ReadOnlySpan<Vector3> rings = stackalloc Vector3[] {
                new(0f,1.20f,.73f), new(.09f,1.28f,.79f), new(.18f,1.30f,.79f),
                new(.30f,1.36f,.80f), new(.44f,1.49f,.82f), new(.54f,1.68f,.85f),
                new(.59f,1.77f,.88f), new(.69f,1.77f,.88f), new(.72f,1.72f,.84f),
                new(.76f,1.72f,.84f), new(.80f,1.97f,.92f), new(.88f,2.10f,.95f),
                new(1f,2.10f,.95f) };
            Vector3 Corner(Vector3 r, int k) => heel + new Vector3(
                hand * (k == 1 || k == 2 ? r.Y : .60f), r.X, k < 2 ? r.Z : -r.Z);
            Vector2 SideUV(Vector3 p, bool end) => new(
                .05f + (end ? p.Z-heel.Z+.95f : hand*(p.X-heel.X)-.60f) * .11f,
                .045f+(1f-(p.Y-heel.Y))*.14f);
            for (int k=0; k<4; k++)
            {
                bool end=(k&1)!=0;
                Vector3 outward=k==0?Vector3.Backward:k==1?Vector3.Right*hand:
                    k==2?Vector3.Forward:Vector3.Left*hand;
                for (int j=1; j<rings.Length; j++)
                {
                    Vector3 a=Corner(rings[j-1],k), b=Corner(rings[j-1],(k+1)%4);
                    Vector3 c=Corner(rings[j],(k+1)%4), d=Corner(rings[j],k);
                    Vector3 n=Vector3.Cross(b-a,d-a);
                    if (Vector3.Dot(n,outward)<0) n=-n;
                    Color lo=Color.Lerp(dark,mid,rings[j-1].X), hi=Color.Lerp(dark,mid,rings[j].X);
                    if (j==9) lo=hi=Color.Lerp(dark,new Color(70,72,79),.55f);
                    stone.AddQuad(a,b,c,d,n,lo,lo,hi,hi,SideUV(a,end),SideUV(b,end),SideUV(c,end),SideUV(d,end));
                }
            }
            for (int j=0; j<rings.Length; j+=rings.Length-1)
            {
                Vector3 r=rings[j];
                Vector3 a=Corner(r,0), b=Corner(r,1), c=Corner(r,2), d=Corner(r,3);
                stone.AddQuad(a,b,c,d,j==0?Vector3.Down:Vector3.Up,
                    j==0?dark:mid,.24f,.20f);
            }
        }

        // A flat arch (a jack arch): broad springers support the outward-splayed
        // joints, and a pale central wedge sits directly under the suspended key.
        // Only the two exposed faces are relieved; its jambs, soffit, and clear
        // opening retain the original dimensions. This stays in the stone batch.
        private static void AddShoreArchLintel(MeshBuilder stone, Vector3 c, Color foot, Color crown)
        {
            float x = ShoreLintelHalf.X, y = ShoreLintelHalf.Y, z = ShoreLintelHalf.Z;
            const float inset = .095f, tile = .32f;
            Vector3 P(float u, float v, float w) => c + new Vector3(u, v, w);
            stone.AddQuad(P(-x,y,-z), P(x,y,-z), P(x,y,z), P(-x,y,z), Vector3.Up, crown, 2*x*tile, 2*z*tile);

            ReadOnlySpan<float> bot = stackalloc float[] { -x, -4.94f, -2.86f, -.72f, .72f, 2.86f, 4.94f, x };
            ReadOnlySpan<float> top = stackalloc float[] { -x, -5.14f, -3.29f, -1.08f, 1.08f, 3.29f, 5.14f, x };
            // The seven face stones continue through the underside. Six cut joints
            // rise into the soffit and feather to the original silhouette. The arch
            // keeps its contact datums and the stone batch gains no overlay or draw.
            for (int i=0; i<7; ++i)
            {
                float l=bot[i], r=bot[i+1];
                Color grain=Color.Lerp(foot,crown,i==3 ? .52f : (i&1)==0 ? .13f : .23f);
                Color joint=Color.Lerp(foot,new Color(72,70,76),.69f);
                if(i!=0) { Band(l,l+.028f,.064f,.064f,joint,joint); Band(l+.028f,l+.090f,.064f,0f,joint,grain); }
                Band(i==0?l:l+.090f,i==6?r:r-.090f,0f,0f,grain,grain);
                if(i!=6) { Band(r-.090f,r-.028f,0f,.064f,grain,joint); Band(r-.028f,r,.064f,.064f,joint,joint); }
                void Band(float a,float b,float da,float db,Color ca,Color cb)
                {
                    Strip(-z,-z+inset,0f,1f); Strip(-z+inset,z-inset,1f,1f); Strip(z-inset,z,1f,0f);
                    void Strip(float za,float zb,float wa,float wb)
                    {
                        Vector3 al=P(a,-y+da*wa,za), ar=P(b,-y+db*wa,za);
                        Vector3 bl=P(a,-y+da*wb,zb), br=P(b,-y+db*wb,zb);
                        Tri(al,ar,br,ca,cb,cb); Tri(al,br,bl,ca,cb,ca);
                    }
                    void Tri(Vector3 v,Vector3 w,Vector3 t,Color cv,Color cw,Color ct) =>
                        stone.AddTriangle(v,w,t,Vector3.Cross(w-v,t-v),cv,cw,ct,Uv(v),Uv(w),Uv(t));
                }
                Vector2 Uv(Vector3 v) => new(((2*i)%3+.14f+.72f*((v.X-c.X-l)/(r-l)))/3f,
                    .035f+.18f*((v.Z-c.Z+z)/(2f*z)));
            }
            for (int side = -1; side <= 1; side += 2)
            {
                Vector3 end = new(side, 0, 0);
                stone.AddQuad(P(side*x,-y,z), P(side*x,-y,-z), P(side*x,y,-z), P(side*x,y,z),
                    end,foot,foot,crown,crown,new(0,2*y*tile),new(2*z*tile,2*y*tile),new(2*z*tile,0),Vector2.Zero);

                Vector3 normal = new(0, 0, side);
                Color mortar = new(104, 103, 113);
                int block = -1;
                float uvLeft = 0f, uvWidth = 1f;
                void Quad(Vector3 a, Vector3 b, Vector3 d, Vector3 e, Vector3 n, Color bottom, Color top)
                {
                    stone.AddQuad(a,b,d,e,n,bottom,bottom,top,top,Uv(a),Uv(b),Uv(d),Uv(e));
                }
                Vector2 Uv(Vector3 p)
                {
                    if (block < 0) return new((p.X-c.X+x)*tile, (y+c.Y-p.Y)*tile);
                    // Map the exposed face into the grain of ONE authored ashlar,
                    // not a miniature course of brickwork inside each stone.
                    float u = (p.X - c.X - uvLeft) / uvWidth;
                    if ((block & 1) != 0) u = 1f - u;
                    float col = (block * 2) % 3;
                    return new((col + .14f + .72f*u) / 3f, .035f+.18f*((y+c.Y-p.Y)/(2f*y)));
                }
                // Splayed joints have a vertical component to their side normals.
                // Their inset and outer edges are not necessarily parallel; preserve the
                // existing two triangles and light each actual plane on both approaches.
                void Bevel(Vector3 a, Vector3 b, Vector3 d, Vector3 e, Color bottom, Color top)
                {
                    Face(a, b, d, bottom, bottom, top);
                    Face(a, d, e, bottom, top, top);
                    void Face(Vector3 p, Vector3 q, Vector3 r, Color cp, Color cq, Color cr)
                    {
                        Vector3 n = Vector3.Cross(q - p, r - p);
                        if (n.Z * side < 0f) n = -n;
                        stone.AddTriangle(p, q, r, n, cp, cq, cr, Uv(p), Uv(q), Uv(r));
                    }
                }
                // Seven individual wedge stones, no transparent or coplanar layers.
                // The end joints are near vertical over the pillars and fan inward
                // toward the foot of the centre stone. Symmetric in both approaches.
                float bed = side*(z-inset), face = side*z;
                Quad(P(-x,-y,bed),P(x,-y,bed),P(x,y,bed),P(-x,y,bed),normal,mortar,mortar);
                for (int i=0; i<7; i++)
                {
                    // Leave a real narrow mortar valley between adjoining beveled edges.
                    float gapL = i==0 ? 0f : .030f, gapR = i==6 ? 0f : .030f;
                    float l0 = bot[i]+gapL, r0 = bot[i+1]-gapR, l1 = top[i]+gapL, r1 = top[i+1]-gapR;
                    block = i; uvLeft = MathF.Min(l0,l1); uvWidth = MathF.Max(r0,r1)-uvLeft;
                    Vector3 a=P(l0,-y,bed), b=P(r0,-y,bed), d=P(r1,y,bed), e=P(l1,y,bed);
                    const float bevel=.074f;
                    Vector3 A=P(l0+bevel,-y+bevel,face), B=P(r0-bevel,-y+bevel,face);
                    Vector3 D=P(r1-bevel,y-bevel,face), E=P(l1+bevel,y-bevel,face);
                    float variation = i==3 ? .63f : (i==1||i==5 ? .20f : .03f);
                    Color lo=Color.Lerp(foot,new Color(208,182,133),variation);
                    Color hi=Color.Lerp(crown,new Color(245,213,151),variation);
                    Quad(A,B,D,E,normal,lo,hi);
                    Bevel(a,b,B,A,lo,lo);
                    Bevel(B,b,d,D,lo,hi);
                    Bevel(E,D,d,e,hi,hi);
                    Bevel(a,A,E,e,lo,hi);
                }
            }
        }

        // Bed each rigid flagstone into the north-shore grade. Sample the same triangle
        // surface the player stands on; keep its horizontal footprint and textured face.
        private static void AddThresholdSlab(MeshBuilder stone, float x, float z, float width,
            float yaw, Color rim, Color face, float depth = 1.35f, float uvTile = 0.30f, int trailSide = 0, bool riverSeal = false)
        {
            const float lip = 0.070f, thickness = 0.24f;
            var rot = Matrix.CreateRotationY(yaw);
            Vector3 across = Vector3.Transform(Vector3.Right, rot);
            Vector3 along = Vector3.Transform(Vector3.Backward, rot);
            Vector3 center = new(x, CanyonTerrain.SampleRenderedHeight(x, z) + lip, z);
            Vector3 ex = across * (width * 0.5f), ez = along * (depth * 0.5f);
            float Bed(Vector3 d) => CanyonTerrain.SampleRenderedHeight(x + d.X, z + d.Z);
            ex.Y = 0.5f * (Bed(ex) - Bed(-ex));
            ez.Y = 0.5f * (Bed(ez) - Bed(-ez));
            if (trailSide == 0)
            {
                // A rigid plane through the middle can slice through the rising
                // bank at a corner. Seat the five shore flags against the highest
                // point below their footprint without bending the dressed tread.
                // On each rendered terrain triangle the height difference is
                // affine: clipped ground edges + slab corners contain its extrema.
                float hw = width * .5f, hd = depth * .5f;
                var uxz = new Vector2(across.X, across.Z);
                var vz = new Vector2(along.X, along.Z);
                Vector2 origin = new(x, z);
                float lift = 0f;
                void Sample(Vector2 p)
                {
                    Vector2 q = p-origin;
                    float plane = center.Y + Vector2.Dot(q,uxz) * (ex.Y/hw)
                        + Vector2.Dot(q,vz) * (ez.Y/hd);
                    // Lowest exposed arris is 18 mm below the plane; leave 6 mm
                    // above the bank to avoid depth fighting at the seated edge.
                    lift = MathF.Max(lift, CanyonTerrain.SampleRenderedHeight(p.X,p.Y) + .024f - plane);
                }
                Vector2 dx = uxz*hw, dz = vz*hd;
                Sample(origin-dx-dz); Sample(origin+dx-dz);
                Sample(origin-dx+dz); Sample(origin+dx+dz);
                float bx = MathF.Abs(dx.X)+MathF.Abs(dz.X), bz = MathF.Abs(dx.Y)+MathF.Abs(dz.Y);
                float[] xs = CanyonTerrain.LightPatchAxis(true,x-bx,x+bx);
                float[] zs = CanyonTerrain.LightPatchAxis(false,z-bz,z+bz);
                for (int gz=0;gz+2<zs.Length;gz+=2)
                    for (int gx=0;gx+2<xs.Length;gx+=2)
                    {
                        Vector2 l=new(xs[gx],zs[gz]),r=new(xs[gx+2],zs[gz]);
                        Vector2 farLeft=new(xs[gx],zs[gz+2]),f=new(xs[gx+2],zs[gz+2]);
                        Segment(l,r); Segment(farLeft,f); Segment(l,farLeft); Segment(r,f); Segment(l,f);
                    }
                void Segment(Vector2 a, Vector2 b)
                {
                    Vector2 q=a-origin,v=b-a;
                    float first=0f,last=1f;
                    if (!Clip(Vector2.Dot(q,uxz),Vector2.Dot(v,uxz),hw) ||
                        !Clip(Vector2.Dot(q,vz),Vector2.Dot(v,vz),hd)) return;
                    Sample(a+v*first); Sample(a+v*last);
                    bool Clip(float start,float speed,float half)
                    {
                        if (MathF.Abs(speed)<1e-7f) return MathF.Abs(start)<=half;
                        float t=(-half-start)/speed, u=(half-start)/speed;
                        first=MathF.Max(first,MathF.Min(t,u));
                        last=MathF.Min(last,MathF.Max(t,u));
                        return first<=last;
                    }
                }
                center.Y += lift;
            }
            Vector3 a = center - ex - ez, b = center + ex - ez, c = center + ex + ez, d = center - ex + ez;
            float ux = width * uvTile, uz = depth * uvTile;
            // A shallow dressed arris catches the light as the player walks across
            // these flagstones. Cut it inside the old rectangular envelope: the
            // remaining top is on the original plane and the exposed foot is unchanged.
            const float bevelWidth = 0.048f, bevelDrop = 0.018f;
            Vector3 ix = ex * (2f * bevelWidth / width), iz = ez * (2f * bevelWidth / depth);
            Vector3 ai = a + ix + iz, bi = b - ix + iz, ci = c - ix - iz, di = d + ix - iz;
            float trim = bevelWidth * uvTile;
            Vector2 ta = new(trim, uz - trim), tb = new(ux - trim, uz - trim),
                tc = new(ux - trim, trim), td = new(trim, trim);
            Vector3 topNormal = Vector3.Cross(ez, ex);
            if (riverSeal)
            {
                // The central ford mark splits around a lozenge of untouched stone.
                // Partition the dressed tread itself: water, dark kerf and host
                // stone share edges, not a floating decal on the walking surface.
                ReadOnlySpan<float> station = stackalloc float[] { .105f,.22f,.34f,.50f,.66f,.78f,.895f };
                ReadOnlySpan<float> bend = stackalloc float[] { .46f,.46f,.53f,.50f,.47f,.54f,.54f };
                ReadOnlySpan<float> island = stackalloc float[] { 0f,0f,.064f,.184f,.064f,0f,0f };
                Color bank = new(228,190,126), river = new(120,217,207);
                Span<float> l = stackalloc float[8], r = stackalloc float[8];
                Strip(0f,station[0],0f,0f,1f,1f,face,false);
                Strip(station[^1],1f,0f,0f,1f,1f,face,false);
                for (int i=0;i+1<station.Length;i++)
                {
                    Cross(bend[i],island[i],l); Cross(bend[i+1],island[i+1],r);
                    for(int row=0;row<7;row++)
                    {
                        Color tint=row is 1 or 5 ? bank : row is 2 or 4 ? river : face;
                        Strip(station[i],station[i+1],l[row],r[row],l[row+1],r[row+1],
                            tint,row is 1 or 2 or 4 or 5);
                    }
                }
                static void Cross(float m,float q,Span<float> v)
                {
                    v[0]=0f; v[1]=m-q-.106f; v[2]=m-q-.072f; v[3]=m-q;
                    v[4]=m+q; v[5]=m+q+.072f; v[6]=m+q+.106f; v[7]=1f;
                }
                void Strip(float x0,float x1,float l0,float r0,float l1,float r1,Color tint,bool mineral)
                {
                    Vector3 P(float u,float v) => Vector3.Lerp(Vector3.Lerp(ai,bi,u),Vector3.Lerp(di,ci,u),v);
                    Vector2 U(float u,float v) => mineral ? new(.115f+.071f*u,.130f+.055f*v)
                        : Vector2.Lerp(Vector2.Lerp(ta,tb,u),Vector2.Lerp(td,tc,u),v);
                    Vector3 a=P(x0,l0),b=P(x1,r0),c=P(x1,r1),d=P(x0,l1);
                    if(r1>r0)stone.AddTriangle(a,b,c,topNormal,tint,tint,tint,U(x0,l0),U(x1,r0),U(x1,r1));
                    if(l1>l0)stone.AddTriangle(a,c,d,topNormal,tint,tint,tint,U(x0,l0),U(x1,r1),U(x0,l1));
                }
            }
            else if (trailSide == 0)
                stone.AddQuad(ai, bi, ci, di, topNormal, face, face, face, face, ta, tb, tc, td);
            else
            {
                // Each paving pair is a split chevron. Its two halves point down
                // the canyon; the joint between the stones stays open. Tessellate
                // the existing dressed plane, not an overlay that fights its depth.
                float left = trailSide < 0 ? .71f : .23f;
                float right = .94f - left;
                Color bed = new(84, 78, 72), surveyStone = new(238, 207, 147);
                Vector3 L(float v) => Vector3.Lerp(ai, di, v);
                Vector3 R(float v) => Vector3.Lerp(bi, ci, v);
                Vector2 LU(float v) => Vector2.Lerp(ta, td, v);
                Vector2 RU(float v) => Vector2.Lerp(tb, tc, v);
                // The six pale survey-stone inserts are single cut pieces. Atlas
                // coordinates shared with the host flags made its dark brick
                // joints cross each arrow. Run the grain lengthwise inside
                // one ashlar face; leave the bedding and host blocks untouched.
                void Course(float l0, float r0, float l1, float r1, Color tint, bool insert = false)
                {
                    Vector2 a = LU(l0), b = RU(r0), c = RU(r1), d = LU(l1);
                    if (insert)
                    {
                        float u0 = trailSide < 0 ? .064f : .261f;
                        float u1 = .325f - u0;
                        a = new Vector2(u0, .139f); b = new Vector2(u1, .139f);
                        c = new Vector2(u1, .154f); d = new Vector2(u0, .154f);
                    }
                    stone.AddQuad(L(l0), R(r0), R(r1), L(l1), topNormal, tint, tint, tint, tint, a, b, c, d);
                }
                Course(0f, 0f, left - .035f, right - .035f, face);
                Course(left - .035f, right - .035f, left, right, bed);
                Course(left, right, left + .13f, right + .13f, surveyStone, insert: true);
                Course(left + .13f, right + .13f, left + .165f, right + .165f, bed);
                Course(left + .165f, right + .165f, 1f, 1f, face);
            }
            Edge(d, c, di, ci, along, ux, Vector2.Zero, new Vector2(ux, 0), td, tc);
            Edge(b, a, bi, ai, -along, ux, new Vector2(ux, uz), new Vector2(0, uz), tb, ta);
            Edge(c, b, ci, bi, across, uz, new Vector2(ux, 0), new Vector2(ux, uz), tc, tb);
            Edge(a, d, ai, di, -across, uz, new Vector2(0, uz), Vector2.Zero, ta, td);
            void Edge(Vector3 t0, Vector3 t1, Vector3 inner0, Vector3 inner1, Vector3 normal,
                float u, Vector2 outerUv0, Vector2 outerUv1, Vector2 innerUv0, Vector2 innerUv1)
            {
                Vector3 lip0 = t0 + Vector3.Down * bevelDrop, lip1 = t1 + Vector3.Down * bevelDrop;
                Vector3 bevel = Vector3.Cross(lip1 - lip0, inner0 - lip0);
                if (bevel.Y < 0f) bevel = -bevel;
                stone.AddQuad(lip0, lip1, inner1, inner0, bevel, face, face, face, face,
                    outerUv0, outerUv1, innerUv1, innerUv0);
                Vector3 down = Vector3.Down * thickness;
                float vLip = 0.25f * bevelDrop / thickness;
                stone.AddQuad(t0 + down, t1 + down, lip1, lip0, normal, rim, rim, face, face,
                    new Vector2(0, 0.25f), new Vector2(u, 0.25f), new Vector2(u, vLip), new Vector2(0, vLip));
            }
        }

        private void BuildSunspireWaystation(MeshBuilder stone, MeshBuilder shadows)
        {
            static (float minY, float maxY) SampleFootprint(float x, float z, float rx, float rz, float cy)
            {
                float yW = CanyonTerrain.SampleHeight(x - rx, z);
                float yE = CanyonTerrain.SampleHeight(x + rx, z);
                float yN = CanyonTerrain.SampleHeight(x, z - rz);
                float yS = CanyonTerrain.SampleHeight(x, z + rz);
                float minY = MathF.Min(cy, MathF.Min(MathF.Min(yW, yE), MathF.Min(yN, yS)));
                float maxY = MathF.Max(cy, MathF.Max(MathF.Max(yW, yE), MathF.Max(yN, yS)));
                return (minY, maxY);
            }

            float cx = WaypointCenterXZ.X;
            float cz = WaypointCenterXZ.Z;
            Color stoneDark = new(102, 106, 120);
            Color stoneMid = new(154, 152, 164);
            Color stoneWarm = new(212, 166, 114);
            Color stoneGold = new(232, 192, 122);
            Color emberGold = new(246, 174, 88);

            // West-flank Sun-Spire Observatory framing a suspended Aether waystone crystal
            float tx = cx - 7.8f;
            float tz = cz;
            float ty = CanyonTerrain.SampleHeight(tx, tz);
            var (tMinY, tMaxY) = SampleFootprint(tx, tz, 3.5f, 3.5f, ty);
            float daisBaseY = tMinY - 0.50f;
            float tier1TopY = MathF.Max(ty + 0.70f, tMaxY + 0.25f);
            float tier1H = tier1TopY - daisBaseY;
            float deckY = tier1TopY + 0.60f;
            float plinthTopY = deckY + 0.90f;
            // These stone drums meet themselves at the closing vertical joint.
            // Keep the nearest whole masonry repeat around each circumference.
            AddObservatoryTerrace(stone, new Vector3(tx, daisBaseY, tz), 3.7f, 3.35f, tier1H, stoneDark, stoneMid, 5);
            AddObservatoryTerrace(stone, new Vector3(tx, tier1TopY, tz), 2.85f, 2.65f, 0.60f, stoneMid, stoneWarm, 4);
            float westProngX = tx - 1.75f;
            float eastProngX = tx + 1.75f;
            AddTransitScale(stone, new Vector3(tx, deckY + 0.45f, tz), stoneDark, stoneMid);
            AddSightStandard(stone, new Vector3(westProngX, plinthTopY, tz), 1, stoneDark, stoneMid);
            AddSunSight(stone, new Vector3(westProngX, plinthTopY + 3.40f, tz), 3.90f,
                +0.28f, 1.75f, 1.55f, .65f, 1, stoneMid, stoneWarm, stoneGold);
            AddSightStandard(stone, new Vector3(eastProngX, plinthTopY, tz), -1, stoneDark, stoneMid);
            AddSunSight(stone, new Vector3(eastProngX, plinthTopY + 3.40f, tz), 2.25f,
                -0.12f, 1.38f, 1.42f, .48f, -1, stoneMid, stoneWarm, stoneGold);
            AddSurveyJackArch(stone, new Vector3(tx, plinthTopY + 1.95f, tz), stoneMid, stoneGold);
            WaypointWorldPosition = new Vector3(tx, plinthTopY + 4.45f, tz);
            _sunspireContacts.Add((new Vector2(tx, tz), 3.85f));
            _colliders.Add(new CylinderCollider(new Vector3(tx, daisBaseY, tz), 3.45f, plinthTopY - daisBaseY));
            _colliders.Add(new CylinderCollider(new Vector3(westProngX, plinthTopY, tz), 0.78f, 7.95f));
            _colliders.Add(new CylinderCollider(new Vector3(eastProngX, plinthTopY, tz), 0.78f, 6.13f));

            // Fallen weathered masonry block on the outer west flank with a clean 1.37m bypass gap
            float fallX = tx - 3.8f;
            float fallZ = tz + 4.3f;
            float fallY = CanyonTerrain.SampleHeight(fallX, fallZ);
            var (fallMinY, _) = SampleFootprint(fallX, fallZ, 0.78f, 0.78f, fallY);
            float fallBaseY = fallMinY - 0.35f;
            float fallH = MathF.Max(1.05f, (fallY + 0.92f) - fallBaseY);
            AddFallenSurveyStone(stone, new Vector3(fallX, fallBaseY + fallH * 0.5f, fallZ),
                fallH, stoneDark, stoneWarm);
            _sunspireContacts.Add((new Vector2(fallX, fallZ), 1.65f));
            _colliders.Add(new CylinderCollider(new Vector3(fallX, fallBaseY, fallZ), 0.92f, fallH));

            // East-flank Signal Watch-Pier and Sunset Brazier pairing with the Sun-Spire
            float ex = cx + 7.2f;
            float ez = cz - 1.5f;
            float ey = CanyonTerrain.SampleHeight(ex, ez);
            var (eMinY, eMaxY) = SampleFootprint(ex, ez, 1.45f, 1.45f, ey);
            float eBaseY = eMinY - 0.45f;
            float ePedestalTopY = MathF.Max(ey + 0.90f, eMaxY + 0.35f);
            float ePedestalH = ePedestalTopY - eBaseY;
            AddWatchPierFooting(stone, new Vector3(ex, eBaseY, ez), ePedestalH, stoneDark, stoneMid);
            AddFirePier(stone, new Vector3(ex, ePedestalTopY, ez), stoneDark, stoneMid);
            AddSignalBrazier(stone, new Vector3(ex, ePedestalTopY + 4.40f, ez), stoneMid, stoneGold);
            AddWatchEmber(stone, new Vector3(ex, ePedestalTopY + 5.55f, ez), emberGold);
            _sunspireContacts.Add((new Vector2(ex, ez), 3.0f));
            _colliders.Add(new CylinderCollider(new Vector3(ex, eBaseY, ez), 1.55f, (ePedestalTopY + 5.20f) - eBaseY));

            // Flush threshold flagstones following the canyon curve along the unobstructed central path
            float[] slabZOffsets = { 3.5f, 0.0f, -3.5f };
            for (int i = 0; i < slabZOffsets.Length; i++)
            {
                float sz = cz + slabZOffsets[i];
                float pathX = MathF.Sin(sz * 0.028f) * 14f;
                for (int side = -1; side <= 1; side += 2)
                {
                    float sx = pathX + side * 1.15f;
                    // Bed each paving stone into the visible ground, rather than
                    // placing a horizontal box through the steep crossing.
                    AddThresholdSlab(stone, sx, sz, 1.85f, 0f, stoneMid, stoneWarm, 1.25f, 0.45f, trailSide: side);
                }
            }

            // Four staggered navigable cover bastions aligned to the canyon curve (>=7.5m central corridor)
            float swZ = cz + 6.2f;
            float nwZ = cz - 6.4f;
            float seZ = cz + 4.6f;
            float neZ = cz - 7.6f;
            AddCoverBastion(stone, MathF.Sin(swZ * 0.028f) * 14f - 5.6f, swZ, 3.0f, 1.25f, -1, true, 0f, stoneDark, stoneMid, stoneWarm);
            AddCoverBastion(stone, MathF.Sin(nwZ * 0.028f) * 14f - 5.4f, nwZ, 3.0f, 1.25f, -1, false, -1.25f, stoneDark, stoneMid, stoneWarm);
            AddCoverBastion(stone, MathF.Sin(seZ * 0.028f) * 14f + 5.6f, seZ, 2.8f, 1.25f, 1, false, 1.25f, stoneDark, stoneMid, stoneWarm);
            AddCoverBastion(stone, MathF.Sin(neZ * 0.028f) * 14f + 5.8f, neZ, 2.8f, 1.25f, 1, true, 0f, stoneDark, stoneMid, stoneWarm);
        }

        // A pair of cut-stone cornices gives the survey platform a readable two-step
        // silhouette. Carve the drip throats inward from the old volumes; do not add
        // an overhanging collar or move the bearing plane supporting the instruments.
        private static void AddObservatoryTerrace(MeshBuilder mesh, Vector3 foot, float baseRadius,
            float headRadius, float h, Color lo, Color hi, int repeats)
        {
            // (depth below deck, radial inset). The narrow undercut is actually
            // open to the sky from below; its dark underside is not a painted band.
            ReadOnlySpan<Vector2> profile = stackalloc Vector2[] {
                new(h,0f), new(.245f,0f), new(.192f,.105f), new(.135f,.105f),
                new(.112f,.012f), new(.064f,.012f), new(0f,.083f) };
            Color body = Color.Lerp(lo,hi,.84f);
            Color lip = Color.Lerp(hi,new Color(224,204,172),.18f);
            ReadOnlySpan<Color> tints = stackalloc Color[] {
                lo,body,Color.Lerp(body,lo,.32f),Color.Lerp(body,lo,.24f),hi,lip,hi };
            Vector3 Axis(int j) {
                float a=MathF.PI/6f+(j%6)*(MathF.Tau/6f);
                return new(MathF.Cos(a),0f,MathF.Sin(a));
            }
            Vector3 At(Vector3 axis,Vector2 cut) =>
                foot + Vector3.Up*(h-cut.X) + axis*(MathHelper.Lerp(headRadius,baseRadius,cut.X/h)-cut.Y);
            for (int j=0;j<6;j++)
            {
                Vector3 a=Axis(j), b=Axis(j+1);
                float u0=j*repeats/6f, u1=(j+1)*repeats/6f;
                for (int k=0;k<profile.Length-1;k++)
                {
                    Vector2 s=profile[k], t=profile[k+1];
                    Vector3 p=At(a,s), q=At(b,s), r=At(b,t), v=At(a,t);
                    Vector3 n=Vector3.Cross(v-p,q-p);
                    // Retain the whole masonry wrap and original face scale,
                    // including a continuous tile phase across the closing joint.
                    float vs=s.X/h*MathF.Max(.3f,h*.35f), vt=t.X/h*MathF.Max(.3f,h*.35f);
                    mesh.AddQuad(p,q,r,v,n,tints[k],tints[k],tints[k+1],tints[k+1],
                        new(u0,vs),new(u1,vs),new(u1,vt),new(u0,vt));
                }
                // Riser and tread meet at a single shared edge; the flat top keeps
                // its old planar projection instead of stretching to fill the bevel.
                float f=(headRadius-profile[^1].Y)/headRadius*.5f;
                mesh.AddTriangle(foot+Vector3.Up*h,At(a,profile[^1]),At(b,profile[^1]),
                    Vector3.Up,hi,hi,hi,new(.5f,.5f),new(.5f+f*a.X,.5f+f*a.Z),
                    new(.5f+f*b.X,.5f+f*b.Z));
            }
        }

        // The observatory's south face carries a surveyor's scale. The long centre
        // and end marks read from the path; shorter intervals emerge on approach.
        // Cut the recesses into the stone rather than layering ink on its surface.
        private static void AddTransitScale(MeshBuilder mesh, Vector3 centre, Color lo, Color hi)
        {
            const float w=2.20f, h=.45f, d=.775f, tile=.38f;
            Vector3 P(float x,float y,float z) => centre + new Vector3(x,y,z);
            Vector3 a=P(-w,-h,-d), b=P(w,-h,-d), c=P(w,-h,d), e=P(-w,-h,d);
            Vector3 A=P(-w,h,-d), B=P(w,h,-d), C=P(w,h,d), E=P(-w,h,d);
            mesh.AddQuad(A,B,C,E,Vector3.Up,hi,2*w*tile,2*d*tile);
            mesh.AddQuad(a,e,c,b,Vector3.Down,lo,2*w*tile,2*d*tile);
            Flat(b,a,A,B,Vector3.Forward,2*w*tile);
            Flat(c,b,B,C,Vector3.Right,2*d*tile);
            Flat(a,e,E,A,Vector3.Left,2*d*tile);

            Color cut = new(104,77,54), lip = new(195,166,122);
            float last=-w;
            for(int i=-4;i<=4;i++)
            {
                bool major=i==0 || Math.Abs(i)==4;
                float x=.405f*i, half=major?.080f:.052f;
                float top=.285f, bottom=i==0?-.32f:major?-.24f:i%2==0?-.14f:-.035f;
                float left=x-half,right=x+half;
                Panel(last,left,-h,h); Panel(left,right,top,h); Panel(left,right,-h,bottom);
                // A V-section ends at the face at each end: no open slot, sticker or overlap.
                var lt=P(left,top,d);var rt=P(right,top,d);
                var lb=P(left,bottom,d);var rb=P(right,bottom,d);
                var t=P(x,top-.040f,d-(major?.070f:.049f));
                var v=P(x,bottom+.040f,d-(major?.070f:.049f));
                Face(lt,rt,t,lip,lip,cut);
                Face(lb,v,rb,lip,cut,lip);
                Face(lt,t,v,lip,cut,cut); Face(lt,v,lb,lip,cut,lip);
                Face(rt,rb,v,lip,lip,cut); Face(rt,v,t,lip,cut,cut);
                last=right;
            }
            Panel(last,w,-h,h);
            void Flat(Vector3 p,Vector3 q,Vector3 r,Vector3 s,Vector3 n,float u)
            {
                float v=2*h*tile;
                mesh.AddQuad(p,q,r,s,n,lo,lo,hi,hi,new(0,v),new(u,v),new(u,0),Vector2.Zero);
            }
            void Panel(float l,float r,float bot,float top)
            {
                Vector3 p=P(l,bot,d),q=P(r,bot,d),s=P(l,top,d),t=P(r,top,d);
                Color low=Color.Lerp(lo,hi,(bot+h)/(2*h)),high=Color.Lerp(lo,hi,(top+h)/(2*h));
                mesh.AddQuad(p,q,t,s,Vector3.Backward,low,low,high,high,U(p),U(q),U(t),U(s));
            }
            Vector2 U(Vector3 p) => new((p.X-centre.X+w)*tile,(h-p.Y+centre.Y)*tile);
            void Face(Vector3 p,Vector3 q,Vector3 r,Color cp,Color cq,Color cr)
            {
                var n=Vector3.Cross(q-p,r-p);if(n.Z<0) n=-n;
                mesh.AddTriangle(p,q,r,n,cp,cq,cr,U(p),U(q),U(r));
            }
        }

        // A shallow jack arch ties the survey uprights together. Seven voussoirs
        // retain the old level top and both bearing faces; the curved underside
        // now reveals daylight and the crown key widens toward its top.
        private static void AddSurveyJackArch(MeshBuilder mesh, Vector3 center, Color stone, Color gilding)
        {
            const float halfDepth = .525f, bottom = -.31f, top = .31f;
            ReadOnlySpan<float> lower = stackalloc float[] { -1.225f, -.94f, -.59f, -.17f, .17f, .59f, .94f, 1.225f };
            ReadOnlySpan<float> upper = stackalloc float[] { -1.225f, -1.00f, -.67f, -.24f, .24f, .67f, 1.00f, 1.225f };
            // Close each face right up to its neighbor. A shallow cut into the
            // front/back faces, not a second overlaid line, defines each joint.
            for (int i = 0; i < 7; ++i)
            {
                float ya = Intrados(lower[i]), yb = Intrados(lower[i+1]);
                Color block = i == 3 ? gilding : Color.Lerp(stone, gilding, i % 2 == 0 ? .24f : .10f);
                Color shade = Color.Lerp(block, new Color(82,76,68), .32f);
                for (int band = 0; band < 3; ++band)
                {
                    float a = band == 0 ? 0f : band == 1 ? .055f : .945f;
                    float b = band == 0 ? .055f : band == 1 ? .945f : 1f;
                    float za = (band == 0 && i != 0) ? halfDepth-.028f : halfDepth;
                    float zb = (band == 2 && i != 6) ? halfDepth-.028f : halfDepth;
                    Vector3 ba = new(MathHelper.Lerp(lower[i],lower[i+1],a),MathHelper.Lerp(ya,yb,a),za);
                    Vector3 bb = new(MathHelper.Lerp(lower[i],lower[i+1],b),MathHelper.Lerp(ya,yb,b),zb);
                    Vector3 ta = new(MathHelper.Lerp(upper[i],upper[i+1],a),top,za);
                    Vector3 tb = new(MathHelper.Lerp(upper[i],upper[i+1],b),top,zb);
                    Color front = band == 1 ? block : Color.Lerp(block,stone,.30f);
                    Face(ba,bb,tb,ta,Vector3.Backward,front);
                    Face(Back(bb),Back(ba),Back(ta),Back(tb),Vector3.Forward,front);
                    Face(ta,tb,Back(tb),Back(ta),Vector3.Up,block);
                    Face(bb,ba,Back(ba),Back(bb),Vector3.Down,shade);
                    if (i == 0 && band == 0) Face(ba,ta,Back(ta),Back(ba),Vector3.Left,shade);
                    if (i == 6 && band == 2) Face(tb,bb,Back(bb),Back(tb),Vector3.Right,shade);
                }
            }
            static float Intrados(float x) => bottom + .39f * (1f - x*x/(1.225f*1.225f));
            static Vector3 Back(Vector3 v) => new(v.X,v.Y,-v.Z);
            void Face(Vector3 a,Vector3 b,Vector3 c,Vector3 d,Vector3 outwards,Color color)
            {
                // Joint bevels are slightly twisted; give each triangle its own
                // physical normal. Grain is continuous in a common face basis.
                Tri(a,b,c); Tri(a,c,d);
                void Tri(Vector3 p,Vector3 q,Vector3 r)
                {
                    Vector3 n = Vector3.Cross(q-p,r-p);
                    if (Vector3.Dot(n,outwards) < 0f) n = -n;
                    mesh.AddTriangle(center+p,center+q,center+r,n,color,color,color,Uv(p),Uv(q),Uv(r));
                }
                Vector2 Uv(Vector3 v) => MathF.Abs(outwards.Y) > .5f
                    ? new Vector2(.12f+v.X*.17f, .29f+v.Z*.24f)
                    : new Vector2(.12f+(outwards.Z!=0f?v.X:v.Z)*.17f, .29f-v.Y*.24f);
            }
        }

        // A fallen survey dial on the dry bypass. Cut the compass and the bedding
        // seam into the original six planar faces, not a decal above the contact top.
        private static void AddFallenSurveyStone(MeshBuilder stone, Vector3 center, float h, Color baseTint, Color sunTint)
        {
            const float half = .775f, tile = .42f, u = 2f*half*tile;
            float hh = h*.5f, v = MathF.Max(.25f,h*tile);
            Matrix turn = Matrix.CreateRotationY(.45f);
            Vector3 P(float x, float y, float z) => center + Vector3.Transform(new Vector3(x,y,z),turn);
            Vector3 N(Vector3 n) => Vector3.Normalize(Vector3.TransformNormal(n,turn));
            Vector3[] foot = { P(-half,-hh,-half), P(half,-hh,-half), P(half,-hh,half), P(-half,-hh,half) };
            Vector3[] cap = { P(-half,hh,-half), P(half,hh,-half), P(half,hh,half), P(-half,hh,half) };
            stone.AddQuad(foot[0],foot[3],foot[2],foot[1],Vector3.Down,baseTint,u,u);
            Color patina = new(108,175,164), gold = new(255,212,132), joint = new(111,100,93);
            ReadOnlySpan<float> seam = stackalloc float[] { .74f,.82f,.69f,.78f };
            Vector3[] normals = { Vector3.Forward, Vector3.Right, Vector3.Backward, Vector3.Left };
            for (int i=0;i<4;i++)
            {
                int j=(i+1)&3; Vector3 normal=N(normals[i]);
                float a=seam[j], b=seam[i]; // Same elevation on both sides of each corner.
                // On the two approach faces the seam opens into three setting-sun
                // rays. They read from the lower bypass, where the dial top is edge-on.
                int bays = i>=2 ? 8 : 1;
                for (int bay=0;bay<bays;bay++)
                {
                    float x0=(float)bay/bays, x1=(float)(bay+1)/bays;
                    float l0=MathHelper.Lerp(a,b,x0), l1=MathHelper.Lerp(a,b,x1);
                    float d0=l0-Tooth(bay), d1=l1-Tooth(bay+1);
                    Wall(0,0,d0,d1,null);
                    if (i>=2) Wall(d0,d1,l0,l1,bay%2==0 ? gold : patina);
                    Wall(l0,l1,l0+.042f,l1+.042f,Color.Lerp(joint,patina,.32f));
                    Wall(l0+.042f,l1+.042f,1,1,null);
                    float Tooth(int k) => i<2 ? 0f : k switch { 2 or 6 => .21f, 4 => .32f, _ => .035f };
                    void Wall(float a0,float b0,float a1,float b1,Color? mineral)
                    {
                        Color Tint(float t) => mineral ?? Color.Lerp(baseTint,sunTint,t);
                        Vector3 Site(float x,float y) => Vector3.Lerp(Vector3.Lerp(foot[j],foot[i],x),
                            Vector3.Lerp(cap[j],cap[i],x),y);
                        stone.AddQuad(Site(x0,a0),Site(x1,b0),Site(x1,b1),Site(x0,a1),normal,
                            Tint(a0),Tint(b0),Tint(b1),Tint(a1),UV(x0,a0),UV(x1,b0),UV(x1,b1),UV(x0,a1));
                        Vector2 UV(float x,float y) => mineral.HasValue ? new(.148f+.05f*x,.130f+.05f*y) : new(x*u,(1-y)*v);
                    }
                }
            }
            // The eight wedges meet at the dial hub. One short tarnished arm
            // distinguishes the broken quarter from an active objective marker.
            Vector2[] rim = { new(0,-1),new(1,-1),new(1,0),new(1,1),new(0,1),new(-1,1),new(-1,0),new(-1,-1) };
            for (int i=0;i<8;i++)
            {
                int j=(i+1)&7;
                Vector2 a=rim[i], b=rim[j], ai=a*Radius(i), bi=b*Radius(j);
                Color brass=i is 1 or 2 ? patina : (i%2==0 ? gold : Color.Lerp(gold,joint,.37f));
                Face(Vector2.Zero,ai,bi,brass);
                Vector2 ao=ai+a*.052f, bo=bi+b*.052f;
                Band(ai,bi,ao,bo,joint); Band(ao,bo,a,b,sunTint);
            }
            static float Radius(int k) => (k&1)!=0 ? .20f : (k==2 ? .50f : .79f);
            void Band(Vector2 a,Vector2 b,Vector2 outerA,Vector2 outerB,Color tint)
            { Face(a,outerA,outerB,tint); Face(a,outerB,b,tint); }
            void Face(Vector2 a,Vector2 b,Vector2 c,Color tint)
            {
                Vector3 Site(Vector2 q) => P(q.X*half,hh,q.Y*half);
                // The inlay is one piece: sample fine grain, not the host block's mortar joints.
                Vector2 UV(Vector2 q) => tint==sunTint ? new((q.X+1)*.5f*u,(1-q.Y)*.5f*u) : new(.148f+.04f*q.X,.130f+.04f*q.Y);
                stone.AddTriangle(Site(a),Site(b),Site(c),Vector3.Up,tint,tint,tint,UV(a),UV(b),UV(c));
            }
        }

        // The two halves of the old observatory are survey sights. The shafts draw
        // inward, then the deeply cut V in each head frames sky from either approach.
        // The entire carving is cut within its two former cuboids; the rising targets,
        // contacts, solid cylinders and original clearance stay where they were.
        // The observatory's two sight standards have opposed, recessed scales:
        // two dark datum grooves and one broad bronze reference sweep. All marks
        // replace pieces of the masonry face, rather than floating on decals.
        private static void AddSightStandard(MeshBuilder stone, Vector3 foot, int hand, Color baseTint, Color worn)
        {
            const float hw = .625f, hz = .725f, height = 3.40f;
            float[] columns = { -hw, -.36f, .20f, hw };
            (float y, float rise, float cut)[] rows = {
                (0,0,0), (.39f,.14f,0), (.45f,.14f,.032f), (.54f,.14f,0),
                (1.02f,.49f,0), (1.09f,.49f,.048f), (1.23f,.49f,.048f), (1.32f,.49f,0),
                (1.97f,.33f,0), (2.035f,.33f,.034f), (2.13f,.33f,0), (height,0,0)
            };
            Color patina = new(74,104,104), bronze = new(217,166,99), lip = new(167,146,117);
            Vector3 P(int j,int k,int sign)
            {
                float weight = j == 2 ? 1f : j == 1 ? .43f : 0f;
                return foot + new Vector3(hand*columns[j], rows[k].y + weight*rows[k].rise,
                    sign*(hz - (j==0 || j==3 ? 0f : rows[k].cut)));
            }
            Color Tint(int band,Vector3 p) => band switch {
                1 or 8 => patina, 2 or 6 or 9 => lip, 4 => patina, 5 => bronze,
                _ => Color.Lerp(baseTint,worn,MathHelper.Clamp((p.Y-foot.Y)/height,0f,1f))
            };
            void Facet(Vector3 a,Vector3 b,Vector3 c,Vector3 outside,int band)
            {
                Vector3 n=Vector3.Cross(b-a,c-a);
                if(Vector3.Dot(n,outside)<0f)n=-n;
                Vector2 Uv(Vector3 p) => new(((p.X-foot.X)*outside.Z+hw)*.36f,(height-p.Y+foot.Y)*.36f);
                stone.AddTriangle(a,b,c,n,Tint(band,a),Tint(band,b),Tint(band,c),Uv(a),Uv(b),Uv(c));
            }
            for(int k=0;k<rows.Length-1;k++)
            {
                for(int sign=-1;sign<=1;sign+=2)
                for(int j=0;j<columns.Length-1;j++)
                {
                    Vector3 a=P(j,k,sign),b=P(j+1,k,sign),c=P(j+1,k+1,sign),d=P(j,k+1,sign);
                    Vector3 outside=Vector3.UnitZ*sign;
                    Facet(a,b,c,outside,k); Facet(a,c,d,outside,k);
                }
                for(int j=0;j<=3;j+=3)
                {
                    Vector3 a=P(j,k,-1),b=P(j,k,1),c=P(j,k+1,1),d=P(j,k+1,-1);
                    Vector3 n=Vector3.UnitX*(j==0?-hand:hand);
                    Vector2 Uv(Vector3 p)=>new(((p.Z-foot.Z)*(-n.X)+hz)*.36f,(height-p.Y+foot.Y)*.36f);
                    stone.AddQuad(a,b,c,d,n,Tint(-1,a),Tint(-1,b),Tint(-1,c),Tint(-1,d),Uv(a),Uv(b),Uv(c),Uv(d));
                }
            }
            for(int j=0;j<columns.Length-1;j++)for(int end=0;end<=1;end++)
            {
                int k=end*(rows.Length-1);
                Vector3 a=P(j,k,-1),b=P(j+1,k,-1),c=P(j+1,k,1),d=P(j,k,1);
                Color t=end==0?baseTint:worn;
                Vector2 Uv(Vector3 p)=>new(((p.X-foot.X)+hw)*.36f,((p.Z-foot.Z)+hz)*.36f);
                stone.AddQuad(a,b,c,d,end==0?Vector3.Down:Vector3.Up,t,t,t,t,Uv(a),Uv(b),Uv(c),Uv(d));
            }
        }

        private static void AddSunSight(MeshBuilder stone, Vector3 foot, float shaftH,
            float headOffset, float headW, float headD, float headH, int inward,
            Color baseTint, Color sunTint, Color cutTint)
        {
            const float bx = .51f, bz = .61f, tx = .35f, tz = .51f;
            float dx = .13f * inward;
            Color patina = Color.Lerp(baseTint, sunTint, .46f);
            Vector3 P(float x, float y, float z) => foot + new Vector3(x, y, z);
            Vector3 F(int i, bool upper)
            {
                float sx = i == 1 || i == 2 ? 1f : -1f;
                float sz = i >= 2 ? 1f : -1f;
                return upper ? P(dx + sx * tx, shaftH, sz * tz) : P(sx * bx, 0f, sz * bz);
            }
            for (int j = 0; j < 4; ++j)
            {
                int k = (j + 1) & 3;
                Vector3 a = F(j, false), b = F(k, false), c = F(k, true), d = F(j, true);
                Vector3 n = Vector3.Cross(c - a, b - a);
                if (Vector3.Dot(n, a - foot) < 0f) n = -n;
                // Wrap two full courses around the sight shaft. A corner is a fold
                // in a continuous piece of stone, not a fresh copy of the texture.
                // Base and cap have different aspect ratios; measure both rings.
                static float U(int edge, float halfX, float halfZ)
                {
                    float run = halfX / (halfX + halfZ);
                    return edge switch { 0 => 0f, 1 => run, 2 => 1f, 3 => 1f + run, _ => 2f };
                }
                float v = shaftH * .36f;
                stone.AddQuad(a,b,c,d,n,baseTint,baseTint,sunTint,sunTint,
                    new(U(j,bx,bz),v),new(U(j+1,bx,bz),v),
                    new(U(j+1,tx,tz),0f),new(U(j,tx,tz),0f));
            }

            // One continuous stone profile, no floating trim. Because it is monotone
            // along the sight axis, every pair of stations closes one trapezoid.
            ReadOnlySpan<float> stations = stackalloc float[] { -.50f, -.38f, -.22f, .02f, .30f, .43f, .50f };
            ReadOnlySpan<float> levels = stackalloc float[] { .60f, .92f, .89f, .23f, 1f, .95f, .68f };
            float halfDepth = headD * .5f;
            Vector3 H(int i, float height, float z, ReadOnlySpan<float> ss) =>
                P(headOffset + inward * ss[i] * headW, shaftH + height * headH, z);
            for (int j = 0; j < stations.Length-1; ++j)
            {
                int k=j+1;
                float u0 = (stations[j]+.5f)*headW*.40f, u1 = (stations[k]+.5f)*headW*.40f;
                Vector3 af=H(j,0,halfDepth,stations), bf=H(k,0,halfDepth,stations);
                Vector3 at=H(j,levels[j],halfDepth,stations), bt=H(k,levels[k],halfDepth,stations);
                Vector3 back = new(0f,0f,-headD);
                float v0 = levels[j]*headH*.40f, v1 = levels[k]*headH*.40f;
                Face(af,bf,bt,at,Vector3.Backward); Face(af+back,bf+back,bt+back,at+back,Vector3.Forward);
                Vector3 n = Vector3.Cross(bt-at,back);
                if (n.Y < 0f) n=-n;
                stone.AddQuad(at,bt,bt+back,at+back,n,cutTint,cutTint,cutTint,cutTint,
                    new(u0,0),new(u1,0),new(u1,headD*.40f),new(u0,headD*.40f));
                if (j==0) End(af,at,-inward);
                if (k==stations.Length-1) End(bf,bt,inward);
                void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Vector3 normal) =>
                    stone.AddQuad(a,b,c,d,normal,patina,patina,cutTint,cutTint,
                        new(u0,.35f),new(u1,.35f),new(u1,.35f-v1),new(u0,.35f-v0));
                void End(Vector3 low,Vector3 high,int sign) => stone.AddQuad(low,low+back,high+back,high,
                    new Vector3(sign,0f,0f),patina,patina,cutTint,cutTint,
                    new(0,.35f),new(headD*.40f,.35f),new(headD*.40f,.35f-(high.Y-low.Y)*.40f),new(0,.35f-(high.Y-low.Y)*.40f));
            }
            // The single unbroken underside closes the overhanging tips as seen from below.
            stone.AddQuad(H(0,0,halfDepth,stations),H(stations.Length-1,0,halfDepth,stations),
                H(stations.Length-1,0,-halfDepth,stations),H(0,0,-halfDepth,stations),Vector3.Down,patina,headW*.40f,headD*.40f);
        }

        // The square footing used to project half a metre beyond its round contact.
        // Dress only the corners into two facets each. The bearing for the fire pier,
        // the four flat face planes and the full vertical range stay where they were.
        private static void AddWatchPierFooting(MeshBuilder stone, Vector3 foot, float h, Color lo, Color hi)
        {
            const float half = 1.45f, run = .54f, diagonal = 1.095f, tile = .40f;
            ReadOnlySpan<Vector2> rim = stackalloc Vector2[] {
                new(half,run), new(diagonal,diagonal), new(run,half),
                new(-run,half), new(-diagonal,diagonal), new(-half,run),
                new(-half,-run), new(-diagonal,-diagonal), new(-run,-half),
                new(run,-half), new(diagonal,-diagonal), new(half,-run) };
            Vector3 head = foot + Vector3.Up*h;
            float v = MathF.Max(.25f,h*tile);
            float small = (half-run)*tile, large = (half+run)*tile;
            for (int i=0;i<rim.Length;++i)
            {
                Vector2 a=rim[i], b=rim[(i+1)%rim.Length];
                Vector3 pa=new(a.X,0f,a.Y), pb=new(b.X,0f,b.Y);
                Vector3 n=new(b.Y-a.Y,0f,a.X-b.X);
                // Keep original flat-face grain. Each cut continues it across a
                // wrapped repeat, including at the closing edge of the last face.
                int band = i%3;
                float middle = (small+large-1f)*.5f;
                float ua = band==0 ? small : band==1 ? middle : large;
                float ub = band==0 ? middle : band==1 ? large-1f : small;
                stone.AddQuad(foot+pa,foot+pb,head+pb,head+pa,n,
                    lo,lo,hi,hi,new(ua,v),new(ub,v),new(ub,0f),new(ua,0f));
                Vector2 Cap(Vector2 p) => new((half+p.X)*tile,(half-p.Y)*tile);
                Vector2 Bed(Vector2 p) => new((half+p.Y)*tile,(half-p.X)*tile);
                stone.AddTriangle(head,head+pa,head+pb,Vector3.Up,hi,hi,hi,
                    Cap(Vector2.Zero),Cap(a),Cap(b));
                stone.AddTriangle(foot,foot+pb,foot+pa,Vector3.Down,lo,lo,lo,
                    Bed(Vector2.Zero),Bed(b),Bed(a));
            }
        }

        // Four recessed flames identify the approach to the brazier. The carving is
        // entirely inside the old octagon: same bearing rings, two complete masonry
        // repeats, and no overlaid/copied polygons to shimmer on a distant walk.
        private static void AddFirePier(MeshBuilder mesh, Vector3 foot, Color low, Color high)
        {
            const float height = 4.4f, bottom = 1.15f, top = .92f;
            ReadOnlySpan<Vector2> border = stackalloc Vector2[] {
                new(.5f,0f), new(1f,0f), new(1f,1f), new(.5f,1f), new(0f,1f), new(0f,0f) };
            ReadOnlySpan<Vector2> flame = stackalloc Vector2[] {
                new(.5f,.095f), new(.82f,.27f), new(.72f,.65f),
                new(.59f,.925f), new(.18f,.56f), new(.14f,.33f) };
            Color brass = new(229,173,94), umber = new(119,78,62);
            var head = foot + Vector3.Up * height;
            for (int i = 0; i < 8; ++i)
            {
                Vector3 Rim(int j) {
                    float a = MathF.PI/8f + (j/8f)*MathF.Tau;
                    return new(MathF.Cos(a),0,MathF.Sin(a));
                }
                Vector3 a=Rim(i), b=Rim(i+1);
                Vector3 radial=Vector3.Normalize(a+b);
                float angle=MathF.PI/8f + ((i+.5f)/8f)*MathF.Tau;
                Vector3 facing=Vector3.Normalize(new Vector3(MathF.Cos(angle),(bottom-top)/height,MathF.Sin(angle)));
                Vector3 P(Vector2 uv,float cut=0f) =>
                    foot + Vector3.Lerp(a,b,uv.X)*MathHelper.Lerp(bottom,top,uv.Y)
                         + Vector3.Up*(height*uv.Y) - radial*cut;
                Vector2 UV(Vector2 v) => new((i+v.X)*.25f, (1f-v.Y)*height*.36f);
                Color Base(Vector2 v) => Color.Lerp(low,high,v.Y);
                Vector3 N(Vector3 p,Vector3 q,Vector3 r) {
                    Vector3 n=Vector3.Cross(q-p,r-p);return Vector3.Dot(n,radial)<0f?-n:n;
                }
                if ((i & 1)==0)
                    mesh.AddQuad(foot+a*bottom,foot+b*bottom,head+b*top,head+a*top,facing,
                        low,low,high,high,UV(new(0,0)),UV(new(1,0)),UV(new(1,1)),UV(new(0,1)));
                else
                {
                    Vector2 heart=new(.47f,.395f);
                    for (int k=0;k<6;++k)
                    {
                        int j=(k+1)%6;
                        Vector2 o=border[k], oo=border[j], f=flame[k], ff=flame[j];
                        Vector2 lip=Vector2.Lerp(f,heart,.20f), next=Vector2.Lerp(ff,heart,.20f);
                        mesh.AddQuad(P(o),P(oo),P(ff),P(f),facing,Base(o),Base(oo),Base(ff),Base(f),
                            UV(o),UV(oo),UV(ff),UV(f));
                        Vector3 v=P(lip,.095f),w=P(next,.095f),c=P(heart,.145f);
                        mesh.AddQuad(P(f),P(ff),w,v,N(P(f),P(ff),w),brass,brass,umber,umber,
                            UV(f),UV(ff),UV(next),UV(lip));
                        mesh.AddTriangle(v,w,c,N(v,w,c),umber,umber,brass,UV(lip),UV(next),UV(heart));
                    }
                }
                mesh.AddTriangle(head,head+a*top,head+b*top,Vector3.Up,high,high,high,
                    new(.5f,.5f),new(.5f+a.X*.5f,.5f+a.Z*.5f),new(.5f+b.X*.5f,.5f+b.Z*.5f));
            }
        }

        // A cut amber lens identifies the eastern watch from the valley. Keep the
        // culet seated in the old cresset, but clip the square girdle corners and
        // replace the pointed upper pyramid with a low, light-catching table.
        // The lens is not ashlar: all faces use a mortar-free mineral patch.
        private static void AddWatchEmber(MeshBuilder mesh, Vector3 center, Color amber)
        {
            const float radius = .65f;
            Span<Vector3> girdle = stackalloc Vector3[8];
            Span<Vector3> table = stackalloc Vector3[8];
            ReadOnlySpan<Vector2> corners = stackalloc Vector2[]
                { Vector2.UnitX, Vector2.UnitY, -Vector2.UnitX, -Vector2.UnitY };
            for (int i=0; i<4; i++)
            {
                Vector2 a = corners[i], b = corners[(i+1)&3];
                for (int k=0; k<2; k++)
                {
                    int j=2*i+k;
                    Vector2 h=Vector2.Lerp(a,b,k==0 ? .135f : .865f)*radius;
                    girdle[j]=center+new Vector3(h.X,0f,h.Y);
                    table[j]=center+new Vector3(h.X*.42f,.34f,h.Y*.42f);
                }
            }
            Vector3 culet=center-Vector3.Up*.60f, cap=center+Vector3.Up*.34f;
            Color honey=new(255,210,118), orange=new(223,124,62), dark=new(142,84,66);
            for (int j=0;j<8;j++)
            {
                int k=(j+1)&7;
                Color body=(j&1)==0 ? amber : orange;
                Vector3 tangent=Vector3.Normalize(girdle[k]-girdle[j]);
                Tri(girdle[k],girdle[j],culet,body,body,dark,tangent);
                Tri(girdle[j],girdle[k],table[k],body,body,honey,tangent);
                Tri(girdle[j],table[k],table[j],body,honey,honey,tangent);
                Tri(table[j],table[k],cap,honey,honey,honey,Vector3.Zero);
            }
            void Tri(Vector3 a,Vector3 b,Vector3 c,Color ca,Color cb,Color cc,Vector3 along)
            {
                Vector3 n=Vector3.Cross(c-a,b-a);
                if(Vector3.Dot(n,(a+b+c)/3f-center)<0f) n=-n;
                // Both halves of a crown facet share a projection; the flat table
                // has its own continuous XZ mapping rather than eight UV seams.
                Vector2 U(Vector3 v) => along==Vector3.Zero
                    ? new(.145f+(v.X-center.X)*.041f,.139f+(v.Z-center.Z)*.038f)
                    : new(.145f+Vector3.Dot(v-center,along)*.041f,.139f+(v.Y-center.Y)*.038f);
                mesh.AddTriangle(a,b,c,n,ca,cb,cc,U(a),U(b),U(c));
            }
        }

        // The waystation signal is an ember seated in a four-point cresset, not a flat
        // pillar cap. Carve the low lip and the charred dish inside the old bowl envelope.
        private static void AddSignalBrazier(MeshBuilder stone, Vector3 center, Color foot, Color lip)
        {
            const int sectors = 8;
            Color ash = new(89, 77, 79);
            Vector3 Ring(int i, float radius, float height)
            {
                float a = MathF.PI / 8f + (i % sectors) * (MathF.Tau / sectors);
                return center + new Vector3(MathF.Cos(a) * radius, height, MathF.Sin(a) * radius);
            }
            Vector3 Rim(int i, bool inner)
            {
                bool raised = (i & 1) == 0;
                return Ring(i, (raised ? 1.48f : 1.18f) - (inner ? .16f : 0f),
                    (raised ? .78f : .51f) - (inner ? .035f : 0f));
            }
            Vector2 TopUv(Vector3 p) => new(.5f + (p.X - center.X) * .32f, .5f + (p.Z - center.Z) * .32f);
            void Face(Vector3 a, Vector3 b, Vector3 c, Vector3 facing, Color ca, Color cb, Color cc,
                Vector2 ua, Vector2 ub, Vector2 uc)
            {
                Vector3 n = Vector3.Cross(b - a, c - a);
                if (Vector3.Dot(n, facing) < 0f) n = -n;
                stone.AddTriangle(a, b, c, n, ca, cb, cc, ua, ub, uc);
            }
            void Deck(Vector3 a, Vector3 b, Vector3 c, Color ca, Color cb, Color cc) =>
                Face(a, b, c, Vector3.Up, ca, cb, cc, TopUv(a), TopUv(b), TopUv(c));

            for (int i = 0; i < sectors; i++)
            {
                int j = i + 1;
                Vector3 a = Ring(i, .88f, 0f), b = Ring(j, .88f, 0f);
                Vector3 p = Rim(i, false), q = Rim(j, false), u = Rim(i, true), v = Rim(j, true);
                Vector3 d = Ring(i, .58f, .34f), e = Ring(j, .58f, .34f);
                Vector3 socket = center + Vector3.Up * .59f;
                float u0 = i / (float)sectors, u1 = j / (float)sectors;
                Vector3 outward = a + b - 2f * center;
                // One closed masonry repeat around the skirt, even across the lowering lip.
                Vector2 ta = new(u0, .32f), tb = new(u1, .32f);
                Vector2 tp = new(u0, .32f - (p.Y - center.Y) * .40f), tq = new(u1, .32f - (q.Y - center.Y) * .40f);
                Face(a, b, q, outward, foot, foot, lip, ta, tb, tq);
                Face(a, q, p, outward, foot, lip, lip, ta, tq, tp);
                Deck(p, q, v, lip, lip, lip);
                Deck(p, v, u, lip, lip, lip);
                Deck(u, v, e, lip, lip, ash);
                Deck(u, e, d, lip, ash, ash);
                Deck(d, e, socket, ash, ash, foot);
            }
        }

        // The outer corners of the two full-height cover walls lean away from the
        // passage. The cut top sheds toward the path; its high edge stays at the
        // original cover height. All facets fit the old 0.72 m solid cylinder.
        private static void AddBastionQuoin(MeshBuilder stone, Vector3 foot, float height, int outerDir,
            Color dark, Color mid, Color warm)
        {
            static Vector2 Corner(int i) => (i % 12) switch
            {
                0 => new(1,0), 1 => new(.8660254f,.5f), 2 => new(.5f,.8660254f), 3 => new(0,1),
                4 => new(-.5f,.8660254f), 5 => new(-.8660254f,.5f), 6 => new(-1,0), 7 => new(-.8660254f,-.5f),
                8 => new(-.5f,-.8660254f), 9 => new(0,-1), 10 => new(.5f,-.8660254f), _ => new(.8660254f,-.5f)
            };
            Vector3 Ring(int i, float radius, float y, float fall)
            {
                Vector2 v = Corner(i);
                return foot + new Vector3(v.X * radius, y - fall * (1f - outerDir * v.X) * .5f, v.Y * radius);
            }
            for (int i = 0; i < 12; ++i)
            {
                int j = i + 1;
                Vector3 facing = Ring(i, 1, 0, 0) + Ring(j, 1, 0, 0) - 2f * foot;
                // Two continuous texture repeats around the twelve faces.
                float u0 = i / 6f, u1 = j / 6f;
                Vector2 SideUv(Vector3 p, float u) => new(u, (foot.Y - p.Y) * .42f);
                Vector2 TopUv(Vector3 p) => new(.5f + (p.X-foot.X)*.42f, .5f + (p.Z-foot.Z)*.42f);
                void Strip(Vector3 a, Vector3 b, Vector3 c, Vector3 d, Color lo, Color hi)
                {
                    // Different course slopes can twist a clipped corner slightly.
                    Vector3 n0 = Vector3.Cross(b-a,c-a), n1 = Vector3.Cross(c-a,d-a);
                    if (Vector3.Dot(n0, facing) < 0) n0 = -n0;
                    if (Vector3.Dot(n1, facing) < 0) n1 = -n1;
                    stone.AddTriangle(a,b,c,n0,lo,lo,hi,SideUv(a,u0),SideUv(b,u1),SideUv(c,u1));
                    stone.AddTriangle(a,c,d,n1,lo,hi,hi,SideUv(a,u0),SideUv(c,u1),SideUv(d,u0));
                }
                Vector3 a = Ring(i,.718f,0f,0f), b = Ring(j,.718f,0f,0f);
                Vector3 c = Ring(i,.718f,height-.73f,.12f), d = Ring(j,.718f,height-.73f,.12f);
                Vector3 e = Ring(i,.625f,height-.31f,.30f), f = Ring(j,.625f,height-.31f,.30f);
                Vector3 g = Ring(i,.719f,height-.17f,.30f), h = Ring(j,.719f,height-.17f,.30f);
                Vector3 k = Ring(i,.69f,height,.30f), l = Ring(j,.69f,height,.30f);
                Strip(a,b,d,c,dark,mid);
                Strip(c,d,f,e,mid,dark);
                Strip(e,f,h,g,dark,warm);
                Strip(g,h,l,k,warm,mid);
                Vector3 crown = foot + Vector3.Up * (height-.15f);
                Vector3 up = Vector3.Normalize(new Vector3(-outerDir*.15f/.69f,1f,0f));
                stone.AddTriangle(crown,k,l,up,mid,mid,mid,TopUv(crown),TopUv(k),TopUv(l));
                stone.AddTriangle(foot,b,a,Vector3.Down,dark,dark,dark,TopUv(foot),TopUv(b),TopUv(a));
            }
        }

        // Keyed coping on the four long parapets. The narrow rebate is cut INTO
        // the top and opens at both drip edges; no decal or second top underneath.
        private static void AddKeyedCoping(MeshBuilder stone, Vector3 center, float length,
            float depth, Color mid, Color warm, int hand)
        {
            const float height = .18f, tile = .45f;
            Color bed = Color.Lerp(mid, new Color(78, 72, 67), .62f);
            float half = length * .5f, front = depth * .5f;
            ReadOnlySpan<float> bands = stackalloc float[] { -1f, -.42f, -.20f, .20f, .42f, 1f };
            for (int band = 0; band < bands.Length - 1; band++)
            {
                float p = bands[band], q = bands[band + 1];
                Vector3 prevP = Point(-half, p, 0f), prevQ = Point(-half, q, 0f);
                Color last = warm;
                for (int join = 1; join <= 2; join++)
                {
                    float x = -half + length * (join == 1 ? .32f : .69f);
                    float kp = Key(p), kq = Key(q);
                    float Key(float z) => MathF.Abs(z) <= .20f ? .115f * hand * (join == 1 ? 1 : -1) : 0f;
                    Advance(x + kp - .051f, x + kq - .051f, 0f, warm);
                    Advance(x + kp - .010f, x + kq - .010f, -.043f, bed);
                    Advance(x + kp + .010f, x + kq + .010f, -.043f, bed);
                    Advance(x + kp + .051f, x + kq + .051f, 0f, warm);
                }
                Advance(half, half, 0f, warm);
                void Advance(float xp, float xq, float cut, Color tint)
                {
                    Vector3 a = Point(xp,p,cut), b = Point(xq,q,cut);
                    Vector2 Uv(Vector3 v) => new((v.X - center.X + half) * tile, (center.Z - v.Z + front) * tile);
                    // Each strip has constant slope along x, but an oblique key flank
                    // twists the bevel. Derive each triangle's own outward normal.
                    void Top(Vector3 v0, Vector3 v1, Vector3 v2, Color c0, Color c1, Color c2)
                    {
                        Vector3 n = Vector3.Cross(v2-v0,v1-v0);
                        stone.AddTriangle(v0,v1,v2,n,c0,c1,c2,Uv(v0),Uv(v1),Uv(v2));
                    }
                    Top(prevP,a,b,last,tint,tint); Top(prevP,b,prevQ,last,tint,last);
                    if (p == -1f) Eave(a,prevP,tint,last,Vector3.Forward);
                    if (q == 1f) Eave(prevQ,b,last,tint,Vector3.Backward);
                    prevP = a; prevQ = b; last = tint;
                }
            }
            Vector3 Point(float x, float z, float cut) => center + new Vector3(x,height*.5f+cut,z*front);
            Vector3 Bottom(Vector3 a) => new(a.X, center.Y-height*.5f, a.Z);
            void Eave(Vector3 a, Vector3 b, Color ca, Color cb, Vector3 dir)
            {
                float U(Vector3 v) => (dir.X == 0f ? (dir.Z>0f ? v.X-center.X+half : center.X-v.X+half)
                    : (dir.X>0f ? center.Z-v.Z+front : v.Z-center.Z+front))*tile;
                stone.AddQuad(Bottom(a),Bottom(b),b,a,dir,mid,mid,cb,ca,
                    new(U(a),.25f),new(U(b),.25f),new(U(b),0f),new(U(a),0f));
            }
            var a=Point(-half,-1f,0f);var b=Point(half,-1f,0f);
            var c=Point(half,1f,0f);var d=Point(-half,1f,0f);
            Eave(c,b,warm,warm,Vector3.Right); Eave(a,d,warm,warm,Vector3.Left);
            stone.AddQuad(Bottom(a),Bottom(d),Bottom(c),Bottom(b),Vector3.Down,mid,length*tile,depth*tile);
        }

        // The old uphill retaining wall has a blocked scupper. Its shallow hewn
        // throat is inside the solid cover, not an opening one can see or fire through.
        private static void AddBastionDrain(MeshBuilder mesh, Vector3 center, float length,
            float height, float depth, Color foot, Color crown)
        {
            float w=length*.5f, h=height*.5f, z=depth*.5f;
            float u=length*.42f, v=MathF.Max(.25f,height*.42f), d=depth*.42f;
            Vector3 P(float x,float y,float dz) => center+new Vector3(x,y,dz);
            Vector3 a=P(-w,-h,-z), b=P(w,-h,-z), c=P(w,-h,z), e=P(-w,-h,z);
            Vector3 A=P(-w,h,-z), B=P(w,h,-z), C=P(w,h,z), E=P(-w,h,z);
            mesh.AddQuad(A,B,C,E,Vector3.Up,crown,u,d);
            mesh.AddQuad(a,e,c,b,Vector3.Down,foot,u,d);
            Side(b,a,A,B,Vector3.Forward,u); Side(c,b,B,C,Vector3.Right,d); Side(a,e,E,A,Vector3.Left,d);

            // Rows partition the face itself. The lintel slopes down to the
            // jambs, and the pale mineral tongue narrows and dies into the bed.
            const float mx=.34f;
            ReadOnlySpan<float> ys=stackalloc float[]{-h,h-.76f,h-.51f,h-.34f,h-.235f,h};
            ReadOnlySpan<float> left=stackalloc float[]{mx-.046f,mx-.14f,mx-.29f,mx-.29f,mx-.16f,mx-.16f};
            ReadOnlySpan<float> right=stackalloc float[]{mx+.050f,mx+.20f,mx+.29f,mx+.29f,mx+.16f,mx+.16f};
            Color scale=new(168,164,133), dark=new(67,73,70), dry=new(114,112,97);
            for (int j=0;j<5;j++)
            {
                float y0=ys[j], y1=ys[j+1], l0=left[j], l1=left[j+1], r0=right[j], r1=right[j+1];
                Color lo=Tone(y0), hi=Tone(y1);
                Panel(-w,l0,-w,l1,y0,y1,lo,hi); Panel(r0,w,r1,w,y0,y1,lo,hi);
                if (j<2)
                    Panel(l0,r0,l1,r1,y0,y1,j==0?lo:Color.Lerp(lo,scale,.28f),
                        j==0?Color.Lerp(hi,scale,.28f):scale);
                else if (j==4) Panel(l0,r0,l1,r1,y0,y1,lo,hi);
                else
                {
                    // A slanted reveal with a sealed back catches a thin edge of sky.
                    var f0=P(l0,y0,z); var f1=P(r0,y0,z); var f2=P(r1,y1,z); var f3=P(l1,y1,z);
                    var q0=Inset(l0,y0);var q1=Inset(r0,y0);var q2=Inset(r1,y1);var q3=Inset(l1,y1);
                    Reveal(f0,f3,q3,q0,dry); Reveal(f2,f1,q1,q2,dry);
                    if (j==2) Reveal(f1,f0,q0,q1,scale);
                    if (j==3) Reveal(f3,f2,q2,q3,foot);
                    mesh.AddQuad(q0,q1,q2,q3,Vector3.Backward,dark,.08f,.07f);
                }
            }
            Vector3 Inset(float x,float y) => P(mx+(x-mx)*.81f,h-.37f+(y-h+.37f)*.81f,z-.11f);
            Color Tone(float y) => Color.Lerp(foot,crown,(y+h)/height);
            Vector2 UV(float x,float y) => new((x+w)*.42f,(h-y)*.42f);
            void Panel(float l,float r,float L,float R,float y,float Y,Color lo,Color hi) =>
                mesh.AddQuad(P(l,y,z),P(r,y,z),P(R,Y,z),P(L,Y,z),Vector3.Backward,
                    lo,lo,hi,hi,UV(l,y),UV(r,y),UV(R,Y),UV(L,Y));
            void Reveal(Vector3 p,Vector3 q,Vector3 r,Vector3 s,Color lip)
            {
                Vector3 n=Vector3.Normalize(Vector3.Cross(q-p,r-p));
                if (n.Z<0f) n=-n;
                mesh.AddQuad(p,q,r,s,n,lip,lip,dark,dark,new(.10f,.11f),new(.18f,.11f),new(.18f,.16f),new(.10f,.16f));
            }
            void Side(Vector3 p,Vector3 q,Vector3 r,Vector3 s,Vector3 n,float tile) =>
                mesh.AddQuad(p,q,r,s,n,foot,foot,crown,crown,new(0,v),new(tile,v),new(tile,0),new(0,0));
        }

        private void AddCoverBastion(
            MeshBuilder stone,
            float x,
            float z,
            float length,
            float coverHeight,
            int outerDir,
            bool tallOuterPillar,
            float wingDz,
            Color stoneDark,
            Color stoneMid,
            Color stoneWarm)
        {
            const float thickness = 1.05f;
            float halfLen = length * 0.5f;
            float yCenter = CanyonTerrain.SampleHeight(x, z);
            float yLeft = CanyonTerrain.SampleHeight(x - halfLen, z);
            float yRight = CanyonTerrain.SampleHeight(x + halfLen, z);
            float yFront = CanyonTerrain.SampleHeight(x, z + thickness * 0.5f);
            float yBack = CanyonTerrain.SampleHeight(x, z - thickness * 0.5f);
            float minY = MathF.Min(yCenter, MathF.Min(MathF.Min(yLeft, yRight), MathF.Min(yFront, yBack)));
            float maxY = MathF.Max(yCenter, MathF.Max(yLeft, yRight));
            float baseY = minY - 0.40f;
            float topY = MathF.Min(yCenter + coverHeight + 0.20f, MathF.Max(yCenter + coverHeight, maxY + 0.85f));
            float bodyH = MathF.Max(0.85f, topY - baseY - 0.17f);
            float capTopY = baseY + bodyH + 0.17f;
            float wallH = capTopY - baseY;
            var bodyCenter = new Vector3(x, baseY + bodyH * .5f, z);
            if (tallOuterPillar && outerDir < 0)
                AddBastionDrain(stone, bodyCenter, length, bodyH, thickness, stoneDark, stoneMid);
            else
                stone.AddBox(bodyCenter, new Vector3(length, bodyH, thickness), 0f, stoneDark, stoneMid, .42f);
            AddKeyedCoping(stone, new Vector3(x, baseY + bodyH + 0.08f, z), length + 0.14f, thickness + 0.14f, stoneMid, stoneWarm, outerDir);
            _sunspireContacts.Add((new Vector2(x, z), halfLen + 0.85f));
            float endOffset = halfLen - 0.48f;
            for (int i = 0; i < 4; i++)
            {
                float cxPos = MathHelper.Lerp(x - endOffset, x + endOffset, i / 3f);
                _colliders.Add(new CylinderCollider(new Vector3(cxPos, baseY, z), 0.58f, wallH));
            }
            if (tallOuterPillar)
            {
                float outerX = x + outerDir * halfLen;
                float py = CanyonTerrain.SampleHeight(outerX, z);
                float pBase = MathF.Min(py, minY) - 0.40f;
                float pTop = MathF.Max(py + coverHeight + 1.25f, capTopY + 1.15f);
                float pHeight = MathF.Max(1.8f, pTop - pBase - 0.24f);
                AddBastionQuoin(stone, new Vector3(outerX, pBase, z), pHeight + 0.24f,
                    outerDir, stoneDark, stoneMid, stoneWarm);
                _colliders.Add(new CylinderCollider(new Vector3(outerX, pBase, z), 0.72f, pHeight + 0.24f));
            }
            if (MathF.Abs(wingDz) > 0.1f)
            {
                float wingSign = wingDz > 0f ? 1f : -1f;
                float wingBodyLen = MathF.Abs(wingDz);
                float wingStartZ = z + wingSign * (thickness * 0.5f);
                float wingEndZ = wingStartZ + wingSign * wingBodyLen;
                float wingCenterZ = (wingStartZ + wingEndZ) * 0.5f;
                float wingX = x + outerDir * (halfLen - thickness * 0.5f);
                float wyMid = CanyonTerrain.SampleHeight(wingX, wingCenterZ);
                float wyEnd = CanyonTerrain.SampleHeight(wingX, wingEndZ);
                float wBase = MathF.Min(minY, MathF.Min(wyMid, wyEnd)) - 0.40f;
                float wMaxGround = MathF.Max(wyMid, wyEnd);
                float wTop = MathF.Min(wMaxGround + coverHeight + 0.15f, MathF.Max(capTopY, wMaxGround + 0.85f));
                float wBodyH = MathF.Max(0.85f, wTop - wBase - 0.17f);
                float wCapTopY = wBase + wBodyH + 0.17f;
                stone.AddBox(new Vector3(wingX, wBase + wBodyH * 0.5f, wingCenterZ), new Vector3(thickness, wBodyH, wingBodyLen), 0f, stoneDark, stoneMid, 0.42f);
                float capStartZ = z + wingSign * (thickness * 0.5f + 0.07f);
                float capEndZ = wingEndZ + wingSign * 0.07f;
                float capLen = MathF.Abs(capEndZ - capStartZ);
                float capCenterZ = (capStartZ + capEndZ) * 0.5f;
                stone.AddBox(new Vector3(wingX, wBase + wBodyH + 0.08f, capCenterZ), new Vector3(thickness + 0.14f, 0.18f, capLen), 0f, stoneMid, stoneWarm, 0.45f);
                float wWallH = wCapTopY - wBase;
                _colliders.Add(new CylinderCollider(new Vector3(wingX, wBase, wingStartZ + wingSign * 0.20f), 0.58f, wWallH));
                _colliders.Add(new CylinderCollider(new Vector3(wingX, wBase, wingEndZ - wingSign * 0.45f), 0.58f, wWallH));
            }
        }

        private static void BuildCanyonWaterfall(MeshBuilder waterfall)
        {
            // The eastern chute is bedrock, not a vertical cliff. Its old freefall
            // ended inside the hillside. Tessellate on the same indexed triangles
            // as the visible bank and let the current run into the animated lake.
            const float sourceX = 36f, tailX = 10f, lift = 0.036f;
            float[] xs = CanyonTerrain.LightPatchAxis(true, tailX - 1f, sourceX + 1f);
            float[] zs = CanyonTerrain.LightPatchAxis(false, -10f, 0f);
            int width = (xs.Length + 1) / 2, height = (zs.Length + 1) / 2;
            var grid = new VertexPositionNormalColorTexture[width * height];
            var sum = new Vector3[grid.Length];
            for (int iz = 0; iz < zs.Length; iz += 2)
            {
                for (int ix = 0; ix < xs.Length; ix += 2)
                {
                    float x = xs[ix], z = zs[iz];
                    float t = Math.Clamp((sourceX - x) / (sourceX - tailX), 0f, 1f);
                    float center = -6f + 2f * t + 0.38f * MathF.Sin(2f * MathF.PI * t);
                    float halfWidth = MathHelper.Lerp(1.2f, 2.25f, t);
                    float side = (z - center) / halfWidth;
                    float h = CanyonTerrain.SampleRenderedHeight(x, z);
                    float wet = 1f - CanyonRelief.Smooth(0.62f, 1.0f, MathF.Abs(side));
                    wet *= CanyonRelief.Smooth(0f, 1.5f, sourceX - x)
                         * CanyonRelief.Smooth(-0.35f, 0.1f, h - CanyonTerrain.WaterLevel)
                         * CanyonRelief.Smooth(0f, 1f, x - tailX);
                    float thread = MathF.Cos(8f * side + 0.7f * MathF.Sin(t * 16f));
                    Color water = Color.Lerp(new Color(104, 168, 174), new Color(211, 231, 222),
                        0.38f + 0.32f * thread);
                    water.A = (byte)(wet * (132f + 22f * thread));
                    int k = (iz / 2) * width + ix / 2;
                    grid[k] = new VertexPositionNormalColorTexture(new Vector3(x, h + lift, z), Vector3.Up,
                        water, new Vector2(0.7f * side, (sourceX - x) * 0.22f));
                    if (iz != 0 && ix != 0)
                    {
                        Accumulate(k - width - 1, k - width, k);
                        Accumulate(k - width - 1, k, k - 1);
                    }
                }
            }

            // One bedrock-following normal per sample. Per-face normals made the
            // continuous film flash along grid diagonals as it caught the sun.
            for (int k = 0; k < grid.Length; k++)
                grid[k].Normal = Vector3.Normalize(sum[k]);

            // The sheet accelerates over steep ledges, then fans into a pale
            // standing roll at each ledge foot. Read the actual bed gradient
            // along the flow, not world-height bands: adjoining shallows stay
            // translucent blue-green and pick up the old longitudinal threads.
            // Bake only RGB; preserve the existing soft banks and triangle set.
            for (int row = 0; row < height; row++)
            for (int col = 0; col < width; col++)
            {
                int k = row * width + col;
                Color original = grid[k].Color;
                if (original.A == 0) continue;
                Vector3 n = grid[k].Normal;
                Vector3 up = grid[row * width + Math.Min(col + 2, width - 1)].Normal;
                float grade = -n.X / n.Y;
                float upstreamGrade = -up.X / up.Y;
                float chute = CanyonRelief.Smooth(0.70f, 1.48f, grade);
                float roller = CanyonRelief.Smooth(0.06f, 0.50f, upstreamGrade - grade)
                    * CanyonRelief.Smooth(0.80f, 1.30f, upstreamGrade);
                float foam = MathF.Max(0.70f * chute, 0.88f * roller);
                Color glass = Color.Lerp(original, new Color(48, 121, 137), 0.54f);
                Color colour = Color.Lerp(glass, new Color(228, 242, 229), foam);
                colour.A = original.A;
                grid[k].Color = colour;
            }
            for (int j = 1; j < height; j++)
            for (int i = 1; i < width; i++)
            {
                int k = j * width + i;
                Face(k - width - 1, k - width, k);
                Face(k - width - 1, k, k - 1);
            }

            void Accumulate(int a, int b, int c)
            {
                // The unnormalised cross weights by triangle area, including the
                // dry support just outside the soft edge of the water.
                Vector3 n = Vector3.Cross(grid[c].Position - grid[a].Position, grid[b].Position - grid[a].Position);
                sum[a] += n;
                sum[b] += n;
                sum[c] += n;
            }

            void Face(int a, int b, int c)
            {
                if ((grid[a].Color.A | grid[b].Color.A | grid[c].Color.A) != 0)
                    waterfall.AddTriangle(grid[a], grid[b], grid[c]);
            }
        }

        private void BuildForestAndBoulders(MeshBuilder trees, MeshBuilder rocks, MeshBuilder needles, MeshBuilder shadows)
        {
            var rng = new Random(133742);
            Color rockBot = new(92, 62, 58);
            Color rockMid = new(156, 98, 72);
            Color rockTop = new(196, 136, 94);

            _firstPineCollider = _colliders.Count;
            var pineSolids = new List<(int index, float bark)>(36);
            int treesPlaced = 0;
            int attempts = 0;

            while (treesPlaced < 86 && attempts < 1400)
            {
                attempts++;
                float x = (float)(rng.NextDouble() * 2.0 - 1.0) * (CanyonTerrain.HalfWorld - 20f);
                float z = (float)(rng.NextDouble() * 2.0 - 1.0) * (CanyonTerrain.HalfWorld - 20f);

                // Keep central walking path, spawn sightline, and temple combat ring clear
                float canyonCurve = MathF.Sin(z * 0.028f) * 14f;
                if (MathF.Abs(x - canyonCurve) < 6.5f)
                    continue;
                if (Vector2.Distance(new Vector2(x, z), new Vector2(0f, 88f)) < 11f)
                    continue;
                if (Vector2.Distance(new Vector2(x, z), new Vector2(TempleCenterXZ.X, TempleCenterXZ.Z)) < 25f)
                    continue;
                if (Vector2.Distance(new Vector2(x, z), new Vector2(WaypointCenterXZ.X, WaypointCenterXZ.Z)) < 15.5f)
                    continue;

                float layoutY = CanyonTerrain.SampleLayoutHeight(x, z);
                if (layoutY < CanyonTerrain.WaterLevel + 0.9f || layoutY > 22f)
                    continue;

                if (CanyonTerrain.LayoutNormalY(x, z) < 0.78f)
                    continue;

                float scale = 0.80f + (float)rng.NextDouble() * 0.75f;
                float yaw = (float)(rng.NextDouble() * MathF.Tau);
                if (CanyonApproach.OnApproach(x, z, scale * 0.65f))
                    continue;

                float y = CanyonTerrain.SampleHeight(x, z);
                // Bark trunk
                float trunkH = 2.4f * scale;

                // Use the needle mesh in the traversable valley, with simpler crowns outside it.
                int firstVertex = needles.VertexCount, firstPrimitive = needles.PrimitiveCount;
                ProceduralPineGenerator.AddPine(trees, needles, new Vector3(x, y, z), scale, yaw, treesPlaced, MathF.Abs(x - canyonCurve) < 38f, out float bark, true, treesPlaced < 36, out var foot);
                if (treesPlaced < _pineFeet.Length) _pineFeet[treesPlaced] = foot;

                if (needles.PrimitiveCount > firstPrimitive)
                    _needleTrees.Add((firstPrimitive, needles.PrimitiveCount, needles.BoundsSince(firstVertex)));

                _pineContacts.Add((new Vector2(x, z), 2.5f * scale));
                if (treesPlaced < 36)
                {
                    pineSolids.Add((_colliders.Count, bark));
                    _colliders.Add(new CylinderCollider(new Vector3(x, y, z), 0.55f * scale, trunkH + 4f));
                }

                treesPlaced++;
            }

            // Only relax mutually overlapping padding when a full player cylinder
            // fits between the two actual bark envelopes. Keep legacy ray targets.
            for (int i=0; i<pineSolids.Count; i++)
            for (int j=i+1; j<pineSolids.Count; j++)
            {
                var a=pineSolids[i]; var b=pineSolids[j];
                var ca=_colliders[a.index]; var cb=_colliders[b.index];
                float dx=ca.BasePosition.X-cb.BasePosition.X, dz=ca.BasePosition.Z-cb.BasePosition.Z;
                float d=MathF.Sqrt(dx*dx + dz*dz);
                if (d < ca.Radius + cb.Radius + 2f*WalkerRadius &&
                    d >= a.bark + b.bark + 2f*WalkerRadius && a.bark<=ca.Radius && b.bark<=cb.Radius)
                {
                    _closePineBark[a.index]=a.bark;
                    _closePineBark[b.index]=b.bark;
                }
            }

            // 46 scattered canyon boulders along shorelines, cliff bases, and combat cover points
            int rocksPlaced = 0;
            attempts = 0;
            while (rocksPlaced < 46 && attempts < 700)
            {
                attempts++;
                float x = (float)(rng.NextDouble() * 2.0 - 1.0) * (CanyonTerrain.HalfWorld - 24f);
                float z = (float)(rng.NextDouble() * 2.0 - 1.0) * (CanyonTerrain.HalfWorld - 24f);

                if (Vector2.Distance(new Vector2(x, z), new Vector2(0f, 88f)) < 9f)
                    continue;
                if (Vector2.Distance(new Vector2(x, z), new Vector2(TempleCenterXZ.X, TempleCenterXZ.Z)) < 14f)
                    continue;
                if (Vector2.Distance(new Vector2(x, z), new Vector2(WaypointCenterXZ.X, WaypointCenterXZ.Z)) < 15.5f)
                    continue;

                float layoutY = CanyonTerrain.SampleLayoutHeight(x, z);
                if (layoutY < CanyonTerrain.WaterLevel - 0.2f || layoutY > 24f)
                    continue;

                float r = 1.0f + (float)rng.NextDouble() * 1.9f;
                float h = r * (0.72f + (float)rng.NextDouble() * 0.65f);
                float yaw = (float)(rng.NextDouble() * MathF.Tau);
                if (CanyonApproach.OnApproach(x, z, r * 1.22f))
                    continue;

                float y = CanyonTerrain.SampleHeight(x, z);
                var soffit = r > 1.55f ? new RoundedSandstone.Soffit(x,z,r,y) : null;
                if (soffit != null) _boulderSoffits[_colliders.Count] = soffit;
                RoundedSandstone.Add(rocks, new Vector3(x, y - 0.25f, z), r, h, yaw, rockBot, rockTop, soffit);
                RoundedSandstone.Add(rocks, new Vector3(x + r * 0.43f, y - 0.35f, z - r * 0.29f),
                    r * 0.64f, h * 0.69f, yaw + 0.9f, rockBot, rockMid, soffit);

                _boulderContacts.Add((new Vector2(x, z), r * 1.35f));
                if (r > 1.55f)
                {
                    _colliders.Add(new CylinderCollider(new Vector3(x, y, z), r * 0.85f, h));
                }

                rocksPlaced++;
            }
        }

        // Static overlap queries still use the original side depenetration.
        public void ResolveHorizontalCollision(ref Vector3 feetPos, float playerRadius)
        {
            float unused = 0f;
            ResolveHorizontalCollision(ref feetPos, playerRadius, null, ref unused);
        }

        internal float ResolveHorizontalCollision(ref Vector3 feetPos, float playerRadius,
            Vector3? previousFeet, ref float verticalSpeed)
        {
            const float bodyHeight = 1.8f;
            float support = float.NegativeInfinity;
            int previousRock = previousFeet is Vector3 prior &&
                Vector2.DistanceSquared(_lastDescentXZ, new Vector2(prior.X,prior.Z)) < 1e-8f
                ? _descendingRock : -1;
            if (previousFeet.HasValue) _descendingRock = -1;
            static float Ground(float x, float z) => MathF.Max(
                CanyonTerrain.SampleRenderedHeight(x, z), CanyonTerrain.WaterLevel - 0.85f);
            for (int i = 0; i < _colliders.Count; i++)
            {
                CylinderCollider c = _colliders[i];
                float top = c.BasePosition.Y + c.Height;
                if (feetPos.Y > top && previousRock != i)
                    continue;

                float dx = feetPos.X - c.BasePosition.X;
                float dz = feetPos.Z - c.BasePosition.Z;
                float minDist = c.Radius + playerRadius;
                float distSq = dx * dx + dz * dz;
                if (distSq < minDist*minDist && previousFeet.HasValue && playerRadius==WalkerRadius &&
                    _closePineBark.TryGetValue(i,out float bark)) minDist=bark+playerRadius;
                bool inCylinder = distSq < minDist * minDist;
                if (!inCylinder && previousRock != i) continue;

                // A fall through the *proxy* rim is not a side hit. Only an
                // approach from above can acquire this route onto the drawn rock.
                if (previousFeet is Vector3 old && _boulderSoffits.TryGetValue(i, out var crown) &&
                    (previousRock == i || (verticalSpeed <= 0f && feetPos.Y <= top &&
                    (old.Y >= top || DescendingInside(old, feetPos, minDist, c.BasePosition, crown)))))
                {
                    float roof = crown.Crown(feetPos.X, feetPos.Z);
                    if (!inCylinder && float.IsNegativeInfinity(roof)) continue;
                    float oldRoof = crown.Crown(old.X, old.Z);
                    // Ordinary lateral approaches do not gain a free step up a
                    // near-vertical face. Follow only a reachable incline; otherwise
                    // keep the reachable part of this actual horizontal movement.
                    float run = MathF.Sqrt((feetPos.X-old.X)*(feetPos.X-old.X)+(feetPos.Z-old.Z)*(feetPos.Z-old.Z));
                    float climb = MathF.Max(old.Y,feetPos.Y) + run*1.2f + 0.001f;
                    if (roof > climb && oldRoof <= climb)
                    {
                        Vector3 lo = old, hi = feetPos;
                        for (int j=0;j<10;j++)
                        {
                            Vector3 mid = Vector3.Lerp(lo,hi,.5f);
                            if (crown.Crown(mid.X,mid.Z) <= climb) lo=mid; else hi=mid;
                        }
                        feetPos.X=lo.X; feetPos.Z=lo.Z;
                        roof=crown.Crown(lo.X,lo.Z);
                    }
                    // Open air outside the drawn outline has no support. Gravity
                    // alone carries the actor across a genuine gap or steep drop.
                    support = MathF.Max(support,roof);
                    _descendingRock = i;
                    continue;
                }
                if (!inCylinder || feetPos.Y > top) continue;

                // On a rising slope a valid approach can start underneath a finite
                // cylinder. Going straight to side depenetration then ejects the
                // player up to a whole radius. Constrain the motion at the underside,
                // before the normal terrain-grounding pass can lift the head into it.
                if (!previousFeet.HasValue)
                {
                    if (feetPos.Y + bodyHeight < c.BasePosition.Y) continue;
                }
                else
                {
                    _boulderSoffits.TryGetValue(i, out var soffit);
                    float Ceiling(float x, float z) => (soffit?.Height(x,z) ?? c.BasePosition.Y) - bodyHeight;
                    Vector3 start = previousFeet.Value;
                    float ceiling = Ceiling(feetPos.X, feetPos.Z);
                    if (start.Y <= Ceiling(start.X,start.Z) + 1e-5f)
                    {
                        if (MathF.Max(Ground(feetPos.X, feetPos.Z), MathF.Min(start.Y,feetPos.Y)) <= ceiling)
                        {
                            if (feetPos.Y > ceiling)
                            {
                                feetPos.Y = ceiling;
                                if (verticalSpeed > 0f) verticalSpeed = 0f;
                            }
                            continue;
                        }

                        float sx = start.X - c.BasePosition.X, sz = start.Z - c.BasePosition.Z;
                        if (sx * sx + sz * sz <= minDist * minDist && Ground(start.X, start.Z) <= Ceiling(start.X,start.Z) + 1e-5f)
                        {
                            // Keep the reachable part of this uphill step. The accepted
                            // endpoint always lies on this segment and has headroom.
                            Vector3 low = start, high = feetPos;
                            for (int n = 0; n < 9; n++)
                            {
                                Vector3 mid = Vector3.Lerp(low, high, 0.5f);
                                if (MathF.Max(Ground(mid.X,mid.Z),MathF.Min(start.Y,mid.Y)) <= Ceiling(mid.X,mid.Z)) low = mid;
                                else high = mid;
                            }
                            feetPos.X = low.X;
                            feetPos.Z = low.Z;
                            ceiling = Ceiling(low.X,low.Z);
                            if (feetPos.Y > ceiling)
                            {
                                feetPos.Y = ceiling;
                                if (verticalSpeed > 0f) verticalSpeed = 0f;
                            }
                            continue;
                        }
                        // The side, rather than the bottom, blocks entry from outside
                        // the footprint when grounding would leave insufficient clearance.
                    }
                    else if (feetPos.Y <= ceiling && Ground(feetPos.X,feetPos.Z) <= ceiling)
                        continue;
                }

                if (distSq > 1e-6f)
                {
                    float dist = MathF.Sqrt(distSq);
                    float push = minDist - dist;
                    feetPos.X += (dx / dist) * push;
                    feetPos.Z += (dz / dist) * push;
                }
            }
            if (previousFeet.HasValue && _descendingRock >= 0)
                _lastDescentXZ = new Vector2(feetPos.X,feetPos.Z);
            // Some drawn lobes extend just beyond the conservative cylinder side.
            // Where such a lip joins the terrain, stand on its actual triangles
            // instead of sinking the boots into the protruding stone. This is a
            // floor query at the final (slid) XZ, never a sideways push or flat cap.
            if (previousFeet is Vector3 priorFeet && playerRadius == WalkerRadius)
            {
                foreach (var (rock, lobe) in _clearRockLips)
                {
                    float rx = feetPos.X-rock.BasePosition.X, rz = feetPos.Z-rock.BasePosition.Z;
                    float sq = rx*rx + rz*rz, side = rock.Radius + playerRadius;
                    if (sq < side*side - 0.0001f || sq > rock.Radius*rock.Radius*4f) continue;
                    float crown = lobe.Crown(feetPos.X, feetPos.Z);
                    if (!float.IsFinite(crown) || feetPos.Y > crown + 0.09f) continue;
                    float earth = Ground(feetPos.X,feetPos.Z);
                    // Only pick up a ground-connected low shelf, not an elevated
                    // roof above a valid underpass or an unclimbable vertical wall.
                    if (crown > earth && crown <= earth + 0.20f &&
                        lobe.Height(feetPos.X,feetPos.Z) <= earth &&
                        priorFeet.Y >= MathF.Min(earth, Ground(priorFeet.X,priorFeet.Z)) - 0.01f)
                        support = MathF.Max(support, crown);
                }
            }
            return support;

            // A steep shoulder's real stone can lie well below the cylinder cap.
            // A falling actor already *inside* that proxy and demonstrably above
            // the local triangle may land there too. Never grant a lateral side
            // entry through the outer ring or through a solid face.
            static bool DescendingInside(Vector3 from, Vector3 to, float radius, Vector3 center, RoundedSandstone.Soffit crown)
            {
                float dx = from.X-center.X, dz = from.Z-center.Z;
                float interior = radius-0.002f;
                if (dx*dx+dz*dz >= interior*interior || from.Y <= Ground(from.X,from.Z)+0.001f)
                    return false;
                float roof = crown.Crown(from.X,from.Z);
                return float.IsNegativeInfinity(roof)
                    ? from.X == to.X && from.Z == to.Z
                    : from.Y >= roof-0.00001f;
            }
        }

        public bool RaycastSolids(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
        {
            bool hit = false;
            float best = maxDistance;

            float a = direction.X * direction.X + direction.Z * direction.Z;
            // Root sides sit wholly inside the original pine XZ collider. Only
            // inspect detailed faces after its quadratic broad phase accepts.
            if (a >= 1e-6f)
            {
                for (int i = 0; i < _colliders.Count; i++)
                {
                    CylinderCollider c = _colliders[i];
                    float ox = origin.X - c.BasePosition.X;
                    float oz = origin.Z - c.BasePosition.Z;
                    float b = 2f * (ox * direction.X + oz * direction.Z);
                    float cc = ox * ox + oz * oz - c.Radius * c.Radius;
                    float disc = b * b - 4f * a * cc;
                    if (disc < 0f)
                        continue;

                    float root = MathF.Sqrt(disc);
                    float t = (-b - root) / (2f * a);
                    if (t > 0.05f && t < best)
                    {
                        float hy = origin.Y + direction.Y * t;
                        if (hy >= c.BasePosition.Y - 0.2f && hy <= c.BasePosition.Y + c.Height)
                        {
                            best = t;
                            hit = true;
                        }
                    }
                    int pineIndex = i - _firstPineCollider;
                    if (t < best && (uint)pineIndex < (uint)_pineFeet.Length && _pineFeet[pineIndex] is { } foot)
                    {
                        float exit = (-b + root) / (2f * a);
                        if (exit <= .05f) continue;
                        float nearY = origin.Y + direction.Y * MathF.Max(t, 0f);
                        float farY = origin.Y + direction.Y * MathF.Min(exit, best);
                        if (MathF.Min(nearY, farY) < foot.RayCeiling && MathF.Max(nearY, farY) >= foot.Bottom &&
                            foot.Raycast(origin, direction, ref best))
                            hit = true;
                    }
                }
            }
            else // Almost vertical rays do not enter the legacy XZ quadratic.
            {
                foreach (var foot in _pineFeet)
                {
                    if (foot != null && foot.Raycast(origin, direction, ref best))
                        hit = true;
                }
            }

            if (Approach.RaycastCoverCaps(origin, direction, ref best))
                hit = true;

            // A circle is not adequate for grazing hits: query the very same XZ
            // vertices that the mesh builder emitted. There is no bottom-face mesh.
            Vector3 end = origin + direction * best;
            Vector3 lo = Vector3.Min(origin, end), hi = Vector3.Max(origin, end);
            foreach (var course in _templeCourses)
            {
                if (hi.X < course.min.X || lo.X > course.max.X ||
                    hi.Z < course.min.Z || lo.Z > course.max.Z ||
                    hi.Y < course.min.Y || lo.Y > course.max.Y)
                    continue;
                if (RaycastCourse(origin, direction, course.rim, course.min.Y, course.max.Y, ref best))
                    hit = true;
            }

            hitDistance = best;
            return hit;
        }

        // Intersect vertical rectangles via their projected line segments, and
        // the rendered top cap via its convex outline. Double arithmetic avoids
        // turning a near-parallel segment into a hit far ahead of the visible edge.
        private static bool RaycastCourse(Vector3 o, Vector3 d, Vector2[] rim, float bottom, float top, ref float best)
        {
            bool hit = false;
            double capT = d.Y != 0f ? ((double)top - o.Y) / d.Y : -1d;
            bool inCap = capT > 0.05f && capT < best;
            double capX = o.X + d.X * capT, capZ = o.Z + d.Z * capT;
            Vector2 a = rim[rim.Length - 1];
            foreach (Vector2 b in rim)
            {
                double ex = (double)b.X - a.X, ez = (double)b.Y - a.Y;
                if (inCap && ex * (capZ - a.Y) - ez * (capX - a.X) < 0d)
                    inCap = false;
                double den = d.X * ez - d.Z * ex;
                if (den != 0d)
                {
                    double x = (double)a.X - o.X, z = (double)a.Y - o.Z;
                    double t = (x * ez - z * ex) / den;
                    if (t > 0.05f && t < best)
                    {
                        double u = (x * d.Z - z * d.X) / den, y = o.Y + t * d.Y;
                        if (u >= 0d && u <= 1d && y >= bottom && y <= top)
                        {
                            best = (float)t;
                            hit = true;
                        }
                    }
                }
                a = b;
            }
            if (inCap && capT < best)
            {
                best = (float)capT;
                hit = true;
            }
            return hit;
        }

        // The forest bakes every card in one static list. Only trim contiguous
        // invisible end trees: alpha order and the one-draw budget are unchanged.
        private void NeedleRange(Matrix vp, ref int first, ref int count)
        {
            int lo = 0, hi = _needleTrees.Count - 1;
            if (hi < 0 || _needleTrees[0].start != 0 || _needleTrees[hi].end != count)
                return;
            while (lo <= hi && OutsideNeedleView(_needleTrees[lo].box, in vp)) ++lo;
            while (lo < hi && OutsideNeedleView(_needleTrees[hi].box, in vp)) --hi;
            int begin = lo <= hi ? _needleTrees[lo].start : 0;
            int visible = lo <= hi ? _needleTrees[hi].end - begin : 0;
            // Tiny end trims often do not pay for a different indexed range.
            // Keep the original draw unless at least one eighth disappears.
            if (count - visible < (count + 7) / 8) return;
            first = begin;
            count = visible;
        }

        private static bool OutsideNeedleView(BoundingBox box, in Matrix m)
        {
            // Use only X/Y clip planes: independent of near/far and clip-space depth.
            // For each plane take the maximum signed distance of any AABB corner.
            return Beyond(box, m.M14+m.M11,m.M24+m.M21,m.M34+m.M31,m.M44+m.M41)
                || Beyond(box, m.M14-m.M11,m.M24-m.M21,m.M34-m.M31,m.M44-m.M41)
                || Beyond(box, m.M14+m.M12,m.M24+m.M22,m.M34+m.M32,m.M44+m.M42)
                || Beyond(box, m.M14-m.M12,m.M24-m.M22,m.M34-m.M32,m.M44-m.M42);

            static bool Beyond(BoundingBox b, float x, float y, float z, float w)
            {
                float distance = x*(x>=0f ? b.Max.X : b.Min.X) + y*(y>=0f ? b.Max.Y : b.Min.Y)
                    + z*(z>=0f ? b.Max.Z : b.Min.Z) + w;
                return float.IsFinite(distance) && distance < -0.001f;
            }
        }

        // Keep the grass in original index order and issue at most one draw.
        // Interior gaps stay untouched. The diagnostic uncached layout has no
        // bands and always submits the full mesh, as before.
        private void GrassRange(Matrix vp, out int first, out int count)
        {
            first = 0; count = _groundCover.PrimitiveCount;
            int lo = 0, hi = _grassBands.Count - 1;
            if (hi < 0) return;
            while (lo <= hi && OutsideNeedleView(_grassBands[lo].box, in vp)) ++lo;
            while (lo < hi && OutsideNeedleView(_grassBands[hi].box, in vp)) --hi;
            first = lo <= hi ? _grassBands[lo].start : 0;
            count = lo <= hi ? _grassBands[hi].end - first : 0;
        }

        // Drop only provably invisible prefix/suffix blocks. Never reorder or split
        // the surviving interval: interior offscreen geometry is intentionally retained.
        private static void OpaqueRange(BoundingBox[] boxes, in Matrix vp, int total, out int first, out int count)
        {
            first = 0;
            count = total;
            if (boxes == null || boxes.Length != (total + OpaqueBlockTriangles - 1) / OpaqueBlockTriangles) return;
            int lo = 0, hi = boxes.Length - 1;
            while (lo <= hi && OutsideNeedleView(boxes[lo], in vp)) ++lo;
            while (lo < hi && OutsideNeedleView(boxes[hi], in vp)) --hi;
            if (lo > hi) { count = 0; return; }
            first = lo * OpaqueBlockTriangles;
            count = Math.Min((hi + 1) * OpaqueBlockTriangles, total) - first;
        }

        public void DrawOpaqueProps(
            GraphicsDevice gd,
            BasicEffect stoneEffect,
            BasicEffect foliageEffect,
            BasicEffect unlitBeaconEffect,
            Matrix view,
            Matrix projection,
            float elapsedTime,
            bool reflection = false,
            bool groundCover = true,
            bool softNeedles = false,
            CanyonWetStone wetStone = null, float lowTierPurify = 0f,
            bool storm = false, float lightning = 0f)
        {
            gd.BlendState = BlendState.Opaque;
            gd.DepthStencilState = DepthStencilState.Default;
            gd.RasterizerState = reflection ? RasterizerState.CullClockwise : RasterizerState.CullCounterClockwise;
            gd.SamplerStates[0] = SamplerState.LinearWrap;

            // Mirrored props retain their original full draws. Trimming those
            // short passes did not justify its overhead in the paired stage test.
            Matrix propViewProjection = reflection ? default : view * projection;
            DrawOpaqueBatch(_ruinStoneMesh, _stoneBlocks, stoneEffect, wetStone, masonry: true);
            DrawOpaqueBatch(_foliageMesh, _woodBlocks, foliageEffect, null, masonry: false);
            DrawOpaqueBatch(_sandstoneMesh, _rockBlocks, foliageEffect, wetStone, masonry: false);

            int fringeFirst = 0, fringeCount = 0;
            if (_pineNeedles != null && _pineNeedleEffect != null && foliageEffect != null)
            {
                int first = 0, count = _pineNeedles.PrimitiveCount;
                // The lake calls this method with its actual mirrored view, the
                // same transform consumed below by the alpha-tested needles.
                // An entire tree outside that clip rectangle cannot reach the lake target.
                NeedleRange(view * projection, ref first, ref count);
                _pineNeedleEffect.View = view;
                _pineNeedleEffect.Projection = projection;
                _pineNeedleEffect.FogEnabled = foliageEffect.FogEnabled;
                _pineNeedleEffect.FogStart = foliageEffect.FogStart;
                _pineNeedleEffect.FogEnd = foliageEffect.FogEnd;
                _pineNeedleEffect.FogColor = foliageEffect.FogColor;
                _pineNeedleEffect.DiffuseColor = Vector3.Min(Vector3.One,
                    new Vector3(0.50f, 0.53f, 0.49f) + 0.82f * foliageEffect.AmbientLightColor);
                gd.RasterizerState = RasterizerState.CullNone;
                gd.SamplerStates[0] = SamplerState.AnisotropicClamp;
                if (softNeedles)
                {
                    fringeFirst = first;
                    fringeCount = count;
                }
                foreach (EffectPass pass in _pineNeedleEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _pineNeedles.DrawRange(gd, first, count);
                }
                gd.SamplerStates[0] = SamplerState.LinearWrap;
                gd.RasterizerState = reflection ? RasterizerState.CullClockwise : RasterizerState.CullCounterClockwise;
            }

            if (!reflection && groundCover && _groundCover != null)
            {
                _groundCoverEffect ??= AetherfallRendererAssets.CreateLitWorldEffect(gd, null, textured: false);
                _groundCoverEffect.World = Matrix.Identity;
                _groundCoverEffect.View = view;
                _groundCoverEffect.Projection = projection;
                // Ground cover shares the canopy's weather, but keeps its dry fog range and matte blades.
                CanyonStorm.LightSurface(_groundCoverEffect, storm, lightning, new Vector3(0.50f, 0.46f, 0.47f),
                    28f, 135f, AetherfallRendererAssets.TwilightFogColorVec);
                _groundCoverEffect.SpecularColor = Vector3.Zero;
                gd.RasterizerState = RasterizerState.CullNone;
                GrassRange(view * projection, out int first, out int count);
                foreach (EffectPass pass in _groundCoverEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _groundCover.DrawRange(gd, first, count);
                }
                gd.RasterizerState = RasterizerState.CullCounterClockwise;
            }

            void DrawOpaqueBatch(StaticGpuMesh mesh, BoundingBox[] boxes, BasicEffect basic, CanyonWetStone material, bool masonry)
            {
                if (mesh == null || basic == null)
                    return;
                int first = 0, count = mesh.PrimitiveCount;
                if (!reflection)
                    OpaqueRange(boxes, in propViewProjection, mesh.PrimitiveCount, out first, out count);
                if (count == 0) return;
                if (material != null)
                {
                    gd.SamplerStates[0] = SamplerState.AnisotropicWrap;
                    bool drawn = material.TryDraw(gd, mesh, masonry, first, count);
                    gd.SamplerStates[0] = SamplerState.LinearWrap;
                    if (drawn)
                        return;
                }
                basic.World = Matrix.Identity;
                basic.View = view;
                basic.Projection = projection;
                basic.Alpha = 1f;
                foreach (EffectPass pass in basic.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    mesh.DrawRange(gd, first, count);
                }
            }

            // Rotating illuminated Aether Core Beacon above the Northern Temple Sanctuary
            if (_beaconCrystalMesh != null && unlitBeaconEffect != null)
            {
                float hoverY = MathF.Sin(elapsedTime * 1.9f) * 0.55f;
                Matrix beaconWorld =
                    Matrix.CreateRotationY(elapsedTime * 0.95f) *
                    Matrix.CreateRotationX(MathF.Sin(elapsedTime * 0.7f) * 0.14f) *
                    Matrix.CreateTranslation(BeaconWorldPosition + new Vector3(0f, hoverY, 0f));

                // The low tier has no bloom. Warm only the visible crystal's existing
                // depth-tested draw; restore the shared effect before the waystone.
                Vector3 baseTint = unlitBeaconEffect.DiffuseColor;
                bool tintCrystal = lowTierPurify > 0f && CanyonLightBloom.SanctuaryBeaconPurify;
                if (tintCrystal)
                    unlitBeaconEffect.DiffuseColor = baseTint * Vector3.Lerp(Vector3.One,
                        new Vector3(1.30f, 0.98f, 0.78f), Math.Clamp(lowTierPurify, 0f, 1f));
                unlitBeaconEffect.World = beaconWorld;
                unlitBeaconEffect.View = view;
                unlitBeaconEffect.Projection = projection;
                unlitBeaconEffect.Alpha = 1f;
                foreach (EffectPass pass in unlitBeaconEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _beaconCrystalMesh.Draw(gd);
                }
                if (tintCrystal)
                    unlitBeaconEffect.DiffuseColor = baseTint;
                // Secondary Aether Waystone suspended within Sun-Spire (Gemini b7b875a45de01abb).
                float waypointHoverY = MathF.Sin(elapsedTime * 2.4f + 1.1f) * 0.28f;
                Matrix waypointWorld = Matrix.CreateScale(0.40f) *
                    Matrix.CreateRotationY(-elapsedTime * 1.35f) *
                    Matrix.CreateRotationZ(MathF.Sin(elapsedTime * 0.9f) * 0.10f) *
                    Matrix.CreateTranslation(WaypointWorldPosition + new Vector3(0f, waypointHoverY, 0f));
                unlitBeaconEffect.World = waypointWorld;
                foreach (EffectPass pass in unlitBeaconEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _beaconCrystalMesh.Draw(gd);
                }
            }

            // Dense needles already own depth. Blend the partial-coverage fringe
            // over the finished opaque grass and beacons, not over their old backdrop.
            if (fringeCount > 0)
            {
                gd.RasterizerState = RasterizerState.CullNone;
                gd.SamplerStates[0] = SamplerState.AnisotropicClamp;
                gd.DepthStencilState = DepthStencilState.DepthRead;
                gd.BlendState = BlendState.NonPremultiplied;
                _pineNeedleEffect.AlphaFunction = CompareFunction.LessEqual;
                foreach (EffectPass pass in _pineNeedleEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _pineNeedles.DrawRange(gd, fringeFirst, fringeCount);
                }
                _pineNeedleEffect.AlphaFunction = CompareFunction.Greater;
                gd.DepthStencilState = DepthStencilState.Default;
                gd.BlendState = BlendState.Opaque;
                gd.SamplerStates[0] = SamplerState.LinearWrap;
                gd.RasterizerState = reflection ? RasterizerState.CullClockwise : RasterizerState.CullCounterClockwise;
            }
        }

        public void DrawTranslucentProps(
            GraphicsDevice gd,
            BasicEffect shadowEffect,
            BasicEffect waterfallEffect,
            Matrix view,
            Matrix projection,
            float elapsedTime)
        {
            gd.DepthStencilState = DepthStencilState.DepthRead;
            gd.BlendState = BlendState.NonPremultiplied;
            gd.RasterizerState = RasterizerState.CullNone;

            // Remaining translucent contact shadow discs under approach props and boulders
            if (_shadowDiscMesh != null && shadowEffect != null)
            {
                shadowEffect.World = Matrix.Identity;
                shadowEffect.View = view;
                shadowEffect.Projection = projection;
                shadowEffect.Alpha = 1f;
                foreach (EffectPass pass in shadowEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _shadowDiscMesh.Draw(gd);
                }
            }

            // Cascading waterfall ribbons with subtle shimmer pulse
            if (_waterfallMesh != null && waterfallEffect != null)
            {
                gd.SamplerStates[0] = SamplerState.LinearWrap;
                float pulse = 0.82f + 0.12f * MathF.Sin(elapsedTime * 5.2f);
                waterfallEffect.World = Matrix.Identity;
                waterfallEffect.View = view;
                waterfallEffect.Projection = projection;
                waterfallEffect.Alpha = pulse;
                foreach (EffectPass pass in waterfallEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _waterfallMesh.Draw(gd);
                }
                waterfallEffect.Alpha = 1f;
            }
        }

        public void Dispose()
        {
            Approach.Dispose();
            _stoneBlocks = _woodBlocks = _rockBlocks = null;
            _ruinStoneMesh?.Dispose();
            _ruinStoneMesh = null;

            _foliageMesh?.Dispose();
            _foliageMesh = null;
            _sandstoneMesh?.Dispose();
            _sandstoneMesh = null;
            _needleTrees.Clear();
            _pineNeedles?.Dispose();
            _pineNeedles = null;
            _pineNeedleEffect?.Texture?.Dispose();
            _pineNeedleEffect?.Dispose();
            _pineNeedleEffect = null;

            _shadowDiscMesh?.Dispose();
            _shadowDiscMesh = null;

            _beaconCrystalMesh?.Dispose();
            _beaconCrystalMesh = null;

            _waterfallMesh?.Dispose();
            _waterfallMesh = null;

            _grassBands.Clear();
            _groundCover?.Dispose();
            _groundCover = null;
            _groundCoverEffect?.Dispose();
            _groundCoverEffect = null;

            _colliders.Clear();
            _boulderSoffits.Clear();
            _clearRockLips.Clear();
            Array.Clear(_pineFeet);
            _closePineBark.Clear();
            _descendingRock = -1;
            _templeCourses.Clear();
        }
    }
}
