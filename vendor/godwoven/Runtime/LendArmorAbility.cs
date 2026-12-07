using System;
namespace Godwoven
{
    public sealed class LendArmorAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        private readonly int armor;
        public LendArmorAbility(string name, int armor)
            : base(name, CardTargetScope.SourceLaneAllies, 0, 1, true, true, CardTargetClass.Mortal)
        { if (armor < 0) throw new ArgumentOutOfRangeException(nameof(armor)); this.armor = armor; }
        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            target.Protection.Add(armor, false, board.Round + 1);
            board.AbilitySource.SuspendPrintedArmor(board.Round + 1);
            return 0;
        }
    }
}
