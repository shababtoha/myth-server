namespace Godwoven
{
    public sealed class MoveThenWardAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        public MoveThenWardAbility(string name, int maxTargets = 1)
            : base(name, CardTargetScope.SourceLaneAllies, 0, maxTargets, true, true, CardTargetClass.Mortal) { }
        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            if (board.TryMoveUnit(target.Id, 1 - target.Lane, false)) target.Ward = true;
            return 0;
        }
    }
}
