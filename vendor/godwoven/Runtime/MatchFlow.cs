using System;
using System.Collections.Generic;

namespace Godwoven
{
    public enum MatchOutcome { Ongoing, Player, Opponent, Draw }

    /// <summary>
    /// Fair coin for the opening seat. One call consumes exactly one <c>Random.Next(2)</c>,
    /// which is unbiased. Nothing about faction, seat, or earlier matches is an input.
    /// True means the player opens.
    /// </summary>
    public static class CoinToss
    {
        public static bool PlayerOpens(Random random)
        {
            if (random == null) throw new ArgumentNullException(nameof(random));
            return random.Next(2) == 0;
        }
    }

    public static class MatchResult
    {
        public static MatchOutcome Decide(int playerGlory, int opponentGlory)
        {
            if (playerGlory > opponentGlory) return MatchOutcome.Player;
            if (opponentGlory > playerGlory) return MatchOutcome.Opponent;
            return MatchOutcome.Draw;
        }

        public static string Headline(MatchOutcome outcome, string opponentName)
        {
            switch (outcome)
            {
                case MatchOutcome.Player: return "You win";
                case MatchOutcome.Opponent:
                    return (string.IsNullOrEmpty(opponentName) ? "Opponent" : opponentName) + " wins";
                case MatchOutcome.Draw: return "Draw";
                default: return "";
            }
        }
    }

    /// <summary>
    /// The opponent's mulligan. Swap the most expensive cards that cannot be paid
    /// with the opening 5 Energy, at most four, and never more than the deck can replace.
    /// </summary>
    public static class OpeningMulligan
    {
        public const int Limit = 4;
        public const int OpeningEnergy = 5;

        public static List<string> Choose(IReadOnlyList<CardInHandState> hand, int deckCount)
        {
            var picks = new List<string>();
            if (hand == null || deckCount <= 0) return picks;
            var ranked = new List<CardInHandState>();
            for (int i = 0; i < hand.Count; i++)
                if (hand[i] != null && hand[i].Cost > OpeningEnergy) ranked.Add(hand[i]);
            ranked.Sort(Compare);
            int take = Math.Min(Limit, Math.Min(deckCount, ranked.Count));
            for (int i = 0; i < take; i++) picks.Add(ranked[i].CardId);
            return picks;
        }

        static int Compare(CardInHandState a, CardInHandState b)
        {
            int cost = b.Cost.CompareTo(a.Cost);
            return cost != 0 ? cost : string.CompareOrdinal(a.CardId, b.CardId);
        }
    }
}
