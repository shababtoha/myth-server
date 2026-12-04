using System;
namespace Godwoven
{
    public sealed class LokiIllusionAbility : TargetedCardAbility,IDeploymentAbility
    {
        public override BattlePhase Phase=>BattlePhase.SupportTarget;
        private readonly bool advance;
        public LokiIllusionAbility(string name,bool advance):base(name,CardTargetScope.SourceLaneAllies,0,1,true,false){this.advance=advance;}
        public void OnDeployed(BoardState board,UnitState source)=>board.SummonIllusions(source,2);
        public override bool CanTarget(UnitState source,UnitState target)=>base.CanTarget(source,target)&&(!advance||target.ClassTag=="Summon"&&target.LinkedSourceId==source.Id);
        public override int Resolve(BoardState board,UnitState target,int index)
        {
            if(!advance){target.Ward=true;return 0;}
            if(!board.TryMoveUnit(target.Id,1-board.AbilitySource.Lane,false))return 0;
            target.Power++;target.MaximumPower++;return 1;
        }
    }
    public sealed partial class BoardState
    {
        internal void SummonIllusions(UnitState source,int count)
        {
            for(int i=0;i<count;i++)
            {
                if(Units.FindAll(u=>u.IsPlayer==source.IsPlayer&&u.Lane==source.Lane).Count>=LaneCapacity)break;
                int slot=FreeSlot(source.IsPlayer,source.Lane);if(slot<0)break;
                Units.Add(new UnitState {Id=nextUnitId++,CardId=source.CardId,Name="ILLUSION",Faction=source.Faction,ClassTag="Summon",IsPlayer=source.IsPlayer,Lane=source.Lane,Slot=slot,Power=1,MaximumPower=1,PrintedPower=1,LinkedSourceId=source.Id});
            }
        }
        private int FreeSlot(bool player,int lane)
        {
            int best=-1;
            for(int slot=0;slot<LaneCapacity;slot++)if(At(player,lane,slot)==null&&(best<0||Math.Abs(slot-(LaneCapacity-1)*.5f)<Math.Abs(best-(LaneCapacity-1)*.5f)))best=slot;
            return best;
        }
        private void RemoveLinkedIllusions(int sourceId)
        {Units.RemoveAll(unit=>unit.LinkedSourceId==sourceId&&unit.Power>0);}
        public bool RemoveWithoutDefeat(int id)
        {
            var unit=Units.Find(u=>u.Id==id);if(unit==null)return false;
            Units.Remove(unit);RemoveLinkedIllusions(id);return true;
        }
    }
}
