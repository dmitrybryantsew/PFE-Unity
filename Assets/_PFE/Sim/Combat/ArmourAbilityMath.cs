// ArmourAbilityMath — the pure arithmetic of AS3's armour active ability.
//
// Ports `UnitPlayer.armorAbil()` (unit/UnitPlayer.as:3873-3896) and the per-tick pool block
// (`unit/UnitPlayer.as:1424-1445`). Exactly one armour row in the shipped data has an ability —
// `astealth` → `stealth_armor` — but the shape is general: the id, the pool and the three costs all
// come from the projection, so a mod that authors `abil` on another plate gets the same behaviour.
//
// Why this is a pure class and not two methods on UnitStats: the pool is a four-state machine
// (idle / charging / active / exhausted) whose boundaries are all strict comparisons copied from the
// oracle, and every one of them is silent when wrong. In particular `dmana_act < mana` is strict —
// an armour at exactly the activation cost cannot switch on — and the drain is checked *before* it is
// subtracted, so the effect survives the tick the pool reaches zero and drops on the next one.

using System;

// `ArmourState` lives in `ArmourState.cs` under this namespace, although that file is compiled into
// PFE.Sim. Added by the spell workstream to unblock the build: without it PFE.Sim fails with
// CS0246 at three call sites and nothing in the solution compiles.
using PFE.Entities.Units;

namespace PFE.Sim.Combat
{
    /// <summary>
    /// The live half of an armour ability: the pool and whether the effect is on. AS3 keeps these on
    /// the <c>Armor</c> instance (<c>mana</c>, <c>abilActive</c>), which is why they are not part of
    /// <see cref="ArmourState"/> — that is the item's static projection.
    /// </summary>
    public struct ArmourAbilityState
    {
        /// <summary>AS3 <c>Armor.mana</c>. Starts at <b>0</b> on equip (<c>UnitPlayer.as:3812</c>).</summary>
        public float Mana;

        /// <summary>AS3 <c>Armor.abilActive</c>.</summary>
        public bool Active;

        /// <summary>The state a freshly equipped armour starts in.</summary>
        public static ArmourAbilityState Equipped => default;
    }

    /// <summary>The arithmetic of the armour ability. No Unity types, no state.</summary>
    public static class ArmourAbilityMath
    {
        /// <summary>
        /// Whether the ability can be switched ON right now — AS3
        /// <c>if(this.currentArmor.dmana_act &lt; this.currentArmor.mana)</c>
        /// (<c>unit/UnitPlayer.as:3881</c>).
        /// </summary>
        /// <remarks>
        /// <b>Strictly less than.</b> An armour holding exactly the activation cost refuses to switch
        /// on, and that is the oracle's text, not a rounding choice — the pool is integral in the
        /// shipped data (1000 / 100), so the boundary is reachable: four activations leave exactly 600,
        /// and a fifth costs 100 and leaves 500.
        /// </remarks>
        public static bool CanActivate(in ArmourState armour, float mana)
            => armour.HasAbility && armour.activateCost < mana;

        /// <summary>
        /// AS3's toggle (<c>unit/UnitPlayer.as:3873-3896</c>): switching ON spends
        /// <c>dmana_act</c> and starts the effect; switching OFF is free and immediate.
        /// </summary>
        /// <param name="armour">The equipped projection — the source of the id, pool and costs.</param>
        /// <param name="state">The current pool/flag.</param>
        /// <param name="applied">
        /// <c>true</c> when the effect should now be ON, <c>false</c> when it should be OFF, and
        /// <c>null</c> when nothing changed (no ability, or not enough mana to start).
        /// </param>
        public static ArmourAbilityState Toggle(in ArmourState armour, ArmourAbilityState state,
            out bool? applied)
        {
            applied = null;

            if (!armour.HasAbility)
            {
                return state;
            }

            if (!state.Active)
            {
                if (!CanActivate(armour, state.Mana))
                {
                    // Not enough mana: the oracle's `if` simply does nothing, so the press is a no-op
                    // rather than a failed activation with feedback.
                    return state;
                }

                state.Mana = Math.Max(0f, state.Mana - armour.activateCost);
                state.Active = true;
                applied = true;
                return state;
            }

            state.Active = false;
            applied = false;
            return state;
        }

        /// <summary>
        /// AS3's per-tick pool block (<c>unit/UnitPlayer.as:1424-1445</c>).
        /// </summary>
        /// <remarks>
        /// <para><b>The order is the mechanic.</b> While active the pool is drained and <i>never</i>
        /// restored — the two arms are an <c>if / else if</c> in the oracle. While idle it restores
        /// toward the capacity and stops there.</para>
        ///
        /// <para><b>The effect outlives the pool by one tick.</b> AS3 tests <c>mana &gt; 0</c> before
        /// subtracting, so a pool at exactly <c>dmana_use</c> drains to zero and only drops the effect
        /// on the <i>next</i> tick. That is why this returns <paramref name="ended"/> separately
        /// instead of folding "mana reached 0" into the same step.</para>
        /// </remarks>
        /// <param name="armour">The equipped projection.</param>
        /// <param name="state">The current pool/flag.</param>
        /// <param name="ended">
        /// <c>true</c> on the tick the ability drops because the pool was already empty — the caller
        /// must remove the effect.
        /// </param>
        public static ArmourAbilityState Tick(in ArmourState armour, ArmourAbilityState state,
            out bool ended)
        {
            ended = false;

            if (!armour.HasAbility)
            {
                return state;
            }

            if (state.Active)
            {
                if (state.Mana > 0f)
                {
                    state.Mana = Math.Max(0f, state.Mana - armour.upkeepCost);
                }
                else
                {
                    state.Active = false;
                    ended = true;
                }

                return state;
            }

            if (state.Mana < armour.manaCapacity)
            {
                // AS3 adds unconditionally; the capacity gate above is what stops the overshoot for
                // every authored row (restore 1, capacity 1000). The clamp only matters for a mod that
                // authors a restore rate that does not divide the pool.
                state.Mana = Math.Min(armour.manaCapacity, state.Mana + armour.restoreRate);
            }

            return state;
        }
    }
}
