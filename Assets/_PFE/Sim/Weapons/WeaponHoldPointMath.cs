using UnityEngine;

namespace PFE.Systems.Weapons
{
    /// <summary>
    /// Which <c>setWeaponPos</c> override a unit runs — i.e. <b>which AS3 class it is</b>.
    ///
    /// <para><b>Why this exists, and why the earlier "only the player overrides it" note was wrong.</b>
    /// <c>grep -n "function setWeaponPos"</c> over the 1016 oracle <c>.as</c> files returns
    /// <b>1 base + 21 overrides</b> (<c>Unit.as:3288</c> plus <c>UnitAlicorn</c>, <c>UnitBossAlicorn</c>,
    /// <c>UnitBossNecr</c>, <c>UnitBossEncl</c>, <c>UnitBossRaider</c>, <c>UnitBossUltra</c>,
    /// <c>UnitDron</c>, <c>UnitEqd</c>, <c>UnitGutsy</c>, <c>UnitMerc</c>, <c>UnitPet</c>,
    /// <c>UnitPlayer</c>, <c>UnitPon</c>, <c>UnitProtect</c>, <c>UnitRaider</c>, <c>UnitRobobrain</c>,
    /// <c>UnitSentinel</c>, <c>UnitSpriteBot</c>, <c>UnitTurret</c>, <c>UnitZombie</c>). The claim
    /// survived because it was never counted — a plausible sentence in a doc comment is not a
    /// measurement.</para>
    ///
    /// <para>The overrides are <b>not</b> cosmetic variants of one rule. They are per-class constants
    /// in Flash pixels, and the base rule is the only one that scales with <c>scY</c>:
    /// <c>UnitRobobrain</c>/<c>UnitProtect</c> lift 40 px, <c>UnitSentinel</c> 90 px,
    /// <c>UnitSpriteBot</c> 1 px, <c>UnitDron</c> uses <c>scY/2</c> plus 40 more on the
    /// <c>tr &gt;= 100</c> mega drone, and <c>UnitGutsy</c> reads a per-animation-frame bone table.
    /// A single fraction of the body cannot express any of them.</para>
    /// </summary>
    public enum WeaponHoldRule
    {
        /// <summary><c>Unit.setWeaponPos</c> — <c>X, Y - scY*0.5</c>. The inherited default.</summary>
        Base = 0,

        /// <summary><c>UnitRobobrain.setWeaponPos</c> (<c>:51-55</c>) — <c>X, Y - 40</c>.</summary>
        Robobrain = 1,

        /// <summary>
        /// <c>UnitProtect.setWeaponPos</c> (<c>:124-127</c>) — <c>X, Y - 40</c>. The same two lines as
        /// <see cref="Robobrain"/>, kept as its own member because it is a different class that happens
        /// to agree: if one of them ever moves, the other must not follow.
        /// </summary>
        Protect = 2,

        /// <summary><c>UnitSentinel.setWeaponPos</c> (<c>:97-101</c>) — <c>X, Y - 90</c>.</summary>
        Sentinel = 3,

        /// <summary><c>UnitSpriteBot.setWeaponPos</c> (<c>:66-70</c>) — <c>X, Y - 1</c>.</summary>
        SpriteBot = 4,

        /// <summary><c>UnitDron.setWeaponPos</c> (<c>:173-181</c>) — <c>X, Y - scY/2</c>.</summary>
        Dron = 5,

        /// <summary>The same, plus the <c>if(tr &gt;= 100) weaponY += 40</c> mega-drone lift (<c>dront</c>).</summary>
        DronHeavy = 6,

        /// <summary>
        /// <c>UnitGutsy.setWeaponPos</c> (<c>:104-111</c>) — a per-animation-frame bone table
        /// (<c>BlitAnim.wPosGutsy</c>, read as <c>wPos[animState][frame]</c>), the same shape
        /// <c>UnitRaider</c>, <c>UnitMerc</c>, <c>UnitAlicorn</c>, <c>UnitEncl</c>, <c>UnitRanger</c>
        /// and <c>UnitZebra</c> use.
        ///
        /// <para><b>The table is transcribed as <see cref="WeaponHoldPointMath.WPosGutsyRows"/></b>
        /// (<c>fe/serv/BlitAnim.as:1162-1402</c>, 40 <c>stay</c> frames + 20 <c>die</c> frames, each an
        /// <c>{x, y, r}</c> entry) and is resolved per frame through
        /// <see cref="WeaponHoldPointMath.TryResolveGutsyHold"/>. This rule member is what tells the
        /// mount to take that route instead of a body constant. A body-only call to
        /// <see cref="WeaponHoldPointMath.ResolveHold"/> has no row, frame or cell geometry to index
        /// the table with and still falls back to <see cref="Base"/> — the honest answer for a
        /// signature that cannot see the animation.</para>
        ///
        /// <para><b>The griffin is the one exception and it does not go through this rule.</b> Its table
        /// (<c>BlitAnim.wPosGriffon1</c>) <i>is</i> imported — <c>GriffinArmMath.WPosGriffon1</c> — but
        /// it is consumed by <c>GriffinArmRig</c>, which publishes the weapon's hold point from the arm's
        /// <c>emit</c> bone through <c>IWeaponHoldPointSource</c>. A <c>merc*</c> unit therefore never
        /// reaches this arm of the switch: its hold point is a bone, not a body constant, and a
        /// per-frame table cannot be expressed here anyway (this signature knows only the body, the
        /// facing and the aim — not the animation frame).</para>
        /// </summary>
        WPosTable = 7,

        /// <summary>
        /// <c>UnitZombie.setWeaponPos</c> (<c>UnitZombie.as:175-179</c>) — <b>the one override that moves
        /// the weapon forward as well as up</b>:
        /// <c>weaponX = X + storona * 30; weaponY = Y - scY * 0.8;</c>.
        ///
        /// <para>It is used by the four variants whose super fires a spit weapon (<c>zombie3</c>
        /// <c>zombivenom</c>, <c>zombie6</c> <c>zombiacid</c>, <c>zombie7</c> <c>zombinecro</c>,
        /// <c>zombie8</c> <c>zombipink</c>) — the plain ghouls never carry one, which is why this rule
        /// had never been needed before.</para>
        /// </summary>
        Zombie = 8,

        /// <summary>
        /// <c>UnitBossUltra.setWeaponPos</c> (<c>UnitBossUltra.as:240-244</c>) — <b>the largest lift of
        /// any override</b>:
        /// <code>
        /// weaponX = vis.x;
        /// weaponY = vis.y - 110;
        /// </code>
        ///
        /// <para><b>110 px, not a fraction of the body.</b> The Ultra Sentinel is a floating chassis
        /// roughly 200 px tall whose gatling sits at shoulder height, well above the
        /// <c>scY * 0.5</c> the base rule would give it (100 px) and above the <c>UnitSentinel</c>
        /// 90 px it resembles. Reading <c>vis</c> rather than <c>X</c>/<c>Y</c> changes nothing in the
        /// port — the visual child is parented at the body origin — so this resolves to
        /// <c>feetY + 1.1</c> units and the body's X.</para>
        /// </summary>
        BossUltra = 9
    }

    /// <summary>
    /// Where a held weapon sits, as a pure function of the owner's body and the cursor — the port of
    /// AS3 <c>UnitPlayer.setWeaponPos</c> (<c>UnitPlayer.as:3514-3585</c>) and the base
    /// <c>Unit.setWeaponPos</c> (<c>Unit.as:3288-3294</c>).
    ///
    /// <para><b>Why this exists.</b> The shipped rig put the weapon on a fixed marker child at local
    /// <c>(1, 1)</c> — one unit right and one unit up from the character's feet. The character is
    /// <c>0.7</c> units tall, so the gun was drawn about <c>0.65</c> units above its own head. That is
    /// the reported "levitation". AS3 has no such marker: the hold point is <i>derived</i> every frame
    /// from the owner's body box and where the cursor is, which is what makes the weapon rise and fall
    /// with the character and reach out when you aim past its snout.</para>
    ///
    /// <para><b>The axis flip is the whole trick.</b> Flash's y grows downwards, so AS3 writes
    /// <c>weaponY = Y - scY * 0.7</c> and means "0.7 of a body-height <i>above</i> the feet". Unity's
    /// y grows upwards and the unit's transform sits on its feet (<c>RoomUnitSpawner.cs:330</c> puts
    /// the collider at <c>+height/2</c> so the box spans feet-to-head), so the same point is
    /// <c>feetY + scY * 0.7</c>. Every literal below is transcribed from the oracle and then flipped
    /// once, here, rather than being pre-negated at each call site.</para>
    ///
    /// <para><b>Unity-free on purpose.</b> Everything takes and returns plain <see cref="Vector2"/>
    /// numbers — no <c>Transform</c>, no <c>MonoBehaviour</c> — so the rule can be executed and pinned
    /// offline, the way <c>UnitSweepMath</c> and <c>UnitSpriteAnchor</c> are.</para>
    /// </summary>
    public static class WeaponHoldPointMath
    {
        /// <summary>
        /// Flash pixels per Unity unit. The oracle's magic numbers (<c>15</c>, <c>40</c>) are pixel
        /// distances and only mean anything once divided by this.
        /// </summary>
        public const float FlashPixelsPerUnit = 100f;

        /// <summary>AS3's <c>scY * 0.7</c> — the normal hold height, 70% of a body up from the feet.</summary>
        public const float NormalHoldHeightFraction = 0.7f;

        /// <summary>
        /// AS3's <c>scY * 0.4</c> — the <c>tip == 1</c> hold height. <c>tip</c> 1 is the punch/kick
        /// family, held lower than a gun.
        /// </summary>
        public const float PunchHoldHeightFraction = 0.4f;

        /// <summary>AS3's base-class <c>scY * 0.5</c> — the fallback for a unit with <c>krep</c>.</summary>
        public const float FallbackHoldHeightFraction = 0.5f;

        /// <summary>AS3's <c>weaponY -= 40</c> — the weapon-up lift, in Flash pixels.</summary>
        public const float WeaponUpLiftPixels = 40f;

        /// <summary>
        /// <c>UnitZombie.setWeaponPos</c>'s <c>storona * 30</c> — how far in front of the body centre the
        /// spit weapon is held, in Flash pixels (<c>UnitZombie.as:177</c>).
        /// </summary>
        public const float ZombieHoldAheadPixels = 30f;

        /// <summary>
        /// <c>UnitZombie.setWeaponPos</c>'s <c>scY * 0.8</c> — the spit weapon's height as a fraction of
        /// the body (<c>UnitZombie.as:178</c>). Higher than the base rule's 0.5 because the mouth is
        /// where a spit comes from.
        /// </summary>
        public const float ZombieHoldHeightFraction = 0.8f;

        /// <summary>AS3's <c>weaponX + storona * 15</c> — how far ahead the wall probe looks, in Flash pixels.</summary>
        public const float WallProbeAheadPixels = 15f;

        /// <summary>
        /// Everything the rule reads. A struct rather than a long parameter list because the oracle's
        /// branch reads the owner twice and the aim once, and positional <c>bool</c> arguments at a
        /// call site are unreadable.
        ///
        /// <para>Defaults describe the shipped player: <c>littlepip</c> is <c>0.5 × 0.7</c>, carries no
        /// <c>krep</c> (<c>weaponKrep == 0</c>, which is what selects the derived branch at all), and
        /// is not on a staircase, not standing with the weapon raised, and not mid weapon-swap.</para>
        /// </summary>
        public struct Inputs
        {
            /// <summary>Owner's world X. AS3 <c>X</c>; the body box's horizontal centre.</summary>
            public float OwnerX;

            /// <summary>
            /// Owner's world Y <b>at the feet</b>. AS3 <c>Y</c> — the oracle's origin is the feet
            /// (<c>Unit.as:1875-1878</c>: <c>Y2 = Y</c> is the box's bottom), and the port keeps the
            /// same convention, so this is <c>UnitController.FeetWorldY</c> — the unit's own
            /// transform position, not its collider's lower edge.
            /// </summary>
            public float OwnerFeetY;

            /// <summary>Body width in world units. AS3 <c>scX</c>.</summary>
            public float BodyWidth;

            /// <summary>Body height in world units. AS3 <c>scY</c>.</summary>
            public float BodyHeight;

            /// <summary>Facing: <c>+1</c> right, <c>-1</c> left. AS3 <c>storona</c>.</summary>
            public float FacingSign;

            /// <summary>Cursor / aim world X. AS3 <c>celX</c>.</summary>
            public float AimX;

            /// <summary>
            /// AS3 <c>tip</c> — the weapon family. <c>1</c> is the punch/kick hold height; every other
            /// value takes the normal one. Also gates the weapon-swap override (<c>tip != 5</c>).
            /// </summary>
            public int Tip;

            /// <summary>
            /// AS3 <c>weaponKrep</c> — the owner's <c>krep</c> attribute, defaulting to <c>0</c>.
            /// Non-zero sends the whole rule to the base-class fallback, so this is the branch selector,
            /// not a tuning knob.
            /// </summary>
            public float WeaponKrep;

            /// <summary>
            /// AS3 <c>isLaz</c> — the <b>stair direction</b> the owner is standing on: <c>0</c> for
            /// level ground, <c>±1</c> on a slope. Assigned at <c>Unit.as:2604</c>
            /// (<c>isLaz = storona = tile.stair</c>) and tested for truthiness here.
            ///
            /// <para>Despite the name it is not a laser sight: on a staircase the oracle pins the
            /// weapon to the body and suppresses the reach-out, so a unit climbing does not poke its
            /// gun into the step in front of it.</para>
            /// </summary>
            public bool OnStairs;

            /// <summary>AS3 <c>stay</c> — the owner is standing still. Half of the weapon-up gate.</summary>
            public bool Stay;

            /// <summary>AS3 <c>weapUp</c> — the owner has the weapon raised. Half of the weapon-up gate.</summary>
            public bool WeaponUp;

            /// <summary>
            /// AS3 <c>work == "change" &amp;&amp; t_work &gt; changeWeaponTime3</c> — the swap animation has
            /// reached its "holstered" phase, so the weapon drops to the base hold while it is swapped.
            /// </summary>
            public bool SwappingWeapon;
        }

        /// <summary>AS3 <c>UnitRobobrain</c>/<c>UnitProtect</c>: <c>weaponY = Y - 40</c>, in Flash pixels.</summary>
        public const float RobobrainHoldLiftPixels = 40f;

        /// <summary>AS3 <c>UnitSentinel</c>: <c>weaponY = Y - 90</c>, in Flash pixels.</summary>
        public const float SentinelHoldLiftPixels = 90f;

        /// <summary>AS3 <c>UnitSpriteBot</c>: <c>weaponY = Y - 1</c>, in Flash pixels.</summary>
        public const float SpriteBotHoldLiftPixels = 1f;

        /// <summary>AS3 <c>UnitDron</c>'s <c>if(tr &gt;= 100) weaponY += 40</c>, in Flash pixels.</summary>
        public const float DronHeavyExtraLiftPixels = 40f;

        /// <summary>
        /// AS3 <c>UnitBossUltra</c>: <c>weaponY = vis.y - 110</c>, in Flash pixels
        /// (<c>UnitBossUltra.as:243</c>). The tallest hold point in the roster.
        /// </summary>
        public const float BossUltraHoldLiftPixels = 110f;

        // ── Gutsy — BlitAnim.wPosGutsy ────────────────────────────────────────────────────────

        /// <summary>
        /// One cell of <c>BlitAnim.wPosGutsy</c>: cell-pixel position (y <b>down</b>) and the
        /// companion <c>weaponR</c> angle in degrees.
        /// </summary>
        public readonly struct WPosFrame
        {
            public readonly int X;
            public readonly int Y;
            public readonly float R;

            public WPosFrame(int x, int y, float r)
            {
                X = x;
                Y = y;
                R = r;
            }
        }

        /// <summary>
        /// <c>BlitAnim.wPosGutsy</c> (<c>fe/serv/BlitAnim.as:1162-1402</c>), transcribed verbatim.
        /// Indexed <c>[sheet row][frame]</c>: row 0 is the 40-frame <c>stay</c> loop, row 1 the
        /// 20-frame <c>die</c> clip. Values are cell pixels with y down.
        /// </summary>
        public static readonly WPosFrame[][] WPosGutsyRows =
        {
            // row 0 — stay (40 frames)
            new[]
            {
                new WPosFrame(101, 94, 160), new WPosFrame(101, 93, 160), new WPosFrame(100, 92, 160), new WPosFrame(100, 92, 160),
                new WPosFrame(100, 91, 160), new WPosFrame(100, 91, 160), new WPosFrame(99, 90, 160), new WPosFrame(99, 90, 160),
                new WPosFrame(99, 89, 160), new WPosFrame(99, 89, 160), new WPosFrame(98, 88, 160), new WPosFrame(98, 88, 160),
                new WPosFrame(98, 87, 160), new WPosFrame(98, 86, 160), new WPosFrame(97, 86, 160), new WPosFrame(97, 85, 160),
                new WPosFrame(97, 85, 160), new WPosFrame(96, 84, 160), new WPosFrame(96, 84, 160), new WPosFrame(96, 83, 160),
                new WPosFrame(96, 84, 160), new WPosFrame(96, 84, 160), new WPosFrame(97, 85, 160), new WPosFrame(97, 85, 160),
                new WPosFrame(97, 86, 160), new WPosFrame(97, 86, 160), new WPosFrame(98, 87, 160), new WPosFrame(98, 87, 160),
                new WPosFrame(98, 88, 160), new WPosFrame(98, 88, 160), new WPosFrame(99, 89, 160), new WPosFrame(99, 89, 160),
                new WPosFrame(99, 90, 160), new WPosFrame(99, 90, 160), new WPosFrame(100, 91, 160), new WPosFrame(100, 91, 160),
                new WPosFrame(100, 92, 160), new WPosFrame(100, 92, 160), new WPosFrame(100, 93, 160), new WPosFrame(101, 93, 160),
            },

            // row 1 — die (20 frames)
            new[]
            {
                new WPosFrame(101, 94, 160), new WPosFrame(100, 95, 158), new WPosFrame(99, 96, 157), new WPosFrame(98, 97, 155),
                new WPosFrame(97, 98, 154), new WPosFrame(96, 98, 152), new WPosFrame(95, 99, 151), new WPosFrame(95, 100, 151),
                new WPosFrame(94, 100, 150), new WPosFrame(92, 101, 143), new WPosFrame(90, 101, 136), new WPosFrame(88, 102, 129),
                new WPosFrame(87, 102, 123), new WPosFrame(85, 103, 116), new WPosFrame(83, 104, 109), new WPosFrame(81, 104, 102),
                new WPosFrame(79, 105, 95), new WPosFrame(77, 105, 88), new WPosFrame(76, 106, 82), new WPosFrame(74, 106, 75),
            },
        };

        /// <summary>
        /// Resolve a row/frame pair into <see cref="WPosGutsyRows"/>. The frame is clamped to the
        /// row's own length, the same tolerance
        /// <c>AlicornBossWPosRules.TryResolveCell</c> and <c>GriffinArmMath.TryResolveWPos</c> use.
        /// </summary>
        public static bool TryResolveWPosGutsy(int row, int frame, out WPosFrame entry)
        {
            entry = default;
            if (row < 0 || row >= WPosGutsyRows.Length) return false;

            WPosFrame[] frames = WPosGutsyRows[row];
            if (frames == null || frames.Length == 0) return false;

            int clamped = frame < 0 ? 0 : (frame >= frames.Length ? frames.Length - 1 : frame);
            entry = frames[clamped];
            return true;
        }

        /// <summary>
        /// <c>UnitGutsy.setWeaponPos</c> (<c>UnitGutsy.as:104-111</c>), the row/frame arm:
        /// <code>
        /// obj = this.wPos[anims[animState].id][Math.floor(anims[animState].f)];
        /// weaponX = X + (obj.x + visBmp.x) * storona;
        /// weaponY = Y + obj.y + visBmp.y;
        /// weaponR = obj.r;
        /// </code>
        /// <para><c>visBmp</c> is <c>Unit.as:2844-2859</c>'s bitmap offset, and the y pair is flipped
        /// once from AS3's y-down cell space into the port's y-up room pixels.</para>
        /// </summary>
        public static Vector2 ResolveWPosGutsyHold(
            float ownerX,
            float feetY,
            float facingSign,
            Vector2Int cellSize,
            Vector2Int registrationPoint,
            in WPosFrame entry,
            out float rotationDeg)
        {
            float visBmpX = registrationPoint.x >= 0 ? -registrationPoint.x : -cellSize.x * 0.5f;
            float visBmpY = registrationPoint.y >= 0 ? -registrationPoint.y : -cellSize.y + 10f;
            float storona = facingSign >= 0f ? 1f : -1f;

            rotationDeg = entry.R;

            return new Vector2(
                ownerX + (entry.X + visBmpX) * storona / FlashPixelsPerUnit,
                feetY - (entry.Y + visBmpY) / FlashPixelsPerUnit);
        }

        /// <summary>Resolve the row/frame hold point and rotation in one call.</summary>
        public static bool TryResolveWPosGutsyHold(
            float ownerX,
            float feetY,
            float facingSign,
            Vector2Int cellSize,
            Vector2Int registrationPoint,
            int row,
            int frame,
            out Vector2 holdPoint,
            out float rotationDeg)
        {
            holdPoint = new Vector2(ownerX, feetY);
            rotationDeg = 0f;

            if (!TryResolveWPosGutsy(row, frame, out WPosFrame entry)) return false;

            holdPoint = ResolveWPosGutsyHold(
                ownerX, feetY, facingSign, cellSize, registrationPoint, in entry, out rotationDeg);
            return true;
        }

        /// <summary>
        /// AS3 base <c>Unit.setWeaponPos</c> (<c>Unit.as:3288-3294</c>) — the hold point for a unit that
        /// overrides nothing.
        ///
        /// <code>
        /// weaponX = X;
        /// weaponY = Y - scY * 0.5;
        /// </code>
        ///
        /// <para><b>Prefer <see cref="ResolveHold"/>, which dispatches on
        /// <see cref="WeaponHoldRule"/>.</b> This method is that dispatch's <c>Base</c> arm, and calling
        /// it for a class that overrides <c>setWeaponPos</c> is the bug it was introduced to fix — see
        /// <see cref="WeaponHoldRule"/> for the 21 overrides.</para>
        ///
        /// <para><b>The bug this closes.</b> <c>EnemyWeaponMount</c> called
        /// <see cref="Resolve"/> without setting <c>WeaponKrep</c>, so it took the
        /// <c>WeaponKrep == 0</c> branch — which is the <i>player's</i> derived rule. A robot aiming at
        /// a player 500 px away always satisfies <c>celX &gt; X2</c>, so its gun was pushed a full body
        /// width sideways (<c>weaponX = X + scX*storona</c>) and held at <c>scY * 0.7</c> instead of
        /// <c>scY * 0.5</c>. For <c>protect</c> (<c>sX 60</c>, <c>sY 70</c>) that is 60 px right and
        /// 14 px high — the reported "weapon is kinda misplaced". Its own rule is neither of those: it
        /// is a flat <c>Y - 40</c>.</para>
        ///
        /// <para><b>Not a <c>krep</c> question.</b> <c>weaponKrep</c> only selects a branch <i>inside
        /// the player's override</i>; an NPC never reaches it, so passing the owner's <c>krep</c> here
        /// would be modelling a branch that does not exist for this class.</para>
        /// </summary>
        /// <param name="ownerX">Owner's world X — AS3 <c>X</c>, the body box's centre.</param>
        /// <param name="feetY">Owner's world Y at the feet — AS3 <c>Y</c>.</param>
        /// <param name="bodyHeight">Body height in world units — AS3 <c>scY</c>.</param>
        public static Vector2 ResolveBaseHold(float ownerX, float feetY, float bodyHeight)
            => ResolveHold(WeaponHoldRule.Base, ownerX, feetY, bodyHeight);

        /// <summary>
        /// Resolve the hold point for a unit that is <b>not</b> the player, dispatching on the
        /// <c>setWeaponPos</c> override its AS3 class carries.
        /// </summary>
        /// <remarks>
        /// <para>Every arm is a transcription, then flipped once: AS3 writes <c>Y - n</c> with y running
        /// <i>down</i>, the port's y runs up, so each becomes <c>feetY + n/100</c>.</para>
        ///
        /// <para><see cref="WeaponHoldRule.WPosTable"/> — the Gutsy's per-frame bone table — has no
        /// frame index, cell geometry or registration point in this signature, so it resolves as
        /// <see cref="WeaponHoldRule.Base"/> here. Its real resolution is
        /// <see cref="TryResolveWPosGutsyHold"/>, which <c>EnemyWeaponMount</c> calls per tick with the
        /// owner's animator row/frame. Keeping the body-only fallback for this overload means a
        /// caller with no animation still gets a sane hold rather than a fabricated frame-0 pose.</para>
        /// </remarks>
        /// <param name="rule">The AS3 class's override. See <see cref="WeaponHoldRule"/>.</param>
        /// <param name="ownerX">Owner's world X — AS3 <c>X</c>.</param>
        /// <param name="feetY">Owner's world Y at the feet — AS3 <c>Y</c>.</param>
        /// <param name="bodyHeight">Body height in world units — AS3 <c>scY</c>. Read by the
        /// <c>Base</c>, <c>Dron</c> and <c>Zombie</c> arms; the fixed-offset arms ignore it.</param>
        /// <param name="facingSign">
        /// AS3 <c>storona</c> — <c>+1</c>/<c>-1</c>, or <c>0</c> when the caller does not know it. Only
        /// <see cref="WeaponHoldRule.Zombie"/> reads it (its override offsets X by
        /// <c>storona * 30</c>); every other arm is symmetric, so the default of 0 keeps their results
        /// byte-identical.
        /// </param>
        public static Vector2 ResolveHold(
            WeaponHoldRule rule,
            float ownerX,
            float feetY,
            float bodyHeight,
            float facingSign = 0f)
        {
            float liftPixels;
            float aheadPixels = 0f;
            switch (rule)
            {
                case WeaponHoldRule.Robobrain:
                case WeaponHoldRule.Protect:
                    liftPixels = RobobrainHoldLiftPixels;
                    break;

                case WeaponHoldRule.Sentinel:
                    liftPixels = SentinelHoldLiftPixels;
                    break;

                case WeaponHoldRule.SpriteBot:
                    liftPixels = SpriteBotHoldLiftPixels;
                    break;

                case WeaponHoldRule.Dron:
                    // `weaponY = Y - scY / 2` — the one override that agrees with the base rule.
                    liftPixels = bodyHeight * 0.5f * FlashPixelsPerUnit;
                    break;

                case WeaponHoldRule.DronHeavy:
                    // The same, then `if(tr >= 100) weaponY += 40` — a DOWNWARD nudge in Flash (y grows
                    // down), i.e. the mega drone holds its gun 40 px LOWER, not higher. Flipped once:
                    // the port subtracts it.
                    liftPixels = bodyHeight * 0.5f * FlashPixelsPerUnit - DronHeavyExtraLiftPixels;
                    break;

                case WeaponHoldRule.Zombie:
                    // `weaponX = X + storona * 30; weaponY = Y - scY * 0.8;` (UnitZombie.as:177-178).
                    // The X half is the reason this overload grew a facing parameter: every other
                    // override is symmetric, so an X offset had nowhere to be expressed.
                    liftPixels = bodyHeight * ZombieHoldHeightFraction * FlashPixelsPerUnit;
                    aheadPixels = (facingSign >= 0f ? 1f : -1f) * ZombieHoldAheadPixels;
                    break;

                case WeaponHoldRule.BossUltra:
                    // `weaponX = vis.x; weaponY = vis.y - 110;` (UnitBossUltra.as:242-243).
                    liftPixels = BossUltraHoldLiftPixels;
                    break;

                case WeaponHoldRule.Base:
                case WeaponHoldRule.WPosTable:
                default:
                    liftPixels = bodyHeight * FallbackHoldHeightFraction * FlashPixelsPerUnit;
                    break;
            }

            return new Vector2(
                ownerX + aheadPixels / FlashPixelsPerUnit,
                feetY + liftPixels / FlashPixelsPerUnit);
        }

        /// <summary>
        /// Resolve the hold point in world units.
        /// </summary>
        /// <param name="inputs">Owner body, facing and aim. See <see cref="Inputs"/>.</param>
        /// <param name="isSolidAt">
        /// Whether a solid tile covers a world-space point — AS3's <c>loc.getAbsTile(x, y).phis == 1</c>.
        /// Pass <c>null</c> when the caller has no tile map: the oracle's clamps then never fire, which
        /// is what AS3 does in a room with no walls at the probe points. The clamps only pull the weapon
        /// back from a wall it would otherwise poke into, so omitting them is a visible-at-the-wall
        /// difference and nothing else.
        /// </param>
        public static Vector2 Resolve(in Inputs inputs, System.Func<Vector2, bool> isSolidAt = null)
        {
            float ownerX = inputs.OwnerX;
            float feetY  = inputs.OwnerFeetY;
            float scX    = inputs.BodyWidth;
            float scY    = inputs.BodyHeight;
            float storona = inputs.FacingSign >= 0f ? 1f : -1f;

            float weaponX;
            float weaponY;

            if (inputs.WeaponKrep == 0f)
            {
                // ── AS3: the body box's edges, `X1 = X - scX/2` / `X2 = X + scX/2` ──
                float x1 = ownerX - scX * 0.5f;
                float x2 = ownerX + scX * 0.5f;

                // AS3: `if(storona > 0 && celX > X2 || storona < 0 && celX < X1) weaponX = X + scX * storona;`
                // The gun only leaves the body once the cursor is past the snout, and then by a whole
                // body width. Written as two positive tests so it reads like the oracle rather than as
                // a single signed comparison.
                bool cursorPastSnout = storona > 0f ? inputs.AimX > x2 : inputs.AimX < x1;
                weaponX = cursorPastSnout ? ownerX + scX * storona : ownerX;

                // AS3: a unit on a staircase holds the weapon against the body (isLaz != 0).
                if (inputs.OnStairs)
                    weaponX = ownerX;

                // Hold height. AS3 assigns weaponY *after* the clamps below, so the clamps read the
                // previous frame's height. Computed first here instead: the oracle's ordering is a
                // stale read, and reproducing it would make the result depend on call history for a
                // difference of nothing — the two heights only diverge on the frame `tip` changes.
                weaponY = feetY + scY * (inputs.Tip == 1
                    ? PunchHoldHeightFraction
                    : NormalHoldHeightFraction);

                // AS3: `if(loc.getAbsTile(weaponX,weaponY).phis == 1 || loc.getAbsTile(weaponX + storona*15,weaponY).phis == 1) weaponX = X;`
                // Probe the hold point and a point 15 px further out; either being solid pulls the
                // weapon back onto the body.
                if (isSolidAt != null)
                {
                    float ahead = storona * (WallProbeAheadPixels / FlashPixelsPerUnit);
                    if (isSolidAt(new Vector2(weaponX, weaponY)) ||
                        isSolidAt(new Vector2(weaponX + ahead, weaponY)))
                    {
                        weaponX = ownerX;
                    }
                }

                // AS3: `if(stay && this.weapUp) if(getTile(... weaponY - 40 ...).phis != 1) weaponY -= 40;`
                // Weapon-up lifts the gun 40 px, unless there is a ceiling to bump into.
                if (inputs.Stay && inputs.WeaponUp)
                {
                    float lifted = weaponY + WeaponUpLiftPixels / FlashPixelsPerUnit;
                    if (isSolidAt == null || !isSolidAt(new Vector2(weaponX, lifted)))
                        weaponY = lifted;
                }
            }
            else
            {
                // AS3 base `Unit.setWeaponPos`: a unit with `krep` gets the flat waist-height hold.
                weaponX = ownerX;
                weaponY = feetY + scY * FallbackHoldHeightFraction;
            }

            // AS3: `if(this.work == "change" && this.t_work > this.changeWeaponTime3 && tip != 5)`
            // — mid-swap the weapon drops to the base hold, whatever the branch above decided.
            if (inputs.SwappingWeapon && inputs.Tip != 5)
            {
                weaponX = ownerX;
                weaponY = feetY + scY * FallbackHoldHeightFraction;
            }

            return new Vector2(weaponX, weaponY);
        }

        /// <summary>
        /// The owner's <b>magic / horn</b> mount: AS3 takes the muzzle bone's tip through
        /// <c>localToGlobal</c> and falls back to the body when that point is inside a wall
        /// (<c>UnitPlayer.as:3561-3584</c>).
        ///
        /// <para><b>The <c>catch</c> branch, not the whole rule.</b> It answers "what if there is no
        /// bone" — which is the oracle's own answer whenever the lookup throws. The <c>try</c> branch,
        /// which is what actually fires in play, is <see cref="ResolveMagicHorn"/>; this method is its
        /// wall-guard target and its no-rig fallback. It is deliberately separate from
        /// <see cref="Resolve"/>: the two are independent assignments in AS3, and the magic fallback is
        /// <c>Y - 35</c>/<c>Y - 75</c> px rather than any fraction of the body.</para>
        /// </summary>
        /// <param name="ownerX">Owner's world X.</param>
        /// <param name="ownerFeetY">Owner's world Y at the feet.</param>
        /// <param name="bodyHeight">AS3 <c>scY</c>, used by the <c>catch</c> fallback.</param>
        /// <param name="isSitting">AS3 <c>isSit</c> — seated owners use the shorter 35 px drop.</param>
        /// <param name="blocked">
        /// Whether the bone point was inside a solid tile. Callers with no rig pass <c>false</c>, which
        /// reproduces the oracle's <c>try</c> path failing straight to the <c>catch</c>.
        /// </param>
        public static Vector2 ResolveMagicFallback(float ownerX, float ownerFeetY, float bodyHeight,
                                                   bool isSitting = false, bool blocked = false)
        {
            if (!blocked)
                return new Vector2(ownerX, ownerFeetY + bodyHeight * FallbackHoldHeightFraction);

            // AS3: `magicY = Y - 35` seated, `Y - 75` standing (Flash y, so both are lifts).
            float dropPx = isSitting ? 35f : 75f;
            return new Vector2(ownerX, ownerFeetY + dropPx / FlashPixelsPerUnit);
        }

        /// <summary>
        /// The owner's magic / horn point, given the rig's <c>konec</c> bone — the <b><c>try</c>
        /// branch</b> of <c>UnitPlayer.as:3561-3584</c>, which <see cref="ResolveMagicFallback"/>
        /// alone never reached:
        ///
        /// <code>
        /// p = new Point(vis.osn.body.head.morda.konec.x, vis.osn.body.head.morda.konec.y);
        /// p = vis.osn.body.head.morda.localToGlobal(p);
        /// p = vis.parent.globalToLocal(p);
        /// magicX = p.x;  magicY = p.y;
        /// if(loc.getAbsTile(magicX,magicY).phis == 1) { magicY = isSit ? Y - 35 : Y - 75; }
        /// </code>
        ///
        /// <para><b>This is the point magic fires from.</b> <c>Weapon.actions()</c> snaps a
        /// <c>tip==5</c> weapon to <c>owner.magicX/magicY</c> (<c>Weapon.as:1070-1074</c>) and
        /// <c>getBulXY()</c> then finds no <c>emit</c> child on a magic symbol, so the round leaves
        /// from <i>this</i> point — the horn tip, not the body. Using the fallback as if it were the
        /// answer put every spell at chest height in front of the player.</para>
        ///
        /// <para><b>Why the wall guard is not cosmetic.</b> A horn poking into a ceiling or a corner
        /// is a normal standing position, and a round spawned inside a solid tile detonates on the
        /// spot. AS3 drops the point to <c>Y - 35</c>/<c>Y - 75</c> px above the feet — the same two
        /// numbers <see cref="ResolveMagicFallback"/> uses — and that is the only difference between
        /// the two branches.</para>
        /// </summary>
        /// <param name="bonePoint">The <c>konec</c> bone in world space, from the rig.</param>
        /// <param name="ownerX">Owner's world X — the guarded point's column.</param>
        /// <param name="ownerFeetY">Owner's world Y at the feet.</param>
        /// <param name="bodyHeight">AS3 <c>scY</c>; unused on this path, kept for signature symmetry.</param>
        /// <param name="isSitting">AS3 <c>isSit</c> — seated owners use the shorter 35 px drop.</param>
        /// <param name="isSolidAt">
        /// Tile predicate, or <c>null</c> for "no room reference" — the state the loadout is in today,
        /// exactly as <see cref="Resolve"/> documents for its own two clamps. A null predicate means
        /// the guard never fires, which is the open-ground behaviour.
        /// </param>
        public static Vector2 ResolveMagicHorn(Vector2 bonePoint, float ownerX, float ownerFeetY,
                                               float bodyHeight, bool isSitting = false,
                                               System.Func<Vector2, bool> isSolidAt = null)
        {
            if (isSolidAt == null || !isSolidAt(bonePoint))
                return bonePoint;

            return ResolveMagicFallback(ownerX, ownerFeetY, bodyHeight, isSitting, blocked: true);
        }
    }
}
