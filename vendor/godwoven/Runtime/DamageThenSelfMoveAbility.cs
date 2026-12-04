namespace Godwoven
{
    // The shot uses the shared damage resolver. BoardState offers the independent
    // movement choice only after the shot was resolved or explicitly omitted.
    public sealed class DamageThenSelfMoveAbility : DamageCardAbility, ISelfMovementAbility
    {
        public DamageThenSelfMoveAbility(string name, DamageType type, int damage)
            : base(name, CardTargetScope.SourceLaneEnemies, type, damage, minTargets: 0) { }

        public bool CanOfferSelfMove(BoardState board, int appliedDamage) => true;
    }
}
