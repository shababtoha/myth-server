using System;
using System.Collections.Generic;

namespace Godwoven
{
    public sealed class SequenceAbility : ICardAbility,IAbilitySequence
    {
        public IReadOnlyList<ICardAbility> Stages {get;}
        public string Name {get;}
        public BattlePhase Phase=>Stages[0].Phase;
        public int MinTargets=>0;
        public int MaxTargets=>Stages[0].MaxTargets;
        public bool DistinctTargets=>true;
        public DamageType DamageType=>Stages[0].DamageType;
        public SequenceAbility(string name,params ICardAbility[] stages)
        {if(stages==null||stages.Length==0)throw new ArgumentException("Empty sequence");Name=name;Stages=Array.AsReadOnly(stages);}
        public bool CanPlay(BoardState board,int lane)=>Stages[0].CanPlay(board,lane);
        public bool CanTarget(UnitState source,UnitState target)=>Stages[0].CanTarget(source,target);
        public int Resolve(BoardState board,UnitState target,int index)=>Stages[0].Resolve(board,target,index);
    }
    public sealed class ChosenCleanseAbility : TargetedCardAbility,ITargetCompletionAbility
    {
        public override BattlePhase Phase=>BattlePhase.SupportTarget;
        public ChosenCleanseAbility(string name):base(name,CardTargetScope.SourceLaneAllies,0,2,true,false){}
        public override int Resolve(BoardState board,UnitState target,int index){target.Cleanse();return 0;}
        public void CompleteTargets(BoardState board)=>board.RememberWardPool();
    }
    public sealed class ChosenWardAbility : TargetedCardAbility,IBoardTargetingAbility
    {
        public override BattlePhase Phase=>BattlePhase.SupportTarget;
        public ChosenWardAbility(string name):base(name,CardTargetScope.SourceLaneAllies,0,1,true,false){}
        public bool CanTarget(BoardState board,UnitState target)=>board.WardPool.Contains(target.Id);
        public bool CanFinish(BoardState board)=>board.SupportTargetsChosen>0||!board.Units.Exists(u=>u.Power>0&&board.WardPool.Contains(u.Id));
        public override int Resolve(BoardState board,UnitState target,int index){target.Ward=true;return 0;}
    }
    public sealed partial class BoardState
    {
        internal readonly List<int> WardPool=new List<int>();
        internal void RememberWardPool(){WardPool.Clear();WardPool.AddRange(AbilityTargets);}
    }
}
