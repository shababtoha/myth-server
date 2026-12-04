using System;
namespace Godwoven
{
    public sealed class SacrificeBoostAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        private readonly int boost;
        public SacrificeBoostAbility(string name,int boost):base(name,CardTargetScope.SourceLaneAllies,0,1,true,true,CardTargetClass.Human)
        {if(boost<0)throw new ArgumentOutOfRangeException(nameof(boost));this.boost=boost;}
        public override int Resolve(BoardState board,UnitState target,int index)
        {
            var source=board.AbilitySource;
            if(source!=null&&board.TrySacrificeHuman(target.Id,source.Id)&&board.Units.Contains(source))
            {board.AfterDeathEffects(()=>{if(board.Units.Contains(source)){source.Power+=boost;source.MaximumPower+=boost;}});}
            return 0;
        }
    }
}
