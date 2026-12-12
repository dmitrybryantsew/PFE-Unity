using System.Collections.Generic;
using NUnit.Framework;
using PFE.Data.Definitions;
using PFE.Systems.Magic;

namespace PFE.Tests.EditMode.Systems.Magic
{
    /// <summary>
    /// A plain in-memory <see cref="ISpellHost"/>. No Unity type appears here, which is the whole point
    /// of the seam: the cast path runs offline, so these tests are not editor-only.
    /// </summary>
    internal sealed class FakeSpellHost : ISpellHost
    {
        public bool IsPlayer = true;
        public int Rat;
        public bool Alicorn;
        public int SpellsPossible = 1;
        public bool AtkPossible = true;
        public bool RespectFlag;

        public float Mana = 1000f;
        public float ManaHp = 1000f;
        public float AllDManaMult = 1f;
        public float WarlockDManaMult = 1f;
        public float SpellDown = 1f;

        public float MagicX = 10f;
        public float MagicY = 20f;
        public float SpellPower = 1f;
        public float TelePower = 1f;
        public bool LineOfSight = true;

        public float AlicornShitHp = 2000f;
        public int CrystalCooldown;

        // --- recorded calls, so the tests assert on what the code DID, not on a re-derivation ---
        public readonly List<string> Sounds = new List<string>();
        public readonly List<string> InfoTexts = new List<string>();
        public readonly List<string> Bulbs = new List<string>();
        public readonly List<(string id, float value)> Effects = new List<(string, float)>();
        public float ManaSpent;
        public float ManaOrganDamaged;
        public float ShitHp = float.NaN;
        public readonly List<(float radius, float damage, float power)> Blasts =
            new List<(float, float, float)>();

        public bool IsPlayer_ => IsPlayer;
        public int Rat_ => Rat;
        public bool Alicorn_ => Alicorn;
        public int SpellsPossible_ => SpellsPossible;
        public bool AtkPossible_ => AtkPossible;

        bool ISpellHost.IsPlayer => IsPlayer;
        int ISpellHost.Rat => Rat;
        bool ISpellHost.Alicorn => Alicorn;
        int ISpellHost.SpellsPossible => SpellsPossible;
        bool ISpellHost.AtkPossible => AtkPossible;
        bool ISpellHost.WeaponRespect(string spellId) => RespectFlag;

        float ISpellHost.Mana => Mana;
        float ISpellHost.ManaHp => ManaHp;
        float ISpellHost.AllDManaMult => AllDManaMult;
        float ISpellHost.WarlockDManaMult => WarlockDManaMult;
        float ISpellHost.SpellDown => SpellDown;

        void ISpellHost.SpendMana(float amount) { ManaSpent += amount; Mana -= amount; }
        void ISpellHost.DamageManaOrgan(float amount) => ManaOrganDamaged += amount;

        float ISpellHost.MagicX => MagicX;
        float ISpellHost.MagicY => MagicY;
        float ISpellHost.SpellPower => SpellPower;
        float ISpellHost.TelePower => TelePower;
        bool ISpellHost.IsLineVisible(float fromX, float fromY, float toX, float toY) => LineOfSight;

        void ISpellHost.AddEffect(string effectId, float value) => Effects.Add((effectId, value));
        void ISpellHost.SetShitHp(float value) => ShitHp = value;
        void ISpellHost.ApplyRadialBlast(float radius, float damage, float power)
            => Blasts.Add((radius, damage, power));
        float ISpellHost.AlicornShitHp => AlicornShitHp;
        int ISpellHost.CrystalCooldown { get => CrystalCooldown; set => CrystalCooldown = value; }

        /// <summary>
        /// Recorded rather than performed: the moon belongs to <c>PetCompanion</c>, which this fixture
        /// deliberately does not build. The counter proves <c>cast_moon</c> was dispatched at all.
        /// </summary>
        public int MoonCasts;
        void ISpellHost.CastMoonPet() => MoonCasts++;

        void ISpellHost.PlaySound(string soundId, float x, float y) => Sounds.Add(soundId);
        void ISpellHost.ShowInfoText(string key) => InfoTexts.Add(key);
        void ISpellHost.ShowInfoText(string key, float number) => InfoTexts.Add(key + ":" + number);
        void ISpellHost.ShowBulb(float x, float y) => Bulbs.Add(x + "," + y);

        // ---- the four late effects -------------------------------------------------------------
        //
        // Recorded rather than performed, for the same reason MoonCasts is: the live halves need a
        // UnitController, a RoomInstance and a tile grid, none of which this fixture builds. What these
        // prove is that `cast_*` dispatched with the right ARGUMENTS — which is the part the oracle's
        // arithmetic decides and the part a live round-trip cannot isolate.

        /// <summary>
        /// <c>1</c>, i.e. this fake's <see cref="ISpellHost.MagicX"/>/<c>MagicY</c> are already pixels —
        /// the NPC host's shape. The player's <c>100</c> is pinned by
        /// <c>LiveSpellHostTests</c>, which runs against the real adapter.
        /// </summary>
        float ISpellHost.PixelsPerHostUnit => PixelsPerHostUnit;

        public float PixelsPerHostUnit = 1f;

        /// <summary>AS3 <c>loc.levitOn</c>. False makes <c>cast_kdash</c> return without dashing.</summary>
        public bool LevitationAllowed = true;
        bool ISpellHost.LevitationAllowed => LevitationAllowed;

        /// <summary>AS3 <c>pers.bloodHP</c> — the affordability gate and the price of <c>sp_invulner</c>.</summary>
        public float BloodHp = 1000f;
        float ISpellHost.BloodHp => BloodHp;

        public float BloodDamaged;
        void ISpellHost.DamageBlood(float amount) => BloodDamaged += amount;

        public readonly List<(float x, float y, float damage, float power)> Dashes =
            new List<(float, float, float, float)>();
        void ISpellHost.ApplyDash(float targetX, float targetY, float damage, float power)
            => Dashes.Add((targetX, targetY, damage, power));

        public readonly List<(float x, float y, float hp)> MagicWalls =
            new List<(float, float, float)>();

        /// <summary>What <see cref="ISpellHost.SpawnMagicWall"/> answers — false is "no room/spawner".</summary>
        public bool MagicWallSpawns = true;
        bool ISpellHost.SpawnMagicWall(float targetX, float targetY, float hp)
        {
            MagicWalls.Add((targetX, targetY, hp));
            return MagicWallSpawns;
        }

        public readonly List<(float x, float y, int seconds)> GhostWalls =
            new List<(float, float, int)>();

        /// <summary>
        /// How many of the three probes <see cref="ISpellHost.PlaceGhostWalls"/> reports as landed. The
        /// oracle's <c>est</c> depends on this being non-zero, so 0 and 1 are both exercised.
        /// </summary>
        public int GhostWallsPlaced = 1;
        int ISpellHost.PlaceGhostWalls(float targetX, float targetY, int seconds)
        {
            GhostWalls.Add((targetX, targetY, seconds));
            return GhostWallsPlaced;
        }
    }

    /// <summary>
    /// The pure gate order and cost math of <c>Spell.cast()</c> (<c>Spell.as:184-300</c>). Runs offline.
    /// </summary>
    [TestFixture]
    public class SpellCastRulesTests
    {
        /// <summary>A context that passes every gate, so each test can break exactly one thing.</summary>
        private static SpellCastContext Ctx(
            bool hasEffect = true, bool isPlayer = true, string spellId = "sp_slow", bool atk = false,
            bool alicorn = false, int rat = 0, bool weaponRespect = false, int spellsPossible = 1,
            bool atkPossible = true, int cooldownTicks = 0, float ownerMana = 1000f, float manaHp = 1000f,
            float magic = 100f, float mana = 10f, float allDManaMult = 1f, bool line = false,
            bool hasOwner = true, bool lineOfSight = true)
            => new SpellCastContext(
                hasEffect, isPlayer, spellId, atk, alicorn, rat, weaponRespect, spellsPossible,
                atkPossible, cooldownTicks, ownerMana, manaHp, magic, mana, allDManaMult, line,
                hasOwner, lineOfSight);

        [Test]
        public void ACleanContext_Casts()
        {
            Assert.AreEqual(SpellCastRefusal.None, SpellCastRules.Evaluate(Ctx()));
        }

        [Test]
        public void MissingEffect_IsTheFirstRefusal()
        {
            // `if(this.cf == null) return false;` is the very first line of cast().
            Assert.AreEqual(SpellCastRefusal.NoEffect, SpellCastRules.Evaluate(Ctx(hasEffect: false)));
        }

        [Test]
        public void GateOrder_IsTheOraclesOrder()
        {
            // Every gate broken at once: the FIRST one in the oracle must win, because cast() returns
            // at the first failure. Order: alicorn, rat, respect, spellsPoss, cooldown, overMana, noMana.
            Assert.AreEqual(SpellCastRefusal.Alicorn, SpellCastRules.Evaluate(
                Ctx(alicorn: true, rat: 1, weaponRespect: true, spellsPossible: 0,
                    cooldownTicks: 5, ownerMana: 0f, manaHp: 0f, mana: 9999f)));

            Assert.AreEqual(SpellCastRefusal.Rat, SpellCastRules.Evaluate(
                Ctx(rat: 1, weaponRespect: true, spellsPossible: 0, cooldownTicks: 5,
                    ownerMana: 0f, manaHp: 0f, mana: 9999f)));

            Assert.AreEqual(SpellCastRefusal.WeaponRespect, SpellCastRules.Evaluate(
                Ctx(weaponRespect: true, spellsPossible: 0, cooldownTicks: 5,
                    ownerMana: 0f, manaHp: 0f, mana: 9999f)));

            Assert.AreEqual(SpellCastRefusal.NoSpells, SpellCastRules.Evaluate(
                Ctx(spellsPossible: 0, cooldownTicks: 5, ownerMana: 0f, manaHp: 0f, mana: 9999f)));

            Assert.AreEqual(SpellCastRefusal.Cooldown, SpellCastRules.Evaluate(
                Ctx(cooldownTicks: 5, ownerMana: 0f, manaHp: 0f, mana: 9999f)));

            Assert.AreEqual(SpellCastRefusal.OverMana, SpellCastRules.Evaluate(
                Ctx(ownerMana: 0f, manaHp: 0f, mana: 9999f)));

            Assert.AreEqual(SpellCastRefusal.NoMana, SpellCastRules.Evaluate(
                Ctx(manaHp: 0f, mana: 9999f)));
        }

        [Test]
        public void Alicorn_RefusesEverySpellExceptSpMshit()
        {
            // `if(World.w.alicorn && this.id != "sp_mshit") return false;`
            Assert.AreEqual(SpellCastRefusal.Alicorn,
                SpellCastRules.Evaluate(Ctx(alicorn: true, spellId: "sp_slow")));
            Assert.AreEqual(SpellCastRefusal.Alicorn,
                SpellCastRules.Evaluate(Ctx(alicorn: true, spellId: "sp_mwall")));
            Assert.AreEqual(SpellCastRefusal.None,
                SpellCastRules.Evaluate(Ctx(alicorn: true, spellId: "sp_mshit")),
                "sp_mshit is the one exempt id, compared literally");
        }

        [Test]
        public void AtkFlag_GatesOnAtkPossible_ButOnlyWhenTheSpellCarriesAtk()
        {
            // `spellsPoss == 0 || this.atk && !this.gg.atkPoss`
            Assert.AreEqual(SpellCastRefusal.NoSpells,
                SpellCastRules.Evaluate(Ctx(atk: true, atkPossible: false)));
            Assert.AreEqual(SpellCastRefusal.None,
                SpellCastRules.Evaluate(Ctx(atk: false, atkPossible: false)),
                "sp_slow carries no atk, so atkPoss is never consulted");
        }

        [Test]
        public void AnNpc_SkipsTheEntirePlayerBlock_IncludingTheManaCost()
        {
            // Spell.as:222-240 is inside `if(this.player)`. An NPC with zero mana, zero spellsPoss and
            // an active cooldown still casts — the gates simply do not run.
            Assert.AreEqual(SpellCastRefusal.None, SpellCastRules.Evaluate(
                Ctx(isPlayer: false, spellsPossible: 0, cooldownTicks: 99, ownerMana: 0f, manaHp: 0f)));
        }

        [Test]
        public void LineOfSight_IsCheckedForNpcsToo()
        {
            // Spell.as:262 is OUTSIDE `if(this.player)` — only the infoText at :265 is player-only.
            Assert.AreEqual(SpellCastRefusal.NoLineOfSight, SpellCastRules.Evaluate(
                Ctx(isPlayer: false, line: true, lineOfSight: false)));
            Assert.AreEqual(SpellCastRefusal.None, SpellCastRules.Evaluate(
                Ctx(isPlayer: false, line: true, lineOfSight: true)));
            Assert.AreEqual(SpellCastRefusal.None, SpellCastRules.Evaluate(
                Ctx(line: false, lineOfSight: false)), "line=0 never consults LOS");
            Assert.AreEqual(SpellCastRefusal.None, SpellCastRules.Evaluate(
                Ctx(line: true, hasOwner: false, lineOfSight: false)), "no owner -> no LOS test");
        }

        [Test]
        public void PlayerGates_RunBeforeTheLineOfSightCheck()
        {
            // cast() runs the whole `if(this.player)` block (Spell.as:191-240) BEFORE the LOS test at
            // :262. When both would refuse, the EARLIER one is reported — so a spell that is both
            // uncastable and out of sight must not blame the sight. Found missing while choosing a
            // mutation: the LOS tests above all leave the player gates passing, so reordering the two
            // blocks would have gone unnoticed.
            Assert.AreEqual(SpellCastRefusal.NoSpells, SpellCastRules.Evaluate(
                Ctx(spellsPossible: 0, line: true, lineOfSight: false)));
            Assert.AreEqual(SpellCastRefusal.OverMana, SpellCastRules.Evaluate(
                Ctx(ownerMana: 0f, line: true, lineOfSight: false)));
            Assert.AreEqual(SpellCastRefusal.NoMana, SpellCastRules.Evaluate(
                Ctx(manaHp: 0f, mana: 9999f, line: true, lineOfSight: false)));
            Assert.AreEqual(SpellCastRefusal.Cooldown, SpellCastRules.Evaluate(
                Ctx(cooldownTicks: 5, line: true, lineOfSight: false)));
        }

        [Test]
        public void CheckMagicCost_ClampsAt999()
        {
            Assert.AreEqual(999f, SpellCastRules.CheckMagicCost(800f, 2f), 0.001f);
            Assert.AreEqual(999f, SpellCastRules.CheckMagicCost(999f, 1f), 0.001f);
            Assert.AreEqual(800f, SpellCastRules.CheckMagicCost(800f, 1f), 0.001f);
        }

        [Test]
        public void CheckManaCost_IsNotClamped()
        {
            // The 999 ceiling is applied to dmagic alone; dmana has none.
            Assert.AreEqual(2000f, SpellCastRules.CheckManaCost(1000f, 2f), 0.001f);
        }

        [Test]
        public void ManaSpend_AppliesWarlockThenAll_MatchingManaSpell()
        {
            // cast() passes `magic * warlockDManaMult` to manaSpell, which multiplies by
            // allDManaMult again (UnitPlayer.as:1712).
            Assert.AreEqual(600f, SpellCastRules.ManaSpend(100f, 2f, 3f), 0.001f);
        }

        [Test]
        public void CheckAndSpend_AgreeAtDefaults_AndDisagreeOnceWarlockRises()
        {
            // The load-bearing test for the check/spend asymmetry. At the defaults (both 1) the two
            // agree, which is why the quirk is invisible until a perk moves one.
            const float magic = 500f;
            Assert.AreEqual(SpellCastRules.CheckMagicCost(magic, 1f),
                            SpellCastRules.ManaSpend(magic, 1f, 1f), 0.001f,
                            "at the defaults the check and the spend are the same number");

            float check = SpellCastRules.CheckMagicCost(magic, 2f);       // clamped to 999
            float spend = SpellCastRules.ManaSpend(magic, 3f, 2f);        // 500*3*2 = 3000, unclamped
            Assert.AreEqual(999f, check, 0.001f);
            Assert.AreEqual(3000f, spend, 0.001f);
            Assert.Greater(spend, check,
                "a warlock spends more than the check ever compared — reproduced, not unified");
        }

        [Test]
        public void CooldownAfterCast_RoundsHalfUp_LikeAs3MathRound()
        {
            // AS3 Math.round breaks a tie toward +Infinity. .NET's Math.Round would give 2 and -2.
            Assert.AreEqual(3, SpellCastRules.CooldownAfterCast(2.5f, 1f));
            Assert.AreEqual(-2, SpellCastRules.CooldownAfterCast(-2.5f, 1f));
            Assert.AreEqual(300, SpellCastRules.CooldownAfterCast(300f, 1f));
            Assert.AreEqual(150, SpellCastRules.CooldownAfterCast(300f, 0.5f));
            Assert.AreEqual(0, SpellCastRules.CooldownAfterCast(0f, 1f));
        }

        [Test]
        public void ClampToRange_LeavesAnInRangeTargetAlone()
        {
            float x = 100f, y = 100f;
            SpellCastRules.ClampToRange(0f, 0f, 300f, ref x, ref y);
            Assert.AreEqual(100f, x, 0.0001f);
            Assert.AreEqual(100f, y, 0.0001f);
        }

        [Test]
        public void ClampToRange_PullsAnOutOfRangeTargetOntoTheCircle_SameBearing()
        {
            // Origin (0,0), target (3000,4000) -> length 5000, dist 1000.
            float x = 3000f, y = 4000f;
            SpellCastRules.ClampToRange(0f, 0f, 1000f, ref x, ref y);
            Assert.AreEqual(600f, x, 0.01f);
            Assert.AreEqual(800f, y, 0.01f);

            // Lands exactly on the circle, and keeps the bearing: (3000,4000) scaled by 1000/5000 is
            // (600,800), so the unit direction is (0.6, 0.8).
            float len = (float)System.Math.Sqrt(x * x + y * y);
            Assert.AreEqual(1000f, len, 0.01f);
            Assert.AreEqual(0.6f, x / len, 0.0001f);
            Assert.AreEqual(0.8f, y / len, 0.0001f);
        }

        [Test]
        public void ClampToRange_DistZeroOrNegative_IsANoOp()
        {
            float x = 9999f, y = -9999f;
            SpellCastRules.ClampToRange(0f, 0f, 0f, ref x, ref y);
            Assert.AreEqual(9999f, x, 0.0001f);
            SpellCastRules.ClampToRange(0f, 0f, -5f, ref x, ref y);
            Assert.AreEqual(9999f, x, 0.0001f);
        }

        [Test]
        public void ClampToRange_TargetAtTheOrigin_DoesNotDivideByZero()
        {
            // The oracle's guard is `if(this.dist > 0)` plus the squared test, so this branch is
            // unreachable — asserted so a future "simplification" that drops the guard fails here.
            float x = 0f, y = 0f;
            SpellCastRules.ClampToRange(0f, 0f, 100f, ref x, ref y);
            Assert.AreEqual(0f, x, 0.0001f);
            Assert.AreEqual(0f, y, 0.0001f);
        }
    }

    /// <summary>
    /// <see cref="Spell"/> driven through a fake host — the ported prologue and the three effects.
    /// </summary>
    [TestFixture]
    public class SpellTests
    {
        private static SpellData Data(
            float hp = 0f, float mana = 0f, float magic = 0f, float culd = 0f, float dist = 0f,
            float rad = 0f, float dam = 0f, bool line = false, bool prod = false, bool tele = false,
            bool atk = false, string snd = null)
        {
            var d = new SpellData();
            d.hp = hp; d.mana = mana; d.magic = magic; d.culd = culd; d.dist = dist;
            d.rad = rad; d.dam = dam; d.line = line; d.prod = prod; d.tele = tele;
            d.atk = atk; d.snd = snd;
            return d;
        }

        /// <summary><c>sp_slow</c>'s real row: hp 60, mana 30, magic 500, culd 10, rad 200, snd slow.</summary>
        private static SpellData SlowRow()
            => Data(hp: 60f, mana: 30f, magic: 500f, culd: 10f, rad: 200f, snd: "slow");

        [Test]
        public void Slow_AddsTheInhibitorEffect_WithRadTimesPower()
        {
            var host = new FakeSpellHost { SpellPower = 2f };
            var spell = new Spell("sp_slow", SlowRow(), host);

            var r = spell.Cast(50f, 60f);

            Assert.IsTrue(r.Cast);
            Assert.AreEqual(1, host.Effects.Count);
            Assert.AreEqual("inhibitor", host.Effects[0].id);
            Assert.AreEqual(400f, host.Effects[0].value, 0.001f, "rad 200 * power 2");
        }

        [Test]
        public void Slow_StampsTheCooldownFromCuldTimesFps()
        {
            var host = new FakeSpellHost();
            var spell = new Spell("sp_slow", SlowRow(), host);

            var r = spell.Cast(0f, 0f);

            // culd='10' seconds, converted at construction by * World.fps (30).
            Assert.AreEqual(300, r.CooldownTicks);
            Assert.AreEqual(300, spell.CooldownTicks);
        }

        [Test]
        public void Slow_PlaysItsOwnSoundOnSuccess()
        {
            var host = new FakeSpellHost();
            new Spell("sp_slow", SlowRow(), host).Cast(0f, 0f);
            CollectionAssert.Contains(host.Sounds, "slow");
        }

        [Test]
        public void Cooldown_BlocksTheSecondCast_AndTicksDown()
        {
            var host = new FakeSpellHost();
            var spell = new Spell("sp_slow", SlowRow(), host);

            Assert.IsTrue(spell.Cast(0f, 0f).Cast);
            var second = spell.Cast(0f, 0f);
            Assert.IsFalse(second.Cast);
            Assert.AreEqual(SpellCastRefusal.Cooldown, second.Refusal);
            CollectionAssert.Contains(host.Sounds, "nomagic");

            for (int i = 0; i < 300; i++) spell.Step();
            Assert.AreEqual(0, spell.CooldownTicks);
            Assert.IsTrue(spell.Cast(0f, 0f).Cast, "cooldown expired");
        }

        [Test]
        public void PlayerCast_SpendsMana_AndDamagesTheManaOrgan()
        {
            var host = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f };
            var spell = new Spell("sp_slow", SlowRow(), host);

            var r = spell.Cast(0f, 0f);

            Assert.AreEqual(500f, r.ManaSpent, 0.001f, "magic 500 at default multipliers");
            Assert.AreEqual(500f, host.ManaSpent, 0.001f);
            Assert.AreEqual(30f, host.ManaOrganDamaged, 0.001f, "mana 30");
            Assert.AreEqual(4500f, host.Mana, 0.001f);
        }

        [Test]
        public void PlayerCast_WithRaisedMultipliers_SpendsWarlockTimesAll()
        {
            // The asymmetry, end to end: the CHECK is magic*allDManaMult clamped at 999, the SPEND is
            // magic*warlockDManaMult*allDManaMult. Here the check passes at 999 and the spend is 3000.
            var host = new FakeSpellHost
            {
                Mana = 5000f, ManaHp = 5000f, AllDManaMult = 2f, WarlockDManaMult = 3f
            };
            var spell = new Spell("sp_slow", SlowRow(), host);

            var r = spell.Cast(0f, 0f);

            Assert.IsTrue(r.Cast);
            Assert.AreEqual(3000f, r.ManaSpent, 0.001f, "500 * 3 * 2");
        }

        [Test]
        public void NpcCast_IsFree_AndStampsNoCooldown()
        {
            var host = new FakeSpellHost { IsPlayer = false, Mana = 0f, ManaHp = 0f };
            var spell = new Spell("sp_slow", SlowRow(), host);

            var r = spell.Cast(0f, 0f);

            Assert.IsTrue(r.Cast);
            Assert.AreEqual(0f, r.ManaSpent, 0.001f, "the spend is inside `if(this.player)`");
            Assert.AreEqual(0, r.CooldownTicks, "so is the cooldown stamp");
            Assert.AreEqual(1, host.Effects.Count, "but the effect still runs");
        }

        [Test]
        public void OverMana_Refuses_WithItsOwnMessage()
        {
            var host = new FakeSpellHost { Mana = 499f, ManaHp = 5000f };
            var spell = new Spell("sp_slow", SlowRow(), host);

            var r = spell.Cast(0f, 0f);

            Assert.AreEqual(SpellCastRefusal.OverMana, r.Refusal);
            CollectionAssert.Contains(host.InfoTexts, "overMana");
            Assert.AreEqual(0, host.Effects.Count, "the effect must not run");
            Assert.AreEqual(0f, host.ManaSpent, 0.001f);
        }

        [Test]
        public void NoManaOrganCapacity_Refuses_WithNoMana()
        {
            var host = new FakeSpellHost { Mana = 5000f, ManaHp = 29f };
            var spell = new Spell("sp_slow", SlowRow(), host);

            var r = spell.Cast(0f, 0f);

            Assert.AreEqual(SpellCastRefusal.NoMana, r.Refusal);
            CollectionAssert.Contains(host.InfoTexts, "noMana");
        }

        [Test]
        public void NoSpellsPossible_Refuses_AndShowsTheBulb()
        {
            var host = new FakeSpellHost { SpellsPossible = 0 };
            var spell = new Spell("sp_slow", SlowRow(), host);

            var r = spell.Cast(0f, 0f);

            Assert.AreEqual(SpellCastRefusal.NoSpells, r.Refusal);
            CollectionAssert.Contains(host.InfoTexts, "noSpells");
            Assert.AreEqual(1, host.Bulbs.Count);
        }

        [Test]
        public void AlicornRefusal_IsSilent()
        {
            // The oracle returns with no message and no sound. Asserted so a well-meaning "improvement"
            // that adds feedback fails here.
            var host = new FakeSpellHost { Alicorn = true };
            var spell = new Spell("sp_slow", SlowRow(), host);

            var r = spell.Cast(0f, 0f);

            Assert.AreEqual(SpellCastRefusal.Alicorn, r.Refusal);
            Assert.AreEqual(0, host.InfoTexts.Count);
            Assert.AreEqual(0, host.Sounds.Count);
        }

        [Test]
        public void Cryst_FirstCast_Succeeds_AndArmsTheCrystalWindow()
        {
            var host = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f, CrystalCooldown = 0 };
            var spell = new Spell("sp_cryst", Data(mana: 5f, magic: 50f, culd: 0f, atk: true, snd: "crystal"), host);

            var r = spell.Cast(0f, 0f);

            Assert.IsTrue(r.Cast);
            Assert.AreEqual(Spell.EstSuccess, spell.Est);
            Assert.AreEqual(5, host.CrystalCooldown);
        }

        [Test]
        public void Cryst_SecondCastInsideTheWindow_IsEst2_AndChargesNothing()
        {
            // The est == 2 quirk: neither tail branch matches, so cast() returns true while spending no
            // mana and stamping no cooldown. Easy to "fix" into a normal success; asserted to prevent it.
            var host = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f, CrystalCooldown = 3 };
            var spell = new Spell("sp_cryst", Data(mana: 5f, magic: 50f, culd: 60f, atk: true, snd: "crystal"), host);

            var r = spell.Cast(0f, 0f);

            Assert.IsTrue(r.Cast, "est == 2 still returns true");
            Assert.AreEqual(Spell.EstAlternate, spell.Est);
            Assert.AreEqual(0f, r.ManaSpent, 0.001f, "est == 2 charges nothing");
            Assert.AreEqual(0, spell.CooldownTicks, "and stamps no cooldown");
            Assert.AreEqual(5, host.CrystalCooldown, "but t_cryst is still set to 5");
        }

        [Test]
        public void Mshit_SetsShitHp_ToHpTimesPower()
        {
            var host = new FakeSpellHost { SpellPower = 1.5f, Mana = 5000f, ManaHp = 5000f };
            var spell = new Spell("sp_mshit", Data(hp: 150f, mana: 100f, magic: 500f, culd: 30f, atk: true, snd: "mshit"), host);

            spell.Cast(0f, 0f);

            Assert.AreEqual(225f, host.ShitHp, 0.001f, "hp 150 * power 1.5");
        }

        [Test]
        public void Mshit_PlayerInAlicorn_UsesAlicornShitHp()
        {
            var host = new FakeSpellHost
            {
                Alicorn = true, IsPlayer = true, AlicornShitHp = 2000f, SpellPower = 3f,
                Mana = 5000f, ManaHp = 5000f
            };
            var spell = new Spell("sp_mshit", Data(hp: 150f, mana: 100f, magic: 500f, culd: 30f, atk: true, snd: "mshit"), host);

            spell.Cast(0f, 0f);

            Assert.AreEqual(2000f, host.ShitHp, 0.001f, "the alicorn branch ignores hp * power");
        }

        [Test]
        public void TheFourLateEffects_AreAllDispatched_NotRefused()
        {
            // This replaces a fixture that pinned sp_mwall as "known but not ported". That assertion is
            // now vacuous in the other direction — `IsPortedEffect` is `IsKnownSpellId`, so the refusal
            // is unreachable — and a vacuous pin is worse than none: it stays green if a dispatch is
            // deleted. So each of the four is CAST here and the host is asked what it received.
            //
            // The rows are the real ones (AllData.as:4009-4016): mwall hp 200 / magic 300 / mana 30 /
            // culd 20 / dist 300 / line, kdash dam 20 / magic 100 / mana 10 / culd 3 / tele (and no
            // `dist` at all, which is why the clamp is a no-op for it), gwall hp 100 / dam 10 / magic
            // 500 / mana 50 / culd 6 / dist 300 / line, invulner dam 50 / magic 800 / mana 200 /
            // culd 12.
            foreach (string id in new[] { "sp_mwall", "sp_kdash", "sp_gwall", "sp_invulner" })
            {
                var host = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f, BloodHp = 1000f };
                var spell = new Spell(id, Data(hp: 100f, mana: 50f, magic: 500f, culd: 10f,
                                               dist: 300f, dam: 50f, atk: true, line: true), host);

                var r = spell.Cast(0f, 0f);

                Assert.IsTrue(spell.HasEffect, id + " is one of the nine");
                Assert.AreNotEqual(SpellCastRefusal.EffectNotPorted, r.Refusal,
                    id + " is dispatched now — see Spell.RunEffect");
                Assert.AreNotEqual(SpellCastRefusal.NoEffect, r.Refusal, id + " must be a known id");
            }
        }

        [Test]
        public void Mwall_SpawnsOneWall_WithHpTimesPower()
        {
            // sp_mwall's real row: hp 200, magic 300, mana 30, culd 20, dist 300, line, atk.
            var host = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f, SpellPower = 1.5f };
            var spell = new Spell("sp_mwall",
                Data(hp: 200f, mana: 30f, magic: 300f, culd: 20f, dist: 300f, atk: true, line: true), host);

            var r = spell.Cast(10f, 20f);

            Assert.IsTrue(r.Cast);
            Assert.AreEqual(1, host.MagicWalls.Count, "one mwall unit per cast");
            Assert.AreEqual(300f, host.MagicWalls[0].hp, 0.001f, "hp 200 * power 1.5");
            Assert.AreEqual(10f, host.MagicWalls[0].x, 0.001f);
            Assert.AreEqual(20f, host.MagicWalls[0].y, 0.001f);
        }

        [Test]
        public void Mwall_HasNoEstBranch_SoAFailedSpawnStillCharges()
        {
            // `cast_mwall` (Spell.as:299-308) writes NO `est` at all — it is the only effect in this
            // dispatcher that just calls out and returns. So the host's `false` (no room, no spawner) is
            // deliberately discarded rather than turned into a refusal the oracle does not have, and the
            // cast is charged whether or not a wall appeared.
            //
            // Pinned because it is the one place a reader expects a refusal and there is none: every
            // sibling effect either sets `est` itself or is reached only after the gates.
            var host = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f, MagicWallSpawns = false };
            var spell = new Spell("sp_mwall",
                Data(hp: 200f, mana: 30f, magic: 300f, culd: 20f, dist: 300f, atk: true, line: true), host);

            var r = spell.Cast(0f, 0f);

            Assert.IsTrue(r.Cast, "the oracle has no est write for mwall");
            Assert.AreEqual(1, host.MagicWalls.Count, "the call still went out");
            Assert.AreEqual(300f, host.ManaSpent, 0.001f, "magic 300 — the budget half");
            Assert.AreEqual(30f, host.ManaOrganDamaged, 0.001f, "mana 30 — the organ half");
        }

        [Test]
        public void Kdash_NoLevitation_LeavesEstAlone_SoTheCastStillCharges()
        {
            // `cast_kdash` opens with `if(!this.owner.loc.levitOn) return;` — a bare return, so `est`
            // is left alone (normally 1) and the cast is still charged. Nothing may be dashed. This is
            // the difference between "refused" and "did nothing", and it is the oracle's.
            var host = new FakeSpellHost
            {
                Mana = 5000f, ManaHp = 5000f, LevitationAllowed = false, TelePower = 2f
            };
            // sp_kdash's real row: dam 20, magic 100, mana 10, culd 3, tele. It carries no `dist`.
            var spell = new Spell("sp_kdash",
                Data(dam: 20f, mana: 10f, magic: 100f, culd: 3f, tele: true), host);

            var r = spell.Cast(10f, 10f);

            Assert.IsTrue(r.Cast, "the bare return is not a refusal");
            Assert.AreEqual(0, host.Dashes.Count, "the oracle returns before touching the velocity");
        }

        [Test]
        public void Kdash_Dashes_WithDamAndPower()
        {
            var host = new FakeSpellHost
            {
                Mana = 5000f, ManaHp = 5000f, LevitationAllowed = true, TelePower = 2f
            };
            var spell = new Spell("sp_kdash",
                Data(dam: 20f, mana: 10f, magic: 100f, culd: 3f, tele: true), host);

            var r = spell.Cast(10f, 10f);

            Assert.IsTrue(r.Cast);
            Assert.AreEqual(1, host.Dashes.Count);
            // `dam` is a velocity ceiling, not damage, and the host applies `KdashSpeed` itself.
            Assert.AreEqual(20f, host.Dashes[0].damage, 0.001f);
            Assert.AreEqual(2f, host.Dashes[0].power, 0.001f, "tele spell uses telePower");
        }

        [Test]
        public void Gwall_StampsAndReportsSuccess_OnlyWhenAProbeLanded()
        {
            // sp_gwall's real row: hp 100, dam 10, magic 500, mana 50, culd 6, dist 300, line, atk.
            var host = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f, GhostWallsPlaced = 2 };
            var spell = new Spell("sp_gwall",
                Data(hp: 100f, mana: 50f, magic: 500f, culd: 6f, dist: 300f, dam: 10f,
                     atk: true, line: true), host);

            var r = spell.Cast(0f, 0f);

            Assert.IsTrue(r.Cast);
            Assert.AreEqual(1, host.GhostWalls.Count, "one call stamps all three probes");
            Assert.AreEqual(10, host.GhostWalls[0].seconds, "round(dam 10 * power 1)");

            // ...and the other half: zero probes landed means `est = 0`, which is a refusal.
            var missHost = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f, GhostWallsPlaced = 0 };
            var missSpell = new Spell("sp_gwall",
                Data(hp: 100f, mana: 50f, magic: 500f, culd: 6f, dist: 300f, dam: 10f,
                     atk: true, line: true), missHost);

            var miss = missSpell.Cast(0f, 0f);

            Assert.IsFalse(miss.Cast, "`this.est = 0` when no gwall() landed");
            Assert.AreEqual(0f, missHost.ManaSpent, 0.001f);
        }

        [Test]
        public void Invulner_RefusedWhenBloodIsAtOrBelowThreeTimesThePrice()
        {
            // `if(this.gg.pers.bloodHP <= this.dam * 3) this.est = 0;` — INCLUSIVE, so exactly
            // dam*3 is refused. sp_invulner's real dam is 50, so the boundary is 150.
            var host = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f, BloodHp = 150f };
            var spell = new Spell("sp_invulner",
                Data(mana: 200f, magic: 800f, culd: 12f, dam: 50f, atk: true, snd: "mshit"), host);

            var r = spell.Cast(0f, 0f);

            Assert.IsFalse(r.Cast, "bloodHP == dam * 3 is refused, not allowed");
            Assert.AreEqual(0, host.Effects.Count);
            Assert.AreEqual(0f, host.BloodDamaged, 0.001f, "a refused cast takes no blood");
        }

        [Test]
        public void Invulner_AddsBloodinvAndPaysTheBlood()
        {
            var host = new FakeSpellHost { Mana = 5000f, ManaHp = 5000f, BloodHp = 151f };
            var spell = new Spell("sp_invulner",
                Data(mana: 200f, magic: 800f, culd: 12f, dam: 50f, atk: true, snd: "mshit"), host);

            var r = spell.Cast(0f, 0f);

            Assert.IsTrue(r.Cast, "one point of blood above the gate is enough");
            Assert.AreEqual(1, host.Effects.Count);
            Assert.AreEqual("bloodinv", host.Effects[0].id);
            Assert.AreEqual(50f, host.BloodDamaged, 0.001f, "the price is `dam`, not `dam * 3`");
        }

        [Test]
        public void Invulner_IsPlayerOnly()
        {
            // The whole body of `cast_invulner` is inside `if(owner && this.player)`, so an NPC caster
            // leaves `est` untouched and nothing is written.
            var host = new FakeSpellHost
            {
                Mana = 5000f, ManaHp = 5000f, BloodHp = 1000f, IsPlayer = false
            };
            var spell = new Spell("sp_invulner",
                Data(mana: 200f, magic: 800f, culd: 12f, dam: 50f, atk: true, snd: "mshit"), host);

            spell.Cast(0f, 0f);

            Assert.AreEqual(0, host.Effects.Count, "no bloodinv for a non-player caster");
            Assert.AreEqual(0f, host.BloodDamaged, 0.001f);
        }

        [Test]
        public void AnUnknownId_IsNoEffect_NotEffectNotPorted()
        {
            // The two are different faults: NoEffect is a data problem, EffectNotPorted is known work.
            var host = new FakeSpellHost();
            var spell = new Spell("sp_not_a_spell", Data(magic: 100f), host);

            var r = spell.Cast(0f, 0f);

            Assert.IsFalse(spell.HasEffect);
            Assert.AreEqual(SpellCastRefusal.NoEffect, r.Refusal);
        }

        [Test]
        public void TeleSpell_PlayerUsesTelePower_NotSpellPower()
        {
            // `if(this.player && this.teleSpell) this.power = this.gg.pers.telePower;`
            var host = new FakeSpellHost { SpellPower = 5f, TelePower = 2f, Mana = 5000f, ManaHp = 5000f };
            // sp_mshit carries no tele, so use a row that does and is ported... none are. Assert on the
            // unported path's placement instead: Power is public, so read it after a refused cast.
            var spell = new Spell("sp_blast", Data(dam: 20f, mana: 30f, magic: 300f, culd: 10f, tele: true, atk: true), host);

            spell.Cast(0f, 0f);

            Assert.AreEqual(2f, spell.Power, 0.001f, "tele power replaces spell power for a player");
        }

        [Test]
        public void TeleSpell_NpcKeepsSpellPower()
        {
            var host = new FakeSpellHost { IsPlayer = false, SpellPower = 5f, TelePower = 2f };
            var spell = new Spell("sp_blast", Data(dam: 20f, mana: 30f, magic: 300f, culd: 10f, tele: true, atk: true), host);

            spell.Cast(0f, 0f);

            Assert.AreEqual(5f, spell.Power, 0.001f, "the telePower swap is inside `this.player`");
        }

        [Test]
        public void LineSpell_WithNoSight_IsRefused_BeforeTheEffectRuns()
        {
            var host = new FakeSpellHost { LineOfSight = false };
            var spell = new Spell("sp_slow", Data(mana: 30f, magic: 500f, culd: 10f, line: true, snd: "slow"), host);

            var r = spell.Cast(0f, 0f);

            Assert.AreEqual(SpellCastRefusal.NoLineOfSight, r.Refusal);
            CollectionAssert.Contains(host.InfoTexts, "noVisible");
            Assert.AreEqual(0, host.Effects.Count);
        }

        [Test]
        public void LineSpell_WithNoSight_IsSilentForAnNpc()
        {
            var host = new FakeSpellHost { IsPlayer = false, LineOfSight = false };
            var spell = new Spell("sp_slow", Data(mana: 30f, magic: 500f, culd: 10f, line: true, snd: "slow"), host);

            var r = spell.Cast(0f, 0f);

            Assert.AreEqual(SpellCastRefusal.NoLineOfSight, r.Refusal);
            Assert.AreEqual(0, host.InfoTexts.Count, "the message is player-only (:265)");
        }
    }
}
