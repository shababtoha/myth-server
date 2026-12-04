namespace Godwoven
{
    public sealed class WoundedDamageAbility : DamageCardAbility
    {
        public WoundedDamageAbility(string name):base(name,CardTargetScope.SourceLaneEnemies,DamageType.Physical,3,minTargets:0) {}
        public override int Resolve(BoardState board,UnitState target,int index) => target.ApplyDamage(target.Power<target.MaximumPower?5:3,DamageType.Physical);
    }
    public sealed class SanctuaryAbility : TargetedCardAbility, IDeploymentAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        public SanctuaryAbility(string name):base(name,CardTargetScope.AnyAlly,0,1,true,true,CardTargetClass.Mortal) {}
        public void OnDeployed(BoardState board,UnitState source) { source.Ward=true; }
        public override int Resolve(BoardState board,UnitState target,int index)
        { if(board.TryMoveUnit(target.Id,1-target.Lane,false))target.Ward=true;return 0; }
    }
}
