using System;
using System.Collections.Generic;

namespace Godwoven
{
    // Uniform card choice among affordable cards with a legal deployment. No scoring,
    // lookahead or strategic evaluation. The same BoardState resolves either owner.
    public sealed class RandomOpponentPolicy
    {
        public sealed class Play
        {
            public string CardId;
            public int Lane;
            public PlayMode Mode;
        }
        private readonly Random random;
        public RandomOpponentPolicy() { random = new Random(); }
        public RandomOpponentPolicy(int seed) { random = new Random(seed); }

        public Play ChoosePlay(BoardState board)
        {
            if (board.ActingPlayer) throw new InvalidOperationException("Begin the opponent turn first.");
            var cards = new List<List<Play>>();
            foreach (CardInHandState card in board.OpponentHand)
            {
                if (card.Cost > board.OpponentEnergy) continue;
                var choices = new List<Play>();
                for (int lane = 0; lane < board.LaneTotal; lane++)
                {
                    if (board.Units.FindAll(u => !u.IsPlayer && u.Lane == lane).Count >= board.LaneCapacity) continue;
                    foreach (PlayMode mode in new[] { PlayMode.Offense, PlayMode.Support })
                        if (board.CanPlayMode(card.CardId, mode, lane)) choices.Add(new Play { CardId = card.CardId, Lane = lane, Mode = mode });
                }
                if (choices.Count > 0) cards.Add(choices);
            }
            if (cards.Count == 0) return null;
            var options = cards[random.Next(cards.Count)];
            return options[random.Next(options.Count)];
        }

        public UnitState ChooseTarget(BoardState board)
        {
            var targets = board.Units.FindAll(board.CanTarget);
            return targets.Count == 0 ? null : targets[random.Next(targets.Count)];
        }

        public UnitState ChooseFallen(BoardState board,bool banish)
        { var options=board.Fallen.FindAll(banish ? (System.Predicate<UnitState>)board.CanBanish : board.IsEligibleFallen); return options.Count==0?null:options[random.Next(options.Count)]; }

        public bool ChooseRetreat() => random.Next(2) == 0;
    }
}
