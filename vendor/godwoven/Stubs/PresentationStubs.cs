using UnityEngine;

namespace Godwoven
{
    // Stand-ins for presentation assets. Rules checks only need the references to be non-null.
    public sealed class CardBorderStyle : ScriptableObject
    {
    }

    public sealed class CardMotionProfile : ScriptableObject
    {
    }

    public sealed class CardPracticeSession : ScriptableObject
    {
        public string title = "GREEK / HOPLITE";
        public CardDefinition[] cards;
        public CardDefinition[] opponentCards;
        public string startingSelectedCardId;
        public int openingHandSize;
        public bool useRoundEnergy = true;
        public bool randomOpponent = true;
        public int practiceRoundLimit = 10;
        public int handLimit = 10;
    }
}
