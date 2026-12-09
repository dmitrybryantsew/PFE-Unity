using System;
using PFE.Systems.Map.TileQuery;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// One candidate unit's contribution to a trigger's scan — the fields <c>UnitTrigger.control</c>'s
    /// filter reads, collected so the rule can be pinned without a scene.
    /// </summary>
    /// <remarks>
    /// <para><b>Why a struct and not seven parameters.</b> <see cref="TrapTriggerRules.IsCandidate"/>
    /// has to reproduce a six-clause predicate; as positional bools a caller can swap two of them and
    /// still compile, and the failure would be "traps ignore the player" with nothing pointing at the
    /// call site. Named fields make a mis-ordered argument impossible.</para>
    ///
    /// <para><b>What is deliberately absent.</b> AS3's <c>isMeet</c> (<c>Unit.as:4522-4525</c>) also
    /// tests <c>!param1.disabled</c> and <c>!param1.trigDis</c>. The port has no writer for either:
    /// <c>disabled</c> is set only on death and on a <c>dis</c> placement (both of which
    /// <see cref="Alive"/> already covers), and <c>trigDis</c> is written only by <c>checkTrig</c> in
    /// <c>UnitEncl</c>/<c>UnitMerc</c>, neither of which has a ported controller. Adding two
    /// permanently-false fields would be a read with no writer — the exact shape this project keeps
    /// finding behind "the flag was there, nothing set it".</para>
    /// </remarks>
    public readonly struct TriggerCandidate
    {
        public readonly bool Alive;
        public readonly bool SameFaction;
        public readonly int ActivateTrap;
        public readonly float Mass;
        public readonly bool Grounded;

        public TriggerCandidate(bool alive, bool sameFaction, int activateTrap, float mass, bool grounded)
        {
            Alive = alive;
            SameFaction = sameFaction;
            ActivateTrap = activateTrap;
            Mass = mass;
            Grounded = grounded;
        }
    }

    /// <summary>
    /// One trigger row's authored <c>&lt;un&gt;</c> values, resolved — what
    /// <c>UnitTrigger.getXmlParam</c> ends up holding after the id fallback in
    /// <see cref="TrapTriggerRules.ResolveProfile"/>.
    /// </summary>
    public readonly struct TriggerProfile
    {
        /// <summary>AS3 <c>UnitTrigger.res</c> — the companion gun's unit id, <c>"noise"</c> for the
        /// alarm-only row, or empty when the row has no gun of its own.</summary>
        public readonly string Res;

        /// <summary>AS3 <c>UnitTrigger.one</c> — fires once, then never re-arms.</summary>
        public readonly bool One;

        /// <summary>AS3 <c>trapL == 1</c> — the light-trap class (<c>trigplate</c> only).</summary>
        public readonly bool Plate;

        /// <summary>AS3 <c>UnitTrigger.sndAct</c> — the activation voice, or null.</summary>
        public readonly string SoundAct;

        public TriggerProfile(string res, bool one, bool plate, string soundAct)
        {
            Res = res;
            One = one;
            Plate = plate;
            SoundAct = soundAct;
        }
    }

    /// <summary>
    /// AS3 <c>UnitTrigger</c>'s decision half — <c>setArea</c>/<c>areaTest</c> (<c>:415-458</c>),
    /// the <c>control()</c> scan cadence and filter (<c>:478-510</c>), and the <c>trapL</c> rule.
    ///
    /// <para><b>Why this file exists.</b> The port's trigger was a one-liner: <c>if (target != null
    /// &amp;&amp; distance &lt;= 50) { Armed = false; Budilo(1200); }</c>. That is not the oracle's
    /// trigger in four separate ways, and each one is invisible from the outside:</para>
    /// <list type="bullet">
    /// <item><description><b>It tested the wrong thing.</b> The oracle does not ask "is the player
    /// near"; it walks <b>every</b> unit in the room and asks whether that unit's body box overlaps
    /// the trigger's <i>own authored area</i> — a 10×10 box 20..30 px above the feet for the laser and
    /// the tripwire, a 40×1 line for the plate, the trigger's whole body box for the can stack. A
    /// <c>triglaser</c> mounted on a ceiling therefore fires when you jump through its beam, not when
    /// you stand under it, and the port could never express that.</description></item>
    /// <item><description><b>It only ever saw one unit.</b> <c>EnemyBlackboard.TargetUnit</c> is the
    /// single nearest hostile — so a trap could never be set off by a <i>neutral</i> or by a second
    /// raider, and a trigger whose <c>allid</c> pairs it with a hidden <c>damshot</c> in the same room
    /// could never fire that gun.</description></item>
    /// <item><description><b>It latched forever.</b> The oracle re-arms on the next scan when nothing
    /// is inside the area any more (<c>:497-500</c>) — unless the row authors <c>one='1'</c>. A
    /// <c>triglaser</c> is meant to fire again and again; a <c>trigridge</c> is meant to fire once.</description></item>
    /// <item><description><b>It scanned every tick.</b> The oracle runs the sweep on <c>aiN % 5</c>,
    /// starting from a random phase (<c>:48</c>), so the cost is a fifth and neighbouring traps are
    /// staggered.</description></item>
    /// </list>
    ///
    /// <para><b>Unity-free on purpose.</b> No <c>UnityEngine</c> type appears in any signature, so an
    /// offline harness can link this file as source and pin the geometry against the oracle's
    /// arithmetic — the same contract <c>AreaPortRules</c> and <c>RoomStateRules</c> hold to.</para>
    ///
    /// <para><b>Coordinates.</b> Every rectangle here is in <b>room-local pixels, y-up</b>, because
    /// that is what <c>UnitController.RoomLocalBoundsPixels</c> returns. AS3 measures Y <b>down</b>
    /// from the ceiling, so the three literals below that AS3 writes as subtractions
    /// (<c>Y - 30</c>, <c>Y - 20</c>, <c>Y - 1</c>) become additions. Getting that sign wrong is not a
    /// crash: it puts the beam <i>under the floor</i>, where nothing walks, which is the failure mode
    /// this project already fixed once in <c>MineObject.Scan</c>.</para>
    /// </summary>
    public static class TrapTriggerRules
    {
        /// <summary>AS3 <c>UnitTrigger.aiN % 5</c> (<c>:478</c>) — the sweep runs on one tick in five.</summary>
        public const int ScanIntervalTicks = 5;

        /// <summary>AS3 <c>UnitTrigger.vNoise = 1200</c> (<c>:41</c>) — the <c>budilo</c> radius a
        /// <c>res='noise'</c> trigger raises (<c>:399</c>).</summary>
        public const float NoiseRadius = 1200f;

        /// <summary>AS3 <c>trapL</c>'s declared value (<c>:22</c>), and the level every trigger keeps
        /// unless its row authors <c>&lt;un plate='1'&gt;</c>.</summary>
        public const int DefaultTrapLevel = 2;

        /// <summary><c>trapL = 1</c> — the light class, which only a heavy grounded unit sets off.</summary>
        public const int LightTrapLevel = 1;

        /// <summary>AS3 <c>_loc2_.massa &lt; 0.5</c> (<c>:487</c>). <c>massa</c> is the attribute over
        /// 50, so this is a unit lighter than 25 kg of authored mass — a rat, a critter, a flying
        /// thing — and the point is that a plate ignores it.</summary>
        public const float LightUnitMassThreshold = 0.5f;

        /// <summary>AS3 <c>UnitTrigger.setArea</c>'s <c>X ± 5</c> for <c>trigridge</c>/<c>triglaser</c>
        /// (<c>:417-419</c>) — a ten-pixel-wide beam.</summary>
        public const float BeamHalfWidthPixels = 5f;

        /// <summary>AS3 <c>ay1 = Y - 30</c> (<c>:419</c>) — the far edge of the beam, 30 px above the
        /// feet in AS3's down-positive space.</summary>
        public const float BeamFarPixels = 30f;

        /// <summary>AS3 <c>ay2 = Y - 20</c> (<c>:420</c>) — the near edge, 20 px above the feet.</summary>
        public const float BeamNearPixels = 20f;

        /// <summary>AS3 <c>ay1 = ay2 = Y - 1</c> for <c>trigplate</c> (<c>:424</c>) — a one-pixel line
        /// one pixel above the feet, so the overlap test means "this line is inside the unit's
        /// body".</summary>
        public const float PlateLiftPixels = 1f;

        /// <summary>The <c>trigridge</c>/<c>triglaser</c> beam ids (<c>:417</c>).</summary>
        public static bool IsBeam(string unitId) =>
            string.Equals(unitId, "trigridge", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(unitId, "triglaser", StringComparison.OrdinalIgnoreCase);

        /// <summary>The one plate id (<c>:422</c>).</summary>
        public static bool IsPlate(string unitId) =>
            string.Equals(unitId, "trigplate", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// AS3 <c>UnitTrigger.setArea</c> (<c>:415-435</c>) — the trigger's own test rectangle, in
        /// room-local pixels, y-up.
        /// </summary>
        /// <param name="unitId">The trigger's id; decides which of the three shapes applies.</param>
        /// <param name="boxMinX">The trigger's own body box — AS3's <c>X1</c>.</param>
        /// <param name="boxMaxX">AS3's <c>X2</c>.</param>
        /// <param name="boxMinY">AS3's <c>Y2</c> — the <b>feet</b>, because AS3's <c>Y</c> is the
        /// bottom of the box and y-up flips it to the minimum.</param>
        /// <param name="boxMaxY">AS3's <c>Y1</c> — the top of the body box.</param>
        /// <remarks>
        /// <para><b>The three shapes, and why the third one needs no literals.</b> A beam is a fixed
        /// 10×10 window above the feet — it does not follow the sprite, because a <c>triglaser</c>'s
        /// <c>phis</c> is 20×40 while its beam is meant to sit in the air above the emitter. A plate is
        /// its own width and one pixel tall. Everything else — <c>trigcans</c> — is the trigger's whole
        /// collision box, which is why the third arm has no constants at all.</para>
        ///
        /// <para><b>The plate's degenerate height is the mechanic, not a mistake.</b> With
        /// <c>ay1 == ay2</c>, <c>Obj.areaTest</c>'s strict comparison
        /// (<c>aMin &gt;= bMax || aMax &lt;= bMin</c>) can only pass when the line is <i>strictly
        /// inside</i> the unit's body vertically. Inflating it to a couple of pixels would make the
        /// plate fire for a unit standing on the floor below it.</para>
        /// </remarks>
        public static void ResolveArea(
            string unitId,
            float boxMinX, float boxMaxX, float boxMinY, float boxMaxY,
            out float ax1, out float ax2, out float ay1, out float ay2)
        {
            if (IsBeam(unitId))
            {
                // AS3 `ax1 = X - 5; ax2 = X + 5;` — X is the unit's centre, not X1.
                float centreX = (boxMinX + boxMaxX) * 0.5f;
                ax1 = centreX - BeamHalfWidthPixels;
                ax2 = centreX + BeamHalfWidthPixels;
                ay1 = boxMinY + BeamNearPixels;
                ay2 = boxMinY + BeamFarPixels;
                return;
            }

            if (IsPlate(unitId))
            {
                ax1 = boxMinX;
                ax2 = boxMaxX;
                ay1 = boxMinY + PlateLiftPixels;
                ay2 = ay1;
                return;
            }

            ax1 = boxMinX;
            ax2 = boxMaxX;
            ay1 = boxMinY;
            ay2 = boxMaxY;
        }

        /// <summary>
        /// <c>trapL</c> — 1 for the plate, 2 for every other trigger (<c>:22</c>, <c>:129-132</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>The oracle keys this on the attribute, and the port adds an id fallback.</b>
        /// <c>UnitTrigger.getXmlParam</c> sets <c>trapL = 1</c> only when the row authors
        /// <c>&lt;un plate='1'&gt;</c> (<c>:129-132</c>), and exactly one row does — <c>trigplate</c>
        /// (<c>AllData.as:1904-1911</c>). The fallback exists because the id and the attribute agree in
        /// every shipped row, so a room asset that lost the attribute (an older import, a modded room)
        /// still gets the plate's light-trap rule instead of silently becoming an ordinary trigger. It
        /// cannot mis-classify anything the oracle ships.</para>
        /// </remarks>
        public static int ResolveTrapLevel(string unitId, bool authorsPlateAttribute)
            => authorsPlateAttribute || IsPlate(unitId) ? LightTrapLevel : DefaultTrapLevel;

        /// <summary>The <c>trigridge</c> id — the one row that authors <c>one='1'</c>.</summary>
        public static bool IsTripwire(string unitId) =>
            string.Equals(unitId, "trigridge", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Resolve a trigger's whole <c>&lt;un&gt;</c> profile, falling back to the id-keyed table
        /// below when the definition does not carry the value.
        /// </summary>
        /// <param name="unitId">The trigger's unit id.</param>
        /// <param name="res">The definition's <c>triggerRes</c>, or <c>null</c> when the asset predates
        /// the field. An <b>empty string is a value</b>, not an absence — it means "no gun of my own".</param>
        /// <param name="one">The definition's <c>triggerOne</c>.</param>
        /// <param name="plate">The definition's <c>triggerPlate</c>.</param>
        /// <param name="soundAct">The definition's <c>triggerSoundAct</c>, or <c>null</c>.</param>
        /// <remarks>
        /// <para><b>Why a fallback table and not just the fields.</b> A <c>UnitDefinition</c> asset
        /// written before these fields existed deserialises them as the C# initialiser — <c>null</c>
        /// for the two strings, <c>false</c> for the two bools. A <c>null</c> <c>res</c> silently
        /// disarms the trigger: <c>activate()</c>'s only two alarm arms are
        /// <c>res == "noise"</c> and <c>res == "hturret2"</c> (<c>:400-404</c>), so <c>trigcans</c>
        /// would trip, latch, and tell nobody — the exact symptom the audit reported. The assets are
        /// regenerated by <c>PFE/Data/Reimport Units</c>, which is an editor step that may not have run;
        /// the table makes the behaviour correct either way.</para>
        ///
        /// <para><b>Why it cannot mis-classify anything.</b> The four ids are the <i>whole</i>
        /// population of <c>UnitTrigger</c> rows (<c>AllData.as:1887-1921</c>, the four
        /// <c>cl='UnitTrigger'</c> objects at <c>:4991-4994</c>), and the table repeats their authored
        /// values verbatim. For any other id every fallback yields the absent value it started with, so
        /// a modded trigger keeps whatever its own row says. This is the same defensive shape
        /// <see cref="ResolveTrapLevel"/> already documents for <c>plate</c>.</para>
        ///
        /// <para><b>The two strings distinguish absent from empty; the two bools cannot.</b> That
        /// asymmetry is why <c>res</c> is passed as <c>null</c>-vs-<c>""</c> — the importer's
        /// <c>ReadString</c> returns exactly that — while <c>one</c>/<c>plate</c> use the <c>||</c>
        /// form, which is idempotent for a value that is already true.</para>
        /// </remarks>
        public static TriggerProfile ResolveProfile(
            string unitId, string res, bool one, bool plate, string soundAct)
        {
            // Resolve the table entry once; an unknown id has no entry at all.
            bool known = TryGetAuthoredRow(unitId, out string tableRes, out bool tableOne, out string tableSound);

            return new TriggerProfile(
                // `null` means the field is absent, so the table speaks. `""` is a deliberate value.
                res: res ?? (known ? tableRes : string.Empty),
                one: one || (known && tableOne),
                plate: ResolveTrapLevel(unitId, plate) == LightTrapLevel,
                soundAct: soundAct ?? (known ? tableSound : null));
        }

        /// <summary>
        /// The four <c>UnitTrigger</c> rows' authored <c>&lt;un&gt;</c> values, verbatim from
        /// <c>AllData.as:1887-1921</c>.
        /// </summary>
        /// <remarks>
        /// <c>plate</c> is not in the tuple because <see cref="IsPlate"/> already carries it and
        /// <see cref="ResolveTrapLevel"/> already consults it — a second copy would be two places to
        /// disagree. <c>trigridge</c>'s sound is <c>null</c> because that row authors no
        /// <c>&lt;snd act&gt;</c> at all, which is what makes a tripwire silent.
        /// </remarks>
        private static bool TryGetAuthoredRow(
            string unitId, out string res, out bool one, out string soundAct)
        {
            switch (unitId)
            {
                case "trigcans":
                    res = "noise";    one = false; soundAct = "cans";     return true;
                case "trigridge":
                    res = "damgren";  one = true;  soundAct = null;       return true;
                case "trigplate":
                    res = "damshot";  one = false; soundAct = "button";   return true;
                case "triglaser":
                    res = "hturret2"; one = false; soundAct = "mine_bip"; return true;
                default:
                    res = null; one = false; soundAct = null; return false;
            }
        }

        /// <summary>
        /// Whether the sweep runs on this scan counter — AS3's <c>++aiN; if(aiN % 5 == 0)</c>
        /// (<c>:478-479</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>The phase is the caller's, and it must not be zero for every trap.</b> AS3 seeds
        /// <c>aiN = Math.floor(Math.random() * 5)</c> in the constructor (<c>:48</c>), which exists to
        /// desynchronise the sweep — five traps in one room otherwise all run the same O(units) scan on
        /// the same frame, forever. The port keeps the desynchronisation but makes it
        /// <i>deterministic</i>: a random seed per unit would make the host and a client disagree
        /// about which tick a trap fires on. See <see cref="ResolveScanPhase"/>.</para>
        /// </remarks>
        public static bool ShouldScan(int scanCounter) => scanCounter % ScanIntervalTicks == 0;

        /// <summary>
        /// The starting value of the scan counter, derived from the trigger's own room position.
        /// </summary>
        /// <remarks>
        /// <para><b>Deterministic, unlike the oracle's roll.</b> <c>UnitTrigger.as:48</c> uses
        /// <c>Math.random()</c>; the port cannot, because the scan decides <i>when a trap fires</i> and
        /// that has to agree between the host and every client. Position is the natural substitute: it
        /// is fixed at spawn, identical on both sides, and two traps that share a tile are already
        /// indistinguishable in every other respect.</para>
        ///
        /// <para><b>Tile coordinates, then a mix — the obvious version is degenerate.</b> Summing the
        /// raw pixel coordinates and taking <c>% 5</c> yields <b>zero for every trap in the game</b>,
        /// because the tile size is 40 and <c>40 ≡ 0 (mod 5)</c>: every tile-aligned pixel coordinate is
        /// already a multiple of five. The fixture caught exactly that. Dividing by the tile size first
        /// restores the variation, and the <c>7</c>/<c>13</c> weights make the phase depend on both
        /// axes — with a plain <c>tileX + tileY</c> a whole diagonal would share one phase.</para>
        ///
        /// <para><b>Integer arithmetic only.</b> A float modulo would make the phase depend on rounding,
        /// and this number decides which tick a trap fires on.</para>
        /// </remarks>
        public static int ResolveScanPhase(float roomLocalX, float roomLocalY)
        {
            int tileX = (int)Math.Floor(roomLocalX / TileQueryConstants.TileSize);
            int tileY = (int)Math.Floor(roomLocalY / TileQueryConstants.TileSize);

            int phase = ((tileX * 7) + (tileY * 13)) % ScanIntervalTicks;
            return phase < 0 ? phase + ScanIntervalTicks : phase;
        }

        /// <summary>
        /// AS3 <c>UnitTrigger.control</c>'s candidate filter (<c>:480-495</c>), transcribed clause by
        /// clause.
        /// </summary>
        /// <remarks>
        /// <para>The oracle writes it as two nested negations:</para>
        /// <code>
        /// if(!(u.activateTrap == 0 || u.fraction == fraction || !isMeet(u)))
        ///    if(!(this.trapL &lt; 2 &amp;&amp; (u.massa &lt; 0.5 || u.activateTrap &lt;= 1 || !u.stay)))
        ///       if(this.areaTest(u)) ...
        /// </code>
        /// <para><b><c>activateTrap</c> is authored data, not a constant.</b> <c>Unit.as:1353</c> reads
        /// <c>node.@acttrap</c> and <c>:430</c> declares the default as <c>2</c>. 48 rows author it:
        /// 18 at <c>0</c> (the invulnerable NPCs — <c>npc</c>, <c>vendor</c>, <c>doctor</c>,
        /// <c>captive</c>, <c>ponpon</c> and the four triggers themselves) and 30 at <c>1</c>. So a
        /// trigger ignores every NPC and every other trigger, and a <b>plate ignores anything at
        /// <c>1</c></b> — a unit that sets off a tripwire does not set off a pressure plate.</para>
        ///
        /// <para><b>Same-faction is a hard reject.</b> A raider walks over its own side's trigger
        /// without setting it off; the laser's <c>fraction='4'</c> is why a robot-owned laser fires at
        /// raiders. <c>UnitTrigger.putLoc</c> (<c>:157-160</c>) flips a raider-owned trigger to
        /// <c>F_ROBOT</c> in a robot room, which is the caller's job — see
        /// <see cref="ResolveFaction"/>.</para>
        /// </remarks>
        public static bool IsCandidate(in TriggerCandidate candidate, int trapLevel)
        {
            if (!candidate.Alive) return false;
            if (candidate.SameFaction) return false;
            if (candidate.ActivateTrap == 0) return false;

            if (trapLevel < DefaultTrapLevel)
            {
                if (candidate.Mass < LightUnitMassThreshold) return false;
                if (candidate.ActivateTrap <= 1) return false;
                if (!candidate.Grounded) return false;
            }

            return true;
        }

        /// <summary>
        /// Whether the trigger should latch this scan — AS3 <c>if(!isAct &amp;&amp; _loc1_) activate();</c>
        /// (<c>:494-497</c>).
        /// </summary>
        /// <remarks>
        /// The <c>one</c> guard is <b>not</b> repeated here: the oracle expresses it as a return at the
        /// top of <c>control</c> (<c>this.one &amp;&amp; this.status == 1</c>, <c>:478</c>), so a spent
        /// one-shot never reaches the sweep at all. Repeating it would make the two guards disagree
        /// about a trigger whose <c>one</c> flag was authored after it fired.
        /// </remarks>
        public static bool ShouldActivate(bool wasActive, bool anythingInside, int status)
            => status == 0 && !wasActive && anythingInside;

        /// <summary>
        /// Whether the trigger should re-arm — AS3 <c>if(isAct &amp;&amp; !_loc1_ &amp;&amp; !this.one)
        /// rearm();</c> (<c>:497-500</c>).
        /// </summary>
        public static bool ShouldRearm(bool wasActive, bool anythingInside, int status, bool oneShot)
            => wasActive && !anythingInside && !oneShot && status == 1;

        /// <summary>
        /// AS3 <c>UnitTrap.control</c>'s candidate filter (<c>UnitTrap.as:110-117</c>) — the bear
        /// trap's, which is <b>stricter</b> than the trigger's.
        /// </summary>
        /// <remarks>
        /// <para>The oracle's line is</para>
        /// <code>
        /// if(!(_loc1_ == null || _loc1_.activateTrap &lt;= 1 || !isMeet(_loc1_) ||
        ///      _loc1_.sost == 3 || _loc1_.fraction == fraction || _loc1_.fraction == 0))
        /// </code>
        /// <para><b>Three differences from <see cref="IsCandidate"/>, and each one is a rule:</b></para>
        /// <list type="bullet">
        /// <item><description><c>activateTrap &lt;= 1</c> rather than <c>== 0</c>. The 30 rows that
        /// author <c>acttrap='1'</c> can set off a tripwire or a laser but <b>not</b> a bear trap — so
        /// the trap is a weapon against the player and against the raiders' grunts, not against the
        /// mid-tier units.</description></item>
        /// <item><description><c>fraction == 0</c> is rejected <i>in addition to</i> same-faction. A
        /// neutral animal is not on the trap's side, but AS3 names it separately (<c>:114</c>), so a
        /// wandering neutral never springs one.</description></item>
        /// <item><description>There is <b>no</b> mass/grounding arm — a bear trap has no light-trap
        /// class, so it catches a rat as readily as a raider.</description></item>
        /// </list>
        /// </remarks>
        public static bool IsBearTrapCandidate(in TriggerCandidate candidate, bool isNeutral)
        {
            if (!candidate.Alive) return false;
            if (candidate.SameFaction) return false;
            if (isNeutral) return false;
            if (candidate.ActivateTrap <= 1) return false;
            return true;
        }

        /// <summary>
        /// <c>Obj.attKorp</c>'s overlap test (<c>Unit.as:3273</c>) — <b>inclusive</b>, unlike
        /// <c>Obj.areaTest</c>'s strict comparisons.
        /// </summary>
        /// <remarks>
        /// The difference is one comparison and it is deliberate: a body exactly touching the trap's
        /// edge is inside it, because a trap is a physical object the body is standing on, not a volume
        /// the body has to penetrate. Using <c>AreaPortRules.Overlaps</c> here would leave a unit
        /// standing exactly on the trap's edge uncaught — a one-pixel bug that a screen check would never
        /// show.
        /// </remarks>
        public static bool Touches(
            float aMinX, float aMaxX, float aMinY, float aMaxY,
            float bMinX, float bMaxX, float bMinY, float bMaxY)
        {
            return !(bMinX > aMaxX || bMaxX < aMinX || bMinY > aMaxY || bMaxY < aMinY);
        }

        /// <summary>
        /// AS3 <c>UnitTrigger.putLoc</c> (<c>:157-160</c>) — a raider-owned trigger becomes a robot one
        /// in a robot room, so it stops shooting its own side.
        /// </summary>
        /// <remarks>
        /// <c>loc.tipEnemy == 2</c> is the room's difficulty profile, not a faction id: the
        /// <c>difficulty.tipEnemy</c> band that <c>RoomInstance.difficulty</c> carries. Only
        /// <c>F_RAIDER</c> is flipped — a zombie- or monster-owned trigger in a robot room stays where
        /// it is, because the oracle's test names <c>F_RAIDER</c> explicitly.
        /// </remarks>
        public static PFE.Data.Definitions.FactionType ResolveFaction(int tipEnemy, PFE.Data.Definitions.FactionType authored)
        {
            if (tipEnemy == 2 && authored == PFE.Data.Definitions.FactionType.Raider)
            {
                return PFE.Data.Definitions.FactionType.Robot;
            }

            return authored;
        }
    }
}
