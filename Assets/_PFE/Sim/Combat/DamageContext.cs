using UnityEngine;
using EntityId = PFE.Core.Ids.EntityId;
using PFE.Data.Definitions;
using PFE.Systems.Combat;

namespace PFE.Systems.Weapons
{
    /// <summary>
    /// Full damage payload carried from fire point to hit resolution.
    ///
    /// Created by the weapon controller at fire time (ammo modifiers already baked in).
    /// Attached to ShotPlan, then carried by projectile / melee hit volume through to
    /// <c>DamageSystem</c>, which is the only place final damage numbers are computed.
    ///
    /// Mirrors the fields AS3 passes via setBullet() + Bullet properties:
    ///   baseDamage      → b.damage (after ammoDamage multiplier)
    ///   explosionDamage → b.damageExpl
    ///   piercing        → b.pier + pierAdd + ammoPier
    ///   armorMultiplier → b.armorMult (ammoArmor)
    ///   knockback       → b.otbros * otbrosMult * ammoOtbros
    ///   damageType      → b.tipDamage (ammoMod override)
    ///   destroyTiles    → b.destroy (zeroed by an EMP round)
    ///   critChance      → b.critCh
    ///   critMultiplier  → b.critDamMult
    ///   dopEffect       → b (stun etc via dop node)
    ///
    /// The round itself rides on <see cref="Ammo"/> so the two terms that are not per-shot fields
    /// (its penetration budget and its burning effect) stay reachable without nine more members.
    /// </summary>
    public readonly struct DamageContext
    {
        /// <summary>
        /// Stable ID of the entity that owns this weapon.
        /// </summary>
        public readonly EntityId OwnerId;

        /// <summary>
        /// Faction of the unit that owns this weapon — the attacker side of
        /// <see cref="FactionRule"/>. AS3 reads the equivalent as <c>this.weap.owner.fraction</c>.
        ///
        /// <para>Defaults to <see cref="FactionType.Neutral"/> so a context built without an owner
        /// hits everyone, which is AS3's own default (<c>Unit.as:454</c>) and the safe direction for
        /// a value that was previously ignored entirely.</para>
        /// </summary>
        public readonly FactionType OwnerFaction;

        /// <summary>Static definition of the weapon that fired.</summary>
        public readonly IWeaponStats Weapon;

        /// <summary>
        /// Direct hit damage, ammo multipliers already applied.
        /// result = weapon.resultDamage(damage, skill) * ammoDamage
        /// </summary>
        public readonly float BaseDamage;

        /// <summary>Explosion damage on impact (damageExpl in AS3). 0 = no explosion.</summary>
        public readonly float ExplosionDamage;

        /// <summary>
        /// Armor reduction multiplier applied to target armour value before subtraction.
        /// 1 = full armour applies. 0 = armour is ignored. (ammoArmor in AS3)
        /// </summary>
        public readonly float ArmorMultiplier;

        /// <summary>
        /// Flat armour-piercing <b>points</b>, subtracted from the target's armour reduction — AS3
        /// <c>Bullet.pier = weapon.pier + weapon.pierAdd + ammo.pier</c> (<c>Weapon.as:1672</c>),
        /// consumed at <c>Unit.as:3641</c> (<c>_loc8_ = _loc8_ - param3.pier</c>). Not a probability, and
        /// not <see cref="PenetrationChance"/>.
        /// </summary>
        public readonly float Piercing;

        /// <summary>Knockback force magnitude (otbros * otbrosMult * ammoOtbros in AS3).</summary>
        public readonly float Knockback;

        /// <summary>Knockback direction unit vector (set from bullet dx/dy / vel).</summary>
        public readonly Vector2 KnockbackDir;

        /// <summary>Probability 0–1 of critical hit (critCh + owner.critCh + critchAdd in AS3).</summary>
        public readonly float CritChance;

        /// <summary>Critical damage multiplier additive bonus (critDamMult + critDamPlus in AS3).</summary>
        public readonly float CritMultiplier;

        /// <summary>
        /// The <b>stealth-crit</b> probability attached to this shot — AS3 <c>Bullet.critInvis</c>,
        /// stamped from <c>owner.critInvis</c> at fire time (<c>Weapon.as:1697</c>).
        ///
        /// <para>Consumed as an <i>independent second</i> crit roll in
        /// <c>Unit.damage():3659-3666</c>: when the target is not the shooter's current look-at
        /// (<c>this.celUnit != param3.owner</c>) and the target is not a non-living <c>doop</c> unit, a
        /// pass multiplies the damage by <b>2</b> again — so it stacks with an ordinary crit. It is
        /// <b>not</b> a crit chance bonus: it does not feed <see cref="CritChance"/> and only applies
        /// from behind/while unseen.</para>
        /// </summary>
        public readonly float CritInvis;

        /// <summary>
        /// The <b>disintegration</b> probability attached to this shot — AS3 <c>Bullet.desintegr</c>,
        /// copied from <c>Pers.desintegr</c> through the weapon (<c>Weapon.as:967-970</c> then
        /// <c>:1525-1527</c>).
        ///
        /// <para>An overkill proc, not a damage multiplier: at <c>Unit.damage():3671-3677</c> it fires
        /// only for a <b>laser or plasma</b> hit (<see cref="DamageType"/> is
        /// <see cref="DamageType.Laser"/>/<see cref="DamageType.Plasma"/>) against a target whose
        /// current HP is at most <b>ten times</b> the damage about to be dealt, and then multiplies the
        /// damage by <b>12</b>.</para>
        /// </summary>
        public readonly float Desintegr;

        /// <summary>
        /// The <b>shooter's</b> own-explosion self-damage scale — AS3 <c>World.w.pers.autoExpl</c>,
        /// read at <c>weapon/Bullet.as:784</c> and <c>:825</c>. Default <b>1</b>.
        /// </summary>
        /// <remarks>
        /// <para><b>What it scales, exactly.</b> Only the damage the player takes from an explosion
        /// <i>they</i> caused: both oracle sites are guarded by
        /// <c>this.weap.owner.fraction == F_PLAYER &amp;&amp; target.player</c>. It is <b>not</b> a
        /// general friendly-fire multiplier — that is
        /// <see cref="PFE.Sim.Weapons.FactionRule.FriendlyExplosionMultiplier"/> (<c>0.25</c>) on a
        /// different branch. The <c>friendly</c> perk drops this one to <c>0.25</c>
        /// (<c>&lt;sk id='autoExpl' v0='1' v1='0.25'/&gt;</c>).</para>
        ///
        /// <para><b>Why it is stamped at fire time rather than read at detonation.</b> The value
        /// belongs to the <i>shooter</i>, and by the time a grenade detonates the projectile holds only
        /// an <see cref="OwnerId"/> — there is no path back to a <c>UnitController</c> and therefore no
        /// path back to a <c>Pers</c> block. <c>ProjectileSpawner</c> still has the shooter in hand when
        /// it stamps the owner id, so it stamps this in the same place. Same reasoning as
        /// <see cref="CritInvis"/> and <see cref="Desintegr"/>, both of which are copied off the owner
        /// at fire time in <c>Weapon.setBullet</c>.</para>
        ///
        /// <para><b>Mines and unit self-destructs must leave this at 1.</b> AS3 builds those blasts with
        /// <c>weap = null</c> (<c>Unit.as:3328-3349</c>), so both explosion gates short-circuit on
        /// <c>this.weap &amp;&amp; …</c> and the scaling never runs — a mine does full damage even to the
        /// player who placed it. <c>MineObject</c> therefore never applies a faction multiplier at all,
        /// and this field is simply never read on that path.</para>
        /// </remarks>
        public readonly float AutoExplosionMultiplier;

        /// <summary>
        /// The shooter's six creature-family damage multipliers — AS3 <c>Pers.damPony</c>,
        /// <c>damZombie</c>, <c>damRobot</c>, <c>damInsect</c>, <c>damMonster</c>, <c>damAlicorn</c>
        /// read at <c>Unit.damage():3533-3562</c> against the target's <c>opt</c> flags. Default
        /// (and an enemy source) answers the identity for every family.
        /// </summary>
        public readonly FamilyDamageMultipliers FamilyDamage;

        /// <summary>Damage type index matching AS3 Unit.D_* constants.</summary>
        public readonly DamageType DamageType;

        /// <summary>Tile / structure destruction power per hit (destroy in AS3). 0 = no tile damage.</summary>
        public readonly float DestroyTiles;

        /// <summary>
        /// AS3 <c>Bullet.probiv</c> — the round's <b>penetration budget</b>, not a probability and not
        /// <see cref="Piercing"/>.
        ///
        /// <para>A round whose probiv is above zero <b>does not stop</b> on the unit it hits
        /// (<c>weapon/Bullet.as:533</c>: the stop is gated on <c>!(probiv &gt; 0 &amp;&amp; damage &gt; 0)</c>),
        /// and <c>Unit.damage()</c> spends the round's damage down by what it absorbed
        /// (<c>Unit.as:3646-3648</c>) and by a three-branch decay against the target's max HP
        /// (<c>:3684-3696</c>). When the damage reaches zero the round finally stops. It is built at fire
        /// time as <c>weapon.probiv + ammo.probiv</c>, clamped to 1 (<c>Weapon.as:1681-1684</c>), where
        /// the weapon's half comes from its <c>&lt;dop probiv&gt;</c> node (<c>:703-705</c>) and the
        /// ammo's from <c>&lt;item probiv&gt;</c> (<c>:1786-1788</c>).</para>
        ///
        /// <para><b>It used to be fed <c>def.piercing</c></b>, which is a flat armour figure in the
        /// 5..70 range — so every weapon carrying <c>@pier</c> looked like a 100% penetrator once the
        /// value reached a <c>Clamp01</c>. The two are different quantities and now come from different
        /// fields: this one from <c>def.penetration + ammo.penetrationBudget</c>, clamped to 1, folded
        /// at fire time exactly as AS3 folds it.</para>
        ///
        /// <para><b>Consumer:</b> <c>ProjectileSpawner</c> reads this back off the shot and hands it to
        /// the projectile's <c>Initialize(penetration: …)</c>, which is the budget <c>Projectile</c>
        /// spends against a target and carries across hits. It cannot be applied per-hit here for
        /// exactly that reason — a budget has to survive a hit, and a copied struct does not — so it is
        /// carried on the context only to reach the projectile.</para>
        /// </summary>
        public readonly float PenetrationChance;

        /// <summary>Optional status effect string ("stun", etc.) from dop node.</summary>
        public readonly string DopEffect;

        /// <summary>Flat damage added by dop effect on proc.</summary>
        public readonly float DopDamage;

        /// <summary>Probability 0–1 that dop effect triggers on hit.</summary>
        public readonly float DopChance;

        /// <summary>
        /// Whether a target carrying <c>retDamage</c> (<c>&lt;param retdam='1'/&gt;</c>, <c>Unit.as:190</c>)
        /// may retaliate on this hit — AS3 <c>Bullet.retDam</c> (<c>Unit.as:4081</c>). Set by the hoof
        /// strikes (<c>WKick.as:39</c>) and the scorpion punch (<c>WPunch.as:63</c>); every other shot
        /// leaves this false.
        /// </summary>
        public readonly bool RetDam;

        // ── Hit avoidance (AS3 Bullet.miss / .precision / .antiprec / .tipBullet) ─────────────
        //
        // These four decide whether the hit happens at all, before any damage term runs. They live
        // here rather than on PendingDamage because they are properties of the *shot*, fixed at fire
        // time; the one hit-time input, how far the round has flown, is on PendingDamage instead.
        // The decision itself is HitAvoidance.RollsHit.

        /// <summary>
        /// Probability 0–1 that the shot misses outright — AS3 <c>Bullet.miss</c>, set to
        /// <c>1 - skillConf</c> at fire time (<c>Weapon.as:1523</c>). <c>0</c> = no penalty, which is
        /// the oracle's value for an owner at or above the weapon's required skill.
        /// </summary>
        /// <remarks>
        /// AS3 reads it as the <i>first</i> term of the hit conjunction, and rolls for it only when it
        /// is positive — the term short-circuits on <c>&lt;= 0</c>. See
        /// <see cref="HitAvoidance.MissChance"/> for the producer and for why it currently resolves to
        /// zero on every path the port can evaluate.
        /// </remarks>
        public readonly float MissChance;

        /// <summary>
        /// The weapon's accuracy stat in <b>pixels</b> — AS3 <c>Bullet.precision</c>, imported as
        /// <c>@prec * 40</c> (<c>Weapon.as:822</c>). Divided by the round's travel distance to give the
        /// accuracy the target's dexterity is tested against. <c>0</c> = unscoped: always hits.
        /// </summary>
        public readonly float Precision;

        /// <summary>
        /// The weapon's minimum-range distance in <b>pixels</b> — AS3 <c>Bullet.antiprec</c>, imported
        /// as <c>@antiprec * 40</c> (<c>Weapon.as:826</c>). Inside it, accuracy ramps from 0.25 up to
        /// 1.0, i.e. the weapon is <i>worse</i> point-blank. <c>0</c> = no minimum range.
        /// </summary>
        public readonly float AntiPrecision;

        /// <summary>
        /// The owner's half of the shot's precision multiplier — AS3 <c>owner.precMult</c> as
        /// consumed by <c>Weapon.resultPrec</c> (<c>Weapon.as:1634</c>), i.e. the product of
        /// <c>Pers.allPrecMult</c> and the four situational locomotion terms
        /// (<c>UnitPlayer.as:1181-1200</c>). <see cref="FromWeapon"/> multiplies this by the weapon's
        /// own half (<c>allPrecMult * familyPrec</c>, <c>Weapon.as:976/:1006</c>), the halved skill
        /// term, and — for the base weapon path only — the owner's
        /// <see cref="IWeaponStatSource.PrecMultCont"/> status multiplier (<c>Unit.precMultCont</c>,
        /// <c>:1634</c>).
        ///
        /// <para><b>Why this is a separate field and not pre-multiplied into
        /// <see cref="Precision"/>.</b> They have different origins and different lifetimes:
        /// <see cref="Precision"/> is a per-<i>weapon</i> data value in pixels (imported
        /// <c>@prec * 40</c>), while this is a per-<i>shot</i> property of the attacker that changes
        /// with their locomotion state, several times a second. Keeping them apart lets a test vary
        /// one without disturbing the other, and keeps the debug readout able to show the data value
        /// the weapon actually has.</para>
        ///
        /// <para><b>1 is the identity.</b> A null or absent source, an enemy, or a melee swing all
        /// leave this at 1, so the composed precision equals the weapon's own — which is exactly the
        /// oracle's state when <c>precMult</c> has never been touched (<c>Unit.as:326</c> declares
        /// <c>precMult = 1</c>).</para>
        /// </summary>
        public readonly float PrecisionMultiplier;

        /// <summary>
        /// True when this shot is a melee swing — AS3 <c>Bullet.tipBullet == 1</c>, which only
        /// <c>WClub.shoot()</c> sets (<c>WClub.as:150</c>). It switches the evasion test from
        /// <i>accuracy vs dexterity</i> to the <i>dodge</i> probability, and makes the travel distance
        /// irrelevant.
        /// </summary>
        /// <remarks>
        /// <b>Not a synonym for "unarmed".</b> <c>WPunch</c> does not set <c>tipBullet</c>, so an
        /// unarmed attack is a <c>tipBullet == 0</c> shot that happens to carry no precision — it
        /// resolves through the ranged branch and always hits, which is the oracle's behaviour.
        /// </remarks>
        public readonly bool IsMelee;

        /// <summary>
        /// The round this shot is firing, or <c>null</c> when the ammo id could not be resolved — AS3
        /// <c>Weapon.setAmmo</c>'s <c>param2</c> XML node (<c>Weapon.as:1746-1809</c>).
        ///
        /// <para><b>One field, not nine, on purpose.</b> AS3 copies the ammo row's nine attributes onto
        /// the weapon as <c>ammoPier</c>/<c>ammoArmor</c>/<c>ammoDamage</c>/<c>ammoProbiv</c>/
        /// <c>ammoOtbros</c>/<c>ammoPrec</c>/<c>ammoHP</c>/<c>ammoFire</c>/<c>ammoMod</c> and reads them
        /// through the shot. Flattening those onto this struct would have added nine positional
        /// parameters to the constructor and nine lines to <see cref="WithScaledDamage"/> — and every
        /// omission there is a silent drop, which is the exact failure that method's comment records
        /// (<c>ownerFaction</c> was lost that way in two controllers). Carrying the row itself means
        /// the next ammo property AS3 grows is one consumer change and no ctor change.</para>
        ///
        /// <para><b>Null means "use the defaults", not "zero damage".</b> AS3 assigns
        /// <c>ammoPier = 0, ammoArmor = 1, ammoDamage = 1, ammoProbiv = 0, ammoOtbros = 1,
        /// ammoPrec = 1, ammoHP = 0, ammoFire = 0, ammoMod = -1</c> <i>before</i> it reads the node, and
        /// returns early when the node is null — so an unresolved round leaves every multiplier at its
        /// identity and simply contributes nothing. Consumers must reproduce that.</para>
        /// </summary>
        public readonly IAmmoStats Ammo;

        public DamageContext(
            EntityId ownerId,
            IWeaponStats weapon,
            float baseDamage,
            float explosionDamage,
            float armorMultiplier,
            float piercing,
            float knockback,
            Vector2 knockbackDir,
            float critChance,
            float critMultiplier,
            DamageType damageType,
            float destroyTiles,
            float penetrationChance,
            string dopEffect,
            float dopDamage,
            float dopChance,
            FactionType ownerFaction = FactionType.Neutral,
            float missChance = 0f,
            float precision = 0f,
            float antiPrecision = 0f,
            bool isMelee = false,
            float critInvis = 0f,
            float desintegr = 0f,
            float precisionMultiplier = 1f,
            IAmmoStats ammo = null,
            float autoExplosionMultiplier = 1f,
            FamilyDamageMultipliers familyDamage = default,
            bool retDam = false)
        {
            OwnerId           = ownerId;
            OwnerFaction      = ownerFaction;
            Weapon            = weapon;
            BaseDamage        = baseDamage;
            ExplosionDamage   = explosionDamage;
            ArmorMultiplier   = armorMultiplier;
            Piercing          = piercing;
            Knockback         = knockback;
            KnockbackDir      = knockbackDir;
            CritChance        = critChance;
            CritMultiplier    = critMultiplier;
            DamageType        = damageType;
            DestroyTiles      = destroyTiles;
            PenetrationChance = penetrationChance;
            DopEffect         = dopEffect;
            DopDamage         = dopDamage;
            DopChance         = dopChance;
            MissChance        = missChance;
            Precision         = precision;
            AntiPrecision     = antiPrecision;
            IsMelee           = isMelee;
            CritInvis         = critInvis;
            Desintegr         = desintegr;
            PrecisionMultiplier = precisionMultiplier;
            AutoExplosionMultiplier = autoExplosionMultiplier;
            FamilyDamage = familyDamage;
            RetDam            = retDam;
            Ammo              = ammo;
        }

        /// <summary>
        /// This context with its damage and knockback scaled, every other field carried over.
        ///
        /// <para><b>Why this exists.</b> Two controllers — melee and unarmed — used to rebuild the
        /// context with a 16-argument positional <c>new DamageContext(...)</c> copy just to multiply
        /// two numbers. That is a silent-drop trap: <c>MeleeWeaponController</c> and
        /// <c>UnarmedWeaponController</c> had <i>already</i> lost <c>ownerFaction</c> that way (it was
        /// never passed, so every melee hit carried <see cref="FactionType.Neutral"/>), and adding any
        /// field to this struct would have lost it in both places without a compile error. Scaling
        /// through one method means the next field added is carried automatically.</para>
        /// </summary>
        /// <param name="damageScale">Multiplier on <see cref="BaseDamage"/>. 1 = unchanged.</param>
        /// <param name="knockbackScale">Multiplier on <see cref="Knockback"/>. 1 = unchanged.</param>
        /// <param name="knockbackDir">Direction to stamp, or null to keep the original.</param>
        public DamageContext WithScaledDamage(float damageScale, float knockbackScale, Vector2? knockbackDir = null)
        {
            return new DamageContext(
                ownerId:           OwnerId,
                weapon:            Weapon,
                baseDamage:        BaseDamage * damageScale,
                explosionDamage:   ExplosionDamage,
                armorMultiplier:   ArmorMultiplier,
                piercing:          Piercing,
                knockback:         Knockback * knockbackScale,
                knockbackDir:      knockbackDir ?? KnockbackDir,
                critChance:        CritChance,
                critMultiplier:    CritMultiplier,
                damageType:        DamageType,
                destroyTiles:      DestroyTiles,
                penetrationChance: PenetrationChance,
                dopEffect:         DopEffect,
                dopDamage:         DopDamage,
                dopChance:         DopChance,
                ownerFaction:      OwnerFaction,
                missChance:        MissChance,
                precision:         Precision,
                antiPrecision:     AntiPrecision,
                isMelee:           IsMelee,
                critInvis:         CritInvis,
                desintegr:         Desintegr,
                precisionMultiplier: PrecisionMultiplier,
                // Carried through every copy: it is the shooter's own explosion self-damage
                // scale, so losing it in a With* would silently restore full self-damage.
                autoExplosionMultiplier: AutoExplosionMultiplier,
                familyDamage: FamilyDamage,
                retDam:            RetDam,
                ammo:              Ammo);
        }

        /// <summary>
        /// This context with its <see cref="OwnerId"/> replaced, every other field carried over.
        /// Used by <c>ProjectileSpawner</c> to stamp the firing unit's <see cref="EntityId"/> when a
        /// weapon controller built the context without one, so <c>SimProjectileState.LauncherHash</c>
        /// attributes the shot to the shooter on remote peers.
        /// </summary>
        public DamageContext WithOwner(EntityId ownerId)
        {
            return new DamageContext(
                ownerId:           ownerId,
                weapon:            Weapon,
                baseDamage:        BaseDamage,
                explosionDamage:   ExplosionDamage,
                armorMultiplier:   ArmorMultiplier,
                piercing:          Piercing,
                knockback:         Knockback,
                knockbackDir:      KnockbackDir,
                critChance:        CritChance,
                critMultiplier:    CritMultiplier,
                damageType:        DamageType,
                destroyTiles:      DestroyTiles,
                penetrationChance: PenetrationChance,
                dopEffect:         DopEffect,
                dopDamage:         DopDamage,
                dopChance:         DopChance,
                ownerFaction:      OwnerFaction,
                missChance:        MissChance,
                precision:         Precision,
                antiPrecision:     AntiPrecision,
                isMelee:           IsMelee,
                critInvis:         CritInvis,
                desintegr:         Desintegr,
                precisionMultiplier: PrecisionMultiplier,
                // Carried through every copy: it is the shooter's own explosion self-damage
                // scale, so losing it in a With* would silently restore full self-damage.
                autoExplosionMultiplier: AutoExplosionMultiplier,
                familyDamage: FamilyDamage,
                retDam:            RetDam,
                ammo:              Ammo);
        }

        /// <summary>
        /// This context with its <see cref="OwnerFaction"/> replaced, every other field carried over.
        ///
        /// <para><b>Why a context needs a faction with no owner.</b> <see cref="Contact"/> and
        /// <see cref="Blast"/> are the two factories for a hit that has no firing unit behind it, and
        /// both leave the faction at <see cref="FactionType.Neutral"/>. That is right for a crate
        /// impact, but not for a <b>room-placed mine</b>: <c>Mine.as:180</c> writes
        /// <c>fraction = F_RAIDER</c>, and the mine's own proximity filter refuses a candidate whose
        /// faction equals its own (<c>Mine.as:315</c>). A neutral-faction mine would therefore trigger
        /// on the raiders that placed it and spare the player — the exact inverse of the oracle.</para>
        /// </summary>
        public DamageContext WithOwnerFaction(FactionType ownerFaction)
        {
            return new DamageContext(
                ownerId:           OwnerId,
                weapon:            Weapon,
                baseDamage:        BaseDamage,
                explosionDamage:   ExplosionDamage,
                armorMultiplier:   ArmorMultiplier,
                piercing:          Piercing,
                knockback:         Knockback,
                knockbackDir:      KnockbackDir,
                critChance:        CritChance,
                critMultiplier:    CritMultiplier,
                damageType:        DamageType,
                destroyTiles:      DestroyTiles,
                penetrationChance: PenetrationChance,
                dopEffect:         DopEffect,
                dopDamage:         DopDamage,
                dopChance:         DopChance,
                ownerFaction:      ownerFaction,
                missChance:        MissChance,
                precision:         Precision,
                antiPrecision:     AntiPrecision,
                isMelee:           IsMelee,
                critInvis:         CritInvis,
                desintegr:         Desintegr,
                precisionMultiplier: PrecisionMultiplier,
                // Carried through every copy: it is the shooter's own explosion self-damage
                // scale, so losing it in a With* would silently restore full self-damage.
                autoExplosionMultiplier: AutoExplosionMultiplier,
                familyDamage: FamilyDamage,
                retDam:            RetDam,
                ammo:              Ammo);
        }

        /// <summary>
        /// This context with its <b>explosion</b> damage scaled, every other field carried over —
        /// AS3 <c>WThrow.as:171</c> <c>_loc5_.damage1 *= World.w.pers.sapper</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>A sibling of <see cref="WithScaledDamage"/> rather than a call to it</b>, because
        /// that one scales <see cref="BaseDamage"/> — the direct hit — and <c>sapper</c> is a mine's
        /// <i>blast</i> figure (<c>&lt;char damexpl&gt;</c>, i.e. <see cref="ExplosionDamage"/>). Using
        /// the direct-hit method would have left a mine's damage untouched and looked like the perk was
        /// dead.</para>
        /// </remarks>
        public DamageContext WithScaledExplosionDamage(float scale)
        {
            return new DamageContext(
                ownerId:           OwnerId,
                weapon:            Weapon,
                baseDamage:        BaseDamage,
                explosionDamage:   ExplosionDamage * scale,
                armorMultiplier:   ArmorMultiplier,
                piercing:          Piercing,
                knockback:         Knockback,
                knockbackDir:      KnockbackDir,
                critChance:        CritChance,
                critMultiplier:    CritMultiplier,
                damageType:        DamageType,
                destroyTiles:      DestroyTiles,
                penetrationChance: PenetrationChance,
                dopEffect:         DopEffect,
                dopDamage:         DopDamage,
                dopChance:         DopChance,
                ownerFaction:      OwnerFaction,
                missChance:        MissChance,
                precision:         Precision,
                antiPrecision:     AntiPrecision,
                isMelee:           IsMelee,
                critInvis:         CritInvis,
                desintegr:         Desintegr,
                precisionMultiplier: PrecisionMultiplier,
                ammo:              Ammo,
                autoExplosionMultiplier: AutoExplosionMultiplier,
                familyDamage: FamilyDamage,
                retDam:            RetDam);
        }

        /// <summary>
        /// This context with the shooter's own-explosion self-damage scale stamped, every other field
        /// carried over.
        ///
        /// <para><b>Why this exists.</b> AS3 reads <c>World.w.pers.autoExpl</c> at the moment of
        /// detonation, so the value belongs to whoever fired. <see cref="FromWeapon"/> runs in
        /// <c>PFE.Sim</c>, which cannot see a <c>CharacterStats</c> — the player's stat block lives in
        /// <c>PFE.View</c> and the dependency points the other way. <c>ProjectileSpawner</c> is the
        /// first place that holds <i>both</i> the shot and the firing unit, so it stamps this in the
        /// same method that stamps <see cref="OwnerId"/>. A positional re-construction would be the
        /// same silent-drop trap <see cref="WithScaledDamage"/> documents.</para>
        /// </summary>
        /// <param name="autoExplosionMultiplier">
        /// AS3 <c>Pers.autoExpl</c>. <c>1</c> for a shooter with no <c>Pers</c> — every NPC, and the
        /// player before the <c>friendly</c> perk.
        /// </param>
        public DamageContext WithAutoExplosionMultiplier(float autoExplosionMultiplier)
        {
            if (autoExplosionMultiplier == AutoExplosionMultiplier) return this;
            return new DamageContext(
                ownerId:           OwnerId,
                weapon:            Weapon,
                baseDamage:        BaseDamage,
                explosionDamage:   ExplosionDamage,
                armorMultiplier:   ArmorMultiplier,
                piercing:          Piercing,
                knockback:         Knockback,
                knockbackDir:      KnockbackDir,
                critChance:        CritChance,
                critMultiplier:    CritMultiplier,
                damageType:        DamageType,
                destroyTiles:      DestroyTiles,
                penetrationChance: PenetrationChance,
                dopEffect:         DopEffect,
                dopDamage:         DopDamage,
                dopChance:         DopChance,
                ownerFaction:      OwnerFaction,
                missChance:        MissChance,
                precision:         Precision,
                antiPrecision:     AntiPrecision,
                isMelee:           IsMelee,
                critInvis:         CritInvis,
                desintegr:         Desintegr,
                precisionMultiplier: PrecisionMultiplier,
                ammo:              Ammo,
                autoExplosionMultiplier: autoExplosionMultiplier,
                familyDamage: FamilyDamage,
                retDam:            RetDam);
        }

        /// <summary>
        /// This context with its tile-destroying power replaced, every other field carried over.
        ///
        /// <para><b>Why this exists.</b> AS3 sets <c>b.destroy</c> from a different source per weapon
        /// family: the weapon's own <c>@destroy</c> through <c>setBullet</c> (<c>Weapon.as:1674</c>),
        /// and — for the kick half of the unarmed family — the <i>owner's</i> <c>Pers.kickDestroy</c>
        /// (<c>WKick.as:69</c>). <see cref="FromWeapon"/> can only see the first, so the second has to
        /// be stamped on afterwards. A positional re-construction to do it would be the same
        /// silent-drop trap <see cref="WithScaledDamage"/> documents.</para>
        /// </summary>
        public DamageContext WithDestroyTiles(float destroyTiles)
        {
            return new DamageContext(
                ownerId:           OwnerId,
                weapon:            Weapon,
                baseDamage:        BaseDamage,
                explosionDamage:   ExplosionDamage,
                armorMultiplier:   ArmorMultiplier,
                piercing:          Piercing,
                knockback:         Knockback,
                knockbackDir:      KnockbackDir,
                critChance:        CritChance,
                critMultiplier:    CritMultiplier,
                damageType:        DamageType,
                destroyTiles:      destroyTiles,
                penetrationChance: PenetrationChance,
                dopEffect:         DopEffect,
                dopDamage:         DopDamage,
                dopChance:         DopChance,
                ownerFaction:      OwnerFaction,
                missChance:        MissChance,
                precision:         Precision,
                antiPrecision:     AntiPrecision,
                isMelee:           IsMelee,
                critInvis:         CritInvis,
                desintegr:         Desintegr,
                precisionMultiplier: PrecisionMultiplier,
                // Carried through every copy: it is the shooter's own explosion self-damage
                // scale, so losing it in a With* would silently restore full self-damage.
                autoExplosionMultiplier: AutoExplosionMultiplier,
                familyDamage: FamilyDamage,
                retDam:            RetDam,
                ammo:              Ammo);
        }

        /// <summary>
        /// This context with its <see cref="DopEffect"/> / <see cref="DopChance"/> /
        /// <see cref="DopDamage"/> replaced, every other field carried over.
        ///
        /// <para><b>Why this exists.</b> AS3 <c>WKick.actions()</c> stamps the stun proc on the bullet
        /// at fire time (<c>WKick.as:52-56, 70</c>): <c>dopEffect = 'stun'</c>, <c>dopCh = punchDamMult
        /// - 1</c>, <c>dopDamage = 30</c> (punch) or <c>60</c> (kick). <see cref="FromWeapon"/> can only
        /// read the weapon row's own <c>&lt;dop&gt;</c> node — the punch row authors none — so the
        /// unarmed controller has to stamp these three afterwards. Rebuilding the struct positionally
        /// would be the same silent-drop trap <see cref="WithScaledDamage"/> documents.</para>
        /// </summary>
        public DamageContext WithDop(string dopEffect, float dopChance, float dopDamage)
        {
            return new DamageContext(
                ownerId:           OwnerId,
                weapon:            Weapon,
                baseDamage:        BaseDamage,
                explosionDamage:   ExplosionDamage,
                armorMultiplier:   ArmorMultiplier,
                piercing:          Piercing,
                knockback:         Knockback,
                knockbackDir:      KnockbackDir,
                critChance:        CritChance,
                critMultiplier:    CritMultiplier,
                damageType:        DamageType,
                destroyTiles:      DestroyTiles,
                penetrationChance: PenetrationChance,
                dopEffect:         dopEffect,
                dopDamage:         dopDamage,
                dopChance:         dopChance,
                ownerFaction:      OwnerFaction,
                missChance:        MissChance,
                precision:         Precision,
                antiPrecision:     AntiPrecision,
                isMelee:           IsMelee,
                critInvis:         CritInvis,
                desintegr:         Desintegr,
                precisionMultiplier: PrecisionMultiplier,
                autoExplosionMultiplier: AutoExplosionMultiplier,
                familyDamage:      FamilyDamage,
                retDam:            RetDam,
                ammo:              Ammo);
        }

        /// <summary>
        /// This context with its <see cref="RetDam"/> flag replaced, every other field carried over.
        ///
        /// <para><b>Why this exists.</b> AS3 <c>WKick.as:39</c> and <c>WPunch.as:63</c> set
        /// <c>b.retDam = true</c> — the hoof strikes and the scorpion punch ask a <c>retDamage</c> target
        /// to hit back (<c>Unit.as:4081-4084</c>). That is a per-shot stamp, not a row property, so it is
        /// carried on the context rather than in the weapon definition.</para>
        /// </summary>
        public DamageContext WithRetDam(bool retDam = true)
        {
            if (retDam == RetDam) return this;
            return new DamageContext(
                ownerId:           OwnerId,
                weapon:            Weapon,
                baseDamage:        BaseDamage,
                explosionDamage:   ExplosionDamage,
                armorMultiplier:   ArmorMultiplier,
                piercing:          Piercing,
                knockback:         Knockback,
                knockbackDir:      KnockbackDir,
                critChance:        CritChance,
                critMultiplier:    CritMultiplier,
                damageType:        DamageType,
                destroyTiles:      DestroyTiles,
                penetrationChance: PenetrationChance,
                dopEffect:         DopEffect,
                dopDamage:         DopDamage,
                dopChance:         DopChance,
                ownerFaction:      OwnerFaction,
                missChance:        MissChance,
                precision:         Precision,
                antiPrecision:     AntiPrecision,
                isMelee:           IsMelee,
                critInvis:         CritInvis,
                desintegr:         Desintegr,
                precisionMultiplier: PrecisionMultiplier,
                autoExplosionMultiplier: AutoExplosionMultiplier,
                familyDamage:      FamilyDamage,
                retDam:            retDam,
                ammo:              Ammo);
        }

        /// <summary>
        /// AS3's <c>Unit.damage(amount, type)</c> reached with <b>no bullet</b> — the shape a prop
        /// impact uses (<c>Unit.udarBox</c>, <c>fe/unit/Unit.as:4237</c>) and a floor trap will
        /// (<c>Trap.as:188</c>).
        /// </summary>        /// <remarks>
        /// <para><b>Why this is a separate factory and not <c>FromWeapon(null, …)</c>.</b> AS3's
        /// <c>damage()</c> takes the bullet as an optional third argument and every bullet-derived
        /// term is inside <c>if(param3)</c> (<c>:3638-3642</c> for <c>armorMult</c>/<c>pier</c>,
        /// <c>:3652-3658</c> for crit). A prop impact passes none, so the hit has <b>no</b> crit, no
        /// piercing, no armour multiplier, no knockback and no penetration budget — not "zero-valued"
        /// versions of them, but absent. Writing those as zeros here is how they are expressed.</para>
        ///
        /// <para><b>What still applies, and must.</b> Vulnerability, the target's <c>skin</c> and its
        /// armour pool — all three are inside the part of <c>damage()</c> that runs regardless of
        /// <c>param3</c> (<c>:3527-3530</c>, <c>:3611-3637</c>). That is exactly why a prop impact
        /// cannot simply call <c>IDamageable.TakeDamage</c>, which is a raw HP subtraction.</para>
        ///
        /// <para><c>IsMelee</c> is <c>false</c>: <c>udarBox</c> is not <c>udarUnit</c>, and the flag is
        /// read only by <see cref="HitAvoidance"/> — a path a contact hit does not take.</para>
        /// </remarks>
        public static DamageContext Contact(float damage, DamageType damageType)
        {
            return new DamageContext(
                ownerId:           EntityId.Empty,
                weapon:            null,
                baseDamage:        damage,
                explosionDamage:   0f,
                armorMultiplier:   1f,
                piercing:          0f,
                knockback:         0f,
                knockbackDir:      Vector2.zero,
                critChance:        0f,
                critMultiplier:    1f,
                damageType:        damageType,
                destroyTiles:      0f,
                penetrationChance: 0f,
                dopEffect:         null,
                dopDamage:         0f,
                dopChance:         0f);
        }

        /// <summary>
        /// A blast with <b>no weapon and no bullet</b> behind it — the shape AS3 reaches through
        /// <c>Bullet.iExpl(damage, destroy, radius)</c> (<c>weapon/Bullet.as:694-703</c>), which a
        /// satchel charge and a mine both call.
        /// </summary>
        /// <remarks>
        /// <para><b>Why this cannot be <see cref="Contact"/>.</b> The explosion path reads
        /// <see cref="ExplosionDamage"/>, not <see cref="BaseDamage"/>
        /// (<c>DamageSystem</c>'s <c>isExplosion ? ExplosionDamageFor : ctx.BaseDamage</c>), and
        /// <see cref="Contact"/> leaves <c>explosionDamage</c> at <b>0</b> — so a blast built from it
        /// deals <i>nothing at all</i> and reports no error. The two numbers are written from the same
        /// argument here for the same reason <c>ProjectileFactory</c> passes one weapon attribute to
        /// both: the two branches then cannot disagree about the magnitude, only about the reduction.</para>
        ///
        /// <para><b>Every bullet-derived term is absent, not zero-valued</b> — no crit, no piercing, no
        /// armour multiplier, no knockback. AS3's <c>iExpl</c> builds a <c>Bullet</c> with a null weapon
        /// and calls <c>explRun</c>, whose arms never consult them. <c>IsMelee</c> stays false: a blast
        /// is not <c>udarUnit</c>, and hit avoidance is never rolled for it.</para>
        /// </remarks>
        public static DamageContext Blast(float explosionDamage, DamageType damageType,
                                          float destroyTiles = 0f)
        {
            return new DamageContext(
                ownerId:           EntityId.Empty,
                weapon:            null,
                baseDamage:        explosionDamage,
                explosionDamage:   explosionDamage,
                armorMultiplier:   1f,
                piercing:          0f,
                knockback:         0f,
                knockbackDir:      Vector2.zero,
                critChance:        0f,
                critMultiplier:    1f,
                damageType:        damageType,
                destroyTiles:      destroyTiles,
                penetrationChance: 0f,
                dopEffect:         null,
                dopDamage:         0f,
                dopChance:         0f);
        }

        /// <summary>
        /// Convenience factory — builds a context from weapon definition and owner stats,
        /// applying base weapon values without ammo modifiers.
        /// Ammo modifiers are applied by the controller after ammo type is resolved.
        /// </summary>
        /// <param name="ownerFaction">
        /// The firing unit's faction, from <c>WeaponRuntimeState.OwnerFaction</c>. Passed explicitly
        /// rather than resolved from <paramref name="owner"/> because the hit path needs it on every
        /// contact and a <c>GetComponent</c> per hit is not free; the loadout already knows whose
        /// weapon this is at equip time.
        /// </param>
        /// <param name="ownerWeaponSkillLevel">
        /// The firing unit's <b>tier</b> in this weapon's category — AS3
        /// <c>Pers.getWeapLevel(skill)</c> (<c>Pers.as:1073-1104</c>), read off the shooter through
        /// <c>IWeaponStatSource.OwnerWeaponSkillLevel</c>. It feeds <b>two</b> terms, both from the
        /// same <c>gap = weaponLevel - tier</c>: <see cref="MissChance"/> (the under-skilled penalty,
        /// <see cref="HitAvoidance.SkillConfidence"/>) and the over-qualification damage bonus
        /// <see cref="HitAvoidance.SkillPlusDamage"/>. Pass
        /// <see cref="HitAvoidance.UnknownOwnerSkillLevel"/> when the shooter has no stats (an enemy
        /// built without a <c>Pers</c>), which leaves the miss chance at 0 and the bonus at 1.
        /// </param>
        /// <param name="weaponSkillMultiplier">
        /// AS3 <c>_loc1_</c> in <c>Weapon.shoot</c> (<c>Weapon.as:1451-1459</c>) — the weapon-skill
        /// multiplier <c>Pers.weaponSkills[skill]</c>, taken off the shooter through
        /// <c>IWeaponStatSource.WeaponSkillMultiplier</c>. The base <c>Weapon</c> uses it as a
        /// <b>direct</b> factor on damage (<c>resultDamage(damage, _loc1_)</c>, <c>:1516</c>) and a
        /// <b>halved</b> factor on precision (<c>resultPrec</c>'s <c>(1 + (_loc1_-1)*0.5)</c>,
        /// <c>:1634</c>); both are folded here.
        ///
        /// <para><b>Per-point, not per-tier.</b> The <c>&lt;sk tip='weap'&gt;</c> rows carry
        /// <c>dop='1'</c>, so the value is <c>1 + 0.05 * skillPoints</c> — 1.45 at 9, 2.0 at the 20
        /// cap.</para>
        ///
        /// <para><b>This one is safe to pass from any weapon type.</b> It used to be documented as
        /// "do not pass this from a type whose own <c>resultDamage</c> differs", because only the
        /// base <c>Weapon</c> uses <c>* _loc1_</c> for damage and the halved form for precision —
        /// <c>WThrow</c> applies <c>(1 + (_loc1_-1)*0.5)</c> to damage as well, and
        /// <c>WMagic.resultPrec</c> drops the precision term entirely (<c>WMagic.as:105-108</c>).
        /// That put the burden on every caller to remember its own type, and the magic controller
        /// duly passed 1 — which is how a spell ignored the caster's magic skill. The factory now
        /// applies each class's shape itself off <c>def.weaponType</c> (see the per-class block
        /// below), so pass the real multiplier and let it decide. <c>WThrow</c> remains the one
        /// exception because its damage field is built by its own controller, not here.</para>
        /// </param>
        /// <param name="critInvisChance">
        /// <c>owner.critInvis</c> — the stealth-crit probability, read off the owner at
        /// <c>Weapon.as:1697</c>. 0 when the owner has no stats or no sneak skill, which is AS3's
        /// declaration default and disables the second crit roll entirely.
        /// </param>
        /// <param name="desintegrChance">
        /// <c>Pers.desintegr</c> — the disintegration (overkill) probability, copied through the weapon
        /// at <c>Weapon.as:967-970</c>/<c>:1525-1527</c>. 0 when the perk is not held; AS3's own copy is
        /// gated on the source being positive, so 0 is the faithful "no perk" state.
        /// </param>
        /// <param name="ammo">
        /// The round this shot fires, resolved from the weapon's live ammo id — AS3
        /// <c>Weapon.setAmmo</c>'s <c>param2</c> node. <c>null</c> leaves every ammo term at its
        /// identity, which is AS3's behaviour for an unresolved round. Its five <i>fire-time</i>
        /// attributes (<c>damage</c>/<c>pier</c>/<c>armor</c>/<c>knock</c>/<c>prec</c>) are folded
        /// into the corresponding context fields here; the remaining four ride on
        /// <see cref="DamageContext.Ammo"/> and are applied by the damage path.
        /// </param>
        public static DamageContext FromWeapon(
            IWeaponStats def, FactionType ownerFaction = FactionType.Neutral,
            int ownerWeaponSkillLevel = HitAvoidance.UnknownOwnerSkillLevel,
            float weaponSkillMultiplier = 1f,
            float critInvisChance = 0f,
            float desintegrChance = 0f,
            float precisionMultiplier = 1f,
            IAmmoStats ammo = null,
            float ownerDamageMultiplier = 1f,
            float ownerCritChance = 0f,
            float? ownerCritMultiplier = null,
            IWeaponStatSource ownerStats = null,
            string perkFamily = null,
            float thrownSkillConf = 1f,
            bool retDam = false)
        {
            // ── Ammo fire-time fold (AS3 Weapon.setAmmo, Weapon.as:1746-1809) ───────────────────
            //
            // AS3 copies the round's attributes onto the weapon and the weapon reads them through the
            // shot. Five of them compose with a field this context already carries, so they are folded
            // here — at the one place the shot is built — rather than re-applied by each consumer:
            //
            //   pier  (ammoPier)   is armour-piercing POINTS, and AS3 adds it to the weapon's own:
            //                      `probiv = this.probiv + ammoProbiv` is probiv's analogue, but pier
            //                      reaches the armour term as `pier + ammoPier` (Unit.damage:3644).
            //                      Folded into Piercing as a sum, matching that.
            //   armor (ammoArmor)  is a MULTIPLIER on armour effectiveness (Unit.damage:3636-3640),
            //                      so it composes multiplicatively with the weapon's own value.
            //   knock (ammoOtbros) is a knockback MULTIPLIER (Unit.damage:4092 area), same shape.
            //   prec  (ammoPrec)   reaches the bullet through `setBullet` (`b.precision = precision *
            //                      ammoPrec`, Weapon.as:1675), but Weapon.shoot calls setBullet at
            //                      :1522 and then overwrites b.precision at :1531 with resultPrec —
            //                      so for every resultPrec weapon (guns, melee, magic) the round's
            //                      prec is DISCARDED. Only thrown weapons (WThrow, which calls
            //                      setBullet and never resultPrec) keep `precision * ammoPrec`.
            //   damage (ammoDamage) is a DIRECT multiplier on the shot's damage — AS3
            //                      `b.damage = resultDamage(damage, skill) * this.ammoDamage`
            //                      (Weapon.as:1516; the melee twin is WClub.as:593). It applies to the
            //                      shot's base damage before any vulnerability, armour, spread or crit
            //                      term, which is exactly what BaseDamage is on this context. Folded
            //                      here, in the same place the other three are, so every consumer sees
            //                      the round's damage without having to know a round exists.
            //
            // Defaults match AS3 exactly: pier 0 (additive identity), armor 1, knock 1, prec 1,
            // damage 1.
            float ammoPierce  = ammo != null ? ammo.armorPiercingBonus  : 0;
            float ammoArmor   = ammo != null ? ammo.armorMultiplier     : 1f;
            float ammoKnock   = ammo != null ? ammo.knockbackMultiplier : 1f;
            float ammoPrec    = ammo != null ? ammo.precisionMultiplier : 1f;
            float ammoDamage  = ammo != null ? ammo.damageMultiplier    : 1f;

            // ── Ammo damage-type override (AS3 Weapon.as:1686-1691) ─────────────────────────────
            //
            // `ammoMod` is setAmmo's tenth value — the row's `tipdam` attribute, imported into
            // AmmoDefinition.damageTypeOverride guarded by AmmoDefinition.hasDamageTypeOverride. In
            // AS3 `ammoMod` is -1 for "no override" (its declaration default and the sentinel for
            // "attribute absent"), so consuming it is gated on `ammoMod >= 0`. The port's
            // `damageTypeOverride` is a non-nullable DamageType defaulting to PhysicalBullet, so it
            // cannot represent that sentinel itself; `hasDamageTypeOverride` is the explicit flag
            // that carries the same `ammoMod >= 0` gate. An ammo row without `tipdam` therefore
            // leaves the weapon's own damage type untouched instead of clobbering it to
            // PhysicalBullet.
            //
            //   tipDamage = ammoMod      → the shot's damage TYPE is replaced outright.
            //   ammoMod == 8 (D_EMP)     → destroy and otbros are BOTH zeroed: an EMP round knocks
            //                              nothing and breaks no tiles.
            //
            // Order is load-bearing and is the oracle's: the ==8 zeroing runs AFTER otbros was set
            // from ammoOtbros (Weapon.as:1671), so it overwrites it rather than being overwritten.
            DamageType  shotType    = def.damageType;
            float       shotKnock   = def.knockback * ammoKnock;
            float       shotDestroy = def.destroyTiles;

            if (ammo != null && ammo.hasDamageTypeOverride)
            {
                shotType = ammo.damageTypeOverride;
                if (ammo.damageTypeOverride == DamageType.EMP)
                {
                    shotDestroy = 0f;
                    shotKnock   = 0f;
                }
            }

            // ── Penetration budget (AS3 Weapon.as:1681-1684) ─────────────────────────────────────
            //
            // `probiv` is the round's penetration BUDGET (not the weapon's `@pier`, which is flat
            // armour points folded into Piercing above). AS3 builds it as a sum at fire time —
            // `param1.probiv = this.probiv + this.ammoProbiv; if(param1.probiv > 1) param1.probiv = 1;`
            // — where the weapon's half comes from its `<dop probiv>` node and the ammo's from
            // `<item probiv>`. So it belongs on the shot, folded here exactly like the other terms,
            // and clamped to 1 the way AS3 clamps it.
            //
            // The port already has the field for it — PenetrationChance, named for what a budget buys
            // — which previously carried only `def.penetration` and had no consumer. Folding the
            // round's own probiv in here is what makes the value the projectile actually spends match
            // the oracle; ProjectileSpawner reads it back off this context rather than off the
            // definition, so a debug-swapped round changes the budget too.
            float shotProbiv = Mathf.Clamp01(def.penetration + (ammo != null ? ammo.penetrationBudget : 0f));

            // ── Per-class resultDamage / resultPrec shape ────────────────────────────────────────
            //
            // `Weapon.shoot` calls `resultDamage(damage, _loc1_)` and `resultPrec(owner.precMult,
            // _loc1_)` virtually, and WMagic overrides BOTH (WMagic.as:100-108):
            //
            //   resultDamage(p1, p2) = (p1 + damAdd) * damMult * p2
            //       → no `skillPlusDam`, no `(1 - breaking*0.3)` (magic weapons never wear, so the
            //         breaking term is 0 for them anyway; the skill-plus term is the live one).
            //   resultPrec(p1, p2)   = precision * precMult * p1
            //       → drops the `(1 + (p2-1)*0.5)` halved weapon-skill term the base class applies.
            //
            // The type is on the definition, so the factory applies each class's own shape rather
            // than trusting every caller to remember it. Only `WeaponType.Magic` differs today;
            // WThrow's half-skill damage shape lives in its own controller (it never calls
            // FromWeapon's damage fields — see ThrownWeaponController).
            bool isMagic  = def.weaponType == WeaponType.Magic;
            bool isThrown = def.weaponType == WeaponType.Thrown;
            bool isMelee  = def.weaponType == WeaponType.Melee;
            // WClub (melee), WKick/WPunch (unarmed) and WThrow (thrown) build their bullet through
            // setBullet only — they never call `Weapon.resultPrec`, so `b.precision` stays
            // `precision * ammoPrec` (:1675). Everything else (base Weapon, WMagic via `super.shoot`)
            // reaches :1531, which OVERWRITES that with resultPrec and discards `ammoPrec`.
            bool usesResultPrec = !(isThrown || isMelee || def.IsUnarmed);

            // WThrow inlines its own damage expression instead of calling resultDamage
            // (WThrow.as:185-186):
            //     b.damage = (damage + damAdd) * damMult * (1 + (_loc1_ - 1) * 0.5)
            // so the skill bonus is HALVED rather than applied outright, and neither skillPlusDam nor
            // the `(1 - breaking*0.3)` wear term appears at all. WMagic keeps the FULL factor. The
            // base class keeps the full factor too, which is why only thrown differs here.
            float damageSkillFactor = isThrown
                ? 1f + (weaponSkillMultiplier - 1f) * 0.5f
                : weaponSkillMultiplier;

            float skillPlusDamage = (isMagic || isThrown)
                ? 1f
                : HitAvoidance.SkillPlusDamage(def.weaponLevel, ownerWeaponSkillLevel);
            // WMagic.resultPrec drops the halved term (WMagic.as:105-108). WThrow does not call
            // resultPrec at all — it goes through `setBullet`, which writes
            // `b.precision = precision * ammoPrec` (:1676), i.e. the raw value with neither the skill
            // term NOR the owner's precMult. So a thrown weapon's accuracy is the row's own, and the
            // whole multiplier collapses to the round's `prec`.
            float skillPrecisionFactor = (isMagic || isThrown)
                ? 1f
                : 1f + (weaponSkillMultiplier - 1f) * 0.5f;

            // AS3 `Weapon.resultPrec` (Weapon.as:1634) builds the shot's precision from the WEAPON's
            // `precMult` and the OWNER's `precMult`:
            //   weapon.precMult = Pers.allPrecMult * familyPrec   (setPers, :976/:1006)
            //   owner.precMult  = Pers.allPrecMult * situational   (UnitPlayer.as:1181-1200)
            // The `precisionMultiplier` argument is the owner half (PrecisionMultiplier), and the
            // standing `allPrecMult` appears in BOTH halves — so the product carries `allPrecMult²`,
            // which is the oracle's own composition. `PrecMultCont` is the separate status
            // multiplier (blindness/contusion/drunk/weak) that `resultPrec` folds from `owner`;
            // WMagic.resultPrec omits it (:105-108) and WThrow never calls resultPrec, so it is
            // applied only for the base weapon path.
            float ownerAllPrecMult  = ownerStats != null ? ownerStats.AllPrecMult  : 1f;
            float ownerPrecMultCont = ownerStats != null ? ownerStats.PrecMultCont : 1f;

            // ── The weapon's perk family (Weapon.setPers:999-1041) ──────────────────────────────
            //
            // `opt[node.@perk]` selects ONE of the ten families, and the pass then folds that
            // family's `Pers` fields. Which family a weapon opted into is not on the definition —
            // it is resolved from AllData and stamped onto `WeaponRuntimeState.PerkFamily`, so this
            // factory takes it as a string and asks the owner for the values.
            //
            // The identities are per suffix and they are not interchangeable: 1 for the multipliers,
            // 0 for the addends. That asymmetry is AS3's `hasOwnProperty` gate — an unheld `Dam`
            // leaves damMult alone (1), an unheld `Det` adds nothing (0). A blanket 0 would zero
            // every perk weapon's damage; a blanket 1 would add a phantom point of damage.
            float perkDamageMult    = 1f;
            float perkPrecisionMult = 1f;
            float perkKnockMult     = 1f;
            float perkDamageAdd     = 0f;
            float perkPierceAdd     = 0f;
            float perkCritAdd       = 0f;
            float perkStun          = 0f;
            if (ownerStats != null && !string.IsNullOrEmpty(perkFamily))
            {
                perkDamageMult    = ownerStats.WeaponPerkStat(perkFamily, "Dam",    1f);   // :1008
                perkPrecisionMult = ownerStats.WeaponPerkStat(perkFamily, "Prec",   1f);   // :1004
                perkDamageAdd     = ownerStats.WeaponPerkStat(perkFamily, "Det",    0f);   // :1022
                perkPierceAdd     = ownerStats.WeaponPerkStat(perkFamily, "Pier",   0f);   // :1026
                perkCritAdd       = ownerStats.WeaponPerkStat(perkFamily, "Critch", 0f);   // :1030
                perkKnockMult     = ownerStats.WeaponPerkStat(perkFamily, "Knock",  1f);   // :1034
                perkStun          = ownerStats.WeaponPerkStat(perkFamily, "Stun",   0f);   // :1041
            }

            // AS3:1022/1041 — the `stunning` family sets `dopEffect='stun'`, ADDS to dopDamage and
            // forces `dopCh = 1`. It runs in setPers, i.e. AFTER the row's own <dop> was read, so it
            // overrides the effect and the chance. Applied here because this factory is the one place
            // the three dop fields are composed.
            bool perkForcesStun = perkStun > 0f;
            string shotDopEffect  = perkForcesStun ? "stun" : def.dopEffect;
            float  shotDopDamage  = perkForcesStun ? def.dopDamage + perkStun : def.dopDamage;
            float  shotDopChance  = perkForcesStun ? 1f : def.dopChance;

            // ── Owner crit channel (Weapon.setBullet, Weapon.as:1696-1698) ──────────────────────
            //
            //   b.critCh     = weapon.critCh + owner.critCh + weapon.critchAdd
            //   b.critDamMult = owner.critDamMult + weapon.critDamPlus
            //
            // `critchAdd` is the weapon's perk family stat and is not on IWeaponStats; a null
            // ownerCritMultiplier keeps the definition's own value (the port's stand-in for the
            // Unit default of 2, which every weapon row also authors).
            float critDamPlus = 0f;
            if (ownerFaction == FactionType.Player)
            {
                // Weapon.as:580-590 — the weapon constructor adds it for the player only.
                if (def.damageType == DamageType.PhysicalBullet) critDamPlus = 0.2f;
                else if (def.damageType == DamageType.Plasma)   critDamPlus = -0.2f;
            }
            float shotCritChance = def.critChance + ownerCritChance + perkCritAdd;
            float shotCritMultiplier = (ownerCritMultiplier ?? def.critMultiplier) + critDamPlus;

            // WThrow.as:185-186 inlines its own damage expressions and never applies ammoDamage:
            // `b.damage = (damage + damAdd) * damMult * (1 + (_loc1_-1)*0.5)` and the same shape
            // for `b.damageExpl`, with `skillConf` applied only to the explosion term (:186).
            float thrownAmmoDamage = isThrown ? 1f : ammoDamage;
            float explosionSkillConf = isThrown ? thrownSkillConf : 1f;

            return new DamageContext(
                ownerId:           EntityId.Empty,
                weapon:            def,
                // AS3 Weapon.as:1516 `b.damage = resultDamage(this.damage, _loc1_) * this.ammoDamage`
                // — the weapon-skill multiplier is the `p2` slot of resultDamage (:1629), i.e. a
                // direct factor sitting alongside the ammo's. Folding it here means every consumer of
                // BaseDamage sees the skilled shot without knowing a skill exists.
                //
                // `skillPlusDam` is resultDamage's OTHER skill factor (`:1629` is
                // `(p1 + damAdd) * damMult * p2 * skillPlusDam * (1 - breaking*0.3)`). Same gap,
                // opposite rule: p2 rewards points spent, skillPlusDam rewards a tier ABOVE the
                // weapon's requirement. AS3 caches it on the weapon in setPers (:984-992); the port
                // derives it live off the same two inputs it already has.
                //
                // `ownerDamageMultiplier` is `damMult` from setPers — `pers.allDamMult`
                // (Weapon.as:979), times `pers.gunsDamMult` for skills 2/3/4 (:980-983), times
                // `pers.spellsDamMult` for WMagic (WMagic.as:97). Without it every skill, perk,
                // effect and the Alicorn Armor's x5 was invisible to the shot.
                baseDamage:        (def.baseDamage + perkDamageAdd) * thrownAmmoDamage * damageSkillFactor
                                   * skillPlusDamage * ownerDamageMultiplier * perkDamageMult,
                // AS3 :1520 `b.damageExpl = resultDamage(this.damageExpl, _loc1_)` — the same
                // resultDamage shape as the direct hit, and notably WITHOUT `* ammoDamage`. That
                // includes `damAdd`: `resultDamage` adds it to whatever p1 it is handed, so a
                // `commando` weapon's blast carries the same flat addend its bullet does.
                explosionDamage:   (def.explosionDamage + perkDamageAdd) * damageSkillFactor
                                   * explosionSkillConf * skillPlusDamage * ownerDamageMultiplier * perkDamageMult,
                armorMultiplier:   ammoArmor,
                // AS3 :1672 `param1.pier = this.pier + this.pierAdd + this.ammoPier`.
                piercing:          def.piercing + perkPierceAdd + ammoPierce,
                // AS3 :1671 `param1.otbros = this.otbros * this.otbrosMult * this.ammoOtbros` — the
                // `shot`/`stunning` families' Knock term is a MULTIPLIER on the row's knockback.
                knockback:         shotKnock * perkKnockMult,
                // Deliberately ZERO, not Vector2.right. This factory has the weapon but not the shot, so
                // it cannot know which way a hit will throw — and a placeholder direction would be
                // activated the moment the resolver started applying knockback, shoving every target
                // east no matter where the shot came from. Zero reads as "unstamped", which the resolver
                // turns into no impulse at all: a silently missing knockback is a far better failure than
                // a confidently wrong one. Whoever knows the direction stamps it through
                // WithScaledDamage — the projectile from its launch vector (Weapon.as:1507-1508), the
                // melee controllers from the attacker's facing (WClub.as:152-153).
                knockbackDir:      Vector2.zero,
                critChance:        shotCritChance,
                critMultiplier:    shotCritMultiplier,
                damageType:        shotType,
                destroyTiles:      shotDestroy,
                penetrationChance: shotProbiv,
                // AS3 `Weapon.as:693-697` — `this.dopEffect = param1.@effect; this.dopDamage =
                // param1.@damage;` read off the weapon's own `<dop>` node (the flamer's is
                // `<dop effect='igni' damage='4' ch='0.2'/>`). These three rode as `null/0/1` for as
                // long as the field existed, which made every weapon-borne status effect dead:
                // `OnHitEffectProducers.ApplyWeaponDop` early-returns on an empty effect id, so
                // `igni`/`ice`/`blind`/`acid`/`pink` never fired and nothing looked wrong — a weapon
                // that simply never sets anything on fire is indistinguishable from one that does not
                // have the feature. The ammo's separate `fire` channel (`ammoFireDamage`) is a
                // different attribute and was already wired; this is the weapon's own `<dop>`.
                dopEffect:         shotDopEffect,
                dopDamage:         shotDopDamage,
                dopChance:         shotDopChance,
                ownerFaction:      ownerFaction,
                // `b.miss = 1 - this.skillConf` (Weapon.as:1523), but WMagic overrides the ONLY
                // place skillConf is assigned: `WMagic.attack` hard-codes `skillConf = 1` as its
                // first act (WMagic.as:27), before it even looks at the tier. So a spell's miss
                // chance is 0 whatever the caster's magic tier is — the under-skill penalty that
                // makes a rifle buck at gaps 1 and 2 simply does not exist for magic. WMagic does
                // still call `checkAvail()` (WMagic.as:45-50), so a gap above 2 refuses the shot
                // upstream; there is no middle ground where it fires but misses.
                //
                // This has to be explicit rather than falling out of the default: the magic
                // controller passes the owner's real tier (it needs it for that same gate), so
                // without the gate here a magic weapon with `lvl` 1..2 above the caster's tier
                // would acquire a 20-40% miss the oracle never applies.
                missChance:        isMagic ? 0f : HitAvoidance.MissChance(def.weaponLevel, ownerWeaponSkillLevel),
                precision:         def.precision,
                antiPrecision:     def.antiPrecision,
                // AS3 sets `b.tipBullet = 1` only in WClub.shoot() (WClub.as:150), and
                // Weapon.create() routes tip==1 to WClub — so the weapon type *is* the tipBullet
                // signal. Deriving it here means a new melee weapon cannot forget to set it.
                isMelee:           isMelee,
                // The two attacker-side proc channels, carried on the shot exactly as AS3 carries them
                // on the bullet.
                critInvis:         critInvisChance,
                desintegr:         desintegrChance,
                // AS3's resultPrec folds owner.precMult into the bullet's precision at fire time
                // (Weapon.as:1634, :1531), alongside the weapon's own `precMult` half
                // (`allPrecMult * familyPrec`). The port carries it as a factor so the raw weapon
                // value stays visible; whoever evaluates accuracy composes the two.
                //
                // The weapon skill enters through the same call — `resultPrec(owner.precMult, _loc1_)`
                // (:1531) — but HALVED: `(1 + (_loc1_-1) * 0.5)` (:1634). So a x2.0 skill multiplier
                // (20 points) tightens the spread by x1.5, not x2. WMagic overrides resultPrec and
                // drops that term entirely (WMagic.as:105-108), which is why `skillPrecisionFactor`
                // is 1 for magic. The round's `ammoPrec` never survives here: `setBullet` wrote it
                // before `:1531` overwrote `b.precision` with `resultPrec`.
                precisionMultiplier: usesResultPrec
                                     ? precisionMultiplier * ownerAllPrecMult * skillPrecisionFactor
                                       * perkPrecisionMult * (isMagic ? 1f : ownerPrecMultCont)
                                     : ammoPrec,
                // AS3 `Unit.damage():3539-3559` reads these off the shooter's Pers against the
                // target's `opt` flags. Stamped here alongside the other attacker-side shot procs
                // so the resolver can apply them without a path back to the shooter.
                familyDamage: ownerStats != null
                    ? new FamilyDamageMultipliers(
                        pony:    ownerStats.DamPony,
                        zombie:  ownerStats.DamZombie,
                        robot:   ownerStats.DamRobot,
                        insect:  ownerStats.DamInsect,
                        monster: ownerStats.DamMonster,
                        alicorn: ownerStats.DamAlicorn)
                    : FamilyDamageMultipliers.Identity,
                ammo:              ammo,
                retDam:            retDam
            );
        }
    }
}
