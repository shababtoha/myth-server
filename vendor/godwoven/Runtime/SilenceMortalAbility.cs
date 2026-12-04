namespace Godwoven
{
    public sealed class SilenceMortalAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.PrimaryTarget;
        public SilenceMortalAbility(string name)
            : base(name, CardTargetScope.SourceLaneEnemies, 0, 1, true, false, CardTargetClass.Mortal) { }
        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            target.Silence(board.Round);
            return 0;
        }
    }
}
