using System;

namespace Godwoven
{
    // Ordered single-target recovery; supports any local ally, including the source.
    public sealed class RecoveryArmorAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        private readonly int healing, armor;
        public RecoveryArmorAbility(string name, int healing, int armor)
            : base(name, CardTargetScope.SourceLaneAllies, 0, 1, true, false)
        {
            if (healing < 0 || armor < 0) throw new ArgumentOutOfRangeException(nameof(healing));
            this.healing = healing; this.armor = armor;
        }
        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            target.Cleanse();
            int restored = Math.Min(healing, Math.Max(0, target.MaximumPower - target.Power));
            target.Power += restored;
            target.Protection.Add(armor, false, board.Round + 1);
            return restored;
        }
    }
}
