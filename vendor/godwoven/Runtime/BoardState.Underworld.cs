using System.Collections.Generic;
namespace Godwoven
{
    public sealed class BanishDamageAbility : DamageCardAbility
    {
        public override BattlePhase Phase => BattlePhase.BanishTarget;
        public BanishDamageAbility(string name,int amount=2) : base(name,CardTargetScope.SourceLaneEnemies,DamageType.Arcane,amount,minTargets:0) { }
    }
    public sealed partial class BoardState
    {
        public readonly List<UnitState> Banished = new List<UnitState>();
        private int banishesChosen;
        private bool HasAbilityTargets()
        {
            if(Phase==BattlePhase.MortalHandChoice)return !mortalDrawDone;
            if(Phase==BattlePhase.BanishTarget)return Fallen.Exists(CanBanish);
            if(Phase==BattlePhase.ResurrectionTarget) return Fallen.Exists(IsEligibleFallen)&&(activeAbility is ResurrectionCardAbility revive&&revive.LocalLaneOnly?Units.FindAll(u=>u.IsPlayer==ActingPlayer&&u.Lane==AbilitySource.Lane).Count<LaneCapacity:EmptyFriendlySpaceCount()>0);
            return Units.Exists(CanTarget);
        }
        public bool CanBanish(UnitState unit) => unit!=null&&Fallen.Contains(unit)&&unit.IsPlayer!=ActingPlayer&&(unit.ClassTag=="Human"||unit.ClassTag=="Hero");
        public bool Banish(int id)
        {
            if(Phase!=BattlePhase.BanishTarget||banishesChosen>=2)return false;var unit=Fallen.Find(u=>u.Id==id);if(!CanBanish(unit))return false;
            Fallen.Remove(unit);ForgetGraveyard(unit);Banished.Add(unit);banishesChosen++;if(banishesChosen==2||!Fallen.Exists(CanBanish))FinishBanish();return true;
        }
        public bool FinishBanish()
        {
            if(Phase!=BattlePhase.BanishTarget)return false;
            Phase=BattlePhase.PrimaryTarget;Message="Banishment finished. Choose a local enemy for "+((DamageCardAbility)activeAbility).PrimaryAmount+" Arcane, or skip.";
            if(!Units.Exists(CanTarget))FinishTargetSequence();return true;
        }
    }
}
