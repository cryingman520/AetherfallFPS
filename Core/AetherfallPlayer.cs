using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace AetherfallFPS.Core
{
    public class AetherfallPlayer : ModPlayer
    {
        private Vector2 _lockedTerrariaPos;
        private bool _wasActive;

        public override void PreUpdate()
        {
            if (AetherfallState.IsActive)
            {
                if (!_wasActive)
                {
                    _lockedTerrariaPos = Player.position;
                    _wasActive = true;
                }

                // Protect and freeze the Terraria avatar while playing 3D FPS
                Player.position = _lockedTerrariaPos;
                Player.velocity = Vector2.Zero;
                Player.immune = true;
                Player.immuneNoBlink = true;
                Player.immuneTime = 10;
                Player.controlLeft = false;
                Player.controlRight = false;
                Player.controlUp = false;
                Player.controlDown = false;
                Player.controlJump = false;
                Player.controlUseItem = false;
                Player.controlHook = false;
                Player.controlMount = false;
                Player.gravity = 0f;
            }
            else if (_wasActive)
            {
                _wasActive = false;
            }
        }

        public override bool CanUseItem(Item item)
        {
            return !AetherfallState.IsActive;
        }
    }
}
