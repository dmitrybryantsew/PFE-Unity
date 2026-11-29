using PFE.Data.Definitions;
using PFE.Entities.Enemies;
using PFE.Systems.Combat;
using PFE.Systems.Map;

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
        /// AS3 <c>UnitDamager.control()</c> (`:390`) attacks only inside `if(this.status == 1)`. `status`
        /// is written by `activate()` and by nothing else, so a charge no script has woken does
        /// nothing at all. The port gated on the armed latch, which defaults TRUE, so every damager in
        /// the game was an invisible unit that shot the player from the moment the room loaded.
        /// </summary>
        public override void Tick(int tickIndex)
        {
            if (!DamagerTrapRules.Attacks(_damagerStatus)) return;

            EnemyBlackboard blackboard = Host.Blackboard;
            if (Host.FireCooldown <= 0 && blackboard.TargetUnit != null
                                       && blackboard.TargetDistance <= Host.Range)
            {
                Host.ExecuteAttackAction();
                Host.FireCooldown = 45;
            }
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

            _damagerStatus = 1;
            Host.SetVisible(true);
            return true;
        }
    }
}
