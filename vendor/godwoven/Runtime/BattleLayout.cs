using System;

namespace Godwoven
{
    /// <summary>
    /// Pixel spec for the owner-approved 1920×1080 battle screen (game-v4.html).
    /// Top-left origin, y growing downward, matching the wireframe stylesheet.
    /// </summary>
    public enum BattleRow
    {
        OpponentDefense = 0,
        OpponentOffense = 1,
        PlayerOffense = 2,
        PlayerDefense = 3
    }

    public enum BattleFrame
    {
        Idle,
        Play,
        Log
    }

    public enum BattleDim
    {
        Full,
        Soft,
        Dim
    }

    public enum PowerTone
    {
        Normal,
        Damaged,
        Buffed
    }

    public readonly struct BattleRgb
    {
        public readonly byte R, G, B, A;

        public BattleRgb(byte r, byte g, byte b, byte a = 255)
        {
            R = r; G = g; B = b; A = a;
        }

        public string Hex => A == 255
            ? R.ToString("X2") + G.ToString("X2") + B.ToString("X2")
            : R.ToString("X2") + G.ToString("X2") + B.ToString("X2") + A.ToString("X2");
    }

    public static class BattlePalette
    {
        public static readonly BattleRgb Ink = new BattleRgb(0x07, 0x0B, 0x16);
        public static readonly BattleRgb Sky = new BattleRgb(0x04, 0x06, 0x0D);
        public static readonly BattleRgb Text = new BattleRgb(0xEE, 0xF1, 0xF8);
        public static readonly BattleRgb Muted = new BattleRgb(0x9A, 0xA6, 0xC2);
        public static readonly BattleRgb Gold = new BattleRgb(0xE7, 0xC3, 0x72);
        public static readonly BattleRgb Gold2 = new BattleRgb(0xF7, 0xDF, 0xA0);
        public static readonly BattleRgb GoldDeep = new BattleRgb(0x7A, 0x55, 0x18);
        public static readonly BattleRgb Norse = new BattleRgb(0x9F, 0xC4, 0xDD);
        public static readonly BattleRgb NorseText = new BattleRgb(0xCF, 0xE6, 0xF5);
        public static readonly BattleRgb Energy = new BattleRgb(0x4F, 0xD2, 0xFF);
        public static readonly BattleRgb Playable = new BattleRgb(0x7F, 0xE2, 0xFF, 140);
        public static readonly BattleRgb Damage = new BattleRgb(0xFF, 0x6B, 0x5B);
        public static readonly BattleRgb Buff = new BattleRgb(0x5F, 0xE0, 0xA0);
        public static readonly BattleRgb Common = new BattleRgb(0xC8, 0xD0, 0xDD);
        public static readonly BattleRgb Rare = new BattleRgb(0x58, 0xB8, 0xFF);
        public static readonly BattleRgb Epic = new BattleRgb(0xB5, 0x85, 0xFF);
        public static readonly BattleRgb Legendary = new BattleRgb(0xF2, 0xB4, 0x3C);
        public static readonly BattleRgb LaneHighlight = new BattleRgb(0xFF, 0xD7, 0x82, 217);

        public static BattleRgb Rarity(string rarity)
        {
            if (rarity == "rare") return Rare;
            if (rarity == "epic") return Epic;
            if (rarity == "legendary") return Legendary;
            return Common;
        }
    }

    public static class BattleLayout
    {
        public const int ReferenceWidth = 1920;
        public const int ReferenceHeight = 1080;
        public const float LaneLeft = 40f;
        public const float LaneRight = 64f;
        public const float LaneHeight = 156f;
        public const float LaneRadius = 18f;
        public const float BoardCardWidth = 100f;
        public const float BoardCardHeight = 140f;
        public const float BoardCardGap = 22f;
        public const float BoardCardTop = 6f;
        public const float GodFrameOutset = 6f;
        public const float HandFontSize = 14f;
        public const float HandCardWidth = 140f;
        public const float HandCardHeight = 196f;
        public const float HandPitch = 158f;
        public const float HandBaseY = 826f;
        public const float HandArc = 8f;
        public const float HandRotate = 3f;
        public const float OpponentBackWidth = 84f;
        public const float OpponentBackHeight = 118f;
        public const float OpponentBackPitch = 70f;
        public const float OpponentBackRaise = 28f;
        public const float MedallionSize = 68f;
        public const float MedallionLeft = 22f;
        public const float DrawerWidth = 420f;
        public const int RoundGrant = 5;
        public const int BankCapacity = 2;
        public const int RoundLimit = 10;
        public static readonly int[] Checkpoints = { 4, 7, 10 };
        public static readonly float[] LaneTops = { 92f, 252f, 468f, 628f };

        public static float LaneTop(BattleRow row) => LaneTops[(int)row];

        public static float LaneWidth => ReferenceWidth - LaneLeft - LaneRight;

        public static float LaneCenterX => (LaneLeft + (ReferenceWidth - LaneRight)) * 0.5f;

        public static float ClashY => (LaneTops[(int)BattleRow.OpponentOffense] + LaneHeight + LaneTops[(int)BattleRow.PlayerOffense]) * 0.5f;

        public static int EngineLane(BattleRow row)
        {
            return row == BattleRow.OpponentOffense || row == BattleRow.PlayerOffense ? 1 : 0;
        }

        public static bool IsPlayer(BattleRow row)
        {
            return row == BattleRow.PlayerOffense || row == BattleRow.PlayerDefense;
        }

        public static bool IsOffense(BattleRow row)
        {
            return row == BattleRow.OpponentOffense || row == BattleRow.PlayerOffense;
        }

        public static BattleRow PairedRow(BattleRow row)
        {
            switch (row)
            {
                case BattleRow.OpponentDefense: return BattleRow.PlayerDefense;
                case BattleRow.PlayerDefense: return BattleRow.OpponentDefense;
                case BattleRow.OpponentOffense: return BattleRow.PlayerOffense;
                default: return BattleRow.OpponentOffense;
            }
        }

        public static string LaneTitle(BattleRow row)
        {
            return IsOffense(row) ? "OFFENSE" : "DEFENSE";
        }

        public static void HandCard(int index, int count, out float x, out float y, out float rotation)
        {
            float k = index - (count - 1) * 0.5f;
            x = ReferenceWidth * 0.5f - 70f + k * HandPitch;
            y = HandBaseY + Math.Abs(k) * HandArc;
            rotation = k * HandRotate;
        }

        public static void OpponentBack(int index, int count, bool raised, out float x, out float y, out float rotation)
        {
            float k = index - (count - 1) * 0.5f;
            x = ReferenceWidth * 0.5f - 42f + k * OpponentBackPitch;
            y = -42f - k * k * 4f + (raised ? OpponentBackRaise : 0f);
            rotation = -k * 4.5f;
        }

        public static float BoardCardLeft(int index, int count)
        {
            float total = count * BoardCardWidth + Math.Max(0, count - 1) * BoardCardGap;
            return LaneCenterX - LaneLeft - total * 0.5f + index * (BoardCardWidth + BoardCardGap);
        }

        public static bool IsCheckpoint(int round)
        {
            for (int i = 0; i < Checkpoints.Length; i++)
                if (Checkpoints[i] == round) return true;
            return false;
        }
    }

    public struct EnergyView
    {
        public int Spendable;
        public int RoundFilled;
        public int BankFilled;
        public bool RoundRules;
        public string Orb;

        public static EnergyView FromEngine(int energy, bool roundRules)
        {
            energy = Math.Max(0, energy);
            if (!roundRules)
            {
                return new EnergyView
                {
                    Spendable = energy,
                    RoundFilled = Math.Min(BattleLayout.RoundGrant, energy),
                    BankFilled = 0,
                    RoundRules = false,
                    Orb = energy.ToString()
                };
            }
            int bank = Math.Min(BattleLayout.BankCapacity, Math.Max(0, energy - BattleLayout.RoundGrant));
            int roundFilled = Math.Min(BattleLayout.RoundGrant, energy - bank);
            return new EnergyView
            {
                Spendable = energy,
                RoundFilled = roundFilled,
                BankFilled = bank,
                RoundRules = true,
                Orb = bank > 0 ? roundFilled + "+" + bank : roundFilled + "/" + BattleLayout.RoundGrant
            };
        }
    }
}
