using System.Collections.Generic;
namespace Godwoven
{
    public enum DefeatCause { Damage, Sacrifice }

    // Immutable cause/owner snapshot; future death listeners must not infer these from HP.
    public sealed class DefeatRecord
    {
        public int UnitId { get; }
        public int SourceId { get; }
        public bool OwnerIsPlayer { get; }
        public bool? ControllerIsPlayer { get; }
        public int Lane { get; }
        public int Round { get; }
        public string CardId { get; }
        public string Faction { get; }
        public string ClassTag { get; }
        public bool WasSilenced { get; }
        public DefeatCause Cause { get; }
        public DamageType? DamageType { get; }
        internal DefeatRecord(UnitState unit, DefeatCause cause, int round, int sourceId, bool? controller, DamageType? type)
        {
            UnitId=unit.Id;CardId=unit.CardId;Faction=unit.Faction;ClassTag=unit.ClassTag;OwnerIsPlayer=unit.IsPlayer;
            Lane=unit.Lane;WasSilenced=unit.IsSilenced;Cause=cause;Round=round;SourceId=sourceId;ControllerIsPlayer=controller;DamageType=type;
        }
    }
    public sealed partial class BoardState
    {
        private readonly List<DefeatRecord> defeats = new List<DefeatRecord>();
        public IReadOnlyList<DefeatRecord> Defeats => defeats.AsReadOnly();
        private bool RemoveDefeated(UnitState unit, DefeatCause cause, int sourceId, bool? controller, DamageType? type)
        {
            if(unit==null||!Units.Contains(unit))return false;
            var record=new DefeatRecord(unit,cause,Round,sourceId,controller,type);
            QueueLastDeed(unit,record);
            unit.Power=0;Units.Remove(unit);
            RemoveLinkedIllusions(unit.Id);
            if(unit.ClassTag!="Summon")Fallen.Add(unit);
            RememberGraveyard(unit);
            defeats.Add(record);
            ResolveDefeatListeners(record);
            return true;
        }
        public bool TrySacrificeHuman(int targetId,int sourceId)
        {
            var target=Units.Find(u=>u.Id==targetId);var source=Units.Find(u=>u.Id==sourceId);
            if(target==null||source==null||target==source||target.Power<=0||source.Power<=0||target.ClassTag!="Human"||target.IsPlayer!=source.IsPlayer||target.Lane!=source.Lane)return false;
            return RemoveDefeated(target,DefeatCause.Sacrifice,source.Id,source.IsPlayer,null);
        }
    }
}
