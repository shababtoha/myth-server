using System.Collections.Generic;
namespace Godwoven
{
    public sealed class FloodDamageAbility : DamageCardAbility
    {
        public FloodDamageAbility(string name):base(name,CardTargetScope.SourceLaneEnemies,DamageType.Water,1,minTargets:0){}
        public override bool CanTarget(UnitState source,UnitState target)=>false;
    }
    public sealed class MarkedFlood
    {
        public int Lane,TicksLeft=2;
        public bool ControllerIsPlayer;
        public int SourceId;
    }
    public sealed class FloodHit
    {
        public int UnitId,Damage;
    }
    public sealed class FloodTick
    {
        public int Lane,Round;
        public bool TargetIsPlayer;
        public readonly List<FloodHit> Hits=new List<FloodHit>();
    }
    public sealed partial class BoardState
    {
        public bool PracticeEnded {get;private set;}
        public readonly List<MarkedFlood> Floods=new List<MarkedFlood>();
        public readonly List<FloodTick> FloodTicks=new List<FloodTick>();
        // Retained for old serialized phase values; row Flood has no mark-selection step.
        public bool FloodChoosingPlayer=>false;
        public bool ChooseFloodMark(int id)=>false;
        private bool CanChooseFloodMark(UnitState unit)=>false;
        public bool RemoveFlood(int lane, bool? targetIsPlayer = null)
        {if(lane<0||lane>=LaneTotal)return false;return Floods.RemoveAll(f => f.Lane == lane && (!targetIsPlayer.HasValue || f.ControllerIsPlayer != targetIsPlayer.Value)) > 0;}
        public bool CreateFlood(int lane,bool controller,int sourceId)
        {
            if(lane<0||lane>=LaneTotal)return false;
            Floods.RemoveAll(f=>f.Lane==lane);
            Floods.Add(new MarkedFlood {Lane=lane,ControllerIsPlayer=controller,SourceId=sourceId});return true;
        }
        private void BeginFlood(){CreateFlood(AbilitySource.Lane,ActingPlayer,AbilitySource.Id);CompletePlay();}
        public bool IsFloodMarked(UnitState unit)=>unit!=null&&Units.Contains(unit)&&Floods.Exists(f=>f.Lane==unit.Lane&&f.ControllerIsPlayer!=unit.IsPlayer);
        private void ResolveFloodRoundStart()
        {
            var dead=new Dictionary<UnitState,MarkedFlood>();
            foreach(var flood in Floods)
            {
                var tick=new FloodTick {Lane=flood.Lane,Round=Round,TargetIsPlayer=!flood.ControllerIsPlayer};
                foreach(var unit in Units)
                {
                    if(unit.Power<=0||unit.Lane!=flood.Lane||unit.IsPlayer==flood.ControllerIsPlayer)continue;
                    int damage=unit.ApplyDamage(1,DamageType.Water);tick.Hits.Add(new FloodHit {UnitId=unit.Id,Damage=damage});
                    if(unit.Power==0&&!dead.ContainsKey(unit))dead.Add(unit,flood);
                }
                FloodTicks.Add(tick);flood.TicksLeft--;
            }
            foreach(var entry in dead)RemoveDefeated(entry.Key,DefeatCause.Damage,entry.Value.SourceId,entry.Value.ControllerIsPlayer,DamageType.Water);
            Floods.RemoveAll(f=>f.TicksLeft<=0);
        }
    }
}
