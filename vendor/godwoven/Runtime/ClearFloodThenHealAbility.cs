using System;

namespace Godwoven
{
    public sealed class ClearFloodThenHealAbility : TargetedCardAbility, IDeploymentAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        private readonly int healAmount;

        public ClearFloodThenHealAbility(string name, int healAmount)
            : base(name, CardTargetScope.SourceLaneAllies, 0, 1, true, true, CardTargetClass.Mortal)
        {
            if (healAmount < 0) throw new ArgumentOutOfRangeException(nameof(healAmount));
            this.healAmount = healAmount;
        }

        public void OnDeployed(BoardState board, UnitState source)
        {
            if (!board.RemoveFlood(source.Lane)) return;
            source.Power++;
            source.MaximumPower++;
        }

        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            int restored = Math.Min(healAmount, Math.Max(0, target.MaximumPower - target.Power));
            target.Power += restored;
            return restored;
        }
    }
}
