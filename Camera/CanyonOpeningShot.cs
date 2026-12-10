using System;
using Microsoft.Xna.Framework;

namespace AetherfallFPS.Camera
{
    // A single fixed-eye pan, never a second camera. Combat rays, the horizon
    // and the HUD share the same orientation, even during the handoff.
    internal sealed class CanyonOpeningShot
    {
        private const float Reveal = 0.62f;
        // Give the lit gate a readable beat before panning back to the trail.
        // Keep the original reveal, player takeover and total handoff time.
        private const float HoldUntil = Reveal + 0.42f;
        private const float Duration = 2.25f;
        private float _age;
        private float _homeYaw, _homePitch, _yawOffset, _pitchOffset;
        private bool _active;

        public void Begin(FpsCamera camera, Vector3 nearMark)
        {
            _homeYaw = camera.Yaw;
            _homePitch = camera.Pitch;
            var v = nearMark - camera.Position;
            float horizontal = MathF.Sqrt(v.X * v.X + v.Z * v.Z);
            if (!(horizontal > 0.02f) || !float.IsFinite(horizontal) || !float.IsFinite(v.Y))
            {
                Cancel();
                return;
            }

            // Reveal the lantern from the trail heading without losing the path.
            // Begin at that heading: an immediate input now gets the unmodified view.
            _yawOffset = Math.Clamp(MathHelper.WrapAngle(MathF.Atan2(-v.X, -v.Z) - _homeYaw) * 0.67f, -0.175f, 0.175f);
            _pitchOffset = Math.Clamp((MathF.Atan2(v.Y, horizontal) - _homePitch) * 0.58f, -0.060f, 0.060f);
            _age = 0f;
            _active = true;
        }

        public void Cancel() => _active = false;

        public void Update(FpsCamera camera, float dt, bool yieldToPlayer)
        {
            if (!_active) return;
            // Do not spring back to the authored shot on input or setting changes.
            if (yieldToPlayer) { Cancel(); return; }
            if (!(dt > 0f) || !float.IsFinite(dt)) return;
            _age = Math.Min(Duration, _age + dt);
            float weight = _age < Reveal ? Ease(_age / Reveal)
                : _age <= HoldUntil ? 1f
                // A rounded quintic can exceed 1 near the endpoint. Never
                // pan even a fraction of a pixel past the home heading.
                : _age < Duration ? MathF.Max(0f, 1f - Ease((_age - HoldUntil) / (Duration - HoldUntil)))
                : 0f;
            float yaw = _homeYaw + _yawOffset * weight;
            float pitch = _homePitch + _pitchOffset * weight;
            // Let the far skyline read as the lantern yields to the trail. Only
            // the return arches upward; a straight-ahead mark needs no arc.
            // The cubic bump has zero speed and acceleration at both joins.
            if (_age > HoldUntil && _age < Duration)
            {
                float u = (_age - HoldUntil) / (Duration - HoldUntil);
                float arch = 4f * u * (1f - u);
                pitch += MathF.Abs(_yawOffset) * 0.19f * arch * arch * arch;
            }
            camera.Rotate(MathHelper.WrapAngle(yaw - camera.Yaw), pitch - camera.Pitch);
            if (_age >= Duration) Cancel();
        }

        // Zero speed and acceleration at either end: reveal, dwell and return join smoothly.
        private static float Ease(float t) => t * t * t * (t * (t * 6f - 15f) + 10f);
    }
}
