using UnityEngine;

namespace PFE.Systems.Map
{
    /// <summary>
    /// The one capability an <c>allact</c> script needs in order to move the player between the z layers
    /// of a land cell — two of them in an authored story land, up to <c>D</c> in a banded procedural one.
    ///
    /// <para><b>Why this is a seam and not a direct call to <c>RoomTransitionManager</c>.</b> The
    /// manager is a <c>MonoBehaviour</c> that runs the swap inside a coroutine, so an action that
    /// called it directly could only be exercised from a live scene. The action logic itself is pure
    /// decision-making (is there a room on the other side? where does the player arrive?), and that is
    /// what the tests need to pin. The manager is the only production implementor; a test double is the
    /// only other one.</para>
    ///
    /// <para>It also keeps the direction of the dependency honest: the action layer depends on an
    /// abstraction of "the map can flip layers", not on the streaming layer's concrete type.</para>
    /// </summary>
    public interface IRoomLayerTransition
    {
        /// <summary>
        /// Whether a layer toggle is possible right now: a current room exists, no transition is
        /// already running, and the opposite layer of that cell actually holds a room.
        ///
        /// <para>The last clause is AS3's <c>locs[x][y][z] == null</c> check
        /// (<c>Land.as:1335-1346</c>), which returns <c>null</c> and leaves the player where they
        /// are rather than moving them into an empty cell.</para>
        /// </summary>
        bool CanToggleLayer { get; }

        /// <summary>
        /// Flip the player to the opposite z layer of the cell they are standing in, arriving at
        /// <paramref name="worldPosition"/>.
        /// </summary>
        /// <param name="player">The player to move. Null is refused.</param>
        /// <param name="worldPosition">
        /// Where to arrive. AS3 passes the trigger object's own X/Y (<c>Interact.as:1620</c>), not the
        /// player's position, so the caller supplies it rather than the manager deriving it.
        /// </param>
        /// <returns><c>false</c> when the toggle was refused and nothing changed.</returns>
        bool ToggleLayer(GameObject player, Vector3 worldPosition);

        /// <summary>
        /// Whether the player can move <paramref name="delta"/> bands on the current cell — the multi-band
        /// form of <see cref="CanToggleLayer"/>.
        ///
        /// <para><b>Why a flip is not enough.</b> <see cref="CanToggleLayer"/> is AS3's <c>locZ = 1 - locZ</c>
        /// (<c>Land.as:1330-1332</c>), which only names a place when a cell has exactly two layers. A
        /// procedural land that stacks a district into <c>D</c> bands needs a door that says which way and
        /// how far, because <c>1 - 2</c> is <c>-1</c> and not <c>3</c>. At <c>D = 2</c> the two agree, so an
        /// authored land can go on using the flip and never call this.</para>
        /// </summary>
        /// <param name="delta">
        /// Negative towards the street, positive towards the interior. Zero is always refused: a
        /// zero-length step would be a transition into the room the player is already in.
        /// </param>
        bool CanStepLayer(int delta);

        /// <summary>
        /// Move the player <paramref name="delta"/> bands on the current cell, arriving at
        /// <paramref name="worldPosition"/>.
        ///
        /// <para>Same contract as <see cref="ToggleLayer"/> in every other respect — x and y do not change,
        /// the arrival point is the trigger's own position, and all bands share one world origin.</para>
        /// </summary>
        /// <returns><c>false</c> when the step was refused and nothing changed.</returns>
        bool StepLayer(GameObject player, Vector3 worldPosition, int delta);
    }
}
