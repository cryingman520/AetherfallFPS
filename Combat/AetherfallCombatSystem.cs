using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using AetherfallFPS.Camera;
using AetherfallFPS.Rendering;
using AetherfallFPS.World;

namespace AetherfallFPS.Combat
{
    public enum EnemyKind
    {
        ScoutSentinel,
        HeavyGuardian,
        SanctuaryWardenBoss
    }

    public enum CanyonWaypointSightline
    {
        Unchecked,
        Clear,
        Blocked
    }

    internal enum CanyonOpeningPhase
    {
        Approach,
        Warning,
        Skirmish,
        Relay,
        Advance,
        Basin
    }

    public sealed class SentinelEnemy
    {
        public EnemyKind Kind;
        public Vector3 Position;
        public Vector3 HomePosition;
        public Vector3 Velocity;
        public float Yaw;
        public float Health;
        public float MaxHealth;
        public float HitRadius;
        public float FireCooldown;
        public float HitFlashTimer;
        public float StrafeSign;
        public float HoverPhase;
        public bool Alive;
        internal Vector3 EntryOffset;
        internal float EntryDuration;
        internal float EntryRemaining;
        internal float EntryHover;
        internal float Bank;
        internal float ShotCharge;
        internal float ShotFlash;
    }

    public struct EnergyProjectile
    {
        public Vector3 Position;
        public Vector3 Velocity;
        public float Life;
        public float Damage;
        public bool Active;
    }

    public struct ShotTracer
    {
        public Vector3 Start;
        public Vector3 End;
        public float Life;
        public float MaxLife;
        public bool HitEnemy;
    }

    /// <summary>
    /// Complete M1 FPS combat loop for "Aetherfall: Twilight Canyon":
    /// - 3D Aether Pulse Carbine first-person viewmodel (sway, recoil, reload tilt, 3D muzzle flash)
    /// - Hitscan precision shots + visible 3D energy bolt tracers &amp; hitmarker feedback
    /// - 3 escalating waves culminating in the Sanctuary Warden Boss at the Northern Temple Arena
    /// - Player HP, regenerating Aether Shield, ammo magazine, damage vignette, and victory/reset loop
    /// </summary>
    public sealed class AetherfallCombatSystem : IDisposable
    {
        public const int MaxHealth = 100;
        public const int MaxShield = 50;
        public const int MagazineSize = 24;

        private readonly List<SentinelEnemy> _enemies = new(16);
        private readonly List<EnergyProjectile> _enemyOrbs = new(32);
        private readonly List<ShotTracer> _tracers = new(16);
        private readonly List<Vector3> _scoutShots = new(4);
        internal IReadOnlyList<Vector3> ScoutShots => _scoutShots;

        private BasicEffect _litUnitEffect;
        private BasicEffect _weaponEffect;
        private BasicEffect _unlitFxEffect;
        private BasicEffect _scoutLightEffect;
        private CanyonImpactFx _impactFx;

        private StaticGpuMesh _weaponMesh;
        private CanyonMuzzleFlash _muzzleFlash;
        private StaticGpuMesh _powerCellMesh;
        private StaticGpuMesh _supportArmMesh;
        private StaticGpuMesh _scoutMesh;
        private StaticGpuMesh _scoutLights;
        private StaticGpuMesh _heavyMesh;
        private StaticGpuMesh _bossMesh;
        private StaticGpuMesh _orbMesh;

        private readonly VertexPositionColor[] _tracerLineVerts = new VertexPositionColor[64];

        public float PlayerHealth { get; private set; } = MaxHealth;
        public float PlayerShield { get; private set; } = MaxShield;
        public int CurrentAmmo { get; private set; } = MagazineSize;
        public bool IsReloading { get; private set; }
        public float ReloadProgress { get; private set; }

        public int CurrentWave { get; private set; } = 1;
        public int TotalKills { get; private set; }
        public int AliveEnemyCount { get; private set; }
        public bool RunCompleted { get; private set; }
        public bool PlayerDefeated { get; private set; }

        // Presentation-only: release gradually with the existing Temple clear timer
        // and hold the liberated look until the next run. A fallen Warden alone isn't a clear.
        public float SanctuaryPurify
        {
            get
            {
                if (RunCompleted) return 1f;
                if (!_bossDefeatTriggered || PlayerDefeated) return 0f;
                float t = 1f - Math.Clamp(_bossDefeatTimer / SanctuaryOutroDuration, 0f, 1f);
                return t * t * (3f - 2f * t);
            }
        }

        public float HitMarkerTimer { get; private set; }
        public bool HitMarkerKill { get; private set; }
        public float DamageFlashTimer { get; private set; }
        public float WeaponRecoil { get; private set; }
        public float MuzzleFlashTimer { get; private set; }
        public int SurfaceImpactCount { get; private set; }
        public int TargetImpactCount { get; private set; }
        internal CanyonOpeningPhase OpeningPhase { get; private set; }
        private float _openingCountdown;
        private const float ScoutEntrySpacing = 0.66f;
        // The jammer drops into line of sight after the last gate scout falls.
        private static readonly Vector3 RelayCenter = new(-1.65f, CanyonTerrain.SampleRenderedHeight(-1.65f, 67.8f) + 4.6f, 67.8f);
        private const float RelayRadius = 0.67f;
        private StaticGpuMesh _relayFrame, _relayCore;
        private float _relayEntry;
        private Vector3 RelayPosition => RelayCenter + Vector3.Up * (2.6f * _relayEntry * _relayEntry);
        private bool _gateWingPending;

        private float _shieldRegenDelay;
        private float _fireCooldown;
        private float _reloadTimer;
        private float _waveTransitionTimer;
        private const float WaveClearDelay = 2.0f;
        private float _weaponSwayTime;
        private Vector2 _weaponLookLag;

        private const float HudSightlineInterval = 0.15f;
        private const float HudSightlineRange = 72f;
        private static readonly bool TraceHudSightline = Environment.GetEnvironmentVariable("AETHERFALL_DIAG_SIGHTLINE") == "1";
        private float _hudSightlineWait;
        private SentinelEnemy _hudSightlineEnemy;
        private CanyonWaypointSightline _hudSightline;
        private CanyonWaypointSightline _hudSightlinePending;

        private bool _bossTelegraphActive;
        private float _bossTelegraphTimer;
        private float _bossTelegraphDuration = 0.70f;
        private bool _bossTelegraphEnraged;
        private bool _bossEnraged;
        private bool _bossDefeatTriggered;
        private const float SanctuaryOutroDuration = 2.2f;
        private float _bossDefeatTimer;
        private const float TransmissionHold = 1.4f;
        private float _transmitCharge;
        private bool _transmissionInterrupted;
        private static readonly Vector3 Receiver = CanyonPropsBuilder.UplinkReceiver;
        private StaticGpuMesh _signalBeam;
        // Both the HUD interruption and the audio edge use the same minimum hold.
        internal bool HasCommittedReceiverHold => _transmitCharge >= 0.20f;
        internal bool TempleCleared => _bossDefeatTriggered;
        internal bool AtTransmissionStage => _bossDefeatTriggered && !RunCompleted && _bossDefeatTimer <= 0f;
        private Vector3 _bossTelegraphOrigin;
        private Vector3 _bossLockedAimPos;
        private Vector3 _bossDefeatPos;

        internal enum ReceiverRange { Outside, Below, Inside, Above }

        internal static ReceiverRange GetReceiverRange(Vector3 feet)
        {
            Vector2 offset = new(feet.X - Receiver.X, feet.Z - Receiver.Z);
            if (!(offset.LengthSquared() <= 49f)) return ReceiverRange.Outside;
            float dy = feet.Y - Receiver.Y;
            if (MathF.Abs(dy) < 7f) return ReceiverRange.Inside;
            if (dy >= 7f) return ReceiverRange.Above;
            if (dy <= -7f) return ReceiverRange.Below;
            return ReceiverRange.Outside; // An unordered height cannot acquire the link.
        }

        internal int? BasinHandoffSeconds =>
            OpeningPhase == CanyonOpeningPhase.Basin && CurrentWave == 1 && _waveTransitionTimer > 0f && !PlayerDefeated
                ? (int)MathF.Ceiling(_waveTransitionTimer) : null;

        internal int? TempleHandoffSeconds =>
            OpeningPhase == CanyonOpeningPhase.Basin && CurrentWave == 2 && _waveTransitionTimer > 0f && !PlayerDefeated
                ? (int)MathF.Ceiling(_waveTransitionTimer) : null;

        // The incoming wing counts before its first visible frame.
        internal int GateScoutsRemaining => AliveEnemyCount + (_gateWingPending ? 1 : 0);

        internal bool WardenChargeActive => CurrentWave >= 3 && _bossTelegraphActive && _bossTelegraphTimer > 0f;
        internal string CompactWardenChargeCopy => UsesChineseMissionText
            ? (_bossTelegraphEnraged ? $"{_bossTelegraphTimer:0.0} 秒内闪避" : $"{_bossTelegraphTimer:0.0} 秒内找掩体")
            : _bossTelegraphEnraged
            ? $"WARDEN: EVADE {_bossTelegraphTimer:0.0}s"
            : $"WARDEN: COVER {_bossTelegraphTimer:0.0}s";

        // Compact displays still need to distinguish reaching the receiver
        // from staying inside it while the final transmission is in progress.
        internal string CompactTransmissionCopy => _transmitCharge > 0f
            ? MissionLine($"SENDING {TransmissionPercent:0}%", $"发送中 {TransmissionPercent:0}%")
            : _transmissionInterrupted ? MissionLine("LINK LOST: RETURN", "传输中断 · 返回光柱")
            : MissionLine("REACH BLUE UPLINK", "前往蓝色光柱");
        // Leave 100% to the completed run; rounding a near-full hold is not delivery.
        private float TransmissionPercent => MathF.Min(99f, 100f * _transmitCharge / TransmissionHold);

        internal static bool UsesChineseMissionText =>
            Terraria.Localization.Language.ActiveCulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        internal static string MissionLine(string en, string zh) => UsesChineseMissionText ? zh : en;

        public string ObjectiveText
        {
            get
            {
                if (RunCompleted)
                    return "SANCTUARY LIBERATED! Tap [RESET] or Press R to replay";
                if (PlayerDefeated)
                    return "AETHER SUIT CRITICAL — Auto-respawning...";
                switch (OpeningPhase)
                {
                    case CanyonOpeningPhase.Approach: return MissionLine("LAST SIGNAL  |  Reach the two gate lights", "最后的信号 · 前往两盏门灯之间");
                    case CanyonOpeningPhase.Warning: return MissionLine("AMBUSH  |  Scouts on both banks. Find cover", "遭遇伏击 · 两翼有敌，寻找石掩体");
                    case CanyonOpeningPhase.Skirmish: return $"SIGNAL GATE  |  Clear the scouts ({GateScoutsRemaining} left)";
                    case CanyonOpeningPhase.Relay: return MissionLine("LAST SIGNAL  |  Shoot the amber jammer core", "最后的信号 · 击碎琥珀色干扰核心");
                    case CanyonOpeningPhase.Advance: return MissionLine("LINK RESTORED  |  Follow the signal into the basin", "通讯恢复 · 沿信号进入盆地");
                }
                if (AtTransmissionStage)
                    return _transmitCharge > 0f
                        ? MissionLine($"UPLINK  |  Sending {TransmissionPercent:0}%", $"神庙上行 · 发送中 {TransmissionPercent:0}%")
                        : _transmissionInterrupted
                            ? MissionLine("LINK LOST  |  Stay within 7 m of the blue uplink", "传输中断 · 回到蓝色光柱 7 米内并停留")
                            : MissionLine("LAST SIGNAL  |  Hold within 7 m of the blue uplink", "最后的信号 · 在蓝色光柱 7 米内停留");
                if (_bossDefeatTimer > 0f)
                    return MissionLine("TEMPLE CLEAR  |  Uplink coming online", "神庙肃清 · 上行链路正在启动");
                if (_waveTransitionTimer > 0f)
                {
                    int seconds = (int)MathF.Ceiling(_waveTransitionTimer);
                    if (UsesChineseMissionText)
                        return CurrentWave == 1 ? $"盆地肃清 · 北坡下一波将在 {seconds} 秒后开始"
                            : $"北坡肃清 · 神庙战斗将在 {seconds} 秒后开始";
                    return CurrentWave == 1
                        ? $"BASIN CLEAR  |  North Ramp wave in {seconds}s"
                        : $"RAMP CLEAR  |  Temple wave in {seconds}s";
                }
                if (WardenChargeActive)
                {
                    if (UsesChineseMissionText)
                        return _bossTelegraphEnraged ? $"守卫过载 · {_bossTelegraphTimer:0.0} 秒后释放弹幕，立即闪避"
                            : $"守卫蓄力 · {_bossTelegraphTimer:0.0} 秒后齐射，快找掩体";
                    return _bossTelegraphEnraged ? $"WARNING: WARDEN OVERDRIVE BARRAGE ({_bossTelegraphTimer:0.0}s) — Evade!" : $"WARNING: WARDEN TWILIGHT VOLLEY ({_bossTelegraphTimer:0.0}s) — Take Cover!";
                }

                return CurrentWave switch
                {
                    1 => MissionLine($"HOLD THE LINK  |  Basin contacts: {AliveEnemyCount}", $"守住链路 · 盆地剩余 {AliveEnemyCount} 个目标"),
                    2 => MissionLine($"BREAK THE BLOCKADE  |  Ramp contacts: {AliveEnemyCount}", $"突破封锁 · 北坡剩余 {AliveEnemyCount} 个目标"),
                    _ => TryGetBossStatus(out _, out _)
                        ? MissionLine($"SILENCE THE WARDEN  |  Temple contacts: {AliveEnemyCount}", $"击破守卫 · 神庙剩余 {AliveEnemyCount} 个目标")
                        : UsesChineseMissionText ? $"守卫已倒 · 清除剩余 {AliveEnemyCount} 名护卫"
                            : $"WARDEN DOWN  |  Temple escorts: {AliveEnemyCount} left"
                };
            }
        }

        public bool TryGetBossStatus(out float health, out float maxHealth)
        {
            for (int i = 0; i < _enemies.Count; i++)
            {
                SentinelEnemy e = _enemies[i];
                if (e.Alive && e.Kind == EnemyKind.SanctuaryWardenBoss)
                {
                    health = e.Health;
                    maxHealth = e.MaxHealth;
                    return true;
                }
            }

            health = 0f;
            maxHealth = 1f;
            return false;
        }

        public Vector3 GetPrimaryWaypointTarget(Vector3 playerPos)
        {
            if (OpeningPhase == CanyonOpeningPhase.Approach || OpeningPhase == CanyonOpeningPhase.Warning)
                return new Vector3(0f, 8f, CanyonApproach.TriggerZ - 1.6f);
            // Once the last escort falls the blue receiver beam is already
            // forming. Keep its bearing through the outro, not the dais center.
            // Acquiring/sending still waits for AtTransmissionStage.
            if (_bossDefeatTriggered && !RunCompleted) return Receiver;
            if (OpeningPhase == CanyonOpeningPhase.Relay) return RelayPosition;
            if (OpeningPhase == CanyonOpeningPhase.Advance)
                return new Vector3(0f, 6f, CanyonApproach.AdvanceZ - 2f);
            // The lead can be cleared while its wing is still approaching.
            if (_gateWingPending && AliveEnemyCount == 0)
                return new Vector3(CanyonApproach.SecondScout.X,
                    CanyonTerrain.SampleRenderedHeight(CanyonApproach.SecondScout.X, CanyonApproach.SecondScout.Y) + 2.88f,
                    CanyonApproach.SecondScout.Y);
            if (_waveTransitionTimer > 0f && CurrentWave == 1)
            {
                // In the lull, lead to the north-shore arch before the upper ramp,
                // matching the arch and the canyon axis built by CanyonPropsBuilder.
                const float archZ = -32f, upperRampZ = -53f;
                // Hand off just before the arch. Waiting until after it briefly
                // hides or reverses the bearing for a player moving north.
                float z = playerPos.Z > archZ + 1.5f ? archZ : upperRampZ;
                float x = MathF.Sin(z * 0.028f) * 14f;
                return new Vector3(x, CanyonTerrain.SampleRenderedHeight(x, z), z);
            }
            return FindClosestLiveEnemy(playerPos)?.Position
                ?? new Vector3(CanyonPropsBuilder.TempleCenterXZ.X, 18f, CanyonPropsBuilder.TempleCenterXZ.Z);
        }

        // Render-only guide: keep the same target and bearing even when its center
        // is hidden. Never inherit the last obstruction flag from a different enemy.
        public Vector3 GetHudWaypointTarget(Vector3 playerPos, out CanyonWaypointSightline sightline)
        {
            sightline = CanyonWaypointSightline.Unchecked;
            // During the Warden's announced charge the compass should identify
            // its source, not an unrelated, nearer temple escort.
            if (CurrentWave == 3 && _bossTelegraphActive && _bossTelegraphTimer > 0f && !PlayerDefeated)
                return _bossTelegraphOrigin;
            if (HasLakeBasinWaypoint)
            {
                SentinelEnemy current = FindClosestLiveEnemy(playerPos);
                if (current != null)
                {
                    if (current == _hudSightlineEnemy)
                        sightline = _hudSightline;
                    return current.Position;
                }
            }
            return GetPrimaryWaypointTarget(playerPos);
        }

        private bool HasLakeBasinWaypoint =>
            OpeningPhase == CanyonOpeningPhase.Basin && CurrentWave == 1
            && AliveEnemyCount > 0 && !RunCompleted && !PlayerDefeated;

        private SentinelEnemy FindClosestLiveEnemy(Vector3 playerPos)
        {
            float bestDistSq = float.MaxValue;
            SentinelEnemy best = null;
            for (int i = 0; i < _enemies.Count; i++)
            {
                SentinelEnemy e = _enemies[i];
                if (!e.Alive)
                    continue;

                float dSq = Vector3.DistanceSquared(playerPos, e.Position);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    best = e;
                }
            }

            return best;
        }

        private void UpdateHudSightline(float dt, Vector3 playerPos, Vector3 eye, CanyonPropsBuilder props)
        {
            // The HUD shows the cue only during Lake Basin, not the Ramp or Temple waves.
            if (!HasLakeBasinWaypoint)
            {
                ClearHudSightline();
                return;
            }

            // At most one line test per interval, even after a hitch. Any number of
            // HUD draws uses this sample without doing terrain or prop work again.
            _hudSightlineWait -= dt;
            if (_hudSightlineWait > 0.00001f) return;
            _hudSightlineWait = HudSightlineInterval;

            SentinelEnemy tracked = FindClosestLiveEnemy(playerPos);
            CanyonWaypointSightline next = CanyonWaypointSightline.Unchecked;
            if (tracked != null)
            {
                Vector3 delta = tracked.Position - eye;
                float distanceSq = delta.LengthSquared();
                if (distanceSq > 0.5f * 0.5f && distanceSq <= HudSightlineRange * HudSightlineRange)
                {
                    float distance = MathF.Sqrt(distanceSq);
                    Vector3 direction = delta / distance;
                    float span = distance - 0.35f; // Don't classify the target's own contact as cover.
                    bool blocked = (props != null && props.RaycastSolids(eye, direction, span, out _))
                        || CanyonTerrain.RaycastTerrain(eye, direction, span, out _);
                    if (blocked)
                        next = CanyonWaypointSightline.Blocked;
                    else if (props != null)
                        next = CanyonWaypointSightline.Clear;
                }
            }

            // One noisy sample at a rock edge won't flash the same known marker.
            // Unknown samples and target swaps invalidate old claims immediately.
            if (tracked != _hudSightlineEnemy || next == CanyonWaypointSightline.Unchecked
                || _hudSightline == CanyonWaypointSightline.Unchecked || next == _hudSightline
                || next == _hudSightlinePending)
            {
                CanyonWaypointSightline previous = _hudSightline;
                bool sameTarget = tracked != null && tracked == _hudSightlineEnemy;
                _hudSightlineEnemy = tracked;
                _hudSightline = next;
                _hudSightlinePending = CanyonWaypointSightline.Unchecked;
                if (TraceHudSightline && sameTarget && next != previous
                    && next != CanyonWaypointSightline.Unchecked && previous != CanyonWaypointSightline.Unchecked)
                {
                    // Print only a committed transition for the same tracked target.
                    // Sample acquisition, swaps and drawing never count as evidence.
                    string direction = next == CanyonWaypointSightline.Clear ? "blocked -> clear" : "clear -> blocked";
                    global::AetherfallFPS.AetherfallFPS.LogDiag(FormattableString.Invariant(
                        $"Canyon sightline: {direction} wave=1 x={playerPos.X:F2} z={playerPos.Z:F2}"));
                }
            }
            else
            {
                _hudSightlinePending = next;
            }
        }

        private void ClearHudSightline()
        {
            _hudSightlineWait = 0f;
            _hudSightlineEnemy = null;
            _hudSightline = _hudSightlinePending = CanyonWaypointSightline.Unchecked;
        }

        public void Build(GraphicsDevice gd)
        {
            Dispose();

            _litUnitEffect = AetherfallRendererAssets.CreateLitWorldEffect(gd, null, textured: false);
            _weaponEffect = AetherfallRendererAssets.CreateLitWorldEffect(gd, null, textured: false);
            _weaponEffect.FogEnabled = false;
            _weaponEffect.PreferPerPixelLighting = true;
            _weaponEffect.AmbientLightColor = new Vector3(0.46f, 0.42f, 0.48f);
            _weaponEffect.SpecularColor = new Vector3(0.46f, 0.43f, 0.38f);
            _weaponEffect.SpecularPower = 28f;
            _unlitFxEffect = new BasicEffect(gd)
            {
                VertexColorEnabled = true,
                TextureEnabled = false,
                LightingEnabled = false,
                FogEnabled = false
            };
            _scoutLightEffect = AetherfallRendererAssets.CreateLitWorldEffect(gd, null, textured: false);
            _scoutLightEffect.LightingEnabled = false;

            _weaponMesh = BuildWeaponViewmodelMesh(gd);
            _muzzleFlash = new CanyonMuzzleFlash(gd);
            _powerCellMesh = BuildPowerCellMesh(gd);
            _supportArmMesh = BuildSupportArmMesh(gd);
            (_scoutMesh, _scoutLights) = CanyonScoutModel.Build(gd);
            _heavyMesh = BuildSentinelMesh(gd, 1.45f, new Color(112, 82, 92), new Color(255, 188, 74));
            _bossMesh = BuildBossMesh(gd);
            var shaft = new MeshBuilder();
            // The beam expands into a translucent air column above the receiver.
            for (int i = 0; i < 16; i++)
            {
                float a = MathHelper.TwoPi * i / 16, b = MathHelper.TwoPi * (i + 1) / 16;
                Vector3 v = new(MathF.Cos(a), 0f, MathF.Sin(a));
                Vector3 w = new(MathF.Cos(b), 0f, MathF.Sin(b));
                Color foot = new(80, 235, 248, 140), mid = new(118, 210, 245, 45), top = new(75, 166, 224, 0);
                shaft.AddQuad(v * 0.75f, w * 0.75f, w * 1.35f + Vector3.Up * 5f, v * 1.35f + Vector3.Up * 5f,
                    v, foot, foot, mid, mid, Vector2.Zero, Vector2.Zero, Vector2.Zero, Vector2.Zero);
                shaft.AddQuad(v * 1.35f + Vector3.Up * 5f, w * 1.35f + Vector3.Up * 5f,
                    w * 2.8f + Vector3.Up * 25f, v * 2.8f + Vector3.Up * 25f, v, mid, mid, top, top,
                    Vector2.Zero, Vector2.Zero, Vector2.Zero, Vector2.Zero);
            }
            _signalBeam = shaft.BuildGpuMesh(gd);
            _orbMesh = BuildOrbMesh(gd);
            var frame = new MeshBuilder();
            var graphite = new Color(42, 48, 60);
            var brass = new Color(188, 133, 71);
            for (int arm = 0; arm < 3; arm++)
            {
                float a = MathHelper.TwoPi * arm / 3f;
                var center = new Vector3(MathF.Cos(a) * 0.86f, 0f, MathF.Sin(a) * 0.86f);
                frame.AddBox(center, new Vector3(0.22f, 1.04f, 0.23f), -a, graphite, brass);
                frame.AddBox(center * 0.76f + Vector3.Up * 0.53f, new Vector3(0.60f, 0.12f, 0.20f), -a, graphite, brass);
            }
            _relayFrame = frame.BuildGpuMesh(gd);
            var core = new MeshBuilder();
            core.AddOctahedron(Vector3.Zero, RelayRadius, RelayRadius * 1.12f,
                new Color(255, 104, 31), new Color(255, 224, 143));
            _relayCore = core.BuildGpuMesh(gd);
            _impactFx = new CanyonImpactFx(gd);

            ResetEncounter();
        }

        public void ResetEncounter()
        {
            _enemies.Clear();
            _enemyOrbs.Clear();
            _tracers.Clear();
            _scoutShots.Clear();
            _impactFx?.Clear();
            SurfaceImpactCount = 0;
            TargetImpactCount = 0;

            PlayerHealth = MaxHealth;
            PlayerShield = MaxShield;
            CurrentAmmo = MagazineSize;
            IsReloading = false;
            ReloadProgress = 0f;
            _reloadTimer = 0f;
            _fireCooldown = 0f;
            _shieldRegenDelay = 0f;
            _waveTransitionTimer = 0f;
            _openingCountdown = 0f;
            _gateWingPending = false;
            _relayEntry = 0f;
            OpeningPhase = CanyonOpeningPhase.Approach;
            _bossTelegraphActive = false;
            _bossTelegraphTimer = 0f;
            _bossTelegraphDuration = 0.70f;
            _bossTelegraphEnraged = false;
            _bossEnraged = false;
            _bossDefeatTriggered = false;
            _transmitCharge = 0f;
            _transmissionInterrupted = false;
            _bossDefeatTimer = 0f;
            _bossTelegraphOrigin = Vector3.Zero;
            _bossLockedAimPos = Vector3.Zero;
            _bossDefeatPos = new Vector3(CanyonPropsBuilder.TempleCenterXZ.X, 18f, CanyonPropsBuilder.TempleCenterXZ.Z);

            ClearHudSightline();
            CurrentWave = 1;

            TotalKills = 0;
            RunCompleted = false;
            PlayerDefeated = false;
            HitMarkerTimer = 0f;
            DamageFlashTimer = 0f;
            DamageBearing = Vector3.Zero;
            WeaponRecoil = 0f;
            MuzzleFlashTimer = 0f;

            RecountAliveEnemies();
        }

        private void SpawnWave(int wave)
        {
            _enemies.Clear();

            if (wave == 1)
            {
                // Wave 1: 4 Valley Scouts patrolling between the overlook and central lake
                AddEnemy(EnemyKind.ScoutSentinel, -10f, 34f, 4.0f, 1f);
                AddEnemy(EnemyKind.ScoutSentinel, 12f, 26f, 4.5f, -1f);
                AddEnemy(EnemyKind.ScoutSentinel, -14f, 4f, 4.8f, 1f);
                AddEnemy(EnemyKind.ScoutSentinel, 11f, -8f, 4.4f, -1f);
            }
            else if (wave == 2)
            {
                // Wave 2: Ramp Guardians + Heavy Construct defending the northern ascent
                AddEnemy(EnemyKind.ScoutSentinel, -12f, -34f, 4.2f, 1f);
                AddEnemy(EnemyKind.ScoutSentinel, 13f, -38f, 4.4f, -1f);
                AddEnemy(EnemyKind.HeavyGuardian, 0f, -54f, 4.8f, 1f);
                AddEnemy(EnemyKind.ScoutSentinel, -9f, -64f, 4.5f, -1f);
                AddEnemy(EnemyKind.ScoutSentinel, 10f, -66f, 4.5f, 1f);
            }
            else
            {
                // Wave 3: Sanctuary Warden Boss + 3 escorts at the Northern Temple Arena
                AddEnemy(EnemyKind.SanctuaryWardenBoss, 0f, -92f, 6.2f, 1f);
                AddEnemy(EnemyKind.ScoutSentinel, -11f, -82f, 4.6f, 1f);
                AddEnemy(EnemyKind.ScoutSentinel, 11f, -82f, 4.6f, -1f);
                AddEnemy(EnemyKind.HeavyGuardian, 0f, -102f, 5.0f, -1f);
            }

            RecountAliveEnemies();
            LogEncounterMilestone("wave-started");
        }

        private SentinelEnemy AddEnemy(EnemyKind kind, float x, float z, float hoverHeight, float strafeSign)
        {
            float ground = MathF.Max(CanyonTerrain.SampleHeight(x, z), CanyonTerrain.WaterLevel);
            Vector3 home = new(x, ground + hoverHeight, z);

            float maxHp = kind switch
            {
                EnemyKind.ScoutSentinel => 60f,
                EnemyKind.HeavyGuardian => 130f,
                _ => 420f
            };

            float radius = kind switch
            {
                EnemyKind.ScoutSentinel => 1.25f,
                EnemyKind.HeavyGuardian => 1.75f,
                _ => 2.65f
            };

            var enemy = new SentinelEnemy
            {
                Kind = kind,
                Position = home,
                HomePosition = home,
                Velocity = Vector3.Zero,
                Yaw = 0f,
                Health = maxHp,
                MaxHealth = maxHp,
                HitRadius = radius,
                FireCooldown = 1.6f + (_enemies.Count * 0.45f),
                HitFlashTimer = 0f,
                StrafeSign = strafeSign,
                HoverPhase = _enemies.Count * 1.3f,
                Alive = true
            };
            _enemies.Add(enemy);
            return enemy;
        }

        private void AddGateScout(Vector2 pad, float altitude, float side, float duration)
        {
            SentinelEnemy scout = AddEnemy(EnemyKind.ScoutSentinel, pad.X, pad.Y, altitude, side);
            scout.EntryOffset = new Vector3(side * 4.0f, 1.8f, -7.3f);
            scout.EntryDuration = duration;
            scout.EntryRemaining = duration;
            scout.EntryHover = altitude;
            scout.Position += scout.EntryOffset;
            scout.Position.Y = MathF.Max(scout.Position.Y,
                CanyonTerrain.SampleRenderedHeight(scout.Position.X, scout.Position.Z) + 1.30f);
            scout.FireCooldown = 0.95f;
        }

        public bool Update(
            float dt,
            FpsCamera camera,
            Vector3 playerFeetPos,
            float horizontalSpeed,
            bool isGrounded,
            Vector2 lookDelta,
            bool fireJustPressed,
            bool fireHeld,
            bool reloadRequested,
            CanyonPropsBuilder props,
            out bool firedShotThisFrame)
        {
            firedShotThisFrame = false;
            dt = Math.Clamp(dt, 0f, 0.1f);
            _impactFx?.Update(dt);

            if (HitMarkerTimer > 0f) HitMarkerTimer = MathF.Max(0f, HitMarkerTimer - dt);
            if (DamageFlashTimer > 0f) DamageFlashTimer = MathF.Max(0f, DamageFlashTimer - dt);
            if (MuzzleFlashTimer > 0f) MuzzleFlashTimer = MathF.Max(0f, MuzzleFlashTimer - dt);
            if (_fireCooldown > 0f) _fireCooldown = MathF.Max(0f, _fireCooldown - dt);

            WeaponRecoil = MathHelper.Lerp(WeaponRecoil, 0f, 1f - MathF.Exp(-14f * dt));
            _weaponLookLag = Vector2.Lerp(
                _weaponLookLag,
                new Vector2(Math.Clamp(lookDelta.X * 1.4f, -0.055f, 0.055f), Math.Clamp(lookDelta.Y * 1.4f, -0.045f, 0.045f)),
                1f - MathF.Exp(-12f * dt));

            if (isGrounded && horizontalSpeed > 0.25f)
                _weaponSwayTime += dt * Math.Clamp(horizontalSpeed * 1.15f, 3f, 9f);
            else
                _weaponSwayTime += dt * 1.2f;

            // Regenerate Aether Shield after 3.2 seconds out of damage
            if (!PlayerDefeated)
            {
                if (_shieldRegenDelay > 0f)
                {
                    _shieldRegenDelay = MathF.Max(0f, _shieldRegenDelay - dt);
                }
                else if (PlayerShield < MaxShield)
                {
                    PlayerShield = MathF.Min(MaxShield, PlayerShield + 14f * dt);
                }
            }

            CanyonOpeningPhase phaseBeforeFire = OpeningPhase;
            // Reload handling
            if (IsReloading)
            {
                _reloadTimer -= dt;
                ReloadProgress = Math.Clamp(1f - (_reloadTimer / 1.15f), 0f, 1f);
                if (_reloadTimer <= 0f)
                {
                    IsReloading = false;
                    ReloadProgress = 0f;
                    CurrentAmmo = MagazineSize;
                }
            }
            else if (reloadRequested && CurrentAmmo < MagazineSize)
            {
                StartReload();
            }

            // After the last escort falls, the sanctuary outro and victory card own the beat.
            // The winning shot occurs before this flag is set; ResetEncounter clears it for replay.
            if (!PlayerDefeated && !_bossDefeatTriggered && !IsReloading && _fireCooldown <= 0f && (fireJustPressed || fireHeld))
            {
                if (CurrentAmmo > 0)
                {
                    FirePlayerShot(camera, props);
                    firedShotThisFrame = true;
                }
                else
                {
                    StartReload();
                }
            }

            // The signal gate is paced by where the player goes. The basin
            // waves retain their own progression after the opening is clear.
            if (!RunCompleted && !PlayerDefeated)
            {
                RecountAliveEnemies();
                if (OpeningPhase != CanyonOpeningPhase.Basin)
                {
                    if (OpeningPhase == phaseBeforeFire) UpdateOpening(dt, playerFeetPos);
                }
                else if (AliveEnemyCount == 0)
                {
                    if (CurrentWave < 3)
                    {
                        if (_waveTransitionTimer <= 0f)
                        {
                            _waveTransitionTimer = WaveClearDelay;
                            // A clearly announced breather, matching the post-gate clear.
                            // Lingering bolts from the defeated wave must not hit a player here.
                            _enemyOrbs.Clear();
                            LogEncounterMilestone("wave-cleared");
                        }
                        else
                        {
                            _waveTransitionTimer = MathF.Max(0f, _waveTransitionTimer - dt);
                            if (_waveTransitionTimer <= 0f)
                            {
                                CurrentWave++;
                                SpawnWave(CurrentWave);
                            }
                        }
                    }
                    else if (!_bossDefeatTriggered)
                    {
                        _bossDefeatTriggered = true;
                        _bossDefeatTimer = SanctuaryOutroDuration;
                        _bossTelegraphActive = false;
                        _bossTelegraphTimer = 0f;
                        _bossTelegraphEnraged = false;
                        _bossEnraged = false;
                        _enemyOrbs.Clear();
                        HitMarkerKill = true;
                        HitMarkerTimer = MathF.Max(HitMarkerTimer, 0.55f);
                        WeaponRecoil = MathF.Max(WeaponRecoil, 0.22f);
                        LogEncounterMilestone("temple-cleared");
                    }
                    else
                    {
                        _bossDefeatTimer = MathF.Max(0f, _bossDefeatTimer - dt);
                        PlayerShield = MathF.Min(MaxShield, PlayerShield + 55f * dt);
                        PlayerHealth = MathF.Min(MaxHealth, PlayerHealth + 25f * dt);
                        if (_bossDefeatTimer <= 0f)
                        {
                            bool inRange = GetReceiverRange(playerFeetPos) == ReceiverRange.Inside;
                            // Ignore a one-frame graze of the cylinder. Once a meaningful
                            // hold is lost, distinguish the return trip from the first approach.
                            if (!inRange && HasCommittedReceiverHold) _transmissionInterrupted = true;
                            _transmitCharge = inRange ? MathF.Min(TransmissionHold, _transmitCharge + dt) : 0f;
                        }
                        if (_transmitCharge >= TransmissionHold)
                        {
                            LogEncounterMilestone("uplink-transmitted");
                            RunCompleted = true;
                            LogEncounterMilestone("victory-completed");
                        }
                    }
                }
            }

            UpdateEnemies(dt, camera.Position, props);
            UpdateEnemyProjectiles(dt, camera.Position, playerFeetPos, props);
            UpdateTracers(dt);
            UpdateHudSightline(dt, playerFeetPos, camera.Position, props);

            return PlayerDefeated;
        }

        private void UpdateOpening(float dt, Vector3 feet)
        {
            switch (OpeningPhase)
            {
                case CanyonOpeningPhase.Approach when feet.Z <= CanyonApproach.TriggerZ:
                    OpeningPhase = CanyonOpeningPhase.Warning;
                    _openingCountdown = CanyonApproach.WarningSeconds;
                    break;
                case CanyonOpeningPhase.Warning:
                    _openingCountdown -= dt;
                    if (_openingCountdown <= 0f)
                    {
                        AddGateScout(CanyonApproach.FirstScout, 2.45f, -1f, 0.84f);
                        // The second silhouette answers from the opposite side, rather
                        // than both scouts crossing the gate on the same beat.
                        _gateWingPending = true;
                        _openingCountdown += ScoutEntrySpacing;
                        OpeningPhase = CanyonOpeningPhase.Skirmish;
                        RecountAliveEnemies();
                    }
                    break;
                case CanyonOpeningPhase.Skirmish when _gateWingPending:
                    _openingCountdown -= dt;
                    if (_openingCountdown <= 0f)
                    {
                        _gateWingPending = false;
                        AddGateScout(CanyonApproach.SecondScout, 2.88f, 1f, 1.22f);
                        RecountAliveEnemies();
                    }
                    break;
                case CanyonOpeningPhase.Skirmish when AliveEnemyCount == 0:
                    OpeningPhase = CanyonOpeningPhase.Relay;
                    _relayEntry = 1f;
                    _enemyOrbs.Clear();
                    LogEncounterMilestone("jammer-exposed");
                    break;
                case CanyonOpeningPhase.Relay:
                    _relayEntry = MathF.Max(0f, _relayEntry - dt / 0.85f);
                    break;
                case CanyonOpeningPhase.Advance when feet.Z <= CanyonApproach.AdvanceZ:
                    OpeningPhase = CanyonOpeningPhase.Basin;
                    SpawnWave(1);
                    break;
            }
        }

        private void StartReload()
        {
            IsReloading = true;
            _reloadTimer = 1.15f;
            ReloadProgress = 0f;
        }

        private void FirePlayerShot(FpsCamera camera, CanyonPropsBuilder props)
        {
            CurrentAmmo--;
            _fireCooldown = 0.145f;
            WeaponRecoil = MathF.Min(1f, WeaponRecoil + 0.55f);
            MuzzleFlashTimer = 0.055f;

            if (CurrentAmmo == 0)
                StartReload();

            Vector3 rayOrigin = camera.Position;
            Vector3 rayDir = Vector3.Normalize(camera.Forward);
            const float maxRange = 170f;

            float worldHitDist = maxRange;
            bool solidImpact = false;
            if (CanyonTerrain.RaycastTerrain(rayOrigin, rayDir, maxRange, out float terrainHit))
                worldHitDist = MathF.Min(worldHitDist, terrainHit);
            if (props != null && props.RaycastSolids(rayOrigin, rayDir, worldHitDist, out float propHit))
            {
                worldHitDist = MathF.Min(worldHitDist, propHit);
                solidImpact = true;
            }

            SentinelEnemy hitEnemy = null;
            float bestEnemyDist = worldHitDist;

            for (int i = 0; i < _enemies.Count; i++)
            {
                SentinelEnemy e = _enemies[i];
                if (!e.Alive)
                    continue;

                if (RaySphereIntersect(rayOrigin, rayDir, e.Position, e.HitRadius * 1.12f, out float hitDist) &&
                    hitDist > 0.25f && hitDist < bestEnemyDist)
                {
                    bestEnemyDist = hitDist;
                    hitEnemy = e;
                }
            }

            bool hitRelay = false;
            if (OpeningPhase == CanyonOpeningPhase.Relay &&
                RaySphereIntersect(rayOrigin, rayDir, RelayPosition, RelayRadius, out float relayDistance) &&
                relayDistance < bestEnemyDist)
            {
                hitRelay = true;
                bestEnemyDist = relayDistance;
            }
            Vector3 impactPoint = rayOrigin + rayDir * bestEnemyDist;

            // Compute visual barrel muzzle start in world space
            Vector3 camRight = Vector3.Normalize(Vector3.Cross(rayDir, Vector3.Up));
            if (camRight.LengthSquared() < 1e-4f)
                camRight = camera.FlatRight;
            Vector3 camUp = Vector3.Normalize(Vector3.Cross(camRight, rayDir));
            Vector3 muzzleWorld = rayOrigin + camRight * 0.24f - camUp * 0.18f + rayDir * 0.85f;

            bool hitTarget = false;
            if (hitRelay)
            {
                hitTarget = true;
                // The amber core uses metal impact particles and the target impact sound.
                // It remains a mission device, not an enemy kill.
                TargetImpactCount++;
                HitMarkerKill = false;
                HitMarkerTimer = 0.23f;
                _impactFx?.Spawn(impactPoint, -rayDir, metal: true, heavy: true);
                OpeningPhase = CanyonOpeningPhase.Advance;
                LogEncounterMilestone("jammer-destroyed");
            }
            else if (hitEnemy != null)
            {
                hitTarget = true;
                TargetImpactCount++;
                float damage = 24f;
                hitEnemy.Health -= damage;
                hitEnemy.HitFlashTimer = 0.14f;
                _impactFx?.Spawn(impactPoint, Vector3.Normalize(impactPoint - hitEnemy.Position),
                    metal: true, heavy: hitEnemy.Health <= 0f);

                if (hitEnemy.Health <= 0f)
                {
                    hitEnemy.Alive = false;
                    if (hitEnemy.Kind == EnemyKind.SanctuaryWardenBoss)
                        _bossDefeatPos = hitEnemy.Position;
                    TotalKills++;
                    HitMarkerKill = true;
                    HitMarkerTimer = 0.24f;
                    // Reward a small shield siphon on elimination
                    PlayerShield = MathF.Min(MaxShield, PlayerShield + 10f);
                }
                else
                {
                    HitMarkerKill = false;
                    HitMarkerTimer = 0.15f;
                }
            }
            else if (worldHitDist < maxRange)
            {
                SurfaceImpactCount++;
                Vector3 normal = solidImpact ? -rayDir : CanyonTerrain.SampleNormal(impactPoint.X, impactPoint.Z);
                _impactFx?.Spawn(impactPoint, normal, metal: false);
            }

            _tracers.Add(new ShotTracer
            {
                Start = muzzleWorld,
                End = impactPoint,
                Life = 0.11f,
                MaxLife = 0.11f,
                HitEnemy = hitTarget
            });
        }

        private void UpdateEnemies(float dt, Vector3 playerEyePos, CanyonPropsBuilder props)
        {
            _scoutShots.Clear();
            bool bossAlive = false;
            _bossEnraged = false;
            for (int i = 0; i < _enemies.Count; i++)
            {
                SentinelEnemy e = _enemies[i];
                if (!e.Alive)
                    continue;

                if (e.HitFlashTimer > 0f)
                    e.HitFlashTimer = MathF.Max(0f, e.HitFlashTimer - dt);

                bool isBoss = e.Kind == EnemyKind.SanctuaryWardenBoss;
                bool isScout = e.Kind == EnemyKind.ScoutSentinel;
                e.ShotCharge = 0f;
                e.ShotFlash = MathF.Max(0f, e.ShotFlash - dt);
                if (isBoss)
                    bossAlive = true;
                bool bossEnraged = isBoss && e.MaxHealth > 0f && e.Health <= e.MaxHealth * 0.5f;
                if (bossEnraged)
                    _bossEnraged = true;
                float telegraphCharge = 0f;
                e.HoverPhase += dt * (isBoss ? (bossEnraged ? 2.4f : 1.5f) : 2.3f);

                Vector3 toPlayer = playerEyePos - e.Position;
                float dist = toPlayer.Length();
                Vector3 flatToPlayer = new(toPlayer.X, 0f, toPlayer.Z);
                float flatDist = flatToPlayer.Length();
                Vector3 dirFlat = flatDist > 0.01f ? flatToPlayer / flatDist : Vector3.Forward;
                e.Yaw = MathF.Atan2(dirFlat.X, dirFlat.Z);

                if (e.EntryRemaining > 0f)
                {
                    e.EntryRemaining = MathF.Max(0f, e.EntryRemaining - dt);
                    float phase = 1f - e.EntryRemaining / e.EntryDuration;
                    float ease = phase * phase * (3f - 2f * phase);
                    e.Position = e.HomePosition + e.EntryOffset * (1f - ease);
                    e.Position.Y = MathF.Max(e.Position.Y + MathF.Sin(MathF.PI * phase) * 0.70f,
                        CanyonTerrain.SampleRenderedHeight(e.Position.X, e.Position.Z) + 1.30f);
                    e.Bank = e.StrafeSign * MathF.Sin(MathF.PI * phase) * 0.36f;
                    continue;
                }

                float aggroRange = e.Kind == EnemyKind.SanctuaryWardenBoss ? 92f : 72f;
                float preferredRange = e.Kind switch
                {
                    EnemyKind.ScoutSentinel => 22f,
                    EnemyKind.HeavyGuardian => 28f,
                    _ => 24f
                };

                Vector3 desiredVel = Vector3.Zero;
                if (dist < aggroRange)
                {
                    Vector3 strafeDir = new Vector3(-dirFlat.Z, 0f, dirFlat.X) * e.StrafeSign;
                    float strafeSpeed = e.Kind == EnemyKind.ScoutSentinel ? 5.2f : 3.2f;
                    desiredVel += strafeDir * strafeSpeed;

                    if (flatDist > preferredRange + 4f)
                        desiredVel += dirFlat * (e.Kind == EnemyKind.ScoutSentinel ? 4.4f : 2.8f);
                    else if (flatDist < preferredRange - 5f)
                        desiredVel -= dirFlat * 3.0f;

                    if (OpeningPhase == CanyonOpeningPhase.Skirmish)
                    {
                        // Keep the scouts in the encounter's sightlines instead
                        // of having them drift down into the basin while strafing.
                        Vector3 home = e.HomePosition - e.Position;
                        home.Y = 0f;
                        desiredVel = home * 0.92f + strafeDir * (MathF.Sin(e.HoverPhase) * 2.1f);
                    }

                    // Keep boss anchored near the Northern Temple Arena
                    if (e.Kind == EnemyKind.SanctuaryWardenBoss)
                    {
                        Vector3 fromHome = e.HomePosition - e.Position;
                        fromHome.Y = 0f;
                        if (fromHome.Length() > 16f)
                            desiredVel += Vector3.Normalize(fromHome) * 4.5f;
                    }

                    // Enemy attack cadence with guaranteed Boss pre-attack telegraph & LOS check
                    if (isBoss)
                    {
                        if (_bossTelegraphActive)
                        {
                            if (PlayerDefeated)
                            {
                                _bossTelegraphActive = false;
                                _bossTelegraphTimer = 0f;
                            }
                            else
                            {
                                _bossTelegraphTimer = MathF.Max(0f, _bossTelegraphTimer - dt);
                                if (_bossTelegraphTimer > 0.25f)
                                    _bossLockedAimPos = playerEyePos;

                                telegraphCharge = _bossTelegraphDuration > 0f
                                    ? Math.Clamp(1f - (_bossTelegraphTimer / _bossTelegraphDuration), 0f, 1f)
                                    : 1f;
                                desiredVel *= 0.18f;

                                if (_bossTelegraphTimer <= 0f)
                                {
                                    _bossTelegraphActive = false;
                                    SpawnEnemyVolley(e, _bossLockedAimPos, _bossTelegraphEnraged);
                                    e.FireCooldown = bossEnraged ? 1.55f : 1.75f;
                                }
                            }
                        }
                        else if (!PlayerDefeated)
                        {
                            e.FireCooldown -= dt;
                            if (e.FireCooldown <= 0f)
                            {
                                if (HasLineOfSight(e.Position, playerEyePos, props))
                                {
                                    _bossTelegraphActive = true;
                                    _bossTelegraphEnraged = bossEnraged;
                                    _bossTelegraphDuration = bossEnraged ? 0.85f : 0.70f;
                                    _bossTelegraphTimer = _bossTelegraphDuration;
                                    _bossLockedAimPos = playerEyePos;
                                    e.FireCooldown = 0f;
                                    desiredVel *= 0.18f;
                                }
                                else
                                {
                                    e.FireCooldown = 0.35f;
                                }
                            }
                        }
                    }
                    else
                    {
                        e.FireCooldown -= dt;
                        float sightCheckTime = isScout ? 0.52f : 0f;
                        if (e.FireCooldown <= sightCheckTime && !PlayerDefeated)
                        {
                            if (HasLineOfSight(e.Position, playerEyePos, props))
                            {
                                if (e.FireCooldown <= 0f)
                                {
                                    SpawnEnemyVolley(e, playerEyePos, false);
                                    e.FireCooldown = isScout ? 2.45f : 2.15f;
                                    if (isScout)
                                    {
                                        e.ShotFlash = 0.09f;
                                        _scoutShots.Add(e.Position);
                                    }
                                }
                                else
                                {
                                    e.ShotCharge = 1f - e.FireCooldown / sightCheckTime;
                                }
                            }
                            else
                            {
                                e.FireCooldown = isScout ? 0.66f : 0.35f;
                            }
                        }
                    }
                }
                else
                {
                    if (isBoss && _bossTelegraphActive)
                    {
                        _bossTelegraphActive = false;
                        _bossTelegraphTimer = 0f;
                        e.FireCooldown = MathF.Max(e.FireCooldown, 0.8f);
                    }

                    // Gentle patrol orbit around home
                    Vector3 backHome = e.HomePosition - e.Position;
                    backHome.Y = 0f;
                    if (backHome.Length() > 4f)
                        desiredVel = Vector3.Normalize(backHome) * 3.0f;
                }

                e.Velocity = Vector3.Lerp(e.Velocity, desiredVel, 1f - MathF.Exp(-4f * dt));
                e.Position += e.Velocity * dt;

                // Keep hover height smoothly above canyon floor & lake surface
                float floorY = MathF.Max(CanyonTerrain.SampleHeight(e.Position.X, e.Position.Z), CanyonTerrain.WaterLevel);
                float baseHover = isBoss ? 5.6f : (e.EntryDuration > 0f ? e.EntryHover : 3.6f);
                float targetY = floorY + baseHover + MathF.Sin(e.HoverPhase) * 0.75f + telegraphCharge * 1.45f;
                e.Position.Y = MathHelper.Lerp(e.Position.Y, targetY, 1f - MathF.Exp(-5f * dt));
                float targetBank = -Vector3.Dot(e.Velocity, new Vector3(dirFlat.Z, 0f, -dirFlat.X)) * 0.055f;
                e.Bank = MathHelper.Lerp(e.Bank, targetBank, 1f - MathF.Exp(-6f * dt));
                if (isBoss && _bossTelegraphActive)
                    _bossTelegraphOrigin = e.Position;
            }

            if (!bossAlive || PlayerDefeated)
            {
                _bossTelegraphActive = false;
                _bossTelegraphTimer = 0f;
                _bossTelegraphEnraged = false;
                _bossEnraged = false;
            }
        }

        private static bool HasLineOfSight(Vector3 from, Vector3 to, CanyonPropsBuilder props)
        {
            Vector3 delta = to - from;
            float dist = delta.Length();
            if (dist < 0.5f)
                return true;

            Vector3 dir = delta / dist;
            float checkDist = MathF.Max(0.1f, dist - 0.35f);
            if (CanyonTerrain.RaycastTerrain(from, dir, checkDist, out _))
                return false;
            if (props != null && props.RaycastSolids(from, dir, checkDist, out _))
                return false;

            return true;
        }

        // Instrumented client only. Slots are stable until the next wave/reset;
        // the outer trace gives phase/wave context. This never mutates the simulation.
        internal string NativeReplayTargets(Vector3 eye, CanyonPropsBuilder props)
        {
            if (OpeningPhase == CanyonOpeningPhase.Relay)
            {
                Vector3 p = RelayPosition;
                return FormattableString.Invariant($"-1,{p.X:F3},{p.Y:F3},{p.Z:F3},1,{(HasLineOfSight(eye, p, props) ? 1 : 0)}");
            }
            var text = new System.Text.StringBuilder(_enemies.Count * 42);
            for (int i = 0; i < _enemies.Count; i++)
            {
                SentinelEnemy e = _enemies[i];
                if (!e.Alive)
                    continue;
                if (text.Length != 0)
                    text.Append(';');
                Vector3 p = e.Position;
                int los = HasLineOfSight(eye, p, props) ? 1 : 0;
                text.Append(FormattableString.Invariant($"{i},{p.X:F3},{p.Y:F3},{p.Z:F3},{e.Health:F3},{los}"));
            }
            return text.ToString();
        }

        private void SpawnEnemyVolley(SentinelEnemy e, Vector3 targetEyePos, bool enragedVolley)
        {
            Vector3 toTarget = (targetEyePos - new Vector3(0f, 0.25f, 0f)) - e.Position;
            Vector3 aimDir = toTarget.LengthSquared() > 1e-4f
                ? Vector3.Normalize(toTarget)
                : new Vector3(MathF.Sin(e.Yaw), 0f, MathF.Cos(e.Yaw));
            bool isBoss = e.Kind == EnemyKind.SanctuaryWardenBoss;
            float orbSpeed = isBoss ? (enragedVolley ? 24.5f : 23f) : 21f;
            float dmg = isBoss ? 15f : 11f;

            AddOrb(e.Position + aimDir * (e.HitRadius + 0.4f), aimDir * orbSpeed, dmg);

            // Boss fires a readable spread fan (3 orbs normal, 5 orbs when enraged)
            if (isBoss)
            {
                Vector3 leftDir = Vector3.TransformNormal(aimDir, Matrix.CreateRotationY(0.19f));
                Vector3 rightDir = Vector3.TransformNormal(aimDir, Matrix.CreateRotationY(-0.19f));
                AddOrb(e.Position + leftDir * (e.HitRadius + 0.4f), leftDir * (orbSpeed * 0.92f), dmg * 0.8f);
                AddOrb(e.Position + rightDir * (e.HitRadius + 0.4f), rightDir * (orbSpeed * 0.92f), dmg * 0.8f);
                if (enragedVolley)
                {
                    Vector3 wideLeft = Vector3.TransformNormal(aimDir, Matrix.CreateRotationY(0.38f));
                    Vector3 wideRight = Vector3.TransformNormal(aimDir, Matrix.CreateRotationY(-0.38f));
                    AddOrb(e.Position + wideLeft * (e.HitRadius + 0.4f), wideLeft * (orbSpeed * 0.85f), dmg * 0.7f);
                    AddOrb(e.Position + wideRight * (e.HitRadius + 0.4f), wideRight * (orbSpeed * 0.85f), dmg * 0.7f);
                }
            }
        }

        private void AddOrb(Vector3 pos, Vector3 vel, float damage)
        {
            if (_enemyOrbs.Count >= 48)
                _enemyOrbs.RemoveAt(0);

            _enemyOrbs.Add(new EnergyProjectile
            {
                Position = pos,
                Velocity = vel,
                Life = 4.5f,
                Damage = damage,
                Active = true
            });
        }

        private void UpdateEnemyProjectiles(float dt, Vector3 playerEyePos, Vector3 playerFeetPos, CanyonPropsBuilder props)
        {
            Vector3 playerBodyCenter = (playerEyePos + playerFeetPos) * 0.5f;

            for (int i = _enemyOrbs.Count - 1; i >= 0; i--)
            {
                EnergyProjectile orb = _enemyOrbs[i];
                orb.Life -= dt;
                if (orb.Life <= 0f)
                {
                    _enemyOrbs.RemoveAt(i);
                    continue;
                }

                Vector3 prevPos = orb.Position;
                Vector3 step = orb.Velocity * dt;
                float stepLen = step.Length();
                orb.Position += step;

                // Terrain collision
                if (orb.Position.Y <= CanyonTerrain.SampleRenderedHeight(orb.Position.X, orb.Position.Z) + 0.25f)
                {
                    _impactFx?.Spawn(orb.Position, Vector3.Up, metal: true);
                    _enemyOrbs.RemoveAt(i);
                    continue;
                }

                // Pillar/boulder collision
                if (props != null && stepLen > 1e-4f &&
                    props.RaycastSolids(prevPos, step / stepLen, stepLen, out float hitDistance))
                {
                    _impactFx?.Spawn(prevPos + step * (hitDistance / stepLen), -step / stepLen, metal: true);
                    _enemyOrbs.RemoveAt(i);
                    continue;
                }

                // Player hit check
                if (!PlayerDefeated && !RunCompleted && _bossDefeatTimer <= 0f && Vector3.DistanceSquared(orb.Position, playerBodyCenter) < 1.25f * 1.25f)
                {
                    Vector3 incoming = new(-orb.Velocity.X, 0f, -orb.Velocity.Z);
                    DamageBearing = incoming.LengthSquared() > 0.0001f ? Vector3.Normalize(incoming) : Vector3.Zero;
                    ApplyPlayerDamage(orb.Damage);
                    _enemyOrbs.RemoveAt(i);
                    continue;
                }

                _enemyOrbs[i] = orb;
            }
        }

        internal Vector3 DamageBearing { get; private set; }
        private void ApplyPlayerDamage(float amount)
        {
            _shieldRegenDelay = 3.2f;
            DamageFlashTimer = 0.32f;

            if (PlayerShield > 0f)
            {
                float absorbed = MathF.Min(PlayerShield, amount);
                PlayerShield -= absorbed;
                amount -= absorbed;
            }

            if (amount > 0f)
            {
                PlayerHealth = MathF.Max(0f, PlayerHealth - amount);
                if (PlayerHealth <= 0f)
                {
                    PlayerDefeated = true;
                    LogEncounterMilestone("player-defeated");
                }
            }
        }

        // Evidence comes only from completed state transitions, never from a countdown or a render frame.
        private void LogEncounterMilestone(string milestone) =>
            global::AetherfallFPS.AetherfallFPS.LogDiag(
                $"Canyon encounter: {milestone} phase={OpeningPhase} wave={CurrentWave} alive={AliveEnemyCount} kills={TotalKills}");

        private void UpdateTracers(float dt)
        {
            for (int i = _tracers.Count - 1; i >= 0; i--)
            {
                ShotTracer tr = _tracers[i];
                tr.Life -= dt;
                if (tr.Life <= 0f)
                    _tracers.RemoveAt(i);
                else
                    _tracers[i] = tr;
            }
        }

        private void RecountAliveEnemies()
        {
            int count = 0;
            for (int i = 0; i < _enemies.Count; i++)
            {
                if (_enemies[i].Alive)
                    count++;
            }
            AliveEnemyCount = count;
        }

        private static bool RaySphereIntersect(Vector3 origin, Vector3 dir, Vector3 center, float radius, out float t)
        {
            Vector3 oc = origin - center;
            float b = Vector3.Dot(oc, dir);
            float c = Vector3.Dot(oc, oc) - radius * radius;
            float disc = b * b - c;
            if (disc < 0f)
            {
                t = 0f;
                return false;
            }

            float sqrtD = MathF.Sqrt(disc);
            float t0 = -b - sqrtD;
            float t1 = -b + sqrtD;
            t = t0 > 0f ? t0 : t1;
            return t > 0f;
        }

        public void DrawWorldCombat3D(GraphicsDevice gd, Matrix view, Matrix projection, float elapsedTime)
        {
            if (_litUnitEffect == null || _unlitFxEffect == null)
                return;

            // 1. Enemies (lit faceted constructs)
            gd.BlendState = BlendState.Opaque;
            gd.DepthStencilState = DepthStencilState.Default;
            gd.RasterizerState = RasterizerState.CullCounterClockwise;

            _litUnitEffect.View = view;
            _litUnitEffect.Projection = projection;
            _litUnitEffect.Alpha = 1f;
            _scoutLightEffect.View = view;
            _scoutLightEffect.Projection = projection;

            if (OpeningPhase == CanyonOpeningPhase.Relay)
            {
                Matrix world = Matrix.CreateRotationY(elapsedTime * 1.15f) * Matrix.CreateTranslation(RelayPosition);
                _litUnitEffect.World = world;
                foreach (var pass in _litUnitEffect.CurrentTechnique.Passes) { pass.Apply(); _relayFrame.Draw(gd); }
                _scoutLightEffect.World = world;
                _scoutLightEffect.DiffuseColor = Vector3.One * (1.15f + 0.22f * MathF.Sin(elapsedTime * 6f));
                foreach (var pass in _scoutLightEffect.CurrentTechnique.Passes) { pass.Apply(); _relayCore.Draw(gd); }
            }
            for (int i = 0; i < _enemies.Count; i++)
            {
                SentinelEnemy e = _enemies[i];
                if (!e.Alive)
                    continue;

                StaticGpuMesh mesh = e.Kind switch
                {
                    EnemyKind.ScoutSentinel => _scoutMesh,
                    EnemyKind.HeavyGuardian => _heavyMesh,
                    _ => _bossMesh
                };

                if (mesh == null)
                    continue;

                bool isBoss = e.Kind == EnemyKind.SanctuaryWardenBoss;
                float telegraphCharge = (isBoss && _bossTelegraphActive && _bossTelegraphDuration > 0f)
                    ? Math.Clamp(1f - (_bossTelegraphTimer / _bossTelegraphDuration), 0f, 1f)
                    : 0f;
                float spin = isBoss
                    ? elapsedTime * (_bossTelegraphActive ? 3.2f : (_bossEnraged ? 1.8f : 1.1f))
                    : MathF.Sin(e.HoverPhase) * 0.25f;
                float scale = telegraphCharge > 0f ? 1f + telegraphCharge * 0.12f : 1f;
                _litUnitEffect.World =
                    Matrix.CreateScale(scale) *
                    Matrix.CreateRotationZ(e.Kind == EnemyKind.ScoutSentinel ? e.Bank : 0f) *
                    Matrix.CreateRotationY(e.Yaw + spin) *
                    Matrix.CreateTranslation(e.Position);

                Vector3 prevDiffuse = _litUnitEffect.DiffuseColor;
                if (e.HitFlashTimer > 0f)
                {
                    _litUnitEffect.DiffuseColor = new Vector3(1.8f, 1.4f, 1.2f);
                }
                else if (telegraphCharge > 0f)
                {
                    float pulse = 0.7f + 0.3f * MathF.Sin(elapsedTime * 28f);
                    _litUnitEffect.DiffuseColor = _bossTelegraphEnraged
                        ? new Vector3(2.1f * pulse, 0.7f, 0.5f)
                        : new Vector3(1.8f * pulse, 1.3f * pulse, 0.65f);
                }

                foreach (EffectPass pass in _litUnitEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    mesh.Draw(gd);
                }

                _litUnitEffect.DiffuseColor = prevDiffuse;
                if (e.Kind == EnemyKind.ScoutSentinel)
                {
                    float charge = MathF.Max(e.ShotCharge, e.ShotFlash / 0.09f);
                    var idle = new Vector3(0.79f, 0.81f, 0.86f);
                    var firing = new Vector3(1.80f, 1.42f, 1.05f);
                    _scoutLightEffect.DiffuseColor = Vector3.Lerp(idle, firing, charge);
                    _scoutLightEffect.World = _litUnitEffect.World;
                    foreach (EffectPass pass in _scoutLightEffect.CurrentTechnique.Passes)
                    {
                        pass.Apply();
                        _scoutLights.Draw(gd);
                    }
                }
            }

            // 2. Enemy Plasma Orbs + Boss Telegraph Charge / Defeat FX (additive glowing octahedra)
            if (_bossDefeatTriggered && _signalBeam != null)
            {
                gd.BlendState = BlendState.Additive;
                gd.DepthStencilState = DepthStencilState.DepthRead;
                gd.RasterizerState = RasterizerState.CullNone;
                _unlitFxEffect.View = view;
                _unlitFxEffect.Projection = projection;
                _unlitFxEffect.World = Matrix.CreateScale(1f, 1f + _transmitCharge * 0.35f, 1f) * Matrix.CreateTranslation(Receiver);
                _unlitFxEffect.Alpha = (0.66f + 0.11f * MathF.Sin(elapsedTime * 3.2f) + _transmitCharge * 0.15f) * SanctuaryPurify;
                foreach (var pass in _unlitFxEffect.CurrentTechnique.Passes) { pass.Apply(); _signalBeam.Draw(gd); }
                _unlitFxEffect.Alpha = 1f;
            }
            bool drawBossCharge = _bossTelegraphActive && _bossTelegraphTimer > 0f && _bossTelegraphDuration > 0f;
            bool drawBossDefeatFx = _bossDefeatTimer > 0f;
            if (_orbMesh != null && (_enemyOrbs.Count > 0 || drawBossCharge || drawBossDefeatFx))
            {
                gd.BlendState = BlendState.Additive;
                gd.DepthStencilState = DepthStencilState.DepthRead;
                gd.RasterizerState = RasterizerState.CullNone;

                _unlitFxEffect.View = view;
                _unlitFxEffect.Projection = projection;
                _unlitFxEffect.Alpha = 1f;

                for (int i = 0; i < _enemyOrbs.Count; i++)
                {
                    Vector3 p = _enemyOrbs[i].Position;
                    _unlitFxEffect.World =
                        Matrix.CreateRotationY(elapsedTime * 5f + i) *
                        Matrix.CreateRotationX(elapsedTime * 3.5f) *
                        Matrix.CreateTranslation(p);

                    foreach (EffectPass pass in _unlitFxEffect.CurrentTechnique.Passes)
                    {
                        pass.Apply();
                        _orbMesh.Draw(gd);
                    }
                }

                if (drawBossCharge)
                {
                    float charge = Math.Clamp(1f - (_bossTelegraphTimer / _bossTelegraphDuration), 0f, 1f);
                    float chargeScale = (_bossTelegraphEnraged ? 1.2f : 0.9f) + charge * (_bossTelegraphEnraged ? 3.2f : 2.4f);
                    _unlitFxEffect.Alpha = 0.45f + 0.55f * charge;
                    _unlitFxEffect.World =
                        Matrix.CreateScale(chargeScale) *
                        Matrix.CreateRotationY(elapsedTime * 8f) *
                        Matrix.CreateRotationX(elapsedTime * 6f) *
                        Matrix.CreateTranslation(_bossTelegraphOrigin);

                    foreach (EffectPass pass in _unlitFxEffect.CurrentTechnique.Passes)
                    {
                        pass.Apply();
                        _orbMesh.Draw(gd);
                    }
                }

                if (drawBossDefeatFx)
                {
                    float t = 1f - Math.Clamp(_bossDefeatTimer / SanctuaryOutroDuration, 0f, 1f);
                    float alpha = Math.Clamp(1f - t, 0f, 1f);
                    float outerScale = 1.6f + t * 11f;
                    _unlitFxEffect.Alpha = alpha * 0.85f;
                    _unlitFxEffect.World =
                        Matrix.CreateScale(outerScale) *
                        Matrix.CreateRotationY(elapsedTime * 4f) *
                        Matrix.CreateRotationZ(elapsedTime * 2.5f) *
                        Matrix.CreateTranslation(_bossDefeatPos);

                    foreach (EffectPass pass in _unlitFxEffect.CurrentTechnique.Passes)
                    {
                        pass.Apply();
                        _orbMesh.Draw(gd);
                    }
                }

                _unlitFxEffect.Alpha = 1f;
            }

            // 3. Player Energy Shot Tracers (bright 3D additive beams)
            if (_tracers.Count > 0)
            {
                int lineCount = Math.Min(_tracers.Count, _tracerLineVerts.Length / 2);
                for (int i = 0; i < lineCount; i++)
                {
                    ShotTracer tr = _tracers[i];
                    float a = Math.Clamp(tr.Life / tr.MaxLife, 0f, 1f);
                    Color startCol = tr.HitEnemy
                        ? new Color(255, 226, 128, (int)(255 * a))
                        : new Color(118, 240, 255, (int)(240 * a));
                    Color endCol = tr.HitEnemy
                        ? new Color(255, 138, 72, (int)(230 * a))
                        : new Color(255, 214, 146, (int)(180 * a));

                    _tracerLineVerts[i * 2] = new VertexPositionColor(tr.Start, startCol);
                    _tracerLineVerts[i * 2 + 1] = new VertexPositionColor(tr.End, endCol);
                }

                gd.BlendState = BlendState.Additive;
                gd.DepthStencilState = DepthStencilState.DepthRead;
                _unlitFxEffect.World = Matrix.Identity;
                _unlitFxEffect.View = view;
                _unlitFxEffect.Projection = projection;
                _unlitFxEffect.Alpha = 1f;

                foreach (EffectPass pass in _unlitFxEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    gd.DrawUserPrimitives(PrimitiveType.LineList, _tracerLineVerts, 0, lineCount);
                }
            }
            _impactFx?.Draw(gd, view, projection);
        }

        public void DrawFirstPersonWeapon(GraphicsDevice gd, float aspect, bool hasDepthBuffer, Matrix worldView) =>
            DrawFirstPersonWeapon(gd, aspect, hasDepthBuffer, worldView, Vector3.Zero, null, null, false, 0f, 0f, false, false);

        internal void DrawFirstPersonWeapon(GraphicsDevice gd, float aspect, bool hasDepthBuffer, Matrix worldView,
            Vector3 eye, CanyonSunShadow shadows, CanyonApproach approach, bool storm, float lightning,
            float time, bool warning, bool secured)
        {
            if (_weaponMesh == null || _weaponEffect == null || _unlitFxEffect == null)
                return;

            // Clear only the depth buffer so the 3D weapon viewmodel never clips into canyon rocks or pillars
            if (hasDepthBuffer)
                gd.Clear(ClearOptions.DepthBuffer, Color.Black, 1.0f, 0);

            Matrix weaponProj = Matrix.CreatePerspectiveFieldOfView(MathHelper.ToRadians(62f), aspect, 0.04f, 12f);

            float swayX = MathF.Sin(_weaponSwayTime) * 0.014f - _weaponLookLag.X;
            float swayY = MathF.Abs(MathF.Cos(_weaponSwayTime)) * 0.011f - _weaponLookLag.Y;
            float reloadDip = IsReloading ? MathF.Sin(ReloadProgress * MathF.PI) : 0f;

            Matrix weaponWorld =
                Matrix.CreateRotationX(WeaponRecoil * 0.14f - reloadDip * 0.45f) *
                Matrix.CreateRotationZ(reloadDip * 0.35f) *
                Matrix.CreateRotationY(-0.04f) *
                Matrix.CreateTranslation(
                    0.27f + swayX,
                    -0.24f - swayY - reloadDip * 0.12f,
                    -0.52f + WeaponRecoil * 0.085f);

            _weaponEffect.World = weaponWorld;
            _weaponEffect.View = Matrix.Identity;
            _weaponEffect.Projection = weaponProj;
            _weaponEffect.DirectionalLight0.Direction =
                Vector3.TransformNormal(AetherfallRendererAssets.SunLightTravelDirection, worldView);
            float direct = shadows?.Visibility(eye + Vector3.Up * 0.05f) ?? 1f;
            _weaponEffect.DirectionalLight0.DiffuseColor = (storm ? new Vector3(0.87f, 0.63f, 0.41f)
                : new Vector3(1.12f, 0.82f, 0.55f)) * (0.12f + 0.88f * direct);
            _weaponEffect.DirectionalLight0.SpecularColor = new Vector3(0.46f, 0.33f, 0.20f) * direct;
            _weaponEffect.AmbientLightColor = (storm ? new Vector3(0.24f, 0.28f, 0.37f) : new Vector3(0.35f, 0.32f, 0.36f))
                + new Vector3(0.36f, 0.46f, 0.65f) * lightning;
            _weaponEffect.DirectionalLight1.Direction = Vector3.TransformNormal(Vector3.Normalize(new Vector3(0.42f, -0.78f, 0.46f)), worldView);
            Vector3 travel = Vector3.Down;
            float lamp = approach?.ViewmodelLight(eye, time, warning, out travel) ?? 0f;
            _weaponEffect.DirectionalLight2.Direction = Vector3.TransformNormal(travel, worldView);
            Vector3 practical = secured ? new Vector3(0.33f, 0.91f, 1.0f) :
                warning ? new Vector3(1f, 0.24f, 0.13f) : new Vector3(1f, 0.54f, 0.20f);
            _weaponEffect.DirectionalLight2.DiffuseColor = practical * (lamp * 2.2f);
            _weaponEffect.DirectionalLight2.SpecularColor = practical * lamp;
            float flashEnergy = Math.Clamp(MuzzleFlashTimer / 0.055f, 0f, 1f);
            _weaponEffect.EmissiveColor = new Vector3(0.075f, 0.048f, 0.021f) * flashEnergy;

            gd.BlendState = BlendState.Opaque;
            gd.DepthStencilState = DepthStencilState.Default;
            gd.RasterizerState = RasterizerState.CullCounterClockwise;

            foreach (EffectPass pass in _weaponEffect.CurrentTechnique.Passes)
            {
                pass.Apply();
                _weaponMesh.Draw(gd);
            }

            float eject = IsReloading ? Ease(ReloadProgress, 0.16f, 0.40f) : 0f;
            float seat = IsReloading ? Ease(ReloadProgress, 0.52f, 0.82f) : 0f;
            float handTravel = eject - seat;
            if (_powerCellMesh != null)
            {
                _weaponEffect.World = Matrix.CreateTranslation(-0.035f * handTravel, -0.24f * handTravel,
                    0.07f * handTravel) * weaponWorld;
                foreach (EffectPass pass in _weaponEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _powerCellMesh.Draw(gd);
                }
            }
            if (_supportArmMesh != null)
            {
                _weaponEffect.World = Matrix.CreateRotationX(handTravel * -0.38f)
                    * Matrix.CreateTranslation(-0.027f * handTravel, -0.13f * handTravel, 0.17f * handTravel)
                    * weaponWorld;
                foreach (EffectPass pass in _weaponEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _supportArmMesh.Draw(gd);
                }
            }
            if (flashEnergy > 0f)
                _muzzleFlash?.Draw(gd, weaponWorld, weaponProj, flashEnergy);
        }

        private static float Ease(float value, float start, float end)
        {
            float t = Math.Clamp((value - start) / (end - start), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        private static StaticGpuMesh BuildWeaponViewmodelMesh(GraphicsDevice gd)
        {
            var mb = new MeshBuilder();

            Color graphite = new(27, 33, 42);
            Color steel = new(84, 98, 113);
            Color ceramic = new(59, 70, 77);
            Color bronze = new(164, 117, 68);
            Color aether = new(83, 218, 222);

            AddHousing(0f, 0.21f, -0.28f, 0.060f, 0.062f, graphite, steel);
            AddHousing(0.014f, -0.23f, -0.49f, 0.049f, 0.049f, ceramic, steel);
            AddHousing(0.030f, -0.47f, -0.568f, 0.027f, 0.029f, graphite, steel);

            // Open metal collar with an inset dark bore.
            AddHousing(0.030f, -0.535f, -0.607f, 0.034f, 0.034f, graphite, bronze, openFront: true);
            mb.AddBox(new Vector3(0f, 0.03f, -0.590f), new Vector3(0.047f, 0.047f, 0.01f), 0f, graphite, graphite);
            mb.AddBox(new Vector3(0f, 0.062f, 0.098f), new Vector3(0.065f, 0.023f, 0.074f), 0f, graphite, steel);

            for (int side = -1; side <= 1; side += 2)
            {
                float x = side * 0.055f;
                mb.AddBox(new Vector3(x, 0.010f, -0.10f), new Vector3(0.013f, 0.030f, 0.288f), 0f, graphite, steel);
                for (int cell = 0; cell < 4; cell++)
                {
                    float z = -0.203f + cell * 0.068f;
                    mb.AddBox(new Vector3(x + side * 0.008f, 0.012f, z), new Vector3(0.004f, 0.012f, 0.050f), 0f, aether, aether);
                    mb.AddBox(new Vector3(side * 0.044f, -0.018f, -0.276f - cell * 0.045f),
                        new Vector3(0.016f, 0.017f, 0.014f), side * 0.23f, graphite, ceramic);
                }

                mb.AddBox(new Vector3(side * 0.023f, 0.084f, 0.098f), new Vector3(0.013f, 0.027f, 0.061f), 0f, graphite, bronze);
            }

            for (int tooth = 0; tooth < 7; tooth++)
            {
                mb.AddBox(new Vector3(0f, 0.068f, 0.045f - tooth * 0.045f),
                    new Vector3(0.046f, 0.013f, 0.026f), 0f, graphite, steel);
            }
            mb.AddBox(new Vector3(0f, 0.078f, -0.421f), new Vector3(0.011f, 0.035f, 0.025f), 0f, graphite, bronze);
            AddSleeve(mb, new Vector3(0.097f, -0.23f, 0.23f), new Vector3(0.026f, -0.095f, 0.044f),
                0.064f, 0.047f, new Color(34, 44, 43), new Color(70, 76, 64));
            AddSleeve(mb, new Vector3(0.027f, -0.10f, 0.072f), new Vector3(0.034f, -0.04f, 0.036f),
                0.043f, 0.033f, new Color(32, 34, 34), new Color(68, 65, 55));

            return mb.BuildGpuMesh(gd);

            void AddHousing(float y, float rear, float front, float halfWidth, float halfHeight, Color body, Color edge, bool openFront = false)
            {
                const int sides = 8;
                var rings = new Vector3[4, sides];
                float bevel = MathF.Min(0.011f, (rear - front) * 0.18f);
                float[] depths = { rear, rear - bevel, front + bevel, front };

                for (int ring = 0; ring < 4; ring++)
                {
                    bool atEnd = ring == 0 || ring == 3;
                    float inset = atEnd ? 0.80f : 1f;
                    for (int i = 0; i < sides; i++)
                    {
                        float angle = (i + 0.5f) * MathHelper.TwoPi / sides;
                        rings[ring, i] = new Vector3(MathF.Cos(angle) * halfWidth * inset,
                            y + MathF.Sin(angle) * halfHeight * inset, depths[ring]);
                    }
                }

                for (int i = 0; i < sides; i++)
                {
                    int next = (i + 1) % sides;
                    float angle = (i + 1) * MathHelper.TwoPi / sides;
                    Vector3 sideNormal = new(MathF.Cos(angle), MathF.Sin(angle), 0f);
                    Color face = Color.Lerp(body, edge, 0.20f + MathF.Max(0f, sideNormal.Y) * 0.36f);

                    for (int ring = 0; ring < 3; ring++)
                    {
                        Vector3 normal = sideNormal + Vector3.Backward * ((1 - ring) * 0.55f);
                        mb.AddQuad(rings[ring, i], rings[ring, next], rings[ring + 1, next],
                            rings[ring + 1, i], normal, ring == 1 ? face : edge);
                    }

                    mb.AddTriangle(rings[0, i], rings[0, next], new Vector3(0f, y, rear),
                        Vector3.Backward, body, edge, body, Vector2.Zero, Vector2.One, Vector2.UnitY);
                    if (openFront)
                    {
                        Vector3 insetA = Vector3.Lerp(rings[3, i], new Vector3(0f, y, front + 0.004f), 0.32f);
                        Vector3 insetB = Vector3.Lerp(rings[3, next], new Vector3(0f, y, front + 0.004f), 0.32f);
                        mb.AddQuad(rings[3, i], rings[3, next], insetB, insetA, Vector3.Forward, edge);
                    }
                    else
                    {
                        mb.AddTriangle(rings[3, i], rings[3, next], new Vector3(0f, y, front),
                            Vector3.Forward, body, edge, body, Vector2.Zero, Vector2.One, Vector2.UnitY);
                    }
                }
            }
        }

        private static StaticGpuMesh BuildPowerCellMesh(GraphicsDevice gd)
        {
            var mesh = new MeshBuilder();
            var black = new Color(20, 25, 30);
            var gunmetal = new Color(53, 65, 70);
            mesh.AddBox(new Vector3(0f, -0.100f, -0.061f), new Vector3(0.066f, 0.135f, 0.142f), 0f, black, gunmetal);
            mesh.AddBox(new Vector3(0f, -0.168f, -0.057f), new Vector3(0.074f, 0.017f, 0.146f), 0f, black, gunmetal);
            mesh.AddBox(new Vector3(-0.035f, -0.087f, -0.060f), new Vector3(0.006f, 0.030f, 0.095f), 0f,
                new Color(53, 149, 158), new Color(116, 224, 217));
            return mesh.BuildGpuMesh(gd);
        }

        private static StaticGpuMesh BuildSupportArmMesh(GraphicsDevice gd)
        {
            var mesh = new MeshBuilder();
            var jacket = new Color(33, 44, 44);
            var panel = new Color(62, 73, 66);
            var glove = new Color(37, 36, 34);
            var leather = new Color(76, 70, 59);
            AddSleeve(mesh, new Vector3(-0.30f, -0.29f, 0.13f), new Vector3(-0.092f, -0.095f, -0.28f),
                0.066f, 0.041f, jacket, panel);
            AddSleeve(mesh, new Vector3(-0.10f, -0.105f, -0.274f), new Vector3(-0.050f, -0.036f, -0.363f),
                0.042f, 0.032f, glove, leather);
            for (int i = 0; i < 4; i++)
            {
                float z = -0.298f - i * 0.024f;
                AddSleeve(mesh, new Vector3(-0.054f, -0.062f, z), new Vector3(-0.029f, -0.020f, z - 0.006f),
                    0.012f, 0.009f, glove, leather);
            }
            return mesh.BuildGpuMesh(gd);
        }

        private static void AddSleeve(MeshBuilder mesh, Vector3 start, Vector3 end, float wide, float narrow, Color baseColor, Color tipColor)
        {
            Vector3 axis = Vector3.Normalize(end - start);
            Vector3 u = Vector3.Normalize(Vector3.Cross(axis, Vector3.Up));
            Vector3 v = Vector3.Cross(axis, u);
            const int sides = 10;
            for (int i = 0; i < sides; i++)
            {
                float a = i * MathF.Tau / sides;
                float b = (i + 1) * MathF.Tau / sides;
                Vector3 p = u * MathF.Cos(a) + v * MathF.Sin(a);
                Vector3 q = u * MathF.Cos(b) + v * MathF.Sin(b);
                Vector3 normal = Vector3.Normalize(p + q);
                Color face = Color.Lerp(baseColor, tipColor, MathF.Max(0f, normal.Y) * 0.62f);
                mesh.AddQuad(start + p * wide, start + q * wide, end + q * narrow, end + p * narrow, normal, face);
                mesh.AddTriangle(end + p * narrow, end + q * narrow, end, axis,
                    face, face, tipColor, Vector2.Zero, Vector2.One, Vector2.UnitY);
            }
        }

        private static StaticGpuMesh BuildSentinelMesh(GraphicsDevice gd, float scale, Color armorCol, Color coreCol)
        {
            var mb = new MeshBuilder();
            Color armorDark = Color.Lerp(armorCol, Color.Black, 0.32f);
            Color goldAccent = new(216, 174, 112);

            // Central glowing core crystal
            mb.AddOctahedron(Vector3.Zero, 0.65f * scale, 1.05f * scale, coreCol, new Color(255, 242, 198));
            // Upper & lower armored crown plates
            mb.AddBox(new Vector3(0f, 0.85f * scale, 0f), new Vector3(1.1f * scale, 0.28f * scale, 1.1f * scale), 0.78f, armorDark, goldAccent);
            mb.AddBox(new Vector3(0f, -0.82f * scale, 0f), new Vector3(0.9f * scale, 0.24f * scale, 0.9f * scale), 0.78f, armorDark, armorCol);
            // Left & right hovering wing shields
            mb.AddBox(new Vector3(-1.05f * scale, 0.05f * scale, 0f), new Vector3(0.24f * scale, 1.25f * scale, 0.68f * scale), 0.18f, armorDark, armorCol);
            mb.AddBox(new Vector3(1.05f * scale, 0.05f * scale, 0f), new Vector3(0.24f * scale, 1.25f * scale, 0.68f * scale), -0.18f, armorDark, armorCol);

            return mb.BuildGpuMesh(gd);
        }

        private static StaticGpuMesh BuildBossMesh(GraphicsDevice gd)
        {
            var mb = new MeshBuilder();
            Color obsidian = new(54, 46, 72);
            Color royalGold = new(232, 184, 102);
            Color crimsonCore = new(255, 92, 74);
            Color cyanCrest = new(92, 236, 255);

            // Towering Sanctuary Warden core
            mb.AddOctahedron(Vector3.Zero, 1.45f, 2.55f, crimsonCore, new Color(255, 224, 140));
            // 4 armored monolith wing pylons around the core
            for (int i = 0; i < 4; i++)
            {
                float a = i * MathHelper.PiOver2 + MathHelper.PiOver4;
                Vector3 offset = new(MathF.Cos(a) * 2.35f, 0.2f, MathF.Sin(a) * 2.35f);
                mb.AddBox(offset, new Vector3(0.58f, 2.9f, 1.15f), -a, obsidian, royalGold);
                mb.AddOctahedron(offset + new Vector3(0f, 1.85f, 0f), 0.42f, 0.65f, cyanCrest, Color.White);
            }

            // Crown halo ring segments
            mb.AddTaperedCylinder(new Vector3(0f, 2.4f, 0f), 1.9f, 1.5f, 0.45f, 8, obsidian, royalGold, true);
            return mb.BuildGpuMesh(gd);
        }

        private static StaticGpuMesh BuildOrbMesh(GraphicsDevice gd)
        {
            var mb = new MeshBuilder();
            mb.AddOctahedron(Vector3.Zero, 0.42f, 0.42f, new Color(255, 110, 68), new Color(255, 236, 152));
            return mb.BuildGpuMesh(gd);
        }

        public void Dispose()
        {
            _impactFx?.Dispose();
            _impactFx = null;
            _litUnitEffect?.Dispose();
            _litUnitEffect = null;

            _weaponEffect?.Dispose();
            _weaponEffect = null;

            _unlitFxEffect?.Dispose();
            _unlitFxEffect = null;

            _weaponMesh?.Dispose();
            _weaponMesh = null;

            _muzzleFlash?.Dispose();
            _muzzleFlash = null;
            _powerCellMesh?.Dispose();
            _powerCellMesh = null;
            _supportArmMesh?.Dispose();
            _supportArmMesh = null;

            _scoutMesh?.Dispose();
            _scoutMesh = null;
            _scoutLights?.Dispose();
            _scoutLights = null;
            _scoutLightEffect?.Dispose();
            _scoutLightEffect = null;

            _heavyMesh?.Dispose();
            _heavyMesh = null;

            _bossMesh?.Dispose();
            _bossMesh = null;

            _signalBeam?.Dispose();
            _signalBeam = null;
            _relayCore?.Dispose();
            _relayCore = null;
            _relayFrame?.Dispose();
            _relayFrame = null;
            _orbMesh?.Dispose();
            _orbMesh = null;

            _enemies.Clear();
            _enemyOrbs.Clear();
            _tracers.Clear();
        }
    }
}
