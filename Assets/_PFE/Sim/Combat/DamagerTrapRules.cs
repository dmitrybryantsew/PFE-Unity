namespace PFE.Systems.Combat
{
    /// <summary>
    /// AS3 <c>UnitDamager</c> (<c>fe/unit/UnitDamager.as</c>) — the trap family that is <i>dormant</i>
    /// until a script wakes it: <c>damshot</c> (a hidden shooter), <c>damgren</c> (a hidden grenade
    /// thrower) and <c>damexpl1</c> (a satchel charge).
    ///
    /// <para><b>Why the rules are here and not in the brain.</b> The three tips differ in exactly two
    /// places — what <c>activate()</c> does, and whether there is a weapon at all — and every number in
    /// the bomb arm is a literal in the oracle (<c>250</c>/<c>1000</c>/<c>200</c>, plus the
    /// <c>Y - 20</c> the blast is anchored at). Those are the kind of values that get "tidied" into a
    /// definition field and silently stop matching the game, so they are constants with citations and a
    /// fixture asserts them. The brain keeps only the wiring.</para>
    /// </summary>
    public static class DamagerTrapRules
    {
        /// <summary>A hidden shooter: <c>Weapon.create</c> from <c>tr</c>, then <c>currentWeapon.attack()</c>.</summary>
        public const int TipShooter = 1;

        /// <summary>A hidden grenade thrower: <c>hgren</c>, <c>och = 3</c>, arcs at the target.</summary>
        public const int TipThrower = 2;

        /// <summary>A satchel charge: no weapon, one explosion, then the unit removes itself.</summary>
        public const int TipBomb = 3;

        /// <summary>
        /// AS3 <c>internal var tipDamager:int = 1</c> (<c>UnitDamager.as:18</c>) — the value an
        /// <c>&lt;un&gt;</c> node that authors no <c>tip</c> leaves in place. Written here so
        /// <c>UnitDefinition.damagerTip</c> can default to the oracle's own number rather than to zero.
        /// </summary>
        public const int DefaultTip = TipShooter;

        /// <summary><c>this.damageExpl = 250</c> — <c>UnitDamager.as:152</c>, tip 3 arm of <c>setWeapon</c>.</summary>
        public const float BombDamage = 250f;

        /// <summary><c>this.destroyExpl = 1000</c> — <c>UnitDamager.as:153</c>. Tile hp per hit, not unit damage.</summary>
        public const float BombDestroyTiles = 1000f;

        /// <summary><c>this.explRadius = 200</c> — <c>UnitDamager.as:154</c>, in AS3 pixels.</summary>
        public const float BombRadiusPixels = 200f;

        /// <summary>
        /// The charge's blast throw strength — AS3 <c>Bullet.iExpl()</c>'s hard-coded
        /// <c>this.otbros = 10</c> (<c>weapon/Bullet.as:698</c>), which every <c>iExpl</c> caller
        /// inherits, including <c>UnitDamager.iExpl()</c> (<c>UnitDamager.as:351</c>).
        ///
        /// <para><b>Not the weapon's <c>@knock</c>.</b> <c>iExpl</c> overwrites whatever the bullet's
        /// constructor set, so the charge pushes at a flat 10 regardless of the satchel's own data —
        /// the same value a mine and a trap blast get.</para>
        /// </summary>
        public const float BombOtbros = 10f;

        /// <summary>
        /// <c>new Bullet(this, X, Y - 20, null, false)</c> — <c>UnitDamager.as:349</c>, the arm taken when
        /// <c>currentWeapon</c> is null (a tip-3 damager never builds one).
        ///
        /// <para><b>The sign is the mirror, not a copy.</b> AS3's Y grows <i>down</i>, so <c>Y - 20</c> is
        /// twenty pixels <b>above</b> the unit's feet. The port's Y grows up, so the same point is
        /// <c>+20</c>. Copying the minus sign would put every blast under the floor.</para>
        /// </summary>
        public const float BombCentreOffsetPixels = 20f;

        /// <summary>
        /// <c>internal function activate()</c> (<c>UnitDamager.as:354-372</c>) opens with
        /// <c>if(this.status != 0 || sost &gt; 1) return;</c> — a damager fires once and a dead one never.
        /// <c>status</c> 0 is the only armed-but-dormant state; 1 means it is already shooting.
        /// </summary>
        public static bool CanActivate(int status) => status == 0;

        /// <summary>
        /// <c>UnitDamager.control()</c>'s only attack gate: <c>if(this.status == 1)</c>
        /// (<c>UnitDamager.as:407</c>). A damager that was never commanded does <b>not</b> shoot — which
        /// is the whole reason it is invisible until a script wakes it.
        /// </summary>
        public static bool Attacks(int status) => status == 1;

        /// <summary>The <c>tipDamager == 3</c> arm: no weapon, one blast, then <c>disarm()</c>.</summary>
        public static bool IsBomb(int tip) => tip == TipBomb;

        /// <summary>Pixels to world units for the blast geometry (1 unit = 100 px — <c>TileQueryConstants</c>).</summary>
        public const float PixelToUnit = 0.01f;

        /// <summary>
        /// The five weapons a tip-1 shooter's <c>tr</c> selects (<c>UnitDamager.as:106-136</c>).
        /// </summary>
        /// <remarks>
        /// <para><c>tr == "0"</c> is not a weapon — it means "roll one" (<c>:108-111</c>:
        /// <c>tr = floor(random() * 5 + 1)</c>), and anything outside 1..5 falls through to
        /// <c>weap = tr</c>, i.e. the value <i>is</i> a weapon id. That fallback is how a placement can
        /// ask for a specific gun by writing <c>tr="rocketlauncher"</c>.</para>
        ///
        /// <para><b>Index 0 is the roll.</b> Kept as a table rather than a switch so the id and the
        /// index cannot drift.</para>
        /// </remarks>
        public static readonly string[] ShooterWeapons =
        {
            null,       // 0 — roll
            "lshot",    // 1
            "hunt",     // 2
            "assr",     // 3
            "dartgun",  // 4
            "flamer"    // 5
        };

        /// <summary>The tip-2 thrower's weapon when <c>tr == "0"</c> (<c>UnitDamager.as:139-141</c>).</summary>
        public const string ThrowerWeapon = "hgren";

        /// <summary>
        /// <c>this.kolammo = this.och = 3</c> — <c>UnitDamager.as:144</c>. A grenade thrower throws
        /// three, then <c>disarm()</c>s itself.
        /// </summary>
        public const int ThrowerBurst = 3;

        /// <summary>
        /// The weapon id a damager equips — AS3 <c>setWeapon</c>'s dispatch
        /// (<c>UnitDamager.as:104-160</c>).
        /// </summary>
        /// <param name="tip">1 shooter, 2 thrower, 3 bomb (no weapon).</param>
        /// <param name="tr">The placement's <c>tr</c>, or <c>"0"</c>/null for "roll one".</param>
        /// <param name="roll">The 1..5 roll to use when <c>tr</c> asks for one — supplied by the caller
        /// so this stays a pure function (the caller owns the RNG service).</param>
        /// <returns>The weapon id, or <c>null</c> for a tip-3 charge, which has no weapon at all.</returns>
        /// <remarks>
        /// <para><b>The tip-1 fallback to <c>lshot</c> is the oracle's, and it is not dead code.</b>
        /// <c>if(currentWeapon == null) currentWeapon = Weapon.create(this,"lshot")</c>
        /// (<c>:160-163</c>) — a row whose <c>tr</c> names a weapon that does not exist still gets a
        /// pistol rather than standing there with nothing.</para>
        /// </remarks>
        public static string ResolveWeaponId(int tip, string tr, int roll)
        {
            if (IsBomb(tip)) return null;

            string key = tr ?? "0";

            if (tip == TipThrower)
            {
                return key == "0" || key.Length == 0 ? ThrowerWeapon : key;
            }

            if (key == "0" || key.Length == 0)
            {
                int index = roll;
                if (index < 1 || index > 5) index = 1;
                return ShooterWeapons[index];
            }

            if (key.Length == 1 && key[0] >= '1' && key[0] <= '5')
            {
                return ShooterWeapons[key[0] - '0'];
            }

            // `else { this.weap = this.tr; }` (:134-137) — an out-of-range digit or a literal id.
            return key;
        }

        /// <summary>
        /// <c>this.kolammo = currentWeapon.holder; this.och = currentWeapon.satsQue; if(och &gt; 1)
        /// och *= 2; if(kolammo == 1) kolammo = 3;</c> — <c>UnitDamager.as:167-176</c>, the tip-1
        /// burst budget.
        /// </summary>
        /// <remarks>
        /// <b><c>satsQue</c> is doubled, and the doubling is the whole reason a shooter fires more than
        /// a couple of shots.</b> The <c>och</c> counter is compared against <c>noch</c>, which counts
        /// <i>shots</i>; <c>satsQue</c> counts <i>bursts</i>, so a three-round burst is six shots. The
        /// <c>kolammo == 1 → 3</c> clamp exists because a single-round weapon would otherwise fall
        /// silent after one shot.
        /// </remarks>
        public static void ResolveShooterBurst(int weaponHolder, int weaponSatsQue,
            out int kolAmmo, out int och)
        {
            kolAmmo = weaponHolder;
            och = weaponSatsQue;
            if (och > 1) och *= 2;
            if (kolAmmo == 1) kolAmmo = 3;
        }

        /// <summary>
        /// <c>control()</c>'s burst bookkeeping (<c>UnitDamager.as:392-405</c>) — the half that runs
        /// after the weapon reports a shot.
        /// </summary>
        /// <returns><c>true</c> when the damager should go back to dormant (<c>noch &gt;= och</c>).</returns>
        public static bool RegisterShot(int shotsFiredSoFar, int och) => shotsFiredSoFar >= och;
    }
}
