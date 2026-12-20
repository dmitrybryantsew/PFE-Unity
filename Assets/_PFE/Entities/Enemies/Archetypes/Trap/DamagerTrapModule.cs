using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Systems.Combat;
using PFE.Systems.Map;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Entities.Enemies.Archetypes
{
    /// <summary>
    /// The damager family — a port of AS3 <c>UnitDamager</c>, extracted from the fused
    /// <see cref="TrapBrain"/> switch (thread K). Behavior is byte-identical to the fused
    /// <c>TickDamager</c>/<c>ActivateDamager</c> methods it replaced.
    ///
    /// <para><b>Why the module owns the tip and the status.</b> Both are <c>UnitDamager</c> fields
    /// and nothing else's: <c>tipDamager</c> (1 shooter, 2 grenade thrower, 3 satchel charge) is
    /// read off the definition's <c>&lt;un tip&gt;</c>, and <c>status</c> (0 dormant, 1 woken) is
    /// written only by <see cref="TryActivate"/> — AS3's <c>activate()</c>. The blast itself stays
    /// on the brain (<see cref="ITrapModuleHost.DetonateSatchelCharge"/>) because it is
    /// Unity-bound; this module only decides WHEN.</para>
    /// </summary>
    public sealed class DamagerTrapModule : TrapKindModuleBase
    {
        /// <summary>
        /// AS3 <c>UnitDamager.tipDamager</c> — 1 shooter, 2 grenade thrower, 3 satchel charge. Read off
        /// the definition (<c>&lt;un tip&gt;</c>) by <see cref="ApplyDefinitionTuning"/>; 1 until then,
        /// which is the oracle's own declaration default.
        /// </summary>
        int _damagerTip = DamagerTrapRules.DefaultTip;

        /// <summary>
        /// AS3 <c>UnitDamager.status</c> — <c>0</c> dormant (invisible, waiting for a script),
        /// <c>1</c> woken and shooting. <b>Not</b> the armed latch: a bear trap's latch and a
        /// damager's wake state are different machines, and overloading one flag is how the two would
        /// drift apart.
        ///
        /// <para><b>Why a damager must start at 0.</b> <c>UnitDamager.control()</c> attacks only inside
        /// <c>if(this.status == 1)</c> (<c>:390</c>), and <c>activate()</c> is the only writer of 1 — so
        /// a charge that no script has woken does <i>nothing</i>. The port ran its damager from
        /// the armed latch, which defaults true, so every <c>damshot</c>/<c>damgren</c>/<c>damexpl1</c>
        /// in the game was an invisible unit shooting the player from spawn.</para>
        /// </summary>
        int _damagerStatus;

        /// <summary>AS3 <c>UnitDamager.kolammo</c> — rounds left before <c>disarm()</c>.</summary>
        private int _kolAmmo = 1;

        /// <summary>AS3 <c>UnitDamager.och</c> — shots before it goes dormant again.</summary>
        private int _och = 1;

        /// <summary>AS3 <c>UnitDamager.noch</c> — shots fired in the current burst.</summary>
        private int _noch;

        /// <summary>The mount's shot counter as of the last tick — the port's <c>isShoot</c>.</summary>
        private int _shotsSeen;

        /// <summary><c>UnitDamager.status == 0</c> — dormant, waiting for a script.</summary>
        public const int StatusDormant = 0;

        /// <summary><c>UnitDamager.status == 1</c> — awake and firing.</summary>
        public const int StatusAwake = 1;

        /// <summary><c>UnitDamager.status == 2</c> — <c>disarm()</c>ed, spent for good.</summary>
        public const int StatusDisarmed = 2;

        public DamagerTrapModule(ITrapModuleHost host) : base(host) { }

        public override TrapKind Kind => TrapKind.Damager;

        /// <summary>The live damager state — 0 dormant, 1 awake. Exposed for the lints and fixtures;
        /// nothing writes it outside <see cref="TryActivate"/>.</summary>
        public int Status => _damagerStatus;

        /// <summary>The resolved <c>&lt;un tip&gt;</c> — 1 shooter, 2 thrower, 3 charge.</summary>
        public int Tip => _damagerTip;

        /// <summary>
        /// AS3 <c>UnitDamager.getXmlParam()</c> (`:107-110`) — the <c>&lt;un tip&gt;</c> dispatch.
        /// Written on every tuning pass, not only on the first, because the brain's tuning also runs
        /// from its definition hook before the placement exists.
        /// </summary>
        public override void ApplyDefinitionTuning(UnitDefinition def)
        {
            if (def == null) return;
            _damagerTip = def.damagerTip;
        }

        /// <summary>
        /// ── A satchel charge is drawn, a hidden shooter is not ─────────────────────────────────────
        ///
        /// AS3 spawns every damager with `setVis(false)` (`UnitDamager.as:96`) and reveals it from
        /// `control()` when the PLAYER's trap vision notices it —
        /// `if(aiN % 10 == 0 && !isVis) { isVis = World.w.gg.lookInvis(this); … }` (`:395-399`), i.e.
        /// `look(param1, false, pers.visiTrap)`. That perception half is not ported: there is no
        /// `visiTrap` and no `lookInvis` in the port at all.
        ///
        /// So a charge has to be drawn from the start or it is invisible forever, which is the
        /// reported "no visible bombs" — `rooms_begin/room_1_4` places three and the player could not
        /// see one of them. A hidden SHOOTER (tips 1/2) stays hidden until a script wakes it, because
        /// that is what its invisibility is for; it simply never becomes visible to a perceptive
        /// player the way the oracle's would. Named, not hidden.
        /// </summary>
        public override void OnPlacementApplied(UnitInstance placement)
        {
            if (DamagerTrapRules.IsBomb(_damagerTip))
            {
                Host.SetVisible(true);
            }
        }

        /// <summary>
        /// AS3 <c>UnitDamager.control()</c> (<c>:386-421</c>) — the burst bookkeeping, then
        /// <c>currentWeapon.attack()</c>.
        /// </summary>
        /// <remarks>
        /// <para><b>What the port used to do.</b> It fired <c>Host.ExecuteAttackAction()</c> — a
        /// fabricated <c>PendingDamage.Direct</c> at the blackboard target — on an invented 45-tick
        /// cooldown. The oracle fires the <b>equipped weapon</b>, so a <c>damshot</c> produces a real
        /// projectile with the weapon's own speed, spread and sound, and a <c>damgren</c> lobs a real
        /// grenade. A direct damage call can be neither dodged nor blocked by cover, which is exactly
        /// what made the hidden wall gun feel like it was shooting through the wall.</para>
        ///
        /// <para><b>The <c>och</c>/<c>kolammo</c> counter is why a damager stops.</b> AS3 decrements
        /// <c>kolammo</c> and increments <c>noch</c> once per shot, drops <c>status</c> back to 0 when
        /// <c>noch &gt;= och</c> (dormant again, wakeable), and <c>disarm()</c>s itself at
        /// <c>kolammo &lt;= 0</c> (spent for good). Without it a woken shooter fires forever.</para>
        ///
        /// <para><b><c>isShoot</c> is replaced by the mount's shot counter.</b> AS3's weapon sets
        /// <c>isShoot</c> on its owner when it actually fires; the port's <c>EnemyWeaponMount</c> already
        /// counts shots, and reading the delta is the same fact without a second flag to keep in
        /// sync.</para>
        /// </remarks>
        public override void Tick(int tickIndex)
        {
            // `if(sost > 1 || this.status == 2 || this.kolammo <= 0) return;` (:388)
            if (Host.Controller == null || !Host.Controller.IsAlive) return;
            if (_damagerStatus == StatusDisarmed) return;
            if (_kolAmmo <= 0) return;

            EnemyWeaponMount mount = Host.DamagerMount;

            // `if(isShoot) { ++noch; --kolammo; if(noch >= och) status = 0; if(kolammo <= 0) disarm(); }`
            int shots = Host.DamagerShotsFired;
            if (shots > _shotsSeen)
            {
                int fired = shots - _shotsSeen;
                _shotsSeen = shots;

                _noch += fired;
                _kolAmmo -= fired;

                if (DamagerTrapRules.RegisterShot(_noch, _och))
                {
                    _damagerStatus = StatusDormant;
                }

                if (_kolAmmo <= 0)
                {
                    Disarm();
                    return;
                }
            }

            // `if(this.status == 1)` (:407) — the ONLY attack gate, and it is asked through the rules
            // helper rather than compared inline: the whole historical bug was a tick that gated on
            // something else (`_isArmed`, default true), and a lint can only pin an expression.
            if (!DamagerTrapRules.Attacks(_damagerStatus))
            {
                Host.SetWeaponFiring(false);
                return;
            }

            if (mount == null)
            {
                // No weapon was equipped (a fixture, or a scene with no weapon services). Fall back to
                // the direct attack the module used to always use, so a definition-less damager still
                // does something rather than silently doing nothing.
                if (Host.FireCooldown <= 0 && Host.Blackboard.TargetUnit != null
                                           && Host.Blackboard.TargetDistance <= Host.Range)
                {
                    Host.ExecuteAttackAction();
                    Host.FireCooldown = 45;
                }

                return;
            }

            // `if(this.tipDamager == 2) celX = X + Math.random() * 80 - 40;` (:408-411) — the thrower
            // scatters its aim horizontally by up to 40 px either way.
            if (_damagerTip == DamagerTrapRules.TipThrower)
            {
                Vector3 self = Host.Position;
                float jitter = UnityEngine.Random.Range(-ThrowerScatterPixels, ThrowerScatterPixels);
                Host.AimWeaponAt(new Vector2(self.x + jitter, self.y));
            }

            // `if(currentWeapon) currentWeapon.attack();` (:412-415) — every tick while awake; the
            // weapon's own cooldown decides the rate.
            Host.SetWeaponFiring(true);
        }

        /// <summary>The thrower's aim scatter — <c>Math.random() * 80 - 40</c> (<c>:410</c>).</summary>
        const float ThrowerScatterPixels = 40f;

        /// <summary>
        /// <c>UnitDamager.disarm()</c> (<c>:300-315</c>) — spent, permanently.
        /// </summary>
        public bool TryDisarm()
        {
            if (_damagerStatus == StatusDisarmed) return false;
            Disarm();
            return true;
        }

        private void Disarm()
        {
            _damagerStatus = StatusDisarmed;
            Host.SetWeaponFiring(false);
        }

        /// <summary>
        /// AS3 <c>UnitDamager.command("dam")</c> → <c>activate()</c> (<c>UnitDamager.as:354-372</c>) —
        /// what a room script's <c>&lt;s act="dam" targ="…"/&gt;</c> reaches.
        ///
        /// <para><b>Three arms, and only one of them is a weapon.</b> Tip 3 explodes and removes itself;
        /// tips 1 and 2 wake, become visible and start using the weapon <c>setWeapon()</c> built. The
        /// <c>sost &gt; 1</c> half of the oracle's guard is <see cref="UnitController.IsAlive"/> here —
        /// the port models the terminal state, not the ladder.</para>
        /// </summary>
        /// <returns><c>true</c> when the command was understood, even if the charge was already spent.</returns>
        public override bool TryActivate()
        {
            // AS3 returns silently rather than reporting a miss, so "already awake" is still an
            // understood command — returning false here would make the script runner log a bogus
            // "no object or unit matches" warning. The null-controller arm is defensive: the brain
            // gates ActivateDamager on the controller existing, so the oracle order (alive, then
            // wakeable) only ever sees a live reference in the game.
            if (Host.Controller == null || !Host.Controller.IsAlive
                                        || !DamagerTrapRules.CanActivate(_damagerStatus)) return true;

            if (DamagerTrapRules.IsBomb(_damagerTip))
            {
                Host.DetonateSatchelCharge();
                return true;
            }

            _damagerStatus = StatusAwake;

            // `this.noch = 0;` (:369) and the budget `setWeapon` resolved. Read once, here, because the
            // controller is the only side that can see the equipped weapon's magazine.
            Host.BeginDamagerBurst(out _kolAmmo, out _och);
            _noch = 0;
            _shotsSeen = Host.DamagerShotsFired;

            Host.SetVisible(true);
            return true;
        }
    }
}
