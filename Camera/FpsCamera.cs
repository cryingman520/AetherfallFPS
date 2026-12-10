using System;
using Microsoft.Xna.Framework;

namespace AetherfallFPS.Camera
{
    // Optional scene-owned bounds; the camera has no dependency on a particular map.
    internal interface ICameraNearBounds
    {
        float LimitNearPlane(Vector3 eye, Vector3 forward, Vector3 right, float tanX, float tanY, float nominal);
    }

    public class FpsCamera
    {
        public Vector3 Position { get; set; }
        public float Yaw { get; private set; }   // Radians; 0 looks along -Z
        public float Pitch { get; private set; } // Radians; clamped to +/- 85 deg

        public float FieldOfViewDeg { get; set; } = 72f;
        public float NearPlane { get; set; } = 0.25f;
        public float FarPlane { get; set; } = 650f;

        private float _bobPhase;
        private float _bobOffset;

        private const float MaxPitchRad = 1.4835f; // ~85 degrees

        public void Reset(Vector3 position, float yawRad = 0f, float pitchRad = -0.06f)
        {
            Position = position;
            Yaw = yawRad;
            Pitch = MathHelper.Clamp(pitchRad, -MaxPitchRad, MaxPitchRad);
            _bobPhase = 0f;
            _bobOffset = 0f;
        }

        public void Rotate(float deltaYawRad, float deltaPitchRad)
        {
            Yaw = MathHelper.WrapAngle(Yaw + deltaYawRad);
            Pitch = MathHelper.Clamp(Pitch + deltaPitchRad, -MaxPitchRad, MaxPitchRad);
        }

        public Vector3 Forward
        {
            get
            {
                float cosPitch = MathF.Cos(Pitch);
                return new Vector3(
                    -MathF.Sin(Yaw) * cosPitch,
                    MathF.Sin(Pitch),
                    -MathF.Cos(Yaw) * cosPitch
                );
            }
        }

        public Vector3 FlatForward => new Vector3(-MathF.Sin(Yaw), 0f, -MathF.Cos(Yaw));

        public Vector3 FlatRight => new Vector3(MathF.Cos(Yaw), 0f, -MathF.Sin(Yaw));

        public void UpdateHeadBob(float horizontalSpeed, bool grounded, float dt)
        {
            if (grounded && horizontalSpeed > 0.5f)
            {
                float freq = horizontalSpeed > 7.5f ? 11.5f : 8.2f;
                float amp = horizontalSpeed > 7.5f ? 0.065f : 0.038f;
                _bobPhase += dt * freq;
                _bobOffset = MathHelper.Lerp(_bobOffset, MathF.Sin(_bobPhase) * amp, Math.Clamp(dt * 14f, 0f, 1f));
            }
            else
            {
                _bobOffset = MathHelper.Lerp(_bobOffset, 0f, Math.Clamp(dt * 10f, 0f, 1f));
            }
        }

        public Matrix GetViewMatrix()
        {
            Vector3 eye = Position + new Vector3(0f, _bobOffset, 0f);
            return Matrix.CreateLookAt(eye, eye + Forward, Vector3.Up);
        }

        internal Matrix GetProjectionMatrix(float aspectRatio, ICameraNearBounds scene)
        {
            Matrix projection = GetProjectionMatrix(aspectRatio);
            if (scene == null) return projection;
            Vector3 eye = Position + new Vector3(0f, _bobOffset, 0f);
            float near = scene.LimitNearPlane(eye, Forward, FlatRight,
                1f / projection.M11, 1f / projection.M22, NearPlane);
            if (near < NearPlane)
            {
                // Only depth changes. Framing, screen-space aim and the 650 m far limit stay fixed.
                projection.M33 = FarPlane / (near - FarPlane);
                projection.M43 = near * projection.M33;
            }
            return projection;
        }

        public Matrix GetProjectionMatrix(float aspectRatio)
        {
            float safeAspect = aspectRatio > 0.01f ? aspectRatio : 16f / 9f;
            float fovRad = MathHelper.ToRadians(MathHelper.Clamp(FieldOfViewDeg, 50f, 110f));
            return Matrix.CreatePerspectiveFieldOfView(fovRad, safeAspect, NearPlane, FarPlane);
        }
    }
}
