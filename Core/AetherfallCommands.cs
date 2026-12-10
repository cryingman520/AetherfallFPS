using System;
using Terraria;
using Terraria.ModLoader;

namespace AetherfallFPS.Core
{
    internal static class AetherfallCommandHandler
    {
        public static void Execute(string commandName, string usage, string[] args)
        {
            string argSummary = args != null && args.Length > 0 ? string.Join(" ", args) : "<none>";
            global::AetherfallFPS.AetherfallFPS.LogDiag(
                $"Chat command '/{commandName}' received (args: {argSummary}).");

            var sys = ModContent.GetInstance<AetherfallSystem>();
            if (sys == null)
            {
                global::AetherfallFPS.AetherfallFPS.LogDiag(
                    $"Chat command '/{commandName}' aborted: AetherfallSystem instance is null.");
                Main.NewText("[Aetherfall] Error: AetherfallSystem is not loaded.", 255, 110, 110);
                return;
            }

            if (args == null || args.Length == 0)
            {
                sys.ToggleMode($"Command:/{commandName}");
                return;
            }

            string sub = args[0].ToLowerInvariant();
            switch (sub)
            {
                case "enter":
                case "start":
                case "on":
                    if (!AetherfallState.IsActive)
                        sys.ToggleMode($"Command:/{commandName} {sub}");
                    else
                        Main.NewText("[Aetherfall] Already in 3D mode.", 255, 210, 120);
                    break;

                case "exit":
                case "stop":
                case "off":
                    if (AetherfallState.IsActive)
                        sys.ToggleMode($"Command:/{commandName} {sub}");
                    else
                        Main.NewText("[Aetherfall] Already in 2D mode.", 255, 210, 120);
                    break;

                case "touch":
                    AetherfallState.TouchModePreferred = true;
                    Main.NewText("[Aetherfall] Switched input profile to Touch.", 255, 210, 120);
                    break;

                case "desktop":
                    AetherfallState.TouchModePreferred = false;
                    Main.NewText("[Aetherfall] Switched input profile to Desktop.", 255, 210, 120);
                    break;

                case "quality":
                    if (args.Length >= 2 && int.TryParse(args[1], out int tier) && AetherfallConfig.Instance != null)
                    {
                        AetherfallConfig.Instance.QualityTier = Math.Clamp(tier, 0, 2);
                        Main.NewText($"[Aetherfall] Quality tier set to {AetherfallConfig.Instance.GetQualityLabel()}", 255, 210, 120);
                    }
                    else
                    {
                        Main.NewText($"[Aetherfall] Usage: {usage}", 255, 210, 120);
                    }
                    break;

                default:
                    Main.NewText($"[Aetherfall] Usage: {usage}", 255, 210, 120);
                    break;
            }
        }
    }

    public class AetherfallCommand : ModCommand
    {
        public override CommandType Type => CommandType.Chat;
        public override string Command => "aetherfall";
        public override string Usage => "/aetherfall [enter|exit|quality 0|1|2|touch|desktop]";
        public override string Description => "Controls Aetherfall FPS 3D mode and diagnostics.";

        public override void Action(CommandCaller caller, string input, string[] args)
        {
            AetherfallCommandHandler.Execute(Command, Usage, args);
        }
    }

    /// <summary>
    /// Short alias (/af) for mobile soft-keyboard and automated input stability.
    /// </summary>
    public class AetherfallShortCommand : ModCommand
    {
        public override CommandType Type => CommandType.Chat;
        public override string Command => "af";
        public override string Usage => "/af [enter|exit|quality 0|1|2|touch|desktop]";
        public override string Description => "Short alias for /aetherfall 3D FPS mode toggle.";

        public override void Action(CommandCaller caller, string input, string[] args)
        {
            AetherfallCommandHandler.Execute(Command, Usage, args);
        }
    }
}
