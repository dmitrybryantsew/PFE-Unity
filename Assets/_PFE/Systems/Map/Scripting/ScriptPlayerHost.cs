using System;
using System.Collections.Generic;
using PFE.Data;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Systems.Effects;
using PFE.Systems.Inventory;
using PFE.Systems.RPG;
using PFE.Systems.Weapons;
using UnityEngine;

namespace PFE.Systems.Map.Scripting
{
    /// <summary>
    /// The port of the oracle's player half — <c>Script.as:300-336</c> and <c>:506-509</c>.
    ///
    /// <para><b>Everything is a provider, resolved per call.</b> The oracle reaches the player through
    /// <c>World.w.gg</c> / <c>World.w.pers</c>, two globals that always point at the live body. The port
    /// has no such global: <c>PlayerController</c> is a scene object, a respawn replaces it, and a room
    /// rebuild can hand the game a different instance. So each collaborator is a
    /// <c>Func&lt;T&gt;</c> and is asked at the moment the command runs. Holding the first one found is
    /// how a script grants a perk to a destroyed object — which throws nothing and changes nothing.</para>
    ///
    /// <para><b>Why one provider per component and not one <c>Func&lt;PlayerController&gt;</c>.</b> Two
    /// reasons. Each command names exactly what it needs, so a fixture supplies only that. And
    /// <c>UnitStats</c> is a plain C# class while <c>PlayerController</c> is a MonoBehaviour, so the
    /// narrow shape is what lets <c>armor</c>, <c>eff</c> and <c>remeff</c> be asserted offline at all
    /// — the same split <c>AreaTriggerSystem</c> makes between its campaign and its room.</para>
    ///
    /// <para><b>Why the perk path is not optional.</b> <c>beginLevit</c> is the begin land's levitation
    /// tutorial and its whole payload is <c>perk levitation</c> followed by <c>mess perkLevit</c>
    /// (<c>beginLevit.asset</c>). Without it the tutorial announces a perk the player never receives,
    /// which is worse than not running at all.</para>
    /// </summary>
    public sealed class ScriptPlayerHost : IScriptPlayerHost
    {
        /// <summary>AS3 <c>World.w.pers</c> — <c>perk</c> and <c>xp</c>.</summary>
        private readonly Func<CharacterStats> _stats;

        /// <summary>
        /// AS3 <c>World.w.gg</c>'s stats block — the armour slot (<c>changeArmor</c>,
        /// <c>:3746-3830</c>) and the effect array (<c>Unit.addEffect</c> <c>:3351</c>,
        /// <c>remEffect</c> <c>:3401</c>).
        /// </summary>
        private readonly Func<UnitStats> _unitStats;

        /// <summary>
        /// AS3 <c>World.w.invent</c> — <c>take</c>'s <c>invent.take</c>/<c>minusItem</c>
        /// (<c>:300-316</c>), <c>weapch</c>'s <c>invent.weapons[val]</c> (<c>:3617</c>), and
        /// <c>changeArmor</c>'s <c>t_battle</c> gate (<c>:3753</c>).
        /// </summary>
        private readonly Func<PlayerInventory> _inventory;

        /// <summary>AS3 <c>gg.currentWeapon</c>'s owner — <c>weapch</c> (<c>:3587-3660</c>).</summary>
        private readonly Func<PlayerWeaponLoadout> _loadout;

        /// <summary>
        /// The content registry, for the one command that must turn an id into a definition before it
        /// can act: <c>armor</c> indexes <c>invent.armors[val]</c> (<c>:3758-3762</c>), which in the port
        /// is a <c>GameDatabase</c> item row. A weapon resolves through <see cref="PlayerInventory"/>'s
        /// own wrapper instead, because that table already has exactly one reader.
        /// </summary>
        private readonly Func<GameDatabase> _database;

        /// <summary>
        /// AS3 <c>World.w.gg</c>'s alicorn switch — <c>alicornOn()</c>/<c>alicornOff()</c>
        /// (<c>UnitPlayer.as:3964-4002</c>). Null on a rig with no player, which is reported rather
        /// than silently ignored: the armour is the last thing the campaign hands out, and a script
        /// that "ran" while equipping nothing is the exact failure this branch was added to fix.
        /// </summary>
        private readonly Func<IAlicornArmorHost> _alicornArmor;

        private readonly Action<string> _report;
        private readonly HashSet<string> _reported = new HashSet<string>(StringComparer.Ordinal);

        public ScriptPlayerHost(
            Func<CharacterStats> stats = null,
            Action<string> report = null,
            Func<UnitStats> unitStats = null,
            Func<PlayerInventory> inventory = null,
            Func<PlayerWeaponLoadout> loadout = null,
            Func<GameDatabase> database = null,
            Func<IAlicornArmorHost> alicornArmor = null)
        {
            _stats = stats;
            _report = report ?? (message => Debug.LogWarning(message));
            _unitStats = unitStats;
            _inventory = inventory;
            _loadout = loadout;
            _database = database;
            _alicornArmor = alicornArmor;
        }

        /// <summary>How many perks this host has granted. For tests and the debug overlay.</summary>
        public int PerksGranted { get; private set; }

        /// <summary>Total experience this host has granted. For tests.</summary>
        public int ExperienceGranted { get; private set; }

        /// <summary>How many item commands this host applied. For tests.</summary>
        public int ItemCommandsApplied { get; private set; }

        /// <summary>How many armour changes this host applied. For tests.</summary>
        public int ArmourChangesApplied { get; private set; }

        /// <summary>How many effects this host added. For tests.</summary>
        public int EffectsAdded { get; private set; }

        /// <summary>How many effects this host removed. For tests.</summary>
        public int EffectsRemoved { get; private set; }

        /// <summary>How many weapon switches this host applied. For tests.</summary>
        public int WeaponChangesApplied { get; private set; }

        /// <summary>How many alicorn on/off switches this host applied. For tests.</summary>
        public int AlicornSwitchesApplied { get; private set; }

        /// <summary>
        /// AS3 <c>perk val</c> (<c>Script.as:325-328</c>) → <c>World.w.pers.addPerk(val)</c>.
        ///
        /// <para><b>The oracle ignores the result.</b> <c>CharacterStats.AddPerk</c> returns false when
        /// the perk is unknown or its prerequisites are unmet, and a script that grants a perk as part of
        /// a cutscene has no branch for "it did not take" — so neither does this. It is logged, because a
        /// perk the player never receives is otherwise invisible.</para>
        /// </summary>
        public void AddPerk(string perkId)
        {
            if (string.IsNullOrEmpty(perkId)) return;

            CharacterStats stats = _stats?.Invoke();
            if (stats == null)
            {
                ReportOnce("(player stats:perk)",
                    $"[ScriptPlayerHost] `perk {perkId}` could not be granted: no CharacterStats is " +
                    "reachable, so the player would never receive it.");
                return;
            }

            PerksGranted++;
            if (!stats.AddPerk(perkId))
            {
                Debug.LogWarning($"[ScriptPlayerHost] `perk {perkId}` was refused by CharacterStats " +
                                 "(unknown perk, unmet prerequisites, or no perk points). The script " +
                                 "carries no branch for that, so the cutscene continues.");
            }
        }

        /// <summary>AS3 <c>xp val</c> (<c>Script.as:321-324</c>) → <c>World.w.pers.expa(val)</c>.</summary>
        public void GrantXp(int amount)
        {
            CharacterStats stats = _stats?.Invoke();
            if (stats == null)
            {
                ReportOnce("(player stats:xp)",
                    $"[ScriptPlayerHost] `xp {amount}` could not be granted: no CharacterStats is reachable.");
                return;
            }

            ExperienceGranted += amount;
            stats.AddXp(amount);
        }

        /// <summary>
        /// AS3 <c>take val, n</c> (<c>Script.as:300-316</c>).
        ///
        /// <para><b>A negative <c>n</c> is a withdrawal, not a negative grant.</b> The oracle branches on
        /// <c>if(param1.n &lt; 0)</c> and calls <c>invent.minusItem(val, -n)</c> — and because
        /// <c>analiz</c> defaults <c>n</c> to <c>"-1"</c> (<c>Script.as:70</c>), a bare
        /// <c>&lt;s act="take" val="x"/&gt;</c> <b>removes one</b>. <c>ScriptRunner.NValue</c> carries that
        /// default; the port used to read the absence as <c>0</c> and add nothing.</para>
        ///
        /// <para><b>The withdrawal is silent when the player has no such row</b> — the oracle's guard is
        /// <c>if(World.w.invent.items[param1.val])</c> with no else. An <i>addition</i> of an unknown id is
        /// reported instead, because <c>Invent.take</c> would reject it and a script that hands out a
        /// mistyped id is a data error the port should name.</para>
        /// </summary>
        public void TakeItem(string itemId, int count)
        {
            if (string.IsNullOrEmpty(itemId)) return;

            PlayerInventory inventory = _inventory?.Invoke();
            if (inventory == null)
            {
                ReportOnce("(inventory:take)",
                    $"[ScriptPlayerHost] `take {itemId} x{count}` could not run: no PlayerInventory is " +
                    "reachable, so the item was neither given nor withdrawn.");
                return;
            }

            if (count < 0)
            {
                if (!inventory.HasItem(itemId)) return;

                InventoryCommandResult removed = inventory.Submit(
                    InventoryCommand.RemoveItem(itemId, -count));

                if (removed.Applied)
                {
                    ItemCommandsApplied++;
                    return;
                }

                ReportOnce("take-:" + itemId,
                    $"[ScriptPlayerHost] `take {itemId} x{count}` withdrew nothing: {removed.Reason}.");
                return;
            }

            InventoryCommandResult added = inventory.Submit(InventoryCommand.AddItem(itemId, count));
            if (added.Applied)
            {
                ItemCommandsApplied++;
                return;
            }

            ReportOnce("take+:" + itemId,
                $"[ScriptPlayerHost] `take {itemId} x{count}` was refused by the inventory: " +
                $"{added.Reason}. The id is probably not an item row — a weapon id belongs in " +
                "`weapch`, and an armour row needs the `armor` command.");
        }

        /// <summary>
        /// AS3 <c>armor val</c> (<c>Script.as:317-320</c>) → <c>World.w.gg.changeArmor(val, true)</c>.
        ///
        /// <para><b>The <c>true</c> is <c>param2</c>, "forced", and it skips exactly two gates.</b>
        /// <c>UnitPlayer.changeArmor</c> (<c>:3746-3760</c>) refuses while <c>World.w.alicorn</c> is up
        /// <i>unless</i> forced, and refuses a hardcore-inventory swap <i>unless</i> forced — so a
        /// scripted change lands during the alicorn sequence and at a base the player has not unlocked.
        /// It does <b>not</b> skip <c>if(World.w.t_battle &gt; 0 &amp;&amp; param1 != "off")</c>, so a
        /// scripted change during a firefight is refused in the oracle too; the port reads that through
        /// <c>PlayerInventory.InBattleProvider</c>, which is unwired today and therefore answers "not in
        /// battle".</para>
        ///
        /// <para><b><c>"off"</c> is the oracle's own sentinel</b> — it prints <c>brokenArmor</c> and
        /// equips nothing, which is the arm <c>Armor.damage()</c> takes when a plate breaks
        /// (<c>Armor.as:331-334</c>). The port's equivalent is <c>UnitStats.UnequipArmour</c>.</para>
        /// </summary>
        public void ChangeArmor(string armorId)
        {
            UnitStats stats = _unitStats?.Invoke();
            if (stats == null)
            {
                ReportOnce("(player stats:armor)",
                    $"[ScriptPlayerHost] `armor {armorId}` could not run: no player UnitStats is " +
                    "reachable, so nothing was equipped.");
                return;
            }

            if (string.IsNullOrEmpty(armorId) || string.Equals(armorId, "off", StringComparison.Ordinal))
            {
                stats.UnequipArmour();
                ArmourChangesApplied++;
                return;
            }

            PlayerInventory inventory = _inventory?.Invoke();
            if (inventory != null && inventory.InBattleProvider != null && inventory.InBattleProvider())
            {
                // `if(World.w.t_battle > 0 && param1 != "off")` — not skipped by `forced`.
                ReportOnce("armor-battle",
                    $"[ScriptPlayerHost] `armor {armorId}` was refused: the oracle forbids an armour " +
                    "change while `t_battle > 0` (UnitPlayer.as:3753-3757).");
                return;
            }

            ItemDefinition definition = _database?.Invoke()?.GetItem(armorId);
            if (definition == null)
            {
                ReportOnce("armor:" + armorId,
                    $"[ScriptPlayerHost] `armor {armorId}` could not run: no item row resolves for that " +
                    "id, so the script asked for armour the content registry does not have.");
                return;
            }

            if (!definition.IsArmour)
            {
                ReportOnce("armor:" + armorId,
                    $"[ScriptPlayerHost] `armor {armorId}` could not run: '{armorId}' is an item but not " +
                    "armour (no per-level table), so equipping it would give a plate with no ratings.");
                return;
            }

            stats.EquipArmour(new GameArmorInstance(definition));
            ArmourChangesApplied++;
        }

        /// <summary>
        /// AS3 <c>eff val, opt1, opt2</c> (<c>Script.as:329-332</c>) →
        /// <c>World.w.gg.addEffect(val, opt1, opt2)</c>.
        ///
        /// <para><b>The two optionals are a value and a <i>duration in seconds</i>.</b>
        /// <c>Unit.addEffect(param1, param2, param3)</c> (<c>Unit.as:3351-3395</c>) builds
        /// <c>new Effect(val, this, opt1)</c> — <c>opt1</c> is the effect's numeric payload — and, when
        /// <c>opt2 &gt; 0</c>, sets <c>t = opt2 * World.fps</c>. The port's
        /// <c>ActiveEffectSet.AddEffect</c> takes <c>value</c> and <c>durationTicks</c>, so the seconds
        /// convert at the canonical 30 Hz the effect set already declares
        /// (<c>ActiveEffectSet.CanonicalTicksPerSecond</c>).</para>
        ///
        /// <para><b><c>opt2 &lt;= 0</c> means "no duration", not "zero ticks".</b> The oracle's guard is
        /// <c>if(param3 &gt; 0)</c>; leaving <c>t</c> alone is what makes the effect permanent until
        /// something removes it, which is exactly what <c>remeff</c> exists for.</para>
        /// </summary>
        public void AddEffect(string effectId, int opt1, int opt2)
        {
            if (string.IsNullOrEmpty(effectId)) return;

            ActiveEffectSet effects = _unitStats?.Invoke()?.Effects;
            if (effects == null)
            {
                ReportOnce("(effects:eff)",
                    $"[ScriptPlayerHost] `eff {effectId}` could not run: no effect set is reachable, so " +
                    "the player never received it.");
                return;
            }

            int durationTicks = opt2 > 0 ? opt2 * ActiveEffectSet.CanonicalTicksPerSecond : 0;
            effects.AddEffect(effectId, opt1, durationTicks);
            EffectsAdded++;
        }

        /// <summary>
        /// AS3 <c>remeff val</c> (<c>Script.as:333-336</c>) → <c>World.w.gg.remEffect(val)</c>, which
        /// walks the array and calls <c>unsetEff()</c> on every effect whose id matches
        /// (<c>Unit.as:3401-3413</c>). Removing an id that is not present is a silent no-op there, and
        /// <c>ActiveEffectSet.RemoveEffect</c> has the same contract.
        /// </summary>
        public void RemoveEffect(string effectId)
        {
            if (string.IsNullOrEmpty(effectId)) return;

            ActiveEffectSet effects = _unitStats?.Invoke()?.Effects;
            if (effects == null)
            {
                ReportOnce("(effects:remeff)",
                    $"[ScriptPlayerHost] `remeff {effectId}` could not run: no effect set is reachable.");
                return;
            }

            effects.RemoveEffect(effectId);
            EffectsRemoved++;
        }

        /// <summary>
        /// AS3 <c>weapch val</c> (<c>Script.as:506-509</c>) → <c>World.w.gg.changeWeapon(val)</c>.
        ///
        /// <para><b><c>param2</c> is <c>false</c> here, and that is the only difference from the
        /// inventory page.</b> <c>UnitPlayer.changeWeapon(param1, param2 = false)</c>
        /// (<c>:3587-3660</c>) starts a <i>timed</i> swap (<c>work = "change"</c>,
        /// <c>t_work = changeWeaponTime1</c>) unless <c>param2</c> is true, which swaps instantly. The
        /// port has no timed-swap state machine — <c>PlayerWeaponLoadout.Equip</c> is the instant arm — so
        /// a scripted switch happens on the frame the action runs rather than a beat later. The visible
        /// cost is that the raise animation does not play before the new weapon is in hand.</para>
        ///
        /// <para><b><c>"not"</c> is a disarm, and the port cannot express it.</b> <c>changeWeapon("not")</c>
        /// sets <c>newWeapon = null</c>; <c>PlayerWeaponLoadout.Equip(null)</c> deliberately refuses and
        /// there is no holster state. It is reported rather than treated as an unknown weapon, because
        /// the two are different data problems — and the only oracle callers are <c>Effect.as:177</c> (a
        /// disarm effect) and <c>UnitPlayer.as:4004</c>, never a script.</para>
        /// </summary>
        public void ChangeWeapon(string weaponId)
        {
            if (string.IsNullOrEmpty(weaponId)) return;

            // `"not"` is tested before the loadout is resolved, because the answer does not depend on
            // one: the port has no holster state, so a disarm is unrepresentable whether or not a
            // loadout is reachable. Reporting "no PlayerWeaponLoadout" here would name the wrong
            // problem and hide the disarm entirely.
            if (string.Equals(weaponId, "not", StringComparison.Ordinal))
            {
                ReportOnce("weapch:not",
                    "[ScriptPlayerHost] `weapch not` is the oracle's DISARM (`newWeapon = null`), and the " +
                    "port has no holster state — PlayerWeaponLoadout.Equip(null) refuses by design. The " +
                    "weapon in hand is unchanged.");
                return;
            }

            PlayerWeaponLoadout loadout = _loadout?.Invoke();
            if (loadout == null)
            {
                ReportOnce("(loadout)",
                    $"[ScriptPlayerHost] `weapch {weaponId}` could not run: the player has no " +
                    "PlayerWeaponLoadout, so nothing was equipped.");
                return;
            }

            WeaponDefinition definition = _inventory?.Invoke()?.ResolveWeapon(weaponId);
            if (definition == null)
            {
                ReportOnce("weapch:" + weaponId,
                    $"[ScriptPlayerHost] `weapch {weaponId}` could not run: no weapon row resolves for " +
                    "that id, so nothing was equipped.");
                return;
            }

            loadout.Equip(definition);
            WeaponChangesApplied++;
        }

        /// <summary>
        /// AS3 <c>alicorn val</c> (<c>Script.as:510-519</c>) — <c>World.w.gg.alicornOn()</c> when the
        /// value is positive, <c>alicornOff()</c> when it is <b>zero or negative</b>.
        ///
        /// <para><b>The comparison is <c>&lt;= 0</c>, and the importer's default is <c>-1</c>.</b>
        /// <c>Script.as:512</c> reads <c>if(param1.val &lt;= 0)</c>, and <c>analiz</c> fills an absent
        /// <c>@val</c> with <c>"-1"</c> (<c>Script.as:70</c>) — so a bare
        /// <c>&lt;s act="alicorn"/&gt;</c> <i>turns the armour off</i>. Treating "absent" as "on"
        /// would be a different command, and one the oracle never runs.</para>
        ///
        /// <para><b>A missing host is reported, not ignored.</b> The one authored caller is the last
        /// script of the campaign; if the player cannot be reached the armour silently fails to
        /// appear and the ending plays without it. That is precisely the state this branch was added
        /// to end, so it names itself in the log instead.</para>
        /// </summary>
        public void SetAlicorn(bool on)
        {
            IAlicornArmorHost host = _alicornArmor?.Invoke();
            if (host == null)
            {
                ReportOnce("(alicorn)",
                    $"[ScriptPlayerHost] `alicorn {(on ? 1 : 0)}` could not run: no alicorn-armor host " +
                    "is reachable, so the player never received the armour (or never lost it).");
                return;
            }

            host.SetAlicorn(on);
            AlicornSwitchesApplied++;
        }

        private void ReportOnce(string key, string message)        {
            if (_reported.Add(key)) _report(message);
        }
    }
}
