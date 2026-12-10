using Microsoft.Xna.Framework;

namespace AetherfallFPS.Core
{
    public static class AetherfallState
    {
        public static bool IsActive { get; private set; }
        public static bool IsPaused { get; set; }
        public static bool TouchModePreferred { get; set; }

        // Player 3D physical state (meters)
        public static Vector3 PlayerFeetPosition;
        public static Vector3 PlayerVelocity;
        public static bool IsGrounded;
        public static float EyeHeight = 1.72f;
        public static float WalkSpeed = 6.2f;
        public static float SprintMultiplier = 1.65f;
        public static float JumpVelocity = 7.4f;
        public static float Gravity = 20.5f;

        // M0 dry-fire feedback timer
        public static float FirePulseTimer;
        public static int TotalShotsFired;

        public static void Enter(Vector3 spawnFeetPosition)
        {
            IsActive = true;
            IsPaused = false;
            PlayerFeetPosition = spawnFeetPosition;
            PlayerVelocity = Vector3.Zero;
            IsGrounded = true;
            FirePulseTimer = 0f;
            TotalShotsFired = 0;
            AetherfallFPS.LogDiag($"Entered Aetherfall 3D mode at spawn {spawnFeetPosition}.");
        }

        public static void Exit()
        {
            if (!IsActive)
                return;

            IsActive = false;
            IsPaused = false;
            PlayerVelocity = Vector3.Zero;
            AetherfallFPS.LogDiag("Exited Aetherfall 3D mode cleanly.");
        }

        public static void ResetSpawn(Vector3 spawnFeetPosition)
        {
            PlayerFeetPosition = spawnFeetPosition;
            PlayerVelocity = Vector3.Zero;
            IsGrounded = true;
            IsPaused = false;
            // A new run starts with a clean shot counter and no previous muzzle bloom.
            TotalShotsFired = 0;
            FirePulseTimer = 0f;
        }
    }
}
