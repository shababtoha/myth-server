using System;
using System.Collections.Generic;

namespace Godwoven
{
    // Separate grants preserve a weaker, longer-lived effect when a stronger one expires.
    // This object has no Unity dependency and never owns animation or input.
    public sealed class TimedProtection
    {
        private sealed class Grant
        {
            public int Armor, WaterResistance, ExpiresAfterRound;
            public bool Anchor;
        }

        private readonly List<Grant> grants = new List<Grant>();
        public int Armor
        {
            get { int value = 0; foreach (Grant grant in grants) value = Math.Max(value, grant.Armor); return value; }
        }
        public int WaterResistance { get { int value = 0; foreach (Grant grant in grants) value = Math.Max(value, grant.WaterResistance); return value; } }
        public bool Anchor => grants.Exists(grant => grant.Anchor);
        public int LastRound
        {
            get { int value = 0; foreach (Grant grant in grants) value = Math.Max(value, grant.ExpiresAfterRound); return value; }
        }

        public void Add(int armor, bool anchor, int expiresAfterRound)
        {
            if (armor < 0 || expiresAfterRound < 1) throw new ArgumentOutOfRangeException(nameof(armor));
            Grant existing = grants.Find(grant => grant.WaterResistance == 0 && grant.Armor == armor && grant.Anchor == anchor);
            if (existing != null) existing.ExpiresAfterRound = Math.Max(existing.ExpiresAfterRound, expiresAfterRound);
            else grants.Add(new Grant { Armor = armor, Anchor = anchor, ExpiresAfterRound = expiresAfterRound });
        }

        public void AddWaterResistance(int amount, int expiresAfterRound)
        {
            if (amount < 0 || expiresAfterRound < 1) throw new ArgumentOutOfRangeException(nameof(amount));
            Grant existing = grants.Find(g => g.WaterResistance == amount && g.Armor == 0 && !g.Anchor);
            if (existing != null) existing.ExpiresAfterRound = Math.Max(existing.ExpiresAfterRound, expiresAfterRound);
            else grants.Add(new Grant { WaterResistance = amount, ExpiresAfterRound = expiresAfterRound });
        }

        public void ExpireAfter(int round) { grants.RemoveAll(grant => grant.ExpiresAfterRound <= round); }
        public void Clear() { grants.Clear(); }
    }
}
