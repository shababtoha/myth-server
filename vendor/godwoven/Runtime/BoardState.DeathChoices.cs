using System;
using System.Collections.Generic;

namespace Godwoven
{
    public sealed partial class BoardState
    {
        private sealed class DeathEffect
        {
            public int SourceId, Lane, Damage;
            public bool Player;
        }
        private readonly List<DeathEffect> deathEffects = new List<DeathEffect>();
        private readonly Queue<Action> afterDeaths = new Queue<Action>();
        private BattlePhase phaseBeforeDeaths;
        private Action continueAfterDeaths;
        private bool deathResolutionPaused;
        public bool DeathChoosingPlayer => deathEffects.Count>0 && deathEffects[0].Player;
        public bool DeathChoiceIsDamage => deathEffects.Count>0 && deathEffects[0].Damage>0;
        private void ClearDeathResolution()
        {deathEffects.Clear();afterDeaths.Clear();continueAfterDeaths=null;deathResolutionPaused=false;}
        private void ResolveHeroEntry(UnitState entering)
        {
            if(entering.ClassTag!="Hero")return;
            foreach(var unit in Units)
                if(unit!=entering&&unit.Power>0&&unit.IsPlayer==entering.IsPlayer&&unit.Lane==entering.Lane&&unit.PassiveKind==CardPassiveKind.Skald&&!unit.IsSilenced&&!unit.SkaldEntrySpent)
                {unit.SkaldEntrySpent=true;unit.Power++;unit.MaximumPower++;}
        }
        private void QueueLastDeed(UnitState unit,DefeatRecord record)
        {
            if(record.WasSilenced)return;
            int damage=0;
            if(unit.PassiveKind==CardPassiveKind.Skald&&!unit.SkaldLastDeedSpent)unit.SkaldLastDeedSpent=true;
            else if(unit.PassiveKind==CardPassiveKind.Berserker&&!unit.BerserkerLastDeedSpent&&record.Cause==DefeatCause.Damage&&record.ControllerIsPlayer.HasValue&&record.ControllerIsPlayer.Value!=record.OwnerIsPlayer)
            {unit.BerserkerLastDeedSpent=true;damage=1;}
            else if(unit.PassiveKind==CardPassiveKind.Hervor&&unit.BloodOathArmed&&!unit.HervorLastDeedSpent&&record.Cause==DefeatCause.Damage&&record.ControllerIsPlayer.HasValue&&record.ControllerIsPlayer.Value!=record.OwnerIsPlayer)
            {unit.HervorLastDeedSpent=true;damage=2;}
            else return;
            var effect=new DeathEffect {SourceId=unit.Id,Lane=record.Lane,Player=record.OwnerIsPlayer,Damage=damage};
            // A new casualty's effect settles before the previously waiting batch resumes.
            if(deathResolutionPaused)deathEffects.Insert(0,effect);else deathEffects.Add(effect);
        }
        public void AfterDeathEffects(Action action)
        {
            if(action==null)throw new ArgumentNullException(nameof(action));
            if(deathEffects.Count==0&&!deathResolutionPaused)action();else afterDeaths.Enqueue(action);
        }
        private bool DeathCanTarget(DeathEffect effect,UnitState unit)
        {
            if(unit==null||!Units.Contains(unit)||unit.Power<=0||unit.Lane!=effect.Lane||unit.Id==effect.SourceId)return false;
            return effect.Damage>0 ? unit.IsPlayer!=effect.Player : unit.IsPlayer==effect.Player&&unit.ClassTag=="Hero";
        }
        private bool CanChooseDeathTarget(UnitState unit) => deathEffects.Count>0&&DeathCanTarget(deathEffects[0],unit);
        private void PauseForDeathEffects(Action continuation=null)
        {
            if(deathResolutionPaused)throw new InvalidOperationException("Death choices must drain through the explicit queue.");
            if(deathEffects.Count==0){while(afterDeaths.Count>0)afterDeaths.Dequeue()();continuation?.Invoke();return;}
            phaseBeforeDeaths=Phase;continueAfterDeaths=continuation;deathResolutionPaused=true;
            deathEffects.Sort((a,b)=>a.Player!=b.Player?(a.Player?-1:1):a.SourceId.CompareTo(b.SourceId));
            AdvanceDeathChoice();
        }
        private void AdvanceDeathChoice()
        {
            while(deathEffects.Count>0&&!Units.Exists(u=>DeathCanTarget(deathEffects[0],u)))deathEffects.RemoveAt(0);
            if(deathEffects.Count>0)
            {
                Phase=BattlePhase.DeathChoiceTargets;
                Message="Last Deed: "+(DeathChoosingPlayer?"choose":"opponent chooses")+(DeathChoiceIsDamage?" a local enemy for "+deathEffects[0].Damage+" Physical, or skip.":" a local allied Hero for +1 Power, or skip.");
                return;
            }
            Phase=phaseBeforeDeaths;deathResolutionPaused=false;
            while(afterDeaths.Count>0)afterDeaths.Dequeue()();
            var continuation=continueAfterDeaths;continueAfterDeaths=null;continuation?.Invoke();
        }
        public bool ChooseDeathTarget(int? unitId)
        {
            if(Phase!=BattlePhase.DeathChoiceTargets||deathEffects.Count==0)return false;
            var target=unitId.HasValue?Units.Find(u=>u.Id==unitId.Value):null;
            if(unitId.HasValue&&!CanChooseDeathTarget(target))return false;
            var effect=deathEffects[0];deathEffects.RemoveAt(0);
            if(target!=null)
            {
                if(effect.Damage==0){target.Power++;target.MaximumPower++;}
                else
                {
                    target.ApplyDamage(effect.Damage,DamageType.Physical);
                    if(target.Power==0)RemoveDefeated(target,DefeatCause.Damage,effect.SourceId,effect.Player,DamageType.Physical);
                }
            }
            AdvanceDeathChoice();return true;
        }
    }
}
