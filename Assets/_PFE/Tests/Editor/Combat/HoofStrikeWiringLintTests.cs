using NUnit.Framework;
using PFE.Tests.Editor.Common;

namespace PFE.Tests.Editor.Combat
{
    /// <summary>
    /// Pins the <b>wiring</b> of the three defects a play-test found on 2026-11-01: a kick that could
    /// not open a wooden barricade, a second (sword) sound over every hoof strike, and the moving
    /// platform hum playing on levitation.
    ///
    /// <para><b>Why lints and not behavioural tests.</b> All three live in MonoBehaviours — the
    /// loadout that builds the punch weapon, the animation states the driver ticks, and the audio
    /// handler the event sink calls. Outside the editor each of them needs a <c>GameObject</c> and a
    /// component graph, and throws <c>ECall methods must be packaged into a system module</c> before
    /// reaching an assertion. The arithmetic those wirings feed is pinned behaviourally elsewhere:
    /// <see cref="PFE.Tests.Editor.Map.DoorDestructionMathTests"/> for "30 destroy opens a 30 hp
    /// septum in one hit", and the offline <c>hoofcontroller</c> harness for "the kick carries the
    /// owner's <c>kickDestroy</c> and the punch carries the row's 4". What none of them can see is
    /// <i>whether the source is ever handed over</i>, which is exactly what broke.</para>
    ///
    /// <para><b>Every assertion is paired with a positive control</b> taken from the same extracted
    /// region, so a lint cannot pass because the extractor returned nothing.</para>
    ///
    /// <para><b>A second round of play-test reports (2026-11-04) is pinned here too, sections 4–6.</b>
    /// They are the same theme from the other end: what a hoof strike <i>does</i> when it lands. The
    /// kick still could not break a barricade (the payload reached the hit volume one tick too late),
    /// a door answered a hoof with silence while the wall beside it thudded, and breaking one woke the
    /// whole room. All three are call-order or call-presence questions inside MonoBehaviours, so all
    /// three are lints. The arithmetic they feed is pinned behaviourally:
    /// <see cref="PFE.Tests.Editor.Loot.MapObjectSoundRuleTests"/> for the die-sound gate,
    /// <c>MeleeTileSweepMathTests</c> for the sweep, and the offline <c>hooflint</c> harness for the
    /// owner's <c>kickDestroy</c>.</para>
    /// </summary>
    [TestFixture]
    public class HoofStrikeWiringLintTests
    {
        private const string LoadoutPath = "Systems/Weapons/PlayerWeaponLoadout.cs";
        private const string AnimStatesPath = "Character/Animation/ActionAnimStates.cs";
        private const string AnimEventsPath = "Character/Animation/IAnimationState.cs";
        private const string AudioHandlerPath = "Systems/Audio/CharacterAudioEventHandler.cs";
        private const string UnarmedControllerPath = "Sim/Weapons/Controllers/UnarmedWeaponController.cs";
        private const string HitVolumePath = "Entities/Weapons/MeleeHitVolume.cs";
        private const string DoorPresenterPath = "Systems/Map/Rendering/DoorPropPresenter.cs";
        private const string EnemyBrainPath = "Entities/Enemies/Core/EnemyBrain.cs";
        private const string ArmedShooterBrainPath = "Entities/Enemies/Archetypes/ArmedShooter/ArmedShooterBrain.cs";
        private const string AreaTriggerSystemPath = "Systems/Map/Scripting/AreaTriggerSystem.cs";
        private const string SecurityPath = "Systems/Security/SecurityRuntime.cs";
        private const string UnitControllerPath = "Entities/Units/UnitController.cs";

        // ── 1. The barricade: the hooves must get the owner's stats ─────────────

        /// <summary>
        /// <c>BuildPunchWeapon</c> must resolve the owner's <c>CharacterStats</c> <b>before</b> it
        /// constructs the controller.
        ///
        /// <para><b>The defect.</b> <c>UnarmedWeaponController</c> takes an <c>IWeaponStatSource</c> by
        /// reference and reads it live, but a source that is null at construction time stays null for
        /// the object's whole life. The hooves are built in <c>Awake</c>, before any equip and before
        /// <c>Construct</c> runs, so every owner term fell back to its "no owner" value:
        /// <c>KickDestroy</c> 0, which left the kick carrying the row's <c>destroy='4'</c>
        /// (<c>AllData.as:25</c>) instead of <c>Pers.kickDestroy</c> 30 (<c>Pers.as:335</c>). The
        /// septum barricade in <c>rooms_begin/room_1_0</c> is <c>hp='30' thre=0</c>
        /// (<c>AllData.as:4858</c>), so one kick should open it and instead took eight.</para>
        /// </summary>
        [Test]
        public void BuildPunchWeapon_ResolvesTheOwnerStats_BeforeConstructingTheController()
        {
            string body = SourceLint.MethodBody(SourceLint.ReadStripped(LoadoutPath), "private void BuildPunchWeapon()");

            Assert.That(body, Does.Contain("CreateHoofStrike"),
                "positive control: this has to be BuildPunchWeapon's real body");

            int resolved = body.IndexOf("ResolveOwnerStatSource", System.StringComparison.Ordinal);
            int created = body.IndexOf("CreateHoofStrike", System.StringComparison.Ordinal);

            Assert.That(resolved, Is.GreaterThanOrEqualTo(0),
                "the punch controller must be handed the owner's CharacterStats — without it " +
                "kickDestroy is 0 and the kick keeps the row's destroy='4'");
            Assert.That(resolved, Is.LessThan(created),
                "the source has to be resolved BEFORE the controller is constructed: the constructor " +
                "captures the reference, so a later resolve does not reach an existing controller");
        }

        /// <summary>
        /// <c>TickPunch</c> must re-resolve when the source is still missing, because
        /// <c>PlayerController.Awake</c> is what adds <c>CharacterStats</c> and component <c>Awake</c>
        /// order is not guaranteed. Without this the unarmed player — the one who never calls
        /// <see cref="Equip"/> at all — keeps a null source for the entire run.
        /// </summary>
        [Test]
        public void TickPunch_ReResolvesALateArrivingStatSource()
        {
            string body = SourceLint.MethodBody(SourceLint.ReadStripped(LoadoutPath), "private void TickPunch()");

            Assert.That(body, Does.Contain("_punchController"),
                "positive control: this has to be TickPunch's real body");
            Assert.That(body, Does.Contain("ResolveOwnerStatSource"),
                "a source added after Awake must still reach the hooves");
            Assert.That(body, Does.Contain("BuildPunchWeapon"),
                "…and the controller has to be rebuilt for it to take effect");
        }

        /// <summary>
        /// <c>Equip</c> is the other place a source can appear. It must rebuild the hooves too, or
        /// equipping a rifle would give the gun the stats and leave the kick without them.
        /// </summary>
        [Test]
        public void Equip_PropagatesANewStatSourceToTheHooves()
        {
            string body = SourceLint.MethodBody(SourceLint.ReadStripped(LoadoutPath),
                "public void Equip(WeaponDefinition def)");

            Assert.That(body, Does.Contain("_current = _factory.Create"),
                "positive control: this has to be Equip's real body");
            Assert.That(body, Does.Contain("ResolveOwnerStatSource"),
                "Equip must resolve the owner stats (AS3 Weapon.setPers runs at equip time)");
            Assert.That(body, Does.Contain("BuildPunchWeapon"),
                "and rebuild the hooves, which were built in Awake with whatever source existed then");
        }

        // ── 2. The second sound: the hooves play one sample, not two ────────────

        /// <summary>
        /// The punch and kick animation states must not fire <c>MeleeImpact</c>.
        ///
        /// <para><b>The defect.</b> Both fired it on a guessed frame (8 and 6), and the audio handler
        /// mapped it to <c>blade</c>. <c>WKick</c> plays exactly one sample — <c>Snd.ps("m_big")</c>
        /// for the kick, <c>Snd.ps("m_med")</c> for the punch (<c>WKick.as:81</c>, <c>:105</c>) — at the
        /// frame the swing fires (<c>rapid - 8</c>), and the controller already plays it. So every
        /// strike rang with the right sample and a sword impact over it. The landing sound a swing
        /// makes is a separate, legitimate layer: the swing is a <c>Bullet</c> in the oracle, so
        /// <c>Bullet.sound()</c> adds the material sample when it connects — that is
        /// <c>MeleeHitVolume.PlayImpactSound</c>, not this event.</para>
        /// </summary>
        [Test]
        public void TheHoofAnimStates_FireNoMeleeImpactEvent()
        {
            string source = SourceLint.ReadStripped(AnimStatesPath);

            // Positive control: other action states still fire their own events.
            Assert.That(source, Does.Contain("FireEvent(AnimEvent.Death"),
                "positive control: the file must still be firing animation events at all");
            Assert.That(source, Does.Not.Contain("MeleeImpact"),
                "the strike sample is the controller's (m_big / m_med); a second, guessed impact " +
                "frame adds the `blade` sample on top of it");
        }

        /// <summary>
        /// …and the event id itself is gone, so it cannot be re-wired by habit.
        /// </summary>
        [Test]
        public void TheMeleeImpactEventId_IsNotDeclared()
        {
            string source = SourceLint.ReadStripped(AnimEventsPath);

            Assert.That(source, Does.Contain("DoubleJump"),
                "positive control: this has to be the AnimEvent constant table");
            Assert.That(source, Does.Not.Contain("MeleeImpact"),
                "a declared-but-unfired id invites exactly the re-wiring this fixture forbids");
        }

        // ── 3. Levitation: not the moving-platform hum ─────────────────────────

        /// <summary>
        /// <c>Jump</c> and <c>DoubleJump</c> must not be mapped to a sound id — they fall through to
        /// the null default.
        ///
        /// <para><b>The defect.</b> Both mapped to <c>move</c>, which is the <i>moving platform</i>
        /// hum, not a whoosh: <c>Interact.as:1869</c> plays it from <c>sound("move")</c> and
        /// <c>:1931</c>/<c>:1939</c> start the same sample at offset 0 and 5500 ms, so it is over five
        /// seconds long. The levitation perk <i>is</i> the double jump (<c>Pers.isDJ</c>, granted by
        /// <c>beginLevit</c>), which is why the platform hum was heard while levitating.</para>
        ///
        /// <para><b>Why silence rather than another id.</b> <c>UnitPlayer</c>'s complete set of
        /// scripted samples is dash / electro / al_armor / bale_e (<c>UnitPlayer.as:1883</c>,
        /// <c>:3364</c>, <c>:3986</c>, <c>:4198</c>) — no jump and no levitation cue — and the sound
        /// library has no id for one. Any other choice would be invented.</para>
        /// </summary>
        [Test]
        public void MapEventToSound_LeavesJumpAndDoubleJumpSilent()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(AudioHandlerPath),
                "private static string MapEventToSound(string eventId)");

            Assert.That(body, Does.Contain("AnimEvent.Land"),
                "positive control: this has to be the event → sound switch");
            Assert.That(body, Does.Not.Contain("AnimEvent.Jump"),
                "jump / double-jump must fall through to null; mapping them to `move` plays the " +
                "five-second moving-platform hum on every levitation");
            Assert.That(body, Does.Not.Contain("AnimEvent.DoubleJump"),
                "the levitation jump is the one the player reported");
        }

        // ── 4. The kick that could not break: the payload must precede the window ──

        /// <summary>
        /// <c>Shoot</c> must stamp the strike's <c>DamageContext</c> on the hit volume <b>before</b>
        /// it opens the window.
        ///
        /// <para><b>The defect.</b> The controller publishes its plan with <c>_plans.Add</c> and then
        /// sweeps the first line in the <i>same</i> flash frame, while
        /// <c>PlayerWeaponLoadout.ConsumePendingPlans</c> only forwards a plan's payload to the volume
        /// after <c>TickPunch</c> returns. So the first line of every strike swept with the
        /// <i>previous</i> strike's payload, and the first strike of a run swept with none at all —
        /// <c>SweepTilesForImpact</c> returns early on <c>!_hasDamageContext</c>. For the back kick
        /// that first line is the low one (30 px, <c>WKick.as:59-65</c>), the only line that can meet
        /// a floor-standing wall, and the one-tile-per-swing latch is consumed there. A kick after a
        /// punch therefore spent its one tile hit on the punch's <c>destroy=4</c> instead of
        /// <c>Pers.kickDestroy</c> 30, and the opening kick of a run did nothing.</para>
        ///
        /// <para><b>Why this is a lint.</b> <c>MeleeOwnerStatTests</c> can now count the bind order,
        /// but it has never executed offline: its <c>MakeUnarmed</c> allocates a
        /// <c>WeaponDefinition</c> ScriptableObject and every one of its tests dies at fixture setup
        /// with <c>ECall methods must be packaged into a system module</c> (measured 2026-11-04:
        /// 0 passed / 18 failed). The assertion it carries is the right one and stays; this lint is
        /// the half that can actually go red in the harness.</para>
        /// </summary>
        [Test]
        public void Shoot_StampsTheDamageContext_BeforeItOpensTheStrikeWindow()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(UnarmedControllerPath), "private void Shoot()");

            Assert.That(body, Does.Contain("_plans.Add"),
                "positive control: this has to be UnarmedWeaponController.Shoot's real body");

            int stamped = body.IndexOf("SetDamageContext", System.StringComparison.Ordinal);
            int armed = body.IndexOf("SetActive(true)", System.StringComparison.Ordinal);

            Assert.That(armed, Is.GreaterThanOrEqualTo(0),
                "positive control: Shoot still has to open the strike window at all");
            Assert.That(stamped, Is.GreaterThanOrEqualTo(0),
                "the controller must stamp its own payload: it binds its first line in the same tick " +
                "it publishes, and the loadout's forward only runs at the end of that tick");
            Assert.That(stamped, Is.LessThan(armed),
                "the payload has to be on the volume BEFORE the window opens — otherwise the first " +
                "line of the swing sweeps with the previous strike's context (or none), and for the " +
                "kick that first line is the low one, the only one that can reach a wall");
        }

        /// <summary>
        /// The loadout must look for the hit volume <b>inside inactive objects</b>.
        ///
        /// <para><b>The defect.</b> <c>MeleeHitVolume.Awake</c> calls <c>SetActive(false)</c>, and
        /// <c>GetComponentInChildren&lt;T&gt;()</c> skips inactive objects by default. The lookup was
        /// therefore an <c>Awake</c>-order coin flip: when the volume's <c>Awake</c> ran first, the
        /// field stayed null for the whole run — no melee damage, no tile damage, no impact audio, and
        /// no <c>Construct</c> injection into the volume.</para>
        /// </summary>
        [Test]
        public void ResolveMeleeHitVolume_LooksInsideInactiveObjects()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(LoadoutPath), "private MeleeHitVolume ResolveMeleeHitVolume()");

            Assert.That(body, Does.Contain("GetComponentInChildren<MeleeHitVolume>"),
                "positive control: this has to be the resolver's real body");
            Assert.That(body, Does.Contain("includeInactive: true"),
                "the volume disables its own GameObject in Awake, so a default lookup misses it");

            string whole = SourceLint.ReadStripped(LoadoutPath);

            // Positive control on the absence check below: the bare form is used for the *other*
            // children in this same file, so a green "not found" cannot mean the pattern is inert.
            Assert.That(whole, Does.Contain("GetComponentInChildren<WeaponPresenter>()"),
                "positive control: the bare form still appears in this file for other components");
            Assert.That(whole, Does.Not.Contain("GetComponentInChildren<MeleeHitVolume>()"),
                "a bare lookup here is the Awake-order coin flip that leaves _meleeHitVolume null " +
                "for the whole run");
        }

        /// <summary>
        /// The premise the resolver above works around: the volume really does disable itself.
        /// </summary>
        [Test]
        public void TheHitVolume_DisablesItsOwnGameObjectInAwake()
        {
            string source = SourceLint.ReadStripped(HitVolumePath);

            Assert.That(source, Does.Contain("public void SetActive(bool active)"),
                "positive control: this has to be MeleeHitVolume");

            string body = SourceLint.MethodBody(source, "private void Awake()");

            Assert.That(body, Does.Contain("SetActive(false)"),
                "if this ever stops being true, the includeInactive:true in the loadout is harmless " +
                "but the comment explaining it is a lie — update both together");
        }

        // ── 5. The silent door: it has to declare what it is made of ─────────────

        /// <summary>
        /// <c>DoorPropPresenter.Initialize</c> must stamp a surface material, and must do it after the
        /// object instance is in hand.
        ///
        /// <para><b>The defect.</b> In AS3 a door is not a separate hit target: its cells are
        /// <c>phis == 1</c> tiles stamped by <c>Box.initDoor</c>, so a blade reaches
        /// <c>Location.hitTile</c> → <c>Bullet.sound(tile.mat)</c> and gets the <i>door's own</i>
        /// material — <c>door1</c> is <c>mat='3'</c> → <c>hit_wood</c>, <c>door1b</c> is
        /// <c>mat='1'</c> → <c>hit_metal</c>. The port has no collider on those cells;
        /// <c>_solidCollider</c> stands in, and a bare <c>BoxCollider2D</c> answers "no material",
        /// which <c>ImpactSoundResolver</c> reads as "silent". Hitting a closed door made no sound at
        /// all while the wall beside it thudded.</para>
        /// </summary>
        [Test]
        public void DoorInitialize_StampsTheSurfaceMaterial_AfterTheInstanceIsAssigned()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(DoorPresenterPath), "public void Initialize(");

            Assert.That(body, Does.Contain("RefreshSolidCollider"),
                "positive control: this has to be Initialize's real body");

            int assigned = body.IndexOf("_objectInstance = obj", System.StringComparison.Ordinal);
            int stamped = body.IndexOf("StampSurfaceMaterial", System.StringComparison.Ordinal);

            Assert.That(assigned, Is.GreaterThanOrEqualTo(0),
                "positive control: Initialize still stores the object instance");
            Assert.That(stamped, Is.GreaterThanOrEqualTo(0),
                "without a TileSurface the door resolves to SurfaceMaterial.Default and every hit on " +
                "it is silent while the adjacent wall thuds");
            Assert.That(stamped, Is.GreaterThan(assigned),
                "StampSurfaceMaterial early-returns on a null _objectInstance, so calling it before " +
                "the assignment is silent — the same defect in a new place");
        }

        /// <summary>
        /// …and the material comes from the AS3 <c>mat</c> index through the shared table, not from a
        /// second, hand-rolled mapping.
        /// </summary>
        [Test]
        public void StampSurfaceMaterial_UsesTheSharedAs3MaterialTable()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(DoorPresenterPath), "private void StampSurfaceMaterial()");

            Assert.That(body, Does.Contain("TileSurface"),
                "positive control: this has to be the stamping method");
            Assert.That(body, Does.Contain("TileSurface.FromAs3Material"),
                "MapObjectDefinition.materialId is the raw <obj mat='…'> value, and the raw numbering " +
                "disagrees with MaterialType from 2 upward — TileMaterialRules owns that table and " +
                "FromAs3Material is its only wrapper");
            Assert.That(body, Does.Contain("definition.materialId"),
                "the source of the index has to be the authored attribute");
        }

        // ── 6. The loud barricade: one sample and one 800 px shout, not the room alarm ──

        /// <summary>
        /// <c>Die</c> must play the authored <c>die='…'</c> sample under the oracle's damage-type gate.
        ///
        /// <para><b>The defect.</b> <c>MapObjectSoundRule.DieSound</c> had read that attribute since it
        /// was written and had <b>no caller</b> — every shipped door authors
        /// <c>die='break_wood'</c> / <c>die='break_metal'</c>, and a barricade the player spent three
        /// kicks on vanished in silence. AS3 plays it in <c>Box.die()</c> under
        /// <c>if(param1 &gt;= 0 &amp;&amp; param1 &lt; 10)</c> (<c>Box.as:822</c>) and then
        /// <c>if(this.sndDie != "")</c> (<c>:850-853</c>), where <c>param1</c> is the killing hit's
        /// damage type; that conjunction lives in
        /// <see cref="PFE.Tests.Editor.Loot.MapObjectSoundRuleTests"/> so it can be pinned without an
        /// engine.</para>
        /// </summary>
        [Test]
        public void DoorDie_PlaysTheAuthoredSample_UnderTheOracleGate()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(DoorPresenterPath), "private void Die(DamageType damageType)");

            Assert.That(body, Does.Contain("isDestroyed = true"),
                "positive control: this has to be Die's real body");

            Assert.That(body, Does.Contain("MapObjectSoundRule.DieSound"),
                "the die attribute is authored on every shipped door and had no caller");
            Assert.That(body, Does.Contain("PlaysOnDie"),
                "the oracle only plays it for damage types 0..9 (Box.as:848)");
            Assert.That(body, Does.Contain("_soundService?.Play"),
                "reading the id is not playing it (thread E: the service arrives via Initialize, " +
                "replacing the retired SoundBus.Current)");
        }

        /// <summary>
        /// …and it must make exactly the one shout the oracle makes, at 800 px, not the alarm's 1500.
        ///
        /// <para><b>The defect.</b> <c>Box.die()</c> emits a single
        /// <c>loc.budilo(X, Y - scY / 2, noiseDie)</c> with <c>noiseDie = 800</c>
        /// (<c>Box.as:96</c>, <c>:855-858</c>). Nothing else in the oracle alerts on a tile or a box
        /// dying — <c>makeNoise</c> is called from <c>Interact</c>, <c>Unit</c> and <c>Weapon</c> only.
        /// Two details of that call are load-bearing: it sits <b>outside</b> the
        /// <c>if(param1 &gt;= 0 &amp;&amp; param1 &lt; 10)</c> band (<c>:822</c>), so a prop killed by an
        /// exotic damage type is silent but still alerts; and the whole door branch it lives in is
        /// gated on <c>if(this.door &gt; 0)</c> (<c>:802</c>), so it is a <i>door</i> shout.
        ///
        /// <para>The port had no such call and instead raised a full <i>room alarm</i> on any first
        /// sighting in a room with an armed panel, which pulses <c>budilo(…, 1500)</c> every 30 ticks
        /// for 240 ticks (<c>Interact.as:638-647</c>): kicking a hole in a barricade let one guard see
        /// through it and woke everything within 15 units.</para>
        /// </summary>
        [Test]
        public void DoorDie_MakesOneRoomBoundedShout_NotTheAlarmPulse()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(DoorPresenterPath), "private void Die(DamageType damageType)");

            Assert.That(body, Does.Contain("isDestroyed = true"),
                "positive control: this has to be Die's real body");
            Assert.That(body, Does.Contain("SecurityRuntime.NotifyBoxDestroyed"),
                "Box.as:855-858 is the one shout a broken box makes");

            string security = SourceLint.ReadStripped(SecurityPath);
            Assert.That(security, Does.Contain("RoomAlarm.BudiloRadius"),
                "positive control: this has to be the alerting code");

            // Not MethodBody: NotifyBoxDestroyed is expression-bodied, so a brace match would run on
            // into the next method. Read the declaration through its semicolon instead.
            int decl = security.IndexOf("NotifyBoxDestroyed(", System.StringComparison.Ordinal);
            Assert.That(decl, Is.GreaterThanOrEqualTo(0),
                "positive control: the shout has to still be declared here");

            int end = security.IndexOf(';', decl);
            Assert.That(end, Is.GreaterThan(decl), "no semicolon after the declaration");
            Assert.That(security.Substring(decl, end - decl), Does.Contain("BoxDeathNoiseRadius"),
                "the radius has to be the box's own constant, not the alarm's");

            Assert.That(security, Does.Contain("BoxDeathNoiseRadius = 800f"),
                "Box.as:96 authors noiseDie = 800; the alarm pulse is 1500 (RoomAlarm.BudiloRadius), " +
                "so reusing it here wakes everything within 15 units instead of 8");
        }

        /// <summary>
        /// A unit's authored <c>scrAlarm</c> (<c>&lt;scr eve="alarm"&gt;</c> or <c>alarm="…"</c>) runs
        /// once on the first committed sighting — it is NOT a room alarm.
        ///
        /// <para><b>The oracle's condition</b> is <c>if(scrAlarmOn &amp;&amp; scrAlarm) { scrAlarm.start();
        /// scrAlarmOn = false; return; }</c> (<c>UnitRaider.as:800-807</c>), where <c>scrAlarm</c> is
        /// built in <c>Unit.as:1566-1586</c> from <c>mapxml.@alarm</c> or a <c>&lt;scr eve="alarm"&gt;</c>
        /// child. Only <b>three</b> shipped placements author one — <c>&lt;obj id="ranger"
        /// alarm="rangerStory3"&gt;</c> in <c>RoomsMbase</c>, and a <c>&lt;scr eve="alarm"&gt;</c> on the
        /// raider in <c>Rooms</c>' <c>room_3_1</c> and the slaver in <c>RoomsSerial</c>' <c>room_6_0</c>.
        /// Routing a sighting through <c>SecurityRuntime.NotifySighting</c> raised a room-wide alarm
        /// instead of executing the authored scene (the overseer slaver's freeze + dialogue).</para>
        /// </summary>
        [Test]
        public void UpdateSenses_StartsTheAuthoredUnitAlarmScript_NotNotifySighting()
        {
            string source = SourceLint.ReadStripped(EnemyBrainPath);
            string body = SourceLint.MethodBody(source, "protected virtual void UpdateSenses(int tickIndex)");

            Assert.That(body, Does.Contain("_sensors.Evaluate"),
                "positive control: this has to be UpdateSenses' real body");

            Assert.That(body, Does.Contain("TryStartAuthoredAlarmScript()"),
                "the first committed sighting must attempt the authored unit alarm script");
            Assert.That(body, Does.Not.Contain("NotifySighting"),
                "an authored unit alarm script is not a room alarm — a script that wants the room alarm " +
                "runs `<s act=\"alarm\"/>`, which ScriptRunner routes to SecurityRuntime.RaiseAlarm");

            string starter = SourceLint.MethodBody(source, "protected bool TryStartAuthoredAlarmScript()");
            Assert.That(starter, Does.Contain("_hasAuthoredAlarmScript"),
                "positive control: the placement flag gates the start");
            Assert.That(starter, Does.Contain("_scrAlarmOn = false"),
                "the oracle's one-shot latch (`UnitRaider.as:805`), cleared before the script starts");
            Assert.That(starter, Does.Contain("RunAuthoredAlarmScript()"),
                "the room seam must be reached through the controller's alarm-script event");

            Assert.That(source, Does.Contain("_hasAuthoredAlarmScript = PlacementAuthorsAlarmScript"),
                "and the flag has to be resolved from the placement, not guessed");

            string shooter = SourceLint.ReadStripped(ArmedShooterBrainPath);
            string damaged = SourceLint.MethodBody(shooter, "public override void OnDamaged(float amount, Vector2 damageSourcePx)");
            Assert.That(damaged, Does.Contain("_scrAlarmOn = false"),
                "`this.scrAlarmOn = false;` (`UnitRaider.as:1457`) — damage spends the one-shot script");

            string area = SourceLint.ReadStripped(AreaTriggerSystemPath);
            Assert.That(area, Does.Contain("public void OnUnitAlarm(RoomInstance room, UnitInstance unit)"),
                "the scripting layer must own the alarm-script runner, beside OnUnitDestroyed");
        }

        // ── 7. The swing that could not find a wall (play-test 2026-12-11) ──────

        /// <summary>
        /// A unit's tile query must answer through its <b>own motor</b> when no spawner handed one
        /// over — otherwise a player's melee swing cannot see the grid at all.
        ///
        /// <para><b>The defect.</b> Play-test: "using the melee weapon crowbar in begin, can't hit the
        /// wall". <c>MeleeHitVolume.GridTileAtPixel</c> asks the tile grid through
        /// <c>UnitController.TileQuery</c>, and that property used to be the handover and nothing else
        /// (<c>=> _tileQuery</c>). Two construction paths exist and <b>only one hands anything
        /// over</b>: <c>RoomUnitSpawner</c> calls <c>SetTileQuery</c> for every unit it builds, while the
        /// <b>player is a scene object</b> — a <c>Player.prefab</c> instance that
        /// <c>MapBridge.SpawnPlayer</c> repositions, so <c>PlayerRigBuilder</c> (the only other
        /// production caller) never runs for it. <c>_tileQuery</c> was therefore null for the whole
        /// single-player session, <c>GridTileAtPixel</c> answered "no tile here" for every plain tile,
        /// and <c>SweepTilesForImpact</c> returned before it could latch, spark, sound or damage —
        /// <b>a swing could not break a wall</b>, while the swing sample still played and a door prop
        /// (found by a physics overlap, not the grid) still took the hit.</para>
        ///
        /// <para><b>Why the motor is the right second source.</b> <c>TilePhysicsController.SetRoom</c>
        /// rebuilds its own query on every room binding, and the player's motor is re-bound per room by
        /// <c>RoomTransitionManager</c> → <c>RepositionForRoom</c>, including same-land door
        /// transitions that never re-enter <c>MapBridge.SpawnPlayer</c>. Reading through the motor is
        /// live; copying the query into the field at spawn would freeze it to the room the land was
        /// entered in.</para>
        ///
        /// <para><b>Why a lint.</b> The behaviour needs a <c>GameObject</c>, a motor and a room, which
        /// throw <c>ECall methods must be packaged into a system module</c> outside the editor before
        /// the first assertion. The arithmetic downstream is pinned offline by
        /// <c>MeleeTileSweepMathTests</c>; what no behavioural test in this harness can see is
        /// <i>whether the source is ever read</i>, which is exactly what was missing.</para>
        /// </summary>
        [Test]
        public void UnitTileQuery_AnswersThroughTheUnitsOwnMotor()
        {
            string source = SourceLint.ReadStripped(UnitControllerPath);

            Assert.That(source, Does.Contain("public virtual void SetTileQuery(ITileQueryService tileQuery)"),
                "positive control: this has to be UnitController's own handover");

            // Not MethodBody: an expression-bodied property has no braces, so a brace match would run
            // on into the next member. Pin the declaration itself, through its semicolon.
            int decl = source.IndexOf("public ITileQueryService TileQuery =>", System.StringComparison.Ordinal);
            Assert.That(decl, Is.GreaterThanOrEqualTo(0),
                "positive control: the read side has to still be declared here");

            int end = source.IndexOf(';', decl);
            Assert.That(end, Is.GreaterThan(decl), "no semicolon after the TileQuery declaration");

            string expression = source.Substring(decl, end - decl);
            Assert.That(expression, Does.Contain("?? MotorTileQuery"),
                "the handover alone is null for the shipped player — nothing in the spawn chain hands " +
                "it a query, so the blade can never see a wall tile");

            Assert.That(source, Does.Contain("_cachedTilePhysics != null ? _cachedTilePhysics.TileQuery : null"),
                "and the second source has to be the motor's live query, not a copy taken at spawn " +
                "(a stale room is the same defect one door later)");
        }

        /// <summary>
        /// …and <see cref="Room"/> has to be read through that same property, because the tile damage
        /// path uses it for the decal layer and the mutation notification.
        /// </summary>
        [Test]
        public void UnitRoom_FollowsTheTileQueryRatherThanTheRawField()
        {
            string source = SourceLint.ReadStripped(UnitControllerPath);

            int decl = source.IndexOf("public RoomInstance Room =>", System.StringComparison.Ordinal);
            Assert.That(decl, Is.GreaterThanOrEqualTo(0), "positive control: Room is still declared here");

            int end = source.IndexOf(';', decl);
            string expression = source.Substring(decl, end - decl);

            Assert.That(expression, Does.Contain("TileQuery"),
                "reading _tileQuery directly here would leave a null room for the player while " +
                "TileQuery answered — two answers to one question");
            Assert.That(expression, Does.Not.Contain("_tileQuery"),
                "the field is the handover, not the binding");
        }

        /// <summary>
        /// The consumer end: the melee sweep must keep asking the <b>wielder</b> for the grid.
        ///
        /// <para>If <c>GridTileAtPixel</c> ever grows a query of its own (a cached room, a container
        /// lookup), this whole section stops guarding anything — the fallback above would be correct
        /// and unused. Pinned together with its positive controls so a rename cannot quietly retire
        /// the guard.</para>
        /// </summary>
        [Test]
        public void TheMeleeSweep_ResolvesTheGridThroughTheWielder()
        {
            string source = SourceLint.ReadStripped(HitVolumePath);

            string body = SourceLint.MethodBody(source, "private TileData GridTileAtPixel(");

            Assert.That(body, Does.Contain("OwnerQuery"),
                "positive control: the grid lookup goes through the unit's seam");
            Assert.That(body, Does.Contain("Room.GetTileAtCoord"),
                "positive control: this has to be the tile lookup's real body");

            int owner = source.IndexOf("private ITileQueryService OwnerQuery", System.StringComparison.Ordinal);
            Assert.That(owner, Is.GreaterThanOrEqualTo(0),
                "positive control: the seam has to still be declared here");

            int end = source.IndexOf(';', owner);
            Assert.That(source.Substring(owner, end - owner), Does.Contain("_ownerUnit.TileQuery"),
                "the volume must read the wielder's query, not carry its own — that is what makes " +
                "the unit's room binding the one answer for a swing, a door and a decal");
        }

        // ── 8. The perk family: resolved once, then handed to every shot ────────
        //
        // Weapon.setPers's ten-family pass (Weapon.as:999-1041) applies to the 86 weapons whose root
        // carries `@perk`. Three links have to hold for it to reach a bullet, and none of them can be
        // exercised offline: the family is read from the AllData TEXT (a Resources load), the resolver
        // is called from a factory that is built by a MonoBehaviour, and the controllers read the
        // result off their runtime state. The arithmetic each link feeds is pinned behaviourally in
        // DamageContextFromWeaponTests; the resolver itself in WeaponXmlBlocksTests. What no
        // behavioural test here can see is whether the value is ever handed over — the failure mode
        // this whole fixture exists for.

        private const string FactoryPath = "Systems/Weapons/WeaponControllerFactory.cs";

        [Test]
        public void TheFactory_StampsThePerkFamilyOntoEveryNewWeaponState()
        {
            string source = SourceLint.ReadStripped(FactoryPath);

            Assert.That(source, Does.Contain("new WeaponRuntimeState(def)"),
                "positive control: the factory has to still build the state");

            string create = SourceLint.MethodBody(source, "public IWeaponController Create(");
            Assert.That(create, Does.Contain("WeaponPerkFamily.Resolve"),
                "the perk family is not on WeaponDefinition — the importer never read @perk — so it " +
                "must be resolved from the AllData row here, or every shot takes the no-family path " +
                "and 86 weapons lose their Dam/Det/Critch/Pier/Knock/Stun stats");
            Assert.That(create, Does.Contain("state.PerkFamily ="),
                "…and stamped onto the state the controllers read. Resolving without storing is the " +
                "'producer with no consumer' shape this project keeps hitting.");
        }

        [Test]
        public void TheFactory_ResolvesTheFamilyFromTheShippedAllDataText()
        {
            string source = SourceLint.ReadStripped(FactoryPath);

            string create = SourceLint.MethodBody(source, "public IWeaponController Create(");

            // The needle is the SOURCE of the text, not the resolver's name: `Resolve(null, id)`
            // returns null for every weapon, which would look wired and behave as if no weapon had a
            // family. PFE.Sim must not call Resources itself, so the text has to come from here.
            Assert.That(create, Does.Contain("PlayerInventory.AllDataText"),
                "the resolver needs the document; without it every Resolve returns null and the " +
                "whole perk channel is silently inert");
        }

        [Test]
        public void EveryShotController_HandsThePerkFamilyAndOwnerToTheContext()
        {
            // One method per controller, each the one that builds the shot's context. Two are not
            // named Shoot: melee delegates to EmitMeleePlan (which also runs on a charge refresh), and
            // thrown has a SECOND FromWeapon call for the radio detonation SIGNAL that deliberately
            // carries nothing — so the check has to be scoped or it would pass on the wrong call.
            var sites = new[]
            {
                (path: "Sim/Weapons/Controllers/RangedWeaponController.cs", body: "private void Shoot()"),
                (path: "Sim/Weapons/Controllers/MeleeWeaponController.cs",  body: "private Vector2 EmitMeleePlan()"),
                (path: "Sim/Weapons/Controllers/MagicWeaponController.cs",  body: "private void Shoot()"),
                (path: "Sim/Weapons/Controllers/ThrownWeaponController.cs", body: "private void Shoot()"),
            };

            foreach (var site in sites)
            {
                string body = SourceLint.MethodBody(SourceLint.ReadStripped(site.path), site.body);

                Assert.That(body, Does.Contain("DamageContext.FromWeapon("),
                    $"positive control: {site.path} must still build a context in Shoot()");
                Assert.That(body, Does.Contain("perkFamily: State.PerkFamily"),
                    $"{site.path} must pass the family it was handed. FromWeapon cannot look it up " +
                    "itself — the definition does not carry @perk — so a missing argument here is " +
                    "silently 'this weapon has no perks'.");
                Assert.That(body, Does.Contain("ownerStats: _statSource"),
                    $"{site.path} must pass the owner too: the perk VALUES are Pers fields, so the " +
                    "family alone resolves nothing.");
            }
        }

        [Test]
        public void TheRangedAndMagicControllers_ScaleTheSpreadByThePerkDev()
        {
            // `perfDev` is authored in the shipped data, so `devMult` (Weapon.as:1038/:1460) is a live
            // term and not the dead seam an earlier comment claimed. Both controllers that draw a
            // muzzle angle must fold it.
            string ranged = SourceLint.ReadStripped("Sim/Weapons/Controllers/RangedWeaponController.cs");
            string magic  = SourceLint.ReadStripped("Sim/Weapons/Controllers/MagicWeaponController.cs");

            Assert.That(ranged, Does.Contain("WeaponSpreadMath.PerkDevMult"),
                "positive control: the helper has to be called from the ranged deviation");
            Assert.That(magic, Does.Contain("WeaponSpreadMath.PerkDevMult"),
                "a spell inherits the same deviation draw (WMagic calls super.shoot)");

            // The magic controller is the one that had NO deviation at all: it fired down State.Rot
            // with only the pellet fan, which made a_magic's deviation='10' inert.
            string shoot = SourceLint.MethodBody(magic, "private void Shoot()");
            Assert.That(shoot, Does.Contain("WeaponSpreadMath.Deviation("),
                "WMagic reaches Weapon.as:1460 through super.shoot(), so the controller must draw it");
            Assert.That(shoot, Does.Contain("State.Rot + deviation"),
                "…and add it to the shot's angle. Drawing a number and not using it is the same " +
                "silent no-op as not drawing one.");

            // Both controllers must compute AS3's `storona` explicitly: State.X < aim.x is +1
            // (facing right) and everything else is -1, including a straight-vertical aim
            // (Weapon.as:1060-1067). Mathf.Sign(0f) is +1 in Unity, so relying on it silently
            // flipped the recoil lift on straight up/down shots.
            string rangedShoot = SourceLint.MethodBody(ranged, "private void Shoot()");
            const string explicitFacing = "float facingSign = State.X < _lastAimTarget.x ? 1f : -1f;";
            Assert.That(rangedShoot, Does.Contain(explicitFacing),
                "RangedWeaponController must derive the recoil facing sign from State.X < aim.x, " +
                "not Mathf.Sign(State.X - aim.x), whose zero case is +1 instead of AS3's -1.");
            Assert.That(rangedShoot, Does.Not.Contain("Mathf.Sign"),
                "Mathf.Sign has no AS3 storona equivalent at zero; keep the explicit comparison.");
            Assert.That(shoot, Does.Contain(explicitFacing),
                "MagicWeaponController inherits Weapon.as:1496 and must use the same explicit storona sign.");
            Assert.That(shoot, Does.Not.Contain("Mathf.Sign"),
                "Mathf.Sign(0) would flip the magic shot's lift on a straight-vertical aim.");
        }

        // ── 9. The pane and the shot must print the same spell number ───────────
        //
        // The play-test that started this round was not "the damage is wrong" but "the pane says 38
        // and I do not feel 38". A pane that disagrees with the shot is a different defect from a
        // shot that disagrees with the oracle, and it is the one a player sees. These three lints
        // pin the rules WMagic overrides, on BOTH sides of the seam.
        //
        // The pane cannot be exercised offline at all: BuildWeaponInfoText takes a WeaponDefinition,
        // which is a ScriptableObject, and CreateInstance throws SecurityException outside the
        // editor. That is why the arithmetic is asserted here and the shared inputs are asserted
        // behaviourally in DamageContextFromWeaponTests.

        private const string PanePath = "UI/PipBuck/Pages/PipPageInvView.cs";
        private const string MagicControllerPath = "Sim/Weapons/Controllers/MagicWeaponController.cs";
        private const string DamageContextPath = "Sim/Combat/DamageContext.cs";

        [Test]
        public void TheWeaponPane_DoesNotGiveASpellTheOverQualificationBonus()
        {
            string pane = SourceLint.ReadStripped(PanePath);

            Assert.That(pane, Does.Contain("float skillPlusDam ="),
                "positive control: the pane still computes the over-qualification bonus");

            // WMagic.resultDamage is `(p1 + damAdd) * damMult * p2` (WMagic.as:100-103) — it does not
            // multiply by skillPlusDam at all. A spell therefore has to pass 1.
            Assert.That(pane, Does.Contain("tip == 5 || razn >= 0"),
                "the pane must exclude tip 5 from skillPlusDam, or it prints a number the shot can " +
                "never deal: at magic tier 5 a_magic (lvl 0) has razn -5, i.e. x1.5");

            string context = SourceLint.ReadStripped(DamageContextPath);
            Assert.That(context, Does.Contain("bool isMagic"),
                "positive control: the shot factory still names the magic branch");
            Assert.That(context, Does.Contain("(isMagic || isThrown)"),
                "…and it must be one of the shapes that suppresses skillPlusDamage. The pane and the " +
                "shot disagreeing on this term is a 50% error in the direction the player checks.");
        }

        [Test]
        public void TheWeaponPane_FoldsSpellsDamMultForASpell()
        {
            string pane = SourceLint.ReadStripped(PanePath);

            Assert.That(pane, Does.Contain("float damMult = stats != null ? stats.allDamMult : 1f;"),
                "positive control: the pane still starts damMult at allDamMult (Weapon.as:979)");

            // WMagic.setPers:97 runs after the base setPers, so a spell's damMult is
            // allDamMult x spellsDamMult. Without this the pane ignores every spell-damage perk.
            const string fold = "damMult *= stats != null ? stats.spellsDamMult : 1f;";
            Assert.That(pane, Does.Contain(fold),
                "the pane must fold spellsDamMult into a spell's damMult, or a spell-damage perk is " +
                "invisible in the only number the player reads");

            // …and it must be GUARDED, not folded for every weapon: gunsDamMult is the skill 2/3/4
            // term and spellsDamMult is magic-only, so applying either unconditionally inflates the
            // other four skill families.
            int guard = pane.IndexOf("if (tip == 5)", System.StringComparison.Ordinal);
            int at    = pane.IndexOf(fold, System.StringComparison.Ordinal);
            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "the spellsDamMult fold must sit under an `if (tip == 5)` guard");
            Assert.That(guard, Is.LessThan(at),
                "…and the guard must come BEFORE the fold, or the fold runs for every weapon");

            // The shot side must compose the same product. The magic controller owns it because
            // `damMult` is a setPers value and the controller is what calls setPers.
            string magic = SourceLint.ReadStripped(MagicControllerPath);
            Assert.That(magic, Does.Contain("AllDamMult * _statSource.SpellsDamMult"),
                "the shot must use the same product the pane prints: allDamMult x spellsDamMult");
        }

        [Test]
        public void TheWeaponPane_ReadsTheSamePerkFamilyTheShotDoes()
        {
            string pane = SourceLint.ReadStripped(PanePath);

            // The pane was ALREADY reading the family before the shot was, which is how the
            // disagreement surfaced: it printed perk-scaled damage for a shot that applied none.
            // Now that both read it, the pair is what has to stay true.
            Assert.That(pane, Does.Contain("CharacterStats.IsWeaponPerkId(extras.Perk)"),
                "positive control: the pane still gates the perk pass on a real family");
            Assert.That(pane, Does.Contain("stats.WeaponPerkStat(extras.Perk,"),
                "the pane must read the family's Pers stats — without it every perk weapon shows " +
                "setPers's defaults (damAdd 0, pierAdd 0, critchAdd 0, consMult 1)");

            // The needle is the CALL, not the suffix literal: ReadStripped blanks `\"Dam\"`, so a
            // suffix-pinned lint would be asserting on whitespace.
            string context = SourceLint.ReadStripped(DamageContextPath);
            Assert.That(context, Does.Contain("ownerStats.WeaponPerkStat(perkFamily,"),
                "…and the shot must read the SAME channel off the family it was handed");
            Assert.That(context, Does.Contain("string perkFamily"),
                "the factory takes the family as a parameter precisely because the definition does " +
                "not carry @perk; dropping the parameter would make every weapon perkless");
        }

        // ── 9b. The other numbers the pane prints ────────────────────────────────
        //
        // The three tests above cover the damage line. The pane also prints crit chance and
        // penetration, and both are computed on BOTH sides of the seam — the pane for display, the
        // shot for real — so the same class of drift applies: drop a term on one side and the
        // player reads a number the game will not produce. There is no behavioural test that can
        // see this, because the pane cannot run offline (WeaponDefinition is a ScriptableObject).
        //
        // Deliberately NOT pinned: the thrown weapon's damage shape. AS3's own pane calls
        // `w.resultDamage(...)`, and `WThrow` does not override it (only WMagic and WClub do), so
        // the oracle's pane shows the BASE formula for a thrown weapon while `WThrow.shoot` uses
        // the halved `(1+(_loc1_-1)*0.5)` shape. The port mirrors both halves, so the pane and the
        // shot disagree for tip 4 exactly as AS3 does. A lint asserting they agree would be
        // asserting against the oracle.

        [Test]
        public void TheWeaponPane_GuardsGunsDamMultByTheSameThreeSkillCodesAsTheShot()
        {
            string pane = SourceLint.ReadStripped(PanePath);

            Assert.That(pane, Does.Contain("if (skill == 2 || skill == 3 || skill == 4)"),
                "the pane must multiply gunsDamMult for exactly the three gun skill codes " +
                "(Weapon.as:980-983). Applying it unconditionally inflates melee/magic/thrown, and " +
                "dropping a code silently makes one gun family ignore every gun damage perk");

            string ranged = SourceLint.ReadStripped("Sim/Weapons/Controllers/RangedWeaponController.cs");
            Assert.That(ranged, Does.Contain("_def.skillLevel == 2 || _def.skillLevel == 3 || _def.skillLevel == 4"),
                "…and the shot must use the SAME three codes, or the pane prints a multiplier the " +
                "bullet does not carry");
        }

        [Test]
        public void TheWeaponPane_ShowsTheSameCritChanceTheShotRolls()
        {
            string pane = SourceLint.ReadStripped(PanePath);

            // Weapon.setBullet:1696 — `b.critCh = weapon.critCh + owner.critCh + weapon.critchAdd`.
            // The three terms are in a different ORDER here than in the shot; that is harmless for a
            // sum, so the lint pins the three terms being present, not their order.
            Assert.That(pane, Does.Contain("float critChance = def.critChance + critchAdd +"),
                "the pane must add the perk family's Critch (rifle → rifleCritch) to the row's own");
            Assert.That(pane, Does.Contain("stats.critCh"),
                "…and the owner's crit channel; without it a crit perk is invisible in the one number " +
                "the player reads");

            string context = SourceLint.ReadStripped(DamageContextPath);
            Assert.That(context, Does.Contain("float shotCritChance = def.critChance + ownerCritChance + perkCritAdd;"),
                "the shot must roll the same three terms the pane prints");
        }

        [Test]
        public void TheWeaponPane_AddsTheSamePerkPierceTheShotCarries()
        {
            string pane = SourceLint.ReadStripped(PanePath);

            // Weapon.as:1672 — `b.pier = weapon.pier + weapon.pierAdd + ammoPier`; the pane shows the
            // weapon's half only (it has no loaded round). The perk term must be on BOTH.
            Assert.That(pane, Does.Contain("def.armorPenetration + pierAdd"),
                "the pane must include the perk family's Pier (shot → shotPier, acute → acutePier)");
            Assert.That(pane, Does.Contain("def.armorPenetration + pierAdd > 0"),
                "…and the >0 gate must count the perk term too, or a 0-base perk-pierce weapon " +
                "prints no penetration line at all");

            string context = SourceLint.ReadStripped(DamageContextPath);
            Assert.That(context, Does.Contain("def.piercing + perkPierceAdd + ammoPierce"),
                "the shot must carry the same perk term the pane prints");
        }

        /// <summary>
        /// Regression guard for the unarmed <c>NullReferenceException</c> in
        /// <c>PlayerWeaponLoadout.ResolveHoldPoint()</c> when <c>_current</c> is null (e.g., when
        /// the player starts unarmed and <c>FixedUpdate</c> ticks <c>TickThrowWeapon</c>,
        /// <c>TickPunch</c>, and <c>ConsumePendingPlans(ResolveHoldPoint())</c>).
        ///
        /// <para>AS3 <c>UnitPlayer.setWeaponPos(param1:int = 0)</c> defaults <c>tip</c> to <c>0</c>
        /// when no weapon is held, and each weapon calls <c>owner.setWeaponPos(this.tip)</c>
        /// (<c>Weapon.as:919</c>) with its own <c>tip</c>.</para>
        /// </summary>
        [Test]
        public void ResolveHoldPoint_HandlesUnarmedStateWithoutDereferencingCurrent()
        {
            string source = SourceLint.ReadStripped(LoadoutPath);
            string resolveBody = SourceLint.MethodBody(source, "private Vector2 ResolveHoldPoint(");

            Assert.That(resolveBody, Does.Contain("WeaponHoldPointMath.Resolve"),
                "positive control: this has to be ResolveHoldPoint's real body");
            Assert.That(resolveBody, Does.Not.Contain("_current.State.Def"),
                "ResolveHoldPoint runs while unarmed (TickPunch, TickThrowWeapon, FixedUpdate); " +
                "unconditionally dereferencing _current.State.Def throws NullReferenceException");
            Assert.That(resolveBody, Does.Contain("weaponDef ?? _current?.State?.Def"),
                "ResolveHoldPoint must prefer an explicit weapon definition and fall back null-safely to _current");
            Assert.That(resolveBody, Does.Contain("def != null ? (int)def.weaponType : 0"),
                "unarmed hold-point resolution must fall back to tip 0 (AS3 setWeaponPos(param1:int = 0))");

            string punchBody = SourceLint.MethodBody(source, "private void TickPunch()");
            Assert.That(punchBody, Does.Contain("ResolveHoldPoint(_punchController.State?.Def)"),
                "TickPunch must pass its own weapon definition (AS3 Weapon.as:919 setWeaponPos(this.tip))");

            string throwBody = SourceLint.MethodBody(source, "private void TickThrowWeapon()");
            Assert.That(throwBody, Does.Contain("ResolveHoldPoint(_throwController.State?.Def)"),
                "TickThrowWeapon must pass its own weapon definition (AS3 Weapon.as:919 setWeaponPos(this.tip))");
        }

        // ── 10. The dropped press: the request must survive a zero-frame tick ───
        //
        // Play-test report 2026-12-20: F/Buckhooves "works about 60% of the time". The cause is
        // cadence, not the strike: FixedUpdate runs at 50 Hz and the weapon's flash frame at 30 Hz, so
        // two ticks in five process zero frames — and TickPunch used to clear the pending press on
        // them anyway. The latch is now ThrownWeaponController's ProcessedFlashFrame contract.

        /// <summary>
        /// <c>TickPunch</c> must clear <c>_punchRequested</c> and release the trigger only after the
        /// controller reports that it actually ran a flash frame.
        /// </summary>
        [Test]
        public void TickPunch_HoldsTheRequestUntilAFlashFrameWasProcessed()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(LoadoutPath), "private void TickPunch()");

            Assert.That(body, Does.Contain("_punchController.Tick"),
                "positive control: this has to be TickPunch's real body");

            int ticked  = body.IndexOf("_punchController.Tick", System.StringComparison.Ordinal);
            int guard   = body.IndexOf("_punchController.ProcessedFlashFrame", System.StringComparison.Ordinal);
            int cleared = body.IndexOf("_punchRequested = false", System.StringComparison.Ordinal);

            Assert.That(guard, Is.GreaterThanOrEqualTo(0),
                "the press must stay armed across a zero-frame tick: 50 Hz FixedUpdate vs a 30 Hz " +
                "cadence drops ~40% of presses otherwise");
            Assert.That(cleared, Is.GreaterThan(ticked),
                "positive control: the release still has to happen, after the tick");
            Assert.That(guard, Is.LessThan(cleared),
                "clearing the request must be conditional on ProcessedFlashFrame, not on `fire` alone");
        }

        /// <summary>
        /// <c>Punch</c> must refuse a press while the hooves are mid-strike — AS3's
        /// <c>t_work == 0</c> term (<c>UnitPlayer.as:2377</c>) — and it must do so <b>before</b> it
        /// latches the request or starts the swing animation.
        /// </summary>
        [Test]
        public void Punch_RefusesAPressWhileTheHoovesAreBusy()
        {
            string body = SourceLint.MethodBody(
                SourceLint.ReadStripped(LoadoutPath), "public bool Punch(bool runHeld)");

            Assert.That(body, Does.Contain("_punchController == null"),
                "positive control: this has to be Punch's real body");

            int busy  = body.IndexOf("_punchController.IsBusy", System.StringComparison.Ordinal);
            int latch = body.IndexOf("_punchRequested = true", System.StringComparison.Ordinal);
            int anim  = body.IndexOf("TriggerStrikeAnimation", System.StringComparison.Ordinal);

            Assert.That(busy, Is.GreaterThanOrEqualTo(0),
                "a press during an active strike is refused, not queued behind it (AS3 t_work == 0)");
            Assert.That(latch, Is.GreaterThan(busy),
                "the busy check has to come before the request is latched");
            Assert.That(anim, Is.GreaterThan(latch),
                "and the strike animation must only start for a press that was actually accepted");
        }

        // ── 11. Keyboard.SHIFT is both shifts ─────────────────────────────────

        private const string InputReaderPath = "Core/Input/InputReader.cs";
        private const string InputSettingsPath = "Core/Input/PfeInputSettings.cs";

        /// <summary>
        /// AS3 binds <c>keyRun</c> to <c>Keyboard.SHIFT</c> (<c>Ctr.as:19</c>), which is the
        /// <b>left and right</b> key. The port's Dash action only carried the configured primary
        /// (Left Shift by default), so Right Shift + F could never throw the back kick.
        ///
        /// <para>The path is a constant on <see cref="PfeInputSettings"/> rather than a serialized
        /// field: an asset saved before this change would otherwise never receive it.</para>
        /// </summary>
        [Test]
        public void InputReader_AddsRightShiftAsASecondRunKey()
        {
            string reader = SourceLint.ReadStripped(InputReaderPath);
            string settings = SourceLint.ReadStripped(InputSettingsPath);

            Assert.That(reader, Does.Contain("Dash = BuildButtonAction("),
                "positive control: this has to be the Dash binding block");
            Assert.That(reader, Does.Contain("PfeInputSettings.RightShiftBindingPath"),
                "InputReader must add the Right Shift binding beside the configured dash binding");
            Assert.That(settings, Does.Contain("RightShiftBindingPath ="),
                "the path has to be declared once, in the settings type both sides read");
        }

        // ── 12. HOOF-02: synchronous sweeps, dedup, dedicated volume, impact noise ──

        /// <summary>
        /// The hooves must own a dedicated <see cref="MeleeHitVolume"/> rather than borrowing the
        /// equipped melee weapon's <c>_meleeHitVolume</c>. Sharing one volume let equipping or
        /// swinging a melee weapon clobber an in-flight hoof strike (and vice versa), whereas AS3
        /// gives <c>WKick</c> its own <c>Bullet</c> beside the held weapon (<c>UnitPlayer.as:431</c>).
        /// </summary>
        [Test]
        public void PlayerWeaponLoadout_GivesTheHoovesADedicatedHitVolume()
        {
            string source = SourceLint.ReadStripped(LoadoutPath);

            Assert.That(source, Does.Contain("private MeleeHitVolume _hoofHitVolume;"),
                "positive control: the dedicated hoof volume field must exist");
            Assert.That(source, Does.Contain("ResolveHoofHitVolume()"),
                "the dedicated hoof volume must be built/resolved at runtime");

            string resolve = SourceLint.MethodBody(source, "private MeleeHitVolume ResolveHoofHitVolume()");
            Assert.That(resolve, Does.Contain("SweepThickness"),
                "the dedicated hoof volume must narrow its sweep thickness (0.08 = 8 px)");

            string build = SourceLint.MethodBody(source, "private void BuildPunchWeapon()");
            Assert.That(build, Does.Contain("CreateHoofStrike"),
                "positive control: this has to be BuildPunchWeapon's real body");
            Assert.That(build, Does.Contain("_punchController.HitVolume = _hoofHitVolume"),
                "the hooves must drive their own volume, not the melee weapon's shared one");
            Assert.That(build, Does.Not.Contain("_punchController.HitVolume = _meleeHitVolume"),
                "sharing _meleeHitVolume lets an equipped melee swing clobber an active hoof strike");
        }

        /// <summary>
        /// <c>MeleeHitVolume</c> must keep AS3's per-swing target dedup (<c>Bullet.parr</c>) and resolve
        /// unit hits synchronously inside <c>BindMove</c> (matching <c>Bullet.bindMove</c> calling
        /// <c>run()</c> immediately), so all five hoof lines resolve on the single fire frame.
        /// </summary>
        [Test]
        public void MeleeHitVolume_DedupsTargetsPerSwing_AndSweepsUnitsSynchronously()
        {
            string source = SourceLint.ReadStripped(HitVolumePath);

            Assert.That(source, Does.Contain("_hitTargetsThisSwing"),
                "positive control: the per-swing target set must exist (AS3 Bullet.parr)");

            string active = SourceLint.MethodBody(source, "public void SetActive(bool active)");
            Assert.That(active, Does.Contain("_hitTargetsThisSwing.Clear()"),
                "the target dedup must reset on each swing's enable edge");

            string bind = SourceLint.MethodBody(source, "public void BindMove(Vector2 prevTip, Vector2 currTip)");
            Assert.That(bind, Does.Contain("SweepUnitsAlongSegment(prevTip, currTip)"),
                "BindMove must resolve unit contacts immediately, not wait for a physics step");

            string sweep = SourceLint.MethodBody(source,
                "private void SweepUnitsAlongSegment(Vector2 prevTip, Vector2 currTip)");
            Assert.That(sweep, Does.Contain("Physics2D.OverlapCapsule("),
                "the synchronous unit sweep must query the capsule overlap");
            Assert.That(sweep, Does.Contain("TryApplyUnitHit("),
                "every found collider must go through the shared unit-hit path");

            string hit = SourceLint.MethodBody(source, "private void TryApplyUnitHit(Collider2D other)");
            Assert.That(hit, Does.Contain("_hitTargetsThisSwing.Add(damageable)"),
                "a unit may be hit at most once per swing even when several lines cross it");
            Assert.That(hit, Does.Contain("damageable.CanBeHit"),
                "corpse parity: gate on CanBeHit, not IsAlive");

            int gate = hit.IndexOf("IsLineBlockedTo(other)", System.StringComparison.Ordinal);
            int add  = hit.IndexOf("_hitTargetsThisSwing.Add(damageable)", System.StringComparison.Ordinal);
            Assert.That(gate, Is.GreaterThanOrEqualTo(0),
                "positive control: the wall LoS gate has to remain in the shared hit path");
            Assert.That(add, Is.GreaterThan(gate),
                "the dedup must come AFTER the LoS gate, so a blocked corner line cannot consume " +
                "the target's one hit before a clear line reaches it");
        }

        /// <summary>
        /// The hoof/melee noise (400 px for the punch) is <c>Unit.crash(bullet)</c>'s
        /// <c>makeNoise(weap.noise, true)</c>, reached only from the tile/door arm of
        /// <c>Bullet.run</c>. An empty swing must stay silent.
        /// </summary>
        [Test]
        public void MeleeHitVolume_EmitsNoiseOnlyOnTileOrDoorImpact()
        {
            string source = SourceLint.ReadStripped(HitVolumePath);

            string sweep = SourceLint.MethodBody(source,
                "private void SweepTilesForImpact(Vector2 prevTip, Vector2 currTip)");
            Assert.That(sweep, Does.Contain("noiseRadius"),
                "the impact noise radius comes from the weapon definition");
            Assert.That(sweep, Does.Contain("MakeNoise("),
                "it must go through the same UnitController.MakeNoise path as projectile noise");

            int latch = sweep.IndexOf("_tileHitThisSwing = true", System.StringComparison.Ordinal);
            int noise = sweep.IndexOf("MakeNoise(", System.StringComparison.Ordinal);
            Assert.That(latch, Is.GreaterThanOrEqualTo(0),
                "positive control: the one-tile latch is still there");
            Assert.That(noise, Is.GreaterThan(latch),
                "noise must fire only after a surface was actually hit, not on an empty swing");

            string unarmed = SourceLint.ReadStripped(UnarmedControllerPath);
            string melee = SourceLint.ReadStripped("Sim/Weapons/Controllers/MeleeWeaponController.cs");
            Assert.That(unarmed, Does.Contain("makeNoise:        false"),
                "hoof plans must not announce noise on an empty swing");
            Assert.That(melee, Does.Contain("makeNoise:        false"),
                "melee plans must not announce noise on an empty swing");
        }

        /// <summary>
        /// The hoof probe must answer <c>HoofTileProbe.Missing</c> when there is no room/query, and
        /// the strike sound must play at the owner's body position (AS3 <c>WKick.as:30-31, :81, :105</c>).
        /// </summary>
        [Test]
        public void PlayerWeaponLoadout_ProbesMissingTilesAndPlaysHoofSoundAtTheBody()
        {
            string source = SourceLint.ReadStripped(LoadoutPath);

            string probe = SourceLint.MethodBody(source,
                "private HoofTileProbe ProbeTileForHoofStrike(Vector2 world)");
            Assert.That(probe, Does.Contain("HoofTileProbe.Missing"),
                "a null room/query must answer Missing (getAbsTile null), not (exists=true, 0)");
            Assert.That(probe, Does.Not.Contain("new HoofTileProbe(true, 0f)"),
                "the old null-room fallback marked air as existing with threshold 0");
            Assert.That(probe, Does.Contain("TryProbeDoorProp("),
                "closed doors/barricades carry their own threshold on the prop");

            string tickPunch = SourceLint.MethodBody(source, "private void TickPunch()");
            Assert.That(tickPunch, Does.Contain("_ownerUnit.transform.position"),
                "AS3 WKick plays the strike sample at owner.X/owner.Y");
            Assert.That(tickPunch, Does.Not.Contain("_soundService?.Play(strikeSound, holdPoint)"),
                "the old hold-point playback placed the hoof sound at the wrong body height");
        }

        // ── 13. HOOF-04: WPunch (scorpion punch) plumbing ─────────────────────
        //
        // WPunch.as:28-64 emits a standard Bullet via Weapon.shoot(), then stamps b.liv = 5,
        // b.probiv = 1, b.retDam = true and plays m_med. The bullet flags ride ShotPlan into the
        // spawner, the factory and Projectile; the mount plays the hard-coded strike sample; the
        // scorpion's BeastController/BeastBrain fire the mounted punch.

        private const string ShotPlanPath         = "Sim/Weapons/ShotPlan.cs";
        private const string ProjectilePath       = "Entities/Weapons/Projectile.cs";
        private const string ProjectileFactoryPath = "Systems/Combat/ProjectileFactory.cs";
        private const string ProjectileSpawnerPath = "Systems/Weapons/ProjectileSpawner.cs";
        private const string BeastControllerPath  = "Entities/Enemies/Archetypes/Beast/BeastController.cs";
        private const string BeastBrainPath       = "Entities/Enemies/Archetypes/Beast/BeastBrain.cs";
        private const string EnemyWeaponMountPath = "Systems/Weapons/EnemyWeaponMount.cs";

        /// <summary>
        /// <see cref="PunchWeaponController"/> mirrors <c>WPunch.as</c> constants and emits a
        /// <see cref="ShotKind.Projectile"/> plan carrying the post-<c>shoot()</c> bullet stamps.
        /// </summary>
        [Test]
        public void PunchWeaponController_EmitsTheAs3PunchShot_AndIsRoutedByTheFactory()
        {
            string unarmed = SourceLint.ReadStripped(UnarmedControllerPath);

            Assert.That(unarmed, Does.Contain("public sealed class PunchWeaponController : IWeaponController"),
                "AS3 WPunch lives beside WKick's controller (same namespace, no new .cs file).");
            Assert.That(unarmed, Does.Contain("FireFrameOffset = 5"), "WPunch.as:28 — rapid - 5.");
            Assert.That(unarmed, Does.Contain("BulletLifetimeFrames = 5"), "WPunch.as:46 — b.liv = 5.");
            Assert.That(unarmed, Does.Contain("BulletPenetration = 1f"), "WPunch.as:62 — b.probiv = 1.");
            Assert.That(unarmed, Does.Contain("StrikeSoundId ="), "WPunch.as:60 — m_med.");

            string fire = SourceLint.MethodBody(unarmed, "private void FirePunch(Vector2 holdPoint)");
            Assert.That(fire, Does.Contain("DamageContext.FromWeapon("),
                "positive control: the punch builds its shot context here.");
            Assert.That(fire, Does.Contain("perkFamily: State.PerkFamily"),
                "the punch must pass the weapon's perk family like every other shot.");
            Assert.That(fire, Does.Contain("ownerStats: _statSource"),
                "the punch must pass the owner stats the perk channel reads.");
            Assert.That(fire, Does.Contain("ShotKind.Projectile"),
                "WPunch calls Weapon.shoot() and emits a Bullet, not a MeleeSweep.");
            Assert.That(fire, Does.Contain("lifetimeFramesOverride: BulletLifetimeFrames"),
                "b.liv = 5 must reach the ShotPlan.");
            Assert.That(fire, Does.Contain("penetrationOverride:    BulletPenetration"),
                "b.probiv = 1 must reach the ShotPlan.");

            string factory = SourceLint.ReadStripped(FactoryPath);
            Assert.That(factory, Does.Contain("new PunchWeaponController(state, _statSource)"),
                "punch > 0 must route to AS3 WPunch, not the player's WKick controller.");
        }

        /// <summary>
        /// <c>ShotPlan → ProjectileSpawner → ProjectileFactory → Projectile.Initialize</c>: the
        /// lifetime and penetration overrides must be carried and applied end to end.
        /// </summary>
        [Test]
        public void ProjectileFactory_And_InitializeHonorLifetimeAndPenetrationOverrides()
        {
            string plan = SourceLint.ReadStripped(ShotPlanPath);
            Assert.That(plan, Does.Contain("public readonly int LifetimeFramesOverride;"),
                "ShotPlan must carry the per-shot b.liv override (WPunch.as:46).");
            Assert.That(plan, Does.Contain("public readonly float PenetrationOverride;"),
                "ShotPlan must carry the per-shot b.probiv override (WPunch.as:62).");
            Assert.That(plan, Does.Contain("int lifetimeFramesOverride = 0"),
                "the plan constructor takes the lifetime override optionally (source-compatible).");
            Assert.That(plan, Does.Contain("float penetrationOverride  = -1f"),
                "the plan constructor takes the penetration override optionally, default -1f.");

            string spawner = SourceLint.MethodBody(
                SourceLint.ReadStripped(ProjectileSpawnerPath), "private void SpawnProjectile(ShotPlan plan)");
            Assert.That(spawner, Does.Contain("plan.PenetrationOverride >= 0f"),
                "the spawner must prefer the plan's penetration override over the definition's.");
            Assert.That(spawner, Does.Contain("penetrationOverride: shotPenetration"),
                "…and hand the chosen penetration to the factory.");
            Assert.That(spawner, Does.Contain("lifetimeFramesOverride: plan.LifetimeFramesOverride"),
                "the spawner must forward the plan's lifetime override to the factory.");

            string factorySource = SourceLint.ReadStripped(ProjectileFactoryPath);
            Assert.That(factorySource, Does.Contain("int lifetimeFramesOverride = 0"),
                "ProjectileFactory.Create must accept the optional lifetime override.");
            string create = SourceLint.MethodBody(
                factorySource,
                "public Projectile Create(WeaponDefinition weapon, Vector3 position, Vector2 direction,");
            Assert.That(create, Does.Contain("penetration: penetrationOverride ?? weapon.penetration"),
                "the factory must honor penetrationOverride over weapon.penetration.");
            Assert.That(create, Does.Contain("lifetimeFramesOverride: lifetimeFramesOverride"),
                "…and forward the lifetime override into Projectile.Initialize.");

            string projectileSource = SourceLint.ReadStripped(ProjectilePath);
            Assert.That(projectileSource, Does.Contain("int   lifetimeFramesOverride = 0"),
                "Projectile.Initialize must accept the optional lifetime override.");
            string init = SourceLint.MethodBody(
                projectileSource,
                "public void Initialize(float damage, float speed, Vector2 direction,");
            Assert.That(init, Does.Contain("if (lifetimeFramesOverride > 0)"),
                "a positive frame count overrides the normal lifetime.");
            Assert.That(init, Does.Contain("_lifetimeTimer = lifetimeFramesOverride / SimClock.FramesPerSecond;"),
                "AS3 b.liv = 5 is five canonical 30 Hz frames (WPunch.as:46).");
            Assert.That(init, Does.Contain("_penetration  = Mathf.Clamp01(penetration);"),
                "the penetration override is clamped to the 0..1 probiv budget.");
        }

        /// <summary>
        /// The scorpions mount their <c>WPunch</c> on an <see cref="EnemyWeaponMount"/>, and the brain
        /// fires it before falling back to contact damage.
        /// </summary>
        [Test]
        public void BeastControllerAndBrain_WireTheScorpionPunch()
        {
            string controller = SourceLint.ReadStripped(BeastControllerPath);

            Assert.That(controller, Does.Contain("public static string ScorpionPunchWeaponId(string unitId)"),
                "the pure unit-id mapping helper must exist.");
            Assert.That(controller, Does.Contain("string weaponId = ScorpionPunchWeaponId(def.id);"),
                "EnsurePunchWeapon must resolve the scorpion's WPunch weapon id from the unit id.");
            Assert.That(controller, Does.Contain("PunchMount = EquipWeapon(weaponId);"),
                "the weapon id must be mounted on EnemyWeaponMount.");
            Assert.That(controller, Does.Contain("public bool TryFireScorpionPunch(Vector2 aimTargetWorld)"),
                "the brain must have a fire entry point that reports whether a punch mount armed.");
            Assert.That(controller, Does.Contain("EnsurePunchWeapon();"),
                "Initialize / OnWeaponServicesReady must ensure the punch mount.");

            string controllerWithStrings = SourceLint.StripCommentsKeepStrings(System.IO.File.ReadAllText(
                System.IO.Path.Combine(SourceLint.ProjectRoot(), "Assets", "_PFE", BeastControllerPath)));
            foreach (string token in new[]
                     {
                         "\"scorp1\"", "\"scorppunch\"",
                         "\"scorp2\"", "\"scorp2punch\"",
                         "\"scorp3\"", "\"scorp3punch\"",
                     })
            {
                Assert.That(controllerWithStrings, Does.Contain(token),
                    $"UnitMonstrik.as:45-65 — {token} must be in ScorpionPunchWeaponId's table.");
            }

            string attack = SourceLint.MethodBody(
                SourceLint.ReadStripped(BeastBrainPath), "protected override void ExecuteAttackAction()");
            Assert.That(attack, Does.Contain("if (_isScorpion && _tPunch <= 0)"),
                "UnitMonstrik.as:500-508 — the scorpion punch arm.");
            Assert.That(attack, Does.Contain("TryFireScorpionPunch("),
                "the brain must fire the mounted WPunch instead of a raw contact hit.");

            int fire = attack.IndexOf("TryFireScorpionPunch(", System.StringComparison.Ordinal);
            int fallback = attack.IndexOf("_controller.TryContactAttack(target, 1.8f)", System.StringComparison.Ordinal);
            Assert.That(fire, Is.GreaterThanOrEqualTo(0));
            Assert.That(fallback, Is.GreaterThan(fire),
                "contact damage is only the fallback when TryFireScorpionPunch returns false.");
        }

        /// <summary>
        /// <c>WPunch.as:60</c> plays the hard-coded <c>m_med</c> sample at the owner's body position;
        /// the enemy mount must consume <see cref="PunchWeaponController.ConsumeStrikeSound"/> for it.
        /// </summary>
        [Test]
        public void EnemyWeaponMount_PlaysThePunchStrikeSoundAtTheOwnerBody()
        {
            string tick = SourceLint.MethodBody(
                SourceLint.ReadStripped(EnemyWeaponMountPath), "public void Tick(float dt)");

            Assert.That(tick, Does.Contain("_controller is PunchWeaponController punch"),
                "positive control: the mount must detect the punch controller.");
            Assert.That(tick, Does.Contain("punch.ConsumeStrikeSound()"),
                "WPunch.as:60 plays m_med on the fire frame; the enemy mount must consume that cue.");
            Assert.That(tick, Does.Contain("_sound.Play(strikeSound, bodyPosition"),
                "the strike sound plays at the owner body position (Snd.ps(\"m_med\", X, Y)).");
        }

        // ── 14. HOOF-03: stun proc, post-mitigation roll, b.retDam retaliation ──

        /// <summary>
        /// AS3 <c>Unit.as:1367-1369</c>: <c>if(node.@retdam.length()) this.retDamage = node.@retdam &gt; 0;</c>.
        /// The parser must distinguish the attribute's value from its absence, or the default cannot be
        /// preserved.
        /// </summary>
        [Test]
        public void UnitExtrasParser_ParseRetDamage_ReadsTheValue_AndReportsAbsentAsNull()
        {
            const string withOne  = "<unit id='slime'><param retdam='1' trup='0'/></unit>";
            const string withZero = "<unit id='raider1'><param retdam='0'/></unit>";
            const string absent   = "<unit id='raider1'><param trup='1'/></unit>";
            const string noParam  = "<unit id='raider1'/>";

            Assert.AreEqual((bool?)true,
                PFE.Data.Definitions.UnitExtrasParser.ParseRetDamage(withOne),
                "retdam='1' means this.retDamage = node.@retdam > 0.");
            Assert.AreEqual((bool?)false,
                PFE.Data.Definitions.UnitExtrasParser.ParseRetDamage(withZero),
                "retdam='0' is explicitly false, not absent.");
            Assert.IsNull(PFE.Data.Definitions.UnitExtrasParser.ParseRetDamage(absent),
                "an absent attribute leaves the field at its false default.");
            Assert.IsNull(PFE.Data.Definitions.UnitExtrasParser.ParseRetDamage(noParam),
                "no <param> node is absence, not false.");
        }

        /// <summary>
        /// The exact nine units in <c>AllData.as</c> that author <c>&lt;param retdam='1'/&gt;</c>
        /// (<c>ebloat</c>, <c>slime</c>, <c>cryoslime</c>, <c>pinkslime</c>, <c>necros</c>,
        /// <c>vortex</c>, <c>roller</c>, <c>roller2</c>, <c>turret3</c>) must serialize
        /// <c>retDamage: 1</c>, and a non-retdam unit must not.
        /// </summary>
        [Test]
        public void TheNineRetdamUnitAssets_AreMarkedRetDamage_AndRaider1IsNot()
        {
            string unitsDir = System.IO.Path.Combine(
                SourceLint.ProjectRoot(), "Assets", "_PFE", "Data", "Resources", "Units");

            foreach (string id in new[]
                     {
                         "ebloat", "slime", "cryoslime", "pinkslime", "necros",
                         "vortex", "roller", "roller2", "turret3",
                     })
            {
                string path = System.IO.Path.Combine(unitsDir, id + ".asset");
                Assert.IsTrue(System.IO.File.Exists(path), "unit asset missing: " + path);
                string text = System.IO.File.ReadAllText(path);
                Assert.That(text, Does.Contain("retDamage: 1"),
                    id + " authors <param retdam='1'/> in AllData.as and must carry retDamage: 1.");
            }

            string raider1Path = System.IO.Path.Combine(unitsDir, "raider1.asset");
            Assert.IsTrue(System.IO.File.Exists(raider1Path), "control asset missing: " + raider1Path);
            string raider1 = System.IO.File.ReadAllText(raider1Path);
            Assert.That(raider1, Does.Not.Contain("retDamage: 1"),
                "raider1 authors no retdam and must not be marked as a retaliating target.");
        }

        /// <summary>
        /// <c>UnitController</c> must implement <see cref="IContactRetaliator"/> and
        /// <c>TryRetaliationContactAttack</c> must skip the AABB test that <c>attKorp</c>/<c>TryContactAttack</c>
        /// applies — AS3 <c>Unit.as:4083</c> calls <c>param1.owner.udarUnit(this)</c> directly because a
        /// hoof kick or scorpion punch can land without the body boxes overlapping.
        /// </summary>
        [Test]
        public void UnitController_ImplementsContactRetaliator_WithoutAnOverlapTestInRetaliation()
        {
            string source = SourceLint.ReadStripped(UnitControllerPath);

            Assert.That(source, Does.Contain("IContactRetaliator"),
                "UnitController must implement IContactRetaliator so DamageSystem can call it back.");
            Assert.That(source, Does.Contain("RetaliatesOnContact => _stats != null && _stats.retDamage"),
                "RetaliatesOnContact must read UnitDefinition.retDamage (Unit.as:190, 1367-1369).");

            string retaliation = SourceLint.MethodBody(
                source, "public virtual bool TryRetaliationContactAttack(");
            Assert.That(retaliation, Does.Contain("ExecuteContactAttack("),
                "the retaliation must reuse the shared contact attack body (variance, grant, report).");
            Assert.That(retaliation, Does.Not.Contain("CollisionBoxesOverlap"),
                "AS3 Unit.as:4083 calls udarUnit directly without attKorp's AABB overlap test.");

            string normal = SourceLint.MethodBody(
                source, "public virtual bool TryContactAttack(UnitController target, float damageScale = 1f)");
            Assert.That(normal, Does.Contain("CollisionBoxesOverlap"),
                "positive control: the ordinary contact attack still requires overlapping boxes.");
            Assert.That(normal, Does.Contain("ExecuteContactAttack("),
                "positive control: the ordinary path shares the same body.");
        }

        /// <summary>
        /// Both hit reporters must hand the firing unit along as the <c>PendingDamage.Attacker</c>, and
        /// the projectile's owner reference must clear on pool reset (a pooled round must not keep the
        /// previous shot's shooter).
        /// </summary>
        [Test]
        public void MeleeHitVolume_And_Projectile_PassTheOwnerUnitAsTheAttacker()
        {
            string hitVolume = SourceLint.ReadStripped(HitVolumePath);
            string hitBody = SourceLint.MethodBody(hitVolume, "private void TryApplyUnitHit(Collider2D other)");
            Assert.That(hitBody, Does.Contain("PendingDamage.Direct("),
                "positive control: the melee path still reports a Direct hit.");
            Assert.That(hitBody, Does.Contain("attacker: _ownerUnit"),
                "MeleeHitVolume must pass the swinging unit so a retDamage target can retaliate.");

            string projectile = SourceLint.ReadStripped(ProjectilePath);
            string directBody = SourceLint.MethodBody(
                projectile, "private DamageVerdict ApplyDirectDamage(IDamageable target, Vector3 targetPos,");
            Assert.That(directBody, Does.Contain("PendingDamage.Direct("),
                "positive control: the projectile path still reports a Direct hit.");
            Assert.That(directBody, Does.Contain("attacker: _ownerUnit"),
                "Projectile must pass the firing unit on its direct hits.");

            string resetBody = SourceLint.MethodBody(projectile, "public void ResetProjectile()");
            Assert.That(resetBody, Does.Contain("_ownerUnit"),
                "a pooled round must clear _ownerUnit so the next shot cannot inherit the previous shooter.");
            Assert.That(resetBody, Does.Contain("= null;"),
                "the reset must null _ownerUnit.");

            string spawner = SourceLint.ReadStripped(ProjectileSpawnerPath);
            string spawnBody = SourceLint.MethodBody(spawner, "private void SpawnProjectile(ShotPlan plan)");
            Assert.That(spawnBody, Does.Contain("SetOwnerUnit("),
                "ProjectileSpawner must stamp the firing unit onto every spawned round.");
        }

        /// <summary>
        /// M6: AS3 rolls stun/contusion against <c>param1 / this.maxhp</c> after <c>Unit.damage()</c> has
        /// already reduced <c>param1</c> in place. The port must use <c>outcome.HpDamage</c>, not the raw
        /// <c>ctx.BaseDamage</c>.
        /// </summary>
        [Test]
        public void DamageSystem_ApplyOnHitEffects_UsesThePostMitigationOutcomeDamage()
        {
            string source = SourceLint.ReadStripped("Systems/Combat/DamageSystem.cs");
            string body = SourceLint.MethodBody(source, "private void ApplyOnHitEffects(");

            Assert.That(source, Does.Contain("private void ApplyOnHitEffects(in PendingDamage hit, IDamageable target, in DamageOutcome outcome, IRngService rng)"),
                "ApplyOnHitEffects must receive the resolved outcome (the same value EmitBloodSpray reads).");
            Assert.That(body, Does.Contain("float appliedDamage = outcome.HpDamage;"),
                "the stun/contusion rolls must read the post-mitigation HpDamage.");
            Assert.That(body, Does.Contain("appliedDamage / MaxHealthOf(target)"),
                "the rolls must divide the post-mitigation figure by maxhp (Unit.as:3752, 3760, 3816).");
            Assert.That(body, Does.Not.Contain("ctx.BaseDamage"),
                "a roll against raw ctx.BaseDamage would let high armour prevent damage but not stun.");
        }
    }

    /// <summary>
    /// Pins the AS3 input/state gate on <c>PlayerCommandExecutor.PunchPressed</c>
    /// (<c>UnitPlayer.as:2377</c>) and the context members it reads.
    ///
    /// <para><b>Why a lint.</b> <c>PlayerCommandExecutor</c> is plain C# and constructible offline,
    /// but its gate reads a context seam; the fixture below proves the <i>source</i> of the gate —
    /// that every term the oracle names is actually consulted, in the executor and implemented from
    /// the player's own state — which a test double cannot show.</para>
    /// </summary>
    [TestFixture]
    public sealed class PlayerCommandExecutorPunchGateLintTests
    {
        private const string ExecutorPath = "Entities/Player/PlayerCommandExecutor.cs";
        private const string ControllerPath = "Entities/Player/PlayerController.cs";

        [Test]
        public void PunchPressed_EnforcesEveryAs3InputAndStateGate()
        {
            string source = SourceLint.ReadStripped(ExecutorPath);
            string body = SourceLint.MethodBody(source, "public void PunchPressed(bool kicked)");

            Assert.That(body, Does.Contain("_loadout.Punch"),
                "positive control: this has to be PunchPressed's real body");

            foreach (string gate in new[]
                     {
                         "_context.IsDowned",
                         "_context.ControlActive",
                         "_context.WorldPaused",
                         "_context.IsGrounded",
                         "_context.InBaseRoom",
                         "_context.IsLurked",
                         "_context.IsAlicorn",
                         "_context.AttackForever",
                         "_context.AttackPossible",
                     })
            {
                Assert.That(body, Does.Contain(gate),
                    $"PunchPressed must enforce {gate}: AS3 `UnitPlayer.as:2377` refuses the strike " +
                    "unless `!alicorn && stay && t_work == 0 && !loc.base && !lurked && " +
                    "attackForever <= 0 && atkPoss` and the control block is active.");
            }
        }

        [Test]
        public void TheContext_DeclaresThePreconditionsTheExecutorReads()
        {
            string source = SourceLint.ReadStripped(ExecutorPath);
            string iface = SourceLint.MethodBody(source, "public interface IPlayerContext");

            Assert.That(iface, Does.Contain("bool ControlActive"),
                "positive control: this has to be the context interface");

            foreach (string member in new[]
                     {
                         "bool IsGrounded",
                         "bool InBaseRoom",
                         "bool IsLurked",
                         "bool IsAlicorn",
                     })
            {
                Assert.That(iface, Does.Contain(member),
                    $"IPlayerContext must expose {member} for the punch gate; the AS3 condition " +
                    "names it and a host-side body needs the same question answered.");
            }
        }

        [Test]
        public void PlayerController_AnswersEachGateFromLivePlayerState()
        {
            string controller = SourceLint.ReadStripped(ControllerPath);

            Assert.That(controller, Does.Contain("public bool IsInBaseLand"),
                "positive control: the base-land answer has to exist on the player");

            foreach (string impl in new[]
                     {
                         "public bool IsGrounded => _owner.IsGrounded;",
                         "public bool InBaseRoom => _owner.IsInBaseLand;",
                         "public bool IsLurked => _owner._lurk != null && _owner._lurk.IsLurked;",
                         "public bool IsAlicorn => _owner.IsAlicornForm;",
                     })
            {
                Assert.That(controller, Does.Contain(impl),
                    $"PlayerCommandContext must answer {impl} from the controller's live state, not " +
                    "from a copied flag that can go stale.");
            }
        }
    }
}
