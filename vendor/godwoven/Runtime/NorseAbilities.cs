using System;

namespace Godwoven
{
    public enum NorseAbilityKind { BerserkerOffense, BerserkerDefense, JarlOffense, JarlDefense, SigurdOffense, SigurdDefense, SigmundOffense, SigmundDefense, BrynhildrOffense, BrynhildrDefense, HervorOffense, HervorDefense, EgilOffense, EgilDefense, VolundOffense, VolundDefense, OdinOffense, OdinDefense, ThorOffense, ThorDefense, LokiOffense, LokiDefense, FreyjaOffense, FreyjaDefense, TyrOffense, TyrDefense, HelOffense, HelDefense }

    public static class NorseAbilities
    {
        public static ICardAbility Create(string name, NorseAbilityKind kind)
        {
            switch (kind)
            {
                case NorseAbilityKind.BerserkerOffense: return new RiskStrikeAbility(name, 3, 1);
                case NorseAbilityKind.BerserkerDefense: return new RiskSupportAbility(name, 1, payment: 1, selfWardAfter: true);
                case NorseAbilityKind.JarlOffense: return new MortalSupportAbility(name,1,false,true,CardTargetClass.Human,false,2,"NORSE");
                case NorseAbilityKind.JarlDefense: return new MortalSupportAbility(name,2,false,true,CardTargetClass.Human,true,2,"NORSE");
                case NorseAbilityKind.SigurdOffense: return new DragonSlayerAbility(name);
                case NorseAbilityKind.SigurdDefense: return new RiskSupportAbility(name,0,targets:CardTargetClass.Hero,ward:true,selfWardBefore:true);
                case NorseAbilityKind.SigmundOffense: return new RiskStrikeAbility(name,2);
                case NorseAbilityKind.SigmundDefense: return new RiskSupportAbility(name,1,targets:CardTargetClass.Hero,armor:1);
                case NorseAbilityKind.BrynhildrOffense: return new SequenceAbility(name,new RiskStrikeAbility(name+" / Strike",2),new RiskSupportAbility(name+" / Hero",1,targets:CardTargetClass.Hero));
                case NorseAbilityKind.BrynhildrDefense: return new SequenceAbility(name,new ChosenCleanseAbility(name+" / Cleanse"),new ChosenWardAbility(name+" / Ward"));
                case NorseAbilityKind.HervorOffense: return new RiskStrikeAbility(name,4,2,piercing:true,armOath:true);
                case NorseAbilityKind.HervorDefense: return new RiskStrikeAbility(name,1,1,selfWard:true);
                case NorseAbilityKind.EgilOffense: return new MortalRunicStrike(name);
                case NorseAbilityKind.EgilDefense: return new ForecastRecoveryAbility(name);
                case NorseAbilityKind.VolundOffense: return new RiskSupportAbility(name,2,targets:CardTargetClass.Any);
                case NorseAbilityKind.VolundDefense: return new RiskSupportAbility(name,2,other:false,heal:true,armor:1);
                case NorseAbilityKind.OdinOffense: return new OdinStrikeAbility(name);
                case NorseAbilityKind.OdinDefense: return new SequenceAbility(name,new DrawReturnAbility(name+" / Wisdom"),new RiskSupportAbility(name+" / Hero",1,targets:CardTargetClass.Hero));
                case NorseAbilityKind.ThorOffense: return new DamageCardAbility(name,CardTargetScope.SourceLaneEnemies,DamageType.Lightning,3,threshold:6,bonus:2,minTargets:0);
                case NorseAbilityKind.ThorDefense: return new RiskSupportAbility(name,0,targets:CardTargetClass.Any,max:2,armor:1,selfWardAfter:true);
                case NorseAbilityKind.LokiOffense: return new LokiIllusionAbility(name,true);
                case NorseAbilityKind.LokiDefense: return new LokiIllusionAbility(name,false);
                case NorseAbilityKind.FreyjaOffense: return new GuidedMovementAbility(name,true,1,pullClass:CardTargetClass.Hero);
                case NorseAbilityKind.FreyjaDefense: return new ResurrectionCardAbility(name,2,false,true,true,"Hero","NORSE");
                case NorseAbilityKind.TyrOffense: return new RiskStrikeAbility(name,2,2,piercing:true,stripWard:true);
                case NorseAbilityKind.TyrDefense: return new RiskSupportAbility(name,1,payment:2,targets:CardTargetClass.Any,max:2,ward:true,anchor:true);
                case NorseAbilityKind.HelOffense: return new BanishDamageAbility(name,1);
                case NorseAbilityKind.HelDefense: return new ResurrectionCardAbility(name,2,false,false,true,"Human",null,2);
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }
    }

    public class RiskStrikeAbility : DamageCardAbility, IDeploymentAbility
    {
        private readonly int amount, payment;
        private readonly bool piercing, stripWard, selfWard, armOath;
        public RiskStrikeAbility(string name, int amount, int payment = 0, bool piercing = false, bool stripWard = false, bool selfWard = false, bool armOath = false)
            : base(name, CardTargetScope.SourceLaneEnemies, DamageType.Physical, amount, minTargets: 0)
        { this.amount=amount;this.payment=payment;this.piercing=piercing;this.stripWard=stripWard;this.selfWard=selfWard;this.armOath=armOath; }
        public void OnDeployed(BoardState board, UnitState source)
        { board.PayPower(source,payment);if(armOath)source.BloodOathArmed=true; if(selfWard)source.Ward=true; }
        public override int Resolve(BoardState board, UnitState target, int index)
        { if(stripWard)target.Ward=false;return target.ApplyDamage(amount,DamageType.Physical,piercing); }
    }

    public class RiskSupportAbility : TargetedCardAbility, IDeploymentAbility, ITargetCompletionAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        private readonly int amount, payment, armor;
        private readonly bool selfWardAfter,selfWardBefore,heal,cleanse,ward,anchor;
        public RiskSupportAbility(string name,int amount,int payment=0,bool selfWardAfter=false,
            CardTargetClass targets=CardTargetClass.Mortal,bool other=true,int max=1,bool heal=false,
            bool cleanse=false,int armor=0,bool ward=false,bool anchor=false,bool selfWardBefore=false,string faction=null)
            : base(name,CardTargetScope.SourceLaneAllies,0,max,true,other,targets,faction)
        {
            this.amount=amount;this.payment=payment;this.selfWardAfter=selfWardAfter;this.selfWardBefore=selfWardBefore;
            this.heal=heal;this.cleanse=cleanse;this.armor=armor;this.ward=ward;this.anchor=anchor;
        }
        public void OnDeployed(BoardState board,UnitState source)
        {board.PayPower(source,payment);if(selfWardBefore)source.Ward=true;}
        public override int Resolve(BoardState board,UnitState target,int index)
        {
            if(cleanse)target.Cleanse();
            int gain=heal?Math.Min(amount,Math.Max(0,target.MaximumPower-target.Power)):amount;
            target.Power+=gain;if(!heal)target.MaximumPower+=gain;
            if(ward)target.Ward=true;if(armor>0||anchor)target.Protection.Add(armor,anchor,board.Round+1);
            return gain;
        }
        public void CompleteTargets(BoardState board)
        {if(selfWardAfter&&board.Units.Contains(board.AbilitySource))board.AbilitySource.Ward=true;}
    }

    public sealed class DragonSlayerAbility : DamageCardAbility
    {
        public DragonSlayerAbility(string name):base(name,CardTargetScope.SourceLaneEnemies,DamageType.Physical,2,minTargets:0){}
        public override int Resolve(BoardState board,UnitState target,int index)
        {bool tall=target.Power>=6;return target.ApplyDamage(tall?4:2,DamageType.Physical,tall);}
    }

    public sealed partial class BoardState
    {
        public void PayPower(UnitState source,int amount)
        {
            if(source==null||!Units.Contains(source)||amount<0||source.Power<=amount)
                throw new InvalidOperationException("Power payment must leave a living source.");
            source.Power-=amount;
        }
    }
}
