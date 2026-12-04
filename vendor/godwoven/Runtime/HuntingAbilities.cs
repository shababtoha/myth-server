using System.Collections.Generic;
namespace Godwoven
{
    public sealed class WoundedOnlyDamageAbility : DamageCardAbility
    {
        public WoundedOnlyDamageAbility(string name,int amount):base(name,CardTargetScope.SourceLaneEnemies,DamageType.Physical,amount,minTargets:0) {}
        public override bool CanTarget(UnitState source,UnitState target)=>base.CanTarget(source,target)&&target.Power<target.MaximumPower;
    }
    // Two ordinary optional stages; state and target history live on BoardState, not the shared rules.
    public sealed class DamageThenHealAbility : ICardAbility, IAbilitySequence
    {
        private readonly IReadOnlyList<ICardAbility> stages;
        public IReadOnlyList<ICardAbility> Stages=>stages;
        public string Name {get;}
        public BattlePhase Phase=>stages[0].Phase;
        public int MinTargets=>0;
        public int MaxTargets=>1;
        public bool DistinctTargets=>true;
        public DamageType DamageType=>DamageType.Physical;
        public DamageThenHealAbility(string name,int damage,int heal)
        {
            Name=name;stages=System.Array.AsReadOnly(new ICardAbility[]{
                new DamageCardAbility(name+" / Shot",CardTargetScope.SourceLaneEnemies,DamageType.Physical,damage,minTargets:0),
                new MortalSupportAbility(name+" / Heal",heal,false,false,CardTargetClass.Human,true)});
        }
        public bool CanPlay(BoardState board,int lane)=>true;
        public bool CanTarget(UnitState source,UnitState target)=>stages[0].CanTarget(source,target);
        public int Resolve(BoardState board,UnitState target,int index)=>stages[0].Resolve(board,target,index);
    }
}
