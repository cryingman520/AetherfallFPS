using System.ComponentModel;
using Terraria.ModLoader.Config;

namespace AetherfallFPS.Core
{
    public class AetherfallConfig : ModConfig
    {
        public override ConfigScope Mode => ConfigScope.ClientSide;

        public static AetherfallConfig Instance { get; private set; }

        [Range(0, 2)]
        [Increment(1)]
        [DefaultValue(2)]
        public int QualityTier;

        [DefaultValue(false)]
        public bool BasicWetStone;

        [Range(55f, 105f)]
        [Increment(1f)]
        [DefaultValue(72f)]
        public float FieldOfView;

        [Range(0.05f, 1.5f)]
        [Increment(0.05f)]
        [DefaultValue(0.25f)]
        public float MouseSensitivity;

        [Range(0.1f, 2.5f)]
        [Increment(0.05f)]
        [DefaultValue(0.65f)]
        public float TouchSensitivity;

        [DefaultValue(false)]
        public bool HeadBobbing;

        [DefaultValue(false)]
        public bool InvertY;

        [Range(0, 160)]
        [Increment(4)]
        [DefaultValue(56)]
        public int SafeAreaPaddingPx;

        [DefaultValue(true)]
        public bool ShowPerfHud;

        [DefaultValue(true)]
        public bool ShowEntryButton;

        [DefaultValue(true)]
        public bool StormWeather = true;

        [DefaultValue(true)]
        public bool OpeningCameraPan = true;

        public override void OnLoaded()
        {
            Instance = this;
        }

        public override void OnChanged()
        {
            Instance = this;
        }

        public float GetRenderScale()
        {
            return QualityTier switch
            {
                0 => 0.65f,
                1 => 0.80f,
                _ => 1.0f
            };
        }

        public string GetQualityLabel()
        {
            return QualityTier switch
            {
                0 => "LOW (0.65x)",
                1 => "MED (0.80x)",
                _ => "HIGH (1.0x)"
            };
        }
    }
}
