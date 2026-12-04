using System;
using UnityEngine;

namespace Godwoven
{
    public enum CardCategory { Mortal, Hero, God }

    // Visual identity derives from combat class, never from cost, level or faction.
    public static class CardCategories
    {
        public static CardCategory FromClass(string classTag)
        {
            if (string.Equals(classTag, "God", StringComparison.OrdinalIgnoreCase)) return CardCategory.God;
            if (string.Equals(classTag, "Hero", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(classTag, "Demigod", StringComparison.OrdinalIgnoreCase)) return CardCategory.Hero;
            return CardCategory.Mortal;
        }

        public static string Label(CardCategory category) => category == CardCategory.God ? "GODS" :
            category == CardCategory.Hero ? "HEROES / DEMIGODS" : "MORTALS";
        public static string ShortLabel(CardCategory category) => category == CardCategory.God ? "GOD" :
            category == CardCategory.Hero ? "HERO" : "MORTAL";
        public static Color Metal(CardCategory category) => category == CardCategory.God ? new Color(.96f,.75f,.32f) :
            category == CardCategory.Hero ? new Color(.77f,.86f,.94f) : new Color(.67f,.43f,.26f);
    }
}
