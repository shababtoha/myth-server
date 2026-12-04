namespace Godwoven
{
    public sealed class CleanseWardHeroAbility : TargetedCardAbility
    {
        public override BattlePhase Phase=>BattlePhase.SupportTarget;
        public CleanseWardHeroAbility(string name):base(name,CardTargetScope.SourceLaneAllies,0,1,true,false,CardTargetClass.Hero) {}
        public override int Resolve(BoardState board,UnitState target,int index){target.Cleanse();target.Ward=true;return 0;}
    }
}
