namespace PFE.Sim.RPG
{
    /// <summary>
    /// What the carried weight does to a character — AS3 <c>Pers.invMassParam()</c>
    /// (<c>Pers.as:2077-2150</c>), the one function every <c>maxm*</c> perk row exists for.
    ///
    /// <para><b>Why this is arithmetic and not a MonoBehaviour.</b> The oracle writes six fields on
    /// the player unit — <c>maxSpeed</c>, <c>accelMult</c>, <c>speedShtr</c>, <c>jumpMult</c>,
    /// <c>shtrManaRes</c> and <c>noStairs</c> — and every one of them is consumed somewhere else
    /// (<c>UnitPlayer.setSpeeds</c>, the per-frame speed block, the jump block, mana regen, the
    /// ladder probe). None of those readers can run in the offline harness: they all need a
    /// <c>GameObject</c>, a room and a motor. The decision itself, however, is six comparisons and a
    /// three-way switch over integers, so it lives here where it can be executed and mutated.</para>
    ///
    /// <para><b>The weights, and which one does NOT appear.</b> The oracle counts three buckets:
    /// <c>massW</c> (physical weapons, <c>Invent.calcWeaponMass</c>), <c>mass[2]</c> (ammo) and
    /// <c>mass[3]</c> (stuff). <c>mass[1]</c> — usable items — is deliberately absent from the speed
    /// penalty: <c>maxm1</c> gates <c>Invent.damageItems()</c> (<c>:1470-1500</c>, an item is destroyed
    /// or dropped on a jump while over the cap), not movement. Reading <c>mass[1]</c> here would make
    /// a bag of stimpaks slow the player down, which the oracle never does.</para>
    ///
    /// <para><b>Everything is gated on <c>hardInv</c>.</b> With the inventory limits off the function
    /// returns after writing the defaults (<c>:2087-2090</c>) — no penalty, and also no magic-mass
    /// penalty, because that arm is below the same early return.</para>
    /// </summary>
    public static class CarryWeightRules
    {
        /// <summary><c>this.maxSpeed = 100</c> (<c>Pers.as:2079</c>) — "no cap" in a world where a
        /// pony walks at 4.</summary>
        public const float UnpenalisedMaxSpeed = 100f;

        /// <summary><c>maxSpeed = 7</c> at one step of penalty (<c>:2136</c>).</summary>
        public const float OneStepMaxSpeed = 7f;

        /// <summary><c>maxSpeed = 3.5</c> at two steps (<c>:2130</c>).</summary>
        public const float TwoStepMaxSpeed = 3.5f;

        /// <summary><c>maxSpeed = 0</c> at three or more (<c>:2124</c>) — the player cannot walk.</summary>
        public const float OverloadedMaxSpeed = 0f;

        /// <summary><c>accelMult = 0.7</c> at one step (<c>:2137</c>).</summary>
        public const float OneStepAccelMult = 0.7f;

        /// <summary><c>accelMult = 0.5</c> at two steps (<c>:2131</c>).</summary>
        public const float TwoStepAccelMult = 0.5f;

        /// <summary><c>accelMult = 0.1</c> at three or more (<c>:2125</c>).</summary>
        public const float OverloadedAccelMult = 0.1f;

        /// <summary><c>jumpMult = 0.5</c> at two steps (<c>:2132</c>). One step leaves the jump
        /// alone — the oracle only touches it at two and three.</summary>
        public const float TwoStepJumpMult = 0.5f;

        /// <summary><c>jumpMult = 0</c> at three or more (<c>:2126</c>) — no jumping at all.</summary>
        public const float OverloadedJumpMult = 0f;

        /// <summary>The weapon overage is counted in <b>absolute</b> steps of 2 and 4 over
        /// <c>maxmW</c> (<c>:2090-2102</c>), not in percentages. The ammo and stuff buckets use
        /// <c>max * 1.2</c> instead (<c>:2104-2118</c>), which is why the two rules are separate
        /// constants here rather than one shared ratio.</summary>
        public const float WeaponOverageStep = 2f;

        /// <summary><c>mass[2] &gt; maxm2 * 1.2</c> and <c>mass[3] &gt; maxm3 * 1.2</c>
        /// (<c>:2106</c>, <c>:2114</c>).</summary>
        public const float BulkOverageRatio = 1.2f;

        /// <summary><c>shtrManaRes -= 0.25 * (massM - maxmM)</c> (<c>:2143</c>).</summary>
        public const float ManaResPenaltyPerUnit = 0.25f;

        /// <summary>
        /// The six inputs the oracle reads. <see cref="HardInventory"/> is <c>World.w.hardInv</c>;
        /// <see cref="PenaltiesApply"/> is the location gate <c>World.w.loc &amp;&amp; !loc.base
        /// &amp;&amp; !loc.train &amp;&amp; !World.w.alicorn</c> (<c>:2120</c>), which suppresses the
        /// <b>speed</b> tiers only — <c>speedShtr</c> itself is still counted, because the Pip-Boy
        /// prints it and the travel ladder refuses a land on it (<c>Game.as:431</c>).
        /// </summary>
        public readonly struct Input
        {
            public readonly bool HardInventory;
            public readonly bool PenaltiesApply;
            public readonly bool Alicorn;
            public readonly float WeaponMass;
            public readonly float MaxWeaponMass;
            public readonly float AmmoMass;
            public readonly float MaxAmmoMass;
            public readonly float StuffMass;
            public readonly float MaxStuffMass;
            public readonly float MagicMass;
            public readonly float MaxMagicMass;

            public Input(
                bool hardInventory,
                bool penaltiesApply,
                bool alicorn,
                float weaponMass,
                float maxWeaponMass,
                float ammoMass,
                float maxAmmoMass,
                float stuffMass,
                float maxStuffMass,
                float magicMass,
                float maxMagicMass)
            {
                HardInventory = hardInventory;
                PenaltiesApply = penaltiesApply;
                Alicorn = alicorn;
                WeaponMass = weaponMass;
                MaxWeaponMass = maxWeaponMass;
                AmmoMass = ammoMass;
                MaxAmmoMass = maxAmmoMass;
                StuffMass = stuffMass;
                MaxStuffMass = maxStuffMass;
                MagicMass = magicMass;
                MaxMagicMass = maxMagicMass;
            }
        }

        /// <summary>The six fields <c>invMassParam()</c> writes, plus the overload flag the caller
        /// needs for the <c>overMass</c> notice (<c>:2127-2128</c>).</summary>
        public readonly struct Outcome
        {
            public readonly int SpeedShtr;
            public readonly float MaxSpeed;
            public readonly float AccelMult;
            public readonly float JumpMult;
            public readonly bool NoStairs;
            public readonly float ManaResMult;

            /// <summary>
            /// <c>speedShtr &gt;= 3</c> with the location gate open — the state that prints
            /// <c>overMass</c> and lights the bulb every time the parameters are recomputed.
            /// </summary>
            public readonly bool Overloaded;

            internal Outcome(
                int speedShtr,
                float maxSpeed,
                float accelMult,
                float jumpMult,
                bool noStairs,
                float manaResMult,
                bool overloaded)
            {
                SpeedShtr = speedShtr;
                MaxSpeed = maxSpeed;
                AccelMult = accelMult;
                JumpMult = jumpMult;
                NoStairs = noStairs;
                ManaResMult = manaResMult;
                Overloaded = overloaded;
            }
        }

        /// <summary>
        /// <c>Pers.invMassParam()</c> (<c>Pers.as:2077-2150</c>) as one pure call.
        ///
        /// <para><b>The tier boundaries are strict <c>&gt;</c>.</b> A weapon mass exactly equal to
        /// <c>maxmW</c> costs nothing, and exactly <c>maxmW + 2</c> costs one step rather than two —
        /// the oracle writes <c>if(massW &gt; maxmW + 2)</c>, so the "+2" step is exclusive. Pinning
        /// this matters: a <c>&gt;=</c> would make the first perk point of capacity worthless.</para>
        /// </summary>
        public static Outcome Evaluate(in Input input)
        {
            // :2079-2085 — the defaults, written before the hardInv gate and therefore also the
            // answer when the gate is closed.
            float maxSpeed = UnpenalisedMaxSpeed;
            float accelMult = 1f;
            float jumpMult = 1f;
            float manaResMult = 1f;
            bool noStairs = false;
            int speedShtr = 0;

            // :2087-2090 — `if(!World.w.hardInv) return;`
            if (!input.HardInventory)
            {
                return new Outcome(speedShtr, maxSpeed, accelMult, jumpMult, noStairs, manaResMult, false);
            }

            // :2090-2102 — weapons, in absolute steps of 2.
            if (input.WeaponMass > input.MaxWeaponMass) speedShtr++;
            if (input.WeaponMass > input.MaxWeaponMass + WeaponOverageStep) speedShtr++;
            if (input.WeaponMass > input.MaxWeaponMass + WeaponOverageStep * 2f) speedShtr++;

            // :2104-2110 — ammo, at 100 % and 120 % of the cap.
            if (input.AmmoMass > input.MaxAmmoMass) speedShtr++;
            if (input.AmmoMass > input.MaxAmmoMass * BulkOverageRatio) speedShtr++;

            // :2112-2118 — stuff, the same two steps.
            if (input.StuffMass > input.MaxStuffMass) speedShtr++;
            if (input.StuffMass > input.MaxStuffMass * BulkOverageRatio) speedShtr++;

            // :2120-2139 — the speed tiers, gated by both location and `!World.w.alicorn`.
            bool penaltiesApply = AlicornArmorRules.MassPenaltyApplies(input.PenaltiesApply, input.Alicorn);
            if (penaltiesApply)
            {
                if (speedShtr >= 3)
                {
                    maxSpeed = OverloadedMaxSpeed;
                    accelMult = OverloadedAccelMult;
                    jumpMult = OverloadedJumpMult;
                    noStairs = true;
                }
                else if (speedShtr == 2)
                {
                    maxSpeed = TwoStepMaxSpeed;
                    accelMult = TwoStepAccelMult;
                    jumpMult = TwoStepJumpMult;
                }
                else if (speedShtr == 1)
                {
                    maxSpeed = OneStepMaxSpeed;
                    accelMult = OneStepAccelMult;
                }
            }

            // :2141-2147 — magic mass costs regeneration, and this arm is NOT inside the location
            // gate: an over-loaded mage regenerates badly even in a base.
            if (input.MagicMass > input.MaxMagicMass && !input.Alicorn)
            {
                manaResMult -= ManaResPenaltyPerUnit * (input.MagicMass - input.MaxMagicMass);
            }
            if (manaResMult < 0f)
            {
                manaResMult = 0f;
            }

            bool overloaded = penaltiesApply && speedShtr >= 3;
            return new Outcome(speedShtr, maxSpeed, accelMult, jumpMult, noStairs, manaResMult, overloaded);
        }
    }
}
