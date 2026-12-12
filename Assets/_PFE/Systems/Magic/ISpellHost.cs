namespace PFE.Systems.Magic
{
    /// <summary>
    /// What a spell needs from the unit and the world around it — the seam that keeps
    /// <see cref="Spell"/> free of Unity types so the cast prologue is offline-testable.
    ///
    /// <para><b>Why an interface and not a reference to the live unit.</b> AS3's <c>Spell</c> holds
    /// <c>owner:Unit</c> and reaches straight through it: <c>this.owner.mana</c>,
    /// <c>World.w.pers.allDManaMult</c>, <c>this.owner.loc.isLine(…)</c>. The port cannot name those
    /// types here without pulling a <c>MonoBehaviour</c> into the class, and every fixture that then
    /// tried to drive a cast would die on the <c>ECall</c> wall the way <c>MagicManaTests</c> did.
    /// Same shape as <see cref="PFE.Systems.Effects.IEffectHost"/> and
    /// <see cref="PFE.Systems.Effects.IEffectDefinitionResolver"/>: one adapter bridges to the live
    /// unit, a plain fake drives the tests, and the <b>production</b> code path is what runs in both.
    /// </para>
    ///
    /// <para><b>Every member names its oracle site</b>, so a missing adapter is traceable rather than
    /// vague.</para>
    /// </summary>
    public interface ISpellHost
    {
        // ---- the player-only gate block (Spell.as:191-220) ------------------------------------

        /// <summary>
        /// AS3 <c>Spell.player</c> (<c>Spell.as:76-81</c>): true when the owner is the player. The
        /// whole first gate block is inside <c>if(this.player)</c>, so an NPC caster skips every check
        /// below — including the mana cost — and goes straight to the effect. Reproduced, not
        /// "corrected".
        /// </summary>
        bool IsPlayer { get; }

        /// <summary>AS3 <c>gg.rat</c> (<c>UnitPlayer.as:311</c>). Non-zero refuses every spell.</summary>
        int Rat { get; }

        /// <summary>AS3 <c>World.w.alicorn</c> — the alicorn-mode flag.</summary>
        bool Alicorn { get; }

        /// <summary>
        /// AS3 <c>World.w.pers.spellsPoss</c> (<c>Pers.as:423</c>) — the mana-trauma permission flag.
        /// 0 refuses. Shares its oracle with <c>HitAvoidance.CanCastSpells</c>, which gates the
        /// <i>assault</i> path; this is the supportive twin.
        /// </summary>
        int SpellsPossible { get; }

        /// <summary>
        /// AS3 <c>gg.atkPoss</c> (<c>UnitPlayer.as:205</c>) — a <b>second</b> permission flag, distinct
        /// from <see cref="SpellsPossible"/>, zeroed by <c>&lt;sk id='atkPoss' v1='0'/&gt;</c>. Only
        /// consulted when the spell itself carries <c>atk='1'</c> (<c>Spell.as:203</c>), which is 7 of
        /// the 9 rows.
        /// </summary>
        bool AtkPossible { get; }

        /// <summary>
        /// AS3 <c>gg.invent.weapons[id].respect == 1</c> (<c>Spell.as:198</c>). <b>Weapon-instance</b>
        /// state, looked up by the <i>spell's</i> id — the same id the nine bare
        /// <c>&lt;weapon tip='5' spell='1'/&gt;</c> rows carry. Currently unreachable on an equipped
        /// weapon (<c>GameInventory.ToggleWeaponRespect</c> unequips a hidden weapon), exactly as
        /// <c>MagicWeaponController</c>'s identical gate is.
        /// </summary>
        bool WeaponRespect(string spellId);

        // ---- mana (Spell.as:222-234, and the spend at :281-283) -------------------------------

        /// <summary>AS3 <c>owner.mana</c> — the resource the cast <i>checks</i> against.</summary>
        float Mana { get; }

        /// <summary>
        /// AS3 <c>World.w.pers.manaHP</c> (<c>Pers.as:141</c>) — the mana-organ's own HP pool, which
        /// the cast's second check compares the cost against. Not the unit's mana.
        /// </summary>
        float ManaHp { get; }

        /// <summary>AS3 <c>World.w.pers.allDManaMult</c> (<c>Pers.as:227</c>, default 1).</summary>
        float AllDManaMult { get; }

        /// <summary>
        /// AS3 <c>gg.pers.warlockDManaMult</c> (<c>Pers.as:323</c>, default 1). Read <b>only</b> at the
        /// spend (<c>Spell.as:281-282</c>), never in the check — see
        /// <see cref="SpellCastRules.ManaSpend"/> for why that asymmetry matters.
        /// </summary>
        float WarlockDManaMult { get; }

        /// <summary>AS3 <c>gg.pers.spellDown</c> (<c>Pers.as:427</c>, default 1) — cooldown scaling.</summary>
        float SpellDown { get; }

        /// <summary>AS3 <c>mana -= amount</c> (inside <c>UnitPlayer.manaSpell</c>, <c>:1712</c>).</summary>
        void SpendMana(float amount);

        /// <summary>
        /// AS3 <c>pers.manaDamage(amount)</c> (<c>UnitPlayer.as:1713</c>) — the mana organ takes its own
        /// damage, which is what can eventually zero <see cref="SpellsPossible"/>.
        /// </summary>
        void DamageManaOrgan(float amount);

        // ---- placement (Spell.as:238-249) -----------------------------------------------------

        /// <summary>AS3 <c>owner.magicX</c> (<c>Unit.as:340</c>, set at <c>:3292</c> to <c>X</c>).</summary>
        float MagicX { get; }

        /// <summary>AS3 <c>owner.magicY</c> (<c>Unit.as:342</c>, set at <c>:3293</c> to <c>Y - scY*0.5</c>).</summary>
        float MagicY { get; }

        /// <summary>AS3 <c>owner.spellPower</c> (<c>Unit.as:316</c>, default 1).</summary>
        float SpellPower { get; }

        /// <summary>
        /// AS3 <c>gg.pers.telePower</c> (<c>Pers.as:247</c>, default 1) — replaces
        /// <see cref="SpellPower"/> for a player casting a <c>tele</c> spell (<c>Spell.as:246-249</c>).
        /// </summary>
        float TelePower { get; }

        /// <summary>
        /// AS3 <c>owner.loc.isLine(X, Y, cx, cy)</c> (<c>Location.as:2368</c>). Only consulted when the
        /// spell carries <c>line='1'</c>.
        /// </summary>
        bool IsLineVisible(float fromX, float fromY, float toX, float toY);

        /// <summary>
        /// How many <b>world pixels</b> one unit of this host's coordinate space is — <c>100</c> for the
        /// player, whose <see cref="MagicX"/>/<c>MagicY</c> are Unity units, and <c>1</c> for an NPC host,
        /// which already answers in pixels.
        ///
        /// <para><b>Why the cast needs this.</b> The row's <c>dist</c> is a raw pixel attribute
        /// (<c>sp_mwall</c>/<c>sp_gwall</c> 300), but <see cref="Spell.Cast"/>'s range clamp runs on
        /// <see cref="MagicX"/>/<see cref="MagicY"/> in whatever space the host answers. Dividing
        /// <c>dist</c> by this factor puts the radius in the same space as the coordinates, so the clamp
        /// is 300 px (three tiles) for both hosts instead of 300 Unity units for the player.</para>
        /// </summary>
        float PixelsPerHostUnit { get; }

        // ---- effect surface (only what the ported effects need) -------------------------------

        /// <summary>
        /// AS3 <c>owner.addEffect(id, value)</c>. Backed by the existing
        /// <c>ActiveEffectSet.AddEffect(string, float, int, bool)</c>, so this is an adapter over a
        /// seam that already exists rather than a new one.
        /// </summary>
        void AddEffect(string effectId, float value);

        /// <summary>
        /// AS3 <c>owner.shithp = value</c> (<c>Spell.as:309-316</c>, the <c>shithp</c> shield). <b>Not
        /// yet a field on the port's unit</b> — see the note on <see cref="Spell"/>'s
        /// <c>sp_mshit</c> handling.
        /// </summary>
        void SetShitHp(float value);

        /// <summary>AS3 <c>World.w.pers.alicornShitHP</c> (<c>Pers.as:467</c>, default 2000).</summary>
        float AlicornShitHp { get; }

        /// <summary>
        /// AS3 <c>cast_blast</c> (<c>Spell.as:371-418</c>) — the <c>sp_blast</c> pulse: assign a radial
        /// velocity to every eligible unit within <paramref name="radius"/> of the <b>caster's feet</b>.
        ///
        /// <para><b>No coordinates, because the oracle takes none.</b> <c>cast_blast</c> overwrites its
        /// own <c>X</c>/<c>Y</c> from <c>owner.X</c>/<c>owner.Y</c> (<c>:382-383</c>), so the centre is
        /// the owner's position by construction. Handing a point in from <see cref="Spell"/> would let a
        /// caller centre the pulse on the aim point, which the oracle never does.</para>
        ///
        /// <para><b><paramref name="damage"/> is not damage.</b> It is the row's <c>dam</c> attribute
        /// used as a velocity ceiling — see <see cref="PFE.Systems.Combat.SpellBlastMath"/>.</para>
        /// </summary>
        void ApplyRadialBlast(float radius, float damage, float power);

        // ---- the four late effects (Spell.as:299-483) ------------------------------------------

        /// <summary>
        /// AS3 <c>this.owner.loc.levitOn</c> (<c>Location.as:203</c>, default <c>true</c>; false in a
        /// room authored <c>&lt;options levitoff/&gt;</c>). <c>cast_kdash</c> refuses to dash at all
        /// when it is false.
        /// </summary>
        bool LevitationAllowed { get; }

        /// <summary>
        /// AS3 <c>World.w.pers.bloodHP</c> (<c>Pers.as:141</c>) — the blood organ, which
        /// <c>cast_invulner</c> both reads (the affordability gate) and damages (the price).
        /// </summary>
        float BloodHp { get; }

        /// <summary>AS3 <c>pers.bloodDamage(this.dam, Unit.D_BLEED)</c> (<c>Spell.as:479</c>).</summary>
        void DamageBlood(float amount);

        /// <summary>
        /// AS3 <c>cast_kdash</c> (<c>Spell.as:335-369</c>) — the telekinetic dash. The host computes the
        /// direction from the caster's head to the aim point, clamps it to
        /// <see cref="SpellEffectMath.KdashSpeed"/> and adds it to the caster's velocity, then arms the
        /// player's <c>kdash_t</c>.
        ///
        /// <para><b>The target arrives in the host's own space</b> — see <see cref="PixelsPerHostUnit"/>.
        /// The adapter owns the conversion, because only it knows whether its aim is Unity units or
        /// pixels.</para>
        /// </summary>
        void ApplyDash(float targetX, float targetY, float damage, float power);

        /// <summary>
        /// AS3 <c>cast_mwall</c> (<c>Spell.as:299-308</c>) — spawn a <c>mwall</c> unit below the aim with
        /// <paramref name="hp"/> health and the caster's faction. Returns false when no room or spawner
        /// is reachable.
        /// </summary>
        bool SpawnMagicWall(float targetX, float targetY, float hp);

        /// <summary>
        /// AS3 <c>cast_gwall</c> (<c>Spell.as:441-466</c>) — stamp the three ghost-wall tiles around the
        /// aim. Returns <b>how many landed</b>, which is what decides <c>est</c>: the oracle's
        /// <c>est = 0</c> becomes 1 on the first successful probe.
        ///
        /// <para><b>No hp parameter, unlike the oracle.</b> <c>gwall()</c> also writes
        /// <c>tile.hp = round(hp * power)</c> so the wall can be shot down, but the port stamps onto an
        /// <i>air</i> cell whose <c>indestructible</c> flag is the only thing keeping
        /// <c>TileData.IsDestroyed</c> false — clearing it to make the cell damageable would make the
        /// cell read as destroyed and stop drawing. A ghost wall therefore expires by timer only; see
        /// <c>GhostWallPlacer</c>'s remarks for the whole gap.</para>
        /// </summary>
        /// <param name="seconds">AS3 <c>t_ghost</c> — the lifetime in seconds.</param>
        int PlaceGhostWalls(float targetX, float targetY, int seconds);

        /// <summary>
        /// AS3 <c>gg.t_cryst</c> (<c>UnitPlayer.as:147</c>). Read and written by <c>cast_cryst</c>
        /// (<c>Spell.as:323-331</c>): <c>&gt; 0</c> downgrades the cast to <c>est = 2</c>, then it is
        /// set to 5 regardless.
        /// </summary>
        int CrystalCooldown { get; set; }

        /// <summary>
        /// AS3 <c>cast_moon</c> (<c>Spell.as:428-440</c>) — the <c>sp_moon</c> effect: summon the moon
        /// companion, or full-heal it if it is already out.
        ///
        /// <para><b>Why the host and not the caster's own unit.</b> This is the one spell effect that
        /// touches <i>nothing</i> belonging to the caster: the oracle reads <c>gg.currentPet</c> and
        /// <c>gg.pet</c>, which are the player's global companion slots. So the port reaches the
        /// player's <c>PetCompanion</c> — through <c>LiveSpellHost</c> for a player, and as a no-op for
        /// an <c>NpcSpellHost</c>, which has no companion to speak of (see that implementation for why
        /// an honest no-op beats resurrecting a global).</para>
        /// </summary>
        void CastMoonPet();

        /// <summary>
        /// AS3 <c>Snd.ps(id, x, y)</c>. Called on success when the row carries <c>snd</c> (all nine
        /// do), and as the <c>"nomagic"</c> refusal cue.
        /// </summary>
        void PlaySound(string soundId, float x, float y);

        // ---- refusal feedback (Spell.as:202-239) ----------------------------------------------

        /// <summary>
        /// AS3 <c>World.w.gui.infoText(key, null, null, false)</c> — a localisation key with no number,
        /// e.g. <c>"disSpell"</c>, <c>"noSpells"</c>, <c>"overMana"</c>, <c>"noMana"</c>,
        /// <c>"noVisible"</c>.
        ///
        /// <para><b>Two overloads, not a nullable, because AS3 passes <c>null</c> as the number</b> and
        /// the one caller that does pass one (<c>"spellCuld"</c>, <c>:220</c>) passes a rounded
        /// seconds value. Keeping them separate makes "this message has a number" a compile-time fact.
        /// </para>
        /// </summary>
        void ShowInfoText(string key);

        /// <summary>AS3 <c>World.w.gui.infoText("spellCuld", Math.ceil(t_culd / World.fps), …)</c> (<c>:220</c>).</summary>
        void ShowInfoText(string key, float number);

        /// <summary>AS3 <c>World.w.gui.bulb(x, y)</c> — the on-screen attention marker.</summary>
        void ShowBulb(float x, float y);
    }
}
