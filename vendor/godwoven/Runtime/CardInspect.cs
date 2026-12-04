using System;
using System.Text;

namespace Godwoven
{
    public enum CardInspectCloseReason
    {
        Outside,
        Escape,
        HoldRelease,
        Toggle,
        Drag
    }

    public enum CardInspectGestureResult
    {
        None,
        Opened,
        Closed
    }

    /// <summary>Resolved copy for the floating inspect panel. Presentation fills the widgets from this.</summary>
    public struct CardInspectFacts
    {
        public string Name;
        public string Faction;
        public string ClassLabel;
        public string Rarity;
        public int Cost;
        public int Power;
        public int MaximumPower;
        public int BasePower;

        /// <summary>Green when current power is above printed, red when below, blue when they match.</summary>
        public PowerTone Tone
        {
            get
            {
                if (Power > BasePower) return PowerTone.Buffed;
                if (Power < BasePower) return PowerTone.Damaged;
                return PowerTone.Normal;
            }
        }
        public string Passive;
        public string OffenseName;
        public string OffenseText;
        public string DefenseName;
        public string DefenseText;
        public string Banner;

        public string PowerText
        {
            get { return MaximumPower > Power ? Power + " / " + MaximumPower : Power.ToString(); }
        }

        public string MetaLine
        {
            get
            {
                if (string.IsNullOrEmpty(Faction)) return ClassLabel ?? "";
                return Faction.ToUpperInvariant() + "   ·   " + (ClassLabel ?? "");
            }
        }
    }

    /// <summary>One frame of the flight from a card's home to the rest pose, or back.</summary>
    public struct CardInspectPose
    {
        public float X;
        public float Y;
        public float Scale;
        public float Rotation;
        public float Dim;
        public float Panel;
        public float Glow;
        public bool Settled;
    }

    /// <summary>Where the enlarged card and the info panel sit. Y grows upward from the view center.</summary>
    public struct CardInspectLayout
    {
        public bool Stacked;
        public float CardCenterX;
        public float CardCenterY;
        public float CardWidth;
        public float CardHeight;
        public float PanelCenterX;
        public float PanelCenterY;
        public float PanelWidth;
        public float PanelHeight;
    }

    /// <summary>
    /// Inspect rules shared by battle, the graveyard, and the collection.
    /// Face-down opponent cards are not inspectable. A card in hand, on the board, or in a graveyard is.
    /// Closing the inspect never dismisses the graveyard list underneath it.
    /// </summary>
    public static class CardInspect
    {
        public const float OpenSeconds = 0.30f;
        public const float CloseSeconds = 0.28f;
        public const float HoldSeconds = 0.45f;
        public const float DragSlop = 18f;
        public const float Lift = 16f;
        public const float IdleBob = 7f;
        public const float IdleTilt = 1.4f;

        public static bool CanInspect(bool inPlayerHand, bool onBoard, bool inGraveyard = false)
        {
            return inPlayerHand || onBoard || inGraveyard;
        }

        /// <summary>Inspect dismissals leave the graveyard list open. The list has its own close control.</summary>
        public static bool DismissesGraveyard(CardInspectCloseReason reason)
        {
            return false;
        }

        public static string Format(string name, string classTag, int cost, int power, int maximumPower, string passive, string offenseName, string offenseText, string defenseName, string defenseText)
        {
            var text = new StringBuilder();
            text.Append(string.IsNullOrEmpty(name) ? "Card" : name);
            text.Append('\n');
            text.Append(string.IsNullOrEmpty(classTag) ? "Unit" : classTag);
            text.Append("   ·   Energy cost ");
            text.Append(cost < 0 ? 0 : cost);
            text.Append("   ·   Power ");
            text.Append(power);
            if (maximumPower > power) { text.Append(" / "); text.Append(maximumPower); }
            text.Append("\n\nPASSIVE\n");
            text.Append(string.IsNullOrEmpty(passive) ? "None." : passive.Trim());
            text.Append("\n\nOFFENSE\n");
            text.Append(string.IsNullOrEmpty(offenseName) ? "Offense" : offenseName.Trim());
            if (!string.IsNullOrEmpty(offenseText)) { text.Append("\n"); text.Append(offenseText.Trim()); }
            text.Append("\n\nDEFENSE\n");
            text.Append(string.IsNullOrEmpty(defenseName) ? "Defense" : defenseName.Trim());
            if (!string.IsNullOrEmpty(defenseText)) { text.Append("\n"); text.Append(defenseText.Trim()); }
            return text.ToString();
        }

        public static string ClassLabel(string classTag)
        {
            if (string.IsNullOrWhiteSpace(classTag)) return "MORTAL";
            string tag = classTag.Trim();
            if (tag.Equals("God", StringComparison.OrdinalIgnoreCase)) return "GOD";
            if (tag.Equals("Hero", StringComparison.OrdinalIgnoreCase) || tag.Equals("Demigod", StringComparison.OrdinalIgnoreCase)) return "HERO";
            if (tag.Equals("Human", StringComparison.OrdinalIgnoreCase) || tag.Equals("Mortal", StringComparison.OrdinalIgnoreCase)) return "MORTAL";
            return tag.ToUpperInvariant();
        }

        public static string RarityLabel(string rarity)
        {
            if (string.IsNullOrWhiteSpace(rarity)) return "COMMON";
            string tag = rarity.Trim();
            if (tag.Equals("rare", StringComparison.OrdinalIgnoreCase)) return "RARE";
            if (tag.Equals("epic", StringComparison.OrdinalIgnoreCase)) return "EPIC";
            if (tag.Equals("legendary", StringComparison.OrdinalIgnoreCase)) return "LEGENDARY";
            if (tag.Equals("common", StringComparison.OrdinalIgnoreCase)) return "COMMON";
            return tag.ToUpperInvariant();
        }

        public static CardInspectFacts Describe(
            string name, string faction, string classTag, string rarity,
            int cost, int power, int maximumPower,
            string passive, string offenseName, string offenseText, string defenseName, string defenseText,
            bool readOnly, bool graveyard)
        {
            var facts = new CardInspectFacts();
            facts.Name = string.IsNullOrWhiteSpace(name) ? "Card" : name.Trim();
            facts.Faction = string.IsNullOrWhiteSpace(faction) ? "" : faction.Trim();
            facts.ClassLabel = ClassLabel(classTag);
            facts.Rarity = RarityLabel(rarity);
            facts.Cost = cost < 0 ? 0 : cost;
            facts.Power = power < 0 ? 0 : power;
            facts.MaximumPower = maximumPower < facts.Power ? facts.Power : maximumPower;
            facts.BasePower = facts.Power;
            facts.Passive = string.IsNullOrWhiteSpace(passive) ? "None." : passive.Trim();
            facts.OffenseName = string.IsNullOrWhiteSpace(offenseName) ? "Offense" : offenseName.Trim();
            facts.OffenseText = string.IsNullOrWhiteSpace(offenseText) ? "None." : offenseText.Trim();
            facts.DefenseName = string.IsNullOrWhiteSpace(defenseName) ? "Defense" : defenseName.Trim();
            facts.DefenseText = string.IsNullOrWhiteSpace(defenseText) ? "None." : defenseText.Trim();
            if (graveyard && readOnly) facts.Banner = "GRAVEYARD · READ ONLY";
            else if (graveyard) facts.Banner = "GRAVEYARD";
            else if (readOnly) facts.Banner = "READ ONLY";
            else facts.Banner = "";
            return facts;
        }

        /// <summary>
        /// Card beside the panel when the view is wide enough. On a narrow aspect the panel sits below the card.
        /// Centers are in a y-up space whose origin is the middle of the view.
        /// </summary>
        public static CardInspectLayout Place(float viewWidth, float viewHeight)
        {
            viewWidth = viewWidth < 1f ? 1f : viewWidth;
            viewHeight = viewHeight < 1f ? 1f : viewHeight;
            const float cardW = 340f;
            const float cardH = 476f;
            const float panelW = 440f;
            const float panelH = 560f;
            const float gap = 36f;
            const float margin = 40f;
            bool stacked = viewWidth / viewHeight < 1.2f || viewWidth < cardW + panelW + gap + margin * 2f;
            float scale = 1f;
            if (!stacked)
            {
                float needW = cardW + gap + panelW + margin * 2f;
                float needH = Math.Max(cardH, panelH) + margin * 2f;
                if (needW > viewWidth) scale = Math.Min(scale, viewWidth / needW);
                if (needH > viewHeight) scale = Math.Min(scale, viewHeight / needH);
                float cw = cardW * scale;
                float ch = cardH * scale;
                float pw = panelW * scale;
                float ph = panelH * scale;
                float g = gap * scale;
                float total = cw + g + pw;
                return new CardInspectLayout
                {
                    Stacked = false,
                    CardCenterX = -total * 0.5f + cw * 0.5f,
                    CardCenterY = 0f,
                    CardWidth = cw,
                    CardHeight = ch,
                    PanelCenterX = total * 0.5f - pw * 0.5f,
                    PanelCenterY = 0f,
                    PanelWidth = pw,
                    PanelHeight = ph
                };
            }

            float stackW = Math.Max(cardW, panelW) + margin * 2f;
            float stackH = cardH + gap + panelH + margin * 2f;
            if (stackW > viewWidth) scale = Math.Min(scale, viewWidth / stackW);
            if (stackH > viewHeight) scale = Math.Min(scale, viewHeight / stackH);
            float scw = cardW * scale;
            float sch = cardH * scale;
            float spw = Math.Min(panelW * scale, Math.Max(1f, viewWidth - margin * 2f));
            float sph = panelH * scale;
            float sg = gap * scale;
            float stack = sch + sg + sph;
            return new CardInspectLayout
            {
                Stacked = true,
                CardCenterX = 0f,
                CardCenterY = stack * 0.5f - sch * 0.5f,
                CardWidth = scw,
                CardHeight = sch,
                PanelCenterX = 0f,
                PanelCenterY = -stack * 0.5f + sph * 0.5f,
                PanelWidth = spw,
                PanelHeight = sph
            };
        }

        public static float EaseOutCubic(float t)
        {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            float inv = 1f - t;
            return 1f - inv * inv * inv;
        }

        /// <summary>
        /// Eased flight from <paramref name="from"/> toward <paramref name="to"/>.
        /// <paramref name="t"/> is un-eased progress, 0 at the start and 1 at the rest pose.
        /// Past the end, an idle bob, tilt, and glow take over when <paramref name="idle"/> is set.
        /// </summary>
        public static CardInspectPose PoseAt(
            float t, float bobTime, bool idle,
            float fromX, float fromY, float fromScale, float fromRotation, float fromDim, float fromPanel,
            float toX, float toY, float toScale, float toRotation, float toDim, float toPanel)
        {
            float e = EaseOutCubic(t);
            bool settled = idle && t >= 1f;
            float bob = (float)Math.Sin(bobTime * 2.15) * IdleBob;
            float tilt = (float)Math.Sin(bobTime * 1.25) * IdleTilt;
            float travel = settled ? bob : (float)Math.Sin(e * Math.PI) * Lift;
            float glow = settled
                ? 0.82f + 0.18f * (0.5f + 0.5f * (float)Math.Sin(bobTime * 1.8))
                : e;
            return new CardInspectPose
            {
                X = Lerp(fromX, toX, e),
                Y = Lerp(fromY, toY, e) + travel,
                Scale = Lerp(fromScale, toScale, e),
                Rotation = settled ? tilt : Lerp(fromRotation, toRotation, e),
                Dim = Lerp(fromDim, toDim, e),
                Panel = Lerp(fromPanel, toPanel, e),
                Glow = glow,
                Settled = t >= 1f
            };
        }

        static float Lerp(float a, float b, float t) { return a + (b - a) * t; }

        /// <summary>
        /// Unity's resolved length on one axis. Matching anchors use sizeDelta as the size.
        /// Stretch anchors (0 to 1) add sizeDelta on top of the parent, so a 440px panel
        /// becomes larger than the screen and covers the card.
        /// </summary>
        public static float AnchoredSpan(float parent, float anchorMin, float anchorMax, float sizeDelta)
        {
            return parent * (anchorMax - anchorMin) + sizeDelta;
        }
    }

    /// <summary>
    /// Click, hold, and drag decisions for one inspect. A drag that starts before the hold
    /// completes never opens the inspect. Releasing a hold closes it.
    /// </summary>
    public sealed class CardInspectGesture
    {
        public bool IsOpen { get; private set; }
        public bool FromHold { get; private set; }
        public bool DragIntent { get; private set; }
        public bool Pressed { get; private set; }
        public string Key { get; private set; }

        string pendingKey;
        float pressX;
        float pressY;

        /// <summary>A hold-inspect already owns this press, so a drag must not start.</summary>
        public bool BlocksDrag { get { return Pressed && IsOpen && FromHold; } }

        public void Press(string key, float x, float y)
        {
            Pressed = true;
            DragIntent = false;
            pendingKey = key ?? "";
            pressX = x;
            pressY = y;
        }

        /// <summary>Drops a press that was not on a card, without closing an inspect that is already up.</summary>
        public void CancelPress()
        {
            Pressed = false;
            DragIntent = false;
        }

        public void Move(float x, float y)
        {
            if (!Pressed || DragIntent) return;
            float dx = x - pressX;
            float dy = y - pressY;
            if (dx * dx + dy * dy > CardInspect.DragSlop * CardInspect.DragSlop) DragIntent = true;
        }

        public CardInspectGestureResult HoldElapsed()
        {
            if (!Pressed || DragIntent || IsOpen) return CardInspectGestureResult.None;
            if (string.IsNullOrEmpty(pendingKey)) return CardInspectGestureResult.None;
            IsOpen = true;
            FromHold = true;
            Key = pendingKey;
            return CardInspectGestureResult.Opened;
        }

        /// <summary>The pointer became a drag. Pending holds are cancelled. An open inspect closes.</summary>
        public CardInspectGestureResult BeginDrag()
        {
            DragIntent = true;
            Pressed = false;
            if (!IsOpen) return CardInspectGestureResult.None;
            IsOpen = false;
            FromHold = false;
            Key = null;
            return CardInspectGestureResult.Closed;
        }

        public CardInspectGestureResult Release(bool sameCard)
        {
            if (FromHold && IsOpen)
            {
                Pressed = false;
                DragIntent = false;
                IsOpen = false;
                FromHold = false;
                Key = null;
                return CardInspectGestureResult.Closed;
            }
            if (!Pressed)
            {
                DragIntent = false;
                return CardInspectGestureResult.None;
            }
            bool drag = DragIntent;
            string key = pendingKey;
            bool open = IsOpen;
            Pressed = false;
            DragIntent = false;
            if (drag || !sameCard || string.IsNullOrEmpty(key)) return CardInspectGestureResult.None;
            if (open && Key == key)
            {
                IsOpen = false;
                FromHold = false;
                Key = null;
                return CardInspectGestureResult.Closed;
            }
            IsOpen = true;
            FromHold = false;
            Key = key;
            return CardInspectGestureResult.Opened;
        }

        public CardInspectGestureResult RequestClose()
        {
            Pressed = false;
            DragIntent = false;
            if (!IsOpen) return CardInspectGestureResult.None;
            IsOpen = false;
            FromHold = false;
            Key = null;
            return CardInspectGestureResult.Closed;
        }
    }
}
