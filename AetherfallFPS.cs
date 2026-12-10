using System;
using System.IO;
using Terraria;
using Terraria.ModLoader;

namespace AetherfallFPS
{
    public class AetherfallFPS : Mod
    {
        public static AetherfallFPS Instance { get; private set; }
        public static ModKeybind ToggleModeKeybind { get; private set; }

        public override void Load()
        {
            Instance = this;
            ToggleModeKeybind = KeybindLoader.RegisterKeybind(this, "ToggleAetherfall", "F8");
            LogDiag("AetherfallFPS Mod.Load completed.");
        }

        public override void Unload()
        {
            LogDiag("AetherfallFPS Mod.Unload invoked.");
            ToggleModeKeybind = null;
            Instance = null;
        }

        public static string GetDiagLogPath()
        {
            string dir = Path.Combine(Main.SavePath, "AetherfallFPS");
            if (!Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            return Path.Combine(dir, "diag.log");
        }

        public static void LogDiag(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss.fff}] {message}";
            Instance?.Logger.Info(message);
            try
            {
                File.AppendAllText(GetDiagLogPath(), line + Environment.NewLine);
            }
            catch
            {
                // Avoid crashing the game if storage is temporarily locked.
            }
        }
    }
}
