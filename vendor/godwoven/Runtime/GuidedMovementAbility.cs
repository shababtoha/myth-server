using System;
namespace Godwoven
{
    // Greek reinforcement pulls Humans; Norse reinforcement can also pull Heroes.
    public sealed class GuidedMovementAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        private readonly bool pull;
        private readonly int amount;
        private readonly bool woundedOnly;
        public GuidedMovementAbility(string name, bool pull, int amount, bool woundedOnly = false, bool pullMortals = false, CardTargetClass? pullClass = null)
            : base(name, pull ? CardTargetScope.AnyAlly : CardTargetScope.SourceLaneAllies, 0, 1, true, true, pull ? (pullClass ?? (pullMortals ? CardTargetClass.Mortal : CardTargetClass.Human)) : CardTargetClass.Mortal)
        { if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount)); this.pull = pull; this.amount = amount; this.woundedOnly = woundedOnly; }
        public override bool CanTarget(UnitState source, UnitState target)
        { return base.CanTarget(source,target) && (!woundedOnly || target.Power < target.MaximumPower) && (!pull || target.Lane != source.Lane); }
        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            if (!board.TryMoveUnit(target.Id, pull ? board.AbilitySource.Lane : 1-target.Lane, false)) return 0;
            int gained = pull ? amount : Math.Min(amount, Math.Max(0,target.MaximumPower-target.Power));
            if (pull) target.MaximumPower += gained;
            target.Power += gained;
            return gained;
        }
    }
}
