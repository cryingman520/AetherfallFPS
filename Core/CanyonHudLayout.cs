using System;
using Microsoft.Xna.Framework;
using AetherfallFPS.Combat;

namespace AetherfallFPS.Core
{
    internal enum CompassCue
    {
        Ahead,
        TurnLeft,
        TurnRight,
        Behind
    }

    internal enum BasinHudCue
    {
        LineClear,
        Blocked,
        BlockedOffAxis,
        TurnLeft,
        TurnRight,
        TurnAround,
        LookUp,
        LookDown,
        FaceMarker
    }

    internal static class CanyonHudLayout
    {
        internal static int ReadOnlyInset(int screenWidth, int configuredSidePadding, bool usingTouch) =>
            usingTouch ? Math.Clamp(configuredSidePadding, 12, Math.Max(12, screenWidth / 10)) : 12;

        internal static bool NeedsStackedObjective(int controlsLeft, bool showPerf, int sideInset) =>
            controlsLeft < sideInset + (showPerf ? 540 : 220);

        internal static Rectangle ObjectiveLane(int screenWidth, int controlsLeft, int controlsBottom,
            bool showPerf, int sideInset)
        {
            bool stacked = NeedsStackedObjective(controlsLeft, showPerf, sideInset);
            int left = stacked || !showPerf ? sideInset : sideInset + 320;
            int right = stacked ? screenWidth - sideInset : Math.Min(screenWidth - sideInset, controlsLeft - 10);
            return new Rectangle(left, stacked ? controlsBottom + 9 : 12, Math.Max(0, right - left), 28);
        }

        internal static string RampObjectiveCopy(string original, float originalTextWidth, int laneWidth,
            bool usingTouch, int? handoffSeconds, int? waveTwoRemaining)
        {
            bool arriving = handoffSeconds.GetValueOrDefault() > 0;
            bool active = waveTwoRemaining.GetValueOrDefault() > 0;
            if (!usingTouch || (!arriving && !active) || !float.IsFinite(originalTextWidth) || originalTextWidth <= 0f)
                return original;

            // Keep the familiar copy when it can still be read comfortably in its old lane.
            // This uses the same inner horizontal margin as DrawObjectiveAndCompassHud.
            float room = laneWidth - 24f;
            const float preferredMinScale = 0.70f;
            if (room >= originalTextWidth * preferredMinScale)
                return original;

            // In the compact Chinese line keep the objective and the number;
            // the English fallback uses a Latin-width heuristic.
            if (AetherfallCombatSystem.UsesChineseMissionText)
                return arriving ? $"北坡倒计时 {handoffSeconds.Value} 秒" : $"北坡剩 {waveTwoRemaining.Value} 个目标";

            string compact = arriving
                ? $"BASIN CLEAR | RAMP 2 IN {handoffSeconds.Value}s"
                : $"RAMP 2/3 | {waveTwoRemaining.Value} LEFT";
            float averageGlyphWidth = originalTextWidth / Math.Max(1, original.Length);
            // A two-glyph allowance favors the shorter label in a cramped safe lane.
            // The draw hook still measures the final selected string with the real font.
            if (room >= (compact.Length + 2) * averageGlyphWidth * preferredMinScale)
                return compact;

            return arriving ? $"RAMP 2 IN {handoffSeconds.Value}s" : $"RAMP: {waveTwoRemaining.Value} LEFT";
        }

        internal static Rectangle BasinSightlineBadge(Rectangle lane, int screenHeight,
            int combatLeft, int combatTop, bool compassFits) =>
            ObjectiveSubrow(lane, screenHeight, combatLeft, combatTop, compassFits ? 48 : 30);

        internal static Rectangle ReserveShortBasinBadge(Rectangle lane, int screenHeight, int controlsBottom,
            int combatLeft, int combatTop)
        {
            // Only reclaim stacked-row padding when the compact Basin badge otherwise
            // cannot fit above the reticle. Keep at least 2px below the utility buttons.
            const int compactOffset = 30, minBadgeHeight = 14, reticleMargin = 16;
            int shortfall = lane.Y + compactOffset + minBadgeHeight - (screenHeight / 2 - reticleMargin);
            if (shortfall <= 0 || shortfall > lane.Y - controlsBottom - 2 || lane.Y + 70 <= combatTop)
                return lane;

            var raised = new Rectangle(lane.X, lane.Y - shortfall, lane.Width, lane.Height);
            return BasinSightlineBadge(raised, screenHeight, combatLeft, combatTop, raised.Y + 70 <= combatTop).Width > 0
                ? raised : lane;
        }

        internal static Rectangle CompactBossGauge(Rectangle lane, int screenHeight, int combatLeft, int combatTop) =>
            ObjectiveSubrow(lane, screenHeight, combatLeft, combatTop, 30);

        private static Rectangle ObjectiveSubrow(Rectangle lane, int screenHeight,
            int combatLeft, int combatTop, int rowOffset)
        {
            // A Wave 3 health strip can reuse the compass row when there is no room
            // for both rows. Neither it nor the Basin hint may cover the reticle or pads.
            int y = lane.Y + rowOffset;
            int height = Math.Min(17, screenHeight / 2 - 16 - y);
            int right = y + height > combatTop - 4 ? Math.Min(lane.Right, combatLeft - 6) : lane.Right;
            int available = right - lane.Left;
            int width = Math.Min(232, available);
            if (width < 96 || height < 14)
                return Rectangle.Empty;

            return new Rectangle(lane.X + (available - width) / 2, y, width, height);
        }

        internal static string CompactBossGaugeCopy(float health, float maximum)
        {
            if (!float.IsFinite(health) || !float.IsFinite(maximum) || maximum <= 0f)
                return AetherfallCombatSystem.MissionLine("WARDEN", "守卫");

            // Do not round a still-living boss to 0% or a damaged boss back to 100%.
            int displayed = health <= 0f ? 0 : health >= maximum ? 100
                : Math.Clamp((int)Math.Round((double)health / maximum * 100d), 1, 99);
            return AetherfallCombatSystem.UsesChineseMissionText ? $"守卫 {displayed}%" : $"WARDEN {displayed}%";
        }

        internal static BasinHudCue BasinClearCue(CompassCue bearing, Vector4 clip)
        {
            // Sightline and framing are different facts. A clear center ray only gets
            // the LINE CLEAR label when its endpoint is in the camera's current frame.
            if (float.IsFinite(clip.X) && float.IsFinite(clip.Y) && float.IsFinite(clip.Z)
                && float.IsFinite(clip.W) && clip.W > 0f)
            {
                float x = MathF.Abs(clip.X), y = MathF.Abs(clip.Y);
                if (x <= clip.W && y <= clip.W && clip.Z >= 0f && clip.Z <= clip.W)
                    return BasinHudCue.LineClear;
                if (x > clip.W && x >= y)
                    return clip.X < 0f ? BasinHudCue.TurnLeft : BasinHudCue.TurnRight;
                if (y > clip.W)
                    return clip.Y > 0f ? BasinHudCue.LookUp : BasinHudCue.LookDown;
            }

            // Behind the projection plane the clip-space signs alone cannot tell us
            // which way to turn. The old horizontal compass supplies that bearing.
            return bearing switch
            {
                CompassCue.TurnLeft => BasinHudCue.TurnLeft,
                CompassCue.TurnRight => BasinHudCue.TurnRight,
                CompassCue.Behind => BasinHudCue.TurnAround,
                _ when float.IsFinite(clip.Y) && clip.Y > 0.001f => BasinHudCue.LookUp,
                _ when float.IsFinite(clip.Y) && clip.Y < -0.001f => BasinHudCue.LookDown,
                _ => BasinHudCue.FaceMarker
            };
        }

        // A compass bearing outside the camera's horizontal view is not a path
        // through the obstruction. Recover the open shoreline before trying to flank.
        internal static BasinHudCue BasinBlockedCue(CompassCue bearing) =>
            bearing == CompassCue.Ahead ? BasinHudCue.Blocked : BasinHudCue.BlockedOffAxis;

        internal static string BasinSightlineCopy(BasinHudCue cue, int width) => cue switch
        {
            // A clear center ray is an opportunity to acquire the scout, not a shot lock.
            // Where cover interrupts that ray, suggest a small move and checking again.
            BasinHudCue.LineClear => width < 148
                ? AetherfallCombatSystem.MissionLine("AIM AT SCOUT", "瞄准侦察机")
                : AetherfallCombatSystem.MissionLine("LINE CLEAR | AIM AT SCOUT", "视线畅通 · 瞄准侦察机"),
            BasinHudCue.Blocked => width < 148
                ? AetherfallCombatSystem.MissionLine("SIDESTEP COVER", "侧移避开遮挡")
                : AetherfallCombatSystem.MissionLine("BLOCKED | SIDESTEP, RECHECK", "视线受阻 · 侧移后再看"),
            BasinHudCue.BlockedOffAxis => width < 148
                ? AetherfallCombatSystem.MissionLine("FIND OPEN BANK", "找开阔岸边")
                : AetherfallCombatSystem.MissionLine("BLOCKED | FIND OPEN BANK", "视线受阻 · 找开阔岸边"),
            BasinHudCue.TurnLeft => AetherfallCombatSystem.MissionLine("TURN LEFT", "向左转"),
            BasinHudCue.TurnRight => AetherfallCombatSystem.MissionLine("TURN RIGHT", "向右转"),
            BasinHudCue.TurnAround => AetherfallCombatSystem.MissionLine("TURN AROUND", "向后转"),
            BasinHudCue.LookUp => AetherfallCombatSystem.MissionLine("LOOK UP", "向上看"),
            BasinHudCue.LookDown => AetherfallCombatSystem.MissionLine("LOOK DOWN", "向下看"),
            _ => AetherfallCombatSystem.MissionLine("TURN TO MARKER", "转向标记")
        };

        internal static Rectangle VictoryPanel(Rectangle lane, int screenHeight, bool usingTouch,
            int combatLeft, int combatTop)
        {
            // Keep the celebration in the objective lane, leaving the center reticle clear.
            int height = Math.Min(50, screenHeight / 2 - 16 - lane.Y);
            int right = lane.Right;
            if (usingTouch && lane.Y + height > combatTop - 5)
            {
                int rightOfPanel = Math.Min(right, combatLeft - 6);
                if (rightOfPanel - lane.Left >= 96)
                    right = rightOfPanel;
                else
                    height = Math.Min(height, combatTop - 5 - lane.Y);
            }

            int width = Math.Min(352, right - lane.Left);
            if (width < 72 || height < 18)
                return Rectangle.Empty;

            int x = lane.Left + (right - lane.Left - width) / 2;
            return new Rectangle(x, lane.Y, width, height);
        }

        internal static Rectangle TouchVictoryPanel(Rectangle lane, int screenHeight, int combatLeft,
            int combatTop, int controlsBottom, Rectangle stick)
        {
            // In a very short stacked lane, reclaim only enough of its top padding
            // for the compact victory line. Keep the utility row and reticle clear.
            int missing = 18 - (screenHeight / 2 - 16 - lane.Y);
            if (missing > 0 && missing <= lane.Y - controlsBottom - 2)
                lane.Y -= missing;

            Rectangle panel = VictoryPanel(lane, screenHeight, true, combatLeft, combatTop);
            if (!panel.Intersects(stick))
                return panel;

            // Favor the original width: a thin overlap with the resting stick
            // may fit entirely in the unused padding above the panel.
            int rise = panel.Bottom - stick.Top;
            if (rise > 0 && rise <= panel.Y - controlsBottom - 2)
                return new Rectangle(panel.X, panel.Y - rise, panel.Width, panel.Height);

            // Keep the panel stable while the thumb moves. Reserve the home pad
            // if enough space remains for a useful victory label.
            int left = Math.Max(lane.Left, stick.Right + 4);
            var safe = new Rectangle(left, lane.Y, Math.Max(0, lane.Right - left), lane.Height);
            Rectangle betweenPads = VictoryPanel(safe, screenHeight, true, combatLeft, combatTop);
            if (betweenPads.Width >= 148)
                return betweenPads;

            // A narrow phone can still show a compact victory line. First keep the
            // original text width if trimming the card above the stick leaves a row;
            // otherwise use the same minimum width as the victory renderer.
            int aboveStick = stick.Top - panel.Top;
            if (aboveStick >= 18)
                return new Rectangle(panel.X, panel.Y, panel.Width, aboveStick);
            // VictoryPanel normally favors a 96px lane beside the combat buttons;
            // the portion of the existing safe card right of the stick can be narrower.
            int narrowWidth = panel.Right - left;
            if (narrowWidth >= 72)
                return new Rectangle(left, panel.Y, narrowWidth, panel.Height);

            // At some short landscape sizes the extra gutters cost the last
            // few pixels of an otherwise readable card. Prefer a 2px gap at
            // both controls over drawing the completed-run card across the stick.
            int tightLeft = Math.Max(lane.Left, stick.Right + 2);
            int tightRight = panel.Bottom > combatTop - 5 ? Math.Min(lane.Right, combatLeft - 2) : lane.Right;
            int tightWidth = Math.Min(352, tightRight - tightLeft);
            return tightWidth >= 72 ? new Rectangle(tightLeft, panel.Y, tightWidth, panel.Height) : panel;
        }

        // In a completed run only, an exceptionally narrow landscape can leave
        // no room across the stick. Keep the regular result where it already fits.
        internal static Rectangle CompletedTouchVictoryPanel(Rectangle lane, int screenHeight,
            int combatLeft, int combatTop, int controlsBottom, Rectangle stick)
        {
            Rectangle panel = TouchVictoryPanel(lane, screenHeight, combatLeft, combatTop, controlsBottom, stick);
            if (panel.IsEmpty || !panel.Intersects(stick) || lane.Y <= controlsBottom)
                return panel;

            // Stacked lanes span symmetric side insets, so their center is the aim point.
            // The spare row between the resting pad and the status bars is often 18px.
            int top = Math.Max(controlsBottom + 2, stick.Bottom + 2);
            int bottom = Math.Min(screenHeight - 64, top + 28);
            int right = Math.Min(lane.Right, combatLeft - 2);
            int aimY = screenHeight / 2;
            if (top < aimY + 27 && bottom > aimY - 27)
            {
                // At maximum recoil the long horizontal arms are only a few pixels
                // tall. Elsewhere keep the normal center margin for the stem and hit marks.
                int margin = top < aimY + 3 && bottom > aimY - 2 ? 27 : 18;
                right = Math.Min(right, lane.Center.X - margin);
            }
            int width = Math.Min(352, right - lane.Left);
            if (width >= 72 && bottom - top >= 18)
                return new Rectangle(lane.Left, top, width, bottom - top);

            // An 18px shelf can miss the conservative aim box by just a few pixels.
            // Try its lowest readable row. The diagonal hit marks span 11px from
            // center; above/below them only the 2px vertical arm and its shadow remain.
            // Never shrink an existing safe card or spend the configured side inset.
            int shelfBottom = screenHeight - 64;
            int shelfTop = shelfBottom - 18;
            if (shelfTop < top)
                return panel;
            int reach = shelfTop < aimY + 4 && shelfBottom > aimY - 3 ? 27
                : shelfTop < aimY + 15 && shelfBottom > aimY - 13 ? 13
                : shelfTop < aimY + 28 && shelfBottom > aimY - 27 ? 3 : 0;
            int shelfRight = Math.Min(lane.Right, combatLeft - 2);
            if (reach > 0)
                shelfRight = Math.Min(shelfRight, lane.Center.X - reach);
            int shelfWidth = Math.Min(352, shelfRight - lane.Left);
            return shelfWidth >= 72 ? new Rectangle(lane.Left, shelfTop, shelfWidth, 18) : panel;
        }

        internal static (string Title, string Hint) VictoryCopy(bool usingTouch, int height)
        {
            if (AetherfallCombatSystem.UsesChineseMissionText)
            {
                if (height < 43)
                    return (usingTouch ? "通关 · 重玩 / 退出 3D" : "通关 · R 重玩 / F8 退出", string.Empty);
                return ("神庙已解放", usingTouch ? "点「重玩」再来一局，或点「退出 3D」" : "按 R 重玩，或按 F8 退出 3D");
            }
            if (height < 43)
                return (usingTouch ? "CLEAR!  REPLAY / EXIT 3D" : "CLEAR  |  R: REPLAY   F8: EXIT", string.Empty);

            return ("SANCTUARY LIBERATED",
                usingTouch ? "Tap REPLAY or EXIT 3D" : "R: Replay   |   F8: Exit 3D");
        }

        internal static (int ShieldX, int ShieldW, int AmmoX, int AmmoW) StatusLane(int screenWidth,
            bool usingTouch, int sideInset)
        {
            int left = sideInset + 4; // Shield backing extends four pixels left of the bars.
            int available = usingTouch ? screenWidth - 2 * sideInset : screenWidth;
            int rightW = Math.Min(220, (int)(available * 0.43f));
            int right = screenWidth - rightW - Math.Max(16, sideInset);
            if (right < left + 80 || rightW < 30)
                return default;
            return (left, Math.Clamp(right - left - 80, 8, 200), right, rightW);
        }

        // The compass describes the *horizontal* sector, not line of sight; cliffs,
        // sight pitch and actual occlusion cannot be inferred from a flat bearing.
        internal static CompassCue GetCompassCue(float forward, float right, float verticalFov,
            float aspect, out float markerOffset)
        {
            markerOffset = 0f;
            if (!float.IsFinite(forward) || !float.IsFinite(right))
                return CompassCue.Ahead;

            // Use the same vertical FOV clamp as the perspective camera.
            float fov = float.IsFinite(verticalFov) ? Math.Clamp(verticalFov, 50f, 110f) : 72f;
            float safeAspect = float.IsFinite(aspect) && aspect > 0.01f ? aspect : 16f / 9f;
            float tanHalfView = MathF.Tan(MathHelper.ToRadians(fov) * 0.5f) * safeAspect;
            if (forward > 0f && MathF.Abs(right) <= forward * tanHalfView)
            {
                markerOffset = Math.Clamp(right / (forward * tanHalfView), -1f, 1f);
                return CompassCue.Ahead;
            }

            // A rear-center cue avoids rapid left/right flips near the atan2 wrap.
            if (forward < 0f && MathF.Abs(right) <= -forward * 0.14f)
                return CompassCue.Behind;

            markerOffset = right < 0f ? -1f : 1f;
            return right < 0f ? CompassCue.TurnLeft : CompassCue.TurnRight;
        }
    }
}
