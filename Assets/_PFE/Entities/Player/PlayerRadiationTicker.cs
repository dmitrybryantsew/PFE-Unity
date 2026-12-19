using System.Collections.Generic;
using UnityEngine;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Sim.Radiation;
using PFE.Systems.Audio;
using PFE.Systems.Map;
using PFE.Systems.RPG;

namespace PFE.Entities.Player
{
    /// <summary>
    /// Drives the player's radiation block — AS3 <c>UnitPlayer.actions()</c>'s exposure half
    /// (<c>UnitPlayer.as:898-960</c>) — once per authoritative tick, and gathers the sources it reads.
    ///
    /// <para><b>Why this is its own component, like <see cref="PlayerManaTicker"/>.</b> AS3 puts the
    /// block in the player's own frame. The port has no player tick to hang it on:
    /// <see cref="PFE.Entities.Units.UnitController.SimTick"/> returns immediately for a motor-driven
    /// unit, which the player is, and <c>PlayerLocomotionController</c> runs on <c>FixedUpdate</c>,
    /// whose rate is a project setting rather than AS3's 30 Hz. So this is an <see cref="ISimTickable"/>
    /// at <see cref="SimTickOrder.PlayerMotor"/>, registered through <c>AttachSimulation</c>.
    /// An unregistered tickable silently never runs, which presents as "radiation does nothing".</para>
    ///
    /// <para><b>Where the sources come from.</b> The oracle reads three of them per frame and this
    /// class is the port of that read:</para>
    /// <list type="number">
    ///   <item><description><c>loc.rad</c>, and <c>loc.wrad</c> while <c>inWater</c> — the room's own
    ///     level (<c>UnitPlayer.as:906-910</c>).</description></item>
    ///   <item><description>Every radioactive object in the room, via <c>Obj.ggModum</c>
    ///     (<c>Obj.as:231-236</c>): <c>rad</c> strength, <c>radrad</c> radius, <c>radtip</c> type, with
    ///     a linear falloff to the rim.</description></item>
    ///   <item><description>A unit's own <c>radioactiv</c> — the glowing ghoul's aura
    ///     (<c>UnitZombie.as:1130-1146</c>). That one is pushed by the emitting unit rather than
    ///     pulled, because the oracle applies it from the <i>emitter's</i> step; see
    ///     <c>ZombieBrain.ApplyRadiationAura</c>.</description></item>
    /// </list>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class PlayerRadiationTicker : MonoBehaviour, ISimTickable
    {
        private PlayerController _controller;
        private CharacterStats _characterStats;
        private PFE.Entities.Units.UnitStats _unitStats;
        private LandMap _landMap;
        private ISoundService _soundService;

        private SimClock _clock;
        private SimLoop _loop;
        private int _canonicalTickAccumulator;
        private bool _registered;
        private bool _warnedLegacy;
        private bool _warnedNoRoom;

        /// <summary>
        /// <see cref="Time.frameCount"/> of the last geiger click, so a frame that drains several sim
        /// steps cannot emit several clicks at once. -1 means "never clicked".
        /// </summary>
        private int _lastGeigerFrame = -1;

        /// <summary>
        /// Parsed <c>rad</c> / <c>radrad</c> / <c>radtip</c> of a definition, keyed by the definition
        /// asset itself.
        ///
        /// <para><b>Why.</b> <see cref="MapObjectData.GetAttribute"/> is a linear scan with
        /// <c>OrdinalIgnoreCase</c> comparisons, and the scan ran once per object per tick — over a
        /// room of 338 props, for 338 answers that cannot change. A definition is a Resources asset:
        /// its authored attributes are fixed for the process lifetime, so this cache never needs
        /// invalidating and is bounded by the number of distinct definitions in the game.</para>
        ///
        /// <para>The <b>placement</b> override (<c>radrad</c> on the object, <c>Box.as:385-388</c>) is
        /// deliberately NOT cached: it belongs to the object, and only radioactive props ever read it.</para>
        /// </summary>
        private readonly Dictionary<MapObjectDefinition, RadiationProfile> _profiles =
            new Dictionary<MapObjectDefinition, RadiationProfile>();

        /// <summary>What a definition authors about radiation, parsed once.</summary>
        private sealed class RadiationProfile
        {
            public float Strength;
            public bool HasRadius;
            public float Radius;
            public int Tip;
        }

        /// <summary>The live exposure state. Never null after <see cref="Construct"/>.</summary>
        public PlayerRadiationState State { get; private set; } = new PlayerRadiationState();

        /// <summary>
        /// The player's own step, like the mana block — radiation is part of <c>UnitPlayer.step</c>,
        /// and the hp clamp it applies must run after the motor has moved the player into (or out of)
        /// a hazard, not before.
        /// </summary>
        public int TickOrder => SimTickOrder.PlayerMotor;

        public void Construct(
            PlayerController controller,
            CharacterStats characterStats,
            PFE.Entities.Units.UnitStats unitStats,
            LandMap landMap,
            ISoundService soundService)
        {
            _controller = controller;
            _characterStats = characterStats;
            _unitStats = unitStats;
            _landMap = landMap;
            _soundService = soundService;
        }

        /// <summary>Puts the radiation block on the sim clock. Safe to call twice.</summary>
        public void Attach(SimClock clock, SimLoop loop)
        {
            if (loop == null)
            {
                return;
            }

            _clock = clock;
            _loop = loop;
            if (!_registered)
            {
                _canonicalTickAccumulator = 0;
                _loop.Register(this);
                _registered = true;
            }
        }

        public void SimTick(int tickIndex)
        {
            if (_clock != null && !RadiationMath.ShouldRunCanonicalTick(
                    ref _canonicalTickAccumulator,
                    _clock.TicksPerSecond,
                    SimClock.CanonicalTicksPerSecond))
            {
                return;
            }

            Step();
        }

        private void FixedUpdate()
        {
            if (_registered)
            {
                return;
            }

            if (!_warnedLegacy)
            {
                _warnedLegacy = true;
                Debug.LogWarning(
                    "[PlayerRadiationTicker] No SimLoop attached, so the radiation block runs on Unity's " +
                    "FixedUpdate instead of the sim clock. Exposure will accumulate at a rate set by the " +
                    "fixed step rather than AS3's 30 Hz.");
            }

            Step();
        }

        private void OnDestroy()
        {
            if (_loop != null && _registered)
            {
                _loop.Unregister(this);
                _registered = false;
            }
        }

        /// <summary>
        /// One frame: gather, then hand the arithmetic to <see cref="PlayerRadiationState"/>.
        /// </summary>
        private void Step()
        {
            if (_unitStats == null || State == null)
            {
                return;
            }

            // `UnitPlayer.as:1530-1533` — the source-immunity counter runs down every frame whatever
            // else happens.
            State.TickGrace();

            RoomInstance room = _landMap != null ? _landMap.currentRoom : null;
            if (room != null && State.NoGasFrames == 0)
            {
                ScanRadioactiveObjects(room);
            }

            float maxHp = _unitStats.MaxHp.Value;
            float hp = _unitStats.CurrentHp.Value;
            float radX = _characterStats != null ? _characterStats.radX : 1f;
            float radChild = _characterStats != null ? _characterStats.radChild : 0f;

            RadiationMath.TickResult result = State.Tick(
                maxHp,
                hp,
                radX,
                radChild,
                ambientRad: room != null ? room.environment.radiation : 0f,
                ambientWaterRad: room != null ? room.environment.waterRadiation : 0f,
                inWater: _controller != null && _controller.IsInWater,
                invulnerable: _controller != null && _controller.IsInvulnerable,
                // AS3's `World.w.godMode` is the dev-console `god` cheat; in the port that verb drives
                // the player's full-invulnerability toggle (`PlayerController.IsCheatInvulnerable`),
                // which `IsInvulnerable` above already covers. Fed here as well so the pure
                // `RadiationMath.Tick` arm keeps its second guard exercised.
                godMode: _controller != null && _controller.IsCheatInvulnerable);

            ApplyHealth(result, hp);

            if (result.GeigerEligible && result.GeigerChance > 0f && Random.value < result.GeigerChance
                && _lastGeigerFrame != Time.frameCount)
            {
                // `sound("geiger")` — a three-clip group in the oracle (Snd.as:293-296), which
                // SoundCatalog models as `geiger` plus `geiger1..3`.
                //
                // One click per RENDERED frame at most. The oracle could only ever emit one — its
                // `sound()` was called from `ENTER_FRAME` — but this block runs on the sim clock,
                // which drains up to MaxCatchupTicks (5) steps into a single frame after a long one.
                // Without the guard those steps all start their clips in the same instant: five
                // clicks stack into one loud burst, then the next frame has none, and the counter
                // reads as a jitter rather than a crackle.
                _lastGeigerFrame = Time.frameCount;
                _soundService?.Play("geiger", transform.position);
            }

            // `this.pet.heal(this.drad / 15, 1)` (:943). The port has no pet system, so this is the one
            // part of the frame that is computed and dropped — recorded here rather than silently
            // omitted, because the value is already correct the day pets land.
            // result.PetHeal

            PayOutElementalDamage();
        }

        /// <summary>
        /// Writes the clamped hp back and raises the ceiling that healing must respect.
        ///
        /// <para><b>Both halves are needed.</b> The clamp itself is <c>UnitPlayer.as:927-931</c>; the
        /// ceiling is the same expression used by <c>heal()</c> (<c>:3157</c>) and regen (<c>:963</c>),
        /// and without it a stimpak would heal straight through the radiation and then be clawed back
        /// on the next frame — visible as a health bar that jumps.</para>
        /// </summary>
        private void ApplyHealth(in RadiationMath.TickResult result, float hpBefore)
        {
            // The ceiling is written before the hp so a listener reacting to the hp change already
            // sees the new limit.
            _unitStats.HpCeiling = RadiationMath.HpCeiling(_unitStats.MaxHp.Value, State.Rad);

            if (result.Hp < hpBefore)
            {
                _unitStats.CurrentHp.Value = result.Hp;
            }

            if (result.Died)
            {
                _controller?.KillFromRadiation();
            }
        }

        /// <summary>
        /// <c>UnitPlayer.as:1529-1551</c> — every 30 frames the elemental accumulators are paid out as
        /// real damage. Routed through the damage pipeline (not <c>UnitStats.Damage</c>) so armour,
        /// vulnerabilities and the death check all apply, exactly like an effect tick.
        /// </summary>
        private void PayOutElementalDamage()
        {
            State.TickElemental(out float venom, out float pink, out float necrotic);

            if (_controller == null)
            {
                return;
            }

            if (venom > 0f) _controller.ApplyRadiationElementalDamage(venom, DamageType.Venom);
            if (pink > 0f) _controller.ApplyRadiationElementalDamage(pink, DamageType.Pink);
            if (necrotic > 0f) _controller.ApplyRadiationElementalDamage(necrotic, DamageType.Necrotic);
        }

        /// <summary>
        /// Walks the current room's objects and applies every radioactive one — the port of
        /// <c>Box.step</c>'s <c>if(radioactiv) { getRasst2(); ggModum(); }</c> (<c>Box.as:548-553</c>).
        ///
        /// <para><b>Per object, per frame, like the oracle.</b> There are 293 radioactive placements
        /// across the 640 rooms (radbarrel 204, radbigbarrel 48, pcloud1 37, tcloud1 3, reactor 1), so a
        /// room holds a handful; the loop is over that room's list, not the world.</para>
        ///
        /// <para><b>Placement overrides the definition for the radius only.</b> AS3 reads
        /// <c>rad</c>/<c>radtip</c> off the definition row and <c>radrad</c> off the placement when it
        /// authors one (<c>Box.as:214-222</c> definition, <c>:385-388</c> placement). Reading a
        /// placement's <c>rad</c> would be a superset the oracle never consults.</para>
        /// </summary>
        private void ScanRadioactiveObjects(RoomInstance room)
        {
            if (room.objects == null)
            {
                return;
            }

            Vector2 playerFeet = (Vector2)transform.position * 100f;
            // `UnitDefinition.Height`, not `PlayerController.Stats` — the latter is the hp holder on
            // this class (it shadows the base property), and the body height lives on the definition.
            float playerHeight = _controller != null && _controller.Definition != null
                ? _controller.Definition.Height * 100f
                : 70f;

            for (int i = 0; i < room.objects.Count; i++)
            {
                ObjectInstance obj = room.objects[i];
                if (obj == null || !obj.isActive || obj.definition == null)
                {
                    continue;
                }

                if (!TryGetProfile(obj.definition, out RadiationProfile profile) || profile.Strength <= 0f)
                {
                    continue;
                }

                float strength = profile.Strength;

                float radius = profile.HasRadius ? profile.Radius : RadiationMath.DefaultSourceRadius;
                if (TryReadFloat(obj.GetAttribute("radrad", string.Empty), out float authoredRadius))
                {
                    radius = authoredRadius;
                }

                int tip = profile.Tip;
                // The object's centre, because `Obj.getRasst2` measures against `Y - scY/2` in Flash
                // coordinates (Y down) — i.e. the middle of the prop, not its feet.
                Vector2 feet = WorldCoordinates.LandToWorld(room.landPosition, obj.position);
                float objectHeight = obj.GetApproximatePixelSize().y;
                float objectCentreY = feet.y + objectHeight * 0.5f;

                float dx = playerFeet.x - feet.x;
                float dy = RadiationMath.VerticalOffset(playerFeet.y, playerHeight, objectCentreY);

                if (!RadiationMath.InRadius(dx, dy, radius))
                {
                    continue;
                }

                float distance = Mathf.Sqrt(dx * dx + dy * dy);
                float normalised = RadiationMath.Falloff(distance, radius);
                if (normalised <= 0f)
                {
                    continue;
                }

                if (tip == 0)
                {
                    State.AddSourceExposure(normalised, strength);
                }
                else
                {
                    State.AddSourceElemental(normalised, strength, tip);
                }
            }
        }

        /// <summary>
        /// Reads a definition's radiation attributes once and memoises them.
        ///
        /// <para>Semantics are the oracle's, unchanged: <c>rad</c> off the definition row
        /// (<c>Box.as:214-222</c>), <c>radrad</c> and <c>radtip</c> off the same row, with the
        /// placement's <c>radrad</c> overriding the radius at the call site. A definition that authors
        /// nothing yields <c>Strength == 0</c>, which the caller treats as "not a source" — the same
        /// answer the old per-object parse gave, for one dictionary hit instead of three linear scans.</para>
        /// </summary>
        private bool TryGetProfile(MapObjectDefinition definition, out RadiationProfile profile)
        {
            if (definition == null)
            {
                profile = null;
                return false;
            }

            if (_profiles.TryGetValue(definition, out profile))
            {
                return true;
            }

            profile = new RadiationProfile();
            if (TryReadFloat(definition.GetAttribute("rad", "0"), out float strength))
            {
                profile.Strength = strength;
            }
            if (TryReadFloat(definition.GetAttribute("radrad", string.Empty), out float radius))
            {
                profile.HasRadius = true;
                profile.Radius = radius;
            }
            if (TryReadFloat(definition.GetAttribute("radtip", "0"), out float tip))
            {
                profile.Tip = Mathf.RoundToInt(tip);
            }

            _profiles[definition] = profile;
            return true;
        }

        private static bool TryReadFloat(string text, out float value)
        {
            value = 0f;
            return !string.IsNullOrWhiteSpace(text)
                && float.TryParse(text, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out value);
        }
    }
}
