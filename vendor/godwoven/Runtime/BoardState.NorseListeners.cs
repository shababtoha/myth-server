using System;
namespace Godwoven
{
    public sealed partial class BoardState
    {
        private void ResolveDefeatListeners(DefeatRecord death)
        {
            if(!string.Equals(death.Faction,"NORSE",StringComparison.OrdinalIgnoreCase))return;
            foreach(var source in Units)
            {
                if(source.Id==death.UnitId||source.Power<=0||source.IsSilenced||source.IsPlayer!=death.OwnerIsPlayer||source.Lane!=death.Lane||source.NorseDeathLastRound==Round||source.NorseDeathPowerGained>=2)continue;
                bool eligible=source.PassiveKind==CardPassiveKind.Jarl&&death.ClassTag=="Human" || source.PassiveKind==CardPassiveKind.Freyja&&(death.ClassTag=="Human"||death.ClassTag=="Hero");
                if(!eligible)continue;
                source.NorseDeathLastRound=Round;source.NorseDeathPowerGained++;source.Power++;source.MaximumPower++;
            }
        }
    }
}
