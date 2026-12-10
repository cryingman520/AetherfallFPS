using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;
using Terraria.UI;
using AetherfallFPS.Camera;
using AetherfallFPS.Combat;
using AetherfallFPS.Input;
using AetherfallFPS.Rendering;
using AetherfallFPS.World;

namespace AetherfallFPS.Core
{
    /// <summary>
    /// M2 core ModSystem driving "Aetherfall: Twilight Canyon" native 3D FPS inside tModLoader/FNA Android ARM64.
    ///
    /// Key fixes &amp; upgrades over M1:
    /// - Fixes critical InputManager.Poll argument bug (passes AetherfallState.IsPaused instead of TouchModePreferred).
    /// - Eliminates double TouchPanel.GetState() consumption in 3D mode; all buttons/sticks share one unified TouchControlLayout.
    /// - Adds MobileOverlayBridge to suppress tMLMobile managed touch overlay drawing ONLY while in 3D mode (restores on exit).
    /// - Relocates 2D [AETHER 3D] quick-enter pill to unobstructed left-sky safe zone (24,118) with exact viewport touch mapping.
    /// - Draws real interactive translucent FPS touch controls (thumbstick, FIRE, JUMP, SPRINT, RELOAD, Q/PAUSE/RESET/EXIT).
    /// - Integrates M2 dual-deck twilight clouds, crepuscular sunbeams, zenith stars, and lake valley mist (QualityTier scalable).
    /// </summary>
    public class AetherfallSystem : ModSystem
    {
        private const long ToggleDebounceMs = 250;

        private readonly FpsCamera _camera = new();
        private readonly CanyonOpeningShot _openingShot = new();
        private readonly InputManager _input = new();
        private readonly MobileOverlayBridge _mobileOverlay = new();

        private AetherfallRendererAssets _assets;
        private TwilightSkyRenderer _sky;
        private CanyonTerrain _terrain;
        private CanyonPropsBuilder _props;
        private AetherfallCombatSystem _combat;
        private CanyonSoundscape _soundscape;

        private RenderTarget2D _sceneTarget;
        private int _sceneSampleRequest;
        private bool _sceneHdrRequest;
        private CanyonExposure _exposure;
        private bool _exposureTried;
        private BasicEffect _terrainEffect;
        private BasicEffect _waterEffect;
        private BasicEffect _stoneEffect;
        private BasicEffect _foliageEffect;
        private BasicEffect _unlitPropEffect;
        private CanyonWetStone _wetStone;
        private CanyonValleyFog _valleyFog;
        private bool _wetStoneTried;
        private bool _valleyFogTried;

        private const int GuardedTextureSlots = 4;

        private GraphicsDevice _boundGraphicsDevice;
        private DepthFormat _activeDepthFormat = DepthFormat.None;
        private bool _gpuInitFailed;
        private string _gpuErrorSummary = string.Empty;
        private bool _sceneRenderedThisFrame;

        // Focus can change while Terraria is not updating. Defer the reset to its next input hook.
        private volatile bool _lostFocus;
        private bool _hotkeysNeedBaseline;
        private bool _chatOwnsInput;
        private bool _prevF8Down;
        private bool _lastToggleWasPhysicalF8;
        private bool _prevBoundKeyPressed;
        private bool _prevMouseLeftDown2D;
        private bool _loggedInterfaceLayers;
        private int _lastActiveLayerCount;
        private long _lastToggleTickMs;

        private static readonly bool NativeReplayTrace =
            Environment.GetEnvironmentVariable("AETHERFALL_DIAG_REPLAY") == "1";
        private float _nativeReplayWait;
        private int _nativeReplaySequence;
        private float _elapsedWorldTime;
        private float _respawnDelayTimer;
        private InputState _lastInputState;

        private readonly Stopwatch _frameTimer = new();
        private float _smoothedFrameMs = 16.67f;
        private float _smoothedFps = 60f;
        private int _lastRenderWidth;
        private int _lastRenderHeight;
        private float _lastRenderScale = 1f;

        // Unobstructed 2D quick-enter pill anchored below hotbar in clear left sky
        private Rectangle _btnEnter3DRect = new(24, 118, 136, 40);

        public override void OnModLoad()
        {
            _gpuInitFailed = false;
            _gpuErrorSummary = string.Empty;
            _sceneRenderedThisFrame = false;
            _prevF8Down = false;
            _prevBoundKeyPressed = false;
            _prevMouseLeftDown2D = false;
            _loggedInterfaceLayers = false;
            _lastToggleTickMs = 0;
            _lastToggleWasPhysicalF8 = false;
            _frameTimer.Restart();
            if (!Main.dedServ && Main.instance != null)
                Main.instance.Deactivated += OnWindowDeactivated;
        }

        private void OnWindowDeactivated(object sender, EventArgs args) => _lostFocus = true;

        private bool AcceptForegroundInput()
        {
            if (_lostFocus || !Main.instance.IsActive)
            {
                _lostFocus = false;
                _hotkeysNeedBaseline = true;
                _input.Reset();
                _lastInputState = default;
                if (AetherfallState.IsActive)
                {
                    AetherfallState.IsPaused = true;
                    _soundscape?.Pause();
                }
                if (!Main.instance.IsActive) return false;
            }
            if (_hotkeysNeedBaseline)
            {
                _prevF8Down = Keyboard.GetState().IsKeyDown(Keys.F8) || Main.keyState.IsKeyDown(Keys.F8);
                _prevBoundKeyPressed = global::AetherfallFPS.AetherfallFPS.ToggleModeKeybind?.JustPressed == true;
                _prevMouseLeftDown2D = Mouse.GetState().LeftButton == ButtonState.Pressed;
                _hotkeysNeedBaseline = false;
            }
            return true;
        }

        public override void OnWorldUnload()
        {
            if (AetherfallState.IsActive)
                ExitMode("OnWorldUnload");
            else
            {
                _mobileOverlay.RestoreAll();
                ScheduleReleaseGpuResources();
            }
        }

        public override void Unload()
        {
            if (!Main.dedServ && Main.instance != null)
                Main.instance.Deactivated -= OnWindowDeactivated;
            if (AetherfallState.IsActive)
                AetherfallState.Exit();

            _mobileOverlay.Dispose();
            _input.Reset();
            _soundscape?.Dispose();
            _soundscape = null;
            ScheduleReleaseGpuResources();
        }

        public void ToggleMode()
        {
            ToggleMode("ToggleMode");
        }

        public void ToggleMode(string source) => ToggleMode(source, false);

        private void ToggleMode(string source, bool physicalF8Edge)
        {
            if (Main.dedServ || Main.gameMenu)
                return;

            long now = Environment.TickCount64;
            // Two distinct live F8 presses are already separated by an observed
            // release in both keyboard sources. Keep the clock guard for every
            // other pairing, including cached input, rebound keys and touch echoes.
            if (now - _lastToggleTickMs < ToggleDebounceMs && !(physicalF8Edge && _lastToggleWasPhysicalF8))
            {
                global::AetherfallFPS.AetherfallFPS.LogDiag(
                    $"ToggleMode debounced ({source}, {now - _lastToggleTickMs}ms since last toggle).");
                return;
            }

            _lastToggleTickMs = now;
            _lastToggleWasPhysicalF8 = physicalF8Edge;
            global::AetherfallFPS.AetherfallFPS.LogDiag($"ToggleMode triggered via {source}.");

            if (AetherfallState.IsActive)
                ExitMode(source);
            else
                EnterMode();
        }

        private void EnterMode()
        {
            Vector3 spawn = _terrain != null
                ? _terrain.SpawnPosition
                : new Vector3(0f, CanyonTerrain.SampleHeight(0f, 88f) + 0.05f, 88f);

            AetherfallState.Enter(spawn);
            _camera.Reset(spawn + new Vector3(0f, AetherfallState.EyeHeight, 0f), 0f, -0.05f);
            _openingShot.Cancel();
            if (AetherfallConfig.Instance?.OpeningCameraPan ?? true)
            {
                // Left signal-gate lantern, as built by CanyonApproach.Build.
                float lampY = CanyonTerrain.SampleRenderedHeight(-3.45f, 76.9f) + 2.06f;
                _openingShot.Begin(_camera, new Vector3(-3.11f, lampY, 77.43f));
            }
            _input.Reset();
            _combat?.ResetEncounter();
            _elapsedWorldTime = 0f;
            try
            {
                _soundscape ??= new CanyonSoundscape();
            }
            catch (Exception ex)
            {
                global::AetherfallFPS.AetherfallFPS.LogDiag($"Procedural audio unavailable: {ex.Message}");
            }

            // Attach & activate tMLMobile overlay suppression only while in 3D mode
            _mobileOverlay.EnsureAttached();
            _mobileOverlay.SyncSuppressionState();

            _gpuInitFailed = false;
            _gpuErrorSummary = string.Empty;
            _sceneRenderedThisFrame = false;
            _loggedInterfaceLayers = false;
            _respawnDelayTimer = 0f;

            Main.playerInventory = false;
            Main.ingameOptionsWindow = false;

            global::AetherfallFPS.AetherfallFPS.LogDiag(
                $"Entered M2 3D mode at ({spawn.X:F1}, {spawn.Y:F1}, {spawn.Z:F1}) [OverlayHooks={_mobileOverlay.ActiveHookCount}].");
        }

        private void ExitMode(string reason)
        {
            AetherfallState.Exit();
            _mobileOverlay.RestoreAll();
            _input.Reset();
            _sceneRenderedThisFrame = false;
            _respawnDelayTimer = 0f;
            _soundscape?.Dispose();
            _soundscape = null;

            ScheduleReleaseGpuResources();

            global::AetherfallFPS.AetherfallFPS.LogDiag($"Exited 3D mode ({reason}).");
        }

        private void ResetRunToSpawn()
        {
            Vector3 spawn = _terrain != null
                ? _terrain.SpawnPosition
                : new Vector3(0f, CanyonTerrain.SampleHeight(0f, 88f) + 0.05f, 88f);

            _openingShot.Cancel(); // No repeated camera move on reset or respawn.
            _terrain?.LightBloom?.ResetCameraHistory();
            AetherfallState.ResetSpawn(spawn);
            AetherfallState.IsPaused = false;
            _camera.Reset(spawn + new Vector3(0f, AetherfallState.EyeHeight, 0f), 0f, -0.05f);
            _combat?.ResetEncounter();
            _soundscape?.ResetFootstepPhase();
            _respawnDelayTimer = 0f;
        }

        private static void CycleQualityTier()
        {
            if (AetherfallConfig.Instance == null)
                return;

            AetherfallConfig.Instance.QualityTier = (AetherfallConfig.Instance.QualityTier + 1) % 3;
            global::AetherfallFPS.AetherfallFPS.LogDiag(
                $"Cycled quality tier to {AetherfallConfig.Instance.GetQualityLabel()}.");
        }

        private static Viewport GetActiveViewport()
        {
            GraphicsDevice gd = Main.graphics?.GraphicsDevice;
            if (gd != null && !gd.IsDisposed && gd.Viewport.Width > 0 && gd.Viewport.Height > 0)
                return gd.Viewport;

            return new Viewport(0, 0, Math.Max(1, Main.screenWidth), Math.Max(1, Main.screenHeight));
        }

        public override void PostUpdateInput()
        {
            if (Main.dedServ || Main.gameMenu || !AcceptForegroundInput())
                return;

            PollToggleHotkey("PostUpdateInput");

            if (!AetherfallState.IsActive)
                return;

            _mobileOverlay.SyncSuppressionState();

            Player player = Main.LocalPlayer;
            if (player != null && player.active)
            {
                player.controlUp = false;
                player.controlDown = false;
                player.controlLeft = false;
                player.controlRight = false;
                player.controlJump = false;
                player.controlUseItem = false;
                player.controlUseTile = false;
                player.controlHook = false;
                player.controlMount = false;
                player.controlQuickHeal = false;
                player.controlQuickMana = false;
                player.controlThrow = false;
                player.controlTorch = false;
                player.releaseUseItem = true;
                player.velocity.X *= 0.8f;
            }

            if (!Main.drawingPlayerChat)
            {
                Main.playerInventory = false;
                Main.ingameOptionsWindow = false;
            }
        }

        public override void UpdateUI(GameTime gameTime)
        {
            if (Main.dedServ || Main.gameMenu || !AcceptForegroundInput())
                return;

            UpdateFrameMetrics();
            PollToggleHotkey("UpdateUI");

            Viewport vp = GetActiveViewport();
            // Fixed left-edge safe zone below Terraria hotbar, completely clear of top-center mobile icons
            _btnEnter3DRect = new Rectangle(24, Math.Clamp(vp.Height / 6, 108, 134), 136, 40);

            if (!AetherfallState.IsActive)
            {
                _mobileOverlay.RestoreAll();
                Poll2DQuickEnterButton(vp);
                return;
            }

            _mobileOverlay.SyncSuppressionState();

            float dt = gameTime != null
                ? Math.Clamp((float)gameTime.ElapsedGameTime.TotalSeconds, 1f / 240f, 0.05f)
                : 1f / 60f;

            UpdateSimulation(dt, vp);
        }

        private void Poll2DQuickEnterButton(Viewport vp)
        {
            bool visible = (AetherfallConfig.Instance?.ShowEntryButton ?? true) &&
                !Main.drawingPlayerChat && !Main.playerInventory && !Main.ingameOptionsWindow;
            if (visible)
            {
                try
                {
                    TouchCollection touches = TouchPanel.GetState();
                    for (int i = 0; i < touches.Count; i++)
                    {
                        if (touches[i].State != TouchLocationState.Pressed)
                            continue;

                        Vector2 mapped = InputManager.MapTouchPosition(touches[i].Position, vp);
                        Point pt = new((int)mapped.X, (int)mapped.Y);
                        if (_btnEnter3DRect.Contains(pt))
                        {
                            ToggleMode("2DQuickEnterButton:Touch");
                            return;
                        }
                    }
                }
                catch
                {
                    // TouchPanel may be unavailable on non-touch desktop environments.
                }
            }

            // Hidden targets still observe the mouse button, never its actions.
            // Otherwise dismissing an overlay while held can activate ENTER 3D,
            // or a lift under the overlay can suppress the next genuine click.
            MouseState ms;
            try { ms = Mouse.GetState(); }
            catch
            {
                // A missing mouse snapshot is not a release. A native-only host can
                // still enter via Pressed above; require an actual up to rearm mouse.
                _prevMouseLeftDown2D = true;
                return;
            }
            bool leftDown = ms.LeftButton == ButtonState.Pressed;
            bool justClicked = leftDown && !_prevMouseLeftDown2D;
            _prevMouseLeftDown2D = leftDown;

            if (visible && justClicked)
            {
                Point pt = new(ms.X, ms.Y);
                if (_btnEnter3DRect.Contains(pt))
                {
                    ToggleMode("2DQuickEnterButton:Mouse");
                }
            }
        }

        private void UpdateFrameMetrics()
        {
            if (!_frameTimer.IsRunning)
            {
                _frameTimer.Start();
                return;
            }

            float elapsedMs = (float)_frameTimer.Elapsed.TotalMilliseconds;
            _frameTimer.Restart();

            if (elapsedMs > 0.1f && elapsedMs < 500f)
            {
                _smoothedFrameMs = MathHelper.Lerp(_smoothedFrameMs, elapsedMs, 0.12f);
                float instantFps = 1000f / MathF.Max(0.5f, _smoothedFrameMs);
                _smoothedFps = MathHelper.Lerp(_smoothedFps, instantFps, 0.15f);
            }
        }

        private void PollToggleHotkey(string phase)
        {
            // Terraria and FNA may observe the same physical press in different update hooks.
            // Keep one held state for F8 until both input sources see it released.
            bool liveF8Down = Keyboard.GetState().IsKeyDown(Keys.F8);
            bool f8Down = liveF8Down || Main.keyState.IsKeyDown(Keys.F8);
            bool f8Pressed = f8Down && !_prevF8Down;
            _prevF8Down = f8Down;
            ModKeybind keybind = global::AetherfallFPS.AetherfallFPS.ToggleModeKeybind;
            bool boundKeyPressed = keybind?.JustPressed == true;
            bool boundKeyEdge = boundKeyPressed && !_prevBoundKeyPressed;
            _prevBoundKeyPressed = boundKeyPressed;

            if (!Main.drawingPlayerChat && (f8Pressed || (!f8Down && boundKeyEdge)))
                ToggleMode($"{(f8Pressed ? "F8" : "Keybind")}({phase})", f8Pressed && liveF8Down);
        }

        private void UpdateSimulation(float dt, Viewport viewport)
        {
            // Chat owns every input including touch utility buttons until it closes.
            if (Main.drawingPlayerChat)
            {
                if (!_chatOwnsInput) _input.Reset();
                _chatOwnsInput = true;
                _lastInputState = default;
                _soundscape?.Pause();
                return;
            }
            _chatOwnsInput = false;
            InputState input = _input.Poll(viewport, AetherfallState.IsPaused);
            _lastInputState = input;

            if (input.ExitPressed)
            {
                ToggleMode("HudExitButton");
                return;
            }

            if (input.ResetPressed)
            {
                ResetRunToSpawn();
                return;
            }

            if (input.QualityCyclePressed || _input.QualityCycleRequested)
            {
                CycleQualityTier();
            }

            if (input.PauseJustPressed && !Main.drawingPlayerChat)
            {
                AetherfallState.IsPaused = !AetherfallState.IsPaused;
            }

            if (AetherfallState.IsPaused || Main.drawingPlayerChat)
            {
                _soundscape?.Pause();
                if (AetherfallState.FirePulseTimer > 0f)
                    AetherfallState.FirePulseTimer = MathF.Max(0f, AetherfallState.FirePulseTimer - dt);
                return;
            }

            _elapsedWorldTime += dt;

            if (_combat != null && _combat.RunCompleted && input.ReloadPressed)
            {
                ResetRunToSpawn();
                return;
            }

            // Player intent wins on this update, before rotation, movement or firing.
            _openingShot.Update(_camera, dt,
                !(AetherfallConfig.Instance?.OpeningCameraPan ?? true) || input.MoveAxis != Vector2.Zero ||
                input.LookDelta != Vector2.Zero || input.LookDragActive || input.LeftStickActive ||
                input.FireHeld || input.FireJustPressed || input.JumpPressed || input.SprintHeld || input.ReloadPressed);

            // 1. First-person camera look rotation
            _camera.Rotate(input.LookDelta.X, input.LookDelta.Y);

            // 2. Horizontal locomotion along flattened camera basis
            Vector3 wishDir = _camera.FlatForward * input.MoveAxis.Y + _camera.FlatRight * input.MoveAxis.X;
            float wishLength = wishDir.Length();
            if (wishLength > 1f)
                wishDir /= wishLength;

            float targetSpeed = AetherfallState.WalkSpeed * (input.SprintHeld ? AetherfallState.SprintMultiplier : 1f);
            Vector3 targetHorizontalVel = wishDir * targetSpeed;

            float accel = AetherfallState.IsGrounded ? 18f : 5.5f;
            float blend = 1f - MathF.Exp(-accel * dt);

            Vector3 velocity = AetherfallState.PlayerVelocity;
            // During the respawn countdown the player can still look around, but
            // cannot walk or jump. Keep vertical momentum so an airborne fall lands.
            bool canMove = _combat?.PlayerDefeated != true;
            velocity.X = canMove ? MathHelper.Lerp(velocity.X, targetHorizontalVel.X, blend) : 0f;
            velocity.Z = canMove ? MathHelper.Lerp(velocity.Z, targetHorizontalVel.Z, blend) : 0f;

            // 3. Jump & gravity integration
            if (canMove && input.JumpPressed && AetherfallState.IsGrounded)
            {
                velocity.Y = MathF.Abs(AetherfallState.JumpVelocity);
                AetherfallState.IsGrounded = false;
            }

            float gravityMag = MathF.Abs(AetherfallState.Gravity);
            velocity.Y -= gravityMag * dt;

            Vector3 nextPos = AetherfallState.PlayerFeetPosition + velocity * dt;

            // 4. Playable canyon boundary clamp
            float boundary = CanyonTerrain.HalfWorld - 6f;
            if (nextPos.X < -boundary)
            {
                nextPos.X = -boundary;
                if (velocity.X < 0f) velocity.X = 0f;
            }
            else if (nextPos.X > boundary)
            {
                nextPos.X = boundary;
                if (velocity.X > 0f) velocity.X = 0f;
            }

            if (nextPos.Z < -boundary)
            {
                nextPos.Z = -boundary;
                if (velocity.Z < 0f) velocity.Z = 0f;
            }
            else if (nextPos.Z > boundary)
            {
                nextPos.Z = boundary;
                if (velocity.Z > 0f) velocity.Z = 0f;
            }

            // 5. Temple pillar / boulder cylinder collision
            Vector3 beforeProps = nextPos;
            float rockSupport = _props?.ResolveHorizontalCollision(ref nextPos, CanyonPropsBuilder.WalkerRadius, AetherfallState.PlayerFeetPosition, ref velocity.Y) ?? float.NegativeInfinity;
            float horizontalSpeed = MathF.Sqrt(velocity.X * velocity.X + velocity.Z * velocity.Z);
            float strideSpeed = horizontalSpeed;
            if (beforeProps.X != nextPos.X || beforeProps.Z != nextPos.Z)
            {
                // Cadence follows the slide that survived the solid, not the player's
                // push into it. An overlap correction cannot add pace beyond locomotion.
                float dx = nextPos.X - AetherfallState.PlayerFeetPosition.X;
                float dz = nextPos.Z - AetherfallState.PlayerFeetPosition.Z;
                strideSpeed = MathF.Min(horizontalSpeed, MathF.Sqrt(dx * dx + dz * dz) / dt);
            }

            // 6. Ground feet on the visible canyon mesh, with a shallow water floor.
            float groundHeight = MathF.Max(
                CanyonTerrain.SampleRenderedHeight(nextPos.X, nextPos.Z),
                CanyonTerrain.WaterLevel - 0.85f);
            groundHeight = MathF.Max(groundHeight, rockSupport);
            const float slopeSnapTolerance = 0.09f;

            if (nextPos.Y <= groundHeight)
            {
                nextPos.Y = groundHeight;
                if (velocity.Y < 0f)
                    velocity.Y = 0f;
                AetherfallState.IsGrounded = true;
            }
            else if (AetherfallState.IsGrounded && velocity.Y <= 0f && (nextPos.Y - groundHeight) <= slopeSnapTolerance)
            {
                nextPos.Y = groundHeight;
                velocity.Y = 0f;
                AetherfallState.IsGrounded = true;
            }
            else
            {
                AetherfallState.IsGrounded = false;
            }

            if (nextPos.Y < -50f)
            {
                ResetRunToSpawn();
                return;
            }

            AetherfallState.PlayerFeetPosition = nextPos;
            AetherfallState.PlayerVelocity = velocity;

            // 7. Sync eye camera and head bob
            _camera.Position = nextPos + new Vector3(0f, AetherfallState.EyeHeight, 0f);
            _camera.UpdateHeadBob(horizontalSpeed: AetherfallConfig.Instance?.HeadBobbing == true ? strideSpeed : 0f,
                grounded: AetherfallState.IsGrounded, dt: dt);
            _soundscape?.Move(dt, strideSpeed, AetherfallState.IsGrounded,
                AetherfallConfig.Instance?.StormWeather ?? true, _elapsedWorldTime, Main.soundVolume, _terrain, nextPos, _camera.FlatRight, _props,
                AetherfallState.IsGrounded && nextPos.Y == rockSupport);

            // 8. Combat loop update (weapon fire, tracers, enemies, wave & boss logic)
            if (AetherfallState.FirePulseTimer > 0f)
                AetherfallState.FirePulseTimer = MathF.Max(0f, AetherfallState.FirePulseTimer - dt);

            if (_combat != null)
            {
                int targetsBefore = _combat.TargetImpactCount;
                int surfacesBefore = _combat.SurfaceImpactCount;
                float reloadBefore = _combat.ReloadProgress;
                bool wasReloading = _combat.IsReloading;
                CanyonOpeningPhase before = _combat.OpeningPhase;
                int waveBefore = _combat.CurrentWave;
                float shieldBefore = _combat.PlayerShield, healthBefore = _combat.PlayerHealth;
                bool completeBefore = _combat.RunCompleted;
                bool receiverHeldBefore = _combat.HasCommittedReceiverHold;
                bool defeated = _combat.Update(
                    dt,
                    _camera,
                    nextPos,
                    horizontalSpeed,
                    AetherfallState.IsGrounded,
                    input.LookDelta,
                    input.FireJustPressed,
                    input.FireHeld,
                    input.ReloadPressed,
                    _props,
                    out bool firedShot);

                CanyonOpeningPhase phase = _combat.OpeningPhase;
                if (phase != before)
                {
                    if (phase == CanyonOpeningPhase.Relay) _soundscape?.JammerExposed(_combat.GetPrimaryWaypointTarget(nextPos));
                    if (phase == CanyonOpeningPhase.Warning || phase == CanyonOpeningPhase.Advance)
                        _soundscape?.GateSignal(phase == CanyonOpeningPhase.Advance);
                    global::AetherfallFPS.AetherfallFPS.LogDiag($"Signal Gate: {before} -> {phase}");
                }

                if (_soundscape != null)
                {
                    _soundscape.Score(dt, Main.musicVolume, phase, _combat.CurrentWave, defeated || _combat.RunCompleted, _combat.TempleCleared);
                    if (_combat.PlayerShield < shieldBefore || _combat.PlayerHealth < healthBefore)
                        _soundscape.IncomingHit(_combat.PlayerHealth < healthBefore, Vector3.Dot(_combat.DamageBearing, _camera.FlatRight));
                    if (waveBefore != _combat.CurrentWave)
                    {
                        if (_combat.CurrentWave == 2)
                            _soundscape.NorthernRampArrival();
                        else if (_combat.CurrentWave == 3)
                            _soundscape.TempleApproach();
                    }
                    if (!completeBefore && _combat.RunCompleted)
                        _soundscape.TempleVictory();
                    else if (!defeated && _combat.AtTransmissionStage && receiverHeldBefore != _combat.HasCommittedReceiverHold)
                    {
                        // Debounce either edge with the actual transmission hold, not an audio timer.
                        if (receiverHeldBefore) _soundscape.ReceiverLinkLost();
                        else _soundscape.ReceiverLinkLocked();
                    }
                    foreach (Vector3 position in _combat.ScoutShots)
                    {
                        Vector3 offset = position - _camera.Position;
                        float distance = offset.Length();
                        float pan = Vector3.Dot(offset, _camera.FlatRight) / MathF.Max(1f, distance);
                        _soundscape.ScoutBolt(distance, Math.Clamp(pan, -0.80f, 0.80f));
                    }
                }

                if (firedShot)
                {
                    AetherfallState.FirePulseTimer = 0.14f;
                    AetherfallState.TotalShotsFired++;
                    _soundscape?.Gunshot();
                    if (_combat.TargetImpactCount > targetsBefore)
                        _soundscape?.Impact(metal: true);
                    else if (_combat.SurfaceImpactCount > surfacesBefore)
                        _soundscape?.Impact(metal: false);
                }
                // The defeat screen owns this beat; do not play reload foley over the respawn.
                // The power cell finishes seating at 0.82 in the viewmodel; click on contact.
                if (!defeated)
                {
                    if (!wasReloading && _combat.IsReloading) _soundscape?.Reload();
                    else if (wasReloading && !_combat.IsReloading) _soundscape?.CellReady();
                    else if (reloadBefore < 0.82f && _combat.ReloadProgress >= 0.82f) _soundscape?.SeatCell();
                }

                if (NativeReplayTrace)
                    TraceReplaySample(dt);

                if (defeated)
                {
                    _respawnDelayTimer += dt;
                    if (_respawnDelayTimer >= 2.2f)
                        ResetRunToSpawn();
                }
            }
        }

        // Opt-in test observation only: no input, state mutation or extra raycasts in normal play.
        private void TraceReplaySample(float dt)
        {
            _nativeReplayWait -= dt;
            if (_nativeReplayWait > 0f)
                return;
            _nativeReplayWait += 0.075f;
            Vector3 p = _camera.Position;
            string result = _combat.RunCompleted ? "victory" : _combat.PlayerDefeated ? "defeat" : "active";
            string targets = _combat.NativeReplayTargets(p, _props);
            global::AetherfallFPS.AetherfallFPS.LogDiag(FormattableString.Invariant(
                $"NATIVE_REPLAY seq={++_nativeReplaySequence} phase={_combat.OpeningPhase} wave={_combat.CurrentWave} cam={p.X:F5},{p.Y:F5},{p.Z:F5} yaw={_camera.Yaw:F5} pitch={_camera.Pitch:F5} hp={_combat.PlayerHealth:F3} shield={_combat.PlayerShield:F3} ammo={_combat.CurrentAmmo} reloading={(_combat.IsReloading ? 1 : 0)} hits={_combat.TargetImpactCount} kills={_combat.TotalKills} alive={_combat.AliveEnemyCount} result={result} uplink={(_combat.AtTransmissionStage ? 1 : 0)} targets={targets}"));
        }


        public override void PostDrawTiles()
        {
            if (Main.dedServ || Main.gameMenu || !AetherfallState.IsActive)
            {
                _sceneRenderedThisFrame = false;
                return;
            }

            GraphicsDevice gd = Main.graphics?.GraphicsDevice;
            if (gd == null || gd.IsDisposed)
            {
                _sceneRenderedThisFrame = false;
                return;
            }

            SyncGraphicsDevice(gd);
            if (_gpuInitFailed)
            {
                _sceneRenderedThisFrame = false;
                return;
            }

            bool stateSaved = false;
            bool targetSwitched = false;
            RenderTargetBinding[] prevTargets = null;
            Viewport prevViewport = default;
            Rectangle prevScissor = default;
            BlendState prevBlend = null;
            DepthStencilState prevDepth = null;
            RasterizerState prevRaster = null;
            SamplerState prevSampler0 = null;
            Texture prevTexture0 = null;

            try
            {
                if (!EnsureGpuResources(gd))
                {
                    _sceneRenderedThisFrame = false;
                    return;
                }

                prevTargets = gd.GetRenderTargets();
                prevViewport = gd.Viewport;
                prevScissor = gd.ScissorRectangle;
                prevBlend = gd.BlendState;
                prevDepth = gd.DepthStencilState;
                prevRaster = gd.RasterizerState;
                prevSampler0 = gd.SamplerStates[0];
                prevTexture0 = gd.Textures[0];
                stateSaved = true;

                bool hasDepth = _activeDepthFormat != DepthFormat.None;
                float aspect = (float)_sceneTarget.Width / Math.Max(1, _sceneTarget.Height);
                // The scene and its compass must share the player's vertical lens,
                // including the first frame and live changes while the 3D view is paused.
                float configuredFov = AetherfallConfig.Instance?.FieldOfView ?? 72f;
                _camera.FieldOfViewDeg = float.IsFinite(configuredFov) ? Math.Clamp(configuredFov, 55f, 105f) : 72f;
                Matrix view = _camera.GetViewMatrix();
                Matrix proj = _camera.GetProjectionMatrix(aspect, _props);
                int qualityTier = AetherfallConfig.Instance?.QualityTier ?? 2;
                bool highDetail = qualityTier >= 1;
                bool storm = AetherfallConfig.Instance?.StormWeather ?? true;
                float lightning = storm ? CanyonStorm.Lightning(_elapsedWorldTime) : 0f;
                CanyonWetStone wetStone = SelectWetStone(qualityTier);
                CanyonValleyFog valleyFog = highDetail && hasDepth ? _valleyFog : null;
                _assets.UpdateDynamicMaterials(_elapsedWorldTime, qualityTier);
                CanyonStorm.LightStone(_terrainEffect, storm, lightning, highDetail,
                    new Vector3(0.46f, 0.41f, 0.49f), 32f, 206f, new Vector3(0.44f, 0.35f, 0.45f), ground: true);
                CanyonStorm.LightStone(_stoneEffect, storm, lightning, highDetail,
                    new Vector3(0.40f, 0.34f, 0.44f), 58f, 225f, AetherfallRendererAssets.TwilightFogColorVec, ground: false);
                CanyonStorm.LightSurface(_foliageEffect, storm, lightning,
                    new Vector3(0.52f, 0.48f, 0.50f), 58f, 225f, AetherfallRendererAssets.TwilightFogColorVec);
                CanyonStorm.LightSurface(_waterEffect, storm, lightning,
                    new Vector3(0.40f, 0.34f, 0.44f), 58f, 225f, AetherfallRendererAssets.TwilightFogColorVec);

                targetSwitched = true;
                var sceneRect = new Rectangle(0, 0, _sceneTarget.Width, _sceneTarget.Height);
                bool gateWarning = _combat.OpeningPhase is CanyonOpeningPhase.Warning or CanyonOpeningPhase.Relay;
                bool gateSecured = _combat.OpeningPhase >= CanyonOpeningPhase.Advance;
                _terrain.LightBloom.Prepare(gd, sceneRect, _camera.Position, view, proj, qualityTier,
                    _elapsedWorldTime, _props, _sky, AetherfallState.FirePulseTimer / 0.14f, storm, gateWarning, gateSecured,
                    sanctuaryPurify: _combat.SanctuaryPurify);
                // The reflected eye is across the lake plane, not beside the plinth.
                // Its original depth distribution remains correct (and retains depth-16 precision).
                bool lakeReflected = hasDepth && qualityTier == 2 &&
                    _terrain.Reflection.Render(gd, _sceneTarget.Width, _sceneTarget.Height, _camera.Position,
                        view, _camera.GetProjectionMatrix(aspect), _elapsedWorldTime, _terrain, _props, _sky, _assets, _terrainEffect,
                        _stoneEffect, _foliageEffect, _unlitPropEffect, storm, lightning, wetStone);

                UnbindTextureFromSamplers(gd, _sceneTarget);
                gd.SetRenderTarget(_sceneTarget);
                gd.Viewport = new Viewport(0, 0, _sceneTarget.Width, _sceneTarget.Height);
                gd.ScissorRectangle = new Rectangle(0, 0, _sceneTarget.Width, _sceneTarget.Height);

                ClearOptions clearFlags = hasDepth
                    ? ClearOptions.Target | ClearOptions.DepthBuffer
                    : ClearOptions.Target;
                gd.Clear(clearFlags, AetherfallRendererAssets.TwilightFogColorRgb, 1.0f, 0);

                // Pass 0: Twilight atmospheric sky dome, stars, sun + crepuscular beams, dual-deck clouds, distant ridges
                _sky.Draw(gd, _camera.Position, view, proj, _elapsedWorldTime, enableHighDetail: highDetail,
                    runtimeCloudTexture: _assets.CloudRuntimeTexture, storm: storm, lightning: lightning);

                // Pass 1: Opaque textured canyon terrain (baked sun shadows + crevice AO + strata detail)
                _terrainEffect.World = Matrix.Identity;
                _terrainEffect.View = view;
                _terrainEffect.Projection = proj;
                _terrainEffect.Alpha = 1.0f;

                gd.BlendState = BlendState.Opaque;
                gd.DepthStencilState = DepthStencilState.Default;
                gd.RasterizerState = RasterizerState.CullCounterClockwise;
                gd.SamplerStates[0] = qualityTier == 2 ? SamplerState.AnisotropicWrap : SamplerState.LinearWrap;

                foreach (EffectPass pass in _terrainEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _terrain.DrawTerrain(gd, view * proj);
                }
                if (hasDepth)
                    _terrain.DrawLoam(gd, _terrainEffect, _assets.MossAndGravelTexture);

                // Pass 2: Static 3D canyon landmarks (Northern Temple, Beacon, Valley Ruins, Pine Forest, Boulders)
                wetStone?.Prepare(view, proj, _camera.Position, _stoneEffect, storm, lightning);
                _props.DrawOpaqueProps(gd, _stoneEffect, _foliageEffect, _unlitPropEffect, view, proj, _elapsedWorldTime,
                    groundCover: highDetail, softNeedles: highDetail, wetStone: wetStone,
                    lowTierPurify: qualityTier == 0 ? _combat.SanctuaryPurify : 0f, storm: storm, lightning: lightning);
                _props.Approach.Draw(gd, _unlitPropEffect, view, proj, _elapsedWorldTime,
                    gateWarning, gateSecured, _assets.StoneRuinTexture);

                // Pass 3: Ground contact shadow discs & cascading canyon waterfall
                _props.DrawTranslucentProps(gd, _unlitPropEffect, _waterEffect, view, proj, _elapsedWorldTime);

                // Pass 4: Animated twilight lake water with shoreline foam & caustic shimmer
                gd.BlendState = BlendState.NonPremultiplied;
                gd.DepthStencilState = DepthStencilState.DepthRead;
                gd.RasterizerState = RasterizerState.CullNone;
                gd.SamplerStates[0] = SamplerState.LinearWrap;

                _waterEffect.World = Matrix.Identity;
                _waterEffect.View = view;
                _waterEffect.Projection = proj;
                _waterEffect.PreferPerPixelLighting = highDetail;
                _waterEffect.Alpha = 0.88f;

                foreach (EffectPass pass in _waterEffect.CurrentTechnique.Passes)
                {
                    pass.Apply();
                    _terrain.DrawWaterAnimated(gd, _elapsedWorldTime);
                }
                _waterEffect.Alpha = 1.0f;
                if (lakeReflected)
                    _terrain.Reflection.DrawSurface(gd, _camera.Position, view, proj, _terrain);

                // Use the older ribbons when the device cannot load the basin fog effect.
                if (highDetail && valleyFog == null)
                {
                    _sky.DrawValleyMist(gd, view, proj, _elapsedWorldTime, storm: storm, lightning: lightning);
                }
                if (qualityTier == 2 && !storm)
                    _terrain.Dust.Draw(gd, _camera.Position, view, proj, _elapsedWorldTime);

                // Pass 5: Dynamic 3D combat entities (Sentinels, Boss, Plasma Orbs, Shot Tracers)
                _combat.DrawWorldCombat3D(gd, view, proj, _elapsedWorldTime);
                if (qualityTier == 2 && hasDepth)
                    _terrain.DrawSunMist(gd, _camera.Position, _camera.Forward, view, proj, storm, lightning);
                if (valleyFog?.TryDraw(gd, _camera.Position, view, proj, _elapsedWorldTime, storm, lightning, qualityTier) == false)
                    _sky.DrawValleyMist(gd, view, proj, _elapsedWorldTime, storm: storm, lightning: lightning);
                if (storm && hasDepth)
                    _terrain.Storm.Draw(gd, view, proj, _camera.Position, _elapsedWorldTime, lightning, qualityTier);

                // Pass 6: 3D First-person weapon viewmodel + muzzle flash (depth-cleared in view space)
                _combat.DrawFirstPersonWeapon(gd, aspect, hasDepth, view, _camera.Position, _terrain.SunShadow,
                    _props.Approach, storm, lightning, _elapsedWorldTime, gateWarning, gateSecured);
                _terrain.LightBloom.Draw(gd, sceneRect);

                _sceneRenderedThisFrame = true;
            }
            catch (Exception ex)
            {
                _sceneRenderedThisFrame = false;
                _gpuInitFailed = true;
                _gpuErrorSummary = ex.Message;
                global::AetherfallFPS.AetherfallFPS.LogDiag($"PostDrawTiles M2 3D render error: {ex}");
            }
            finally
            {
                if (stateSaved && !gd.IsDisposed)
                {
                    gd.SetVertexBuffer(null);
                    gd.Indices = null;
                    gd.Textures[0] = null;

                    bool hasPrevTargets = prevTargets != null && prevTargets.Length > 0;
                    bool canRestorePrevTargets = hasPrevTargets;
                    if (hasPrevTargets)
                    {
                        for (int i = 0; i < prevTargets.Length; i++)
                        {
                            Texture rt = prevTargets[i].RenderTarget;
                            if (rt == null || rt.IsDisposed || !object.ReferenceEquals(rt.GraphicsDevice, gd))
                            {
                                canRestorePrevTargets = false;
                                break;
                            }
                        }
                    }

                    if (targetSwitched)
                    {
                        if (canRestorePrevTargets)
                        {
                            for (int i = 0; i < prevTargets.Length; i++)
                                UnbindTextureFromSamplers(gd, prevTargets[i].RenderTarget);
                            gd.SetRenderTargets(prevTargets);
                            gd.Viewport = prevViewport;
                            gd.ScissorRectangle = prevScissor;
                        }
                        else
                        {
                            gd.SetRenderTarget(null);
                            if (!hasPrevTargets)
                            {
                                gd.Viewport = prevViewport;
                                gd.ScissorRectangle = prevScissor;
                            }
                            else
                            {
                                gd.ScissorRectangle = gd.Viewport.Bounds;
                            }
                        }
                    }

                    if (prevBlend != null && !prevBlend.IsDisposed)
                        gd.BlendState = prevBlend;
                    if (prevDepth != null && !prevDepth.IsDisposed)
                        gd.DepthStencilState = prevDepth;
                    if (prevRaster != null && !prevRaster.IsDisposed)
                        gd.RasterizerState = prevRaster;
                    if (prevSampler0 != null && !prevSampler0.IsDisposed)
                        gd.SamplerStates[0] = prevSampler0;
                    if (prevTexture0 != null &&
                        !prevTexture0.IsDisposed &&
                        object.ReferenceEquals(prevTexture0.GraphicsDevice, gd) &&
                        !object.ReferenceEquals(prevTexture0, _sceneTarget) &&
                        (!canRestorePrevTargets || !IsTextureInRenderTargets(prevTexture0, prevTargets)))
                        gd.Textures[0] = prevTexture0;
                }
            }
        }

        private bool EnsureGpuResources(GraphicsDevice gd)
        {
            if (_gpuInitFailed)
                return false;

            float renderScale = Math.Clamp(AetherfallConfig.Instance?.GetRenderScale() ?? 0.75f, 0.35f, 1.0f);
            Viewport vp = GetActiveViewport();
            PresentationParameters pp = gd.PresentationParameters;
            if (vp.Width <= 0 || vp.Height <= 0 ||
                (pp != null && (pp.BackBufferWidth <= 0 || pp.BackBufferHeight <= 0)))
                return false;

            if (renderScale == 1f && !OperatingSystem.IsAndroid() && !OperatingSystem.IsIOS())
            {
                const float fullHdPixels = 1920f * 1080f;
                float sampleBudget = MathF.Sqrt(fullHdPixels / ((float)vp.Width * vp.Height));
                renderScale = Math.Clamp(sampleBudget, 1f, 1.50f);
            }
            const int maxTargetSide = 2048;
            renderScale = MathF.Min(renderScale, (float)maxTargetSide / Math.Max(vp.Width, vp.Height));
            int targetW = Math.Clamp((int)MathF.Round(vp.Width * renderScale), 64, maxTargetSide);
            int targetH = Math.Clamp((int)MathF.Round(vp.Height * renderScale), 64, maxTargetSide);

            _lastRenderWidth = targetW;
            _lastRenderHeight = targetH;
            _lastRenderScale = renderScale;

            bool bestQuality = (AetherfallConfig.Instance?.QualityTier ?? 2) == 2;
            if (bestQuality && !_exposureTried)
            {
                _exposureTried = true;
                try
                {
                    var mod = global::AetherfallFPS.AetherfallFPS.Instance;
                    _exposure = new CanyonExposure(gd, mod.GetFileBytes(CanyonExposure.AssetPath));
                }
                catch (Exception ex)
                {
                    global::AetherfallFPS.AetherfallFPS.LogDiag($"Exposure effect unavailable: {ex.Message}");
                }
            }

            int samples = bestQuality ? 2 : 0;
            bool hdr = bestQuality && _exposure != null;
            if (_sceneTarget == null ||
                _sceneTarget.IsDisposed ||
                _sceneTarget.IsContentLost ||
                _sceneTarget.Width != targetW ||
                _sceneTarget.Height != targetH ||
                _sceneSampleRequest != samples ||
                _sceneHdrRequest != hdr)
            {
                if (_sceneTarget != null)
                {
                    UnbindTextureFromSamplers(gd, _sceneTarget);
                    _sceneTarget.Dispose();
                    _sceneTarget = null;
                }
                _sceneTarget = CreateSceneRenderTarget(gd, targetW, targetH, samples, hdr);
                if (_sceneTarget == null)
                    return false;
                _sceneSampleRequest = samples;
                _sceneHdrRequest = hdr;
            }

            if (_assets == null)
            {
                var assets = new AetherfallRendererAssets();
                assets.Build(gd);
                _assets = assets;
            }

            if (_sky == null)
            {
                var sky = new TwilightSkyRenderer();
                sky.Build(gd);
                _sky = sky;
            }

            if (_terrain == null)
            {
                _terrain = new CanyonTerrain();
                _props = new CanyonPropsBuilder();
                _terrain.Build(gd, _props);
            }

            if (_combat == null)
            {
                var combat = new AetherfallCombatSystem();
                combat.Build(gd);
                _combat = combat;
            }

            if (_terrainEffect == null || _terrainEffect.IsDisposed)
            {
                _terrainEffect = AetherfallRendererAssets.CreateLitWorldEffect(gd, _assets.TerrainDetailTexture, textured: true);
                _terrainEffect.FogStart = 32f;
                _terrainEffect.FogEnd = 206f;
                _terrainEffect.FogColor = new Vector3(0.44f, 0.35f, 0.45f);
                _terrainEffect.SpecularColor = Vector3.Zero;
                _terrainEffect.AmbientLightColor = new Vector3(0.46f, 0.41f, 0.49f);
            }

            if (_waterEffect == null || _waterEffect.IsDisposed)
            {
                _waterEffect = AetherfallRendererAssets.CreateLitWorldEffect(gd, _assets.WaterSurfaceTexture, textured: true);
                _waterEffect.DirectionalLight0.SpecularColor = new Vector3(0.74f, 0.52f, 0.34f);
                _waterEffect.SpecularColor = new Vector3(0.67f, 0.51f, 0.36f);
                _waterEffect.SpecularPower = 44f;
            }

            if (_stoneEffect == null || _stoneEffect.IsDisposed)
                _stoneEffect = AetherfallRendererAssets.CreateLitWorldEffect(gd, _assets.StoneRuinTexture, textured: true);

            if (_foliageEffect == null || _foliageEffect.IsDisposed)
            {
                // Slightly brighter ambient bounce on foliage so twilight pines keep rich needle definition
                _foliageEffect = AetherfallRendererAssets.CreateLitWorldEffect(gd, _assets.TerrainDetailTexture, textured: true);
                _foliageEffect.AmbientLightColor = new Vector3(0.52f, 0.48f, 0.50f);
            }

            if (_unlitPropEffect == null || _unlitPropEffect.IsDisposed)
            {
                _unlitPropEffect = new BasicEffect(gd)
                {
                    VertexColorEnabled = true,
                    TextureEnabled = false,
                    LightingEnabled = false,
                    FogEnabled = true,
                    FogColor = AetherfallRendererAssets.TwilightFogColorVec,
                    FogStart = 58f,
                    FogEnd = 225f
                };
            }

            EnsureCinematicEffects(gd, AetherfallConfig.Instance?.QualityTier ?? 2);
            return true;
        }

        private CanyonWetStone SelectWetStone(int qualityTier)
        {
            return qualityTier == 2 && !(AetherfallConfig.Instance?.BasicWetStone ?? false) ? _wetStone : null;
        }

        private void EnsureCinematicEffects(GraphicsDevice gd, int qualityTier)
        {
            if (qualityTier < 1)
                return;

            // Some drivers terminate inside native shader creation, before a managed catch can run.
            // Opting out must therefore skip the asset read and constructor, not just its draw.
            if (!_wetStoneTried && !(AetherfallConfig.Instance?.BasicWetStone ?? false))
            {
                _wetStoneTried = true;
                try
                {
                    var mod = global::AetherfallFPS.AetherfallFPS.Instance;
                    _wetStone = new CanyonWetStone(gd, mod.GetFileBytes(CanyonWetStone.AssetPath), _assets);
                }
                catch (Exception ex)
                {
                    global::AetherfallFPS.AetherfallFPS.LogDiag($"Wet stone effect unavailable: {ex.Message}");
                }
            }

            if (!_valleyFogTried)
            {
                _valleyFogTried = true;
                try
                {
                    var mod = global::AetherfallFPS.AetherfallFPS.Instance;
                    _valleyFog = new CanyonValleyFog(gd, mod.GetFileBytes(CanyonValleyFog.AssetPath));
                }
                catch (Exception ex)
                {
                    global::AetherfallFPS.AetherfallFPS.LogDiag($"Valley fog effect unavailable: {ex.Message}");
                }
            }
        }

        private RenderTarget2D CreateSceneRenderTarget(GraphicsDevice gd, int width, int height, int samples, bool hdr)
        {
            if (hdr)
            {
                try
                {
                    var hdrTarget = new RenderTarget2D(gd, width, height, false, SurfaceFormat.HalfVector4,
                        DepthFormat.Depth24, 0, RenderTargetUsage.DiscardContents);
                    _activeDepthFormat = DepthFormat.Depth24;
                    global::AetherfallFPS.AetherfallFPS.LogDiag($"Created 3D RenderTarget {width}x{height} with {hdrTarget.Format}, {hdrTarget.MultiSampleCount} MSAA samples.");
                    return hdrTarget;
                }
                catch (Exception ex)
                {
                    global::AetherfallFPS.AetherfallFPS.LogDiag($"Floating point target unavailable ({ex.Message}); trying Color.");
                }
            }

            if (samples > 0)
            {
                try
                {
                    var antialiased = new RenderTarget2D(gd, width, height, false, SurfaceFormat.Color,
                        DepthFormat.Depth24, samples, RenderTargetUsage.DiscardContents);
                    _activeDepthFormat = DepthFormat.Depth24;
                    global::AetherfallFPS.AetherfallFPS.LogDiag($"Created 3D RenderTarget {width}x{height} with Depth24, {antialiased.MultiSampleCount} MSAA samples.");
                    return antialiased;
                }
                catch (Exception ex)
                {
                    global::AetherfallFPS.AetherfallFPS.LogDiag($"MSAA target unavailable ({ex.Message}); trying single sample.");
                }
            }

            try
            {
                var rt24 = new RenderTarget2D(
                    gd,
                    width,
                    height,
                    mipMap: false,
                    preferredFormat: SurfaceFormat.Color,
                    preferredDepthFormat: DepthFormat.Depth24,
                    preferredMultiSampleCount: 0,
                    usage: RenderTargetUsage.DiscardContents);
                _activeDepthFormat = DepthFormat.Depth24;
                global::AetherfallFPS.AetherfallFPS.LogDiag($"Created 3D RenderTarget {width}x{height} with Depth24.");
                return rt24;
            }
            catch (Exception ex24)
            {
                global::AetherfallFPS.AetherfallFPS.LogDiag(
                    $"Depth24 RenderTarget creation failed ({ex24.Message}); falling back to Depth16.");
            }

            try
            {
                var rt16 = new RenderTarget2D(
                    gd,
                    width,
                    height,
                    mipMap: false,
                    preferredFormat: SurfaceFormat.Color,
                    preferredDepthFormat: DepthFormat.Depth16,
                    preferredMultiSampleCount: 0,
                    usage: RenderTargetUsage.DiscardContents);
                _activeDepthFormat = DepthFormat.Depth16;
                global::AetherfallFPS.AetherfallFPS.LogDiag($"Created 3D RenderTarget {width}x{height} with Depth16 fallback.");
                return rt16;
            }
            catch (Exception ex16)
            {
                _activeDepthFormat = DepthFormat.None;
                _gpuInitFailed = true;
                _gpuErrorSummary = $"RenderTarget init failed: {ex16.Message}";
                global::AetherfallFPS.AetherfallFPS.LogDiag(_gpuErrorSummary);
                return null;
            }
        }

        public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
        {
            if (Main.dedServ || Main.gameMenu || layers == null)
                return;

            if (!AetherfallState.IsActive)
            {
                if (!(AetherfallConfig.Instance?.ShowEntryButton ?? true))
                    return;

                int quickInsert = layers.FindIndex(l => l != null && l.Name == "Vanilla: Mouse Text");
                if (quickInsert < 0)
                    quickInsert = layers.Count;

                layers.Insert(quickInsert, new LegacyGameInterfaceLayer(
                    "AetherfallFPS: 2D Quick Enter Button",
                    Draw2DQuickEnterButton,
                    InterfaceScaleType.None));
                return;
            }

            if (!_loggedInterfaceLayers)
            {
                _loggedInterfaceLayers = true;
                var names = new List<string>(layers.Count);
                for (int i = 0; i < layers.Count; i++)
                {
                    if (layers[i] != null)
                        names.Add(layers[i].Name);
                }
                global::AetherfallFPS.AetherfallFPS.LogDiag($"Active InterfaceLayers ({names.Count}): {string.Join(", ", names)}");
            }

            int keptCount = 0;
            for (int i = 0; i < layers.Count; i++)
            {
                GameInterfaceLayer layer = layers[i];
                if (layer == null)
                    continue;

                bool keep =
                    string.Equals(layer.Name, "Vanilla: Player Chat", StringComparison.Ordinal) ||
                    (string.Equals(layer.Name, "Vanilla: Cursor", StringComparison.Ordinal) &&
                     (AetherfallState.IsPaused || Main.drawingPlayerChat));

                layer.Active = keep;
                if (keep)
                    keptCount++;
            }

            _lastActiveLayerCount = keptCount + 1;

            int insertIndex = layers.FindIndex(l => l != null && l.Name == "Vanilla: Player Chat");
            if (insertIndex < 0)
                insertIndex = layers.Count;

            layers.Insert(insertIndex, new LegacyGameInterfaceLayer(
                "AetherfallFPS: 3D Viewport & HUD",
                Draw3DViewportAndHud,
                InterfaceScaleType.None));
        }

        private bool Draw2DQuickEnterButton()
        {
            if (AetherfallState.IsActive || Main.drawingPlayerChat || Main.playerInventory || Main.ingameOptionsWindow)
                return true;

            SpriteBatch sb = Main.spriteBatch;
            Texture2D pixel = TextureAssets.MagicPixel?.Value;
            var font = FontAssets.MouseText?.Value;
            if (sb == null || pixel == null || font == null)
                return true;

            // Render in explicit Matrix.Identity viewport space so hit-box matches visual pixels 1:1
            sb.End();
            sb.Begin(
                SpriteSortMode.Deferred,
                BlendState.AlphaBlend,
                SamplerState.LinearClamp,
                DepthStencilState.None,
                RasterizerState.CullCounterClockwise,
                null,
                Matrix.Identity);

            DrawActionButton(sb, pixel, font, _btnEnter3DRect, "ENTER 3D [F8]", new Color(242, 184, 102, 240), active: false);
            return true;
        }

        private bool Draw3DViewportAndHud()
        {
            if (!AetherfallState.IsActive)
                return true;

            SpriteBatch sb = Main.spriteBatch;
            if (sb == null)
                return true;

            Viewport vp = GetActiveViewport();
            int screenW = Math.Max(1, vp.Width);
            int screenH = Math.Max(1, vp.Height);
            Rectangle fullScreen = new(0, 0, screenW, screenH);

            sb.End();
            Texture2D pixel = (_assets?.WhitePixel != null && !_assets.WhitePixel.IsDisposed)
                ? _assets.WhitePixel
                : TextureAssets.MagicPixel?.Value;
            bool sceneReady = _sceneRenderedThisFrame && _sceneTarget != null && !_sceneTarget.IsDisposed && !_sceneTarget.IsContentLost;
            bool graded = false;
            if (sceneReady && _sceneTarget.Format == SurfaceFormat.HalfVector4 && _exposure != null)
            {
                try
                {
                    bool storm = AetherfallConfig.Instance?.StormWeather ?? true;
                    _exposure.Draw(_sceneTarget.GraphicsDevice, _sceneTarget, storm, storm ? CanyonStorm.Lightning(_elapsedWorldTime) : 0f);
                    graded = true;
                }
                catch (Exception ex)
                {
                    global::AetherfallFPS.AetherfallFPS.LogDiag($"Exposure pass failed, reverting to standard compositing: {ex.Message}");
                    _exposure.Dispose();
                    _exposure = null;
                }
            }
            if (!graded)
            {
                sb.Begin(SpriteSortMode.Deferred, BlendState.Opaque, SamplerState.LinearClamp,
                    DepthStencilState.None, RasterizerState.CullCounterClockwise, null, Matrix.Identity);
                if (sceneReady)
                    sb.Draw(_sceneTarget, fullScreen, Color.White);
                else if (pixel != null)
                    sb.Draw(pixel, fullScreen, AetherfallRendererAssets.TwilightFogColorRgb);
                sb.End();
            }

            sb.Begin(
                SpriteSortMode.Deferred,
                BlendState.AlphaBlend,
                SamplerState.LinearClamp,
                DepthStencilState.None,
                RasterizerState.CullCounterClockwise,
                null,
                Matrix.Identity);

            if (pixel != null)
            {
                // A resize can happen between UpdateUI and Draw; get geometry for this viewport.
                int safePad = AetherfallConfig.Instance?.SafeAreaPaddingPx ?? 56;
                TouchControlLayout layout = TouchControlLayout.Compute(screenW, screenH, safePad);
                int hudInset = CanyonHudLayout.ReadOnlyInset(screenW, safePad, _lastInputState.UsingTouch);

                DrawTwilightVignetteAndDamage(sb, fullScreen);
                DrawInteractiveTouchControls(sb, pixel, layout);
                DrawCrosshairAndHitmarker(sb, pixel, screenW, screenH);
                DrawObjectiveAndCompassHud(sb, pixel, screenW, screenH, layout, hudInset);
                DrawCombatStatusBars(sb, pixel, screenW, screenH, hudInset);

                if (AetherfallConfig.Instance?.ShowPerfHud ?? true)
                {
                    DrawPerfHud(sb, pixel, screenW, layout, hudInset);
                }

                if (_gpuInitFailed)
                {
                    DrawGpuErrorBanner(sb, pixel, screenW, screenH, layout.QualityButton.Bottom);
                }
                else if (AetherfallState.IsPaused)
                {
                    DrawPauseOverlay(sb, pixel, screenW, screenH, layout.QualityButton.Bottom);
                }
                DrawTopRightActionButtons(sb, pixel, layout);
            }

            return true;
        }

        private void DrawTwilightVignetteAndDamage(SpriteBatch sb, Rectangle screen)
        {
            Texture2D falloff = _assets?.LensFalloff;
            if (falloff == null || falloff.IsDisposed)
                return;

            sb.Draw(falloff, screen, new Color(16, 13, 27) * 0.22f);

            if (_combat == null || _combat.DamageFlashTimer <= 0f)
                return;

            float hit = Math.Clamp(_combat.DamageFlashTimer / 0.32f, 0f, 1f);
            Color impactColor = _combat.PlayerShield > 0f ? new Color(104, 203, 240) : new Color(240, 99, 55);
            sb.Draw(falloff, screen, impactColor * (0.48f * hit * hit));
            if (_combat.DamageBearing == Vector3.Zero) return;
            Vector2 direction = new(Vector3.Dot(_combat.DamageBearing, _camera.FlatRight),
                -Vector3.Dot(_combat.DamageBearing, _camera.FlatForward));
            float angle = MathF.Atan2(direction.Y, direction.X);
            float radius = Math.Clamp(screen.Height * 0.10f, 29f, 90f);
            Vector2 center = new(screen.Center.X, screen.Center.Y);
            // A short open arc leaves the crosshair clear and rotates with the player.
            for (int i = -3; i <= 3; i++)
            {
                float a = angle + i * 0.075f;
                Vector2 pos = center + new Vector2(MathF.Cos(a), MathF.Sin(a)) * radius;
                sb.Draw(_assets.WhitePixel, pos, null, impactColor * (MathF.Sqrt(hit) * (1f - 0.13f * Math.Abs(i))),
                    a + MathHelper.PiOver2, new Vector2(0.5f), new Vector2(radius * 0.083f, 3.5f),
                    SpriteEffects.None, 0f);
            }
        }

        private void DrawInteractiveTouchControls(SpriteBatch sb, Texture2D pixel, TouchControlLayout layout)
        {
            if (!_lastInputState.UsingTouch || AetherfallState.IsPaused)
                return;

            var font = FontAssets.MouseText?.Value;

            // 1. Live virtual left thumbstick (aligned 1:1 with InputManager.CurrentLayout & InputState)
            Vector2 center = _lastInputState.LeftStickActive ? _lastInputState.LeftStickCenter : layout.DefaultStickCenter;
            Vector2 knob = _lastInputState.LeftStickActive ? _lastInputState.LeftStickKnob : center;
            int r = (int)layout.StickRadius;

            Color stickBg = _lastInputState.LeftStickActive ? new Color(24, 22, 38, 118) : new Color(18, 16, 28, 72);
            Color stickRim = _lastInputState.LeftStickActive ? new Color(116, 236, 255, 195) : new Color(235, 214, 178, 110);
            Color knobCol = _lastInputState.LeftStickActive ? new Color(116, 240, 255, 215) : new Color(248, 206, 138, 130);

            int outerX = (int)center.X - r;
            int outerY = (int)center.Y - r;
            DrawRect(sb, pixel, outerX, outerY, r * 2, r * 2, stickBg);
            DrawRectOutline(sb, pixel, outerX, outerY, r * 2, r * 2, 2, stickRim);

            // Crosshair guide lines inside thumbstick pad
            DrawRect(sb, pixel, (int)center.X - r + 14, (int)center.Y, r * 2 - 28, 1, new Color(255, 255, 255, 36));
            DrawRect(sb, pixel, (int)center.X, (int)center.Y - r + 14, 1, r * 2 - 28, new Color(255, 255, 255, 36));

            // Show the full thumb travel inside the pad. A fixed 44px knob used to
            // fill almost the entire short-screen pad, then paint over nearby HUD.
            // This is display-only; the sampled displacement/deadzone stay unchanged.
            int knobHalf = Math.Clamp((int)MathF.Round(22f * r / 76f), 4, 22);
            int travel = Math.Max(0, r - knobHalf - 2); // Keep the 2px rim visible.
            Vector2 delta = knob - center;
            // A resize can leave the previous frame's longer displacement in InputState.
            float extent = MathF.Max(layout.StickRadius, MathF.Max(MathF.Abs(delta.X), MathF.Abs(delta.Y)));
            Vector2 shift = extent > 0f ? delta * (travel / extent) : Vector2.Zero;
            int knobX = (int)center.X + (int)MathF.Round(shift.X) - knobHalf;
            int knobY = (int)center.Y + (int)MathF.Round(shift.Y) - knobHalf;
            DrawRect(sb, pixel, knobX, knobY, knobHalf * 2, knobHalf * 2, knobCol);
            DrawRectOutline(sb, pixel, knobX, knobY, knobHalf * 2, knobHalf * 2, 2, Color.White * 0.7f);

            // 2. Right-side combat buttons rendered 1:1 from InputManager.CurrentLayout
            if (font != null)
            {
                DrawActionButton(sb, pixel, font, layout.FireButton, "FIRE", new Color(255, 138, 86, 235), _lastInputState.FireButtonActive);
                DrawActionButton(sb, pixel, font, layout.JumpButton, "JUMP", new Color(110, 235, 180, 220), _lastInputState.JumpButtonActive);
                DrawActionButton(sb, pixel, font, layout.SprintButton, _lastInputState.SprintHeld ? "SPRINT ON" : "SPRINT", new Color(240, 202, 112, 215), _lastInputState.SprintHeld);

                // The same touch edge that reloads during combat replays a completed run.
                bool replay = _combat?.RunCompleted == true;
                bool waiting = !replay && _combat?.IsReloading == true;
                string reloadLabel = replay ? AetherfallCombatSystem.MissionLine("REPLAY", "重玩")
                    : waiting ? AetherfallCombatSystem.MissionLine("WAIT...", "装填中")
                    : AetherfallCombatSystem.MissionLine("RELOAD", "装填");
                DrawActionButton(sb, pixel, font, layout.ReloadButton, reloadLabel, new Color(102, 226, 250, 220), waiting);
            }
        }

        private void DrawCrosshairAndHitmarker(SpriteBatch sb, Texture2D pixel, int screenW, int screenH)
        {
            if (AetherfallState.IsPaused)
                return;

            int cx = screenW / 2;
            int cy = screenH / 2;

            float pulseT = _combat != null
                ? Math.Clamp(_combat.WeaponRecoil, 0f, 1f)
                : Math.Clamp(AetherfallState.FirePulseTimer / 0.14f, 0f, 1f);

            int gap = 6 + (int)MathF.Round(pulseT * 10f);
            int armLen = 9;
            int thickness = 2;

            Color mainColor = Color.Lerp(new Color(224, 248, 255, 235), new Color(255, 206, 120, 250), pulseT);
            Color shadowColor = new(14, 16, 24, 175);

            DrawRect(sb, pixel, cx - gap - armLen + 1, cy - thickness / 2 + 1, armLen, thickness, shadowColor);
            DrawRect(sb, pixel, cx + gap + 1, cy - thickness / 2 + 1, armLen, thickness, shadowColor);
            DrawRect(sb, pixel, cx - thickness / 2 + 1, cy - gap - armLen + 1, thickness, armLen, shadowColor);
            DrawRect(sb, pixel, cx - thickness / 2 + 1, cy + gap + 1, thickness, armLen, shadowColor);

            DrawRect(sb, pixel, cx - gap - armLen, cy - thickness / 2, armLen, thickness, mainColor);
            DrawRect(sb, pixel, cx + gap, cy - thickness / 2, armLen, thickness, mainColor);
            DrawRect(sb, pixel, cx - thickness / 2, cy - gap - armLen, thickness, armLen, mainColor);
            DrawRect(sb, pixel, cx - thickness / 2, cy + gap, thickness, armLen, mainColor);
            DrawRect(sb, pixel, cx - 1, cy - 1, 2, 2, mainColor);

            if (_combat != null && _combat.HitMarkerTimer > 0f)
            {
                float alpha = Math.Clamp(_combat.HitMarkerTimer / 0.18f, 0f, 1f);
                Color hmCol = _combat.HitMarkerKill
                    ? new Color(255, 96, 82, (int)(255 * alpha))
                    : new Color(255, 234, 142, (int)(245 * alpha));

                for (int d = 5; d <= 12; d += 2)
                {
                    DrawRect(sb, pixel, cx - d, cy - d, 2, 2, hmCol);
                    DrawRect(sb, pixel, cx + d, cy - d, 2, 2, hmCol);
                    DrawRect(sb, pixel, cx - d, cy + d, 2, 2, hmCol);
                    DrawRect(sb, pixel, cx + d, cy + d, 2, 2, hmCol);
                }
            }
        }

        private void DrawObjectiveAndCompassHud(SpriteBatch sb, Texture2D pixel, int screenW, int screenH,
            TouchControlLayout layout, int hudInset)
        {
            var font = FontAssets.MouseText?.Value;
            if (font == null || _combat == null)
                return;

            Rectangle lane = CanyonHudLayout.ObjectiveLane(screenW, layout.QualityButton.Left, layout.QualityButton.Bottom,
                AetherfallConfig.Instance?.ShowPerfHud ?? true, hudInset);
            if (_combat.RunCompleted)
            {
                if (_lastInputState.UsingTouch && layout.CompactCombatRow)
                {
                    var compactLane = layout.ReserveActionRow(lane, screenW, screenH);
                    // A short screen may suppress the performance block but still
                    // reserve its width. Reclaim it only to rescue a missing win hint.
                    if (compactLane.Width < 72 && compactLane.Height >= 18 && lane.Left > hudInset &&
                        lane.Y + 58 > Math.Min(layout.SprintButton.Y, layout.ReloadButton.Y))
                    {
                        var freeLane = new Rectangle(hudInset, lane.Y, lane.Right - hudInset, lane.Height);
                        compactLane = layout.ReserveActionRow(freeLane, screenW, screenH);
                    }
                    lane = compactLane;
                }
                DrawVictoryHud(sb, pixel, font, lane, layout, screenH, _lastInputState.UsingTouch);
                return; // The completed run no longer needs an active waypoint.
            }

            bool gateFight = !_combat.PlayerDefeated &&
                _combat.OpeningPhase is CanyonOpeningPhase.Warning or CanyonOpeningPhase.Skirmish;
            bool routeTravel = !_combat.PlayerDefeated &&
                _combat.OpeningPhase is CanyonOpeningPhase.Approach or CanyonOpeningPhase.Advance;
            bool inLakeBasin = _combat.OpeningPhase == CanyonOpeningPhase.Basin && _combat.CurrentWave == 1;
            bool liveBasin = inLakeBasin && !_combat.PlayerDefeated && _combat.AliveEnemyCount > 0;
            if (_lastInputState.UsingTouch)
            {
                // The unstacked performance block starts at y=12 and is 58px tall.
                // DrawPerfHud omits it if it would cover the pads. Don't make the
                // objective reserve this width when the block is hidden, regardless of phase.
                if (layout.CompactCombatRow && lane.Left > hudInset &&
                    lane.Y + 58 > Math.Min(layout.SprintButton.Y, layout.ReloadButton.Y))
                    lane = new Rectangle(hudInset, lane.Y, lane.Right - hudInset, lane.Height);
                lane = layout.ReserveActionRow(lane, screenW, screenH);
            }

            int combatTop = _lastInputState.UsingTouch
                ? Math.Min(layout.SprintButton.Y, layout.ReloadButton.Y)
                : int.MaxValue;
            if (_lastInputState.UsingTouch && liveBasin)
                lane = CanyonHudLayout.ReserveShortBasinBadge(lane, screenH, layout.QualityButton.Bottom,
                    Math.Min(layout.JumpButton.Left, layout.ReloadButton.Left), combatTop);

            int availableW = lane.Width;
            if (availableW < 60)
                return;

            bool compactTouch = _lastInputState.UsingTouch && layout.CompactCombatRow;
            string obj = compactTouch && _combat.PlayerDefeated ? AetherfallCombatSystem.MissionLine("AUTO-RESPAWNING", "正在自动重生")
                : compactTouch && _combat.AtTransmissionStage ? _combat.CompactTransmissionCopy
                : compactTouch && _combat.OpeningPhase == CanyonOpeningPhase.Relay ? AetherfallCombatSystem.MissionLine("SHOOT AMBER CORE", "击碎琥珀核心")
                : compactTouch && _combat.WardenChargeActive ? _combat.CompactWardenChargeCopy : _combat.ObjectiveText;
            AetherfallCombatSystem.ReceiverRange? receiverRange = compactTouch && _combat.AtTransmissionStage && !_combat.PlayerDefeated && !AetherfallState.IsPaused
                ? AetherfallCombatSystem.GetReceiverRange(AetherfallState.PlayerFeetPosition) : null;
            if (receiverRange.HasValue)
            {
                // On a short screen the horizontal waypoint alone cannot explain why
                // the link will not start directly above or below the receiver.
                obj = receiverRange.Value switch
                {
                    AetherfallCombatSystem.ReceiverRange.Above => AetherfallCombatSystem.MissionLine("DESCEND TO UPLINK", "下到光柱高度"),
                    AetherfallCombatSystem.ReceiverRange.Below => AetherfallCombatSystem.MissionLine("CLIMB TO UPLINK", "升到光柱高度"),
                    _ => obj
                };
            }
            Vector2 textSize = font.MeasureString(obj);
            int? rampAlive = _combat.OpeningPhase == CanyonOpeningPhase.Basin && _combat.CurrentWave == 2 &&
                _combat.AliveEnemyCount > 0 && !_combat.PlayerDefeated ? _combat.AliveEnemyCount : null;
            string shown = CanyonHudLayout.RampObjectiveCopy(obj, textSize.X, availableW, _lastInputState.UsingTouch,
                _combat.BasinHandoffSeconds, rampAlive);
            // Keep the two landmarks and directions legible on the single-row travel HUD.
            // Retain the full story line when shortening it would not increase the type size.
            if (compactTouch && routeTravel && textSize.X * MathF.Min(0.78f,
                (lane.Height - 4f) / MathF.Max(1f, textSize.Y)) > availableW - 24f)
                shown = _combat.OpeningPhase == CanyonOpeningPhase.Approach
                    ? AetherfallCombatSystem.MissionLine("GO BETWEEN LAMPS", "走到两灯之间")
                    : AetherfallCombatSystem.MissionLine("FOLLOW SIGNAL TO BASIN", "沿信号进盆地");
            // Preserve the live Wave 1 count at a readable size on the single-row HUD.
            // Keep the full directive whenever the available row height already limits its size.
            if (compactTouch && liveBasin && textSize.X * MathF.Min(0.70f,
                (lane.Height - 4f) / MathF.Max(1f, textSize.Y)) > availableW - 24f)
                shown = AetherfallCombatSystem.UsesChineseMissionText ? $"盆地剩 {_combat.AliveEnemyCount} 个"
                    : $"BASIN: {_combat.AliveEnemyCount} LEFT";
            // The single-row phone HUD cannot fit the long ramp-clear message.
            // Keep the destination and the same countdown without moving the controls.
            if (compactTouch && textSize.X * 0.70f > availableW - 24f && _combat.TempleHandoffSeconds is int templeSeconds)
                shown = AetherfallCombatSystem.UsesChineseMissionText ? $"神庙倒计时 {templeSeconds} 秒" : $"TEMPLE IN {templeSeconds}s";
            else if (compactTouch && AetherfallCombatSystem.UsesChineseMissionText && textSize.X * 0.70f > availableW - 24f &&
                _combat.CurrentWave == 3 && _combat.AliveEnemyCount > 0 && !_combat.WardenChargeActive &&
                !_combat.PlayerDefeated && !_combat.TempleCleared && _combat.OpeningPhase == CanyonOpeningPhase.Basin)
                // Keep a legible target and count instead of shrinking the long Chinese line to fit.
                shown = _combat.TryGetBossStatus(out _, out _) ? $"击破守卫 · 敌人×{_combat.AliveEnemyCount}"
                    : $"清除护卫×{_combat.AliveEnemyCount}";
            // On the single-row layout a full gate directive can shrink to a few
            // pixels high. Keep cover advice or the live count (including the incoming wing).
            if (compactTouch && gateFight &&
                (textSize.X * 0.70f > availableW - 24f ||
                 (_combat.OpeningPhase == CanyonOpeningPhase.Skirmish && AetherfallCombatSystem.UsesChineseMissionText)))
            {
                bool zh = AetherfallCombatSystem.UsesChineseMissionText;
                shown = _combat.OpeningPhase == CanyonOpeningPhase.Warning
                    ? (zh ? "伏击 · 找掩体" : "TAKE COVER")
                    : (zh ? $"清除斥候×{_combat.GateScoutsRemaining}" : $"SCOUTS: {_combat.GateScoutsRemaining} LEFT");
            }
            if (!ReferenceEquals(shown, obj))
            {
                obj = shown;
                textSize = font.MeasureString(obj);
            }
            float scale = MathF.Min(0.78f, (availableW - 24f) / MathF.Max(1f, textSize.X));
            Vector2 objSize = textSize * scale;
            int boxW = Math.Min(availableW, Math.Max(200, (int)MathF.Ceiling(objSize.X) + 24));
            int bx = lane.X + (availableW - boxW) / 2;
            int by = lane.Y;

            Color accent = _combat.OpeningPhase == CanyonOpeningPhase.Warning
                ? new Color(255, 125, 83, 235)
                : _combat.OpeningPhase == CanyonOpeningPhase.Advance
                ? new Color(110, 240, 178, 235)
                : new Color(235, 176, 102, 225);

            int boxH = 28;
            float textY = by + 5f;
            if (_lastInputState.UsingTouch && layout.CompactCombatRow)
            {
                boxH = lane.Height;
                scale = MathF.Min(scale, (boxH - 4f) / MathF.Max(1f, textSize.Y));
                objSize = textSize * scale;
                textY = by + (boxH - objSize.Y) * 0.5f;
            }
            if (_lastInputState.UsingTouch &&
                (_combat.OpeningPhase == CanyonOpeningPhase.Warning || _combat.OpeningPhase == CanyonOpeningPhase.Skirmish ||
                 _combat.WardenChargeActive) &&
                !_combat.PlayerDefeated && by + 70 > combatTop)
            {
                int r = Math.Max(22, (int)layout.StickRadius);
                var stick = new Rectangle((int)layout.DefaultStickCenter.X - r, (int)layout.DefaultStickCenter.Y - r, 2 * r, 2 * r);
                var aim = new Rectangle(screenW / 2 - 16, screenH / 2 - 16, 32, 32);
                bool Obstructs(Rectangle b) => b.Intersects(aim) || b.Intersects(stick) ||
                    b.Intersects(layout.FireButton) || b.Intersects(layout.JumpButton) ||
                    b.Intersects(layout.SprintButton) || b.Intersects(layout.ReloadButton);
                if (Obstructs(new Rectangle(bx, by, boxW, boxH)))
                {
                    Rectangle safe = CanyonHudLayout.TouchVictoryPanel(lane, screenH,
                        Math.Min(layout.JumpButton.Left, layout.ReloadButton.Left), combatTop, layout.QualityButton.Bottom, stick);
                    var row = new Rectangle(safe.X, safe.Y, safe.Width, Math.Min(boxH, safe.Height));
                    if (row.Width >= 148 && row.Height >= 18 && !Obstructs(row))
                    {
                        bx = row.X; by = row.Y; boxW = row.Width; boxH = row.Height;
                        if (textSize.X * 0.70f > boxW - 12f)
                        {
                            obj = _combat.WardenChargeActive ? _combat.CompactWardenChargeCopy
                                : _combat.OpeningPhase == CanyonOpeningPhase.Warning ? "SCOUTS: USE STONE COVER"
                                : $"CLEAR SCOUTS: {_combat.GateScoutsRemaining} LEFT";
                            textSize = font.MeasureString(obj);
                        }
                        scale = MathF.Min(0.78f, MathF.Min((boxW - 12f) / MathF.Max(1f, textSize.X),
                            (boxH - 4f) / MathF.Max(1f, textSize.Y)));
                        objSize = textSize * scale;
                        textY = by + (boxH - objSize.Y) * 0.5f;
                    }
                }
            }
            DrawRect(sb, pixel, bx, by, boxW, boxH, new Color(18, 16, 28, 170));
            DrawRect(sb, pixel, bx, by, boxW, 2, accent);
            Utils.DrawBorderStringFourWay(sb, font, obj, bx + (boxW - objSize.X) * 0.5f, textY, new Color(255, 236, 200), Color.Black, Vector2.Zero, scale);

            // Defeat has no actionable waypoint. Resume navigation with the fresh encounter.
            if (_combat.PlayerDefeated)
                return;

            // On very short touch viewports the lower compass/boss row would sit on the action pads.
            bool compassFits = lane.Y + 70 <= combatTop;
            if (!compassFits && !inLakeBasin)
            {
                // On short travel screens the normal compass cannot be drawn. Only signal
                // an off-screen turn; the banner's reserved 12px text gutter stays clear.
                bool seekReceiver = receiverRange == AetherfallCombatSystem.ReceiverRange.Outside;
                if (compactTouch && (routeTravel || seekReceiver) && boxH >= 16)
                {
                    Vector3 delta = _combat.GetPrimaryWaypointTarget(AetherfallState.PlayerFeetPosition) - _camera.Position;
                    delta.Y = 0f;
                    if (delta.LengthSquared() > 1f)
                    {
                        CompassCue turn = CanyonHudLayout.GetCompassCue(Vector3.Dot(_camera.FlatForward, delta),
                            Vector3.Dot(_camera.FlatRight, delta), _camera.FieldOfViewDeg,
                            screenW / (float)Math.Max(1, screenH), out _);
                        int x = bx + 5, y = by + boxH / 2;
                        if (turn == CompassCue.Behind)
                        {
                            Color rear = seekReceiver ? new Color(143, 220, 255) : new Color(255, 181, 129);
                            DrawBasinChevron(sb, pixel, x, y - 2, 0, 1, rear);
                            DrawBasinChevron(sb, pixel, x, y + 1, 0, 1, rear);
                        }
                        else if (turn is CompassCue.TurnLeft or CompassCue.TurnRight)
                            DrawBasinChevron(sb, pixel, x, y, turn == CompassCue.TurnLeft ? -1 : 1, 0,
                                seekReceiver ? new Color(143, 220, 255) : new Color(255, 219, 145));
                    }
                }
                if (_combat.OpeningPhase == CanyonOpeningPhase.Basin && _combat.CurrentWave == 3 &&
                    !_combat.PlayerDefeated && _combat.AliveEnemyCount > 0)
                {
                    bool bossAlive = _combat.TryGetBossStatus(out float compactHp, out float compactMax);
                    int combatLeft = Math.Min(layout.JumpButton.Left, layout.ReloadButton.Left);
                    Rectangle strip = CanyonHudLayout.CompactBossGauge(lane, screenH, combatLeft, combatTop);
                    if (strip.Width <= 0)
                        return;

                    if (bossAlive)
                    {
                        DrawRect(sb, pixel, strip.X, strip.Y, strip.Width, strip.Height, new Color(24, 14, 24, 195));
                        float ratio = Math.Clamp(compactHp / MathF.Max(1f, compactMax), 0f, 1f);
                        int fill = (int)((strip.Width - 4) * ratio);
                        if (fill > 0)
                            DrawRect(sb, pixel, strip.X + 2, strip.Bottom - 4, fill, 2, new Color(235, 84, 72, 235));
                        DrawRectOutline(sb, pixel, strip.X, strip.Y, strip.Width, strip.Height, 1, new Color(242, 194, 118, 210));
                        string label = CanyonHudLayout.CompactBossGaugeCopy(compactHp, compactMax);
                        Vector2 labelSize = font.MeasureString(label);
                        float labelScale = MathF.Min(0.60f, MathF.Min((strip.Width - 10f) / MathF.Max(1f, labelSize.X),
                            (strip.Height - 5f) / MathF.Max(1f, labelSize.Y)));
                        Utils.DrawBorderStringFourWay(sb, font, label, strip.X + (strip.Width - labelSize.X * labelScale) * 0.5f,
                            strip.Y + 1f, Color.White, Color.Black, Vector2.Zero, labelScale);
                    }
                    else
                    {
                        // After the Warden falls, reuse its safe row for the ordinary
                        // nearest-escort bearing, even when multiple escorts remain.
                        DrawCompactEscortCompass(sb, pixel, strip, screenW / (float)Math.Max(1, screenH));
                    }
                }
                return;
            }

            // Guide the same horizontal turn as before. The center-ray classification
            // was sampled in simulation and does not imply that the target is on-screen.
            CanyonWaypointSightline sightline = CanyonWaypointSightline.Unchecked;
            Vector3 playerPos = AetherfallState.PlayerFeetPosition;
            Vector3 target = _combat.GetHudWaypointTarget(playerPos, out sightline);
            Vector3 toTarget = target - _camera.Position;
            toTarget.Y = 0f;
            bool hasBearing = toTarget.LengthSquared() > 1f;
            float aspect = screenW / (float)Math.Max(1, screenH);
            CompassCue bearing = CompassCue.Ahead;
            if (hasBearing && (compassFits || sightline != CanyonWaypointSightline.Unchecked))
            {
                float forward = Vector3.Dot(_camera.FlatForward, toTarget);
                float right = Vector3.Dot(_camera.FlatRight, toTarget);
                bearing = CanyonHudLayout.GetCompassCue(forward, right, _camera.FieldOfViewDeg, aspect, out float offset);
                if (compassFits)
                    DrawCompassCue(sb, pixel, bx, by, boxW, bearing, offset);
            }

            if (compassFits && _combat.TryGetBossStatus(out float bossHp, out float bossMax))
            {
                int bossW = Math.Min(320, availableW);
                int bossX = bx + (boxW - bossW) / 2;
                int bossY = by + 48;
                float pct = Math.Clamp(bossHp / MathF.Max(1f, bossMax), 0f, 1f);

                DrawRect(sb, pixel, bossX, bossY, bossW, 18, new Color(24, 14, 24, 195));
                DrawRect(sb, pixel, bossX + 2, bossY + 2, (int)((bossW - 4) * pct), 14, new Color(235, 84, 72, 235));
                DrawRectOutline(sb, pixel, bossX, bossY, bossW, 18, 1, new Color(242, 194, 118, 210));
                bool chinese = AetherfallCombatSystem.UsesChineseMissionText;
                string bossLabel = chinese ? "神庙守卫" : "SANCTUARY WARDEN";
                Vector2 labelSize = font.MeasureString(bossLabel);
                float labelWidth = labelSize.X;
                float labelScale = MathF.Min(0.72f, (bossW - 10f) / MathF.Max(1f, labelWidth));
                if (chinese)
                    labelScale = MathF.Min(labelScale, 16f / MathF.Max(1f, labelSize.Y));
                Utils.DrawBorderStringFourWay(sb, font, bossLabel, bossX + (bossW - labelWidth * labelScale) * 0.5f, bossY + 1f, Color.White, Color.Black, Vector2.Zero, labelScale);
            }
            else if (inLakeBasin && sightline != CanyonWaypointSightline.Unchecked && hasBearing)
            {
                int combatLeft = Math.Min(layout.JumpButton.Left, layout.ReloadButton.Left);
                Rectangle badge = CanyonHudLayout.BasinSightlineBadge(lane, screenH, combatLeft, combatTop, compassFits);
                if (badge.Width > 0)
                {
                    BasinHudCue hudCue = CanyonHudLayout.BasinBlockedCue(bearing);
                    if (sightline == CanyonWaypointSightline.Clear)
                    {
                        Matrix viewProjection = _camera.GetViewMatrix() * _camera.GetProjectionMatrix(aspect, _props);
                        Vector4 clip = Vector4.Transform(new Vector4(target, 1f), viewProjection);
                        hudCue = CanyonHudLayout.BasinClearCue(bearing, clip);
                    }
                    DrawBasinSightlineHud(sb, pixel, font, badge, hudCue);
                }
            }
        }

        private void DrawCompactEscortCompass(SpriteBatch sb, Texture2D pixel, Rectangle strip, float aspect)
        {
            Vector3 toEscort = _combat.GetPrimaryWaypointTarget(AetherfallState.PlayerFeetPosition) - _camera.Position;
            toEscort.Y = 0f;
            if (toEscort.LengthSquared() <= 1f)
                return;

            float forward = Vector3.Dot(_camera.FlatForward, toEscort);
            float right = Vector3.Dot(_camera.FlatRight, toEscort);
            CompassCue cue = CanyonHudLayout.GetCompassCue(forward, right, _camera.FieldOfViewDeg, aspect, out float offset);
            DrawCompassCue(sb, pixel, strip.X, strip.Y + (strip.Height - 12) / 2, strip.Width, cue, offset, yOffset: 0);
        }

        private static void DrawBasinSightlineHud(SpriteBatch sb, Texture2D pixel, ReLogic.Graphics.DynamicSpriteFont font,
            Rectangle badge, BasinHudCue cue)
        {
            Color foreground = cue switch
            {
                BasinHudCue.Blocked or BasinHudCue.BlockedOffAxis => new Color(255, 222, 155),
                BasinHudCue.LineClear => new Color(169, 240, 218),
                _ => new Color(188, 225, 249)
            };
            DrawRect(sb, pixel, badge.X, badge.Y, badge.Width, badge.Height, new Color(14, 19, 25, 223));
            DrawRectOutline(sb, pixel, badge.X, badge.Y, badge.Width, badge.Height, 1, foreground * 0.58f);

            int sx = badge.X + 7;
            int sy = badge.Y + badge.Height / 2;
            // Solid line, divided line at a barrier, or a turn chevron.
            // Labels and silhouettes still distinguish them without relying on hue.
            if (cue is BasinHudCue.Blocked or BasinHudCue.BlockedOffAxis)
            {
                DrawRect(sb, pixel, sx, sy, 4, 2, foreground);
                DrawRect(sb, pixel, sx + 6, sy - 4, 2, 9, foreground);
                DrawRect(sb, pixel, sx + 10, sy, 4, 2, foreground);
            }
            else if (cue == BasinHudCue.LineClear)
            {
                DrawRect(sb, pixel, sx, sy, 14, 2, foreground);
            }
            else
            {
                int dx = cue == BasinHudCue.TurnLeft ? -1 : cue == BasinHudCue.TurnRight ? 1 : 0;
                int dy = cue == BasinHudCue.LookUp ? -1 : cue == BasinHudCue.LookDown ? 1 : 0;
                if (dx == 0 && dy == 0)
                {
                    // Two opposite heads accompany TURN AROUND / TURN TO MARKER.
                    DrawBasinChevron(sb, pixel, sx + 3, sy, -1, 0, foreground);
                    DrawBasinChevron(sb, pixel, sx + 10, sy, 1, 0, foreground);
                }
                else
                {
                    DrawBasinChevron(sb, pixel, sx + 7, sy, dx, dy, foreground);
                }
            }

            string label = CanyonHudLayout.BasinSightlineCopy(cue, badge.Width);
            Vector2 size = font.MeasureString(label);
            int textLeft = badge.X + 25;
            float available = badge.Right - textLeft - 5f;
            float scale = MathF.Min(0.68f, MathF.Min(available / MathF.Max(1f, size.X),
                (badge.Height - 3f) / MathF.Max(1f, size.Y)));
            Utils.DrawBorderStringFourWay(sb, font, label, textLeft + (available - size.X * scale) * 0.5f,
                badge.Y + (badge.Height - size.Y * scale) * 0.5f, foreground, Color.Black, Vector2.Zero, scale);
        }

        private static void DrawBasinChevron(SpriteBatch sb, Texture2D pixel, int x, int y,
            int dx, int dy, Color color)
        {
            DrawRect(sb, pixel, x + 2 * dx, y + 2 * dy, 2, 2, color);
            for (int i = 1; i <= 3; i++)
            {
                int px = x + (2 - i) * dx;
                int py = y + (2 - i) * dy;
                DrawRect(sb, pixel, px + i * dy, py - i * dx, 2, 2, color);
                DrawRect(sb, pixel, px - i * dy, py + i * dx, 2, 2, color);
            }
        }

        private static void DrawVictoryHud(SpriteBatch sb, Texture2D pixel, ReLogic.Graphics.DynamicSpriteFont font,
            Rectangle lane, TouchControlLayout layout, int screenH, bool usingTouch)
        {
            int combatLeft = Math.Min(layout.JumpButton.Left, layout.ReloadButton.Left);
            int combatTop = Math.Min(layout.SprintButton.Top, layout.ReloadButton.Top);
            int r = Math.Max(22, (int)layout.StickRadius);
            var homeStick = new Rectangle((int)layout.DefaultStickCenter.X - r, (int)layout.DefaultStickCenter.Y - r, 2 * r, 2 * r);
            // The single-row touch layout already reserves a terminal-safe band
            // left of the reticle, below the resting stick and above the status bars.
            bool compact = usingTouch && layout.CompactCombatRow;
            Rectangle panel = compact ? lane : usingTouch
                ? CanyonHudLayout.CompletedTouchVictoryPanel(lane, screenH, combatLeft, combatTop, layout.QualityButton.Bottom, homeStick)
                : CanyonHudLayout.VictoryPanel(lane, screenH, false, combatLeft, combatTop);
            if (panel.Width == 0 || (compact && (panel.Width < 72 || panel.Height < 18)))
                return;

            DrawRect(sb, pixel, panel.X, panel.Y, panel.Width, panel.Height, new Color(14, 22, 25, 222));
            DrawRectOutline(sb, pixel, panel.X, panel.Y, panel.Width, panel.Height, 1, new Color(105, 145, 134, 150));
            DrawRect(sb, pixel, panel.X, panel.Y + 3, 2, panel.Height - 6, new Color(160, 225, 188, 238));

            // Pausing hides the combat pad and disables the R/reload replay edge.
            // Leave the result visible, but let the pause overlay own the available actions.
            var (title, hint) = AetherfallState.IsPaused ? (AetherfallCombatSystem.MissionLine("CLEAR!", "已通关"), string.Empty)
                : compact ? (AetherfallCombatSystem.MissionLine("CLEAR! REPLAY/EXIT", "通关 · 重玩/退出"), string.Empty)
                : CanyonHudLayout.VictoryCopy(usingTouch, panel.Height);
            int bodyHeight = panel.Height - 6;
            int titleHeight = hint.Length == 0 ? bodyHeight : bodyHeight / 2;
            DrawVictoryLine(sb, font, panel, panel.Y + 3, titleHeight, title, new Color(229, 247, 225), 0.92f);
            if (hint.Length != 0)
                DrawVictoryLine(sb, font, panel, panel.Y + 3 + titleHeight, bodyHeight - titleHeight,
                    hint, new Color(215, 227, 219), 0.74f);
        }

        private static void DrawVictoryLine(SpriteBatch sb, ReLogic.Graphics.DynamicSpriteFont font,
            Rectangle panel, int rowY, int rowHeight, string text, Color tint, float maxScale)
        {
            Vector2 measured = font.MeasureString(text);
            float scale = MathF.Min(maxScale, MathF.Min((panel.Width - 16f) / MathF.Max(measured.X, 1f),
                (rowHeight - 1f) / MathF.Max(measured.Y, 1f)));
            Utils.DrawBorderStringFourWay(sb, font, text,
                panel.X + (panel.Width - measured.X * scale) * 0.5f,
                rowY + (rowHeight - measured.Y * scale) * 0.5f, tint, Color.Black, Vector2.Zero, scale);
        }

        private static void DrawCompassCue(SpriteBatch sb, Texture2D pixel, int boxX, int boxY, int boxW,
            CompassCue cue, float offset, int yOffset = 32)
        {
            int w = Math.Min(180, boxW - 20);
            int x = boxX + (boxW - w) / 2;
            int y = boxY + yOffset;
            int center = x + w / 2;
            DrawRect(sb, pixel, x, y, w, 12, new Color(15, 17, 26, 223));
            DrawRectOutline(sb, pixel, x, y, w, 12, 1, new Color(116, 130, 147, 166));
            DrawRect(sb, pixel, center, y + 2, 1, 8, new Color(189, 205, 218, 150));

            int mx = center + (int)MathF.Round(offset * (w / 2 - 8));
            int my = y + 5;
            if (cue == CompassCue.Ahead)
            {
                Color active = new(127, 241, 255);
                DrawRect(sb, pixel, mx - 4, my - 1, 9, 3, active);
                DrawRect(sb, pixel, mx - 2, my - 3, 5, 7, active);
            }
            else if (cue == CompassCue.Behind)
            {
                // Double down-chevron stays centered when the objective is directly behind.
                Color turnBack = new(255, 181, 129);
                for (int i = 0; i < 4; i++)
                {
                    DrawRect(sb, pixel, mx - i, my - i, 2, 2, turnBack);
                    DrawRect(sb, pixel, mx + i, my - i, 2, 2, turnBack);
                    DrawRect(sb, pixel, mx - i, my + 3 - i, 2, 2, turnBack);
                    DrawRect(sb, pixel, mx + i, my + 3 - i, 2, 2, turnBack);
                }
            }
            else
            {
                Color turn = new(255, 219, 145);
                int direction = cue == CompassCue.TurnLeft ? -1 : 1;
                for (int i = 0; i < 4; i++)
                {
                    int px = mx + direction * (2 - i);
                    DrawRect(sb, pixel, px, my - i, 2, 2, turn);
                    DrawRect(sb, pixel, px, my + i, 2, 2, turn);
                }
            }
        }

        private void DrawCombatStatusBars(SpriteBatch sb, Texture2D pixel, int screenW, int screenH, int hudInset)
        {
            var font = FontAssets.MouseText?.Value;
            if (font == null || _combat == null)
                return;

            // Bottom-left: Shield & HP bars
            var (leftX, barW, rightX, rightW) = CanyonHudLayout.StatusLane(screenW, _lastInputState.UsingTouch, hudInset);
            if (rightW == 0)
                return;
            int botY = screenH - 58;

            DrawRect(sb, pixel, leftX - 4, botY - 6, barW + 58, 52, new Color(16, 14, 26, 165));

            float shieldPct = Math.Clamp(_combat.PlayerShield / AetherfallCombatSystem.MaxShield, 0f, 1f);
            DrawRect(sb, pixel, leftX, botY, barW, 14, new Color(22, 34, 48, 200));
            DrawRect(sb, pixel, leftX + 1, botY + 1, (int)((barW - 2) * shieldPct), 12, new Color(84, 216, 245, 235));
            Utils.DrawBorderStringFourWay(sb, font, $"SHD {_combat.PlayerShield:F0}", leftX + barW + 8f, botY - 2f, new Color(156, 236, 255), Color.Black, Vector2.Zero, 0.74f);

            float hpPct = Math.Clamp(_combat.PlayerHealth / AetherfallCombatSystem.MaxHealth, 0f, 1f);
            int hpY = botY + 20;
            DrawRect(sb, pixel, leftX, hpY, barW, 16, new Color(46, 20, 24, 200));
            DrawRect(sb, pixel, leftX + 1, hpY + 1, (int)((barW - 2) * hpPct), 14, new Color(230, 96, 84, 235));
            Utils.DrawBorderStringFourWay(sb, font, $"HP {_combat.PlayerHealth:F0}", leftX + barW + 8f, hpY - 1f, new Color(255, 210, 198), Color.Black, Vector2.Zero, 0.76f);

            // Bottom-right: Weapon ammo bar (cleanly below FIRE & JUMP buttons)
            int rightY = screenH - 60;

            DrawRect(sb, pixel, rightX, rightY, rightW, 50, new Color(16, 14, 26, 170));
            DrawRect(sb, pixel, rightX, rightY, rightW, 2, new Color(96, 232, 255, 210));

            bool chinese = AetherfallCombatSystem.UsesChineseMissionText;
            string ammoText;
            // The next combat update, not a rounded 99.5%, actually refills the magazine.
            float reloadPercent = MathF.Min(99f, _combat.ReloadProgress * 100f);
            if (_combat.IsReloading)
            {
                ammoText = chinese ? $"装填中 {reloadPercent:F0}%" : $"RELOADING... {reloadPercent:F0}%";
            }
            else
            {
                ammoText = chinese ? $"以太卡宾枪  {_combat.CurrentAmmo:00}/{AetherfallCombatSystem.MagazineSize}"
                    : $"AETHER CARBINE  {_combat.CurrentAmmo:00}/{AetherfallCombatSystem.MagazineSize}";
            }
            // On a narrow phone spend the ammo row on the count or timed action,
            // not on a weapon name. Retain the full label wherever it comfortably fits.
            float ammoWidth = font.MeasureString(ammoText).X;
            if (_lastInputState.UsingTouch && ammoWidth * 0.70f > rightW - 18f)
            {
                ammoText = _combat.IsReloading
                    ? (chinese ? $"装填 {reloadPercent:F0}%"
                        : $"LOAD {reloadPercent:F0}%")
                    : (chinese ? $"弹量 {_combat.CurrentAmmo:00}/{AetherfallCombatSystem.MagazineSize}"
                        : $"AMMO {_combat.CurrentAmmo:00}/{AetherfallCombatSystem.MagazineSize}");
                ammoWidth = font.MeasureString(ammoText).X;
            }
            float ammoScale = MathF.Min(0.74f, MathF.Max(1f, rightW - 18f) / MathF.Max(1f, ammoWidth));
            string section = _combat.OpeningPhase == CanyonOpeningPhase.Basin ? $"Wave {_combat.CurrentWave}/3" : "Signal Gate";
            string killText = $"Kills: {_combat.TotalKills} | {section} | Shots: {AetherfallState.TotalShotsFired}";

            Utils.DrawBorderStringFourWay(sb, font, ammoText, rightX + 10f, rightY + 6f, new Color(216, 246, 255), Color.Black, Vector2.Zero, ammoScale);
            Utils.DrawBorderStringFourWay(sb, font, killText, rightX + 10f, rightY + 27f, new Color(224, 214, 194), Color.Black, Vector2.Zero, FitText(font, killText, rightW - 18, 0.68f));
        }

        private static float FitText(ReLogic.Graphics.DynamicSpriteFont font, string text, int width, float maxScale) =>
            MathF.Min(maxScale, MathF.Max(1f, width) / MathF.Max(1f, font.MeasureString(text).X));

        private void DrawTopRightActionButtons(SpriteBatch sb, Texture2D pixel, TouchControlLayout layout)
        {
            var font = FontAssets.MouseText?.Value;
            if (font == null)
                return;

            int qTier = AetherfallConfig.Instance?.QualityTier ?? 2;
            string qLabel = qTier switch { 0 => "Q:LOW", 1 => "Q:MED", _ => "Q:HIGH" };

            DrawActionButton(sb, pixel, font, layout.QualityButton, qLabel, new Color(168, 206, 255, 215), active: false);
            DrawActionButton(sb, pixel, font, layout.PauseButton, AetherfallState.IsPaused
                ? AetherfallCombatSystem.MissionLine("RESUME", "继续") : "PAUSE", new Color(232, 182, 112, 220), AetherfallState.IsPaused);
            // A won run shows REPLAY on both replay controls and on its victory card.
            string resetLabel = _lastInputState.UsingTouch && !AetherfallState.IsPaused && _combat?.RunCompleted == true
                ? AetherfallCombatSystem.MissionLine("REPLAY", "重玩")
                : "RESET";
            DrawActionButton(sb, pixel, font, layout.ResetButton, resetLabel, new Color(118, 224, 235, 220), active: false);
            // The pause overlay and the victory card refer to this button by name.
            string exitLabel = AetherfallState.IsPaused || _combat?.RunCompleted == true
                ? AetherfallCombatSystem.MissionLine("EXIT 3D", "退出 3D") : "EXIT 3D";
            DrawActionButton(sb, pixel, font, layout.ExitButton, exitLabel, new Color(235, 110, 96, 225), active: false);
        }

        private static void DrawActionButton(
            SpriteBatch sb,
            Texture2D pixel,
            ReLogic.Graphics.DynamicSpriteFont font,
            Rectangle rect,
            string label,
            Color borderColor,
            bool active)
        {
            Color fill = active
                ? new Color(borderColor.R / 2, borderColor.G / 2, borderColor.B / 2, 215)
                : new Color(20, 18, 32, 175);

            DrawRect(sb, pixel, rect.X, rect.Y, rect.Width, rect.Height, fill);
            DrawRectOutline(sb, pixel, rect.X, rect.Y, rect.Width, rect.Height, 2, borderColor);

            float scale = FitText(font, label, rect.Width - 8, rect.Height >= 72 ? 0.80f : 0.72f);
            Vector2 size = font.MeasureString(label) * scale;
            float tx = rect.X + (rect.Width - size.X) * 0.5f;
            float ty = rect.Y + (rect.Height - size.Y) * 0.5f + 1f;
            Utils.DrawBorderStringFourWay(sb, font, label, tx, ty, Color.White, Color.Black, Vector2.Zero, scale);
        }

        private void DrawPerfHud(SpriteBatch sb, Texture2D pixel, int screenW, TouchControlLayout layout, int hudInset)
        {
            var font = FontAssets.MouseText?.Value;
            if (font == null)
                return;

            Vector3 p = AetherfallState.PlayerFeetPosition;
            float fov = _camera.FieldOfViewDeg;
            string quality = AetherfallConfig.Instance != null ? AetherfallConfig.Instance.QualityTier.ToString() : "Default";
            string inputLabel = _lastInputState.UsingTouch ? $"Touch({_lastInputState.ActiveTouchCount})" : "KB+M";
            int enemiesLeft = _combat != null ? _combat.AliveEnemyCount : 0;

            string line1 = $"{_smoothedFps:F0} FPS  /  {_smoothedFrameMs:F1} ms";
            string line2 = $"RT: {_lastRenderWidth}x{_lastRenderHeight} ({_lastRenderScale:P0}) | {_activeDepthFormat} | Q:{quality} | FOV:{fov:F0}";
            string line3 = $"Pos: ({p.X:F1}, {p.Y:F1}, {p.Z:F1}) | {inputLabel} | En:{enemiesLeft} | Hooks:{_mobileOverlay.ActiveHookCount}";

            int width = Math.Min(310, screenW - 2 * hudInset);
            if (width < 60)
                return;
            int y = CanyonHudLayout.NeedsStackedObjective(layout.QualityButton.Left, true, hudInset)
                ? layout.QualityButton.Bottom + 83 : 12;
            // At short heights the large diagnostic block would cover movement/combat controls.
            if (_lastInputState.UsingTouch && y + 58 > Math.Min(layout.ReloadButton.Y, layout.SprintButton.Y))
                return;
            float longestLine = MathF.Max(font.MeasureString(line2).X, font.MeasureString(line3).X);
            float scale = MathF.Min(0.66f, (width - 16f) / MathF.Max(1f, longestLine));
            DrawRect(sb, pixel, hudInset, y, width, 58, new Color(18, 16, 28, 155));
            DrawRect(sb, pixel, hudInset, y, width, 1, new Color(214, 152, 96, 215));

            Utils.DrawBorderStringFourWay(sb, font, line1, hudInset + 8f, y + 5f, new Color(255, 224, 178), Color.Black, Vector2.Zero, 0.72f);
            Utils.DrawBorderStringFourWay(sb, font, line2, hudInset + 8f, y + 23f, new Color(210, 225, 240), Color.Black, Vector2.Zero, scale);
            Utils.DrawBorderStringFourWay(sb, font, line3, hudInset + 8f, y + 39f, new Color(190, 232, 200), Color.Black, Vector2.Zero, scale);
        }

        private void DrawPauseOverlay(SpriteBatch sb, Texture2D pixel, int screenW, int screenH, int controlsBottom)
        {
            DrawRect(sb, pixel, 0, 0, screenW, screenH, new Color(14, 12, 22, 145));

            var font = FontAssets.MouseText?.Value;
            if (font == null)
                return;

            int boxW = Math.Max(1, Math.Min(390, screenW - 24));
            int boxH = 114;
            int bx = (screenW - boxW) / 2;
            int by = (screenH - boxH) / 2;
            // The utility row is drawn on top of this modal. Keep the first text
            // line below it when the full panel can still fit on screen.
            by = Math.Max(by, Math.Min(controlsBottom + 2 - 18, screenH - boxH));

            bool shortRows = by + 18 < controlsBottom + 2;
            if (shortRows)
            {
                // The utility buttons are drawn last and still receive input. Reserve
                // their full band rather than letting them paint over the pause text.
                by = Math.Min(screenH, controlsBottom + 2);
                boxH = screenH - by;
                if (boxH < 12 || boxW <= 16) return;
            }

            DrawRect(sb, pixel, bx, by, boxW, boxH, new Color(28, 24, 42, 228));
            DrawRect(sb, pixel, bx, by, boxW, 2, new Color(220, 156, 102, 235));

            string title = AetherfallCombatSystem.MissionLine("AETHERFALL 3D PAUSED", "AETHERFALL 3D 已暂停");
            string sub1 = AetherfallCombatSystem.MissionLine("Tap [RESUME] or Press Esc to Continue", "点「继续」或按 Esc 返回游戏");
            string sub2 = AetherfallCombatSystem.MissionLine("Tap [EXIT 3D], Press F8, or /af to Exit", "点「退出 3D」、按 F8 或输入 /af 退出");
            if (_lastInputState.UsingTouch && (shortRows ||
                font.MeasureString(sub1).X * 0.80f > boxW - 16 || font.MeasureString(sub2).X * 0.76f > boxW - 16))
            {
                sub1 = AetherfallCombatSystem.MissionLine("Tap [RESUME]", "点「继续」");
                sub2 = AetherfallCombatSystem.MissionLine("Tap [EXIT 3D]", "点「退出 3D」");
            }
            if (shortRows)
            {
                // Size each line against both its width and its share of the remaining height.
                var panel = new Rectangle(bx, by, boxW, boxH);
                int row = (boxH - 4) / 3;
                DrawVictoryLine(sb, font, panel, by + 2, row, title, new Color(255, 224, 178), 1.02f);
                DrawVictoryLine(sb, font, panel, by + 2 + row, row, sub1, Color.White, 0.80f);
                DrawVictoryLine(sb, font, panel, by + 2 + 2 * row, boxH - 4 - 2 * row, sub2, new Color(200, 200, 220), 0.76f);
                return;
            }

            float titleScale = FitText(font, title, boxW - 16, 1.02f);
            Vector2 titleSize = font.MeasureString(title) * titleScale;
            float sub1Scale = FitText(font, sub1, boxW - 16, 0.80f);
            Vector2 sub1Size = font.MeasureString(sub1) * sub1Scale;
            float sub2Scale = FitText(font, sub2, boxW - 16, 0.76f);
            Vector2 sub2Size = font.MeasureString(sub2) * sub2Scale;

            Utils.DrawBorderStringFourWay(sb, font, title, (screenW - titleSize.X) * 0.5f, by + 18f, new Color(255, 224, 178), Color.Black, Vector2.Zero, titleScale);
            Utils.DrawBorderStringFourWay(sb, font, sub1, (screenW - sub1Size.X) * 0.5f, by + 52f, Color.White, Color.Black, Vector2.Zero, sub1Scale);
            Utils.DrawBorderStringFourWay(sb, font, sub2, (screenW - sub2Size.X) * 0.5f, by + 78f, new Color(200, 200, 220), Color.Black, Vector2.Zero, sub2Scale);
        }

        private void DrawGpuErrorBanner(SpriteBatch sb, Texture2D pixel, int screenW, int screenH, int controlsBottom)
        {
            var font = FontAssets.MouseText?.Value;
            if (font == null)
                return;

            int boxW = Math.Min(screenW - 40, 560);
            int boxH = 84;
            int bx = (screenW - boxW) / 2;
            int by = (screenH - boxH) / 2;

            const string title = "AetherfallFPS 3D Renderer Initialization Error";
            const string exit = "Tap [EXIT 3D], press F8, or /af to exit.";
            string reason = _gpuErrorSummary ?? string.Empty;
            // Driver errors are arbitrary text. A long line can run offscreen and a
            // second line can bury EXIT; on short screens the top bar is painted last.
            if (by < controlsBottom + 2 || reason.Length > 160 || reason.Contains('\n') || reason.Contains('\r') ||
                font.MeasureString(reason).X * .75f > boxW - 28 ||
                font.MeasureString(title).X * .85f > boxW - 28 || font.MeasureString(exit).X * .75f > boxW - 28)
            {
                by = Math.Max(by, controlsBottom + 2);
                boxH = Math.Min(boxH, screenH - by - 2);
                if (boxW < 32 || boxH < 14) return; // The live EXIT button is still drawn.
                Rectangle panel = new(bx, by, boxW, boxH);
                DrawRect(sb, pixel, bx, by, boxW, boxH, new Color(68, 20, 24, 225));
                int rows = boxH >= 42 ? 3 : boxH >= 28 ? 2 : 1;
                int row = (boxH - 4) / rows;
                if (rows >= 2)
                    DrawVictoryLine(sb, font, panel, by + 2, row,
                        AetherfallCombatSystem.MissionLine("3D RENDERER ERROR", "3D 渲染异常"), new Color(255, 190, 190), .85f);
                if (rows == 3)
                    DrawVictoryLine(sb, font, panel, by + 2 + row, row,
                        ErrorDetailLine(font, reason, boxW - 16), Color.White, .75f);
                DrawVictoryLine(sb, font, panel, by + 2 + (rows - 1) * row, row,
                    _lastInputState.UsingTouch ? AetherfallCombatSystem.MissionLine("Tap the EXIT button", "点右上角退出按钮")
                        : AetherfallCombatSystem.MissionLine("F8 or /af to exit", "按 F8 或输入 /af 退出"),
                    new Color(230, 210, 210), .75f);
                return;
            }

            DrawRect(sb, pixel, bx, by, boxW, boxH, new Color(68, 20, 24, 225));
            Utils.DrawBorderStringFourWay(sb, font, title, bx + 14f, by + 14f, new Color(255, 190, 190), Color.Black, Vector2.Zero, 0.85f);
            Utils.DrawBorderStringFourWay(sb, font, reason, bx + 14f, by + 38f, Color.White, Color.Black, Vector2.Zero, 0.75f);
            Utils.DrawBorderStringFourWay(sb, font, exit, bx + 14f, by + 58f, new Color(230, 210, 210), Color.Black, Vector2.Zero, 0.75f);
        }

        private static string ErrorDetailLine(ReLogic.Graphics.DynamicSpriteFont font, string reason, int width)
        {
            // Keep the full exception in the existing diagnostic log; the banner only
            // needs a legible first line. Bound work even for a very large driver dump.
            int end = 0;
            while (end < reason.Length && end < 160 && !char.IsControl(reason[end])) ++end;
            if (end == 0) return AetherfallCombatSystem.MissionLine("See the client log", "详见客户端日志");
            if (end == reason.Length && font.MeasureString(reason).X * .75f <= width) return reason;
            int lo = 0, hi = end;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (font.MeasureString(Prefix(mid) + "...").X * .75f <= width) lo = mid;
                else hi = mid - 1;
            }
            return Prefix(lo) + "...";

            string Prefix(int count) => reason[..(count > 0 && char.IsHighSurrogate(reason[count - 1]) ? count - 1 : count)];
        }

        private static void DrawRect(SpriteBatch sb, Texture2D pixel, int x, int y, int w, int h, Color color)
        {
            if (w <= 0 || h <= 0)
                return;
            sb.Draw(pixel, new Rectangle(x, y, w, h), color);
        }

        private static void DrawRectOutline(SpriteBatch sb, Texture2D pixel, int x, int y, int w, int h, int t, Color color)
        {
            DrawRect(sb, pixel, x, y, w, t, color);
            DrawRect(sb, pixel, x, y + h - t, w, t, color);
            DrawRect(sb, pixel, x, y + t, t, h - t * 2, color);
            DrawRect(sb, pixel, x + w - t, y + t, t, h - t * 2, color);
        }

        private void SyncGraphicsDevice(GraphicsDevice gd)
        {
            if (object.ReferenceEquals(_boundGraphicsDevice, gd))
                return;

            ScheduleReleaseGpuResources();
            _boundGraphicsDevice = gd;
            _boundGraphicsDevice.DeviceReset += OnGraphicsDeviceReset;
            _gpuInitFailed = false;
            _gpuErrorSummary = string.Empty;
        }

        private void OnGraphicsDeviceReset(object sender, EventArgs e)
        {
            _sceneRenderedThisFrame = false;
            if (_gpuInitFailed)
            {
                _gpuInitFailed = false;
                _gpuErrorSummary = string.Empty;
                ScheduleReleaseGpuResources();
            }
        }

        private void DetachBoundGraphicsDevice()
        {
            if (_boundGraphicsDevice != null)
            {
                _boundGraphicsDevice.DeviceReset -= OnGraphicsDeviceReset;
                _boundGraphicsDevice = null;
            }
        }

        private static void UnbindTextureFromSamplers(GraphicsDevice gd, Texture texture)
        {
            if (gd == null || gd.IsDisposed || texture == null)
                return;

            for (int i = 0; i < GuardedTextureSlots; i++)
            {
                if (object.ReferenceEquals(gd.Textures[i], texture))
                    gd.Textures[i] = null;
            }
        }

        private static bool IsTextureInRenderTargets(Texture texture, RenderTargetBinding[] targets)
        {
            if (texture == null || targets == null)
                return false;

            for (int i = 0; i < targets.Length; i++)
            {
                if (object.ReferenceEquals(targets[i].RenderTarget, texture))
                    return true;
            }
            return false;
        }

        private void ScheduleReleaseGpuResources()
        {
            DetachBoundGraphicsDevice();

            AetherfallRendererAssets assetsToDispose = _assets;
            TwilightSkyRenderer skyToDispose = _sky;
            CanyonTerrain terrainToDispose = _terrain;
            CanyonPropsBuilder propsToDispose = _props;
            AetherfallCombatSystem combatToDispose = _combat;
            RenderTarget2D rtToDispose = _sceneTarget;
            BasicEffect terrainEffectToDispose = _terrainEffect;
            BasicEffect waterEffectToDispose = _waterEffect;
            BasicEffect stoneEffectToDispose = _stoneEffect;
            BasicEffect foliageEffectToDispose = _foliageEffect;
            BasicEffect unlitPropEffectToDispose = _unlitPropEffect;
            CanyonWetStone wetStoneToDispose = _wetStone;
            CanyonValleyFog valleyFogToDispose = _valleyFog;
            CanyonExposure exposureToDispose = _exposure;

            _assets = null;
            _sky = null;
            _terrain = null;
            _props = null;
            _combat = null;
            _sceneTarget = null;
            _terrainEffect = null;
            _waterEffect = null;
            _stoneEffect = null;
            _foliageEffect = null;
            _unlitPropEffect = null;
            _wetStone = null;
            _valleyFog = null;
            _wetStoneTried = false;
            _valleyFogTried = false;
            _exposure = null;
            _exposureTried = false;
            _activeDepthFormat = DepthFormat.None;
            _sceneRenderedThisFrame = false;

            if (assetsToDispose == null &&
                skyToDispose == null &&
                terrainToDispose == null &&
                propsToDispose == null &&
                combatToDispose == null &&
                rtToDispose == null &&
                terrainEffectToDispose == null &&
                waterEffectToDispose == null &&
                stoneEffectToDispose == null &&
                foliageEffectToDispose == null &&
                unlitPropEffectToDispose == null &&
                wetStoneToDispose == null &&
                valleyFogToDispose == null &&
                exposureToDispose == null)
            {
                return;
            }

            if (Main.dedServ)
                return;

            void DisposeAction()
            {
                try
                {
                    wetStoneToDispose?.Dispose();
                    valleyFogToDispose?.Dispose();
                    exposureToDispose?.Dispose();
                    assetsToDispose?.Dispose();
                    skyToDispose?.Dispose();
                    terrainToDispose?.Dispose();
                    propsToDispose?.Dispose();
                    combatToDispose?.Dispose();
                    if (rtToDispose != null)
                        UnbindTextureFromSamplers(Main.graphics?.GraphicsDevice, rtToDispose);
                    rtToDispose?.Dispose();
                    terrainEffectToDispose?.Dispose();
                    waterEffectToDispose?.Dispose();
                    stoneEffectToDispose?.Dispose();
                    foliageEffectToDispose?.Dispose();
                    unlitPropEffectToDispose?.Dispose();
                }
                catch
                {
                    // Avoid invoking mod static loggers during deferred unload teardown.
                }
            }

            Main.QueueMainThreadAction(DisposeAction);
        }
    }
}
