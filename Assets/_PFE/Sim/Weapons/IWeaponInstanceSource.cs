namespace PFE.Systems.Weapons
{
    /// <summary>
    /// The <b>per-instance</b> numbers a shared <c>WeaponDefinition</c> cannot carry: which tier of the
    /// weapon is in hand, and how worn it is.
    ///
    /// <para><b>Why a seam rather than a field on the definition.</b> A <c>WeaponDefinition</c> is one
    /// asset shared by every wielder of that id — AS3 can mutate its <c>Weapon</c> object freely because
    /// <c>Weapon.create</c> builds a fresh one per carrier. The port keeps the tier on
    /// <c>GameWeaponInstance</c> and the wear on <c>WeaponRuntimeState.CurrentDurability</c>, so
    /// "which tier is this gun" and "how worn is it" are instance facts that have to be handed over
    /// wherever the instance crosses a boundary. On one machine
    /// <c>PlayerWeaponLoadout.Equip</c> reads them straight off the inventory; across the wire they
    /// ride <c>SimPeerLoadout.Weapons</c> as <c>Variant</c>/<c>Condition</c>, and this is the interface
    /// the host's mirror implements so the mount can ask the same two questions.</para>
    ///
    /// <para><b>Both values change what a shot does, which is why they cannot be defaulted.</b>
    /// <c>WeaponVariantStats.Effective</c> overrides <c>deviation</c>, <c>projectilesPerShot</c>,
    /// <c>rapid</c>, <c>recoilFrames</c> and <c>maxDurability</c> from the tier's own
    /// <c>&lt;char&gt;</c> node, and <c>CurrentDurability</c> feeds
    /// <c>WeaponWearMath.Breaking</c> — the 0..1 wear fraction that scales spread by up to 3x, the jam
    /// chance, and the damage. A host that armed every peer with the base tier at full durability was
    /// simulating a different gun from the one on the peer's screen, in exactly the numbers that decide
    /// where a round goes.</para>
    ///
    /// <para><b>Null is a legitimate answer.</b> A peer that has never announced a loadout, an id this
    /// machine's inventory mirror does not hold, and a non-player body all resolve to false — the
    /// caller then falls back to tier 0 at full durability, which is the pre-existing behaviour rather
    /// than a new failure.</para>
    /// </summary>
    public interface IWeaponInstanceSource
    {
        /// <summary>
        /// The announced instance numbers for <paramref name="weaponId"/>. Returns false when this
        /// source has never heard of the id; <paramref name="variant"/> is then 0 and
        /// <paramref name="condition"/> 0 (meaning "no wear announced", not "broken").
        /// </summary>
        bool TryGetWeaponInstance(string weaponId, out int variant, out float condition);
    }
}
