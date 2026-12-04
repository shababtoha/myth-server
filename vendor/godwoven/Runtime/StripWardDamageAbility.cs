namespace Godwoven
{
    public sealed class StripWardDamageAbility : DamageCardAbility
    {
        public StripWardDamageAbility(string name, DamageType type = DamageType.Physical)
            : base(name, CardTargetScope.SourceLaneEnemies, type, 1, minTargets: 0) { }

        public override int Resolve(BoardState board, UnitState target, int index)
        {
            // Explicit removal happens even when mitigation will prevent the following hit.
            target.Ward = false;
            return base.Resolve(board, target, index);
        }
    }
}
