using System;
using System.Collections.Generic;

namespace Godwoven
{
    /// <summary>
    /// Binds the four-lane screen to BoardState without a second rules engine.
    /// Offense lane submits PlayMode.Offense (CardRules.Offense). Defense lane submits
    /// PlayMode.Support, which is the engine name for CardRules.Defense.
    /// </summary>
    public static class BattlePlayRouter
    {
        public static PlayMode ModeFor(BattleRow row)
        {
            if (row == BattleRow.PlayerOffense) return PlayMode.Offense;
            if (row == BattleRow.PlayerDefense) return PlayMode.Support;
            throw new ArgumentOutOfRangeException(nameof(row), "Only your lanes accept a card.");
        }

        public static string ActionText(string cardName, PlayMode mode)
        {
            return cardName + " → " + (mode == PlayMode.Offense ? "Offense" : "Defense");
        }

        public static bool CanPass(BoardState state)
        {
            return state != null && state.CanAdvanceRound;
        }

        public static bool Pass(BoardState state)
        {
            if (!CanPass(state)) return false;
            if (state.IsMirroredPractice && !state.PlayerHasActedThisRound) return state.PassAction();
            return state.AdvanceRound();
        }

        public static int PreviewDamage(UnitState unit, int amount, DamageType type)
        {
            if (unit == null || amount < 0) return 0;
            UnitState copy = CopyForPreview(unit);
            return copy.ApplyDamage(amount, type);
        }

        public static void ApplyDrag(BattleSnapshot snap, BoardState state, string cardId, BattleRow row, int insertion)
        {
            ApplyDrag(snap, state, cardId, (BattleRow?)row, insertion);
        }

        /// <summary>
        /// While a card is in hand, legal lanes stay lit. Passing a row means the pointer is over that
        /// lane: show the insertion ghost and every unit that lane's ability can target.
        /// </summary>
        public static void ApplyDrag(BattleSnapshot snap, BoardState state, string cardId, BattleRow? row, int insertion)
        {
            if (snap == null || state == null || string.IsNullOrEmpty(cardId)) return;
            CardInHandState card = state.Hand.Find(item => item.CardId == cardId);
            if (card == null) return;
            bool affordable = state.Energy >= card.Cost;
            bool offenseLegal = affordable && state.CanPlayMode(card.CardId, PlayMode.Offense, BattleLayout.EngineLane(BattleRow.PlayerOffense));
            bool defenseLegal = affordable && state.CanPlayMode(card.CardId, PlayMode.Support, BattleLayout.EngineLane(BattleRow.PlayerDefense));
            bool overPlayer = row.HasValue && BattleLayout.IsPlayer(row.Value);
            PlayMode mode = overPlayer && row.Value == BattleRow.PlayerDefense ? PlayMode.Support : PlayMode.Offense;
            int lane = overPlayer ? BattleLayout.EngineLane(row.Value) : -1;
            bool hoveredLegal = overPlayer && affordable && state.CanPlayMode(card.CardId, mode, lane);
            for (int i = 0; i < snap.Lanes.Count; i++)
            {
                BattleLaneView view = snap.Lanes[i];
                view.Ghost = false;
                view.PreviewScore = null;
                bool laneLegal = view.Player && (view.Offense ? offenseLegal : defenseLegal);
                if (!affordable)
                {
                    view.Highlight = false;
                    view.Dim = BattleDim.Soft;
                    continue;
                }
                if (laneLegal)
                {
                    view.Highlight = true;
                    view.Dim = BattleDim.Full;
                    if (hoveredLegal && view.Row == row.Value)
                    {
                        view.Ghost = true;
                        view.GhostIndex = Math.Max(0, Math.Min(insertion, view.Cards.Count));
                        view.PreviewScore = view.Score + card.PrintedPower;
                    }
                }
                else if (hoveredLegal && view.Row == BattleLayout.PairedRow(row.Value))
                {
                    view.Highlight = false;
                    view.Dim = BattleDim.Soft;
                }
                else
                {
                    view.Highlight = false;
                    view.Dim = BattleDim.Dim;
                }
            }
            ClearTargets(snap);
            snap.HandDim = BattleDim.Dim;
            snap.PassDim = BattleDim.Dim;
            snap.ShowTurnPill = false;
            snap.OpponentHandAlpha = 0.45f;
            snap.PreviewEnergy = affordable;
            if (affordable)
            {
                int next = Math.Max(0, state.Energy - card.Cost);
                snap.PlayerEnergyPreview = EnergyView.FromEngine(next, state.UsesRoundEnergy);
            }
            snap.Dragged = new BattleCardView
            {
                CardId = card.CardId,
                Name = card.Name,
                ClassTag = card.ClassTag,
                ArtKey = card.CardId,
                Rarity = BattleProjection.RarityFor(card.ClassTag),
                Cost = card.Cost,
                Power = card.PrintedPower,
                PrintedPower = card.PrintedPower,
                God = card.ClassTag == "God",
                Playable = hoveredLegal || (!overPlayer && (offenseLegal || defenseLegal))
            };
            if (hoveredLegal)
            {
                MarkLegalTargets(snap, state, card, mode, lane);
                if (card.Rules.Ability(mode) is DamageCardAbility damage)
                    MarkStrike(snap, state, card, mode, lane, damage);
                return;
            }
            if (offenseLegal) MarkLegalTargets(snap, state, card, PlayMode.Offense, BattleLayout.EngineLane(BattleRow.PlayerOffense));
            if (defenseLegal) MarkLegalTargets(snap, state, card, PlayMode.Support, BattleLayout.EngineLane(BattleRow.PlayerDefense));
        }

        static void ClearTargets(BattleSnapshot snap)
        {
            for (int i = 0; i < snap.Lanes.Count; i++)
                for (int c = 0; c < snap.Lanes[i].Cards.Count; c++)
                {
                    snap.Lanes[i].Cards[c].Targeted = false;
                    snap.Lanes[i].Cards[c].StrikeAmount = null;
                }
        }

        static void MarkLegalTargets(BattleSnapshot snap, BoardState state, CardInHandState card, PlayMode mode, int lane)
        {
            ICardAbility ability = card.Rules.Ability(mode);
            if (ability == null) return;
            var source = new UnitState { IsPlayer = state.ActingPlayer, Lane = lane, Id = -1 };
            for (int i = 0; i < snap.Lanes.Count; i++)
            {
                BattleLaneView view = snap.Lanes[i];
                for (int c = 0; c < view.Cards.Count; c++)
                {
                    BattleCardView shown = view.Cards[c];
                    if (shown.UnitId == 0) continue;
                    UnitState unit = null;
                    for (int u = 0; u < state.Units.Count; u++)
                        if (state.Units[u].Id == shown.UnitId) { unit = state.Units[u]; break; }
                    if (unit == null || unit.Power <= 0) continue;
                    if (!ability.CanTarget(source, unit)) continue;
                    if (ability is IBoardTargetingAbility contextual && !contextual.CanTarget(state, unit)) continue;
                    shown.Targeted = true;
                }
            }
        }

        public static bool TryPlay(BoardState state, string cardId, BattleRow row, int insertion, out string error)
        {
            error = null;
            if (state == null || !BattleLayout.IsPlayer(row)) { error = "Choose one of your lanes."; return false; }
            PlayMode mode = ModeFor(row);
            int lane = BattleLayout.EngineLane(row);
            if (state.SelectedCardId != cardId || state.Phase != BattlePhase.PlaceZeus)
            {
                if (!state.SelectCard(cardId)) { error = "That card cannot be played right now."; return false; }
            }
            if (!state.CanPlayMode(cardId, mode, lane) || !state.SelectMode(mode))
            {
                if (state.SelectedCardId == cardId) state.SelectCard(cardId);
                error = "This lane uses the " + (mode == PlayMode.Offense ? "Offense" : "Defense") + " ability, and it has no legal play there.";
                return false;
            }
            var ordered = state.Units.FindAll(unit => unit.IsPlayer == state.ActingPlayer && unit.Lane == lane && unit.Power > 0);
            insertion = Math.Max(0, Math.Min(insertion, ordered.Count));
            if (!state.DeployInserted(lane, insertion, out _))
            {
                if (state.SelectedCardId == cardId && state.Phase == BattlePhase.PlaceZeus) state.SelectCard(cardId);
                error = string.IsNullOrEmpty(state.Message) ? "The lane rejected that card." : state.Message;
                return false;
            }
            return true;
        }

        public static bool TryTarget(BoardState state, int unitId)
        {
            if (state == null) return false;
            if (state.Phase == BattlePhase.PrimaryTarget || state.Phase == BattlePhase.SecondaryTarget)
            {
                int damage;
                bool defeated;
                return state.ResolveStrike(unitId, out damage, out defeated);
            }
            if (state.Phase == BattlePhase.SupportTarget) return state.ApplySupport(unitId);
            if (state.Phase == BattlePhase.DeathChoiceTargets) return state.ChooseDeathTarget(unitId);
            if (state.Phase == BattlePhase.FloodMarkTargets) return state.ChooseFloodMark(unitId);
            return false;
        }

        public static bool TryFinish(BoardState state)
        {
            if (state == null) return false;
            if (state.CanFinishSupport) return state.FinishSupport();
            if (state.CanFinishAbility) return state.FinishAbility();
            return false;
        }

        public static bool ChooseSelfMove(BoardState state, bool retreat)
        {
            bool moved;
            return state != null && state.ChooseSelfMove(retreat, out moved);
        }

        static void MarkStrike(BattleSnapshot snap, BoardState state, CardInHandState card, PlayMode mode, int lane, DamageCardAbility damage)
        {
            var source = new UnitState { IsPlayer = state.ActingPlayer, Lane = lane, Id = -1 };
            ICardAbility ability = card.Rules.Ability(mode);
            BattleLaneView enemy = null;
            for (int i = 0; i < snap.Lanes.Count; i++)
            {
                if (!snap.Lanes[i].Player && snap.Lanes[i].EngineLane == lane) enemy = snap.Lanes[i];
            }
            if (enemy == null) return;
            UnitState chosen = null;
            int bestDistance = int.MaxValue;
            int middle = enemy.Cards.Count == 0 ? 0 : enemy.Cards.Count / 2;
            int anchorId = enemy.Cards.Count == 0 ? -1 : enemy.Cards[middle].UnitId;
            int anchorSlot = middle;
            for (int i = 0; i < state.Units.Count; i++)
            {
                if (state.Units[i].Id == anchorId) { anchorSlot = state.Units[i].Slot; break; }
            }
            var units = new List<UnitState>();
            for (int i = 0; i < state.Units.Count; i++)
            {
                UnitState unit = state.Units[i];
                if (unit.IsPlayer == state.ActingPlayer || unit.Lane != lane || unit.Power <= 0) continue;
                if (!ability.CanTarget(source, unit)) continue;
                units.Add(unit);
            }
            for (int i = 0; i < units.Count; i++)
            {
                if (units[i].Id == anchorId) { chosen = units[i]; break; }
                int distance = Math.Abs(units[i].Slot - anchorSlot);
                if (chosen == null || distance < bestDistance) { chosen = units[i]; bestDistance = distance; }
            }
            if (chosen == null) return;
            int applied = PreviewDamage(chosen, damage.PrimaryAmount, damage.DamageType);
            for (int i = 0; i < enemy.Cards.Count; i++)
            {
                if (enemy.Cards[i].UnitId != chosen.Id) continue;
                enemy.Cards[i].Targeted = true;
                enemy.Cards[i].StrikeAmount = applied;
                enemy.Cards[i].Detail = "−" + applied;
            }
            enemy.PreviewScore = Math.Max(0, enemy.Score - applied);
        }

        static UnitState CopyForPreview(UnitState unit)
        {
            var copy = new UnitState
            {
                Id = unit.Id,
                Power = unit.Power,
                MaximumPower = unit.MaximumPower,
                PrintedPower = unit.PrintedPower,
                Ward = unit.Ward,
                Armor = unit.Armor,
                LightningImmune = unit.LightningImmune,
                LightningResistance = unit.LightningResistance,
                WaterResistance = unit.WaterResistance,
                WaterImmune = unit.WaterImmune,
                ArcaneResistance = unit.ArcaneResistance,
                PhysicalImmune = unit.PhysicalImmune,
                PassiveKind = unit.PassiveKind,
                SigmundSurvivalSpent = unit.SigmundSurvivalSpent,
                ClassTag = unit.ClassTag,
                IsPlayer = unit.IsPlayer,
                Lane = unit.Lane
            };
            if (unit.IsSilenced) copy.Silence(99);
            return copy;
        }
    }
}
