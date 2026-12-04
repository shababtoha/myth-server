using System;
namespace Godwoven
{
    public sealed class WaterProtectionAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        private readonly int amount;
        public WaterProtectionAbility(string name, int amount)
            : base(name, CardTargetScope.SourceLaneAllies, 0, 2, true, false)
        { if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount)); this.amount = amount; }
        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        { target.Protection.AddWaterResistance(amount, board.Round + 1); return 0; }
    }
}
