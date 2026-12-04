using System;
using UnityEngine;

namespace Godwoven
{
    [Serializable]
    public sealed class CardModeDefinition
    {
        public string displayName;
        [TextArea(2, 6)] public string rulesText;
        public CardEffectKind effect;
        public NorseAbilityKind norseAbility;
        public RomanAbilityKind romanAbility;
        public CardTargetScope targetScope;
        public CardTargetClass targetClass;
        public string targetFaction;
        public string targetCardId;
        public string[] synergyPartnerIds;
        public bool moveAfterDamage;
        [Min(0)] public int minTargets;
        [Min(1)] public int maxTargets = 1;
        public bool targetsOtherAllies;
        public bool requiresDistinctTargets;
        public DamageType damageType;
        // Damage, Armor, or revival Power according to effect. Ward has no numeric amount.
        [Min(0)] public int amount;
        // ChainDamage: choose a different survivor after the first hit; skip if none remain.
        [Min(0)] public int secondaryAmount;
        // Damage: check current Power before the hit, then add bonusAmount to that same hit.
        // A zero threshold disables this conditional bonus.
        [Min(0)] public int bonusThreshold;
        [Min(0)] public int bonusAmount;
        public CardEffectDuration duration;
        public ResurrectionDestination destinationScope;
        // ResurrectThenWard restores min(amount, printed Power), resets maximum to printed
        // Power, and grants Ward after returning. The limit belongs to each physical copy.
        public bool resetStatusesOnRevival;
        public bool triggerOnPlayOnRevival;
        [Min(0)] public int resurrectionsPerCopy;

        public bool RelocatesAlly => effect == CardEffectKind.NorseKit && (norseAbility == NorseAbilityKind.LokiOffense || norseAbility == NorseAbilityKind.FreyjaOffense) || effect == CardEffectKind.MoveThenBoost || effect == CardEffectKind.MoveMortalThenBoost ||
            effect == CardEffectKind.MoveThenWard || effect == CardEffectKind.PullHumanThenBoost ||
            effect == CardEffectKind.PullMortalThenBoost || effect == CardEffectKind.MoveMortalThenHeal || effect == CardEffectKind.Sanctuary || effect == CardEffectKind.RescueWoundedMortal;

        public ICardAbility CreateAbility()
        {
            switch (effect)
            {
                case CardEffectKind.RomanKit: return RomanAbilities.Create(displayName, romanAbility);
                case CardEffectKind.SynergyStrike:
                    if (targetScope != CardTargetScope.SourceLaneEnemies || minTargets != 0 || maxTargets != 1 ||
                        targetClass != CardTargetClass.Any || duration != CardEffectDuration.Immediate)
                        throw new InvalidOperationException(displayName + ": expected one optional local enemy.");
                    return new SynergyStrikeAbility(displayName, damageType, amount, synergyPartnerIds, moveAfterDamage);
                case CardEffectKind.NorseKit: return NorseAbilities.Create(displayName,norseAbility);
                case CardEffectKind.Damage:
                case CardEffectKind.ChainDamage:
                    if (minTargets < 0 || minTargets > 1 || (effect == CardEffectKind.Damage && maxTargets != 1) || duration != CardEffectDuration.Immediate)
                        throw new InvalidOperationException(displayName + ": damage requires zero or one initial target and Immediate duration.");
                    return new DamageCardAbility(displayName, targetScope, damageType, amount, secondaryAmount,
                        maxTargets, requiresDistinctTargets, bonusThreshold, bonusAmount, minTargets);
                case CardEffectKind.GrantWard:
                case CardEffectKind.GrantArmor:
                case CardEffectKind.GrantArmorAndAnchor:
                    if (duration != (effect == CardEffectKind.GrantWard ? CardEffectDuration.UntilConsumed : CardEffectDuration.EndOfNextRound))
                        throw new InvalidOperationException(displayName + ": unsupported protection duration.");
                    return new ProtectionCardAbility(displayName, targetScope, effect == CardEffectKind.GrantWard,
                        amount, minTargets, maxTargets, requiresDistinctTargets, targetsOtherAllies, targetClass,
                        effect == CardEffectKind.GrantArmorAndAnchor,
                        string.IsNullOrEmpty(targetFaction) ? null : targetFaction);
                case CardEffectKind.WoundedOnlyDamage: return new WoundedOnlyDamageAbility(displayName,amount);
                case CardEffectKind.DamageThenHealHuman: return new DamageThenHealAbility(displayName,amount,secondaryAmount);
                case CardEffectKind.BoostHero: return new MortalSupportAbility(displayName,amount,false,false,CardTargetClass.Hero);
                case CardEffectKind.PullMortalThenBoost: return new GuidedMovementAbility(displayName, true, amount, pullMortals: true);
                case CardEffectKind.ClearFloodThenHeal: return new ClearFloodThenHealAbility(displayName, amount);
                case CardEffectKind.CleanseWardHero: return new CleanseWardHeroAbility(displayName);
                case CardEffectKind.ChallengeBoost: return new ChallengeBoostAbility(displayName,amount);
                case CardEffectKind.SacrificeThenBoost: return new SacrificeBoostAbility(displayName,amount);
                case CardEffectKind.RescueWoundedMortal: return new GuidedMovementAbility(displayName,false,amount,true);
                case CardEffectKind.WoundedDamage: return new WoundedDamageAbility(displayName);
                case CardEffectKind.Sanctuary: return new SanctuaryAbility(displayName);
                case CardEffectKind.PiercingForecast: return new ForecastDamageAbility(displayName);
                case CardEffectKind.HealingPaean: return new HealingPaeanAbility(displayName);
                case CardEffectKind.BanishThenDamage: return new BanishDamageAbility(displayName);
                case CardEffectKind.LocalRevival: return new ResurrectionCardAbility(displayName,3,false,true,true);
                case CardEffectKind.StripWardThenDamage: return new StripWardDamageAbility(displayName,damageType);
                case CardEffectKind.FloodDamage: return new FloodDamageAbility(displayName);
                case CardEffectKind.PiercingDamage: return new PiercingDamageAbility(displayName,amount);
                case CardEffectKind.WardThenSelfMove: return new WardSelfMoveAbility(displayName);
                case CardEffectKind.DisplaceThenDamage: return new DisplaceDamageAbility(displayName);
                case CardEffectKind.SwapThenWard: return new SwapWardAbility(displayName);
                case CardEffectKind.PullHumanThenBoost:
                    if (targetScope != CardTargetScope.AnyAlly || targetClass != CardTargetClass.Human || minTargets != 0 || maxTargets != 1) throw new InvalidOperationException(displayName + ": unsupported reinforcement.");
                    return new GuidedMovementAbility(displayName, true, amount);
                case CardEffectKind.MoveMortalThenHeal:
                    if (targetScope != CardTargetScope.SourceLaneAllies || targetClass != CardTargetClass.Mortal || !targetsOtherAllies || minTargets != 0 || maxTargets != 1) throw new InvalidOperationException(displayName + ": unsupported extraction.");
                    return new GuidedMovementAbility(displayName, false, amount);
                case CardEffectKind.SilenceThenDamage:
                    if (targetScope != CardTargetScope.SourceLaneEnemies || targetClass != CardTargetClass.Any || minTargets != 0 || maxTargets != 1 || duration != CardEffectDuration.EndOfNextRound) throw new InvalidOperationException(displayName + ": unsupported suppressing hit.");
                    return new SilenceDamageAbility(displayName, damageType, amount);
                case CardEffectKind.MoveThenWard:
                    if (targetScope != CardTargetScope.SourceLaneAllies || targetClass != CardTargetClass.Mortal || !targetsOtherAllies || minTargets != 0 || maxTargets < 1 || maxTargets > 2) throw new InvalidOperationException(displayName + ": unsupported rescue.");
                    return new MoveThenWardAbility(displayName, maxTargets);
                case CardEffectKind.FormationStrike:
                    if (targetScope != CardTargetScope.SourceLaneEnemies || minTargets != 0 || maxTargets != 1 || damageType != DamageType.Physical) throw new InvalidOperationException(displayName + ": unsupported formation strike.");
                    return new FormationStrikeAbility(displayName, amount, secondaryAmount);
                case CardEffectKind.LendArmor:
                    if (targetScope != CardTargetScope.SourceLaneAllies || targetClass != CardTargetClass.Mortal || !targetsOtherAllies || minTargets != 0 || maxTargets != 1 || duration != CardEffectDuration.EndOfNextRound) throw new InvalidOperationException(displayName + ": unsupported armor loan.");
                    return new LendArmorAbility(displayName, amount);
                case CardEffectKind.CleanseHealThenArmor:
                    if (targetScope != CardTargetScope.SourceLaneAllies || targetClass != CardTargetClass.Any || targetsOtherAllies || minTargets != 0 || maxTargets != 1 || duration != CardEffectDuration.EndOfNextRound) throw new InvalidOperationException(displayName + ": unsupported recovery protection.");
                    return new RecoveryArmorAbility(displayName, amount, secondaryAmount);
                case CardEffectKind.BoostGreekHumans:
                    if (targetScope != CardTargetScope.SourceLaneAllies || targetClass != CardTargetClass.Human || !targetsOtherAllies || minTargets != 0 || maxTargets != 2) throw new InvalidOperationException(displayName + ": unsupported formation rally.");
                    return new MortalSupportAbility(displayName, amount, false, true, CardTargetClass.Human, false, 2, "GREEK");
                case CardEffectKind.GrantWardAndAnchor:
                    if (targetScope != CardTargetScope.SourceLaneAllies || (targetClass != CardTargetClass.Human && targetClass != CardTargetClass.Mortal) || !targetsOtherAllies || minTargets != 0 || maxTargets != 1 || duration != CardEffectDuration.EndOfNextRound) throw new InvalidOperationException(displayName + ": unsupported standard guard.");
                    return new ProtectionCardAbility(displayName, targetScope, true, 0, 0, 1, true, true, targetClass, true);
                case CardEffectKind.GrantWaterResistance:
                    if (targetScope != CardTargetScope.SourceLaneAllies || minTargets != 0 || maxTargets != 2 || duration != CardEffectDuration.EndOfNextRound) throw new InvalidOperationException(displayName + ": unsupported Water protection policy.");
                    return new WaterProtectionAbility(displayName, amount);
                case CardEffectKind.MoveMortalThenBoost:
                    if (targetScope != CardTargetScope.SourceLaneAllies || targetClass != CardTargetClass.Mortal || !targetsOtherAllies || minTargets != 0 || maxTargets != 1) throw new InvalidOperationException(displayName + ": unsupported mortal movement policy.");
                    return new MoveThenBoostAbility(displayName, amount, CardTargetClass.Mortal);
                case CardEffectKind.SilenceMortal:
                    if (targetScope != CardTargetScope.SourceLaneEnemies || targetClass != CardTargetClass.Mortal || minTargets != 0 || maxTargets != 1) throw new InvalidOperationException(displayName + ": unsupported Silence targeting.");
                    return new SilenceMortalAbility(displayName);
                case CardEffectKind.BoostHuman:
                case CardEffectKind.HealHuman:
                    if (targetScope != CardTargetScope.SourceLaneAllies || targetClass != CardTargetClass.Human || minTargets != 0 || maxTargets != 1 || duration != CardEffectDuration.Immediate)
                        throw new InvalidOperationException(displayName + ": unsupported Human support policy.");
                    return new MortalSupportAbility(displayName, amount, false, targetsOtherAllies, CardTargetClass.Human,
                        effect == CardEffectKind.HealHuman, requiredCardId: targetCardId);
                case CardEffectKind.BoostMortal:
                case CardEffectKind.CleanseThenHealMortal:
                    if (targetScope != CardTargetScope.SourceLaneAllies || targetClass != CardTargetClass.Mortal || minTargets != 0 || maxTargets != 1 || duration != CardEffectDuration.Immediate)
                        throw new InvalidOperationException(displayName + ": unsupported mortal support policy.");
                    return new MortalSupportAbility(displayName, amount, effect == CardEffectKind.CleanseThenHealMortal, targetsOtherAllies);
                case CardEffectKind.DamageThenSelfMove:
                    if (targetScope != CardTargetScope.SourceLaneEnemies || minTargets != 0 || maxTargets != 1 || duration != CardEffectDuration.Immediate)
                        throw new InvalidOperationException(displayName + ": unsupported retreating-shot policy.");
                    return new DamageThenSelfMoveAbility(displayName, damageType, amount);
                case CardEffectKind.MoveThenBoost:
                    if (targetScope != CardTargetScope.SourceLaneAllies || targetClass != CardTargetClass.Human || !targetsOtherAllies || minTargets != 0 || maxTargets != 1 || duration != CardEffectDuration.Immediate)
                        throw new InvalidOperationException(displayName + ": unsupported movement policy.");
                    return new MoveThenBoostAbility(displayName, amount);
                case CardEffectKind.ResurrectThenWard:
                    if (targetScope != CardTargetScope.OwnerFallenHumanOrHero || minTargets != 1 || maxTargets != 1 ||
                        destinationScope != ResurrectionDestination.AnyFriendlyLane || !resetStatusesOnRevival ||
                        triggerOnPlayOnRevival || resurrectionsPerCopy != 1 || duration != CardEffectDuration.UntilConsumed)
                        throw new InvalidOperationException(displayName + ": unsupported revival policy.");
                    return new ResurrectionCardAbility(displayName, amount);
                default: throw new InvalidOperationException("Unimplemented card effect: " + effect);
            }
        }
    }

    [CreateAssetMenu(menuName = "Godwoven/Card definition")]
    public sealed class CardDefinition : ScriptableObject
    {
        public string cardId = "GR15";
        public string displayName = "ZEUS";
        public string subtitle = "LORD OF THE SKY";
        public string faction = "GREEK";
        public string tier = "LEGENDARY GOD";
        public string classTag = "God";
        public CardCategory Category => CardCategories.FromClass(classTag);
        public Sprite artwork;
        [Tooltip("Normalized portrait region, excluding any frame baked into the source image. Does not modify the image.")]
        public Rect artworkCrop = new Rect(0, 0, 1, 1);
        [Header("Presentation (independent of combat rules)")]
        [Min(1)] public int cardLevel = 1;
        public CardBorderStyle borderStyle;
        public CardMotionProfile motionProfile;
        [Min(0)] public int energyCost = 9;
        [Min(1)] public int basePower = 9;
        public bool lightningImmune = true;
        [Min(0)] public int lightningResistance;
        [Min(0)] public int waterResistance;
        public bool waterImmune;
        [Min(0)] public int arcaneResistance;
        public CardPassiveKind passiveKind;
        [Min(0)] public int armor;
        [TextArea(1, 3)] public string passiveText = "Lightning Immunity";
        [TextArea(3, 8)] public string abilityText = "Choose one mode on play. Thunderbolt: Deal 4 Lightning damage to one enemy in this lane, then 2 to a different enemy remaining there. Stormguard: Give Ward to up to two other allies in this lane.";
        public CardModeDefinition offense = new CardModeDefinition
        {
            displayName = "Thunderbolt",
            rulesText = "Deal 4 Lightning damage to one enemy in Zeus's lane. Then, if another enemy remains in that lane, deal 2 Lightning damage to a different enemy there.",
            effect = CardEffectKind.ChainDamage, targetScope = CardTargetScope.SourceLaneEnemies,
            minTargets = 1, maxTargets = 2, requiresDistinctTargets = true,
            damageType = DamageType.Lightning, amount = 4, secondaryAmount = 2
        };
        public CardModeDefinition support = new CardModeDefinition
        {
            displayName = "Stormguard",
            rulesText = "Give Ward to up to two other allies in Zeus's lane.",
            effect = CardEffectKind.GrantWard, targetScope = CardTargetScope.SourceLaneAllies,
            minTargets = 0, maxTargets = 2, targetsOtherAllies = true,
            requiresDistinctTargets = true, duration = CardEffectDuration.UntilConsumed
        };

        public CardModeDefinition GetMode(PlayMode mode)
        {
            switch (mode)
            {
                case PlayMode.Offense: return offense;
                case PlayMode.Support: return support;
                default: throw new ArgumentOutOfRangeException(nameof(mode));
            }
        }

        // Snapshot mutable authoring assets once per session; gameplay never edits the assets.
        public CardRules CreateRules()
        {
            if (offense == null || support == null) throw new InvalidOperationException(displayName + " needs both play modes.");
            return new CardRules(cardId, displayName, faction, classTag, energyCost, basePower,
                offense.CreateAbility(), support.CreateAbility(), lightningImmune, lightningResistance, Mathf.Max(1, cardLevel), waterResistance, passiveKind, armor, waterImmune, arcaneResistance);
        }

        // Compatibility with the original Zeus controller. Structured mode data owns values.
        public int primaryDamage { get { return offense.amount; } }
        public int secondaryDamage { get { return offense.secondaryAmount; } }
    }
}
