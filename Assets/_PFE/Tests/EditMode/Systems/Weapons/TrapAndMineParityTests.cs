using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using PFE.Core;
using PFE.Core.Rng;
using PFE.Data.Definitions;
using PFE.Entities.Enemies.Archetypes;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Systems.Combat;
using PFE.Systems.Interaction;
using PFE.Systems.Map;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.RPG;
using PFE.Systems.Security;
using PFE.Systems.Weapons;
using PFE.Tests.EditMode.Systems.Map.TileCollision;

namespace PFE.Tests.EditMode.Systems.Weapons
{
    /// <summary>
    /// Regression suite pinning the trap &amp; mine parity fixes against AS3
    /// (<c>UnitTrap.as</c>, <c>Mine.as</c>, <c>WThrow.as</c>, <c>Interact.as</c>).
    /// </summary>
    [TestFixture]
    public class TrapAndMineParityTests
    {
        private readonly List<Object> _created = new();

        [TearDown]
        public void TearDown()
        {
            for (int i = _created.Count - 1; i >= 0; i--)
            {
                if (_created[i] != null) Object.DestroyImmediate(_created[i]);
            }
            _created.Clear();
        }

        private GameObject Track(GameObject go)
        {
            _created.Add(go);
            return go;
        }

        private T Track<T>(T asset) where T : Object
        {
            _created.Add(asset);
            return asset;
        }

        private sealed class BearTrapVisualFixture
        {
            public TrapBrain Brain;
            public TrapController Controller;
            public BearTrapModule Module;
            public UnitViewRegistry Registry;
            public SpriteRenderer Renderer;
            public Sprite[] Frames;
        }

        private Sprite[] CreateSpriteSheet(int frameCount)
        {
            var texture = Track(new Texture2D(40, 20, TextureFormat.RGBA32, false));
            var frames = new Sprite[frameCount];
            for (int i = 0; i < frameCount; i++)
            {
                frames[i] = Track(Sprite.Create(texture, new Rect(0f, 0f, 40f, 20f), new Vector2(0.5f, 0.5f)));
            }
            return frames;
        }

        private BearTrapVisualFixture CreateBearTrapVisualFixture()
        {
            GameObject trapGo = Track(new GameObject("BearTrapVisual"));
            var trapDef = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            trapDef.id = "mtrap";
            trapDef.fraction = FactionType.Neutral;
            trapDef.width = 0.2f;
            trapDef.height = 0.2f;
            trapDef.health = 100;
            trapDef.damage = 24;
            trapDef.damageType = DamageType.Fang;
            trapDef.registrationPoint = new Vector2Int(-1, -1);

            Sprite[] frames = CreateSpriteSheet(BearTrapVisualTimeline.FrameCount);
            trapDef.spriteSheet = frames;
            trapDef.spriteSheetColumns = BearTrapVisualTimeline.FrameCount;
            trapDef.spriteSheetRows = 1;
            trapDef.sprite = frames[0];

            var visualGo = Track(new GameObject("Visual"));
            visualGo.transform.SetParent(trapGo.transform, false);
            SpriteRenderer renderer = visualGo.AddComponent<SpriteRenderer>();
            renderer.sprite = frames[0];

            var brain = trapGo.AddComponent<TrapBrain>();
            var controller = trapGo.AddComponent<TrapController>();

            // Mirrors RoomUnitSpawner.Spawn: the renderer is handed over before Initialize, and
            // Initialize resolves `mtrap` to TrapKind.BearTrap and runs the constructor's
            // `vis.gotoAndStop(1)`.
            controller.SetVisualRenderer(renderer);
            controller.Initialize(trapDef, new UnitStats(100f, 100f));
            brain.Kind = TrapKind.BearTrap;
            brain.IsArmed = true;

            var registry = new UnitViewRegistry();
            controller.AttachViewRegistries(registry, null);

            var module = new BearTrapModule(brain);
            module.OnPlacementApplied(null);

            return new BearTrapVisualFixture
            {
                Brain = brain,
                Controller = controller,
                Module = module,
                Registry = registry,
                Renderer = renderer,
                Frames = frames,
            };
        }

        private sealed class StubUnitController : UnitController
        {
            public int ActivateTrapOverride = 2;
            public bool CanBeHitOverride = true;
            public bool AliveOverride = true;

            public override int ActivateTrap => ActivateTrapOverride;
            public override bool IsAlive => AliveOverride;
            public override bool CanBeHit => CanBeHitOverride;
        }

        private sealed class FixedFloatRng : IRngService
        {
            private readonly float _value;
            public FixedFloatRng(float value) => _value = value;
            public uint NextUInt() => 0;
            public float NextFloat() => _value;
            public int NextInt(int maxExclusive) => 0;
            public int Range(int minInclusive, int maxExclusive) => minInclusive;
            public float Range(float min, float max) => min + (max - min) * _value;
            public bool Chance(float probability) => _value < probability;
            public void Shuffle<T>(IList<T> list) { }
            public IRngService GetStream(RngStream stream, int? salt = null) => this;
        }

        private static RoomInstance BuildOffsetRoom(int landX, int landY)
        {
            string[] rows =
            {
                "################",
                "#..............#",
                "#..............#",
                "#..............#",
                "################",
            };
            RoomInstance room = SyntheticRoomBuilder.BuildFromAscii(rows);
            room.landPosition = new Vector3Int(landX, landY, 0);
            return room;
        }

        // ── 1. Bear trap in non-(0,0) room hits player whose _tileQuery is null ───────────────

        [Test]
        public void BearTrap_InNonOriginRoom_HitsCandidateWhosePrivateTileQueryIsNull()
        {
            // Regression for the #1 bug: in single-player, PlayerController._tileQuery is null while
            // the room's TrapController._tileQuery has non-zero OriginPixel. Comparing each unit's
            // own RoomLocalBoundsPixels() compared room-local pixels against world pixels and never overlapped.
            RoomInstance room = BuildOffsetRoom(landX: 2, landY: 1);
            var trapQuery = new UnifiedTileQueryService(room);
            Assert.AreNotEqual(Vector2.zero, trapQuery.OriginPixel,
                "precondition: test room must have a non-zero OriginPixel");

            var registry = new UnitViewRegistry();

            Vector3 sharedWorldPos = new Vector3(
                (trapQuery.OriginPixel.x + 200f) / 100f,
                (trapQuery.OriginPixel.y + 40f) / 100f,
                0f);

            // Bear trap controller in the offset room (collider-less fallback + Neutral faction).
            GameObject trapGo = Track(new GameObject("BearTrap"));
            trapGo.transform.position = sharedWorldPos;
            var trapDef = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            trapDef.id = "mtrap";
            trapDef.fraction = FactionType.Neutral;
            trapDef.width = 0.2f;
            trapDef.height = 0.2f;
            trapDef.health = 100;
            trapDef.damage = 24;
            trapDef.damageType = DamageType.Fang;

            var trapBrain = trapGo.AddComponent<TrapBrain>();
            var trapCtrl = trapGo.AddComponent<TrapController>();
            trapCtrl.Initialize(trapDef, new UnitStats(100f, 100f));
            trapCtrl.SetTileQuery(trapQuery);
            trapCtrl.AttachViewRegistries(registry, null);
            trapBrain.Kind = TrapKind.BearTrap;
            trapBrain.IsArmed = true;

            // Player-like candidate at the EXACT same world position, with NULL _tileQuery (and no collider).
            GameObject playerGo = Track(new GameObject("Player"));
            playerGo.transform.position = sharedWorldPos;
            var playerDef = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            playerDef.id = "player";
            playerDef.fraction = FactionType.Player;
            playerDef.width = 0.4f;
            playerDef.height = 0.6f;
            playerDef.health = 100;

            var playerCtrl = playerGo.AddComponent<StubUnitController>();
            playerCtrl.Initialize(playerDef, new UnitStats(100f, 100f));
            playerCtrl.SetRuntimeFaction(FactionType.Player);
            playerCtrl.ActivateTrapOverride = 2;
            playerCtrl.AttachViewRegistries(registry, null);
            Assert.IsNull(playerCtrl.TileQuery, "precondition: player candidate has null TileQuery");

            var module = new BearTrapModule(trapBrain);

            // BearTrapModule scans every 5th tick.
            for (int t = 1; t <= BearTrapModule.ScanIntervalTicks; t++)
            {
                module.Tick(t);
            }

            Assert.IsFalse(trapBrain.IsArmed, "bear trap in non-(0,0) room must spring on overlapping player");
            Assert.Less(playerCtrl.CurrentHealth, 100f, "player must take damage from the bear trap");
        }

        // ── 2. Bear trap disarm & rearm interaction (UnitTrap.as:37-45, 61-105) ───────────────

        [Test]
        public void BearTrap_DisarmThenRearm_RequiresRepairSkill_AndFlipsFactionToPlayer()
        {
            GameObject trapGo = Track(new GameObject("BearTrapInteract"));
            var trapDef = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            trapDef.id = "mtrap";
            trapDef.fraction = FactionType.Neutral;
            trapDef.health = 100;

            var trapBrain = trapGo.AddComponent<TrapBrain>();
            var trapCtrl = trapGo.AddComponent<TrapController>();
            trapCtrl.Initialize(trapDef, new UnitStats(100f, 100f));
            trapBrain.Kind = TrapKind.BearTrap;
            trapBrain.IsArmed = true;

            GameObject userGo = Track(new GameObject("PlayerUser"));
            var stats = userGo.AddComponent<CharacterStats>();
            stats.repair = 1;

            Assert.IsTrue(trapCtrl.CanInteract(userGo));
            Assert.AreEqual("Disarm", trapCtrl.ActionText);
            Assert.AreEqual(TrapController.BearTrapDisarmHoldFrames, trapCtrl.HoldFrames);

            // Disarm with Repair 1 succeeds -> snaps shut (IsArmed = false) without self-damaging.
            trapCtrl.Interact(userGo);
            Assert.IsFalse(trapBrain.IsArmed, "disarming must snap the trap shut");
            Assert.AreEqual(100f, trapCtrl.CurrentHealth, 0.001f, "disarming must not self-damage the trap");
            Assert.AreEqual("Rearm", trapCtrl.ActionText);
            Assert.AreEqual(TrapController.BearTrapRearmHoldFrames, trapCtrl.HoldFrames);

            // Attempting to rearm with Repair 1 (< 3) must be refused.
            trapCtrl.Interact(userGo);
            Assert.IsFalse(trapBrain.IsArmed, "rearming requires Repair >= 3");

            // Raising Repair to 3 allows rearming and flips the trap to FactionType.Player.
            stats.repair = 3;
            trapCtrl.Interact(userGo);
            Assert.IsTrue(trapBrain.IsArmed, "rearming with Repair >= 3 must arm the trap");
            Assert.AreEqual(FactionType.Player, trapCtrl.Faction, "rearmed bear trap belongs to Player faction");
            Assert.AreEqual("Disarm", trapCtrl.ActionText);
            Assert.AreEqual(TrapController.BearTrapDisarmHoldFrames, trapCtrl.HoldFrames);
        }

        // ── 2b. Bear trap vismtrap timeline on the live SpriteRenderer ──────────────────────────

        [Test]
        public void BearTrap_Visual_SpringsOnVictim_PlaysClosingAndHoldsClosedFrame()
        {
            BearTrapVisualFixture fx = CreateBearTrapVisualFixture();

            Assert.AreSame(fx.Frames[0], fx.Renderer.sprite,
                "armed trap at spawn draws Flash frame 1 (open jaws, index 0)");

            GameObject victimGo = Track(new GameObject("TrapVictim"));
            var victimDef = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            victimDef.id = "player";
            victimDef.fraction = FactionType.Player;
            victimDef.width = 0.4f;
            victimDef.height = 0.6f;
            victimDef.health = 100;

            var victim = victimGo.AddComponent<StubUnitController>();
            victim.Initialize(victimDef, new UnitStats(100f, 100f));
            victim.SetRuntimeFaction(FactionType.Player);
            victim.ActivateTrapOverride = 2;
            victim.AttachViewRegistries(fx.Registry, null);

            for (int tick = 1; tick <= BearTrapModule.ScanIntervalTicks; tick++)
            {
                fx.Module.Tick(tick);
            }

            Assert.IsFalse(fx.Brain.IsArmed, "precondition: the trap must have sprung on the victim");
            Assert.AreSame(fx.Frames[0], fx.Renderer.sprite,
                "klac() issues gotoAndPlay(1); Flash frame 1 is already on screen");
            Assert.AreEqual(BearTrapVisualPhase.Closing, fx.Module.VisualPhase);

            fx.Module.Tick(6);
            Assert.AreSame(fx.Frames[1], fx.Renderer.sprite, "closing plays Flash frame 2");
            fx.Module.Tick(7);
            Assert.AreSame(fx.Frames[2], fx.Renderer.sprite, "closing plays Flash frame 3");
            fx.Module.Tick(8);
            Assert.AreSame(fx.Frames[3], fx.Renderer.sprite,
                "closing stops on Flash frame 4 (closed jaws)");
            Assert.AreEqual(BearTrapVisualPhase.Closed, fx.Module.VisualPhase);

            fx.Module.Tick(9);
            fx.Module.Tick(10);
            Assert.AreSame(fx.Frames[3], fx.Renderer.sprite,
                "the sprung trap holds the closed frame and never reverts to open");
            Assert.AreNotSame(fx.Frames[0], fx.Renderer.sprite,
                "closed frame must be a different sprite from the open frame");
        }

        [Test]
        public void BearTrap_Visual_DisarmPlaysClosing_AndRearmPlaysOpeningBackToOpenFrame()
        {
            BearTrapVisualFixture fx = CreateBearTrapVisualFixture();

            Assert.AreSame(fx.Frames[0], fx.Renderer.sprite,
                "armed trap at spawn draws Flash frame 1 (open jaws, index 0)");

            // Disarm while armed: UnitTrap.disarm() calls klac() -> vis.gotoAndPlay(1).
            Assert.IsTrue(fx.Module.DisarmAndSnap());
            Assert.IsFalse(fx.Brain.IsArmed);
            Assert.AreEqual(BearTrapVisualPhase.Closing, fx.Module.VisualPhase);
            Assert.AreSame(fx.Frames[0], fx.Renderer.sprite);

            fx.Module.Tick(1);
            Assert.AreSame(fx.Frames[1], fx.Renderer.sprite, "disarm closing plays Flash frame 2");
            fx.Module.Tick(2);
            Assert.AreSame(fx.Frames[2], fx.Renderer.sprite, "disarm closing plays Flash frame 3");
            fx.Module.Tick(3);
            Assert.AreSame(fx.Frames[3], fx.Renderer.sprite,
                "disarm settles on Flash frame 4 (closed jaws)");
            Assert.AreEqual(BearTrapVisualPhase.Closed, fx.Module.VisualPhase);
            fx.Module.Tick(4);
            Assert.AreSame(fx.Frames[3], fx.Renderer.sprite, "closed frame holds");

            // Rearm from aiState 2: vis.gotoAndPlay(5) jumps to Flash frame 5 (index 4).
            Assert.IsTrue(fx.Module.RearmForPlayer());
            Assert.IsTrue(fx.Brain.IsArmed);
            Assert.AreEqual(BearTrapVisualPhase.Opening, fx.Module.VisualPhase);
            Assert.AreSame(fx.Frames[4], fx.Renderer.sprite,
                "rearm jumps to Flash frame 5 (0-based index 4)");

            for (int frame = 5; frame < BearTrapVisualTimeline.FrameCount; frame++)
            {
                fx.Module.Tick(10 + frame);
                Assert.AreSame(fx.Frames[frame], fx.Renderer.sprite,
                    $"re-opening plays Flash frame {frame + 1}");
            }

            // Past frame 20 the clip loops back to frame 1, where frame1() stop() halts it.
            fx.Module.Tick(40);
            Assert.AreSame(fx.Frames[0], fx.Renderer.sprite,
                "re-opening loops to Flash frame 1 (open jaws)");
            Assert.AreEqual(BearTrapVisualPhase.Armed, fx.Module.VisualPhase);

            fx.Module.Tick(41);
            fx.Module.Tick(42);
            Assert.AreSame(fx.Frames[0], fx.Renderer.sprite, "rearmed trap holds the open frame");
        }

        // ── 3. Mine friendly fire, ActivateTrap, Light Step grace, EMP filter ─────────────────

        [Test]
        public void MineObject_MayTrigger_EnforcesOwnerImmunity_ActivateTrap_LightStep_AndEmp()
        {
            GameObject mineGo = Track(new GameObject("PlayerMine"));
            mineGo.AddComponent<BoxCollider2D>();
            var mine = mineGo.AddComponent<MineObject>();
            mine.Initialize("mine", explRadius: 1.8f, fuseFrames: 15, armingFrames: 0, sensPx: 100f, maxHp: 10, damageType: DamageType.Explosive);
            mine.SetDamageContext(DamageContext.Blast(170f, DamageType.Explosive).WithOwnerFaction(FactionType.Player));

            // Player own mine: must NOT trigger on player.
            GameObject playerGo = Track(new GameObject("Player"));
            var playerDef = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            playerDef.fraction = FactionType.Player;
            var player = playerGo.AddComponent<StubUnitController>();
            player.Initialize(playerDef, new UnitStats(100f, 100f));
            player.SetRuntimeFaction(FactionType.Player);
            player.ActivateTrapOverride = 2;

            Assert.IsFalse(mine.MayTrigger(player), "player's own mine must NEVER proximity-trigger on the player");

            // Raider with ActivateTrap == 2 triggers player's mine.
            GameObject raiderGo = Track(new GameObject("Raider"));
            var raiderDef = Track(ScriptableObject.CreateInstance<UnitDefinition>());
            raiderDef.fraction = FactionType.Raider;
            var raider = raiderGo.AddComponent<StubUnitController>();
            raider.Initialize(raiderDef, new UnitStats(100f, 100f));
            raider.SetRuntimeFaction(FactionType.Raider);
            raider.ActivateTrapOverride = 2;

            Assert.IsTrue(mine.MayTrigger(raider), "enemy raider must trigger player's mine");

            // Pet / potion unit with ActivateTrap == 0 never triggers mines.
            raider.ActivateTrapOverride = 0;
            Assert.IsFalse(mine.MayTrigger(raider), "activateTrap == 0 units must never trigger mines");

            // Room mine (Raider faction) + Light Step player (ActivateTrap == 1) gets 10 grace scans.
            mine.SetDamageContext(DamageContext.Blast(170f, DamageType.Explosive).WithOwnerFaction(FactionType.Raider));
            player.ActivateTrapOverride = 1;
            Assert.IsTrue(mine.MayTrigger(player), "Light Step player still enters scan band (grace handled by otschet)");
            for (int i = 0; i < MineObject.DefaultLightStepGraceScans; i++)
            {
                Assert.IsTrue(mine.TryConsumeLightStepGrace(player), "grace scan " + i + " must suppress activation");
            }
            Assert.IsFalse(mine.TryConsumeLightStepGrace(player), "11th scan after otschet expires must allow activation");

            // EMP mine (impmine) only triggers on EMP-vulnerable targets.
            mine.Initialize("impmine", explRadius: 1.5f, fuseFrames: 15, armingFrames: 0, sensPx: 100f, maxHp: 10, damageType: DamageType.EMP);
            mine.SetDamageContext(DamageContext.Blast(325f, DamageType.EMP).WithOwnerFaction(FactionType.Player));
            raider.ActivateTrapOverride = 2;

            var nonEmpStats = new UnitStats(100f, 100f);
            nonEmpStats.SetVulnerabilityBaseline(new VulnerabilityData { emp = 0f });
            raider.Initialize(raiderDef, nonEmpStats);
            raider.SetRuntimeFaction(FactionType.Raider);
            Assert.IsFalse(mine.MayTrigger(raider), "EMP mine must skip non-EMP-vulnerable targets");

            var empStats = new UnitStats(100f, 100f);
            empStats.SetVulnerabilityBaseline(new VulnerabilityData { emp = 1f });
            raider.Initialize(raiderDef, empStats);
            raider.SetRuntimeFaction(FactionType.Raider);
            Assert.IsTrue(mine.MayTrigger(raider), "EMP mine must trigger on EMP-vulnerable targets");
        }

        // ── 4. Mine disarming & persistence (Interact.as:911-979, Mine.as:261-275) ────────────

        [Test]
        public void MineObject_TryDisarm_HandlesSuccessDisasterAndPlainFailure_AndPersistsRoomDeath()
        {
            GameObject userGo = Track(new GameObject("Disarmer"));
            var stats = userGo.AddComponent<CharacterStats>();
            stats.remine = 1;

            // (a) Disaster roll (mine=5, skill=1 -> disasterChance = 5*0.15 = 0.75; roll 0.1 < 0.75) -> activates mine.
            GameObject disasterGo = Track(new GameObject("DisasterMine"));
            disasterGo.AddComponent<BoxCollider2D>();
            var disasterMine = disasterGo.AddComponent<MineObject>();
            disasterMine.Initialize("mine", 1.8f, 15, 0, 100f, 10, DamageType.Explosive);
            disasterMine.ConfigureDisarm(mineDifficulty: 5);
            Assert.IsTrue(disasterMine.CanInteract(userGo));

            SecurityAttemptResult disaster = disasterMine.TryDisarm(userGo, new FixedFloatRng(0.1f));
            Assert.AreEqual(SecurityAttemptKind.Jammed, disaster.Kind);
            Assert.IsTrue(disasterMine.IsActivated, "disaster disarm must activate the mine");
            Assert.IsFalse(disasterMine.CanInteract(userGo), "an already-activated beeping mine cannot be disarmed");

            // (b) Plain failure (mine=1, skill=1 -> disasterChance=0, failChance=0.4; roll 0.2 < 0.4) -> stays armed.
            GameObject failGo = Track(new GameObject("FailMine"));
            failGo.AddComponent<BoxCollider2D>();
            var failMine = failGo.AddComponent<MineObject>();
            failMine.Initialize("mine", 1.8f, 15, 0, 100f, 10, DamageType.Explosive);
            failMine.ConfigureDisarm(mineDifficulty: 1);

            SecurityAttemptResult failed = failMine.TryDisarm(userGo, new FixedFloatRng(0.2f));
            Assert.AreEqual(SecurityAttemptKind.Failed, failed.Kind);
            Assert.IsFalse(failMine.IsActivated, "plain failure must leave the mine armed");
            Assert.IsTrue(failMine.CanInteract(userGo), "mine remains disarmable after plain failure");

            // (c) Success (mine=1, skill=1 -> roll 0.9 >= 0.4) -> marks source UnitInstance dead.
            GameObject okGo = Track(new GameObject("SuccessMine"));
            okGo.AddComponent<BoxCollider2D>();
            var okMine = okGo.AddComponent<MineObject>();
            okMine.Initialize("mine", 1.8f, 15, 0, 100f, 10, DamageType.Explosive);
            okMine.ConfigureDisarm(mineDifficulty: 1);
            var record = new UnitInstance { unitId = "mine", isDead = false };
            okMine.BindSourceRecord(record);
            bool returnedToPool = false;
            okMine.OnReturnToPool = _ => returnedToPool = true;

            SecurityAttemptResult opened = okMine.TryDisarm(userGo, new FixedFloatRng(0.9f));
            Assert.AreEqual(SecurityAttemptKind.Opened, opened.Kind);
            Assert.IsTrue(record.isDead, "disarming a room mine must mark its UnitInstance dead so it does not respawn");
            Assert.IsTrue(returnedToPool, "disarmed mine must be removed from the world");
        }

        // ── 5. Radio DetonateAll room scoping (WThrow.as:297-312) ─────────────────────────────

        [Test]
        public void MineObject_DetonateAll_ScopedToSpecifiedRoom()
        {
            RoomInstance roomA = BuildOffsetRoom(0, 0);
            RoomInstance roomB = BuildOffsetRoom(1, 0);
            var queryA = new UnifiedTileQueryService(roomA);
            var queryB = new UnifiedTileQueryService(roomB);

            GameObject goA = Track(new GameObject("X37_RoomA"));
            goA.AddComponent<BoxCollider2D>();
            var mineA = goA.AddComponent<MineObject>();
            mineA.Initialize("x37", 1.5f, 15, 0, 0f, 10, DamageType.Explosive);
            mineA.SetTileQuery(queryA);

            GameObject goB = Track(new GameObject("X37_RoomB"));
            goB.AddComponent<BoxCollider2D>();
            var mineB = goB.AddComponent<MineObject>();
            mineB.Initialize("x37", 1.5f, 15, 0, 0f, 10, DamageType.Explosive);
            mineB.SetTileQuery(queryB);

            MineObject.DetonateAll("x37", roomA);

            Assert.IsTrue(mineA.IsActivated, "mine in the current room must activate on radio detonation");
            Assert.IsFalse(mineB.IsActivated, "mine in another room must NOT activate on radio detonation");
        }
    }
}
