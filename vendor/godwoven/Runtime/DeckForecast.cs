using System;
using System.Collections.Generic;
namespace Godwoven
{
    // A private reorder transaction. Duplicate card names remain separate index choices.
    public sealed class DeckForecast
    {
        private readonly List<CardRules> deck, available, top=new List<CardRules>(), bottom=new List<CardRules>();
        private readonly int count;
        public IReadOnlyList<CardRules> Available => available.AsReadOnly();
        public bool Complete => available.Count==0;
        public DeckForecast(List<CardRules> deck,int number)
        {
            if(deck==null||number<0)throw new ArgumentException("Invalid Forecast deck or count.");
            this.deck=deck;count=Math.Min(number,deck.Count);available=deck.GetRange(0,count);
        }
        public bool Choose(int index,bool putOnBottom)
        {
            if(index<0||index>=available.Count)return false;var card=available[index];available.RemoveAt(index);
            (putOnBottom?bottom:top).Add(card);
            if(Complete){deck.RemoveRange(0,count);deck.InsertRange(0,top);deck.AddRange(bottom);}return true;
        }
    }
    public sealed class ForecastDamageAbility : PiercingDamageAbility
    {public ForecastDamageAbility(string name):base(name,2) {}}
    public sealed class HealingPaeanAbility : TargetedCardAbility, ITargetCompletionAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        public HealingPaeanAbility(string name):base(name,CardTargetScope.SourceLaneAllies,0,2,true,false) {}
        public override int Resolve(BoardState board,UnitState target,int index)=>0;
        public void CompleteTargets(BoardState board)
        {
            var selected=new List<UnitState>();foreach(int id in board.AbilityTargets){var unit=board.Units.Find(u=>u.Id==id);if(unit!=null)selected.Add(unit);}
            foreach(var unit in selected)unit.Cleanse();
            foreach(var unit in selected)unit.Power+=Math.Min(2,Math.Max(0,unit.MaximumPower-unit.Power));
        }
    }
    public sealed partial class BoardState
    {
        public readonly List<CardRules> PlayerDeck=new List<CardRules>(), OpponentDeck=new List<CardRules>();
        private DeckForecast forecast;
        private Action afterForecast;
        public IReadOnlyList<CardRules> ForecastOptions => forecast==null?Array.Empty<CardRules>():forecast.Available;
        private void BeginForecast(int number = 2, Action continuation = null)
        {
            afterForecast = continuation ?? CompletePlay;
            forecast = new DeckForecast(ActingPlayer ? PlayerDeck : OpponentDeck, number);
            if (forecast.Complete) { FinishForecast(); return; }
            Phase=BattlePhase.ForecastChoice;Message="Forecast "+number+": choose each card's top/bottom placement in the order you want.";
        }
        public bool ChooseForecast(int index,bool bottom)
        {
            if(Phase!=BattlePhase.ForecastChoice||forecast==null||!forecast.Choose(index,bottom))return false;
            if (forecast.Complete) FinishForecast();
            return true;
        }

        private void FinishForecast()
        {
            Action continuation = afterForecast;
            forecast = null;
            afterForecast = null;
            continuation();
        }
    }
}
