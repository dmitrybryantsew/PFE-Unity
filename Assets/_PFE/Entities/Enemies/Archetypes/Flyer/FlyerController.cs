using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Player;
using PFE.Entities.Pets;
using PFE.Entities.Units;
using PFE.Systems.Campaign;
using PFE.Systems.Interaction;
using PFE.Systems.Inventory;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Pets;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// Controller for the whole flyer family (AS3 <c>fe/unit/UnitBloat.as</c>, <c>UnitBat.as</c>,
    /// <c>UnitPhoenix.as</c> and <c>UnitBloatEmitter.as</c>).
    ///
    /// <para><b>One controller, four bodies — the kind decides.</b> AS3 splits the family into classes;
    /// the port routes every flyer id here and lets <see cref="FlyerBrain.Kind"/> (resolved from the
    /// unit id by <see cref="UnitArchetypeRules.FlyerKindFor"/>) pick the behaviour. The three class
    /// facts the deleted leaf controllers carried live here, each gated on the kind: the bloat's
    /// <c>tr &gt;= 8</c> death split and <c>bulb</c> emit (<see cref="OnDeath"/>), the phoenix's
    /// one-hit death (<see cref="TakeDamage"/>), and the nest's five-children death emit
    /// (<see cref="OnDeath"/>).</para>
    ///
    /// <para><b>What this class deliberately does not own: the flight state.</b> AS3
    /// <c>Unit.isFly</c> — the difference between a flyer that falls and one that hovers — lives on
    /// the brain, which is what reads the target's height and the fall timer; this override only
    /// forwards it.</para>
    /// </summary>
    [RequireComponent(typeof(FlyerBrain))]
    public class FlyerController : EnemyController, IInteractable
    {
        public const string ControllerId = "UnitBloat";
        public const string ControllerAlias = "bloat";

        public new FlyerBrain Brain => _brain as FlyerBrain;

        /// <summary>
        /// AS3 <c>Unit.isFly</c> — <b>true</b> for the drift-spit bloat and the dive bat, which is what
        /// turns gravity off for them.
        ///
        /// <para><b>This is why the whole family fell.</b> <c>EnemyController</c> inherits
        /// <c>UnitController.IsFlying =&gt; false</c> and never overrode it, so both gravity drivers —
        /// <c>UnitController.ApplyGravity</c> and <c>TilePhysicsController.ApplyGravity</c> — took the
        /// walking arm for every bloat and every bloodwing. <c>UnitBloat.as:71</c> and
        /// <c>UnitBat.as:48</c> set <c>isFly = true</c> in their constructors; the port spawned them,
        /// told them to drift, and pulled them straight back down.</para>
        ///
        /// <para><b>The brain answers, not the controller.</b> Same shape as
        /// <c>ArmedShooterController.IsFlying</c>: the state that decides "am I airborne" lives in
        /// the brain, and a second copy on the controller could disagree with it. The phoenix is parked
        /// (<c>UnitPhoenix.as:24</c> sets <c>stay = true</c>, it never sets <c>isFly</c>) and the nest is
        /// <c>fixed='1'</c> (<c>AllData.as:1038</c>), so neither reports flying.</para>
        /// </summary>
        protected override bool IsFlying =>
            FlyerControlMath.IsFlying(IsAlive, Brain != null ? Brain.Kind : FlyerKind.Phoenix);

        /// <summary>
        /// AS3 <c>elast</c> — <c>UnitBat.as:47</c> sets it to <c>0.5</c>, and nothing else in the
        /// family does: <c>UnitBloat</c> keeps the base <c>0</c>, and <c>Unit.as:4371</c> zeroes it
        /// on death, so a corpse stops bouncing. The physics drivers read this through
        /// <see cref="UnitController.WallElasticityValue"/> and reflect a wall hit by it
        /// (<c>Unit.as:2069-2080</c>); a zero elasticity is the dead stop every other unit gets.
        /// </summary>
        protected override float WallElasticity =>
            IsAlive && Brain != null && Brain.Kind == FlyerKind.Bat ? 0.5f : 0f;

        bool _flyerHeroApplied;

        protected override void ApplyHeroTier()
        {
            base.ApplyHeroTier();

            if (_flyerHeroApplied || !CanBePromoted)
            {
                return;
            }

            int tier = HeroTier;
            if (tier <= 0)
            {
                return;
            }

            _flyerHeroApplied = true;

            FlyerBrain brain = Brain;
            if (brain != null && brain.Kind == FlyerKind.Bat && tier == 1)
            {
                brain.ApplyBatHeroTierOne();
                ApplyVisualScale(FlyerControlMath.BatHeroVisualScale);
            }

            Vector3 tint = FlyerControlMath.HeroTintMultiplier(tier);
            ApplyVisualTint(new Color(tint.x, tint.y, tint.z, 1f));
        }

        // ── UnitBloat death facts (the deleted BloatController) ───────────────────────────────────

        /// <summary>
        /// AS3 <c>UnitBloat.tr</c> — read back off the unit's own id (<c>bloat5</c> → <c>5</c>), because
        /// <see cref="PFE.Systems.Map.UnitVariantResolver"/> has already committed to the variant at
        /// spawn time. <c>tr &gt;= 8</c> is what arms the death split (<c>UnitBloat.as:169-175</c>).
        /// </summary>
        [SerializeField] private int _variant = 1;

        /// <summary>
        /// AS3 <c>UnitBloat.isEmit</c> — the <c>&lt;un bulb='1'&gt;</c> flag (<c>UnitBloat.as:104-107</c>,
        /// authored on <c>bloat3</c>). The importer does not read <c>&lt;un&gt;</c> sub-attributes, so no
        /// imported asset carries it; it stays a serialized/assignable flag with the gap named, rather
        /// than replaced by a second unreachable derivation.
        /// </summary>
        [SerializeField] private bool _isEmit;

        /// <summary>
        /// The bloat's imported ranged weapon (<c>bloat</c>, <c>ship</c>, <c>pinkbloat</c>,
        /// <c>zombivenom</c>, <c>zombiacid</c>). Null for the weaponless rows (<c>bloat0/3/4/6/7</c>)
        /// and for every non-bloat flyer.
        /// </summary>
        EnemyWeaponMount _bloatMount;

        /// <summary>Whether this bloat carries an armed ranged weapon.</summary>
        public bool HasRangedWeapon => _bloatMount != null && _bloatMount.IsArmed;

        /// <summary>The mounted weapon, exposed for fixtures and the F3 panel.</summary>
        public EnemyWeaponMount BloatWeaponMount => _bloatMount;

        /// <summary>
        /// What the F3 panel and the fixtures read — the count of death children, or <c>0</c> while the
        /// unit lives. Two for the split pair and, since the emit pair is also two, for a <c>bulb</c>
        /// bloat at hero tier 0; a hero-tier emit really spawns four (<see cref="OnDeath"/>), which this
        /// report under-counts by design — its only readers want "did it spawn any".
        /// </summary>
        public int SplitCount { get; private set; }

        /// <summary>The bloat variant (<c>tr</c>) — assignable because the fixture drives it directly.</summary>
        public int Variant { get => _variant; set => _variant = value; }

        /// <summary>The <c>bulb</c> emit flag — assignable for the same reason as <see cref="Variant"/>.</summary>
        public bool IsEmit { get => _isEmit; set => _isEmit = value; }

        /// <summary>AS3's constructor reading the placement — for this family, the id IS the placement.</summary>
        public override void Initialize(UnitDefinition definition, UnitStats stats)
        {
            base.Initialize(definition, stats);

            string unitId = definition != null ? definition.id : null;
            _variant = ParseTrailingNumber(unitId, _variant);
            if (definition != null && definition.hasLightBulb)
            {
                _isEmit = true;
            }

            EnsureBloatWeapon();
        }

        /// <summary>
        /// Mount the row's first weapon for a bloat, once. Mirrors <c>BeastController.EnsureSpitWeapon</c>:
        /// index 0 is the row's authored weapon (<c>bloat1</c> <c>bloat</c>, <c>bloat2</c> <c>ship</c>,
        /// <c>bloat5</c> <c>pinkbloat</c>, <c>bloat8</c> <c>bloat</c>, <c>bloat9</c> <c>zombivenom</c>,
        /// <c>bloat10</c> <c>zombiacid</c>). Weaponless rows return without a mount.
        /// </summary>
        protected void EnsureBloatWeapon()
        {
            if (_bloatMount != null) return;
            if (Brain == null || Brain.Kind != FlyerKind.Bloat) return;
            if (Stats == null || !HasWeaponServices) return;

            UnitDefinition def = Definition;
            if (def == null || def.weapons == null || def.weapons.Length == 0) return;

            string weaponId = def.weapons[0].weaponId;
            if (string.IsNullOrEmpty(weaponId)) return;

            _bloatMount = EquipWeapon(weaponId);
        }

        protected override void OnWeaponServicesReady()
        {
            base.OnWeaponServicesReady();
            EnsureBloatWeapon();
        }

        /// <summary>
        /// AS3 <c>currentWeapon.attack()</c> in the bloat's <c>aiState == 1</c> arm
        /// (<c>UnitBloat.as:299-305</c>). Fires the imported real weapon — rapid cadence, projectile
        /// speed, deviation, explosion, poison/acid DoT, knockback, muzzle VFX and report all come from
        /// the weapon row. Returns false when no weapon is mounted.
        /// </summary>
        public bool TryFireBloatWeapon(UnitController target)
        {
            if (target == null) return false;

            EnsureBloatWeapon();
            EnemyWeaponMount mount = _bloatMount;
            if (mount == null || !mount.IsArmed) return false;

            mount.SetAimTarget(EnemySensors.GetUnitAimWorld(target));
            mount.FireOnce();
            return true;
        }

        /// <summary>
        /// AS3 <c>UnitBloatEmitter.setVisPos()</c> (<c>UnitBloatEmitter.as:36-40</c>) writes only
        /// <c>vis.x/y</c> and never mirrors by <c>storona</c>: nests are not flipped by placement
        /// <c>turn</c> or the absent-turn coin flip.
        /// </summary>
        protected override void ApplyFacingToTransform()
        {
            bool emitter = Brain != null && Brain.Kind == FlyerKind.Emitter;
            if (!emitter && Definition != null)
            {
                emitter = UnitArchetypeRules.FlyerKindFor(Definition.id) == FlyerKind.Emitter;
            }

            if (emitter) return;
            base.ApplyFacingToTransform();
        }

        /// <summary>AS3 <c>UnitBloat.otbros</c> (<c>:145-152</c>) — a real knockback releases <c>gryz</c>.</summary>
        public override void ApplyKnockback(Vector2 impulse)
        {
            base.ApplyKnockback(impulse);
            if (impulse.sqrMagnitude > 0f)
            {
                Brain?.NotifyKnockback();
            }
        }

        /// <summary><c>Unit.setNull(true)</c> on the script's <c>activate</c> verb.</summary>
        public override bool Command(string verb, string value)
        {
            if (!string.IsNullOrEmpty(verb)
                && string.Equals(verb.Trim(), "tame", System.StringComparison.OrdinalIgnoreCase))
            {
                if (!IsPhoenix)
                {
                    return false;
                }

                Vector3 position = transform.position;
                KillPhoenix();

                PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
                PetCompanion pets = player != null ? player.Pets : null;
                if (pets != null)
                {
                    pets.CallPetAt(PetKind.Phoenix, position);
                }

                return true;
            }

            bool handled = base.Command(verb, value);
            if (handled && !string.IsNullOrEmpty(verb)
                && string.Equals(verb.Trim(), "activate", System.StringComparison.OrdinalIgnoreCase))
            {
                Brain?.ResetOnSetNull(true);
            }

            return handled;
        }

        /// <summary>The trailing digits of a unit id — <c>bloat5</c> → <c>5</c>, <c>bloat</c> →
        /// <paramref name="fallback"/>.</summary>
        static int ParseTrailingNumber(string unitId, int fallback)
        {
            if (string.IsNullOrEmpty(unitId)) return fallback;

            int start = unitId.Length;
            while (start > 0 && unitId[start - 1] >= '0' && unitId[start - 1] <= '9') start--;
            if (start == unitId.Length) return fallback;

            return int.TryParse(unitId.Substring(start), out int parsed) ? parsed : fallback;
        }

        // ── UnitPhoenix one-hit death (the deleted PhoenixController) ─────────────────────────────

        /// <summary>Only the parked phoenix dies to a single hit (<c>UnitPhoenix</c> — the AS3 class
        /// kills itself in <c>damage()</c>); the gate keeps every other flyer on the ordinary ladder.</summary>
        bool IsPhoenix => Brain != null && Brain.Kind == FlyerKind.Phoenix;

        /// <summary>AS3 <c>UnitPhoenix.die()</c> — <c>expl(); exterminate();</c>, no lingering body.</summary>
        protected override bool ExterminatesImmediatelyOnDeath => IsPhoenix;

        /// <summary>
        /// AS3 <c>UnitPhoenix.die()</c> / <c>command("tame")</c> — kill the wild bird outright with no
        /// dissolve preset, regardless of its current health.
        /// </summary>
        public void KillPhoenix()
        {
            if (!IsPhoenix || !IsAlive || _unitStats == null)
            {
                return;
            }

            _unitStats.Damage(_unitStats.CurrentHp.Value);
            SetLastDamageType(DamageType.PhysicalBullet);
            RaiseDeath();
        }

        public override void TakeDamage(float damage)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            if (IsReplicatedMirror) return;

            // `IsAlive` in the condition, not just `damage > 0`: the phoenix's one-shot kill is the
            // LIVING behaviour. A hit on its corpse has to fall through to the base class, or the
            // body would be immune to damage forever (this arm calls RaiseDeath instead of
            // applying damage, and RaiseDeath is latched once per death).
            if (damage > 0f && IsAlive && IsPhoenix)
            {
                if (_unitStats == null)
                {
                    Debug.LogWarning($"[{GetType().Name}] TakeDamage called but no UnitStats assigned!");
                    return;
                }

                _unitStats.Damage(_unitStats.CurrentHp.Value);
                SetLastDamageType(IncomingDamageType);
                RaiseDeath();
                return;
            }
            base.TakeDamage(damage);
        }

        public override bool ApplyDamage(in PFE.Systems.Combat.DamageOutcome outcome)
        {
            HostWriteGuard.Check(SimAuthority.Authoritative);
            if (IsReplicatedMirror) return false;

            if (outcome.HpDamage > 0f && IsAlive && IsPhoenix)
            {
                if (_unitStats == null)
                {
                    Debug.LogWarning($"[{GetType().Name}] ApplyDamage called but no UnitStats assigned!");
                    return false;
                }

                _unitStats.Damage(_unitStats.CurrentHp.Value);
                SetLastDamageType(outcome.DamageType);
                RaiseDeath();
                return false;
            }
            return base.ApplyDamage(outcome);
        }

        // ── The family's two death arms (UnitBloat.dropLoot / UnitBloatEmitter.dropLoot) ──────────

        /// <summary>
        /// <c>UnitBloat.dropLoot()</c> (<c>UnitBloat.as:165-186</c>) — the <c>tr &gt;= 8</c> split and
        /// the <c>bulb</c> emit — and <c>UnitBloatEmitter.dropLoot()</c> (<c>:100-109</c>) — five
        /// children on the nest's death. Both are gated on the kind, and a flyer with no room (a bare
        /// fixture) spawns nothing, which is the same answer <c>SecurityRuntime</c> gives for a
        /// reinforcement in a room with no spawner.
        /// </summary>
        protected override void OnDeath()
        {
            FlyerBrain brain = Brain;
            if (brain != null && brain.Kind == FlyerKind.Phoenix)
            {
                EmitPhoenixDeathBurst();
                CampaignManager.Current?.SetTrigger("frag_phoenix", 0);
            }
            else if (brain != null && brain.Kind == FlyerKind.Bloat)
            {
                bool splits = _variant >= 8;
                if (splits || _isEmit)
                {
                    SplitCount = 2;
                }

                // A bloat that has never been given a room cannot spawn anything, and asking would log
                // a warning per corpse in every headless fixture. `Room` is the same precondition the
                // spawner needs.
                if (Room != null)
                {
                    string splitInto = splits ? "bloat" + (_variant - 1) : null;
                    int emitCount = FlyerControlMath.BloatDeathEmitCount(_isEmit, HeroTier);
                    brain.SpawnDeathChildren(splitInto, splits ? 2 : 0, emitCount);
                }
            }
            else if (brain != null && brain.Kind == FlyerKind.Emitter && Room != null)
            {
                brain.EmitOnDeath();
            }

            base.OnDeath();
        }

        /// <summary>
        /// AS3 <c>expl()</c> for the bloat/emitter family:
        /// <list type="bullet">
        /// <item><c>UnitBloat.expl()</c> (<c>:159-163</c>): <c>shmatok</c> ×4 (frame 2) and
        /// <c>bloat_kap</c> ×4..6, replacing the base blood cast;</item>
        /// <item><c>UnitBloatEmitter.expl()</c> (<c>:87-98</c>): super's blood burst, then
        /// <c>schep</c> ×16 for the ant nest or <c>shmatok</c> ×16 for the bloat nest.</item>
        /// </list>
        /// </summary>
        protected override void EmitExterminationBurst()
        {
            FlyerBrain brain = Brain;
            if (brain == null)
            {
                base.EmitExterminationBurst();
                return;
            }

            if (brain.Kind == FlyerKind.Phoenix)
            {
                EmitPhoenixDeathBurst();
                return;
            }

            if (brain.Kind == FlyerKind.Bloat)
            {
                EmitExplosionParticles("shmatok", 4, 2);
                EmitExplosionParticles("bloat_kap", brain.RollBloatExplosionCapCount(), 0);
                return;
            }

            base.EmitExterminationBurst();

            if (brain.Kind == FlyerKind.Emitter)
            {
                bool antNest = UnitArchetypeRules.IsAntEmitter(Definition != null ? Definition.id : null);
                EmitExplosionParticles(antNest ? "schep" : "shmatok", 16, 2);
            }
        }

        void EmitExplosionParticles(string particleId, int count, int frame)
        {
            if (count <= 0) return;
            Vector2 size = SpriteSizePixels;
            // newPart emits at Y - scY/2 in AS3's down-positive space — the body centre.
            Vector2 centrePixels = new Vector2(
                transform.position.x * 100f,
                transform.position.y * 100f + size.y * 0.5f);
            EmitParticle(particleId, centrePixels, new PFE.Systems.Particles.ParticleSpec
            {
                Kol = count,
                Frame = frame,
            });
        }

        void EmitPhoenixDeathBurst()
        {
            EmitExplosionParticles(
                FlyerControlMath.PhoenixDeathParticleId,
                FlyerControlMath.PhoenixDeathParticleCount,
                0);
        }

        protected override void Awake()
        {
            base.Awake();
            if (_brain == null)
            {
                _brain = GetComponent<FlyerBrain>();
            }
        }

        public string ActionText => IsPhoenix ? "tame" : string.Empty;

        public bool CanInteract(GameObject user) => IsPhoenix && IsAlive && IsVisible;

        public void Interact(GameObject user)
        {
            if (!CanInteract(user)) return;

            if (SimAuthorityContext.PeerRole == SimPeerRole.Client)
            {
                if (HasEntityId) SimInteractCommandLatch.RaiseUnitInteract(EntityId.Hash);
                return;
            }

            Tame();
        }

        void Tame()
        {
            CampaignManager campaign = CampaignManager.Current;
            if (campaign == null) return;

            FlyerBrain brain = Brain;
            if (brain != null)
            {
                if (!brain.PhoenixQuestShown)
                {
                    brain.BeginPhoenixQuest();
                }
            }
            else
            {
                campaign.AddQuest("tamePhoenix");
            }

            PlayerController player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player != null)
            {
                SetFacing(FlyerControlMath.PhoenixTameFacing(
                    transform.position.x, player.transform.position.x));
            }

            PlayerInventory inventory = player != null ? player.GetComponent<PlayerInventory>() : null;
            bool hasCookie = inventory != null && inventory.CountOf("radcookie") > 0;

            if (hasCookie)
            {
                campaign.IncQuests("tame_ph", 1, null, _ => false);
                inventory.Submit(InventoryCommand.RemoveItem("radcookie", 1));

                int feeds = PetRules.TameFeedsAfterFeed(
                    campaign.GetTrigger("tame").AsInt(0), hasCookie: true);
                campaign.SetTrigger("tame", feeds);

                bool alreadyTamed = campaign.GetTrigger("pet_phoenix").AsInt(0) > 0;
                if (PetRules.TameCompletes(feeds, alreadyTamed))
                {
                    ScriptSystem.Current?.PlayDialogue("dialTamePhoenix");
                    Command("tame", null);
                    campaign.SetTrigger("pet_phoenix", 1);
                    campaign.CloseQuest("tamePhoenix", "2");
                    inventory.Submit(InventoryCommand.AddItem("whistle", 1));
                    ScriptSystem.Current?.PlayDialogue("dialTakeWhistle");
                }
                else
                {
                    ScriptSystem.Current?.Presentation?.ShowMessage("phoenixFeed2", false, false);
                    KillPhoenix();
                }
            }
            else
            {
                ScriptSystem.Current?.Presentation?.ShowMessage("phoenixFeed1", false, false);
            }

            campaign.SetTrigger("frag_phoenix", 0);
        }
    }
}
