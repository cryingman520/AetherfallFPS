using System;
using Microsoft.Xna.Framework;

namespace AetherfallFPS.World
{
    // Meter-scale relief belongs to the shared heightfield, not to a visual-only mesh.
    internal static class CanyonRelief
    {
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("AETHERFALL_RELIEF") != "0";

        // Set to 0 for an exact 0.2.10 bedding profile (base relief stays enabled).
        private static readonly bool RunoffCuts = Environment.GetEnvironmentVariable("AETHERFALL_RUNOFF_CUTS") != "0";
        private static readonly bool NorthRampRelief =
            Environment.GetEnvironmentVariable("AETHERFALL_NORTH_RAMP_RELIEF") != "0";

        internal static float RockShelves(float x, float z, float axisDistance, float slopeHeight)
        {
            if (!Enabled)
                return 0f;
            if (z < 0f)
                return NorthRampRelief ? NorthRampBeds(x, z, axisDistance, slopeHeight) : 0f;
            if (z <= 10f || z >= 107f || axisDistance <= 14f || axisDistance >= 46f)
                return 0f;

            float nearFlank = Smooth(14f, 24f, axisDistance) * (1f - Smooth(36f, 46f, axisDistance));
            float alongCanyon = Smooth(10f, 28f, z) * (1f - Smooth(89f, 107f, z));
            // Keep the original Signal Gate floor/collision and the camera's startup pocket.
            float outsideGate = 1f - Smooth(48f, 59f, z) * (1f - Smooth(10f, 17f, MathF.Abs(x)));
            float warp = MathF.Sin(z * 0.113f + x * 0.062f);
            float bedding = (slopeHeight + 0.31f * warp + 0.11f * MathF.Sin(z * 0.41f)) * 0.43f;
            float phase = bedding - MathF.Floor(bedding);
            // Broader ledges with rounded lips and an incised sediment seam.
            float ledge = Smooth(0.04f, 0.31f, phase) * (1f - Smooth(0.57f, 0.95f, phase));
            float seam = 1f - Smooth(0.03f, 0.25f, MathF.Min(phase, 1f - phase));
            float ribs = MathF.Sin(z * 0.22f + 1.4f * warp + x * 0.092f);
            float chips = MathF.Sin(z * 0.71f + x * 0.48f) * MathF.Sin(z * 0.34f - x * 0.63f);
            float strata = 0.58f * ledge - 0.20f * seam + 0.15f * ribs + 0.065f * chips;
            if (RunoffCuts)
            {
                // Two drainage catchments per wall. They meander across the bedding rather
                // than following it. Toward the cliff toe, each channel spreads into a fan.
                bool west = x < 0f; // The active flank interval excludes the center axis.
                float u = Smooth(17f, 39f, axisDistance);
                float first = (west ? 47.5f : 42f) + (west ? 4.5f : -3.5f) * u + 1.15f * warp;
                float second = (west ? 69f : 75f) + (west ? 4f : -5.5f) * u - 1.35f * ribs;
                float distance = MathF.Min(MathF.Abs(z - first), MathF.Abs(z - second));
                float channel = 1f - Smooth(0.45f, 4.8f - 1.4f * u, distance);
                // Cut the projecting lip more deeply than the recess. Fine sediment partly
                // fills seams on the lower fan. The shared heightfield keeps contact exact.
                strata += channel * ((1f - u) * 0.12f * seam
                    - (0.25f + 0.75f * u) * (0.11f + 0.27f * ledge));
            }
            return nearFlank * alongCanyon * outsideGate * strata;
        }

        private static float NorthRampBeds(float x, float z, float axisDistance, float slopeHeight)
        {
            // Shore crossing and all of the ramp's 16 m blend corridor are
            // untouched. Keep meters of slack so contact and bent normal
            // samples at the walking edge also continue to match the old path.
            if (z <= -67f || z >= -54.1f || axisDistance <= 18.5f || axisDistance >= 38f)
                return 0f;

            // The shelf is exposed at the turn, not under legacy gate or tree
            // foundations. Fade into the flatter rock at each end.
            float rampLength = Smooth(-67f, -63.8f, z) * (1f - Smooth(-58f, -54.1f, z));
            float flank = Smooth(18.5f, 23.5f, axisDistance) * (1f - Smooth(31f, 38f, axisDistance));
            // Geologic layers tilt down-valley. Slow waviness pinches the
            // exposed lobe rather than drawing parallel, identical channels.
            float fold = MathF.Sin(z * 0.104f + x * 0.062f);
            float bed = (slopeHeight + (z + 52f) * 0.071f + fold * 0.53f) * 0.29f;
            float phase = bed - MathF.Floor(bed);
            float wear = 0.79f + 0.21f * MathF.Sin(z * 0.247f - x * 0.076f);
            float lip = Smooth(0.13f, 0.37f, phase) * (1f - Smooth(0.59f, 0.95f, phase));
            float joint = 1f - Smooth(0.032f, 0.24f, MathF.Min(phase, 1f - phase));
            float toe = MathF.Sin(z * 0.224f + x * 0.138f + fold);
            return rampLength * flank * (0.335f * wear * lip - 0.135f * joint + 0.068f * toe);
        }

        internal static float Smooth(float edge0, float edge1, float value)
        {
            float t = Math.Clamp((value - edge0) / (edge1 - edge0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }
    }

    // A heightfield approximation of sky visibility and warm ground bounce. Built once,
    // blended into existing vertex colors; no new texture, draw call or per-frame rays.
    internal sealed class CanyonAmbientBake
    {
        internal static readonly bool Enabled = Environment.GetEnvironmentVariable("AETHERFALL_BOUNCE") != "0";
        private const float Step = 3f;
        private const float Origin = -132f;
        private const int Count = 89;
        private readonly Vector3[] _probes = new Vector3[Count * Count];
        private static readonly Vector2[] Directions =
        {
            new(1f, 0f), new(0f, 1f), new(-1f, 0f), new(0f, -1f),
            new(0.70710678f, 0.70710678f), new(-0.70710678f, 0.70710678f),
            new(-0.70710678f, -0.70710678f), new(0.70710678f, -0.70710678f)
        };

        internal CanyonAmbientBake(Func<float, float, float> height, Vector3 sunDirection, float waterLevel)
        {
            for (int iz = 0; iz < Count; iz++)
            for (int ix = 0; ix < Count; ix++)
            {
                float x = Origin + ix * Step, z = Origin + iz * Step;
                float h = height(x, z), open = 0f, bounce = 0f;
                foreach (Vector2 dir in Directions)
                {
                    float near = height(x + dir.X * 2.8f, z + dir.Y * 2.8f);
                    float far = height(x + dir.X * 9f, z + dir.Y * 9f);
                    float horizon = MathF.Max((near - h) / 2.8f, (far - h) / 9f);
                    open += 1f - 0.93f * CanyonRelief.Smooth(0.08f, 0.92f, horizon);

                    // The opposite slope is warm only when its inward side faces twilight.
                    float facesSun = Math.Clamp(-dir.X * sunDirection.X - dir.Y * sunDirection.Z + 0.13f, 0f, 1f);
                    float wall = CanyonRelief.Smooth(0.09f, 0.58f, horizon);
                    float dry = CanyonRelief.Smooth(waterLevel, waterLevel + 2.2f, MathF.Max(near, far));
                    bounce += wall * facesSun * dry;
                }
                _probes[iz * Count + ix] = new Vector3(open / Directions.Length, Math.Clamp(bounce * 0.40f, 0f, 1f), 0f);
            }
        }

        internal Vector3 Gain(float x, float z, float h, Vector3 normal, float waterLevel)
        {
            float px = Math.Clamp((x - Origin) / Step, 0f, Count - 1);
            float pz = Math.Clamp((z - Origin) / Step, 0f, Count - 1);
            int ix = Math.Min((int)px, Count - 2), iz = Math.Min((int)pz, Count - 2);
            int i = iz * Count + ix;
            Vector3 a = Vector3.Lerp(_probes[i], _probes[i + 1], px - ix);
            Vector3 b = Vector3.Lerp(_probes[i + Count], _probes[i + Count + 1], px - ix);
            Vector3 value = Vector3.Lerp(a, b, pz - iz);
            float dry = CanyonRelief.Smooth(waterLevel + 0.18f, waterLevel + 2f, h);
            float up = Math.Clamp(normal.Y, 0f, 1f);
            float shelter = (1f - value.X) * 0.41f;
            float sky = value.X * (0.32f + 0.68f * up);
            float ground = value.Y * (1f - 0.30f * up);
            Vector3 colored = new Vector3(0.99f, 0.99f, 1.01f) - new Vector3(0.96f, 0.91f, 0.93f) * shelter
                + new Vector3(0.02f, 0.071f, 0.133f) * sky
                + new Vector3(0.34f, 0.16f, 0.038f) * ground;
            return Vector3.Lerp(Vector3.One, colored, dry);
        }

        internal static Color Apply(Color original, Vector3 gain)
        {
            Vector3 c = original.ToVector3() * gain;
            return new Color(Math.Clamp(c.X, 0f, 1f), Math.Clamp(c.Y, 0f, 1f), Math.Clamp(c.Z, 0f, 1f), original.A / 255f);
        }
    }
}
