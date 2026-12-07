namespace Godwoven
{
    public sealed class SilenceDamageAbility : DamageCardAbility
    {
        public SilenceDamageAbility(string name, DamageType type, int damage)
            : base(name, CardTargetScope.SourceLaneEnemies, type, damage, minTargets: 0) { }
        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            target.Silence(board.Round + 1);
            return base.Resolve(board, target, targetIndex);
        }
    }
}
