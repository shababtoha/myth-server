using System;

namespace Godwoven
{
    public sealed class MortalSupportAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        private readonly int amount;
        private readonly bool cleanseAndHeal;
        private readonly bool healOnly;
        private readonly string requiredCardId;

        public MortalSupportAbility(string name, int amount, bool cleanseAndHeal, bool other, CardTargetClass targets = CardTargetClass.Mortal,
            bool healOnly = false, int maxTargets = 1, string requiredFaction = null, string requiredCardId = null)
            : base(name, CardTargetScope.SourceLaneAllies, 0, maxTargets, true, other, targets, requiredFaction)
        {
            if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
            this.amount = amount; this.cleanseAndHeal = cleanseAndHeal; this.healOnly = healOnly;
            this.requiredCardId = requiredCardId;
        }

        public override bool CanTarget(UnitState source, UnitState target)
        {
            return base.CanTarget(source, target) &&
                (string.IsNullOrEmpty(requiredCardId) || target.CardId == requiredCardId && !target.IsSilenced);
        }

        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            if (!cleanseAndHeal && !healOnly)
            {
                target.MaximumPower += amount; target.Power += amount;
                return amount;
            }
            if (cleanseAndHeal) target.Cleanse();
            int restored = Math.Min(amount, Math.Max(0, target.MaximumPower - target.Power));
            target.Power += restored;
            return restored;
        }
    }
}
