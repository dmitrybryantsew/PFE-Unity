using System;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Entities.Units;
using PFE.Entities.Weapons;
using PFE.Systems.Combat;
using PFE.Systems.Map.TileQuery;
using PFE.Systems.Weapons;
using UnityEngine;
using VContainer;
using EntityId = PFE.Core.Ids.EntityId;

namespace PFE.Systems.Map.Rendering
{
    /// <summary>
    /// Builds a <b>room-placed mine</b> — AS3 <c>Mine</c> created by <c>Location.createUnit("mine", …)</c>
    /// rather than thrown by <c>WThrow.shoot()</c>.
    ///
    /// <para><b>Why this exists at all.</b> A mine is a <c>tip='unit'</c> object in AS3
    /// (<c>AllData.as:4989</c> <c>&lt;obj id='mine' cl='Mine' tip='unit'/&gt;</c>), so
    /// <c>RoomPopulator</c> correctly turns a placed <c>mine</c> into a <see cref="UnitInstance"/>.
    /// <c>RoomUnitSpawner</c> then looked for <c>Resources/Units/mine.asset</c> — and <b>no such
    /// definition exists</b>, because a mine is a <i>weapon</i> row (<c>AllData.as:3452</c>), not a unit
    /// row. The result was a definition-less <c>UnitController</c>: no sprite, no stats, no behaviour.
    /// Every room mine in the game was an invisible, inert, undamageable nothing.</para>
    ///
    /// <para><b>The oracle's own row lookup.</b> <c>Mine.as:108</c> reads
    /// <c>AllData.d.weapon.(@id == id)[0]</c> — the mine's stats come from the WEAPON table — which is
    /// why <c>weaponId</c>, <c>explRadius</c>, <c>sens</c>, <c>maxDurability</c>, <c>fuseFrames</c> and
    /// the blast presentation all come off a <see cref="WeaponDefinition"/> here. The same table
    /// <c>ProjectileSpawner</c> already uses for a thrown mine.</para>
    ///
    /// <para><b>What is deliberately NOT copied from <c>ProjectileSpawner</c>.</b> The thrown path
    /// applies <c>WThrow.as:157</c>'s <c>armingFrames = 75</c> and <c>:155</c>'s
    /// <c>explTime *= 0.3</c>. Neither line runs for a mine the room placed: <c>Mine.as:99-106</c>
    /// leaves <c>reloadTime</c> at 0 (so the mine is armed and scanning on its first tick) and
    /// <c>:158-165</c> copies <c>@time</c> straight into <c>explTime</c>. Both are passed through
    /// <see cref="MineObject.Initialize"/> explicitly instead of being baked into the call site.</para>
    /// </summary>
    public static class RoomMineFactory
    {
        /// <summary>
        /// The unit ids a room can place that are really mines. <c>mine</c> is the authored id
        /// (<c>AllData.as:4989</c>); the rest are what <c>randomCid</c> and <c>Mine.as:70-97</c>'s
        /// <c>tr</c> switch compose it into. <c>slmine</c> is NOT here — it is a slime in mine mode,
        /// which is a unit row and a different behaviour.
        /// </summary>
        static readonly string[] MineIds = { "mine", "hmine", "plamine", "impmine", "zebmine", "balemine" };

        /// <summary>AS3 <c>Mine.as:180</c> — <c>fraction = F_RAIDER</c>, then <c>putLoc</c>'s robot override.</summary>
        public const FactionType DefaultFaction = FactionType.Raider;

        /// <summary>Whether a placed unit id is a mine rather than a unit with a <c>UnitDefinition</c>.</summary>
        public static bool IsMineId(string unitId)
        {
            if (string.IsNullOrEmpty(unitId)) return false;

            for (int i = 0; i < MineIds.Length; i++)
            {
                if (string.Equals(MineIds[i], unitId, StringComparison.OrdinalIgnoreCase)) return true;
            }

            return false;
        }

        /// <summary>
        /// AS3 <c>Mine.as:213-220</c> — <c>putLoc</c>'s faction arm:
        /// <c>if(loc.tipEnemy == 2 &amp;&amp; fraction == F_RAIDER) fraction = F_ROBOT;</c>.
        /// A robot-tier room's mines belong to the robots, so they do not trigger on the raiders
        /// standing next to them.
        /// </summary>
        public static FactionType ResolveFaction(int tipEnemy)
            => tipEnemy == 2 ? FactionType.Robot : DefaultFaction;

        /// <summary>
        /// Build the mine GameObject for <paramref name="unit"/>, or return null when this id is not a
        /// mine / has no weapon row. <b>Null is the caller's signal to fall through to the ordinary
        /// unit path</b>, so a future mine-shaped unit id is not silently swallowed.
        /// </summary>
        /// <param name="tileQuery">The room's tiles — the mine falls and answers <c>collisionAll</c>.</param>
        /// <param name="resolver">
        /// The container resolver. A mine built here is <c>Instantiate</c>d / <c>AddComponent</c>d, which
        /// VContainer never observes, so <c>[Inject]</c> cannot reach it and this is the only handover
        /// path for the damage system, the sound service and the particle emitter.
        /// </param>
        public static MineObject Create(
            UnitInstance unit,
            Transform parent,
            MineObject prefab,
            IWeaponDefinitionProvider weapons,
            IObjectResolver resolver,
            ITileQueryService tileQuery,
            DamageSystem damageSystem,
            int tipEnemy)
        {
            if (unit == null || !IsMineId(unit.unitId))
            {
                return null;
            }

            weapons ??= ResourcesWeaponDefinitionProvider.Shared;
            if (!weapons.TryGetWeapon(unit.unitId, out WeaponDefinition weapon) || weapon == null)
            {
                // Named rather than silent: the id resolved as a mine, so a missing weapon row is a
                // content gap, not a "this is not a mine" answer.
                Debug.LogWarning(
                    $"[RoomMineFactory] '{unit.unitId}' is a mine id but has no WeaponDefinition in " +
                    "Resources/Weapons — the mine cannot be armed or drawn. Falling back to a bare unit.");
                return null;
            }

            MineObject mine = Instantiate(prefab, parent);
            if (mine == null)
            {
                return null;
            }

            mine.name = $"Mine_{unit.unitId}";
            mine.transform.localPosition = WorldCoordinates.PixelToUnity(unit.position);

            // Injection first: Initialize only stores values, but a blast during the first tick would
            // already need the damage system and the sound service.
            resolver?.Inject(mine);

            // A placed mine is a live entity like a thrown one, but it is NOT projected: nothing adds a
            // MineObject to UnitViewRegistry.Live, so this id is only the identity registry's key. A
            // runtime id is used rather than the record's deterministic one because the record also
            // registers under that id and two holders for one id is the collision the recovery path in
            // RoomUnitSpawner exists to work around.
            mine.AssignEntityId(RuntimeEntityIdContext.AllocateRuntimeId());
            mine.SetDefinitionId(ContentInternContext.Weapons.GetKeyOrDefault(weapon.weaponId));

            mine.Initialize(
                weaponId: weapon.weaponId,
                explRadius: weapon.explRadius / 100f,
                // `@time` — the countdown itself for a placed mine, not WThrow's scaled fuse.
                fuseFrames: weapon.fuseFrames,
                // `Mine.as:99` — `reloadTime` stays 0, so the mine is armed on its first tick.
                armingFrames: 0,
                sensPx: weapon.sens,
                maxHp: weapon.maxDurability,
                damageType: weapon.damageType,
                visExpl: weapon.visExpl,
                soundSens: weapon.soundSens,
                destroyTiles: weapon.destroyTiles,
                decalType: weapon.decalType,
                // `Mine.as:158` copies `@time` unscaled; only `WThrow.as:155` applies the 0.3.
                fuseScale: 1f);

            // The trigger filter's `_loc1_.fraction == fraction` test and the blast's ownership.
            FactionType faction = ResolveFaction(tipEnemy);
            mine.SetDamageContext(
                DamageContext.Blast(weapon.explosionDamage, weapon.damageType, weapon.destroyTiles)
                    .WithOwnerFaction(faction));

            // `Mine.as:98` — `Res.getVis("vis" + id, vismine)`, i.e. the mine row's own art.
            mine.ApplyVisual(weapon.weaponVisual);
            mine.SetTileQuery(tileQuery);

            // AS3 `Mine.as:192-205` — room mines roll `inter.mine` from room difficulty (and 5..7 for tr>=5),
            // and bind the room's UnitInstance record so detonating/disarming persists across room re-entry.
            float roomDiff = tileQuery?.Room?.difficulty != null ? tileQuery.Room.difficulty.baseDifficulty : 0f;
            int variantTr = 0;
            string rawTr = unit.GetAttribute("tr", string.Empty);
            if (!string.IsNullOrEmpty(rawTr)) int.TryParse(rawTr, out variantTr);
            int mineDifficulty = MineObject.ComputeRoomMineDifficulty(roomDiff, variantTr, UnityEngine.Random.value);
            mine.ConfigureDisarm(mineDifficulty, weapon.displayName);
            mine.BindSourceRecord(unit);

            if (damageSystem != null)
            {
                mine.SetDamageSystem(damageSystem);
            }

            return mine;
        }

        /// <summary>
        /// <c>Instantiate</c> with a prefab, or a bare object that <see cref="MineObject"/> can finish
        /// wiring itself. The fallback matters because the prefab is an Inspector reference on the
        /// <b>player's</b> <c>ProjectileSpawner</c> (<c>ProjectileSpawner.DefaultMinePrefab</c>), which
        /// is published at scene start — a room built before that, or a test with no scene, would
        /// otherwise get no mines at all.
        /// </summary>
        static MineObject Instantiate(MineObject prefab, Transform parent)
        {
            if (prefab != null)
            {
                MineObject instance = UnityEngine.Object.Instantiate(prefab, parent);
                instance.transform.localPosition = Vector3.zero;
                return instance;
            }

            var go = new GameObject("Mine");
            if (parent != null) go.transform.SetParent(parent, false);

            // The prefab's own box, so the trigger volume the blast and the scan read is the same
            // shape either way: AS3 `scX = 30`, `scY = 20` with the box entirely above the origin
            // (`Unit.as:1875`), which is the prefab's `m_Offset: {x: 0, y: 0.1}`.
            var collider = go.AddComponent<BoxCollider2D>();
            collider.size = new Vector2(0.3f, 0.2f);
            collider.offset = new Vector2(0f, 0.1f);
            collider.isTrigger = true;

            go.AddComponent<Rigidbody2D>().bodyType = RigidbodyType2D.Kinematic;
            return go.AddComponent<MineObject>();
        }
    }
}
