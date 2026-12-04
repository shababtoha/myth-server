using System;
using System.Collections.Generic;

namespace Godwoven
{
    // Preserve the original values 0-4: the current controller indexes its phase labels with them.
    public enum BattlePhase { Ready, PlaceZeus, PrimaryTarget, SecondaryTarget, Complete, SupportTarget, ResurrectionTarget, SelfMoveChoice, FloodMarkTargets, BanishTarget, ForecastChoice, DeathChoiceTargets, MortalHandChoice }
    public enum DamageType { Physical, Lightning, Water, Fire, Arcane }
    public enum PlayMode { Offense, Support }

    public sealed class CardInHandState
    {
        public string CardId { get; private set; }
        public string Name { get; private set; }
        public string Faction { get; private set; }
        public int Cost { get; private set; }
        public int PrintedPower { get; private set; }
        public bool LightningImmune { get; private set; }
        public int LightningResistance { get; private set; }
        public string ClassTag { get; private set; }
        public CardRules Rules { get; private set; }
        public int Level => Rules.Level;

        internal CardInHandState(CardRules rules)
            : this(rules.Id, rules.Name, rules.Faction, rules.Cost, rules.Power, rules.ClassTag,
                rules.LightningImmune, rules.LightningResistance) { Rules = rules; }

        internal CardInHandState(string id, string name, string faction, int cost, int power,
            string classTag, bool lightningImmune = false, int lightningResistance = 0)
        {
            CardId = id; Name = name; Faction = faction; Cost = cost; PrintedPower = power;
            ClassTag = classTag; LightningImmune = lightningImmune; LightningResistance = lightningResistance;
        }

        internal CardInHandState Copy()
        {
            return new CardInHandState(Rules);
        }
    }

    public sealed class UnitState
    {
        public int Id;
        public string CardId;
        public string Name;
        public string Faction;
        public string ClassTag;
        public bool IsPlayer;
        public int Lane;
        public int Slot;
        public int Power;
        public int MaximumPower;
        public int PrintedPower;
        public int PrintedArmor;
        public int PrintedArmorSuspendedThroughRound { get; private set; }
        public void SuspendPrintedArmor(int throughRound) { PrintedArmorSuspendedThroughRound = Math.Max(PrintedArmorSuspendedThroughRound, throughRound); }
        public void ClearArmorSuspension() { PrintedArmorSuspendedThroughRound = 0; }
        public int LinkedSourceId = -1;
        public int Level = 1;
        public bool HasBeenResurrected;
        public CardPassiveKind PassiveKind;
        public int MusteredPowerGained;
        public int NorseDeathLastRound = -1;
        public int NorseDeathPowerGained;
        public bool BloodOathArmed, HervorLastDeedSpent;
        public bool SigmundSurvivalSpent;
        public bool BerserkerLastDeedSpent;
        public bool SkaldEntrySpent;
        public bool SkaldLastDeedSpent;
        public bool LightningImmune;
        public int LightningResistance;
        public int WaterResistance;
        public int ArcaneResistance;
        public bool WaterImmune;
        public int EffectiveWaterResistance => IsSilenced ? 0 : Math.Max(WaterResistance, Protection.WaterResistance);
        public bool Ward;
        public readonly TimedProtection Protection = new TimedProtection();
        private int printedArmor;
        public int SilenceThroughRound { get; private set; }
        public bool IsSilenced => SilenceThroughRound > 0;
        public bool PhysicalImmune;
        public int Armor { get => IsSilenced ? 0 : Math.Max(PrintedArmorSuspendedThroughRound > 0 ? 0 : printedArmor, Protection.Armor); set => printedArmor = Math.Max(0, value); }
        public bool Anchor => !IsSilenced && Protection.Anchor;
        public void Silence(int throughRound) { if (throughRound < 1) throw new ArgumentOutOfRangeException(nameof(throughRound)); SilenceThroughRound = Math.Max(SilenceThroughRound, throughRound); }
        public void Cleanse() { SilenceThroughRound = 0; }
        public void EndRound(int round)
        {
            Protection.ExpireAfter(round);
            if (PrintedArmorSuspendedThroughRound <= round) ClearArmorSuspension();
            if (SilenceThroughRound <= round) Cleanse();
        }
        // Legacy view hint retained for the Zeus-only sandbox presentation.
        public bool IsZeus;

        public int ApplyDamage(int amount, DamageType type, bool ignoreArmor = false)
        {
            if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
            if (!Enum.IsDefined(typeof(DamageType), type)) throw new ArgumentOutOfRangeException(nameof(type));
            if (Power <= 0) return 0;
            int remaining = amount;
            if (type == DamageType.Physical) remaining = PhysicalImmune && !IsSilenced ? 0 : Math.Max(0, remaining - (ignoreArmor ? 0 : Armor));
            if (type == DamageType.Lightning)
            {
                if (LightningImmune && !IsSilenced) remaining = 0;
                else remaining = Math.Max(0, remaining - (IsSilenced ? 0 : Math.Max(0, LightningResistance)));
            }
            if (type == DamageType.Water) remaining = WaterImmune && !IsSilenced ? 0 : Math.Max(0, remaining - EffectiveWaterResistance);
            if(type==DamageType.Arcane)remaining=Math.Max(0,remaining-(IsSilenced?0:ArcaneResistance));
            if (remaining > 0 && Ward)
            {
                Ward = false;
                return 0;
            }
            if(remaining>=Power&&remaining>0&&PassiveKind==CardPassiveKind.Sigmund&&!IsSilenced&&!SigmundSurvivalSpent)
            {SigmundSurvivalSpent=true;remaining=Power-1;}
            int applied = Math.Min(Power, remaining);
            Power -= applied;
            return applied;
        }
    }

    // Plain deterministic rules state; it has no Unity dependencies. The old Zeus-only API is
    // retained as a wrapper around GR15 Offense. Under the two-lane rules Zeus now targets only
    // enemies in his own lane (the earlier three-lane sandbox allowed global primary targets).
    public sealed partial class BoardState
    {
        public const int LaneCount = 2;
        public const int SlotsPerSide = 4;
        public int LaneTotal { get; private set; }
        public int LaneCapacity { get; private set; }
        public readonly List<UnitState> Units = new List<UnitState>();
        public readonly List<CardInHandState> Hand = new List<CardInHandState>();
        public readonly List<CardInHandState> OpponentHand = new List<CardInHandState>();
        public bool IsMirroredPractice { get; private set; }
        public bool ActingPlayer { get; private set; } = true;
        public bool OpponentResponsePending { get; private set; }
        public int OpponentEnergy { get; private set; }
        public int CompletedPlays { get; private set; }
        public bool LastPlayedIsPlayer { get; private set; } = true;
        private List<CardInHandState> ActingHand => ActingPlayer ? Hand : OpponentHand;
        private int ActingEnergy { get => ActingPlayer ? Energy : OpponentEnergy; set { if (ActingPlayer) Energy = value; else OpponentEnergy = value; } }
        public readonly List<UnitState> Fallen = new List<UnitState>();

        public BattlePhase Phase { get; private set; }
        public int Energy { get; private set; }
        public int Round { get; private set; } = 1;
        public bool UsesRoundEnergy { get; private set; }
        // Mirrored matches: each side plays one card per round, then the round closes.
        // Energy is 5 plus up to 2 unspent, granted once when the round opens, not after each card.
        // The v0.2 rulebook instead lets a round continue until both pass, and it swaps who starts.
        // The owner replaced that action economy with one card each. The same seat opens every round.
        // Until a coin toss assigns it, that seat is the player. The toss winner opens instead.
        bool playerActedThisRound, opponentActedThisRound;
        public bool PlayerHasActedThisRound => playerActedThisRound;
        public bool BothSidesHaveActed => IsMirroredPractice && playerActedThisRound && opponentActedThisRound;
        public bool CanAdvanceRound => !OpeningLocked && !OpponentResponsePending && ActingPlayer && UsesRoundEnergy && Round <= PracticeRoundLimit && !PracticeEnded && (Phase == BattlePhase.Ready || Phase == BattlePhase.Complete);
        public string Message { get; private set; }
        public int PrimaryTargetLane { get; private set; } = -1;
        public int PrimaryTargetId { get; private set; } = -1;
        public bool ZeusInHand { get { return Hand.Exists(card => card.CardId == "GR15"); } }
        public int EnergyCost { get { CardInHandState card = SelectedCard; return card != null ? card.Cost : defaultZeusCost; } }
        public int ZeusPower { get { return defaultZeusPower; } }
        public int PrimaryDamage { get { return defaultPrimaryDamage; } }
        public int SecondaryDamage { get { return defaultSecondaryDamage; } }
        public bool ZeusLightningImmune { get { return defaultZeusImmune; } }
        public string SelectedCardId { get; private set; }
        public PlayMode? SelectedMode { get; private set; }
        public int SupportTargetsChosen { get; private set; }
        public string LastPlayedCardId { get; private set; }
        public PlayMode? LastPlayedMode { get; private set; }
        public int LastPlayedCost { get; private set; }
        public CardInHandState SelectedCard { get { return ActingHand.Find(card => card.CardId == SelectedCardId); } }

        private readonly int defaultZeusCost, defaultZeusPower, defaultPrimaryDamage, defaultSecondaryDamage;
        private readonly bool defaultZeusImmune;
        private int nextUnitId;
        private readonly List<CardRules> cardPool = new List<CardRules>();
        private readonly List<CardRules> opponentCardPool = new List<CardRules>();
        private readonly int openingHandSize;
        private readonly Random openingRandom;
        private ICardAbility activeAbility;
        private IAbilitySequence activeSequence;
        private int sequenceIndex;
        private UnitState lastKnownAbilitySource;
        private int activeSourceId = -1;
        public System.Collections.Generic.IReadOnlyList<int> AbilityTargets => supportedIds.AsReadOnly();
        public int TargetLimit => activeAbility != null ? activeAbility.MaxTargets : 0;
        public UnitState PendingSelfMoveUnit => Phase == BattlePhase.SelfMoveChoice ? LastPlayedUnit : null;
        public bool CanFinishSupport => Phase == BattlePhase.SupportTarget && CanFinishAbility;
        public bool CanFinishAbility => activeAbility != null &&
            (Phase == BattlePhase.BanishTarget || Phase == BattlePhase.ResurrectionTarget || Phase == BattlePhase.SupportTarget || Phase == BattlePhase.PrimaryTarget || Phase == BattlePhase.SecondaryTarget) &&
            (Phase == BattlePhase.SupportTarget ? supportedIds.Count >= activeAbility.MinTargets : activeAbility.MinTargets == 0) &&
            (!(activeAbility is IBoardTargetingAbility contextual) || contextual.CanFinish(this));

        public BoardState(int cost = 9, int power = 9, int primary = 4, int secondary = 2, bool immune = true,
            int laneCount = LaneCount, int slotsPerSide = SlotsPerSide)
        {
            if (cost < 0 || power <= 0 || primary < 0 || secondary < 0) throw new ArgumentOutOfRangeException("Card stats must be non-negative and Power must be positive.");
            if (laneCount < 1 || slotsPerSide < 1) throw new ArgumentOutOfRangeException("Board dimensions must be positive.");
            LaneTotal = laneCount; LaneCapacity = slotsPerSide;
            defaultZeusCost = cost; defaultZeusPower = power; defaultPrimaryDamage = primary;
            defaultSecondaryDamage = secondary; defaultZeusImmune = immune;
            cardPool.AddRange(PracticeCardRules.Create(cost, power, primary, secondary, immune));
            Reset();
        }

        public BoardState(IEnumerable<CardRules> cards, int laneCount = LaneCount, int slotsPerSide = SlotsPerSide, bool useRoundEnergy = false, bool mirroredPractice = false, IEnumerable<CardRules> opponentCards = null, int openingHandSize = 0, int? openingSeed = null)
        {
            if (cards == null) throw new ArgumentNullException(nameof(cards));
            UsesRoundEnergy = useRoundEnergy; IsMirroredPractice = mirroredPractice;
            if (laneCount < 1 || slotsPerSide < 1) throw new ArgumentOutOfRangeException("Board dimensions must be positive.");
            var ids = new HashSet<string>();
            foreach (CardRules card in cards)
            {
                if (card == null || !ids.Add(card.Id)) throw new ArgumentException("Practice pool requires unique card IDs.");
                cardPool.Add(card);
            }
            if(opponentCards==null)opponentCardPool.AddRange(cardPool);
            else {var opponentIds=new HashSet<string>();foreach(var card in opponentCards){if(card==null||!opponentIds.Add(card.Id))throw new ArgumentException("Opponent pool requires unique card IDs.");opponentCardPool.Add(card);}}
            if(openingHandSize<0||openingHandSize>cardPool.Count||(mirroredPractice&&openingHandSize>opponentCardPool.Count))throw new ArgumentOutOfRangeException(nameof(openingHandSize));
            this.openingHandSize=openingHandSize;openingRandom=new Random(openingSeed??Guid.NewGuid().GetHashCode());
            LaneTotal = laneCount; LaneCapacity = slotsPerSide;
            CardRules zeus = cardPool.Find(card => card.Id == "GR15");
            defaultZeusCost = zeus != null ? zeus.Cost : 9; defaultZeusPower = zeus != null ? zeus.Power : 9;
            defaultZeusImmune = zeus != null && zeus.LightningImmune;
            var damage = zeus != null ? zeus.Offense as DamageCardAbility : null;
            defaultPrimaryDamage = damage != null ? damage.PrimaryAmount : 0;
            defaultSecondaryDamage = damage != null ? damage.SecondaryAmount : 0;
            Reset();
        }

        public void Reset()
        {
            ClearDeathResolution();
            defeats.Clear();
            ClearMortalDraw();
            WardPool.Clear();
            Units.Clear(); Fallen.Clear(); Hand.Clear(); OpponentHand.Clear();
            ActingPlayer = true; OpponentResponsePending = false; CompletedPlays = 0; LastPlayedIsPlayer = true;
            PlayerDeck.Clear(); OpponentDeck.Clear(); forecast = null; afterForecast = null;
            ClearMatchFlow();
            Banished.Clear(); banishesChosen = 0;
            nextUnitId = 100; PracticeEnded = false; Floods.Clear();FloodTicks.Clear();
            Round = 1;
            Energy = UsesRoundEnergy ? 5 : 10;
            OpponentEnergy = Energy;
            playerActedThisRound = opponentActedThisRound = false;
            DealOpeningHand(cardPool, Hand, PlayerDeck);
            if (IsMirroredPractice) DealOpeningHand(opponentCardPool, OpponentHand, OpponentDeck);
            SelectedCardId = null; SelectedMode = null; ResolvedCardId = null; ResolvedMode = null;
            LastPlayedCardId = null; LastPlayedMode = null; LastPlayedCost = 0;
            SupportTargetsChosen = 0; supportedIds.Clear();
            activeAbility = null; activeSequence = null; sequenceIndex = 0; lastKnownAbilitySource = null; activeSourceId = -1;
            PrimaryTargetLane = -1; PrimaryTargetId = -1;
            Phase = BattlePhase.Ready;
            Message = "Select a playtest card from your hand to begin.";
            if (IsMirroredPractice) { Message = "Your turn. Both boards start empty."; return; }
            int first = Math.Max(0, (LaneCapacity - 2) / 2);
            AddEnemy(1, "SHIELDBEARER", "NORSE", 0, first, 6);
            AddEnemy(2, "RAIDER", "NORSE", 0, first + 1, 3);
            AddEnemy(3, "LEGIONARY", "ROMAN", 1, first, 4);
            AddEnemy(4, "ARCHER", "ROMAN", 1, first + 1, 3);
            // Fixed practice fixtures make both modes observable using the existing controls.
            // These are simplified Humans, not additional playable catalogue cards.
            if (IsValidSpace(0, first)) Units.Add(PracticeAlly(90, "GUARD", 0, first, 4));
            if (IsValidSpace(0, first + 1)) Units.Add(PracticeAlly(91, "SCOUT", 0, first + 1, 3));
            if (IsValidSpace(1, first)) Units.Add(PracticeAlly(92, "VETERAN", 1, first, 5));
            UnitState fallen = PracticeAlly(93, "FALLEN ALLY", 0, 0, 4);
            fallen.Power = 0;
            Fallen.Add(fallen);
        }

        private static UnitState PracticeAlly(int id, string name, int lane, int slot, int power)
        {
            return new UnitState { Id = id, CardId = "PRACTICE-" + id, Name = name, Faction = "PRACTICE",
                ClassTag = "Human", IsPlayer = true, Lane = lane, Slot = slot,
                Power = power, MaximumPower = power, PrintedPower = power };
        }

        private void AddEnemy(int id, string name, string faction, int lane, int slot, int power)
        {
            if (!IsValidSpace(lane, slot)) return;
            Units.Add(new UnitState { Id = id, CardId = "PRACTICE-" + id, Name = name, Faction = faction, ClassTag = "Human",
                Lane = lane, Slot = slot, Power = power, MaximumPower = power, PrintedPower = power });
        }

        public UnitState At(bool player, int lane, int slot)
        {
            if (!IsValidSpace(lane, slot)) return null;
            return Units.Find(unit => unit.IsPlayer == player && unit.Lane == lane && unit.Slot == slot);
        }

        public int Score(bool player, int lane)
        {
            if (lane < 0 || lane >= LaneTotal) return 0;
            int score = 0;
            foreach (UnitState unit in Units)
                if (unit.IsPlayer == player && unit.Lane == lane) score += unit.Power;
            return score;
        }

        public bool BeginOpponentTurn()
        {
            if (OpeningLocked || !IsMirroredPractice || !OpponentResponsePending || !ActingPlayer) return false;
            ActingPlayer = false; OpponentResponsePending = false; Phase = BattlePhase.Ready;
            return true;
        }

        public bool PassOpponentTurn()
        {
            if (ActingPlayer || Phase != BattlePhase.Ready) return false;
            opponentActedThisRound = true;
            ActingPlayer = true;
            OpponentResponsePending = false;
            Phase = BattlePhase.Ready;
            Message = "Opponent passed.";
            RefreshAvailablePlays(); return true;
        }

        public bool SelectCard(string cardId)
        {
            CardInHandState card = ActingHand.Find(item => item.CardId == cardId);
            if (OpeningLocked || PracticeEnded || (ActingPlayer && OpponentResponsePending) || card == null || ActingEnergy < card.Cost || (Phase != BattlePhase.Ready && Phase != BattlePhase.PlaceZeus)) return false;
            if (IsMirroredPractice && (ActingPlayer ? playerActedThisRound : opponentActedThisRound)) return false;
            if (SelectedCardId == cardId && Phase == BattlePhase.PlaceZeus)
            {
                SelectedCardId = null; SelectedMode = null; Phase = BattlePhase.Ready;
                Message = "Select a playtest card from your hand to begin.";
                return true;
            }
            SelectedCardId = cardId; SelectedMode = null; Phase = BattlePhase.PlaceZeus;
            Message = $"Inspect {card.Name}, choose a mode, then click a friendly lane.";
            return true;
        }

        public bool SelectMode(PlayMode mode)
        {
            if (Phase != BattlePhase.PlaceZeus || SelectedCard == null || (mode != PlayMode.Offense && mode != PlayMode.Support)) return false;
            SelectedMode = mode;
            Message = $"{SelectedCard.Name}: {mode}. Click anywhere in a friendly lane.";
            return true;
        }

        // Retained for the existing Zeus-only controller. The legacy hand click selects Zeus Offense.
        public bool SelectZeus()
        {
            if (!SelectCard("GR15")) return false;
            if (Phase == BattlePhase.PlaceZeus) SelectMode(PlayMode.Offense);
            return true;
        }

        public bool CanPlayMode(string cardId, PlayMode mode, int lane)
        {
            if (lane < 0 || lane >= LaneTotal) return false;
            CardInHandState card = ActingHand.Find(item => item.CardId == cardId);
            return card != null && (mode == PlayMode.Offense || mode == PlayMode.Support) &&
                card.Rules.Ability(mode).CanPlay(this, lane);
        }

        public bool DeploySelected(int lane, int slot)
        {
            CardInHandState card = SelectedCard;
            if (Phase != BattlePhase.PlaceZeus || card == null || !SelectedMode.HasValue || ActingEnergy < card.Cost ||
                !IsValidSpace(lane, slot) || At(ActingPlayer, lane, slot) != null || !CanPlayMode(card.CardId, SelectedMode.Value, lane)) return false;

            // All possible rejection conditions are checked above; mutate only after validation.
            UnitState played = new UnitState { Id = nextUnitId++, CardId = card.CardId, Name = card.Name, Faction = card.Faction,
                ClassTag = card.ClassTag, IsPlayer = ActingPlayer, Lane = lane, Slot = slot, Power = card.PrintedPower,
                MaximumPower = card.PrintedPower, PrintedPower = card.PrintedPower, LightningImmune = card.LightningImmune,
                LightningResistance = card.LightningResistance, WaterResistance = card.Rules.WaterResistance, ArcaneResistance=card.Rules.ArcaneResistance, WaterImmune = card.Rules.WaterImmune, PassiveKind = card.Rules.PassiveKind, Armor = card.Rules.Armor, PrintedArmor = card.Rules.Armor, Level = card.Level, IsZeus = card.CardId == "GR15" };
            Units.Add(played); ActingEnergy -= card.Cost; ActingHand.Remove(card);
            ResolveHeroEntry(played);
            LastPlayedIsPlayer = ActingPlayer;
            LastPlayedCardId = card.CardId; LastPlayedMode = SelectedMode; LastPlayedCost = card.Cost;
            SelectedCardId = null; SupportTargetsChosen = 0; PrimaryTargetLane = -1; PrimaryTargetId = -1;
            ICardAbility chosenAbility = card.Rules.Ability(SelectedMode.Value);
            activeSequence = chosenAbility as IAbilitySequence; sequenceIndex = 0;
            activeAbility = activeSequence != null ? activeSequence.Stages[0] : chosenAbility;
            activeSourceId = played.Id; lastKnownAbilitySource = played;
            ResetRomanPlay();
            supportedIds.Clear();
            Phase = activeAbility.Phase;
            if (activeAbility is IDeploymentAbility arrival) arrival.OnDeployed(this, played);
            Message = activeAbility.Name + ": choose a highlighted target.";
            // Keep the choice through resolution for the presentation layer and clear it on completion.
            ResolvedCardId = card.CardId; ResolvedMode = SelectedMode;
            banishesChosen = 0;
            if (Phase == BattlePhase.BanishTarget && !Fallen.Exists(CanBanish)) { FinishBanish(); return true; }
            if (activeAbility.MinTargets == 0 && !HasAbilityTargets())
            { Message = activeAbility.Name + ": no eligible targets. Body deployed."; FinishTargetSequence(); }
            return true;
        }

        // Inserts into the ordered lane group and centers that group in fixed slot hitboxes.
        // The group only moves for a successful play. Defeat never compacts surviving units.
        public bool DeployInserted(int lane, int insertionIndex, out int placedSlot)
        {
            placedSlot = -1;
            if (lane < 0 || lane >= LaneTotal) return false;
            List<UnitState> ordered = Units.FindAll(unit => unit.IsPlayer == ActingPlayer && unit.Lane == lane);
            ordered.Sort((a, b) => a.Slot.CompareTo(b.Slot));
            if (ordered.Count >= LaneCapacity || insertionIndex < 0 || insertionIndex > ordered.Count) return false;
            int start = (LaneCapacity - ordered.Count - 1) / 2;
            int destination = start + insertionIndex;
            // Check every game-rule condition before changing the lane's existing units.
            CardInHandState card = SelectedCard;
            if (Phase != BattlePhase.PlaceZeus || card == null || !SelectedMode.HasValue || ActingEnergy < card.Cost ||
                !CanPlayMode(card.CardId, SelectedMode.Value, lane)) return false;
            int[] oldSlots = new int[ordered.Count];
            for (int i = 0; i < ordered.Count; i++) { oldSlots[i] = ordered[i].Slot; ordered[i].Slot = -1; }
            int enteringId=nextUnitId;
            bool deployed = DeploySelected(lane, destination);
            if (!deployed)
            {
                for (int i = 0; i < ordered.Count; i++) ordered[i].Slot = oldSlots[i];
                return false;
            }
            for (int i = 0; i < ordered.Count; i++) ordered[i].Slot = start + i + (i >= insertionIndex ? 1 : 0);
            // Arrival summons share the same lane capacity; settle their positions after the insertion group.
            var linked=Units.FindAll(u=>u.LinkedSourceId==enteringId);
            foreach(var unit in linked)unit.Slot=-1;
            foreach(var unit in linked)unit.Slot=FreeSlot(unit.IsPlayer,unit.Lane);
            placedSlot = destination;
            return true;
        }

        private string ResolvedCardId { get; set; }
        private PlayMode? ResolvedMode { get; set; }

        public bool DeployZeus(int lane, int slot)
        {
            if (SelectedCardId != "GR15") return false;
            if (SelectedCardId == "GR15" && !SelectedMode.HasValue) SelectMode(PlayMode.Offense);
            return DeploySelected(lane, slot);
        }

        public bool CanTarget(UnitState unit)
        {
            if (Phase == BattlePhase.DeathChoiceTargets) return CanChooseDeathTarget(unit);
            if (Phase == BattlePhase.FloodMarkTargets) return CanChooseFloodMark(unit);
            if (unit == null || !Units.Contains(unit) || activeAbility == null || supportedIds.Count >= activeAbility.MaxTargets) return false;
            if (Phase != BattlePhase.PrimaryTarget && Phase != BattlePhase.SecondaryTarget && Phase != BattlePhase.SupportTarget) return false;
            return (!activeAbility.DistinctTargets || !supportedIds.Contains(unit.Id)) && activeAbility.CanTarget(AbilitySource, unit) &&
                (!(activeAbility is IBoardTargetingAbility contextual) || contextual.CanTarget(this, unit));
        }

        private readonly List<int> supportedIds = new List<int>();
        private bool AlreadySupportedThisPlay(int id) { return supportedIds.Contains(id); }
        internal int ActiveStrikeSourceId => activeAbility is IStrikeSourceAbility strike ? strike.StrikeSourceId(this) : activeSourceId;
        internal DamageType ActiveStrikeDamageType => activeAbility.DamageType;
        public UnitState AbilitySource => LastPlayedUnit ?? lastKnownAbilitySource;
        private UnitState LastPlayedUnit { get { return Units.Find(unit => unit.Id == activeSourceId); } }

        public bool ResolveStrike(int id, out int damage, out bool defeated)
        {
            damage = 0; defeated = false;
            UnitState target = Units.Find(unit => unit.Id == id);
            if (!CanTarget(target) || (Phase != BattlePhase.PrimaryTarget && Phase != BattlePhase.SecondaryTarget)) return false;
            bool primary = Phase == BattlePhase.PrimaryTarget;
            DamageType type = activeAbility.DamageType;
            int strikeSourceId = ActiveStrikeSourceId;

            // Validation above is complete before the first state mutation.
            damage = activeAbility.Resolve(this, target, supportedIds.Count);
            supportedIds.Add(target.Id);
            defeated = target.Power == 0;
            if (defeated) RemoveDefeated(target, DefeatCause.Damage, strikeSourceId, ActingPlayer, type);
            if (primary)
            {
                PrimaryTargetLane = target.Lane; PrimaryTargetId = target.Id;
            }
            bool canChain = supportedIds.Count < activeAbility.MaxTargets && Units.Exists(CanTarget);
            Phase = canChain ? BattlePhase.SecondaryTarget : BattlePhase.Complete;
            Message = HitText(target, damage, type, defeated) + (canChain ? " Choose another highlighted enemy." : " Ability complete.");
            int appliedDamage = damage;
            if (Phase == BattlePhase.Complete) PauseForDeathEffects(() => FinishTargetSequence(appliedDamage));
            else PauseForDeathEffects();
            return true;
        }

        public bool Strike(int id, out int damage, out bool defeated) { return ResolveStrike(id, out damage, out defeated); }

        public bool ApplySupport(int targetId)
        {
            UnitState target = Units.Find(unit => unit.Id == targetId);
            if (!CanTarget(target) || Phase != BattlePhase.SupportTarget) return false;
            activeAbility.Resolve(this, target, supportedIds.Count);
            supportedIds.Add(target.Id); SupportTargetsChosen++;
            Message = $"{target.Name}: {activeAbility.Name}. {SupportTargetsChosen}/{activeAbility.MaxTargets} targets chosen.";
            PauseForDeathEffects();
            return true;
        }

        public bool FinishSupport()
        {
            return CanFinishSupport && FinishAbility();
        }

        public bool FinishAbility()
        {
            if (Phase == BattlePhase.BanishTarget) return FinishBanish();
            if (!CanFinishAbility) return false;
            Message = activeAbility.Name + " complete.";
            FinishTargetSequence();
            return true;
        }

        private void FinishTargetSequence(int appliedDamage = 0)
        {
            if (activeAbility is ITargetCompletionAbility completion) completion.CompleteTargets(this);
            if (activeAbility is IForecastAbility foresight)
            {
                BeginForecast(foresight.ForecastCount, () => ContinueAfterTargetStage(appliedDamage));
                return;
            }
            ContinueAfterTargetStage(appliedDamage);
        }

        private void ContinueAfterTargetStage(int appliedDamage)
        {
            if(activeSequence != null && sequenceIndex+1 < activeSequence.Stages.Count)
            {
                activeAbility=activeSequence.Stages[++sequenceIndex];supportedIds.Clear();SupportTargetsChosen=0;PrimaryTargetId=-1;PrimaryTargetLane=-1;
                Phase=activeAbility.Phase;Message=activeAbility.Name+": choose a highlighted target, or skip this stage.";
                if(activeAbility.MinTargets==0&&!HasAbilityTargets())FinishTargetSequence();
                return;
            }
            if (activeAbility is ForecastDamageAbility) { BeginForecast(); return; }
            if (activeAbility is FloodDamageAbility) { BeginFlood(); return; }
            if (activeAbility is ISelfMovementAbility movement && movement.CanOfferSelfMove(this, appliedDamage))
            {
                Phase = BattlePhase.SelfMoveChoice;
                Message = "Shot resolved. Retreat to the other lane or stay here.";
            }
            else CompletePlay();
        }

        public bool ChooseSelfMove(bool retreat, out bool moved)
        {
            moved = false;
            if (Phase != BattlePhase.SelfMoveChoice || !(activeAbility is ISelfMovementAbility)) return false;
            UnitState unit = LastPlayedUnit;
            if (retreat && unit != null) moved = TryMoveUnit(unit.Id, 1 - unit.Lane, false);
            Message = moved ? "Unit moved to the other lane." : retreat ? "No space to move; unit stays." : "Unit stays in this lane.";
            CompletePlay();
            return true;
        }

        // Practice clock: exposes exact Energy and status expiry without pretending to run
        // a complete match (no opponent turn, draws, scoring or automated attacks).
        // Practice clock and the close of a mirrored round. Ending the round grants
        // 5 Energy plus up to 2 unspent, once. A mirrored battle pass is PassAction,
        // which spends your card and still lets the opponent play theirs.
        public bool AdvanceRound()
        {
            if (!CanAdvanceRound) return false;
            FinishRoundEnd();
            return true;
        }

        public bool PassAction()
        {
            if (!IsMirroredPractice) return AdvanceRound();
            if (!CanAdvanceRound || playerActedThisRound) return false;
            playerActedThisRound = true;
            if (!opponentActedThisRound)
            {
                OpponentResponsePending = true;
                Phase = BattlePhase.Ready;
                Message = "You pass. The opponent plays their card.";
                return true;
            }
            return AdvanceRound();
        }

        private void FinishRoundEnd()
        {
            // Round-end abilities occur before Silence/protection cleanup.
            foreach (UnitState source in Units)
                if (source.Power > 0 && source.PassiveKind == CardPassiveKind.MusteredHost && !source.IsSilenced && source.MusteredPowerGained < 2 &&
                    Units.FindAll(u => u.Id != source.Id && u.IsPlayer == source.IsPlayer && u.Lane == source.Lane && u.Power > 0 &&
                        u.ClassTag == "Human" && string.Equals(u.Faction, "GREEK", StringComparison.OrdinalIgnoreCase)).Count >= 2)
                { source.Power++; source.MaximumPower++; source.MusteredPowerGained++; }
            foreach (UnitState unit in Units) unit.EndRound(Round);
            AwardCheckpointGlory(Round);
            if (Round == PracticeRoundLimit)
            {
                PracticeEnded = true;
                Outcome = MatchResult.Decide(PlayerGlory, OpponentGlory);
                Message = "Practice round "+PracticeRoundLimit+" ended. Reset to play again.";
                return;
            }
            Round++;
            Energy = 5 + Math.Min(2, Energy);
            if (IsMirroredPractice) OpponentEnergy = 5 + Math.Min(2, OpponentEnergy);
            playerActedThisRound = opponentActedThisRound = false;
            Message = "Round " + Round + ". Timed protection updated; Energy refreshed.";
            ResolveFloodRoundStart();
            PauseForDeathEffects(RefreshAvailablePlays);
            EnsureOpeningSeat();
        }

        public bool TryMoveUnit(int unitId, int destinationLane, bool causedByEnemy)
        {
            UnitState unit = Units.Find(candidate => candidate.Id == unitId);
            if (unit == null || destinationLane < 0 || destinationLane >= LaneTotal ||
                unit.Lane == destinationLane || (causedByEnemy && unit.Anchor)) return false;
            int slot = -1;
            for (int i = 0; i < LaneCapacity; i++)
                if (At(unit.IsPlayer, destinationLane, i) == null &&
                    (slot < 0 || Math.Abs(i - (LaneCapacity - 1) * .5f) < Math.Abs(slot - (LaneCapacity - 1) * .5f))) slot = i;
            if (slot < 0) return false;
            unit.Lane = destinationLane; unit.Slot = slot;
            return true;
        }

        public bool TrySwapUnits(int firstId, int secondId)
        {
            UnitState a = Units.Find(u => u.Id == firstId), b = Units.Find(u => u.Id == secondId);
            if (a == null || b == null || a == b || a.Power <= 0 || b.Power <= 0 || a.IsPlayer != b.IsPlayer || a.Lane == b.Lane) return false;
            int lane = a.Lane, slot = a.Slot; a.Lane = b.Lane; a.Slot = b.Slot; b.Lane = lane; b.Slot = slot;
            return true;
        }

        public bool Resurrect(int fallenId, int lane, int slot)
        {
            if (!CanResurrect(fallenId, lane, slot)) return false;
            UnitState fallen = Fallen.Find(unit => unit.Id == fallenId);
            if (fallen == null) return false;
            // Both source and destination are validated before either collection is changed.
            ForgetGraveyard(fallen);
            Fallen.Remove(fallen); fallen.IsPlayer = ActingPlayer; fallen.Lane = lane; fallen.Slot = slot;
            activeAbility.Resolve(this, fallen, 0);
            Units.Add(fallen); Message = $"{fallen.Name} returns.";
            SupportTargetsChosen++;
            if(SupportTargetsChosen>=activeAbility.MaxTargets||!HasAbilityTargets())FinishTargetSequence();
            return true;
        }

        public bool IsEligibleFallen(UnitState unit)
        {
            return unit != null && Fallen.Contains(unit) && unit.IsPlayer == ActingPlayer && !unit.HasBeenResurrected &&
                (unit.ClassTag == "Human" || unit.ClassTag == "Hero") && (!(activeAbility is ResurrectionCardAbility revive)||revive.Accepts(unit));
        }

        public bool CanResurrect(int fallenId, int lane, int slot)
        {
            return Phase == BattlePhase.ResurrectionTarget && IsValidSpace(lane, slot) && At(ActingPlayer, lane, slot) == null &&
                IsEligibleFallen(Fallen.Find(unit => unit.Id == fallenId)) &&
                (!(activeAbility is ResurrectionCardAbility revive) || !revive.LocalLaneOnly || lane == AbilitySource.Lane);
        }

        public bool CanReceiveDamage(UnitState unit, int amount, DamageType type)
        {
            return unit != null && Units.Contains(unit) && amount >= 0 && (int)type >= (int)DamageType.Physical && (int)type <= (int)DamageType.Arcane;
        }

        public bool ApplyDamage(int unitId, int amount, DamageType type, out int applied, out bool defeated, bool? controller = null, int sourceId = -1)
        {
            applied = 0; defeated = false;
            UnitState unit = Units.Find(candidate => candidate.Id == unitId);
            if (deathResolutionPaused || !CanReceiveDamage(unit, amount, type)) return false;
            applied = unit.ApplyDamage(amount, type); defeated = unit.Power == 0;
            if (defeated) RemoveDefeated(unit, DefeatCause.Damage, sourceId, controller, type);
            PauseForDeathEffects();
            return true;
        }

        public int EmptyFriendlySpaceCount()
        {
            int count = 0;
            for (int lane = 0; lane < LaneTotal; lane++)
                for (int slot = 0; slot < LaneCapacity; slot++)
                    if (At(ActingPlayer, lane, slot) == null) count++;
            return count;
        }

        private bool IsValidSpace(int lane, int slot)
        {
            return lane >= 0 && lane < LaneTotal && slot >= 0 && slot < LaneCapacity;
        }

        private static string HitText(UnitState target, int damage, DamageType type, bool defeated)
        {
            return defeated ? $"{target.Name} was defeated." : $"{target.Name} took {damage} {type} damage.";
        }

        private void ClearResolvedSelection()
        {
            ResolvedCardId = null; ResolvedMode = null; SelectedMode = null; supportedIds.Clear(); SupportTargetsChosen = 0;
            activeAbility = null; activeSequence = null; sequenceIndex = 0; lastKnownAbilitySource = null; activeSourceId = -1;
        }

        private void CompletePlay()
        {
            ClearResolvedSelection();
            CompletedPlays++;
            if (IsMirroredPractice)
            {
                if (ActingPlayer)
                {
                    playerActedThisRound = true;
                    if (!opponentActedThisRound)
                    {
                        OpponentResponsePending = true; Phase = BattlePhase.Ready; Message = "Opponent is choosing a card.";
                        return;
                    }
                    OpponentResponsePending = false;
                    Phase = BattlePhase.Ready;
                    Message = "Both cards are in.";
                    RefreshAvailablePlays();
                    return;
                }
                opponentActedThisRound = true;
                ActingPlayer = true;
                OpponentResponsePending = false;
                Phase = BattlePhase.Ready;
                Message = playerActedThisRound ? "Both cards are in." : "Your turn.";
                RefreshAvailablePlays();
                return;
            }
            // Preserve the legacy practice allowance; new-rule sessions spend real round Energy.
            if (!UsesRoundEnergy) Energy = 10;
            RefreshAvailablePlays();
        }

        private void RefreshAvailablePlays()
        {
            if (IsMirroredPractice && ActingPlayer && playerActedThisRound)
            {
                Phase = BattlePhase.Ready;
                return;
            }
            foreach (CardInHandState card in Hand)
                for (int lane = 0; lane < LaneTotal; lane++)
                    for (int slot = 0; slot < LaneCapacity; slot++)
                        if (card.Cost <= Energy && At(true,lane,slot) == null &&
                            (CanPlayMode(card.CardId,PlayMode.Offense,lane) || CanPlayMode(card.CardId,PlayMode.Support,lane)))
                        {
                            Phase = BattlePhase.Ready;
                            Message += UsesRoundEnergy ? " Select another card or advance the practice round." : " Energy refilled to 10. Select another card.";
                            return;
                        }
            Phase = BattlePhase.Complete;
            Message += UsesRoundEnergy ? " Test the result, advance a round, or reset to try another mode." : Hand.Count == 0 ? " Playtest complete: all cards played." : " Playtest complete: no legal plays remain.";
        }
    }
}
