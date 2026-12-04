using System;
using System.Collections.Generic;

namespace Godwoven
{
    // Stable serialized values. Rules and abilities have no dependency on Unity or UI.
    public enum CardEffectKind { Damage, ChainDamage, GrantWard, GrantArmor, ResurrectThenWard, GrantArmorAndAnchor, MoveThenBoost, DamageThenSelfMove, BoostMortal, CleanseThenHealMortal, BoostHuman, HealHuman, SilenceMortal, MoveMortalThenBoost, GrantWaterResistance, BoostGreekHumans, GrantWardAndAnchor, CleanseHealThenArmor, FormationStrike, LendArmor, SilenceThenDamage, MoveThenWard, PullHumanThenBoost, MoveMortalThenHeal, DisplaceThenDamage, SwapThenWard, PiercingDamage, WardThenSelfMove, FloodDamage, StripWardThenDamage, BanishThenDamage, LocalRevival, PiercingForecast, HealingPaean, WoundedDamage, Sanctuary, SacrificeThenBoost, RescueWoundedMortal, ChallengeBoost, WoundedOnlyDamage, DamageThenHealHuman, BoostHero, CleanseWardHero, PullMortalThenBoost, ClearFloodThenHeal, NorseKit, SynergyStrike, RomanKit }
    public enum CardTargetScope { SourceLaneEnemies, SourceLaneAllies, OwnerFallenHumanOrHero, AnyEnemy, AnyAlly }
    public enum ResurrectionDestination { None, AnyFriendlyLane }
    public enum CardPassiveKind { None, MusteredHost, Skald, Berserker, Jarl, Sigmund, Hervor, Freyja }
    public enum CardTargetClass { Any, Human, Mortal, Hero }
    public enum CardEffectDuration { Immediate, UntilConsumed, EndOfNextRound }

    /// <summary>Immutable, reusable behavior. A new mechanic implements this contract;
    /// numeric balance and targeting changes only require editing a CardDefinition.</summary>
    public interface ICardAbility
    {
        string Name { get; }
        BattlePhase Phase { get; }
        int MinTargets { get; }
        int MaxTargets { get; }
        bool DistinctTargets { get; }
        DamageType DamageType { get; }
        bool CanPlay(BoardState board, int lane);
        bool CanTarget(UnitState source, UnitState target);
        int Resolve(BoardState board, UnitState target, int targetIndex);
    }

    public interface IAbilitySequence { System.Collections.Generic.IReadOnlyList<ICardAbility> Stages { get; } }
    public interface ITargetCompletionAbility { void CompleteTargets(BoardState board); }
    public interface IDeploymentAbility { void OnDeployed(BoardState board, UnitState source); }
    public interface IStrikeSourceAbility { int StrikeSourceId(BoardState board); }
    public interface ISelfMovementAbility
    {
        bool CanOfferSelfMove(BoardState board, int appliedDamage);
    }

    public interface IBoardTargetingAbility
    {
        bool CanTarget(BoardState board, UnitState target);
        bool CanFinish(BoardState board);
    }

    public abstract class TargetedCardAbility : ICardAbility
    {
        public string Name { get; }
        public abstract BattlePhase Phase { get; }
        public int MinTargets { get; }
        public int MaxTargets { get; }
        public bool DistinctTargets { get; }
        public virtual DamageType DamageType => DamageType.Physical;
        protected CardTargetScope Scope { get; }
        protected bool OtherAllies { get; }
        protected CardTargetClass TargetClass { get; }
        protected string RequiredFaction { get; }

        protected TargetedCardAbility(string name, CardTargetScope scope, int min, int max, bool distinct, bool other, CardTargetClass targetClass = CardTargetClass.Any, string requiredFaction = null)
        {
            if (min < 0 || max < 1 || min > max) throw new ArgumentException("Invalid ability target limits.");
            Name = name; Scope = scope; MinTargets = min; MaxTargets = max;
            DistinctTargets = distinct; OtherAllies = other; TargetClass = targetClass; RequiredFaction = requiredFaction;
        }

        public virtual bool CanPlay(BoardState board, int lane)
        {
            if (MinTargets == 0) return true;
            var source = new UnitState { IsPlayer = board.ActingPlayer, Lane = lane, Id = -1 };
            // Only the first target is required for a chain; later targets can disappear.
            return board.Units.Exists(unit => CanTarget(source, unit));
        }

        public virtual bool CanTarget(UnitState source, UnitState target)
        {
            if (source == null || target == null || target.Power <= 0) return false;
            if (TargetClass == CardTargetClass.Hero && target.ClassTag != "Hero") return false;
            if (TargetClass == CardTargetClass.Human && target.ClassTag != "Human") return false;
            if (TargetClass == CardTargetClass.Mortal && target.ClassTag != "Human" && target.ClassTag != "Hero") return false;
            if (RequiredFaction != null && !string.Equals(target.Faction, RequiredFaction, StringComparison.OrdinalIgnoreCase)) return false;
            bool ally = target.IsPlayer == source.IsPlayer;
            if (ally && OtherAllies && target.Id == source.Id) return false;
            switch (Scope)
            {
                case CardTargetScope.SourceLaneEnemies: return !ally && target.Lane == source.Lane;
                case CardTargetScope.SourceLaneAllies: return ally && target.Lane == source.Lane;
                case CardTargetScope.AnyEnemy: return !ally;
                case CardTargetScope.AnyAlly: return ally;
                default: return false;
            }
        }

        public abstract int Resolve(BoardState board, UnitState target, int targetIndex);
    }

    public class DamageCardAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.PrimaryTarget;
        public override DamageType DamageType { get; }
        private readonly int amount, secondary, threshold, bonus;
        public int PrimaryAmount => amount;
        public int SecondaryAmount => secondary;

        public DamageCardAbility(string name, CardTargetScope scope, DamageType type, int amount,
            int secondary = 0, int maxTargets = 1, bool distinct = false, int threshold = 0, int bonus = 0, int minTargets = 1)
            : base(name, scope, minTargets, maxTargets, distinct, false)
        {
            if (amount < 0 || secondary < 0 || threshold < 0 || bonus < 0 || !Enum.IsDefined(typeof(DamageType), type))
                throw new ArgumentException("Invalid damage values.");
            if (scope != CardTargetScope.SourceLaneEnemies && scope != CardTargetScope.AnyEnemy)
                throw new ArgumentException("Damage needs an enemy target scope.");
            DamageType = type; this.amount = amount; this.secondary = secondary; this.threshold = threshold; this.bonus = bonus;
        }

        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            int value = targetIndex == 0 ? amount : secondary;
            if (targetIndex == 0 && threshold > 0 && target.Power >= threshold) value += bonus;
            return target.ApplyDamage(value, DamageType);
        }
    }

    public sealed class ProtectionCardAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.SupportTarget;
        private readonly bool grantsWard;
        private readonly int armor;
        private readonly bool anchor;

        public ProtectionCardAbility(string name, CardTargetScope scope, bool ward, int armor,
            int min = 0, int max = 2, bool distinct = true, bool other = true,
            CardTargetClass targetClass = CardTargetClass.Any, bool anchor = false, string requiredFaction = null)
            : base(name, scope, min, max, distinct, other, targetClass, requiredFaction)
        {
            if (armor < 0 || (scope != CardTargetScope.SourceLaneAllies && scope != CardTargetScope.AnyAlly))
                throw new ArgumentException("Invalid protection values or target scope.");
            grantsWard = ward; this.armor = armor; this.anchor = anchor;
        }

        public override bool CanPlay(BoardState board, int lane)
        {
            var source = new UnitState { IsPlayer = board.ActingPlayer, Lane = lane, Id = -1 };
            int available = board.Units.FindAll(unit => CanTarget(source, unit)).Count + (OtherAllies ? 0 : 1);
            return MinTargets == 0 || (DistinctTargets ? available >= MinTargets : available > 0);
        }

        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            if (grantsWard) target.Ward = true;
            if (armor > 0 || anchor) target.Protection.Add(armor, anchor, board.Round + 1);
            return 0;
        }
    }

    public class ResurrectionCardAbility : TargetedCardAbility
    {
        public override BattlePhase Phase => BattlePhase.ResurrectionTarget;
        private readonly int power;
        private readonly bool ward;
        public bool LocalLaneOnly { get; }
        private readonly string eligibleClass, eligibleFaction;
        public bool Accepts(UnitState unit)=>unit!=null&&(eligibleClass==null||unit.ClassTag==eligibleClass)&&(eligibleFaction==null||string.Equals(unit.Faction,eligibleFaction,StringComparison.OrdinalIgnoreCase));
        public ResurrectionCardAbility(string name, int power, bool ward = true, bool local = false, bool optional = false, string eligibleClass = null, string eligibleFaction = null, int maxTargets = 1)
            : base(name, CardTargetScope.OwnerFallenHumanOrHero, optional ? 0 : 1, maxTargets, true, false)
        {
            if (power < 1) throw new ArgumentOutOfRangeException(nameof(power));
            this.power = power; this.ward = ward; LocalLaneOnly = local;this.eligibleClass=eligibleClass;this.eligibleFaction=eligibleFaction;
        }

        public override bool CanPlay(BoardState board, int lane)
        {
            return MinTargets == 0 || (board.Fallen.Exists(board.IsEligibleFallen) && board.EmptyFriendlySpaceCount() >= 2);
        }

        public override int Resolve(BoardState board, UnitState target, int targetIndex)
        {
            int printed = target.PrintedPower > 0 ? target.PrintedPower : target.MaximumPower;
            target.MaximumPower = printed; target.Power = Math.Min(power, printed);
            target.Ward = ward; target.ClearArmorSuspension(); target.Armor = target.PrintedArmor; target.Protection.Clear(); target.Cleanse(); target.HasBeenResurrected = true;
            return 0;
        }
    }

    public sealed class CardRules
    {
        public string Id { get; }
        public string Name { get; }
        public string Faction { get; }
        public string ClassTag { get; }
        public int Cost { get; }
        public int Power { get; }
        public int Level { get; }
        public bool LightningImmune { get; }
        public int LightningResistance { get; }
        public int WaterResistance { get; }
        public bool WaterImmune { get; }
        public int ArcaneResistance {get;}
        public CardPassiveKind PassiveKind { get; }
        public int Armor { get; }
        public ICardAbility Offense { get; }
        public ICardAbility Defense { get; }

        public CardRules(string id, string name, string faction, string classTag, int cost, int power,
            ICardAbility offense, ICardAbility defense, bool immune = false, int resistance = 0, int level = 1, int waterResistance = 0, CardPassiveKind passiveKind = CardPassiveKind.None, int armor = 0, bool waterImmune = false, int arcaneResistance = 0)
        {
            if (string.IsNullOrWhiteSpace(id) || cost < 0 || power < 1 || resistance < 0 || level < 1 || waterResistance < 0 || armor < 0 || arcaneResistance < 0)
                throw new ArgumentException("Invalid card identity, stats or level.");
            Id = id; Name = name; Faction = faction; ClassTag = classTag; Cost = cost; Power = power; Level = level;
            Offense = offense ?? throw new ArgumentNullException(nameof(offense));
            Defense = defense ?? throw new ArgumentNullException(nameof(defense));
            LightningImmune = immune; LightningResistance = resistance; WaterResistance = waterResistance; PassiveKind = passiveKind; Armor = armor; WaterImmune = waterImmune;ArcaneResistance=arcaneResistance;
        }

        public ICardAbility Ability(PlayMode mode)
        {
            if (mode == PlayMode.Offense) return Offense;
            if (mode == PlayMode.Support) return Defense;
            throw new ArgumentOutOfRangeException(nameof(mode));
        }
    }

    // Standalone rules-test fixture only. Live matches load CardDefinition assets instead.
    public static class PracticeCardRules
    {
        public static IEnumerable<CardRules> Create(int cost = 9, int power = 9, int primary = 4, int secondary = 2, bool immune = true)
        {
            yield return new CardRules("GR15", "ZEUS", "GREEK", "God", cost, power,
                new DamageCardAbility("Thunderbolt", CardTargetScope.SourceLaneEnemies, DamageType.Lightning, primary, secondary, 2, true),
                new ProtectionCardAbility("Stormguard", CardTargetScope.SourceLaneAllies, true, 0), immune);
            yield return new CardRules("RO15", "JUPITER", "ROMAN", "God", 9, 9,
                new DamageCardAbility("Skybolt", CardTargetScope.SourceLaneEnemies, DamageType.Lightning, 3),
                new ProtectionCardAbility("Aegis", CardTargetScope.SourceLaneAllies, true, 0), false, 2);
            yield return new CardRules("NO16", "THOR", "NORSE", "God", 9, 9,
                new DamageCardAbility("Mjolnir's Strike", CardTargetScope.SourceLaneEnemies, DamageType.Lightning, 4, threshold: 8, bonus: 2),
                new ProtectionCardAbility("Protection", CardTargetScope.SourceLaneAllies, false, 1), false, 2);
            yield return new CardRules("EG17", "ISIS", "EGYPTIAN", "God", 8, 8,
                new DamageCardAbility("Reweave the Living", CardTargetScope.SourceLaneEnemies, DamageType.Arcane, 3),
                new ResurrectionCardAbility("Protective Magic", 3));
        }
    }
}
