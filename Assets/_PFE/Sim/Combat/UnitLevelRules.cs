using System;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// AS3 <c>Unit.setLevel()</c> (<c>Unit.as:1598-1622</c>) and the call site that feeds it
    /// (<c>Location.as:1189-1204</c>) — the per-room "enemy level" that every spawn in a deep room
    /// carries, expressed as pure arithmetic.
    ///
    /// <para><b>What the original does.</b> <c>Location.createObj</c> reads the room's
    /// <c>enemyLevel</c>, jitters it for an ordinary (non-boss, non-promoted) spawn, and calls
    /// <c>unit.setLevel(level)</c>. That method adds the argument to the unit's own level and then
    /// multiplies <b>ten</b> stats by a per-level factor — health by 11 %, body damage by 7 %, armour
    /// pool by 10 %, and so on. The port computed <c>enemyLevel</c> correctly (it is
    /// <c>RoomDifficulty.enemyLevel</c>, and the weapon roll and trap damage already read it) but had no
    /// consumer for the level itself, so a level-20 room held the same bodies as a level-0 one.</para>
    ///
    /// <para><b>Why a table and not an <c>if</c> chain on the unit.</b> Same reason as
    /// <see cref="EliteEnemyRules"/>, whose header already records this gap: the numbers exist nowhere in
    /// the imported data — they are hard-coded in the oracle's <c>setLevel</c> — so the only way to check
    /// a port of them is against a file that mirrors the oracle line for line. Unity-free on purpose, so
    /// the offline harness can run the fixtures without a <c>MonoBehaviour</c>.</para>
    ///
    /// <para><b>Why it is not a brain module.</b> <see cref="PFE.Systems.Combat.EliteEnemyRules"/> and
    /// the flyer/trap modules split <i>per-tick decisions</i> by family. Level is not a decision: it is a
    /// property of the body, identical for all 40+ archetypes, applied exactly once at construction and
    /// never again. A module would give every family its own copy of the same arithmetic and would still
    /// need this table underneath it.</para>
    ///
    /// <para><b>The two multiply, and order matters.</b> AS3 runs <c>setLevel</c> <i>before</i>
    /// <c>setHero</c> (<c>Location.as:1203-1204</c>), so a starred enemy's ×2.5 body is a multiple of the
    /// already-levelled one. The port reproduces that by applying this table inside
    /// <c>UnitController.Initialize</c> and the hero block from <c>ApplyPlacement</c>, which the spawner
    /// runs afterwards. Applying level after the hero would give the right shape and the wrong
    /// magnitude.</para>
    /// </summary>
    public static class UnitLevelRules
    {
        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  The table — Unit.as:1605-1622, one literal per line
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary><c>hp = maxhp = hp * (1 + level * 0.11)</c> (<c>:1605</c>).</summary>
        public const float HpPerLevel = 0.11f;

        /// <summary><c>dam *= 1 + level * 0.07</c> (<c>:1606</c>) — the unit's own contact/body damage.</summary>
        public const float DamagePerLevel = 0.07f;

        /// <summary><c>radDamage *= 1 + level * 0.1</c> (<c>:1607</c>).</summary>
        public const float RadiationPerLevel = 0.1f;

        /// <summary>
        /// <c>critCh = level * 0.01</c> (<c>:1608</c>) — an <b>assignment</b>, not a multiplier. The
        /// oracle overwrites whatever the unit row authored.
        /// </summary>
        public const float CritPerLevel = 0.01f;

        /// <summary><c>armor *= 1 + level * 0.05</c> and <c>marmor</c> by the same factor (<c>:1609-1610</c>).</summary>
        public const float ArmourPerLevel = 0.05f;

        /// <summary><c>skin *= 1 + level * 0.05</c> (<c>:1611</c>).</summary>
        public const float SkinPerLevel = 0.05f;

        /// <summary>
        /// <c>armor_hp = armor_maxhp = armor_hp * (1 + level * 0.1)</c> (<c>:1612</c>). <b>Not</b> the
        /// health factor: the pool grows at 10 % while the body grows at 11 %, so deriving one from the
        /// other is a silent error that grows with depth.
        /// </summary>
        public const float ArmourHpPerLevel = 0.1f;

        /// <summary><c>observ += min(param1 * 0.6, 15) * (0.9 + random * 0.2)</c> (<c>:1613</c>).</summary>
        public const float ObservationPerLevel = 0.6f;

        /// <summary>The <c>15</c> cap in <c>min(param1 * 0.6, 15)</c>.</summary>
        public const float ObservationCap = 15f;

        /// <summary><c>currentWeapon.damage *= 1 + level * 0.07</c> — <c>tip == 0</c> only (<c>:1614-1617</c>).</summary>
        public const float WeaponDamagePerLevel = 0.07f;

        /// <summary>
        /// <c>weaponSkill *= 1 + level * 0.035</c> — the <c>else</c> arm, for every weapon whose
        /// <c>tip != 0</c> (<c>:1618-1621</c>).
        /// </summary>
        public const float WeaponSkillPerLevel = 0.035f;

        /// <summary><c>damWall *= 1 + level * 0.04</c> (<c>:1622</c>).</summary>
        public const float WallDamagePerLevel = 0.04f;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  The level itself — Location.as:1189-1204
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>1.1</c> in <c>_loc14_ * (1.1 - Math.random() * 0.4)</c> — the top of the jitter band.
        /// </summary>
        public const float JitterMax = 1.1f;

        /// <summary>The <c>0.4</c> in the same expression — the width of the band, so 0.7..1.1.</summary>
        public const float JitterSpan = 0.4f;

        /// <summary>
        /// The level a spawn is created at — AS3 <c>Location.createObj</c>'s
        /// <c>_loc14_</c> (<c>Location.as:1191-1203</c>):
        ///
        /// <code>
        /// _loc14_ = this.enemyLevel;
        /// if(_loc11_ == 0 &amp;&amp; _loc9_.boss == false)
        ///    _loc14_ = Math.round(_loc14_ * (1.1 - Math.random() * 0.4));
        /// _loc9_.setLevel(_loc14_);
        /// </code>
        ///
        /// <para><b>The jitter guard is "was randomly promoted", not "has a hero tier".</b>
        /// <c>_loc11_</c> is the <i>promotion roll</i> (2 %..5 % per room, <c>:1192-1198</c>), so an
        /// authored <c>hero="2"</c> placement — whose tier comes from the placement, not the roll — is
        /// still jittered. The port has no promotion roll yet (<see cref="EliteEnemyRules.RollChance"/>
        /// has no production caller), so today every non-boss spawn is jittered; the parameter exists so
        /// the day the roll lands it is one argument, not a re-derivation.</para>
        ///
        /// <para><b>The jitter is hash-derived, and that is the netcode decision.</b> AS3 uses Flash's
        /// unseeded global <c>Math.random()</c>, which cannot be reproduced and would desynchronise two
        /// machines. Consuming the room's seeded spawn stream instead would shift every pinned draw count
        /// in <c>LocationDifficultyPlannerTests</c> and change room layout. Deriving from the entity's
        /// stable id keeps the same uniform 0.7..1.1 distribution, is identical on every machine that
        /// builds the same room, and is replay-stable — so level never has to go on the wire.</para>
        ///
        /// <para><c>Math.round</c> is Flash's round-half-up (<c>floor(x + 0.5)</c>), not .NET's
        /// banker's rounding; a level that lands on .5 must not depend on whether the integer is
        /// even.</para>
        /// </summary>
        /// <param name="roomEnemyLevel">AS3 <c>loc.enemyLevel</c> — <c>RoomDifficulty.enemyLevel</c>.</param>
        /// <param name="isBoss">AS3 <c>_loc9_.boss</c>. Bosses are never jittered.</param>
        /// <param name="jitterAllowed">
        /// AS3 <c>_loc11_ == 0</c> — false only for a spawn promoted by the room's hero roll.
        /// </param>
        /// <param name="entityHash">
        /// The spawn's stable <c>EntityId.Hash</c>. Zero is a legal input (an id-less test spawn) and
        /// lands on the top of the band rather than being treated as an error.
        /// </param>
        public static int LevelFor(float roomEnemyLevel, bool isBoss, bool jitterAllowed, ulong entityHash)
        {
            float level = roomEnemyLevel > 0f ? roomEnemyLevel : 0f;

            if (!isBoss && jitterAllowed)
            {
                level *= JitterMax - JitterSpan * Jitter01(entityHash);
            }

            return RoundHalfUp(level);
        }

        /// <summary>
        /// A deterministic <c>[0, 1)</c> draw from a stable entity hash — the replacement for AS3's
        /// <c>Math.random()</c> in the jitter band.
        ///
        /// <para>The top 24 bits of the hash after an <b>avalanche finalizer</b>, scaled by
        /// <c>2^-24</c>. 24 bits is 16.7 million distinct values: finer than any observable difference in
        /// a level that is immediately rounded, and cheap enough to be inlined at spawn. The value can
        /// never reach <c>1.0</c>, so the band is exactly <c>[0.7, 1.1)</c> — the same half-open interval
        /// <c>Math.random()</c> gives.</para>
        ///
        /// <para><b>Why the finalizer is not optional.</b> The obvious implementation is
        /// <c>(hash &gt;&gt; 40) / 2^24</c>, and it is wrong by measurement, not by taste. FNV-1a's last
        /// step is <c>h = (h ^ lastByte) * prime</c>, and <c>prime = 0x100000001B3</c>, so two ids that
        /// differ only in their final character differ in hash by a value whose <b>top 24 bits are
        /// zero</b> — the difference is <c>k * prime ≈ k * 2^40</c>, and multiplying a difference into the
        /// high word needs a carry chain that almost never reaches it. Entity ids in this game are
        /// exactly that shape (<c>unit_0..unit_63</c>, <c>enemy:3:0..63</c>), so every body in a room
        /// would draw the <i>same</i> jitter. Measured over 64 sequential ids, room level 10:</para>
        ///
        /// <list type="table">
        /// <item><description>raw <c>&gt;&gt; 40</c>: 11-13 distinct draws, <b>1-2 distinct levels</b> — the
        /// jitter is invisible, which is the bug this guard exists to catch;</description></item>
        /// <item><description>after this finalizer: 64 distinct draws, all 5 levels in the band.</description></item>
        /// </list>
        ///
        /// <para>MurmurHash3's <c>fmix64</c> is used because it is three multiplies and three shifts, it
        /// is public-domain and it is the standard avalanche for exactly this "spread a non-uniform
        /// 64-bit value" job. It runs once per spawn, at construction, never per tick.</para>
        /// </summary>
        public static float Jitter01(ulong entityHash)
        {
            const int Bits = 24;
            const float Scale = 1f / (1 << Bits);
            return (Avalanche(entityHash) >> (64 - Bits)) * Scale;
        }

        /// <summary>
        /// MurmurHash3 <c>fmix64</c> — the avalanche behind <see cref="Jitter01"/>. Exposed because a
        /// guard on <see cref="Jitter01"/> alone cannot tell "the finalizer was removed" from "the ids
        /// happened to spread", and this makes that difference directly assertable.
        /// </summary>
        public static ulong Avalanche(ulong value)
        {
            unchecked
            {
                value ^= value >> 33;
                value *= 0xFF51AFD7ED558CCDUL;
                value ^= value >> 33;
                value *= 0xC4CEB9FE1A85EC53UL;
                value ^= value >> 33;
                return value;
            }
        }

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  The scales — one accessor per oracle statement
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary><c>1 + level * 0.11</c> — the body multiplier (<c>:1605</c>).</summary>
        public static float HpScale(int level) => 1f + Clamp(level) * HpPerLevel;

        /// <summary><c>1 + level * 0.07</c> — body/contact damage (<c>:1606</c>).</summary>
        public static float DamageScale(int level) => 1f + Clamp(level) * DamagePerLevel;

        /// <summary><c>1 + level * 0.1</c> — radiation damage (<c>:1607</c>).</summary>
        public static float RadiationScale(int level) => 1f + Clamp(level) * RadiationPerLevel;

        /// <summary><c>level * 0.01</c> — a flat crit chance, <b>assigned</b> (<c>:1608</c>).</summary>
        public static float CritFlat(int level) => Clamp(level) * CritPerLevel;

        /// <summary><c>1 + level * 0.05</c> — the armour <i>rating</i>, both physical and energy (<c>:1609-1610</c>).</summary>
        public static float ArmourScale(int level) => 1f + Clamp(level) * ArmourPerLevel;

        /// <summary><c>1 + level * 0.05</c> — natural skin resistance (<c>:1611</c>).</summary>
        public static float SkinScale(int level) => 1f + Clamp(level) * SkinPerLevel;

        /// <summary><c>1 + level * 0.1</c> — the armour <i>pool</i>, a different factor from <see cref="HpScale"/>.</summary>
        public static float ArmourHpScale(int level) => 1f + Clamp(level) * ArmourHpPerLevel;

        /// <summary><c>min(level * 0.6, 15)</c> — a flat add to observation range (<c>:1613</c>).</summary>
        public static float ObservationBonus(int level)
        {
            float bonus = Clamp(level) * ObservationPerLevel;
            return bonus < ObservationCap ? bonus : ObservationCap;
        }

        /// <summary><c>1 + level * 0.07</c> — a <c>tip == 0</c> weapon's damage (<c>:1616</c>).</summary>
        public static float WeaponDamageScale(int level) => 1f + Clamp(level) * WeaponDamagePerLevel;

        /// <summary><c>1 + level * 0.035</c> — weapon skill for every other tip (<c>:1620</c>).</summary>
        public static float WeaponSkillScale(int level) => 1f + Clamp(level) * WeaponSkillPerLevel;

        /// <summary><c>1 + level * 0.04</c> — wall damage (<c>:1622</c>).</summary>
        public static float WallDamageScale(int level) => 1f + Clamp(level) * WallDamagePerLevel;

        /// <summary>
        /// AS3's first statement in <c>setLevel</c> is <c>if(this.level &lt; 0) this.level = 0</c>
        /// (<c>:1601-1604</c>), so a negative level is not a state any scale may see.
        /// </summary>
        static int Clamp(int level) => level > 0 ? level : 0;

        /// <summary>Flash's <c>Math.round</c>: half rounds <b>up</b>, not to even.</summary>
        static int RoundHalfUp(float value) => (int)Math.Floor(value + 0.5f);
    }
}
