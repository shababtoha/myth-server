using System;
using System.Collections.Generic;

namespace Godwoven
{
    // Append new values to preserve the indices on serialized cards.
    public enum RomanAbilityKind
    {
        ScorpioCrewOffense, ScorpioCrewDefense,
        FieldMedicOffense, FieldMedicDefense,
        StandardBearerOffense, StandardBearerDefense,
        AugurOffense, AugurDefense,
        VestalAttendantOffense, VestalAttendantDefense,
        KingNumaPompiliusOffense, KingNumaPompiliusDefense,
        AeneasOffense, AeneasDefense,
        RomulusOffense, RomulusDefense,
        RemusOffense, RemusDefense,
        HoratiusCoclesOffense, HoratiusCoclesDefense,
        GaiusMuciusScaevolaOffense, GaiusMuciusScaevolaDefense,
        CamillaOffense, CamillaDefense,
        JupiterOffense, JupiterDefense,
        NeptuneOffense, NeptuneDefense,
        MarsOffense, MarsDefense,
        MinervaOffense, MinervaDefense,
        JanusOffense, JanusDefense,
        VestaOffense, VestaDefense,
    }

    public static class RomanAbilities
    {
        public static ICardAbility Create(string name, RomanAbilityKind kind)
        {
            switch (kind)
            {
                case RomanAbilityKind.ScorpioCrewOffense:
                    return Strike(name, 2, enter: (board, source) =>
                    {
                        if (Bond(board, source, "RO01") && Bond(board, source, "RO02")) Boost(source);
                    });
                case RomanAbilityKind.ScorpioCrewDefense:
                    return Support(name, (_, unit) => RomanHuman(unit), (board, unit) =>
                    {
                        Protect(board, unit, armor: 1, anchor: true);
                        if (Named(unit, "RO01")) unit.Ward = true;
                    }, other: true);
                case RomanAbilityKind.FieldMedicOffense:
                    return Order(name, unit => unit.Power < unit.MaximumPower && (Named(unit, "RO01") || Named(unit, "RO12")));
                case RomanAbilityKind.FieldMedicDefense:
                    return Support(name, (_, unit) => RomanMortal(unit), (board, unit) =>
                    {
                        unit.Cleanse();
                        if (Heal(unit, 2) == 2 && Bond(board, board.AbilitySource, "RO08")) Boost(unit);
                    });
                case RomanAbilityKind.StandardBearerOffense:
                    return Order(name, RomanMortal, prepare: (board, unit) =>
                    {
                        if (Named(unit, "RO01") && Bond(board, board.AbilitySource, "RO02")) Boost(unit);
                    });
                case RomanAbilityKind.StandardBearerDefense:
                    return Support(name, (_, unit) => RomanHuman(unit), (board, unit) =>
                    {
                        unit.Ward = true;
                        if (Named(unit, "RO01") && Bond(board, board.AbilitySource, "RO02")) Boost(unit);
                    }, other: true);
                case RomanAbilityKind.AugurOffense:
                    return Strike(name, 1, DamageType.Arcane, allows: (_, unit) => Mortal(unit),
                        enter: (board, source) => BoostForBond(board, source, "RO08"));
                case RomanAbilityKind.AugurDefense:
                    return new SequenceAbility(name, new RomanForecastStage(name),
                        Support(name + " / Ward", (_, unit) => Named(unit, "RO08") || Named(unit, "RO07"),
                            (_, unit) => unit.Ward = true, other: true));
                case RomanAbilityKind.VestalAttendantOffense:
                    return Order(name, unit => Named(unit, "RO08") || Named(unit, "RO20"), DamageType.Arcane,
                        mortalEnemy: true, prepare: (_, unit) => Boost(unit));
                case RomanAbilityKind.VestalAttendantDefense:
                    return Support(name, (_, unit) => RomanMortal(unit), (board, unit) =>
                    {
                        bool silenced = unit.IsSilenced;
                        unit.Cleanse();
                        Heal(unit, 1);
                        if (silenced && Bond(board, board.AbilitySource, "RO20")) Boost(unit);
                    }, other: true);
                case RomanAbilityKind.KingNumaPompiliusOffense:
                    return Order(name, unit => Named(unit, "RO06") || Named(unit, "RO07"), DamageType.Arcane,
                        mortalEnemy: true, prepare: (_, unit) => Boost(unit));
                case RomanAbilityKind.KingNumaPompiliusDefense:
                    return Support(name, (_, unit) => RomanMortal(unit), (board, unit) =>
                    {
                        if (Heal(unit, 2) > 0 && Bond(board, board.AbilitySource, "RO07")) unit.Ward = true;
                    });
                case RomanAbilityKind.AeneasOffense:
                    return Escort(name, RomanMortal, (_, unit) =>
                    {
                        if (Named(unit, "RO10") || Named(unit, "RO11")) Boost(unit);
                    });
                case RomanAbilityKind.AeneasDefense:
                    return Support(name, (board, unit) => RomanHuman(unit) &&
                        (board.SupportTargetsChosen == 0 || Bond(board, board.AbilitySource, "RO20")),
                        (_, unit) => unit.Ward = true, max: 2);
                case RomanAbilityKind.RomulusOffense:
                    return Strike(name, 2, enter: (board, source) =>
                    {
                        if (Bond(board, source, "RO11") || Bond(board, source, "RO17")) Boost(source);
                    });
                case RomanAbilityKind.RomulusDefense:
                    return Support(name, (_, unit) => RomanMortal(unit), (_, unit) => unit.Ward = true,
                        other: true, enter: (board, source) =>
                        {
                            UnitState remus = Partner(board, source, "RO11", source.Lane);
                            if (remus == null) return;
                            Boost(source);
                            Boost(remus);
                        });
                case RomanAbilityKind.RemusOffense:
                    return Strike(name, 2, enter: (board, source) => BoostForBond(board, source, "RO10"));
                case RomanAbilityKind.RemusDefense:
                    return new SequenceAbility(name,
                        Support(name + " / Boost", (_, unit) => Named(unit, "RO10"), (_, unit) => Boost(unit)),
                        Escort(name + " / Gather", RomanHuman, null, pull: true));
                case RomanAbilityKind.HoratiusCoclesOffense:
                    return Strike(name, 1, enter: (board, source) => BoostForBond(board, source, "RO13"),
                        finish: (board, source) =>
                        {
                            if (board.Units.Contains(source)) Protect(board, source, anchor: true);
                        });
                case RomanAbilityKind.HoratiusCoclesDefense:
                    return Support(name, (_, unit) => RomanMortal(unit), (board, unit) =>
                    {
                        Protect(board, unit, armor: 1, anchor: true);
                        if (Named(unit, "RO13") && unit.Power < unit.MaximumPower) unit.Ward = true;
                    }, other: true);
                case RomanAbilityKind.GaiusMuciusScaevolaOffense:
                    return new SequenceAbility(name,
                        Support(name + " / Optional Power payment", (board, unit) => unit == board.AbilitySource && unit.Power > 1,
                            (board, unit) =>
                            {
                                board.PayPower(unit, 1);
                                BoostForBond(board, unit, "RO12");
                                board.SetRomanStriker(unit);
                            }),
                        Strike(name + " / Strike", 2, DamageType.Arcane, allows: (_, target) => Mortal(target), ordered: true));
                case RomanAbilityKind.GaiusMuciusScaevolaDefense:
                    return Support(name, (_, unit) => RomanMortal(unit), (_, unit) =>
                    {
                        unit.Cleanse();
                        unit.Ward = true;
                    });
                case RomanAbilityKind.CamillaOffense:
                    return Strike(name, 1, allows: (_, unit) => Mortal(unit),
                        enter: (board, source) => BoostForBond(board, source, "RO02"), pierce: true, retreat: true);
                case RomanAbilityKind.CamillaDefense:
                    return Escort(name, RomanMortal, (_, unit) =>
                    {
                        if (Named(unit, "RO02")) Boost(unit);
                    });
                case RomanAbilityKind.JupiterOffense:
                    return Strike(name, 2, DamageType.Lightning, enter: (board, source) => BoostForBond(board, source, "GR09"));
                case RomanAbilityKind.JupiterDefense:
                    return Support(name, (_, unit) => RomanMortal(unit) || Named(unit, "GR09"), (_, unit) =>
                    {
                        unit.Ward = true;
                        if (Named(unit, "GR09")) Boost(unit);
                    });
                case RomanAbilityKind.NeptuneOffense:
                    return Strike(name, 1, DamageType.Water, max: 2, enter: (board, source) =>
                    {
                        if (Bond(board, source, "GR07") || Bond(board, source, "RO19")) Boost(source);
                    });
                case RomanAbilityKind.NeptuneDefense:
                    return Escort(name, unit => RomanMortal(unit) || Named(unit, "GR07"), (_, unit) =>
                    {
                        if (Named(unit, "GR07")) Boost(unit);
                    }, enter: (board, source) => board.RemoveFlood(source.Lane, targetIsPlayer: source.IsPlayer));
                case RomanAbilityKind.MarsOffense:
                    return Strike(name, 2, enter: (board, source) =>
                    {
                        if (Bond(board, source, "RO10") || Bond(board, source, "RO11")) Boost(source);
                    });
                case RomanAbilityKind.MarsDefense:
                    return Support(name, (_, unit) => Named(unit, "RO10") || Named(unit, "RO11"), (board, unit) =>
                    {
                        Boost(unit);
                        Protect(board, unit, armor: 1, anchor: true);
                    });
                case RomanAbilityKind.MinervaOffense:
                    return Strike(name, 1, DamageType.Arcane, allows: (_, unit) => Mortal(unit),
                        enter: (board, source) => BoostForBond(board, source, "RO03"),
                        beforeHit: (board, unit) => unit.Silence(board.Round + 1));
                case RomanAbilityKind.MinervaDefense:
                    return Support(name, (_, unit) => RomanMortal(unit), (board, unit) =>
                    {
                        bool silenced = unit.IsSilenced;
                        unit.Cleanse();
                        Protect(board, unit, armor: 1);
                        if (silenced && Named(unit, "RO03")) Boost(unit);
                    });
                case RomanAbilityKind.JanusOffense:
                    return new SequenceAbility(name,
                        Escort(name + " / Open gate", RomanMortal, (board, unit) =>
                        {
                            if (!Named(unit, "RO09")) return;
                            Boost(unit);
                            board.SetRomanStriker(unit);
                        }, pull: true),
                        Strike(name + " / Aeneas strikes", 1, ordered: true));
                case RomanAbilityKind.JanusDefense:
                    return new SequenceAbility(name,
                        Escort(name + " / Regroup", RomanMortal, (board, unit) => board.RomanEligibleUnits.Add(unit.Id), max: 2),
                        Support(name + " / Ward mover", (board, unit) => board.RomanEligibleUnits.Contains(unit.Id),
                            (board, unit) =>
                            {
                                unit.Ward = true;
                                if (Partner(board, board.AbilitySource, "RO20", unit.Lane) != null) Boost(unit);
                            }, scope: CardTargetScope.AnyAlly));
                case RomanAbilityKind.VestaOffense:
                    return Order(name, unit => Named(unit, "RO07") || Named(unit, "RO08"), DamageType.Arcane,
                        mortalEnemy: true, prepare: (_, unit) => Boost(unit));
                case RomanAbilityKind.VestaDefense:
                    return new SequenceAbility(name,
                        Support(name + " / Heal", (_, unit) => RomanMortal(unit), (board, unit) =>
                        {
                            if (Heal(unit, 2) > 0) board.RomanEligibleUnits.Add(unit.Id);
                        }, max: 2),
                        Support(name + " / Ward patient",
                            (board, unit) => board.RomanEligibleUnits.Contains(unit.Id) && (Named(unit, "RO07") || Named(unit, "RO08")),
                            (_, unit) => unit.Ward = true));
                default: throw new ArgumentOutOfRangeException(nameof(kind));
            }
        }

        private static bool RomanHuman(UnitState unit) => unit.Faction == "ROMAN" && unit.ClassTag == "Human";
        private static bool Mortal(UnitState unit) => unit.ClassTag == "Human" || unit.ClassTag == "Hero";
        private static bool RomanMortal(UnitState unit) => unit.Faction == "ROMAN" && Mortal(unit);

        private static bool Named(UnitState unit, string id) =>
            unit.Power > 0 && !unit.IsSilenced && unit.ClassTag != "Summon" && unit.CardId == id;

        private static UnitState Partner(BoardState board, UnitState source, string id, int lane) =>
            board.Units.Find(unit => unit != source && unit.IsPlayer == source.IsPlayer && unit.Lane == lane && Named(unit, id));

        private static bool Bond(BoardState board, UnitState source, string id) =>
            Partner(board, source, id, source.Lane) != null;

        private static void Boost(UnitState unit)
        {
            unit.Power++;
            unit.MaximumPower++;
        }

        internal static int DamageBonus(UnitState unit) => Math.Min(2, Math.Max(0, unit.MaximumPower - unit.PrintedPower));

        private static void Protect(BoardState board, UnitState unit, int armor = 0, bool anchor = false)
        {
            unit.Protection.Add(armor, anchor, board.Round + 1);
        }

        private static RomanStage Support(string name, Func<BoardState, UnitState, bool> allows,
            Action<BoardState, UnitState> apply, bool other = false, int max = 1,
            CardTargetScope scope = CardTargetScope.SourceLaneAllies, Action<BoardState, UnitState> enter = null)
        {
            return new RomanStage(name, BattlePhase.SupportTarget, scope, max, other, allows,
                (board, unit) => { apply(board, unit); return 0; }, enter: enter);
        }

        private static ICardAbility Order(string name, Func<UnitState, bool> allows, DamageType type = DamageType.Physical,
            bool mortalEnemy = false, Action<BoardState, UnitState> prepare = null)
        {
            return new SequenceAbility(name,
                Support(name + " / Choose striker", (_, unit) => !unit.IsSilenced && allows(unit), (board, unit) =>
                {
                    prepare?.Invoke(board, unit);
                    board.SetRomanStriker(unit);
                }, other: true),
                Strike(name + " / Ordered strike", 1, type, allows: (_, target) => !mortalEnemy || Mortal(target), ordered: true));
        }

        private static int Heal(UnitState unit, int amount)
        {
            int actual = Math.Min(amount, Math.Max(0, unit.MaximumPower - unit.Power));
            unit.Power += actual;
            return actual;
        }

        private static void BoostForBond(BoardState board, UnitState source, string partner)
        {
            if (Bond(board, source, partner)) Boost(source);
        }

        private sealed class RomanForecastStage : TargetedCardAbility, IForecastAbility
        {
            public RomanForecastStage(string name) : base(name, CardTargetScope.SourceLaneAllies, 0, 1, true, false) { }
            public override BattlePhase Phase => BattlePhase.SupportTarget;
            public int ForecastCount => 2;
            public override bool CanTarget(UnitState source, UnitState target) => false;
            public override int Resolve(BoardState board, UnitState target, int targetIndex) => 0;
        }

        private static RomanStage Escort(string name, Func<UnitState, bool> allows,
            Action<BoardState, UnitState> moved, bool pull = false, int max = 1, Action<BoardState, UnitState> enter = null)
        {
            return Support(name, (board, unit) =>
            {
                int sourceLane = board.AbilitySource.Lane;
                return board.LaneTotal == 2 && unit.Lane == (pull ? 1 - sourceLane : sourceLane) &&
                    allows(unit) && board.HasRomanMoveSpace(unit, pull ? sourceLane : 1 - sourceLane);
            }, (board, unit) =>
            {
                if (board.TryMoveUnit(unit.Id, 1 - unit.Lane, false)) moved?.Invoke(board, unit);
            }, other: true, max: max, scope: CardTargetScope.AnyAlly, enter: enter);
        }

        private static RomanStage Strike(string name, int amount, DamageType type = DamageType.Physical,
            Func<BoardState, UnitState, bool> allows = null, Action<BoardState, UnitState> enter = null,
            bool ordered = false, int max = 1, bool pierce = false, bool retreat = false,
            Action<BoardState, UnitState> beforeHit = null, Action<BoardState, UnitState> finish = null)
        {
            UnitState Striker(BoardState board) => ordered ? board.RomanStriker : board.AbilitySource;
            return new RomanStage(name, BattlePhase.PrimaryTarget, CardTargetScope.SourceLaneEnemies, max, false,
                (board, target) =>
                {
                    UnitState striker = Striker(board);
                    return striker != null && striker.Power > 0 && board.Units.Contains(striker) &&
                        striker.Lane == target.Lane && (!ordered || !striker.IsSilenced) &&
                        (allows == null || allows(board, target));
                },
                (board, target) =>
                {
                    UnitState striker = Striker(board);
                    int bonus = max == 1 ? DamageBonus(striker) : board.SnapshotRomanDamageBonus(DamageBonus(striker));
                    beforeHit?.Invoke(board, target);
                    return target.ApplyDamage(amount + bonus, type, pierce);
                },
                type, enter, Striker, retreat, finish);
        }

        private sealed class RomanStage : TargetedCardAbility, IBoardTargetingAbility, IDeploymentAbility,
            IStrikeSourceAbility, ISelfMovementAbility, ITargetCompletionAbility
        {
            private readonly Func<BoardState, UnitState, bool> allows;
            private readonly Func<BoardState, UnitState, int> apply;
            private readonly Action<BoardState, UnitState> enter;
            private readonly Func<BoardState, UnitState> striker;
            private readonly bool retreat;
            private readonly Action<BoardState, UnitState> finish;

            public override BattlePhase Phase { get; }
            public override DamageType DamageType { get; }

            public RomanStage(string name, BattlePhase phase, CardTargetScope scope, int max, bool other,
                Func<BoardState, UnitState, bool> allows, Func<BoardState, UnitState, int> apply,
                DamageType damageType = DamageType.Physical, Action<BoardState, UnitState> enter = null,
                Func<BoardState, UnitState> striker = null, bool retreat = false,
                Action<BoardState, UnitState> finish = null)
                : base(name, scope, 0, max, true, other)
            {
                Phase = phase;
                DamageType = damageType;
                this.allows = allows;
                this.apply = apply;
                this.enter = enter;
                this.striker = striker;
                this.retreat = retreat;
                this.finish = finish;
            }

            public bool CanTarget(BoardState board, UnitState target) => allows(board, target);
            public bool CanFinish(BoardState board) => true;
            public void OnDeployed(BoardState board, UnitState source) => enter?.Invoke(board, source);
            public int StrikeSourceId(BoardState board) => striker(board).Id;
            public override int Resolve(BoardState board, UnitState target, int targetIndex) => apply(board, target);
            public void CompleteTargets(BoardState board) => finish?.Invoke(board, board.AbilitySource);

            public bool CanOfferSelfMove(BoardState board, int appliedDamage) =>
                retreat && appliedDamage > 0 && board.Units.Contains(board.AbilitySource) &&
                board.HasRomanMoveSpace(board.AbilitySource, 1 - board.AbilitySource.Lane);
        }
    }

    public sealed partial class BoardState
    {
        private int romanStrikerId = -1;
        private int? romanDamageBonus;
        internal readonly HashSet<int> RomanEligibleUnits = new HashSet<int>();
        internal UnitState RomanStriker => Units.Find(unit => unit.Id == romanStrikerId);
        internal void SetRomanStriker(UnitState unit) => romanStrikerId = unit.Id;
        internal int SnapshotRomanDamageBonus(int bonus) => romanDamageBonus ??= bonus;

        private void ResetRomanPlay()
        {
            romanStrikerId = -1;
            romanDamageBonus = null;
            RomanEligibleUnits.Clear();
        }

        internal bool HasRomanMoveSpace(UnitState unit, int lane) =>
            lane >= 0 && lane < LaneTotal && FreeSlot(unit.IsPlayer, lane) >= 0;
    }
}
