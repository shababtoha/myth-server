namespace Godwoven
{
    public interface IForecastAbility {int ForecastCount {get;}}
    public sealed class MortalRunicStrike : DamageCardAbility
    {
        public MortalRunicStrike(string name):base(name,CardTargetScope.SourceLaneEnemies,DamageType.Arcane,1,minTargets:0){}
        public override bool CanTarget(UnitState source,UnitState target)=>base.CanTarget(source,target)&&(target.ClassTag=="Human"||target.ClassTag=="Hero");
        public override int Resolve(BoardState board,UnitState target,int index)
        {target.Silence(board.Round+1);return base.Resolve(board,target,index);}
    }
    public sealed class ForecastRecoveryAbility : RiskSupportAbility,IForecastAbility
    {
        public int ForecastCount=>1;
        public ForecastRecoveryAbility(string name):base(name,2,targets:CardTargetClass.Any,other:false,heal:true,cleanse:true){}
    }
}
