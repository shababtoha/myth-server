namespace Godwoven
{
    public sealed class DisplaceDamageAbility : DamageCardAbility
    {
        public DisplaceDamageAbility(string name) : base(name,CardTargetScope.SourceLaneEnemies,DamageType.Physical,1,minTargets:0) { }
        public override bool CanTarget(UnitState source, UnitState target) => base.CanTarget(source,target) && target.ClassTag == "Human" && target.Power <= 4;
        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            if (target.Power > 4 || !board.TryMoveUnit(target.Id,1-target.Lane,true)) return 0;
            return base.Resolve(board,target,targetIndex);
        }
    }
    public sealed class SwapWardAbility : TargetedCardAbility, IBoardTargetingAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        public SwapWardAbility(string name) : base(name,CardTargetScope.AnyAlly,0,3,false,false,CardTargetClass.Mortal) { }
        public bool CanFinish(BoardState board) => board.AbilityTargets.Count != 2;
        public bool CanTarget(BoardState board, UnitState target)
        {
            var ids = board.AbilityTargets;
            if (ids.Count == 0) return board.Units.Exists(u => u.IsPlayer == target.IsPlayer && u.Lane != target.Lane && (u.ClassTag == "Human" || u.ClassTag == "Hero"));
            if (ids.Count == 1) return board.Units.Find(u => u.Id == ids[0]).Lane != target.Lane;
            return ids.Count == 2 && (target.Id == ids[0] || target.Id == ids[1]);
        }
        public override int Resolve(BoardState board,UnitState target,int index)
        {
            if(index == 1) board.TrySwapUnits(board.AbilityTargets[0],target.Id);
            if(index == 2) target.Ward = true;
            return 0;
        }
    }
}
