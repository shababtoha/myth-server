namespace Godwoven.Server.Rules;

/// <summary>
/// A small legal deck built with the client's ability classes, including Aeneas's Escort.
/// Both seats receive the same definitions. Authored Unity card assets can replace this
/// catalog later; the match actor only needs <see cref="Godwoven.CardRules"/>.
/// </summary>
public static class StarterCatalog
{
    public const string Id = "starter-roman-v1";

    public static List<Godwoven.CardRules> Create() => new()
    {
        Mortal("RM01", "Legionary", 1, 3, 1),
        Mortal("RM02", "Velites", 1, 2, 1),
        Mortal("RM03", "Standard Bearer", 1, 2, 1),
        new Godwoven.CardRules(
            "RO10", "Aeneas", "ROMAN", "Hero", 2, 4,
            Godwoven.RomanAbilities.Create("Escort", Godwoven.RomanAbilityKind.AeneasOffense),
            Godwoven.RomanAbilities.Create("Pious Guard", Godwoven.RomanAbilityKind.AeneasDefense)),
        new Godwoven.CardRules(
            "RH11", "Horatius", "ROMAN", "Hero", 1, 3,
            new Godwoven.DamageCardAbility("Pilum", Godwoven.CardTargetScope.SourceLaneEnemies, Godwoven.DamageType.Physical, 2),
            new Godwoven.ProtectionCardAbility("Bridge", Godwoven.CardTargetScope.SourceLaneAllies, true, 1))
    };

    static Godwoven.CardRules Mortal(string id, string name, int energy, int power, int strike) =>
        new(id, name, "ROMAN", "Human", energy, power,
            new Godwoven.DamageCardAbility("Strike", Godwoven.CardTargetScope.SourceLaneEnemies, Godwoven.DamageType.Physical, strike, minTargets: 0),
            new Godwoven.ProtectionCardAbility("Guard", Godwoven.CardTargetScope.SourceLaneAllies, true, 0));
}
