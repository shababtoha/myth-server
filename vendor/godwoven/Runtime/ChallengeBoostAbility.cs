using System;
namespace Godwoven
{
    public sealed class ChallengeBoostAbility : TargetedCardAbility, IDeploymentAbility
    {
        private readonly int boost;
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        public ChallengeBoostAbility(string name,int boost):base(name,CardTargetScope.SourceLaneAllies,0,1,true,false)
        {if(boost<0)throw new ArgumentOutOfRangeException(nameof(boost));this.boost=boost;}
        public override bool CanTarget(UnitState source,UnitState target)=>false;
        public void OnDeployed(BoardState board,UnitState source)
        {
            if(board.Units.Exists(u=>u.Power>0&&u.IsPlayer!=source.IsPlayer&&u.Lane==source.Lane&&(u.ClassTag=="Hero"||u.ClassTag=="God")))
            {source.Power+=boost;source.MaximumPower+=boost;}
        }
        public override int Resolve(BoardState board,UnitState target,int index)=>0;
    }
}
