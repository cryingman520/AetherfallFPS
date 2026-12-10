using Microsoft.Xna.Framework;

namespace AetherfallFPS.Input
{
    public struct InputState
    {
        public Vector2 MoveAxis;     // X: right(+), Y: forward(+)
        public Vector2 LookDelta;    // X: yaw delta (rad), Y: pitch delta (rad)
        public bool JumpPressed;
        public bool SprintHeld;
        public bool FireHeld;
        public bool FireJustPressed;
        public bool ReloadPressed;
        public bool PauseJustPressed;
        public bool ResetPressed;
        public bool ExitPressed;
        public bool QualityCyclePressed;
        public bool UsingTouch;

        // Diagnostics & HUD feedback
        public int ActiveTouchCount;
        public bool LeftStickActive;
        public Vector2 LeftStickCenter;
        public Vector2 LeftStickKnob;
        public bool LookDragActive;
        public bool FireButtonActive;
        public bool JumpButtonActive;
        public Vector2 LastTouchPoint;
    }

    public struct TouchControlLayout
    {
        public Rectangle LeftMoveZone;
        public Vector2 DefaultStickCenter;
        public float StickRadius;

        public Rectangle FireButton;
        public Rectangle JumpButton;
        public Rectangle SprintButton;
        public Rectangle ReloadButton;

        public Rectangle QualityButton;
        public Rectangle PauseButton;
        public Rectangle ResetButton;
        public Rectangle ExitButton;

        // In the short single-row fallback the combat pads occupy the right half
        // of the objective band. Keep passive text to their left; normal layouts
        // return the original lane unchanged.
        internal bool CompactCombatRow { get; private set; }
        internal Rectangle ReserveActionRow(Rectangle lane, int width, int height)
        {
            if (!CompactCombatRow)
                return lane;
            // Put the tiny readout immediately below the resting stick and above
            // the status bars. Its right edge clears the aim point and the pads.
            int r = System.Math.Max(22, (int)StickRadius);
            int top = System.Math.Max(QualityButton.Bottom + 2, (int)DefaultStickCenter.Y + r + 2);
            int right = System.Math.Min(lane.Right, System.Math.Min(width / 2 - 18, ReloadButton.Left - 4));
            return new Rectangle(lane.Left, top, System.Math.Max(0, right - lane.Left),
                System.Math.Clamp(height - 64 - top, 1, 28));
        }

        public static TouchControlLayout Compute(int width, int height, int safePadPx)
        {
            int w = System.Math.Max(1, width);
            int h = System.Math.Max(1, height);
            float compactScale = System.Math.Clamp(System.Math.Min(w / 640f, h / 480f), 0.20f, 1f);
            int Fit(int px) => System.Math.Max(1, (int)System.Math.Round(px * compactScale));

            int pad = System.Math.Clamp(safePadPx, Fit(12), System.Math.Max(Fit(12), w / 10));
            int bottomHudReserve = 74; // Clears bottom HP/SHD & Ammo panels cleanly
            int btn = Fit(System.Math.Clamp(h / 6 - 8, 86, 120));
            int subBtn = System.Math.Clamp((int)(btn * 0.78f), Fit(68), Fit(92));
            int gap = System.Math.Max(Fit(12), btn / 8);

            // Top-right compact utility bar (4 aligned pills, clears objective banner)
            int topBtnW = System.Math.Min(System.Math.Clamp(w / 15, 76, 92), System.Math.Max(1, (w - 2 * Fit(12) - 3 * Fit(8)) / 4));
            int topBtnH = 34;
            int topGap = Fit(8);
            int topY = 12;

            Rectangle exitRect = new(w - topBtnW - Fit(12), topY, topBtnW, topBtnH);
            Rectangle resetRect = new(exitRect.X - topBtnW - topGap, topY, topBtnW, topBtnH);
            Rectangle pauseRect = new(resetRect.X - topBtnW - topGap, topY, topBtnW, topBtnH);
            Rectangle qualityRect = new(pauseRect.X - topBtnW - topGap, topY, topBtnW, topBtnH);

            // Left virtual thumbstick zone: starts below perf HUD, stops above bottom-left HP/SHD bars
            float stickRadius = System.Math.Clamp(h * 0.132f, Fit(76), Fit(118));
            Vector2 stickCenter = new(
                System.Math.Min(pad + stickRadius + Fit(24), w * 0.42f - stickRadius),
                h - bottomHudReserve - stickRadius - 10f);

            int leftZoneTop = System.Math.Min(108, h / 5);
            int leftZoneHeight = System.Math.Max(1, h - leftZoneTop - bottomHudReserve);
            Rectangle leftMoveZone = new(0, leftZoneTop, (int)(w * 0.44f), leftZoneHeight);

            // Primary FIRE button positioned cleanly above the bottom-right ammo bar
            // On 1280x720 (pad=56, btn=112): X=1112..1224, Y=532..644 (captures tap 1167,590 dead-center)
            Rectangle fireRect = new(
                w - pad - btn,
                h - bottomHudReserve - btn - 2,
                btn,
                btn);

            // JUMP button directly to the left of FIRE
            Rectangle jumpRect = new(
                fireRect.X - subBtn - gap,
                fireRect.Bottom - subBtn,
                subBtn,
                subBtn);

            // SPRINT toggle button directly above FIRE
            Rectangle sprintRect = new(
                fireRect.X + (fireRect.Width - subBtn) / 2,
                fireRect.Y - subBtn - gap,
                subBtn,
                subBtn - 8);

            // RELOAD button directly above JUMP
            Rectangle reloadRect = new(
                jumpRect.X,
                jumpRect.Y - (subBtn - 8) - gap,
                subBtn,
                subBtn - 8);

            // At very short landscape heights the original two rows can land under
            // RESET/EXIT. Keep the existing utility targets (including pause) fixed.
            bool compactRow = false;
            bool HitsUtility(Rectangle pad) => pad.Intersects(exitRect) || pad.Intersects(resetRect)
                || pad.Intersects(pauseRect) || pad.Intersects(qualityRect);
            if (w > h && (HitsUtility(sprintRect) || HitsUtility(reloadRect) ||
                HitsUtility(fireRect) || HitsUtility(jumpRect)))
            {
                int bottom = System.Math.Max(fireRect.Bottom, exitRect.Bottom + gap + btn);
                int rowGap = gap, rowWidth = subBtn;
                int minLeft = w / 2 + 17;
                int room = fireRect.Left - minLeft;
                int rowLeft = fireRect.Left - 3 * (rowWidth + rowGap);
                // A normal single row can miss the reticle clearance by just a few pixels.
                // A fallback to two rows then puts SPRINT or RELOAD inside EXIT. Spend
                // spare gutter first; retain pad height, the full fire target and safe inset.
                if (rowLeft < minLeft)
                {
                    rowGap = System.Math.Clamp(room / 3 - subBtn, 2, gap);
                    rowWidth = System.Math.Min(subBtn, room / 3 - rowGap);
                    rowLeft = fireRect.Left - 3 * (rowWidth + rowGap);
                }
                // Only reflow when all four targets fit right of the reticle, below
                // the utility strip and above the actual bottom status panels.
                int minRowWidth = System.Math.Min(subBtn, System.Math.Max(20, (subBtn * 4 + 4) / 5));
                if (rowLeft >= minLeft && rowWidth >= minRowWidth && bottom <= h - 64)
                {
                    compactRow = true;
                    fireRect.Y = bottom - btn;
                    jumpRect = new Rectangle(fireRect.Left - rowGap - rowWidth, bottom - subBtn, rowWidth, subBtn);
                    sprintRect = new Rectangle(jumpRect.Left - rowGap - rowWidth, bottom - subBtn, rowWidth, subBtn);
                    reloadRect = new Rectangle(rowLeft, bottom - subBtn, rowWidth, subBtn);
                }
            }

            // On ultra-short landscape screens the fixed header can sit across the
            // resting thumbstick. Reserve its visible footprint before laying out
            // the four pills; never shrink an already-small target or move a combat pad.
            if (compactRow)
            {
                int homeRadius = System.Math.Max(22, (int)stickRadius);
                Rectangle home = new((int)stickCenter.X - homeRadius, (int)stickCenter.Y - homeRadius,
                    homeRadius * 2, homeRadius * 2);
                if (HitsUtility(home))
                {
                    int fit = (exitRect.Right - home.Right - 2 - 3 * topGap) / 4;
                    if (fit >= 48 && fit < topBtnW)
                    {
                        int right = exitRect.Right;
                        Rectangle Pill(int i) => new(right - (i + 1) * fit - i * topGap, topY, fit, topBtnH);
                        exitRect = Pill(0); resetRect = Pill(1);
                        pauseRect = Pill(2); qualityRect = Pill(3);
                    }
                }
            }

            return new TouchControlLayout
            {
                CompactCombatRow = compactRow,
                LeftMoveZone = leftMoveZone,
                DefaultStickCenter = stickCenter,
                StickRadius = stickRadius,
                FireButton = fireRect,
                JumpButton = jumpRect,
                SprintButton = sprintRect,
                ReloadButton = reloadRect,
                QualityButton = qualityRect,
                PauseButton = pauseRect,
                ResetButton = resetRect,
                ExitButton = exitRect
            };
        }
    }
}
