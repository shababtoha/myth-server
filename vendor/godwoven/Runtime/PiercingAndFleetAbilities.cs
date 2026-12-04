namespace Godwoven
{
    public class PiercingDamageAbility : DamageCardAbility
    {
        private readonly int amount;
        public PiercingDamageAbility(string name,int amount) : base(name,CardTargetScope.SourceLaneEnemies,DamageType.Physical,amount,minTargets:0) { this.amount=amount; }
        public override int Resolve(BoardState board,UnitState target,int index) => target.ApplyDamage(amount,DamageType.Physical,true);
    }
    public sealed class WardSelfMoveAbility : TargetedCardAbility, IDeploymentAbility, ISelfMovementAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        public WardSelfMoveAbility(string name) : base(name,CardTargetScope.SourceLaneAllies,0,1,true,false) { }
        public override bool CanTarget(UnitState source,UnitState target) => false;
        public void OnDeployed(BoardState board,UnitState source) { source.Ward=true; }
        public bool CanOfferSelfMove(BoardState board, int appliedDamage) => true;
        public override int Resolve(BoardState board,UnitState target,int index) => 0;
    }
}
