namespace PFE.Sim.RPG
{
    /// <summary>
    /// The decisions the Alicorn Armor makes — AS3 <c>UnitPlayer.alicornOn()</c> /
    /// <c>alicornOff()</c> (<c>UnitPlayer.as:3964-4002</c>), the <c>alicorn</c> script command
    /// (<c>Script.as:510-519</c>) and the alicorn branch of <c>Pers.setParameters()</c>
    /// (<c>Pers.as:2187-2244</c>).
    ///
    /// <para><b>Why the constants live here rather than in the component that runs them.</b> The
    /// armour is granted by exactly one authored line — <c>stablePi4</c>'s <c>&lt;s act="alicorn"
    /// val="1"/&gt;</c>, the last script of the campaign — and nothing before this file executed it:
    /// <c>ScriptVocabulary</c> listed <c>alicorn</c> under <c>ReportedCommands</c> and the runner's
    /// dispatch fell through to <c>ReportCommand</c>. The five weapon ids, the effect row and the
    /// shield spell are the parts a wrong edit breaks silently (the armour equips and simply does
    /// less), so they are values an offline fixture can pin instead of string literals inside a
    /// <c>MonoBehaviour</c> that needs a scene.</para>
    ///
    /// <para><b>Unity-free on purpose</b> — it lives in <c>PFE.Sim</c>, which has no
    /// <c>UnityEngine</c> reference, so the wall can compile it against the fixtures.</para>
    /// </summary>
    public static class AlicornArmorRules
    {
        /// <summary>
        /// AS3 <c>AllData.d.eff.(@id == "alicorn")</c> — the stat block the armour applies while it is
        /// worn. <c>Pers.setParameters</c> reads this row and calls <c>setSkillParam(xml, 1)</c> on it
        /// (<c>Pers.as:2232</c>); it is <b>not</b> added to the effect array, so it never expires and
        /// <c>alicornOn</c>'s <c>endAllEffect()</c> does not remove it.
        /// </summary>
        public const string EffectId = "alicorn";

        /// <summary>
        /// The level index the row is applied at — <c>setSkillParam(xml, 1)</c>, i.e. the <c>v1</c>
        /// column of every <c>&lt;sk&gt;</c> child. <c>v0</c> is the "absent" column and is 0 for the
        /// multipliers, so reading index 0 would apply nothing at all.
        /// </summary>
        public const int EffectLevel = 1;

        /// <summary>
        /// <c>sp_mshit</c> — the shield spell the Def key casts in alicorn mode
        /// (<c>UnitPlayer.as:2232-2237</c>: <c>this.currentSpell = this.invent.spells["sp_mshit"]</c>).
        /// The port's <c>SpellBook.DefKey</c> already substitutes it; this constant is the id both
        /// halves agree on.
        /// </summary>
        public const string ShieldSpellId = "sp_mshit";

        /// <summary>
        /// The five built-in weapons, in <c>alicornOn</c>'s own order (<c>UnitPlayer.as:3974-3978</c>):
        /// <c>a_melee</c>, <c>a_fire</c>, <c>a_energ</c>, <c>a_expl</c>, <c>a_magic</c>. The order is
        /// load-bearing only in the sense that it is what the oracle adds them in — the weapons page
        /// sorts by type — but a fixture pins it so a "cleanup" that reorders the array is visible.
        /// </summary>
        public static readonly string[] WeaponIds =
        {
            "a_melee", "a_fire", "a_energ", "a_expl", "a_magic",
        };

        /// <summary>
        /// <c>a_magic</c> ("Aurora polaris") is the one built-in weapon gated on the <b>character</b>
        /// level rather than on a skill: its row is
        /// <c>&lt;weapon id='a_magic' tip='5' cat='2' skill='6' perslvl='28' …&gt;</c> — <b>no
        /// <c>lvl</c> attribute at all</b>, unlike its four siblings, which all carry
        /// <c>lvl='5'</c> (<c>AllData.as:3696-3731</c>).
        ///
        /// <para><b>That asymmetry is the oracle's, not an import loss.</b> The shipped
        /// <c>AllData.txt</c> block for the five is byte-identical to <c>AllData.as</c> (checked by
        /// diffing lines 3690-3740), so <c>a_magic.asset</c> carrying <c>weaponLevel: 0</c> is the
        /// faithful import: <c>HitAvoidance.CanFire(0, skill)</c> imposes no weapon-skill gate on it,
        /// and <c>perslvl='28'</c> is the only requirement. Named here so nobody "fixes" the zero into
        /// a five and hands the weapon a skill gate the oracle does not have.</para>
        /// </summary>
        public const string MagicWeaponId = "a_magic";

        /// <summary>
        /// <c>newPart("redray", 40)</c> — the burst that marks the armour being put on
        /// (<c>UnitPlayer.as:3985</c>). The particle row exists in the port
        /// (<c>ParticleDefinitions.asset</c>: <c>Id: redray</c>, <c>Vis: visualRedRay</c>), so this is
        /// a real emit rather than an invented one.
        ///
        /// <para><b>Why the id is pinned here.</b> A comment in <c>PlayerAlicornArmor</c> used to claim
        /// the port had no <c>redray</c> row and no <c>al_armor</c> sample, and skipped the whole
        /// presentation half on that basis. Both claims were false — the particle row is in
        /// <c>ParticleDefinitions.asset</c> and the sample is in <c>SoundCatalog.asset</c> with a real
        /// clip. A fixture pins these three values so the "nothing to port" reading cannot come
        /// back.</para>
        /// </summary>
        public const string RedRayParticleId = "redray";

        /// <summary>
        /// The <c>40</c> in <c>newPart("redray", 40)</c>. <c>newPart(param1, param2, param3)</c> is
        /// <c>Emitter.emit(param1, loc, X, Y - scY/2, {kol: param2, frame: param3})</c>
        /// (<c>Unit.as:2961-2967</c>), so this is <c>kol</c> — the particle count — and <c>frame</c> is
        /// 0, i.e. "pick a start frame at random".
        /// </summary>
        public const int RedRayCount = 40;

        /// <summary>
        /// <c>Snd.ps("al_armor", X, Y)</c> (<c>UnitPlayer.as:3986</c>). The id is in
        /// <c>SoundCatalog.asset</c> under the <c>sound_unit</c> library with a bound clip, so a call
        /// with it is audible rather than silent.
        /// </summary>
        public const string ArmorSoundId = "al_armor";

        /// <summary>
        /// The armour's own art set — <c>Obj.as:75-90</c>'s <c>if(World.w.alicorn) { aid = "ali"; }</c>.
        ///
        /// <para><b>Without this the endgame armour is invisible.</b> <c>alicornOn</c> calls
        /// <c>changeArmor("")</c>, so <c>UnitStats.ArmourId</c> is empty and
        /// <c>PlayerCharacterVisual.ApplyArmour</c> strips the armour layer — the player then walks
        /// into the final battle looking exactly as they did before the cutscene. AS3 does not derive
        /// the id from the equipped slot alone; it tests the alicorn flag <i>before</i> falling back
        /// to <c>Appear.ggArmorId</c>, which is why an empty slot still draws the armour.</para>
        ///
        /// <para>The set exists in the port (<c>GetArmorSet("ali")</c>, pinned by
        /// <c>ArmorFrameInheritanceTests</c>), so this is a wiring gap rather than missing art.</para>
        /// </summary>
        public const string ArmorVisualId = "ali";

        /// <summary>
        /// <c>if(param1.val &lt;= 0) alicornOff(); else alicornOn();</c> (<c>Script.as:512-518</c>).
        /// The comparison is <c>&lt;= 0</c> against a value the importer defaults to <c>-1</c> when
        /// the attribute is absent, so a bare <c>&lt;s act="alicorn"/&gt;</c> turns the armour
        /// <b>off</b> — which is the oracle's behaviour, not a typo.
        /// </summary>
        public static bool IsOn(int value) => value > 0;

        /// <summary>
        /// <c>if(!World.w.alicorn) traumaParameters();</c> (<c>Pers.as:2191-2193</c>). Limb trauma
        /// multipliers are not applied while the armour is worn: it is a full-body shell, so a broken
        /// leg costs nothing.
        /// </summary>
        public static bool TraumaApplies(bool alicorn) => !alicorn;

        /// <summary>
        /// <c>if(World.w.godMode) hp = _loc5_; else if(!World.w.alicorn)
        /// { this.pers.damage(_loc6_,param2); this.pers.bloodDamage(_loc6_,param2); }</c>
        /// (<c>UnitPlayer.as:3337-3341</c>) — the organ pool and the blood pool take <b>no</b> damage
        /// while the armour is worn.
        ///
        /// <para><b>Why this is the difference between a fair final fight and a death at 70 % HP.</b>
        /// The organ pools are sized from <c>inMaxHP</c> (200 + 40 per level, <c>Pers.as:157,847</c>),
        /// <i>not</i> from the armour's ×5 <c>maxhp</c>. With the gate missing, every hit still rolls a
        /// random organ (20 % head at ×2, 40 % torso, 40 % legs) and a zero there calls
        /// <c>Pers.die()</c> → <c>gameover</c> while the main health bar is still high — the reported
        /// "game over arrives at 1050 / 1500". In the oracle that branch is simply never entered in
        /// alicorn form: the only death left is the health bar reaching zero.</para>
        ///
        /// <para>The caller (<c>PlayerController.TakeDamage</c> / <c>ApplyDamage</c>) owns the call;
        /// this predicate is the rule so the gate is a value an offline fixture can pin.</para>
        /// </summary>
        public static bool OrganDamageApplies(bool alicorn) => !alicorn;

        /// <summary>
        /// <c>setInvParameters</c> is inside the <c>else</c> of the alicorn branch
        /// (<c>Pers.as:2207-2244</c>). Carried-item <c>&lt;sk&gt;</c> rows — the screwdriver's
        /// <c>possLockPick</c>, the figurines, the talismans, the modules — therefore stop granting
        /// anything while the armour is on, which is the wiki's "passively boosting equipment will no
        /// longer work".
        /// </summary>
        public static bool HeldItemParamsApply(bool alicorn) => !alicorn;

        /// <summary>
        /// The armour and amulet parameter passes are the other half of the same <c>else</c>
        /// (<c>Pers.as:2214-2226</c>) — "you cannot switch your armor, amulet".
        /// </summary>
        public static bool EquipmentParamsApply(bool alicorn) => !alicorn;

        /// <summary>
        /// <c>if(massM &gt; this.maxmM &amp;&amp; !World.w.alicorn)</c> (<c>Pers.as:2141</c>) — the
        /// magic-mass penalty is skipped, which is the "you can no longer become overloaded" half of
        /// the armour. The speed tiers are gated on the same flag through
        /// <see cref="CarryWeightRules.Input.Alicorn"/>.
        /// </summary>
        public static bool MassPenaltyApplies(bool penaltiesApply, bool alicorn)
            => penaltiesApply && !alicorn;

        /// <summary>
        /// One frame of the armour's own regeneration — <c>UnitPlayer.as:968-990</c>:
        /// <code>
        /// if(World.w.alicorn &amp;&amp; sost == 1)
        /// {
        ///    if(hp &lt; maxhp) { hp += this.pers.alicornHeal; if(hp &gt; maxhp) hp = maxhp; }
        ///    if(this.pers.manaHP &lt; this.pers.inMaxMana)
        ///    {
        ///       this.pers.manaHP += this.pers.alicornManaHeal;
        ///       if(this.pers.manaHP &gt; this.pers.inMaxMana) this.pers.manaHP = this.pers.inMaxMana;
        ///    }
        /// }
        /// </code>
        ///
        /// <para><b>Two differences from the regeneration implant, both real.</b> The hp arm has
        /// <b>no radiation ceiling</b> — the implant's <c>hp &lt; Math.min(maxhp * regenMax, maxhp -
        /// rad)</c> is not repeated here — and the mana arm tops up the <b>organ</b>
        /// (<c>manaHP</c>/<c>inMaxMana</c>), not the magic budget. A port that reused
        /// <c>HealthRegenRules.Step</c> would clamp to <c>maxhp - rad</c> and never move the organ.</para>
        ///
        /// <para><b>The gate is <c>sost == 1</c> (alive), not <c>hp &gt; 0</c>.</b> The caller checks
        /// the unit's liveness; a corpse must not regenerate.</para>
        /// </summary>
        public static AlicornRegenStep RegenStep(
            float hp, float maxHp, float healPerTick,
            float manaOrgan, float maxManaOrgan, float manaPerTick)
        {
            float newHp = hp;
            if (hp < maxHp)
            {
                newHp = hp + healPerTick;
                if (newHp > maxHp) newHp = maxHp;
            }

            float newMana = manaOrgan;
            if (manaOrgan < maxManaOrgan)
            {
                newMana = manaOrgan + manaPerTick;
                if (newMana > maxManaOrgan) newMana = maxManaOrgan;
            }

            return new AlicornRegenStep(newHp, newMana);
        }
    }

    /// <summary>The two pools <see cref="AlicornArmorRules.RegenStep"/> writes — hp and the mana organ.</summary>
    public readonly struct AlicornRegenStep
    {
        public readonly float Hp;
        public readonly float ManaOrgan;

        public AlicornRegenStep(float hp, float manaOrgan)
        {
            Hp = hp;
            ManaOrgan = manaOrgan;
        }
    }
}
