using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Microsoft.Xna.Framework.Input.Touch;
using AetherfallFPS.Core;

namespace AetherfallFPS.Input
{
    /// <summary>
    /// Unified single-snapshot multi-touch + keyboard/mouse input manager for AetherfallFPS.
    /// Reads TouchPanel.GetState() exactly ONCE per frame and handles touch streams whose
    /// Pressed transition may already have been consumed earlier in the frame by host/mobile UI.
    /// </summary>
    public class InputManager
    {
        private KeyboardState _prevKey;
        private MouseState _prevMouse;
        private bool _mouseLocked;
        private bool _needBaseline = true;
        private bool _previousPointerNeutral;
        private bool _waitForPointerUp;
        private bool _blockMouseFire;
        private bool _outsideDesktopDrag;
        private enum Drag { None, Consumed, Fire, Stick, Look, Jump, Reload }
        private Drag _fallbackDrag;
        private Vector2 _lastFallbackLookStep;
        private bool _steadyFallbackLook;
        private Point _lockCenter;
        private Point _viewportOrigin;
        private bool _touchCapabilitiesProbed;
        private (int ViewWidth, int ViewHeight, int TouchWidth, int TouchHeight) _pointerGeometry;

        // Multi-touch finger ownership (prevents look-drag from triggering Fire or buttons from jerking camera)
        private int _stickTouchId = -1;
        private Vector2 _stickOrigin;
        private Vector2 _stickCurrent;

        private int _lookTouchId = -1;
        private Vector2 _lookPrevPos;

        // FIRE remains held until the last finger that pressed this pad lifts.
        private readonly HashSet<int> _fireTouchIds = new();
        // Only an observed native FIRE down can prove a later, different down
        // belongs to a recycled slot; never infer this from proximity alone.
        private int _witnessedFireDownId = -1;
        private int _lastPadSampleId = -1;
        private Vector2 _lastPadSampleRaw;
        // Action edges are per contact, including two thumbs on the same pad. Keep
        // both owners through a handoff so the still-held JUMP stays lit and a
        // subsequent native ID recycle is recognized even if its lift was missed.
        private readonly HashSet<int> _jumpTouchIds = new();
        // Reload and sprint are edge actions with no per-finger held display. Both
        // still own a contact until lift so an observed slot recycle can rearm it.
        private readonly HashSet<int> _edgeActionTouchIds = new();

        // Quality doesn't close the pause menu. Its finger can lift between
        // polls and the same native slot may be assigned to the next Resume tap.
        private (int Id, Vector2 Raw, Vector2 Down, bool Moved)? _pausedQuality;

        private bool _sprintToggleTouch;
        private bool _prevFireHeld;
        private long _lastRealTouchTickMs;
        private long _lastFallbackReleaseTickMs;
        // Native-first mouse echoes are already filtered. Some touch hosts instead
        // dispatch the emulated button first, then report that same thumb natively.
        private (Point Pixel, Utility Button, long Tick, bool Sprint, Drag Pad)? _fallbackEdgeDown;
        private bool _fallbackContactDown;
        private Vector2 _lastTouchPoint;
        private int _fireDiagLogCount;

        private readonly HashSet<int> _seenTouchIds = new();
        private readonly HashSet<int> _claimedTouchIds = new();
        private readonly HashSet<int> _movedGameplayIds = new();
        private readonly List<int> _staleTouchIds = new();

        // FNA can expose the same terminal packet on successive game polls. A
        // release-only tap is useful, but replaying it must not issue a second edge.
        private readonly record struct Lift(int Id, Vector2 At, TouchLocationState Prior, Vector2 From);
        private HashSet<Lift> _previousLifts = new(), _currentLifts = new();
        private static Lift Stamp(TouchLocation t) => t.TryGetPreviousLocation(out var prior)
            ? new(t.Id, t.Position, prior.State, prior.Position)
            : new(t.Id, t.Position, TouchLocationState.Invalid, Vector2.Zero);

        public bool TouchApiAvailable { get; private set; }
        public int ReportedMaxTouchCount { get; private set; }
        public TouchControlLayout CurrentLayout { get; private set; }
        public bool QualityCycleRequested { get; private set; }

        public void Reset()
        {
            ClearCombatTouchIds();
            _claimedTouchIds.Clear();
            _seenTouchIds.Clear();
            _staleTouchIds.Clear();
            _previousLifts.Clear();
            _currentLifts.Clear();
            _mouseLocked = false;
            _needBaseline = true;
            _pausedQuality = null;
            _fallbackEdgeDown = null;
            _previousPointerNeutral = false;
            _blockMouseFire = false;
            _outsideDesktopDrag = false;
            _fallbackDrag = Drag.None;
            _fallbackContactDown = false;
            _prevFireHeld = false;
            _sprintToggleTouch = false;
            QualityCycleRequested = false;
        }

        public void ProbeTouchOnce()
        {
            if (_touchCapabilitiesProbed)
                return;

            _touchCapabilitiesProbed = true;
            try
            {
                var caps = TouchPanel.GetCapabilities();
                TouchApiAvailable = caps.IsConnected;
                ReportedMaxTouchCount = caps.MaximumTouchCount;
                if (caps.IsConnected && caps.MaximumTouchCount > 0)
                {
                    AetherfallState.TouchModePreferred = true;
                }
                global::AetherfallFPS.AetherfallFPS.LogDiag(
                    $"TouchPanel Probe: IsConnected={caps.IsConnected}, MaxTouchCount={caps.MaximumTouchCount}, Display={TouchPanel.DisplayWidth}x{TouchPanel.DisplayHeight}");
            }
            catch (Exception ex)
            {
                TouchApiAvailable = false;
                ReportedMaxTouchCount = 0;
                global::AetherfallFPS.AetherfallFPS.LogDiag($"TouchPanel Probe Exception: {ex.GetType().Name}: {ex.Message}");
            }
        }

        public InputState Poll(Viewport viewport, bool isPaused)
        {
            ProbeTouchOnce();
            KeyboardState kb = Keyboard.GetState();
            MouseState mouse = Mouse.GetState();

            // Read multi-touch once, including the coordinate basis used to map this snapshot.
            TouchCollection touches;
            (int Width, int Height) touchSize;
            try
            {
                touches = TouchPanel.GetState();
                _ = touches.Count; // Guard a host returning a default, uninitialized collection.
                touchSize = (TouchPanel.DisplayWidth, TouchPanel.DisplayHeight);
            }
            catch
            {
                // Some hosts have no touch backend. FNA's default struct has no backing array.
                touches = new TouchCollection(Array.Empty<TouchLocation>());
                touchSize = default;
            }

            return PollSnapshot(viewport, isPaused, AetherfallConfig.Instance, kb, mouse, touches,
                touchSize, Environment.TickCount64);
        }

        internal InputState PollSnapshot(Viewport viewport, bool isPaused, AetherfallConfig cfg,
            KeyboardState kb, MouseState mouse, TouchCollection touches, (int Width, int Height) touchSize, long nowMs)
        {
            QualityCycleRequested = false;
            int safePad = cfg?.SafeAreaPaddingPx ?? 56;
            var nextLayout = TouchControlLayout.Compute(viewport.Width, viewport.Height, safePad);
            // At a fixed viewport the fire pad's X is width - clamped inset - button width.
            // This detects only a real safe-area reflow, not two settings clamped to the same pads.
            bool padsMoved = nextLayout.FireButton.X != CurrentLayout.FireButton.X;
            // A paused desktop click can arrive on the same poll as a viewport
            // reflow. Only dispatch the control that was under these backbuffer
            // coordinates in both layouts: Resume must not become Reset or Exit.
            bool changedMenuTarget = false;
            if (isPaused && touches.Count == 0 && !AetherfallState.TouchModePreferred &&
                mouse.LeftButton == ButtonState.Pressed && _prevMouse.LeftButton == ButtonState.Released)
            {
                Point oldPoint = new(mouse.X - _viewportOrigin.X, mouse.Y - _viewportOrigin.Y);
                var oldTarget = oldPoint.X >= 0 && oldPoint.Y >= 0 &&
                    oldPoint.X < _pointerGeometry.ViewWidth && oldPoint.Y < _pointerGeometry.ViewHeight
                    ? UtilityAt(CurrentLayout, oldPoint) : Utility.None;
                changedMenuTarget = oldTarget != UtilityAt(nextLayout, MouseOnViewport(mouse, viewport));
            }
            Rectangle previousResume = CurrentLayout.PauseButton;
            CurrentLayout = nextLayout;

            var state = new InputState
            {
                LeftStickCenter = CurrentLayout.DefaultStickCenter,
                LeftStickKnob = CurrentLayout.DefaultStickCenter,
                LastTouchPoint = _lastTouchPoint
            };

            // Keyboard Escape toggles pause; R triggers reload
            if (kb.IsKeyDown(Keys.Escape) && !_prevKey.IsKeyDown(Keys.Escape))
                state.PauseJustPressed = true;
            // The caller applies Resume before it consumes gameplay actions. A reload
            // pressed on this paused snapshot must not reload or restart the won run.
            if (!isPaused && kb.IsKeyDown(Keys.R) && !_prevKey.IsKeyDown(Keys.R))
                state.ReloadPressed = true;

            bool hasTouches = touches.Count > 0;
            bool mouseHeld = mouse.LeftButton == ButtonState.Pressed;
            // MapTouchPosition treats any incomplete display size as identity.
            // Compare the effective basis so loss/restoration of metadata alone
            // cannot interrupt a held gesture or swallow the next utility tap.
            var effectiveSize = touchSize.Width > 0 && touchSize.Height > 0
                ? touchSize : (Width: viewport.Width, Height: viewport.Height);
            var geometry = (viewport.Width, viewport.Height, effectiveSize.Width, effectiveSize.Height);
            // SpriteBatch lays out the HUD in viewport-local pixels; mouse reports
            // backbuffer pixels. Moving an inset viewport invalidates a held
            // emulated drag, but does not change the native touch mapping.
            Point origin = new(viewport.X, viewport.Y);
            // Snapshot before committing the new bounds: a stationary cursor on a bar
            // can become "inside" solely because the backbuffer viewport moved.
            var previousView = new Rectangle(_viewportOrigin.X, _viewportOrigin.Y,
                _pointerGeometry.ViewWidth, _pointerGeometry.ViewHeight);
            bool originMoved = origin != _viewportOrigin;
            _viewportOrigin = origin;
            bool mouseReflow = originMoved && !hasTouches && mouseHeld;
            bool layoutChanged = padsMoved || geometry != _pointerGeometry || mouseReflow;
            bool viewportChanged = viewport.Width != _pointerGeometry.ViewWidth || viewport.Height != _pointerGeometry.ViewHeight;
            _pointerGeometry = geometry;
            bool trackPausedQuality = isPaused && touches.Count == 1 && !_waitForPointerUp &&
                !layoutChanged && !mouseHeld && _prevMouse.LeftButton == ButtonState.Released;
            if (!trackPausedQuality) _pausedQuality = null;
            // An unpolled look flick may start from neutral or alongside one
            // continuously owned stick or fire pad, or both. Never infer it from a thumb handoff.
            bool allowShortFlick = !layoutChanged && !isPaused && !_waitForPointerUp && !mouseHeld &&
                ((_previousPointerNeutral && _prevMouse.LeftButton == ButtonState.Released && touches.Count == 1) ||
                 ContinuesStickWithLift(touches, viewport, touchSize, 1) || ContinuesHeldPadWithLift(touches, viewport, touchSize, 1) ||
                 ContinuesStickAndPad(touches, viewport, touchSize));
            _previousPointerNeutral = !isPaused && !hasTouches && !mouseHeld;

            var emulatedEdge = _fallbackEdgeDown;
            _fallbackEdgeDown = null; // Only the immediately following poll can confirm a handover.
            if (emulatedEdge.HasValue && hasTouches && touches.Count == 1 && !layoutChanged &&
                !originMoved && !_waitForPointerUp && _fallbackContactDown && mouseHeld &&
                _prevMouse.LeftButton == ButtonState.Pressed && touches[0].State == TouchLocationState.Pressed &&
                !touches[0].TryGetPreviousLocation(out _))
            {
                var first = emulatedEdge.Value;
                Vector2 pos = MapTouchPosition(touches[0].Position, viewport, touchSize.Width, touchSize.Height);
                Point mouseAt = MouseOnViewport(mouse, viewport);
                if (nowMs >= first.Tick && nowMs - first.Tick <= 48 && mouseAt == first.Pixel &&
                    pos.X >= first.Pixel.X && pos.X < first.Pixel.X + 1f &&
                    pos.Y >= first.Pixel.Y && pos.Y < first.Pixel.Y + 1f &&
                    UtilityAt(CurrentLayout, mouseAt) == first.Button &&
                    (!first.Sprint || (!isPaused && CurrentLayout.SprintButton.Contains(mouseAt))) &&
                    (first.Pad != Drag.Jump || (!isPaused && CurrentLayout.JumpButton.Contains(mouseAt))) &&
                    (first.Pad != Drag.Reload || (!isPaused && CurrentLayout.ReloadButton.Contains(mouseAt))))
                {
                    int id = touches[0].Id;
                    _claimedTouchIds.Add(id);
                    // A held mobile jump can be delivered by both backends on either
                    // side of landing. Transfer the lit pad, not a second jump edge.
                    if (first.Pad == Drag.Jump) _jumpTouchIds.Add(id);
                    // Reload becomes Replay at victory. Keep this same press owned
                    // rather than restarting a run which completed one poll ago.
                    if (first.Pad == Drag.Reload) _edgeActionTouchIds.Add(id);
                }
            }
            if (hasTouches)
            {
                AetherfallState.TouchModePreferred = true;
                _lastRealTouchTickMs = nowMs;
                _fallbackContactDown = false;
                _mouseLocked = false;
                _fallbackDrag = Drag.None;
            }

            // Terminal packets still route releases, but are not fingers on the glass.
            int liveTouchCount = CountLiveTouches(touches);
            state.ActiveTouchCount = liveTouchCount;
            state.UsingTouch = AetherfallState.TouchModePreferred;
            if (isPaused || state.UsingTouch) _outsideDesktopDrag = false;

            if (_needBaseline)
            {
                _needBaseline = false;
                _waitForPointerUp = mouseHeld || liveTouchCount != 0;
                if (_waitForPointerUp) ConsumeUnprovenTouches(touches, all: true);
                _prevKey = kb;
                _prevMouse = mouse;
                return new InputState { UsingTouch = state.UsingTouch, ActiveTouchCount = liveTouchCount, LeftStickKnob = CurrentLayout.DefaultStickCenter,
                    LeftStickCenter = CurrentLayout.DefaultStickCenter };
            }
            // A resize or rotation makes old stick anchors and look deltas incompatible
            // with the new pixel coordinates. Consume the old gesture through its release.
            // An already-owned mouse-emulation drag is in viewport pixels.
            // TouchPanel display metadata applies only to native touch positions.
            // Never admit a new press on a reflow or carry a drag across actual viewport changes.
            // JUMP has a held highlight too; preserving its role is not a second jump.
            bool keepMouseDrag = !viewportChanged && !originMoved && !padsMoved && !hasTouches && mouseHeld &&
                _prevMouse.LeftButton == ButtonState.Pressed &&
                _fallbackDrag is Drag.Fire or Drag.Stick or Drag.Look or Drag.Jump;
            // Some mobile hosts refresh native display dimensions mid-session even when the
            // backbuffer and HUD have not moved. A new emulated press at the same already
            // observed backbuffer pixel on FIRE/JUMP is then unambiguous. Do not carry this
            // exception over a native echo, a new position, a menu or an actual HUD reflow.
            Point padDown = MouseOnViewport(mouse, viewport);
            bool stableEmulatedPadDown = layoutChanged && !isPaused && !viewportChanged && !originMoved && !padsMoved &&
                !hasTouches && AetherfallState.TouchModePreferred && !_waitForPointerUp &&
                mouseHeld && _prevMouse.LeftButton == ButtonState.Released &&
                mouse.X == _prevMouse.X && mouse.Y == _prevMouse.Y && nowMs - _lastRealTouchTickMs > 350 &&
                (CurrentLayout.FireButton.Contains(padDown) || CurrentLayout.JumpButton.Contains(padDown)) &&
                UtilityAt(CurrentLayout, padDown) == Utility.None;
            // An OS window resize may coincide with a fresh emulated tap on Resume.
            // Trust only the same observed backbuffer pixel inside both Resume buttons:
            // never reinterpret a carried finger, a changed target, or a native echo.
            // A change only to the native TouchPanel coordinate basis does not
            // move the emulated cursor or the painted Resume target either.
            bool nativeBasisOnly = layoutChanged && !viewportChanged && !originMoved && !padsMoved;
            bool stableResumeDown = (viewportChanged || nativeBasisOnly) && !originMoved && isPaused && !state.PauseJustPressed && !hasTouches &&
                AetherfallState.TouchModePreferred && !_waitForPointerUp && mouseHeld &&
                _prevMouse.LeftButton == ButtonState.Released && mouse.X == _prevMouse.X && mouse.Y == _prevMouse.Y &&
                nowMs - _lastRealTouchTickMs > 350 && previousResume.Contains(padDown) &&
                CurrentLayout.PauseButton.Contains(padDown);
            if (layoutChanged && !keepMouseDrag && !stableEmulatedPadDown && !stableResumeDown &&
                (hasTouches || (AetherfallState.TouchModePreferred && mouseHeld)))
            {
                _waitForPointerUp = true;
                _fallbackDrag = Drag.None;
                ClearCombatTouchIds();
                ConsumeUnprovenTouches(touches, all: true);
            }
            if (_waitForPointerUp)
            {
                // Keep the carried pointer inert, including its release. A distinct
                // native Pressed on a later update is proof of a new gesture; don't
                // require both thumbs to leave the screen simultaneously to re-arm.
                ConsumeUnprovenTouches(touches, all: false);
                _waitForPointerUp = mouseHeld || liveTouchCount != 0;
            }
            if (mouse.LeftButton == ButtonState.Released) _blockMouseFire = false;
            // Require a stable in-viewport origin for a desktop trigger. A
            // recenter while held must not adopt a press begun on the letterbox.
            // Do not cancel a drag that started inside and later crossed an edge.
            else if (!hasTouches && !state.UsingTouch && _prevMouse.LeftButton == ButtonState.Released &&
                (originMoved || viewportChanged || !viewport.Bounds.Contains(mouse.X, mouse.Y)))
            {
                _blockMouseFire = true;
                // If the down sample is still parked on the old bar, keep ownership
                // outside until release, just like a press in the current letterbox.
                // A moving cursor or a press already owned inside is not evidence.
                if (!isPaused && _mouseLocked && (originMoved || viewportChanged) &&
                    mouse.X == _prevMouse.X && mouse.Y == _prevMouse.Y &&
                    !previousView.Contains(mouse.X, mouse.Y) && viewport.Bounds.Contains(mouse.X, mouse.Y))
                    _outsideDesktopDrag = true;
            }

            // A synthetic mouse down can arrive in the native echo window. Its
            // gesture was never claimed, but a delayed release can still park
            // the cursor on the next poll. Guard that hover from the actual up,
            // without delaying a new tap or reporting the echoed finger as live.
            if (!mouseHeld && (_fallbackContactDown || (state.UsingTouch && !hasTouches &&
                _prevMouse.LeftButton == ButtonState.Pressed)))
            {
                _fallbackContactDown = false;
                _lastFallbackReleaseTickMs = nowMs;
            }

            // On hybrid devices a real hovering mouse can reclaim desktop aim without a menu change.
            // A press/contact or short-lived synthetic move after a touch never counts as a hover.
            // Cursor pixels from different coordinate systems do not prove physical hover.
            // A hover on a letterbox bar or outside an uncaptured game window
            // must not claim desktop aim, recenter the cursor, or remap the next pad tap.
            if (viewport.Bounds.Contains(mouse.X, mouse.Y) && !viewportChanged && !originMoved &&
                AetherfallState.TouchModePreferred && !hasTouches && !_waitForPointerUp &&
                nowMs - Math.Max(_lastRealTouchTickMs, _lastFallbackReleaseTickMs) > 350 && mouse.LeftButton == ButtonState.Released &&
                _prevMouse.LeftButton == ButtonState.Released &&
                (mouse.X != _prevMouse.X || mouse.Y != _prevMouse.Y))
            {
                AetherfallState.TouchModePreferred = false;
                // Sprint belongs to the touch session that just yielded to the mouse.
                _sprintToggleTouch = false;
                state.UsingTouch = false;
                _mouseLocked = false;
            }

            // When paused, still allow top-right utility buttons (Resume/Reset/Exit/Quality) via touch or click
            if (isPaused)
            {
                _mouseLocked = false;
                _fallbackDrag = Drag.None;
                _blockMouseFire |= mouse.LeftButton == ButtonState.Pressed;
                ClearCombatTouchIds();

                if (hasTouches)
                {
                    PollUtilityTouchOnly(touches, viewport, touchSize, trackPausedQuality, ref state);
                }
                else
                {
                    _claimedTouchIds.Clear();
                    if (!changedMenuTarget && !_waitForPointerUp && nowMs - _lastRealTouchTickMs > 220)
                    {
                        PollUtilityMouseOnly(mouse, viewport, ref state);
                        RememberEmulatedEdgeDown(mouse, viewport, nowMs, state);
                    }
                }

                if (!hasTouches && state.UsingTouch && mouseHeld && _fallbackContactDown)
                    state.ActiveTouchCount = 1;
                _prevFireHeld = false;
                _prevKey = kb;
                _prevMouse = mouse;
                return state;
            }

            // 1) Process multi-touch input isolated by TouchLocation.Id
            if (hasTouches)
            {
                ProcessTouches(touches, viewport, touchSize, cfg, allowShortFlick, ref state);
            }
            else
            {
                ClearCombatTouchIds();
                _claimedTouchIds.Clear();
            }

            // 2) Poll keyboard action edges independently of pointer input.
            if (kb.IsKeyDown(Keys.Space) && !_prevKey.IsKeyDown(Keys.Space))
                state.JumpPressed = true;

            if (kb.IsKeyDown(Keys.LeftShift) || kb.IsKeyDown(Keys.RightShift))
                state.SprintHeld = true;

            // 3) Process desktop mouse OR single-finger mouse-emulation fallback
            // Avoid mouse-emulation echo within 220ms of real TouchPanel events so taps never double-fire.
            if (!hasTouches && !_waitForPointerUp)
            {
                if (!AetherfallState.TouchModePreferred)
                {
                    ProcessDesktopMouse(mouse, viewport, cfg, viewportChanged, ref state);
                }
                else if (nowMs - _lastRealTouchTickMs > 220)
                {
                    bool wasSprinting = _sprintToggleTouch;
                    ProcessMouseFallbackForMobile(mouse, viewport, cfg, !layoutChanged && !originMoved, ref state);
                    RememberEmulatedEdgeDown(mouse, viewport, nowMs, state, wasSprinting != _sprintToggleTouch);
                }
            }

            // A connected keyboard overrides either stick backend while WASD supplies
            // a direction. With no net key direction, preserve the current stick axis.
            Vector2 kbMove = Vector2.Zero;
            if (kb.IsKeyDown(Keys.W)) kbMove.Y += 1f;
            if (kb.IsKeyDown(Keys.S)) kbMove.Y -= 1f;
            if (kb.IsKeyDown(Keys.D)) kbMove.X += 1f;
            if (kb.IsKeyDown(Keys.A)) kbMove.X -= 1f;
            if (kbMove.LengthSquared() > 0.01f)
            {
                kbMove.Normalize();
                state.MoveAxis = kbMove;
            }

            // Sprint is a touch-mode toggle, not a held finger. Apply the latch
            // even in the no-contact part of the mouse-emulation echo window.
            state.SprintHeld |= state.UsingTouch && _sprintToggleTouch;
            if (!hasTouches && state.UsingTouch && mouseHeld && _fallbackContactDown)
                state.ActiveTouchCount = 1;
            state.FireJustPressed = state.FireHeld && !_prevFireHeld;
            _prevFireHeld = state.FireHeld;
            _prevKey = kb;
            _prevMouse = mouse;
            return state;
        }

        // For two-thumb play, the other finger's down/up can fit between polls.
        // Require the stick's own immediately preceding sample, not just a reused ID.
        private bool ContinuesStickWithLift(TouchCollection touches, Viewport vp, (int Width, int Height) touchSize, int owners)
        {
            if (touches.Count != 2 || _stickTouchId == -1 || _claimedTouchIds.Count != owners ||
                !_claimedTouchIds.Contains(_stickTouchId) || _prevMouse.LeftButton == ButtonState.Pressed)
                return false;
            int i = touches[0].Id == _stickTouchId ? 0 : 1;
            TouchLocation stick = touches[i], flick = touches[1 - i];
            return stick.Id == _stickTouchId && stick.State == TouchLocationState.Moved &&
                flick.Id != stick.Id && flick.State == TouchLocationState.Released &&
                stick.TryGetPreviousLocation(out var prior) &&
                prior.State is TouchLocationState.Pressed or TouchLocationState.Moved &&
                MapTouchPosition(prior.Position, vp, touchSize.Width, touchSize.Height) == _stickCurrent;
        }

        // Only the two held-action pads can accompany a between-poll look flick.
        // Do not treat edge-triggered utility, reload or sprint contacts as a hold.
        private Rectangle LastHeldPad => _fireTouchIds.Contains(_lastPadSampleId) ? CurrentLayout.FireButton
            : _jumpTouchIds.Contains(_lastPadSampleId) ? CurrentLayout.JumpButton : Rectangle.Empty;

        // The firing or jumping thumb can stay down while the aiming thumb swipes.
        // Require its own last recorded raw point, both samples on its pad, and the
        // other finger's terminal packet; merely seeing a recycled ID is not enough.
        private bool ContinuesHeldPadWithLift(TouchCollection touches, Viewport vp, (int Width, int Height) touchSize, int owners)
        {
            if (touches.Count != 2 || _lastPadSampleId == -1 || _claimedTouchIds.Count != owners ||
                LastHeldPad == Rectangle.Empty || _prevMouse.LeftButton == ButtonState.Pressed)
                return false;
            int i = touches[0].Id == _lastPadSampleId ? 0 : 1;
            TouchLocation held = touches[i], flick = touches[1 - i];
            if (held.Id != _lastPadSampleId || held.State != TouchLocationState.Moved ||
                flick.Id == held.Id || flick.State != TouchLocationState.Released ||
                !held.TryGetPreviousLocation(out var prior) || prior.Position != _lastPadSampleRaw ||
                prior.State is not (TouchLocationState.Pressed or TouchLocationState.Moved))
                return false;

            bool OnPad(Vector2 raw)
            {
                Vector2 pos = MapTouchPosition(raw, vp, touchSize.Width, touchSize.Height);
                return LastHeldPad.Contains((int)pos.X, (int)pos.Y);
            }
            return OnPad(prior.Position) && OnPad(held.Position);
        }

        // Three-finger play: moving and holding an action pad can be continuous while the aiming
        // finger lifts. Match both live owners against their recorded samples. A lift-only
        // flick has no prior look owner; the final step of an established look drag must
        // match its already claimed third ID.
        private bool ContinuesStickAndPad(TouchCollection touches, Viewport vp, (int Width, int Height) touchSize, int lookOwner = -1)
        {
            if (touches.Count != 3 || _stickTouchId == -1 || _lastPadSampleId == -1 ||
                _claimedTouchIds.Count != (lookOwner == -1 ? 2 : 3) || !_claimedTouchIds.Contains(_stickTouchId) ||
                (lookOwner != -1 && !_claimedTouchIds.Contains(lookOwner)) ||
                LastHeldPad == Rectangle.Empty || _prevMouse.LeftButton == ButtonState.Pressed)
                return false;

            bool stick = false, pad = false, lift = false;
            for (int i = 0; i < 3; i++)
            {
                var t = touches[i];
                if (t.Id != _stickTouchId && t.Id != _lastPadSampleId)
                {
                    if (t.State != TouchLocationState.Released || (lookOwner != -1 && t.Id != lookOwner)) return false;
                    lift = true;
                    continue;
                }
                if (t.State != TouchLocationState.Moved || !t.TryGetPreviousLocation(out var prior) ||
                    prior.State is not (TouchLocationState.Pressed or TouchLocationState.Moved))
                    return false;
                Vector2 from = MapTouchPosition(prior.Position, vp, touchSize.Width, touchSize.Height);
                if (t.Id == _stickTouchId)
                    stick = from == _stickCurrent;
                else
                {
                    Vector2 at = MapTouchPosition(t.Position, vp, touchSize.Width, touchSize.Height);
                    pad = prior.Position == _lastPadSampleRaw &&
                        LastHeldPad.Contains((int)from.X, (int)from.Y) &&
                        LastHeldPad.Contains((int)at.X, (int)at.Y);
                }
            }
            return stick && pad && lift;
        }

        private void ConsumeUnprovenTouches(TouchCollection touches, bool all)
        {
            for (int i = 0; i < touches.Count; i++)
            {
                TouchLocation t = touches[i];
                if (all || t.State != TouchLocationState.Pressed)
                    _claimedTouchIds.Add(t.Id);
            }
        }

        private int CountLiveTouches(TouchCollection touches)
        {
            (_previousLifts, _currentLifts) = (_currentLifts, _previousLifts);
            _currentLifts.Clear();
            int count = 0;
            for (int i = 0; i < touches.Count; i++)
            {
                if (touches[i].State is TouchLocationState.Pressed or TouchLocationState.Moved)
                    count++;
                else if (touches[i].State == TouchLocationState.Released)
                    _currentLifts.Add(Stamp(touches[i]));
            }
            return count;
        }

        private void PollUtilityTouchOnly(TouchCollection touches, Viewport vp,
            (int Width, int Height) touchSize, bool trackQuality, ref InputState state)
        {
            _seenTouchIds.Clear();
            Utility pending = Utility.None;

            for (int i = 0; i < touches.Count; i++)
            {
                TouchLocation t = touches[i];
                Vector2 pos = MapTouchPosition(t.Position, vp, touchSize.Width, touchSize.Height);
                _lastTouchPoint = pos;
                state.LastTouchPoint = pos;
                _seenTouchIds.Add(t.Id);
                if (trackQuality)
                {
                    Point at = new((int)pos.X, (int)pos.Y);
                    bool claimed = _claimedTouchIds.Contains(t.Id);
                    var owner = _pausedQuality;
                    bool owned = owner.HasValue && owner.Value.Id == t.Id && claimed;
                    bool fresh = t.State == TouchLocationState.Pressed && !t.TryGetPreviousLocation(out _);
                    // Sliding onto Resume, repeatedly polling Pressed or just
                    // seeing an old slot ID must not unpause the game.
                    // A second, spatially distinct quality press can reuse the same
                    // slot too. Its moved predecessor and fresh down must both be
                    // witnessed; repeated down snapshots still produce only one edge.
                    if (owned && owner.Value.Moved && fresh &&
                        (CurrentLayout.PauseButton.Contains(at) ||
                         (CurrentLayout.QualityButton.Contains(at) && t.Position != owner.Value.Raw &&
                          t.Position != owner.Value.Down)))
                    {
                        _claimedTouchIds.Remove(t.Id);
                        claimed = false;
                    }

                    bool moved = owned && t.State == TouchLocationState.Moved &&
                        t.TryGetPreviousLocation(out var prior) && prior.Position == owner.Value.Raw &&
                        prior.State is TouchLocationState.Pressed or TouchLocationState.Moved;
                    bool down = fresh && (!claimed || (owned && !owner.Value.Moved && t.Position == owner.Value.Raw));
                    _pausedQuality = CurrentLayout.QualityButton.Contains(at) && (moved || down)
                        ? (t.Id, t.Position, moved ? owner.Value.Down : t.Position, moved) : null;
                }
                if (t.State == TouchLocationState.Released && _previousLifts.Contains(Stamp(t)))
                    continue;

                if ((t.State == TouchLocationState.Pressed ||
                     t.State == TouchLocationState.Moved ||
                     t.State == TouchLocationState.Released) &&
                    !_claimedTouchIds.Contains(t.Id))
                {
                    _claimedTouchIds.Add(t.Id);
                    Vector2 origin = TouchClaimOrigin(t, pos, vp, touchSize);
                    if (!CrossedIntoGuardedButtonWithoutPress(t, pos, vp, touchSize))
                    {
                        var hit = UtilityAt(CurrentLayout, new Point((int)origin.X, (int)origin.Y));
                        QueueUtility(ref pending, hit);
                    }
                }

                if (t.State == TouchLocationState.Released)
                {
                    _claimedTouchIds.Remove(t.Id);
                }
            }

            // Two different fresh choices in one paused snapshot do not identify
            // the intended button. Consume both contacts instead of letting the
            // controller's Exit/Reset precedence discard the current encounter.
            ApplyUtility(pending, ref state);
            PruneUnseenClaimedTouchIds();
        }

        private static Point MouseOnViewport(MouseState mouse, Viewport vp) =>
            new(mouse.X - vp.X, mouse.Y - vp.Y);

        private void PollUtilityMouseOnly(MouseState mouse, Viewport vp, ref InputState state)
        {
            bool justPressed = mouse.LeftButton == ButtonState.Pressed && _prevMouse.LeftButton == ButtonState.Released;
            if (!justPressed)
                return;

            if (AetherfallState.TouchModePreferred)
                _fallbackContactDown = true;
            if (vp.Bounds.Contains(mouse.X, mouse.Y))
                CheckUtilityButtons(MouseOnViewport(mouse, vp), ref state);
        }

        private void RememberEmulatedEdgeDown(MouseState mouse, Viewport vp, long nowMs, in InputState state, bool sprintToggled = false)
        {
            if (!state.UsingTouch || !_fallbackContactDown || mouse.LeftButton != ButtonState.Pressed ||
                _prevMouse.LeftButton != ButtonState.Released) return;
            Point at = MouseOnViewport(mouse, vp);
            Utility button = UtilityAt(CurrentLayout, at);
            // Record a SPRINT handover only if fallback actually changed the latch.
            Drag pad = _fallbackDrag == Drag.Jump && state.JumpPressed ? Drag.Jump
                : _fallbackDrag == Drag.Reload && state.ReloadPressed ? Drag.Reload : Drag.None;
            if (pad != Drag.None || sprintToggled || (button == Utility.Quality && state.QualityCyclePressed) ||
                (button == Utility.Pause && state.PauseJustPressed))
                _fallbackEdgeDown = (at, button, nowMs, sprintToggled, pad);
        }

        private enum Utility { None, Exit, Reset, Pause, Quality, Conflict }

        // Multiple fresh contacts on different toolbar buttons in one snapshot
        // are ambiguous. Preserve gameplay and keyboard input, and consume
        // the touches through lift instead of giving Reset or Exit precedence.
        private static void QueueUtility(ref Utility pending, Utility hit)
        {
            if (hit == Utility.None) return;
            pending = pending == Utility.None || pending == hit ? hit : Utility.Conflict;
        }

        private static Utility UtilityAt(in TouchControlLayout layout, Point point)
        {
            if (layout.ExitButton.Contains(point)) return Utility.Exit;
            if (layout.ResetButton.Contains(point)) return Utility.Reset;
            if (layout.PauseButton.Contains(point)) return Utility.Pause;
            return layout.QualityButton.Contains(point) ? Utility.Quality : Utility.None;
        }

        private bool CheckUtilityButtons(Point pt, ref InputState state) =>
            ApplyUtility(UtilityAt(CurrentLayout, pt), ref state);

        private bool ApplyUtility(Utility target, ref InputState state)
        {
            // Escape is an independent pause/resume edge. Do not let a simultaneous
            // Reset or Exit from a different input device discard the current run.
            // Consume the pointer as a toolbar press, not a new look gesture.
            if (state.PauseJustPressed && target is Utility.Reset or Utility.Exit)
                return true;

            switch (target)
            {
                case Utility.Exit: state.ExitPressed = true; return true;
                case Utility.Reset: state.ResetPressed = true; return true;
                case Utility.Pause: state.PauseJustPressed = true; return true;
                case Utility.Quality: QualityCycleRequested = state.QualityCyclePressed = true; return true;
                default: return false;
            }
        }

        private void ProcessTouches(TouchCollection touches, Viewport vp,
            (int Width, int Height) touchSize, AetherfallConfig cfg, bool allowShortFlick, ref InputState state)
        {
            float sens = (cfg?.TouchSensitivity ?? 0.65f) * 0.0055f;
            float invert = (cfg?.InvertY ?? false) ? 1f : -1f;
            // Replanting a thumb can report the new contact before the old one
            // ends, or omit the old terminal sample entirely. Retire drag owners
            // against this same snapshot before assigning the new stick or look.
            // A new contact can reuse the same native slot when its predecessor's
            // lift fell between polls. Moved -> history-free Pressed is a new
            // lifecycle, unlike a repeated Pressed or a continuing Moved. Release
            // only a witnessed live gameplay owner; never rearm quarantined/utility ids.
            bool stickWasAtRest = _stickTouchId == -1;
            bool witnessedLookMove = _lookTouchId != -1 && _movedGameplayIds.Contains(_lookTouchId);
            // Keep the look thumb's final movement over a toolbar button while walking.
            // Check the companion stick's previous point before either touch is processed.
            // A continuously held FIRE/JUMP thumb provides the same evidence as a stick.
            // Take this snapshot before the pad owner sample is replaced below.
            bool accompaniedLookLift = witnessedLookMove && !_waitForPointerUp &&
                (ContinuesStickWithLift(touches, vp, touchSize, 2) ||
                 ContinuesHeldPadWithLift(touches, vp, touchSize, 2) ||
                 // The aiming thumb may lift while BOTH move and fire/jump remain held.
                 // Require all three recorded owners and both uninterrupted companion samples.
                 ContinuesStickAndPad(touches, vp, touchSize, _lookTouchId));
            // Some backends consume the new down before this poll. If a single
            // verified firing contact was still on its pad last poll, a retained
            // Pressed on the open look surface cannot belong to that same drag.
            // A continuing swipe from FIRE has a FIRE down or a Moved predecessor.
            if (!_waitForPointerUp && touches.Count == 1 && _claimedTouchIds.Count == 1 &&
                _witnessedFireDownId != -1 && _witnessedFireDownId == _lastPadSampleId &&
                _movedGameplayIds.Contains(_lastPadSampleId) && _fireTouchIds.Contains(_lastPadSampleId))
            {
                TouchLocation next = touches[0];
                if (next.Id == _lastPadSampleId && next.State == TouchLocationState.Moved &&
                    next.TryGetPreviousLocation(out var down) && down.State == TouchLocationState.Pressed)
                {
                    Vector2 old = MapTouchPosition(_lastPadSampleRaw, vp, touchSize.Width, touchSize.Height);
                    Vector2 start = MapTouchPosition(down.Position, vp, touchSize.Width, touchSize.Height);
                    Vector2 now = MapTouchPosition(next.Position, vp, touchSize.Width, touchSize.Height);
                    float step2 = Vector2.DistanceSquared(start, now);
                    float maxStep = .05f * Math.Min(vp.Width, vp.Height);
                    if (step2 > 0f && step2 <= maxStep * maxStep &&
                        CurrentLayout.FireButton.Contains((int)old.X, (int)old.Y) &&
                        IsOpenLookPoint(start, vp) && IsOpenLookPoint(now, vp))
                    {
                        ReleaseTouchId(next.Id);
                        _claimedTouchIds.Remove(next.Id);
                    }
                }
            }
            if (_movedGameplayIds.Count != 0)
            {
                if (!_waitForPointerUp)
                {
                    for (int i = 0; i < touches.Count; i++)
                    {
                        TouchLocation t = touches[i];
                        if (t.State == TouchLocationState.Pressed && _movedGameplayIds.Contains(t.Id) &&
                            !t.TryGetPreviousLocation(out _))
                        {
                            ReleaseTouchId(t.Id);
                            _claimedTouchIds.Remove(t.Id);
                        }
                    }
                }
                _movedGameplayIds.Clear();
            }
            _lastPadSampleId = -1;
            int previousLookId = _lookTouchId;
            bool freshLook = previousLookId == -1;
            Vector2 previousLookPoint = _lookPrevPos;
            Vector2 liftDelta = Vector2.Zero;
            bool sprintTap = false;
            Utility pending = Utility.None;
            if (_stickTouchId != -1 || _lookTouchId != -1)
            {
                bool stickStillDown = false, lookStillDown = false;
                for (int i = 0; i < touches.Count; i++)
                {
                    TouchLocation contact = touches[i];
                    if (contact.State is not (TouchLocationState.Pressed or TouchLocationState.Moved))
                        continue;
                    if (contact.Id == _stickTouchId) stickStillDown = true;
                    if (contact.Id == _lookTouchId) lookStillDown = true;
                }
                if (!stickStillDown) _stickTouchId = -1;
                if (!lookStillDown) _lookTouchId = -1;
            }
            // All simultaneous downs saw the same movement pad. Freeze its resting
            // or continuously owned footprint: on short screens the upper rim is
            // outside the fixed movement zone and must not turn into a look surface
            // mid-poll. Keep existing behavior if a floating owner just disappeared.
            int r = (int)CurrentLayout.StickRadius;
            Vector2 displayedStick = stickWasAtRest ? CurrentLayout.DefaultStickCenter : _stickOrigin;
            Rectangle occupiedStick = !stickWasAtRest && _stickTouchId == -1 ? Rectangle.Empty :
                new Rectangle((int)displayedStick.X - r, (int)displayedStick.Y - r, 2 * r, 2 * r);
            _seenTouchIds.Clear();

            for (int i = 0; i < touches.Count; i++)
            {
                TouchLocation t = touches[i];
                Vector2 pos = MapTouchPosition(t.Position, vp, touchSize.Width, touchSize.Height);
                _lastTouchPoint = pos;
                state.LastTouchPoint = pos;

                _seenTouchIds.Add(t.Id);
                if (t.State == TouchLocationState.Released && _previousLifts.Contains(Stamp(t)))
                {
                    // Re-polling this same solitary lift cannot issue an action or
                    // invalidate a neutral boundary that was already established.
                    if (allowShortFlick && touches.Count == 1)
                        _previousPointerNeutral = true;
                    continue;
                }

                if (t.State == TouchLocationState.Pressed)
                {
                    if (!_claimedTouchIds.Contains(t.Id))
                    {
                        HandleUnclaimedTouch(t, pos, vp, touchSize, ref state, ref sprintTap, ref pending, occupiedStick, isRelease: false);
                    }
                }
                else if (t.State == TouchLocationState.Moved)
                {
                    if (t.Id == _stickTouchId)
                    {
                        _stickCurrent = pos;
                    }
                    else if (t.Id == _lookTouchId)
                    {
                        Vector2 delta = pos - _lookPrevPos;
                        _lookPrevPos = pos;
                        state.LookDelta.X -= delta.X * sens;
                        state.LookDelta.Y += delta.Y * sens * invert;
                    }
                    else if (!_claimedTouchIds.Contains(t.Id))
                    {
                        // Handle touch streams where TmlMobile/FNA already consumed the Pressed state
                        // earlier in the frame, so buttons/sticks first appear in Moved state.
                        HandleUnclaimedTouch(t, pos, vp, touchSize, ref state, ref sprintTap, ref pending, occupiedStick, isRelease: false);
                        // For a fresh swipe wholly on the open look surface, a recorded
                        // Pressed position is as authoritative as one we polled ourselves.
                        // A thumb replant or arrival over a control still acquires quietly.
                        if (freshLook && _lookTouchId == t.Id && t.TryGetPreviousLocation(out var prior) &&
                            prior.State == TouchLocationState.Pressed && IsOpenLookPoint(pos, vp))
                        {
                            Vector2 start = MapTouchPosition(prior.Position, vp, touchSize.Width, touchSize.Height);
                            if (IsOpenLookPoint(start, vp))
                            {
                                Vector2 delta = pos - start;
                                state.LookDelta.X -= delta.X * sens;
                                state.LookDelta.Y += delta.Y * sens * invert;
                            }
                        }
                    }
                    // Edge actions also own their contact until lift. Otherwise a
                    // recycled slot leaves Jump lit or silently consumes the next press.
                    if (t.Id == _stickTouchId || t.Id == _lookTouchId || _fireTouchIds.Contains(t.Id) ||
                        _jumpTouchIds.Contains(t.Id) || _edgeActionTouchIds.Contains(t.Id))
                        _movedGameplayIds.Add(t.Id);
                }
                else if (t.State == TouchLocationState.Released)
                {
                    // Some backends deliver the last movement together with finger-up.
                    // Only an owned, continuous look trace can supply that final delta.
                    if (!freshLook && t.Id == previousLookId && (pos != previousLookPoint || touches.Count == 1) &&
                        t.TryGetPreviousLocation(out var prior) &&
                        prior.State is TouchLocationState.Pressed or TouchLocationState.Moved &&
                        MapTouchPosition(prior.Position, vp, touchSize.Width, touchSize.Height) == previousLookPoint)
                    {
                        bool open = IsOpenLookPoint(previousLookPoint, vp) && IsOpenLookPoint(pos, vp);
                        // Once a look thumb has slid over a combat pad, lifting there
                        // should apply the same last movement as another Moved packet.
                        // This does not claim the pad, or re-arm an unobserved next flick.
                        if (open || (prior.State == TouchLocationState.Moved &&
                            (OnSameCombatPad(previousLookPoint, pos) ||
                             ((touches.Count == 1 || accompaniedLookLift) && OnSameUtilityPad(previousLookPoint, pos)) ||
                             // A continuously sampled stick or held pad proves the second
                             // finger did not hand off the look role on this boundary.
                             (witnessedLookMove && !_waitForPointerUp &&
                              ((touches.Count == 1 && _claimedTouchIds.Count == 1) || accompaniedLookLift) &&
                              CrossesLocalCombatEdge(previousLookPoint, pos, vp)))))
                            liftDelta = pos - previousLookPoint;
                        // A verified solitary look lift is as neutral as an empty poll.
                        // Do not turn a missing contact, a button or a handoff into a flick.
                        if (open && touches.Count == 1 && _claimedTouchIds.Count == 1 && !_waitForPointerUp)
                            _previousPointerNeutral = true;
                    }

                    if (!_claimedTouchIds.Contains(t.Id))
                    {
                        // When FNA still has the exact down point, give a lone fast
                        // look flick the same angular displacement as a sampled drag.
                        if (allowShortFlick && freshLook && IsOpenLookPoint(pos, vp) &&
                            t.TryGetPreviousLocation(out var down) && down.State == TouchLocationState.Pressed)
                        {
                            Vector2 start = MapTouchPosition(down.Position, vp, touchSize.Width, touchSize.Height);
                            if (IsOpenLookPoint(start, vp) && !occupiedStick.Contains((int)start.X, (int)start.Y))
                            {
                                liftDelta = pos - start;
                                if (touches.Count == 1)
                                    _previousPointerNeutral = true;
                            }
                        }
                        // Handle ultra-short taps whose Pressed/Moved states were never observed before Released.
                        HandleUnclaimedTouch(t, pos, vp, touchSize, ref state, ref sprintTap, ref pending, occupiedStick, isRelease: true);
                    }

                    ReleaseTouchId(t.Id);
                    _claimedTouchIds.Remove(t.Id);
                }

                if (t.State is TouchLocationState.Pressed or TouchLocationState.Moved &&
                    (_fireTouchIds.Contains(t.Id) || _jumpTouchIds.Contains(t.Id)))
                {
                    _lastPadSampleId = t.Id;
                    _lastPadSampleRaw = t.Position;
                }
            }

            PruneUnseenClaimedTouchIds();

            if (_stickTouchId != -1)
            {
                ApplyFloatingStick(_stickOrigin, _stickCurrent, CurrentLayout.StickRadius, ref state);
            }

            // Like the other edge buttons, SPRINT fires once per poll. Two touch IDs
            // landing together on this pad should not cancel the same toggle.
            ApplyUtility(pending, ref state);
            if (sprintTap) _sprintToggleTouch = !_sprintToggleTouch;

            // A replacement thumb in the same snapshot always acquires quietly.
            if (_lookTouchId == -1 && liftDelta != Vector2.Zero)
            {
                state.LookDelta.X -= liftDelta.X * sens;
                state.LookDelta.Y += liftDelta.Y * sens * invert;
            }
            state.LookDragActive = _lookTouchId != -1;
            state.FireHeld |= _fireTouchIds.Count > 0;
            state.FireButtonActive = state.FireHeld;
            state.JumpButtonActive = state.JumpButtonActive || _jumpTouchIds.Count != 0;
        }

        private bool IsMovePoint(Point p)
        {
            if (CurrentLayout.LeftMoveZone.Contains(p)) return true;
            // A floating stick that already has an owner is no longer drawn at
            // home. Preserve the existing role of the surrounding look surface.
            if (_stickTouchId != -1) return false;
            // The scaled resting knob stays inside the square rim. Outside the
            // rim and the explicit movement zone, a new swipe belongs to look.
            int r = (int)CurrentLayout.StickRadius;
            Vector2 c = CurrentLayout.DefaultStickCenter;
            return new Rectangle((int)c.X - r, (int)c.Y - r, 2 * r, 2 * r).Contains(p);
        }

        // A short, already-moving look drag can finish a few pixels on the
        // other side of a combat button. The last sample is still look motion,
        // not a new pad press. Reject far cursor jumps and pad-to-pad travel.
        private bool CrossesLocalCombatEdge(Vector2 from, Vector2 to, Viewport vp)
        {
            bool fromOpen = IsOpenLookPoint(from, vp), toOpen = IsOpenLookPoint(to, vp);
            if (fromOpen == toOpen) return false;
            Vector2 onPad = fromOpen ? to : from;
            Point p = new((int)onPad.X, (int)onPad.Y);
            float span = MathF.Max(MathF.Abs(to.X - from.X), MathF.Abs(to.Y - from.Y));
            bool Near(Rectangle pad) => pad.Contains(p) && span <= .5f * Math.Min(pad.Width, pad.Height);
            return Near(CurrentLayout.FireButton) || Near(CurrentLayout.JumpButton) ||
                Near(CurrentLayout.ReloadButton) || Near(CurrentLayout.SprintButton);
        }

        private bool OnSameCombatPad(Vector2 from, Vector2 to)
        {
            Point a = new((int)from.X, (int)from.Y), b = new((int)to.X, (int)to.Y);
            bool Within(Rectangle pad) => pad.Contains(a) && pad.Contains(b);
            return Within(CurrentLayout.FireButton) || Within(CurrentLayout.JumpButton) ||
                Within(CurrentLayout.ReloadButton) || Within(CurrentLayout.SprintButton);
        }

        // A camera drag can cross a HUD button without transferring ownership.
        // An already-witnessed move and lift inside that same button carry motion,
        // not a new tap. Never infer a swipe from a button down or across its edge.
        private bool OnSameUtilityPad(Vector2 from, Vector2 to)
        {
            Point a = new((int)from.X, (int)from.Y), b = new((int)to.X, (int)to.Y);
            bool Within(Rectangle pad) => pad.Contains(a) && pad.Contains(b);
            return Within(CurrentLayout.QualityButton) || Within(CurrentLayout.PauseButton) ||
                Within(CurrentLayout.ResetButton) || Within(CurrentLayout.ExitButton);
        }

        private bool IsOpenLookPoint(Vector2 pos, Viewport vp)
        {
            Point p = new((int)pos.X, (int)pos.Y);
            return pos.X >= 0 && pos.Y >= 0 && pos.X < vp.Width && pos.Y < vp.Height &&
                !IsMovePoint(p) && !CurrentLayout.FireButton.Contains(p) &&
                !CurrentLayout.JumpButton.Contains(p) && !CurrentLayout.ReloadButton.Contains(p) &&
                !CurrentLayout.SprintButton.Contains(p) && !CurrentLayout.QualityButton.Contains(p) &&
                !CurrentLayout.PauseButton.Contains(p) && !CurrentLayout.ResetButton.Contains(p) &&
                !CurrentLayout.ExitButton.Contains(p);
        }

        private static Vector2 TouchClaimOrigin(TouchLocation touch, Vector2 current, Viewport vp,
            (int Width, int Height) touchSize)
        {
            // The host can consume Pressed before the mod reads this finger. When FNA
            // still knows the press, claim by that point, not a control crossed later.
            if (touch.State != TouchLocationState.Pressed &&
                touch.TryGetPreviousLocation(out TouchLocation previous) &&
                previous.State == TouchLocationState.Pressed)
                return MapTouchPosition(previous.Position, vp, touchSize.Width, touchSize.Height);

            return current;
        }

        // A missed press can first reach us as a move or release. A genuine press location
        // still wins, but a preceding move outside the landing pad is a known
        // crossing, not a tap. Never redirect it to the button the drag came from.
        private bool CrossedIntoGuardedButtonWithoutPress(TouchLocation touch, Vector2 pos, Viewport vp,
            (int Width, int Height) touchSize)
        {
            if (touch.State is not (TouchLocationState.Moved or TouchLocationState.Released) ||
                !touch.TryGetPreviousLocation(out TouchLocation previous) ||
                previous.State != TouchLocationState.Moved)
                return false;

            Vector2 mapped = MapTouchPosition(previous.Position, vp, touchSize.Width, touchSize.Height);
            Point at = new((int)pos.X, (int)pos.Y);
            Point from = new((int)mapped.X, (int)mapped.Y);
            if (at == from)
                return false;

            bool Entered(Rectangle button) => button.Contains(at) && !button.Contains(from);
            // Action pads bind on contact, not when a swipe crosses their edge.
            // This also covers an owned drag reacquired after a missing snapshot.
            return Entered(CurrentLayout.ExitButton) || Entered(CurrentLayout.ResetButton)
                || Entered(CurrentLayout.ReloadButton) || Entered(CurrentLayout.PauseButton)
                || Entered(CurrentLayout.QualityButton) || Entered(CurrentLayout.FireButton)
                || Entered(CurrentLayout.JumpButton) || Entered(CurrentLayout.SprintButton);
        }

        private void HandleUnclaimedTouch(TouchLocation t, Vector2 pos, Viewport vp,
            (int Width, int Height) touchSize, ref InputState state, ref bool sprintTap, ref Utility pending, Rectangle occupiedStick, bool isRelease)
        {
            _claimedTouchIds.Add(t.Id);
            if (CrossedIntoGuardedButtonWithoutPress(t, pos, vp, touchSize))
                return;
            Vector2 origin = TouchClaimOrigin(t, pos, vp, touchSize);
            // A new contact must start on the playable surface. Keep an edge
            // contact consumed until lift rather than letting it steal the camera
            // from the next in-bounds thumb. Already-owned drags can still cross out.
            if (!(origin.X >= 0f && origin.X < vp.Width && origin.Y >= 0f && origin.Y < vp.Height))
                return;
            Point pt = new((int)origin.X, (int)origin.Y);

            var hit = UtilityAt(CurrentLayout, pt);
            if (hit != Utility.None)
            {
                QueueUtility(ref pending, hit);
                return;
            }

            if (CurrentLayout.FireButton.Contains(pt))
            {
                if (!isRelease)
                {
                    _fireTouchIds.Add(t.Id);
                    if (t.State == TouchLocationState.Pressed && !t.TryGetPreviousLocation(out _))
                        _witnessedFireDownId = t.Id;
                }

                state.FireHeld = true;
                state.FireButtonActive = true;
                LogFireTrigger(t.State.ToString(), t.Id, t.Position, pos);
                return;
            }

            if (CurrentLayout.JumpButton.Contains(pt))
            {
                if (!isRelease)
                    _jumpTouchIds.Add(t.Id);

                state.JumpPressed = true;
                state.JumpButtonActive = true;
                return;
            }

            if (CurrentLayout.ReloadButton.Contains(pt))
            {
                if (!isRelease)
                    _edgeActionTouchIds.Add(t.Id);

                state.ReloadPressed = true;
                return;
            }

            if (CurrentLayout.SprintButton.Contains(pt))
            {
                if (!isRelease)
                    _edgeActionTouchIds.Add(t.Id);
                sprintTap = true;
                return;
            }

            if (isRelease)
                return;

            if (IsMovePoint(pt))
            {
                // A second left-zone contact is already claimed. Keep it inert for
                // this gesture rather than allowing it to take the camera role.
                if (_stickTouchId != -1)
                    return;
                _stickTouchId = t.Id;
                _stickOrigin = origin;
                _stickCurrent = pos;
                return;
            }

            if (_lookTouchId == -1 && !occupiedStick.Contains(pt))
            {
                _lookTouchId = t.Id;
                _lookPrevPos = pos;
            }
        }

        private void LogFireTrigger(string source, int touchId, Vector2 rawPos, Vector2 mappedPos)
        {
            if (_fireDiagLogCount >= 12)
                return;

            _fireDiagLogCount++;
            global::AetherfallFPS.AetherfallFPS.LogDiag(
                $"TouchFire claimed ({source}, id={touchId}): raw=({rawPos.X:F0},{rawPos.Y:F0}) mapped=({mappedPos.X:F0},{mappedPos.Y:F0}) rect={CurrentLayout.FireButton}");
        }

        private void PruneUnseenClaimedTouchIds()
        {
            if (_claimedTouchIds.Count == 0)
                return;

            _staleTouchIds.Clear();
            foreach (int id in _claimedTouchIds)
            {
                if (!_seenTouchIds.Contains(id))
                    _staleTouchIds.Add(id);
            }

            for (int i = 0; i < _staleTouchIds.Count; i++)
            {
                int id = _staleTouchIds[i];
                if (_witnessedFireDownId == id) _witnessedFireDownId = -1;
                _claimedTouchIds.Remove(id);
                _fireTouchIds.Remove(id);
                _jumpTouchIds.Remove(id);
                _edgeActionTouchIds.Remove(id);
            }
        }

        private void ProcessDesktopMouse(MouseState mouse, Viewport vp, AetherfallConfig cfg, bool viewportChanged, ref InputState state)
        {
            // A press begun on a letterbox bar belongs to the surrounding window.
            // Do not turn its screen position into aim (or skip the opening pan),
            // even if the held pointer later crosses into the playable viewport.
            if (mouse.LeftButton == ButtonState.Released) _outsideDesktopDrag = false;
            else if (_prevMouse.LeftButton == ButtonState.Released && !vp.Bounds.Contains(mouse.X, mouse.Y))
                _outsideDesktopDrag = true;
            if (_outsideDesktopDrag)
            {
                _mouseLocked = false; // Rebaseline on lift; never apply the parked cursor offset.
                return;
            }

            int cx = vp.X + vp.Width / 2;
            int cy = vp.Y + vp.Height / 2;
            float sens = (cfg?.MouseSensitivity ?? 0.25f) * 0.008f;
            float invert = (cfg?.InvertY ?? false) ? 1f : -1f;

            // A symmetric inset resize (or an odd-pixel resize) can keep the
            // integer center unchanged. The reflow sample is still not evidence of aim.
            if (!_mouseLocked || viewportChanged || _lockCenter.X != cx || _lockCenter.Y != cy)
            {
                // Recentring invalidates the cursor displacement, not a desktop
                // trigger already held on the previous poll. Do not turn a resize
                // into a release/repress, or arm a new click on a moving viewport.
                bool continuingFire = _mouseLocked && _prevFireHeld && _prevMouse.LeftButton == ButtonState.Pressed;
                if (!_blockMouseFire && mouse.LeftButton == ButtonState.Pressed &&
                    (continuingFire || (!_mouseLocked && !viewportChanged)))
                    state.FireHeld = true;
                _lockCenter = new Point(cx, cy);
                try { Mouse.SetPosition(cx, cy); _mouseLocked = true; } catch { _mouseLocked = false; }
                return;
            }

            int dx = mouse.X - cx;
            int dy = mouse.Y - cy;

            if (dx != 0 || dy != 0)
            {
                state.LookDelta.X -= dx * sens;
                state.LookDelta.Y += dy * sens * invert;
                try { Mouse.SetPosition(cx, cy); } catch { }
            }

            if (!_blockMouseFire && mouse.LeftButton == ButtonState.Pressed)
                state.FireHeld = true;
        }

        private void ProcessMouseFallbackForMobile(MouseState mouse, Viewport vp, AetherfallConfig cfg, bool stableLayout, ref InputState state)
        {
            bool pressed = mouse.LeftButton == ButtonState.Pressed;
            bool justPressed = pressed && _prevMouse.LeftButton == ButtonState.Released;
            Point pt = MouseOnViewport(mouse, vp);

            // A touch-to-mouse host may report the final drag sample on button-up.
            // Accept only a short continuation of the immediately preceding owned
            // look step: either in open space or already over one unchanged HUD pad.
            // Starting on a pad, an unsupported edge crossing, a warp or a layout
            // change is not a continuation. Never dispatch the crossed pad.
            Vector2 step = new(mouse.X - _prevMouse.X, mouse.Y - _prevMouse.Y);
            float maxLiftStep = .05f * Math.Min(vp.Width, vp.Height);
            // Bound both the heading change (45 degrees) and speed-up (2x).
            float forward = Vector2.Dot(step, _lastFallbackLookStep);
            float stepSq = step.LengthSquared(), priorSq = _lastFallbackLookStep.LengthSquared();
            Vector2 from = new(_prevMouse.X - vp.X, _prevMouse.Y - vp.Y), to = new(pt.X, pt.Y);
            bool finalLook = !pressed && _prevMouse.LeftButton == ButtonState.Pressed &&
                !_blockMouseFire && _fallbackDrag == Drag.Look && stableLayout &&
                forward > 0f && 2f * forward * forward >= stepSq * priorSq &&
                stepSq <= 4f * priorSq && stepSq <= maxLiftStep * maxLiftStep &&
                ((IsOpenLookPoint(from, vp) && IsOpenLookPoint(to, vp)) ||
                 (priorSq <= maxLiftStep * maxLiftStep &&
                  vp.Bounds.Contains(_prevMouse.X, _prevMouse.Y) && vp.Bounds.Contains(mouse.X, mouse.Y) &&
                  // A toolbar crossing never transfers an owned look drag. Releasing
                  // inside that same pill should move the camera just like another held sample.
                  (OnSameUtilityPad(from, to) || (OnSameCombatPad(from, to) &&
                   UtilityAt(CurrentLayout, new Point((int)from.X, (int)from.Y)) == Utility.None &&
                   UtilityAt(CurrentLayout, pt) == Utility.None) ||
                   // Two consecutive short, aligned held samples establish a swipe.
                   // Its final step may cross one nearby combat edge, as with a
                   // native look lift. Do not infer a crossing from a lone move.
                   (_steadyFallbackLook && UtilityAt(CurrentLayout, new Point((int)from.X, (int)from.Y)) == Utility.None &&
                    UtilityAt(CurrentLayout, pt) == Utility.None && CrossesLocalCombatEdge(from, to, vp)))));

            if (!pressed || _blockMouseFire)
            {
                _fallbackDrag = Drag.None;
            }
            else if (justPressed)
            {
                _fallbackContactDown = true;
                // Bind the entire fallback drag once. Crossing a button while aiming cannot fire.
                _fallbackDrag = Drag.Consumed;
                if (vp.Bounds.Contains(mouse.X, mouse.Y) && !CheckUtilityButtons(pt, ref state))
                {
                    if (CurrentLayout.JumpButton.Contains(pt))
                    {
                        // Keep the pad lit until lift, but jump only on the down edge.
                        _fallbackDrag = Drag.Jump;
                        state.JumpPressed = true;
                    }
                    else if (CurrentLayout.ReloadButton.Contains(pt))
                    {
                        _fallbackDrag = Drag.Reload;
                        state.ReloadPressed = true;
                    }
                    else if (CurrentLayout.SprintButton.Contains(pt)) _sprintToggleTouch = !_sprintToggleTouch;
                    else if (CurrentLayout.FireButton.Contains(pt)) _fallbackDrag = Drag.Fire;
                    else if (IsMovePoint(pt))
                    {
                        // Touch-to-mouse hosts still get a floating stick: the first contact
                        // positions it rather than immediately moving the player.
                        _fallbackDrag = Drag.Stick;
                        _stickOrigin = new Vector2(pt.X, pt.Y);
                    }
                    else _fallbackDrag = Drag.Look;
                }
            }
            if (_fallbackDrag == Drag.Jump) state.JumpButtonActive = true;
            if (_fallbackDrag == Drag.Fire) state.FireHeld = state.FireButtonActive = true;
            if (_fallbackDrag == Drag.Stick)
            {
                ApplyFloatingStick(_stickOrigin, new Vector2(pt.X, pt.Y), CurrentLayout.StickRadius, ref state);
            }
            _steadyFallbackLook = _fallbackDrag == Drag.Look && !justPressed &&
                forward > 0f && 2f * forward * forward >= stepSq * priorSq &&
                stepSq <= 4f * priorSq && stepSq <= maxLiftStep * maxLiftStep &&
                priorSq <= maxLiftStep * maxLiftStep;
            _lastFallbackLookStep = _fallbackDrag == Drag.Look && !justPressed ? step : Vector2.Zero;
            if (_fallbackDrag == Drag.Look || finalLook)
            {
                // Ownership starts at contact, like a native look finger. Give the
                // player the opening camera now, without applying the old cursor offset.
                state.LookDragActive = !finalLook;
                if (justPressed) return;
                float sens = (cfg?.TouchSensitivity ?? 0.65f) * 0.0055f;
                float invert = (cfg?.InvertY ?? false) ? 1f : -1f;
                state.LookDelta.X -= step.X * sens;
                state.LookDelta.Y += step.Y * sens * invert;
            }
        }

        private static void ApplyFloatingStick(Vector2 origin, Vector2 current, float radius, ref InputState state)
        {
            Vector2 diff = current - origin;
            float len = diff.Length();
            if (len > radius)
            {
                diff = diff / len * radius;
                len = radius;
            }

            float deadzone = radius * 0.10f;
            if (len > deadzone)
            {
                float mag = (len - deadzone) / (radius - deadzone);
                Vector2 dir = diff / len;
                state.MoveAxis = new Vector2(dir.X * mag, -dir.Y * mag);
            }

            state.LeftStickActive = true;
            state.LeftStickCenter = origin;
            state.LeftStickKnob = origin + diff;
        }

        private void ClearCombatTouchIds()
        {
            _movedGameplayIds.Clear();
            _witnessedFireDownId = -1;
            _lastPadSampleId = -1;
            _stickTouchId = -1;
            _lookTouchId = -1;
            _fireTouchIds.Clear();
            _jumpTouchIds.Clear();
            _edgeActionTouchIds.Clear();
        }

        private void ReleaseTouchId(int id)
        {
            if (_witnessedFireDownId == id) _witnessedFireDownId = -1;
            if (_stickTouchId == id) _stickTouchId = -1;
            if (_lookTouchId == id) _lookTouchId = -1;
            _fireTouchIds.Remove(id);
            _jumpTouchIds.Remove(id);
            _edgeActionTouchIds.Remove(id);
        }

        public static Vector2 MapTouchPosition(Vector2 raw, Viewport vp)
        {
            return MapTouchPosition(raw, vp, TouchPanel.DisplayWidth, TouchPanel.DisplayHeight);
        }

        private static Vector2 MapTouchPosition(Vector2 raw, Viewport vp, int dw, int dh)
        {
            if (dw > 0 && dh > 0 && (dw != vp.Width || dh != vp.Height))
            {
                // FNA rectangles have inclusive left/top and exclusive right/bottom edges.
                // Preserve the established fractional drag mapping; repair only an exact
                // pixel boundary lost in the intermediate normalized float (e.g. 468/720*360).
                static float Axis(float rawCoord, int source, int target)
                {
                    float mapped = rawCoord / source * target;
                    float pixel = MathF.Round(mapped);
                    return mapped != pixel && (double)rawCoord * target == (double)pixel * source
                        ? pixel : mapped;
                }
                return new Vector2(Axis(raw.X, dw, vp.Width), Axis(raw.Y, dh, vp.Height));
            }
            return raw;
        }
    }
}
