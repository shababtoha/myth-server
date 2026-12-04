using System;
namespace Godwoven
{
    public sealed class FormationStrikeAbility : DamageCardAbility
    {
        private readonly int normal, formed;
        public FormationStrikeAbility(string name, int normal, int formed)
            : base(name, CardTargetScope.SourceLaneEnemies, DamageType.Physical, normal, minTargets: 0)
        {
            if (formed < 0) throw new ArgumentOutOfRangeException(nameof(formed));
            this.normal = normal; this.formed = formed;
        }
        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            UnitState source = board.AbilitySource;
            bool formation = board.Units.Exists(u => u.Id != source.Id && u.IsPlayer == source.IsPlayer && u.Lane == source.Lane && u.Power > 0 && u.ClassTag == "Human" && string.Equals(u.Faction,"GREEK",StringComparison.OrdinalIgnoreCase));
            return target.ApplyDamage(formation ? formed : normal, DamageType.Physical);
        }
    }
}
