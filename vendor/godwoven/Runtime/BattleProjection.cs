using System;
using System.Collections.Generic;

namespace Godwoven
{
    public sealed class BattleCardView
    {
        public string CardId;
        public string Name;
        public string ClassTag;
        public string ArtKey;
        public string Rarity;
        public int Cost;
        public int Power;
        public int PrintedPower;
        public int UnitId;
        public bool Ward;
        public bool God;
        public bool Playable;
        public bool Targeted;
        public int? StrikeAmount;
        public PowerTone Tone;
        public string Detail;
    }

    public sealed class BattleLaneView
    {
        public BattleRow Row;
        public int EngineLane;
        public bool Player;
        public bool Offense;
        public int Score;
        public int? PreviewScore;
        public bool Leading;
        public bool Highlight;
        public BattleDim Dim;
        public bool Ghost;
        public int GhostIndex;
        public readonly List<BattleCardView> Cards = new List<BattleCardView>();
    }

    public sealed class BattleLogLine
    {
        public string Actor;
        public string Action;
        public string Detail;
        public bool Player;
        public string ArtKey;
        public bool Checkpoint;
    }

    public sealed class BattleSnapshot
    {
        public BattleFrame Frame;
        public string PlayerName = "Wanderer";
        public string OpponentName = "Ingrid";
        public int PlayerGlory;
        public int OpponentGlory;
        public int Round = 1;
        public int RoundLimit = BattleLayout.RoundLimit;
        public bool PlayerTurn = true;
        public bool ShowTurnPill = true;
        public bool ScriptedClock;
        public string TurnLabel = "YOUR TURN";
        public int TurnClock = 24;
        public EnergyView PlayerEnergy;
        public EnergyView OpponentEnergy;
        public bool PreviewEnergy;
        public EnergyView PlayerEnergyPreview;
        public int PlayerDeck;
        public int OpponentDeck;
        public int OpponentHand;
        public int RaisedOpponentCard = -1;
        public float OpponentHandAlpha = 1f;
        public bool OpponentActive;
        public bool PlayerActive = true;
        public BattleDim HandDim;
        public BattleDim PassDim;
        public bool PassEnabled;
        public bool LogOpen;
        public bool MatchEnded;
        public bool OpeningLocked;
        public bool PlayerOpens = true;
        public MatchOutcome Outcome;
        public string ResultHeadline;
        public readonly List<BattleCardView> PlayerGraveyard = new List<BattleCardView>();
        public readonly List<BattleCardView> OpponentGraveyard = new List<BattleCardView>();
        public bool ShowFinish;
        public bool ShowSelfMove;
        public BattlePhase Phase;
        public string Prompt;
        public BattleCardView Dragged;
        public readonly List<BattleLaneView> Lanes = new List<BattleLaneView>();
        public readonly List<BattleCardView> Hand = new List<BattleCardView>();
        public readonly List<BattleLogLine> Log = new List<BattleLogLine>();

        public string StructureKey()
        {
            var text = Frame + "|" + LogOpen + "|" + (Dragged != null ? Dragged.CardId + ":" + Dragged.Playable : "") + "|" + RaisedOpponentCard + "|" + ShowTurnPill + "|" + Prompt + "|" + Log.Count
                + "|" + PlayerTurn + "|" + Round + "|" + PlayerGlory + ":" + OpponentGlory + "|" + PlayerEnergy.Orb + ":" + PlayerEnergy.BankFilled + "|" + OpponentEnergy.Orb + ":" + OpponentEnergy.BankFilled
                + "|" + PreviewEnergy + ":" + PlayerEnergyPreview.Orb + "|" + OpponentHand + "|" + PlayerDeck + ":" + OpponentDeck + "|" + HandDim + ":" + PassDim + "|" + OpponentHandAlpha + "|" + PlayerActive
                + "|" + MatchEnded + ":" + Outcome + ":" + OpeningLocked + "|" + PlayerGraveyard.Count + ":" + OpponentGraveyard.Count;
            for (int i = 0; i < Lanes.Count; i++)
            {
                BattleLaneView lane = Lanes[i];
                text += "#" + lane.Row + ":" + lane.Highlight + ":" + lane.Ghost + ":" + lane.GhostIndex + ":" + lane.Dim + ":" + lane.Leading + ":" + lane.PreviewScore;
                for (int c = 0; c < lane.Cards.Count; c++)
                {
                    BattleCardView card = lane.Cards[c];
                    text += "," + card.UnitId + ":" + card.CardId + ":" + card.Power + ":" + card.Ward + ":" + card.Targeted + ":" + card.StrikeAmount + ":" + card.Tone;
                }
            }
            text += "*";
            for (int i = 0; i < Hand.Count; i++) text += Hand[i].CardId + ":" + Hand[i].Playable + ":" + Hand[i].Cost + ",";
            return text;
        }
    }

    /// <summary>
    /// Presentation checkpoint tally for boards that do not use round energy.
    /// Round-energy matches award Glory in BoardState, and the projection reads that.
    /// A round is counted once, and this type never writes back into the match.
    /// </summary>
    public sealed class CheckpointGlory
    {
        readonly HashSet<int> awarded = new HashSet<int>();
        public int Player { get; private set; }
        public int Opponent { get; private set; }

        public void Observe(int completedRound, int playerDefense, int opponentDefense, int playerOffense, int opponentOffense)
        {
            if (!BattleLayout.IsCheckpoint(completedRound) || !awarded.Add(completedRound)) return;
            Award(playerDefense, opponentDefense);
            Award(playerOffense, opponentOffense);
        }

        void Award(int playerScore, int opponentScore)
        {
            if (playerScore > opponentScore) Player++;
            else if (opponentScore > playerScore) Opponent++;
        }
    }

    public sealed class BattleLog
    {
        readonly List<BattleLogLine> lines = new List<BattleLogLine>();
        int seenPlays = -1;
        public IReadOnlyList<BattleLogLine> Lines => lines;

        public void Observe(BoardState state, string playerName, string opponentName, Func<string, string> nameOf)
        {
            if (state == null) return;
            if (seenPlays < 0) { seenPlays = state.CompletedPlays; return; }
            if (state.CompletedPlays == seenPlays || state.LastPlayedMode == null) return;
            seenPlays = state.CompletedPlays;
            bool player = state.LastPlayedIsPlayer;
            string id = state.LastPlayedCardId;
            string name = nameOf != null ? nameOf(id) : null;
            if (string.IsNullOrEmpty(name)) name = id ?? "Card";
            lines.Insert(0, new BattleLogLine
            {
                Player = player,
                Actor = player ? "You" : opponentName,
                Action = BattlePlayRouter.ActionText(name, state.LastPlayedMode.Value),
                Detail = state.Message ?? "",
                ArtKey = id
            });
            if (lines.Count > 24) lines.RemoveAt(lines.Count - 1);
        }

        public void CopyTo(List<BattleLogLine> destination)
        {
            destination.Clear();
            destination.AddRange(lines);
        }
    }

    public static class BattleProjection
    {
        public static BattleSnapshot From(BoardState state, CheckpointGlory glory, BattleLog log, string playerName, string opponentName, Func<string, string> nameOf, Func<string, string> detailOf)
        {
            var snap = new BattleSnapshot
            {
                Frame = BattleFrame.Idle,
                PlayerName = string.IsNullOrEmpty(playerName) ? "Wanderer" : playerName,
                OpponentName = string.IsNullOrEmpty(opponentName) ? "Ingrid" : opponentName,
                PlayerGlory = state.UsesRoundEnergy ? state.PlayerGlory : (glory != null ? glory.Player : 0),
                OpponentGlory = state.UsesRoundEnergy ? state.OpponentGlory : (glory != null ? glory.Opponent : 0),
                Round = state.Round,
                RoundLimit = state.PracticeRoundLimit,
                PlayerTurn = state.OpeningLocked || (state.ActingPlayer && !state.OpponentResponsePending),
                MatchEnded = state.PracticeEnded && state.UsesRoundEnergy,
                OpeningLocked = state.OpeningLocked,
                PlayerOpens = state.PlayerOpens,
                Outcome = state.Outcome,
                ResultHeadline = state.PracticeEnded ? MatchResult.Headline(state.Outcome, opponentName) : "",
                PlayerEnergy = EnergyView.FromEngine(state.Energy, state.UsesRoundEnergy),
                OpponentEnergy = EnergyView.FromEngine(state.OpponentEnergy, state.UsesRoundEnergy),
                PlayerDeck = state.PlayerDeck.Count,
                OpponentDeck = state.OpponentDeck.Count,
                OpponentHand = state.OpponentHand.Count,
                PassEnabled = BattlePlayRouter.CanPass(state)
            };
            snap.OpponentActive = !snap.PlayerTurn;
            snap.PlayerActive = snap.PlayerTurn;
            snap.ShowTurnPill = !state.OpeningLocked;
            snap.TurnLabel = snap.PlayerTurn ? "YOUR TURN" : snap.OpponentName.ToUpperInvariant() + "'S TURN";
            snap.RaisedOpponentCard = snap.PlayerTurn || state.OpponentHand.Count == 0 ? -1 : state.OpponentHand.Count / 2;
            snap.HandDim = snap.PlayerTurn ? BattleDim.Full : BattleDim.Dim;
            snap.PassDim = snap.PlayerTurn ? BattleDim.Full : BattleDim.Dim;
            int playerDefense = state.Score(true, 0);
            int opponentDefense = state.Score(false, 0);
            int playerOffense = state.Score(true, 1);
            int opponentOffense = state.Score(false, 1);
            for (int i = 0; i < 4; i++)
            {
                BattleRow row = (BattleRow)i;
                bool player = BattleLayout.IsPlayer(row);
                int lane = BattleLayout.EngineLane(row);
                int score = state.Score(player, lane);
                int paired = player
                    ? (lane == 0 ? opponentDefense : opponentOffense)
                    : (lane == 0 ? playerDefense : playerOffense);
                var view = new BattleLaneView
                {
                    Row = row,
                    EngineLane = lane,
                    Player = player,
                    Offense = BattleLayout.IsOffense(row),
                    Score = score,
                    Leading = score > paired,
                    Dim = snap.PlayerTurn
                        ? (player ? BattleDim.Full : BattleDim.Soft)
                        : (player ? BattleDim.Soft : BattleDim.Full)
                };
                var units = state.Units.FindAll(unit => unit.IsPlayer == player && unit.Lane == lane && unit.Power > 0);
                units.Sort((a, b) => a.Slot.CompareTo(b.Slot));
                for (int u = 0; u < units.Count; u++)
                    view.Cards.Add(CardFromUnit(state, units[u], nameOf, detailOf));
                snap.Lanes.Add(view);
            }
            bool choosing = state.Phase == BattlePhase.Ready || state.Phase == BattlePhase.PlaceZeus;
            for (int i = 0; i < state.Hand.Count; i++)
            {
                CardInHandState card = state.Hand[i];
                bool playable = !state.OpeningLocked && snap.PlayerTurn && choosing && card.Cost <= state.Energy &&
                    (state.CanPlayMode(card.CardId, PlayMode.Offense, 1) || state.CanPlayMode(card.CardId, PlayMode.Support, 0));
                snap.Hand.Add(new BattleCardView
                {
                    CardId = card.CardId,
                    Name = card.Name,
                    ClassTag = card.ClassTag,
                    ArtKey = card.CardId,
                    Rarity = RarityFor(card.ClassTag),
                    Cost = card.Cost,
                    Power = card.PrintedPower,
                    PrintedPower = card.PrintedPower,
                    God = card.ClassTag == "God",
                    Playable = playable,
                    Tone = PowerTone.Normal,
                    Detail = detailOf != null ? detailOf(card.CardId) : AbilityDetail(card.Rules)
                });
            }
            AddGraveyard(snap.PlayerGraveyard, state.PlayerGraveyard, nameOf, detailOf);
            AddGraveyard(snap.OpponentGraveyard, state.OpponentGraveyard, nameOf, detailOf);
            snap.ShowFinish = state.CanFinishAbility || state.Phase == BattlePhase.DeathChoiceTargets;
            snap.ShowSelfMove = state.Phase == BattlePhase.SelfMoveChoice;
            snap.Phase = state.Phase;
            snap.Prompt = NeedsPrompt(state) ? state.Message : null;
            if (log != null) log.CopyTo(snap.Log);
            return snap;
        }

        public static BattleSnapshot Wireframe(BattleFrame frame)
        {
            bool play = frame == BattleFrame.Play;
            bool log = frame == BattleFrame.Log;
            var snap = new BattleSnapshot
            {
                Frame = frame,
                PlayerName = "Wanderer",
                OpponentName = "Ingrid",
                PlayerGlory = 1,
                OpponentGlory = 1,
                Round = 5,
                RoundLimit = 10,
                PlayerTurn = !log,
                ShowTurnPill = !play,
                ScriptedClock = true,
                TurnLabel = log ? "INGRID'S TURN" : "YOUR TURN",
                TurnClock = log ? 15 : 24,
                PlayerDeck = 10,
                OpponentDeck = 9,
                OpponentHand = 6,
                RaisedOpponentCard = log ? 3 : -1,
                OpponentHandAlpha = play ? 0.45f : 1f,
                OpponentActive = log,
                PlayerActive = !log,
                HandDim = play || log ? BattleDim.Dim : BattleDim.Full,
                PassDim = play || log ? BattleDim.Dim : BattleDim.Full,
                PassEnabled = !play && !log,
                LogOpen = log,
                PlayerEnergy = new EnergyView { Spendable = 4, RoundFilled = 4, BankFilled = 1, RoundRules = true, Orb = "4/5" },
                OpponentEnergy = new EnergyView
                {
                    Spendable = log ? 1 : 3,
                    RoundFilled = log ? 1 : 3,
                    BankFilled = 0,
                    RoundRules = true,
                    Orb = log ? "1/5" : "3/5"
                }
            };
            if (play)
            {
                snap.PreviewEnergy = true;
                snap.PlayerEnergyPreview = new EnergyView { Spendable = 0, RoundFilled = 0, BankFilled = 1, RoundRules = true, Orb = "0" };
            }
            snap.Lanes.Add(Lane(BattleRow.OpponentDefense, 6, false, play ? BattleDim.Dim : log ? BattleDim.Full : BattleDim.Soft,
                Card("sigurd-portrait-v1", "Sigurd", "Hero", "epic", 0, 5, 5, true, false, PowerTone.Buffed),
                Card("Norse_Skald", "Skald", "Human", "common", 0, 1, 1, false, false, PowerTone.Normal)));
            snap.Lanes.Add(Lane(BattleRow.OpponentOffense, 8, true, play ? BattleDim.Soft : log ? BattleDim.Full : BattleDim.Soft,
                Card("Norse_Hervor", "Hervor", "Hero", "epic", 0, 3, 4, false, false, PowerTone.Damaged),
                Card("brynhildr-portrait-v1", "Brynhildr", "Hero", "epic", 0, 3, 3, false, false, PowerTone.Normal),
                Card("Norse_Shieldbearer", "Shieldbearer", "Human", "common", 0, 2, 2, true, false, PowerTone.Normal)));
            snap.Lanes.Add(Lane(BattleRow.PlayerOffense, 6, false, play ? BattleDim.Full : log ? BattleDim.Soft : BattleDim.Full,
                Card("Greek_Athena", "Athena", "God", "legendary", 0, 3, 3, false, false, PowerTone.Normal),
                Card("guard-portrait-v1", "Hoplite", "Human", "common", 0, 1, 2, false, false, PowerTone.Damaged),
                Card("temple-priest-portrait-v1", "Temple Priest", "Human", "rare", 0, 2, 2, false, false, PowerTone.Normal)));
            snap.Lanes[2].Cards[0].God = true;
            snap.Lanes.Add(Lane(BattleRow.PlayerDefense, 7, true, play ? BattleDim.Dim : log ? BattleDim.Soft : BattleDim.Full,
                Card("agamemnon-portrait-v1", "Agamemnon", "Hero", "rare", 0, 4, 3, false, false, PowerTone.Buffed),
                Card("guard-portrait-v1", "Guard", "Human", "common", 0, 3, 3, true, false, PowerTone.Normal)));
            if (play)
            {
                snap.Lanes[2].Highlight = true;
                snap.Lanes[2].Ghost = true;
                snap.Lanes[2].GhostIndex = 3;
                snap.Lanes[2].PreviewScore = 10;
                snap.Lanes[1].PreviewScore = 5;
                snap.Lanes[1].Cards[1].Targeted = true;
                snap.Lanes[1].Cards[1].StrikeAmount = 3;
                snap.Dragged = Card("achilles-portrait-v1", "Achilles", "Hero", "epic", 4, 4, 4, false, false, PowerTone.Normal);
                snap.Dragged.Playable = true;
            }
            if (!play)
            {
                snap.Hand.Add(Card("achilles-portrait-v1", "Achilles", "Hero", "epic", 4, 4, 4, false, false, PowerTone.Normal));
            }
            snap.Hand.Add(Card("perseus-portrait-v1", "Perseus", "Hero", "epic", 4, 3, 3, false, false, PowerTone.Normal));
            snap.Hand.Add(Card("atalanta-portrait-v1", "Atalanta", "Hero", "epic", 4, 4, 4, false, false, PowerTone.Normal));
            snap.Hand.Add(Card("Roman_Minerva", "Minerva", "God", "legendary", 4, 3, 3, false, false, PowerTone.Normal));
            snap.Hand[snap.Hand.Count - 1].God = true;
            snap.Hand.Add(Card("Roman_Augur", "Augur", "Human", "common", 1, 1, 1, false, false, PowerTone.Normal));
            for (int i = 0; i < snap.Hand.Count; i++) snap.Hand[i].Playable = !log;
            if (log)
            {
                snap.Log.Add(Line(false, "Ingrid", "Brynhildr → Offense", "−2 to your Hoplite", "brynhildr-portrait-v1"));
                snap.Log.Add(Line(true, "You", "Temple Priest → Offense", "Silenced Hervor", "temple-priest-portrait-v1"));
                snap.Log.Add(Line(false, "Ingrid", "Skald → Defense", "+1 Sigurd", "Norse_Skald"));
                snap.Log.Add(Line(true, "You", "Athena → Offense", "Stripped Ward, −1 Hervor", "Greek_Athena"));
                snap.Log.Add(new BattleLogLine
                {
                    Checkpoint = true,
                    Detail = "Offense → Ingrid +1 Glory\nDefense → You +1 Glory"
                });
            }
            return snap;
        }

        static bool NeedsPrompt(BoardState state)
        {
            switch (state.Phase)
            {
                case BattlePhase.PrimaryTarget:
                case BattlePhase.SecondaryTarget:
                case BattlePhase.SupportTarget:
                case BattlePhase.ResurrectionTarget:
                case BattlePhase.SelfMoveChoice:
                case BattlePhase.FloodMarkTargets:
                case BattlePhase.BanishTarget:
                case BattlePhase.ForecastChoice:
                case BattlePhase.DeathChoiceTargets:
                case BattlePhase.MortalHandChoice:
                case BattlePhase.Complete:
                    return true;
                default:
                    return false;
            }
        }

        static void AddGraveyard(List<BattleCardView> destination, List<UnitState> units, Func<string, string> nameOf, Func<string, string> detailOf)
        {
            for (int i = 0; i < units.Count; i++)
            {
                UnitState unit = units[i];
                string name = nameOf != null ? nameOf(unit.CardId) : null;
                if (string.IsNullOrEmpty(name)) name = unit.Name;
                int printed = unit.PrintedPower > 0 ? unit.PrintedPower : unit.MaximumPower;
                destination.Add(new BattleCardView
                {
                    CardId = unit.CardId,
                    Name = string.IsNullOrEmpty(name) ? unit.CardId : name,
                    ClassTag = unit.ClassTag,
                    ArtKey = unit.CardId,
                    Rarity = RarityFor(unit.ClassTag),
                    Power = printed,
                    PrintedPower = printed,
                    UnitId = unit.Id,
                    God = unit.ClassTag == "God" || unit.IsZeus,
                    Detail = detailOf != null ? detailOf(unit.CardId) : unit.Name
                });
            }
        }

        static BattleCardView CardFromUnit(BoardState state, UnitState unit, Func<string, string> nameOf, Func<string, string> detailOf)
        {
            string name = nameOf != null ? nameOf(unit.CardId) : null;
            if (string.IsNullOrEmpty(name)) name = unit.Name;
            return new BattleCardView
            {
                CardId = unit.CardId,
                Name = name,
                ClassTag = unit.ClassTag,
                ArtKey = unit.CardId,
                Rarity = RarityFor(unit.ClassTag),
                Power = unit.Power,
                PrintedPower = unit.PrintedPower,
                UnitId = unit.Id,
                Ward = unit.Ward,
                God = unit.ClassTag == "God" || unit.IsZeus,
                Targeted = state.CanTarget(unit),
                Tone = ToneFor(unit.Power, unit.PrintedPower > 0 ? unit.PrintedPower : unit.MaximumPower),
                Detail = detailOf != null ? detailOf(unit.CardId) : unit.Name
            };
        }

        public static PowerTone ToneFor(int current, int printed)
        {
            if (printed <= 0) printed = current;
            if (current > printed) return PowerTone.Buffed;
            if (current < printed) return PowerTone.Damaged;
            return PowerTone.Normal;
        }

        public static string RarityFor(string classTag)
        {
            if (classTag == "God") return "legendary";
            if (classTag == "Hero") return "epic";
            return "common";
        }

        public static string AbilityDetail(CardRules rules)
        {
            if (rules == null) return "";
            return "Offense: " + rules.Offense.Name + "\nDefense: " + rules.Defense.Name;
        }

        static BattleLaneView Lane(BattleRow row, int score, bool leading, BattleDim dim, params BattleCardView[] cards)
        {
            var lane = new BattleLaneView
            {
                Row = row,
                EngineLane = BattleLayout.EngineLane(row),
                Player = BattleLayout.IsPlayer(row),
                Offense = BattleLayout.IsOffense(row),
                Score = score,
                Leading = leading,
                Dim = dim
            };
            lane.Cards.AddRange(cards);
            return lane;
        }

        static BattleCardView Card(string art, string name, string classTag, string rarity, int cost, int power, int printed, bool ward, bool godFrame, PowerTone tone)
        {
            return new BattleCardView
            {
                CardId = art,
                Name = name,
                ClassTag = classTag,
                ArtKey = art,
                Rarity = rarity,
                Cost = cost,
                Power = power,
                PrintedPower = printed,
                Ward = ward,
                God = classTag == "God" || godFrame,
                Tone = tone,
                Detail = name + "\n" + classTag + "\nPower " + power
            };
        }

        static BattleLogLine Line(bool player, string actor, string action, string detail, string art)
        {
            return new BattleLogLine { Player = player, Actor = actor, Action = action, Detail = detail, ArtKey = art };
        }
    }
}
