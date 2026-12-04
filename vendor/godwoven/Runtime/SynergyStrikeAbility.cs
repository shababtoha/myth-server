using System;

namespace Godwoven
{
    public sealed class SynergyStrikeAbility : DamageCardAbility, IDeploymentAbility, ISelfMovementAbility
    {
        private readonly string[] partnerIds;
        private readonly bool moveAfterDamage;

        public SynergyStrikeAbility(string name, DamageType type, int damage, string[] partnerIds, bool moveAfterDamage)
            : base(name, CardTargetScope.SourceLaneEnemies, type, damage, minTargets: 0)
        {
            if (partnerIds == null || partnerIds.Length == 0 || Array.Exists(partnerIds, string.IsNullOrWhiteSpace))
                throw new ArgumentException("A synergy strike requires named card partners.", nameof(partnerIds));
            this.partnerIds = (string[])partnerIds.Clone();
            this.moveAfterDamage = moveAfterDamage;
        }

        public void OnDeployed(BoardState board, UnitState source)
        {
            if (!board.Units.Exists(ally => ally.Id != source.Id && ally.IsPlayer == source.IsPlayer &&
                ally.Lane == source.Lane && ally.Power > 0 && !ally.IsSilenced && ally.ClassTag != "Summon" &&
                Array.IndexOf(partnerIds, ally.CardId) >= 0))
                return;

            source.Power++;
            source.MaximumPower++;
        }

        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            UnitState striker = board.AbilitySource;
            int bonus = RomanAbilities.DamageBonus(striker);
            return target.ApplyDamage(PrimaryAmount + bonus, DamageType);
        }

        public bool CanOfferSelfMove(BoardState board, int appliedDamage)
        {
            if (!moveAfterDamage || appliedDamage <= 0) return false;
            UnitState striker = board.AbilitySource;
            if (!board.Units.Contains(striker) || striker.Power <= 0) return false;

            int destination = 1 - striker.Lane;
            if (destination < 0 || destination >= board.LaneTotal) return false;
            for (int slot = 0; slot < board.LaneCapacity; slot++)
                if (board.At(striker.IsPlayer, destination, slot) == null) return true;
            return false;
        }
    }
}
