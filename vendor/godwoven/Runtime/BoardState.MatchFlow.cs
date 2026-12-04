using System;
using System.Collections.Generic;

namespace Godwoven
{
    public sealed partial class BoardState
    {
        public readonly List<UnitState> PlayerGraveyard = new List<UnitState>();
        public readonly List<UnitState> OpponentGraveyard = new List<UnitState>();
        public int PlayerGlory { get; private set; }
        public int OpponentGlory { get; private set; }
        public MatchOutcome Outcome { get; private set; } = MatchOutcome.Ongoing;
        public bool PlayerOpens { get; private set; } = true;
        public bool OpeningSeatAssigned { get; private set; }
        public bool OpeningLocked { get; private set; }
        public bool OpeningResolved { get; private set; }
        bool playerMulliganDone, opponentMulliganDone;

        void ClearMatchFlow()
        {
            PlayerGraveyard.Clear();
            OpponentGraveyard.Clear();
            PlayerGlory = 0;
            OpponentGlory = 0;
            Outcome = MatchOutcome.Ongoing;
            PlayerOpens = true;
            OpeningSeatAssigned = false;
            OpeningLocked = false;
            OpeningResolved = false;
            playerMulliganDone = opponentMulliganDone = false;
        }

        void RememberGraveyard(UnitState unit)
        {
            if (unit == null) return;
            List<UnitState> yard = unit.IsPlayer ? PlayerGraveyard : OpponentGraveyard;
            if (!yard.Contains(unit)) yard.Add(unit);
        }

        void ForgetGraveyard(UnitState unit)
        {
            if (unit == null) return;
            PlayerGraveyard.Remove(unit);
            OpponentGraveyard.Remove(unit);
        }

        void AwardCheckpointGlory(int round)
        {
            if (!UsesRoundEnergy || !BattleLayout.IsCheckpoint(round)) return;
            AwardLaneGlory(Score(true, 0), Score(false, 0));
            AwardLaneGlory(Score(true, 1), Score(false, 1));
        }

        void AwardLaneGlory(int playerScore, int opponentScore)
        {
            if (playerScore > opponentScore) PlayerGlory++;
            else if (opponentScore > playerScore) OpponentGlory++;
        }

        /// <summary>Locks play so the battle can show the toss and the mulligan before the first card.</summary>
        public bool BeginOpening()
        {
            if (!IsMirroredPractice || !UsesRoundEnergy || OpeningResolved || OpeningLocked) return false;
            if (Round != 1 || CompletedPlays != 0 || playerActedThisRound || opponentActedThisRound || PracticeEnded) return false;
            OpeningLocked = true;
            return true;
        }

        /// <summary>Records who won the toss. The same seat opens every round. Call before anyone acts.</summary>
        public bool AssignOpeningSeat(bool playerOpens)
        {
            if (OpeningSeatAssigned || playerActedThisRound || opponentActedThisRound || CompletedPlays != 0) return false;
            PlayerOpens = playerOpens;
            OpeningSeatAssigned = true;
            return true;
        }

        /// <summary>
        /// Puts the chosen cards back into that side's deck and draws the same number.
        /// Drawn cards come from the deck before the returns are inserted, so a swapped
        /// card is not its own replacement. At most <see cref="OpeningMulligan.Limit"/> cards.
        /// </summary>
        public bool Mulligan(bool player, IReadOnlyList<string> cardIds, Random random)
        {
            if (!OpeningLocked) return false;
            if (player ? playerMulliganDone : opponentMulliganDone) return false;
            if (cardIds == null) return false;
            if (cardIds.Count > OpeningMulligan.Limit) return false;
            List<CardInHandState> hand = player ? Hand : OpponentHand;
            List<CardRules> deck = player ? PlayerDeck : OpponentDeck;
            if (cardIds.Count > deck.Count) return false;
            if (cardIds.Count > 0 && random == null) return false;
            var seen = new HashSet<string>();
            var pulled = new List<CardInHandState>();
            for (int i = 0; i < cardIds.Count; i++)
            {
                string id = cardIds[i];
                if (string.IsNullOrEmpty(id) || !seen.Add(id)) return false;
                CardInHandState card = hand.Find(item => item.CardId == id);
                if (card == null || card.Rules == null) return false;
                pulled.Add(card);
            }
            for (int i = 0; i < pulled.Count; i++) hand.Remove(pulled[i]);
            for (int i = 0; i < pulled.Count; i++)
            {
                int index = random.Next(deck.Count);
                CardRules drawn = deck[index];
                deck.RemoveAt(index);
                hand.Add(new CardInHandState(drawn));
            }
            for (int i = 0; i < pulled.Count; i++)
            {
                int at = random.Next(deck.Count + 1);
                deck.Insert(at, pulled[i].Rules);
            }
            if (player) playerMulliganDone = true;
            else opponentMulliganDone = true;
            return true;
        }

        /// <summary>Finishes setup. The opponent mulligans if the player already has, then the toss winner may act.</summary>
        public bool ReleaseOpening(Random random)
        {
            if (!IsMirroredPractice || OpeningResolved) return false;
            if (OpeningLocked && !playerMulliganDone && !Mulligan(true, Array.Empty<string>(), random)) return false;
            if (OpeningLocked && !opponentMulliganDone)
            {
                List<string> picks = OpeningMulligan.Choose(OpponentHand, OpponentDeck.Count);
                if (picks.Count > 0 && random == null) return false;
                if (!Mulligan(false, picks, random)) return false;
            }
            OpeningLocked = false;
            OpeningResolved = true;
            EnsureOpeningSeat();
            return true;
        }

        public void EnsureOpeningSeat()
        {
            if (OpeningLocked || PracticeEnded || !IsMirroredPractice || PlayerOpens) return;
            if (!OpeningSeatAssigned && !OpeningResolved) return;
            if (playerActedThisRound || opponentActedThisRound || OpponentResponsePending) return;
            if (Phase != BattlePhase.Ready && Phase != BattlePhase.Complete) return;
            OpponentResponsePending = true;
            ActingPlayer = true;
            Phase = BattlePhase.Ready;
            Message = "Opponent opens.";
        }
    }
}
