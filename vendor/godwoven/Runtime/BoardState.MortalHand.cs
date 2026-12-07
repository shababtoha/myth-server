using System;
using System.Collections.Generic;

namespace Godwoven
{
    public sealed class OdinStrikeAbility : RiskStrikeAbility,IForecastAbility
    {
        public int ForecastCount=>2;
        public OdinStrikeAbility(string name):base(name,3,2,piercing:true){}
    }
    public sealed class DrawReturnAbility : TargetedCardAbility,IDeploymentAbility
    {
        public override BattlePhase Phase=>BattlePhase.MortalHandChoice;
        public DrawReturnAbility(string name):base(name,CardTargetScope.SourceLaneAllies,0,1,true,false){}
        public void OnDeployed(BoardState board,UnitState source){board.PayPower(source,2);board.BeginMortalDraw();}
        public override int Resolve(BoardState board,UnitState target,int index)=>0;
    }
    public sealed partial class BoardState
    {
        public int HandLimit {get;set;}=10;
        public bool CountMortalsForHandLimit {get;set;}=true;
        public int PracticeRoundLimit {get;set;}=10;
        public readonly List<CardInHandState> Discarded=new List<CardInHandState>();
        private int mortalDrawsLeft;
        private bool mortalDrawDone,overflowPending,returnPending;
        public IReadOnlyList<CardInHandState> MortalHandOptions=>ActingHand.FindAll(c=>c.ClassTag=="Human"||c.ClassTag=="Hero").AsReadOnly();
        internal void BeginMortalDraw(){mortalDrawsLeft=2;mortalDrawDone=false;overflowPending=false;returnPending=false;AdvanceMortalDraw();}
        private void ClearMortalDraw(){mortalDrawsLeft=0;mortalDrawDone=true;overflowPending=false;returnPending=false;Discarded.Clear();}
        private void AdvanceMortalDraw()
        {
            var deck=ActingPlayer?PlayerDeck:OpponentDeck;
            while(true)
            {
                int count=CountMortalsForHandLimit?MortalHandOptions.Count:ActingHand.Count;
                if(overflowPending&&count>HandLimit&&MortalHandOptions.Count>0)
                {Phase=BattlePhase.MortalHandChoice;Message="Overflow: choose a mortal to discard before the next draw.";return;}
                overflowPending=false;
                if(mortalDrawsLeft>0)
                {
                    mortalDrawsLeft--;
                    // Gods share the match deck with mortals. This draw only takes a mortal,
                    // and leaves any other card on the bottom instead of stopping the match.
                    CardRules card=null;
                    int buried=0;
                    while(buried<deck.Count)
                    {
                        var top=deck[0];
                        if(top.ClassTag=="Human"||top.ClassTag=="Hero"){card=top;deck.RemoveAt(0);break;}
                        deck.RemoveAt(0);deck.Add(top);buried++;
                    }
                    if(card==null)continue;
                    ActingHand.Add(new CardInHandState(card));overflowPending=true;continue;
                }
                if(MortalHandOptions.Count>0)
                {returnPending=true;Phase=BattlePhase.MortalHandChoice;Message="Odin: choose one mortal to return to the bottom of your deck (mandatory).";return;}
                mortalDrawDone=true;return;
            }
        }
        public bool ChooseMortalHand(int index)
        {
            var options=MortalHandOptions;
            if(Phase!=BattlePhase.MortalHandChoice||index<0||index>=options.Count)return false;
            var card=options[index];ActingHand.Remove(card);
            if(returnPending)
            {
                (ActingPlayer?PlayerDeck:OpponentDeck).Add(card.Rules);returnPending=false;mortalDrawDone=true;
            }
            else {Discarded.Add(card);AdvanceMortalDraw();}
            if(mortalDrawDone)FinishTargetSequence();
            return true;
        }
    }
}
