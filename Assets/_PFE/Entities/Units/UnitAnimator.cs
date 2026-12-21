using System;
using PFE.Data.Definitions;
using PFE.Systems.Map;
using UnityEngine;

namespace PFE.Entities.Units
{
    /// <summary>
    /// Plays a unit's sheet animation вЂ” the port of the oracle's per-frame draw loop,
    /// <c>UnitAlicorn.as:315-340</c>:
    ///
    /// <code>
    /// if(animState != animState2) { anims[animState].restart(); animState2 = animState; }
    /// if(!anims[animState].st)    { blit(anims[animState].id, anims[animState].f); }
    /// anims[animState].step();
    /// </code>
    ///
    /// <para><b>Why this exists.</b> <c>UnitDefinition.spriteSheet</c>, <c>.animations</c>,
    /// <c>.spriteSheetColumns</c> and <c>.spriteSheetRows</c> were written by the importers and read by
    /// <b>nobody</b> вЂ” every reference in the repo was an importer <i>writing</i> them. So a spawned unit
    /// stood frozen on its resting frame however much animation data its asset carried. This is the
    /// missing reader.</para>
    ///
    /// <para><b>The data was ready before the code was.</b> 75 of the 148 unit assets carry animation
    /// data; four have a genuinely multi-frame <c>stay</c> вЂ” <c>gutsy</c> and <c>gutsy1</c> (40 cells,
    /// looping), <c>necros</c> (24), <c>bossalicorn</c> (20) вЂ” and the sheets behind them are complete
    /// (<c>gutsy1</c> is <c>sprGutsy1</c>, 40 columns x 2 rows, all 80 cells imported). The other 22
    /// <c>stay</c> rows in <c>AllData.as</c> are single-cell, so for those the resting frame <i>is</i> the
    /// animation and this component changes nothing visible.</para>
    ///
    /// <para><b>Cadence, and the one place this is deliberately not the oracle's shape.</b> The oracle's
    /// loop runs on <c>ENTER_FRAME</c>, the SWF's display frame. This runs in <c>FixedUpdate</c> behind a
    /// <c>1/30</c> accumulator, mirroring <see cref="PFE.Character.Animation.CharacterAnimationDriver"/>
    /// вЂ” the port's existing animation cadence, recorded in
    /// <c>docs/CharacterAnimation_PortGapAudit.md</c> row 44 as "cadence matches, but the driver is
    /// Unity's 50 Hz step, outside the P1 Sim/View split". Animation is view-only and must not consume
    /// sim ticks, so the alternative вЂ” driving it from <c>SimLoop</c> at <c>SimTickOrder.ViewAligned</c>
    /// вЂ” would be architecturally tidier but would need <c>SimClock</c>/<c>SimLoop</c> plumbed through
    /// <c>MapBridge</c> into <c>RoomVisualController</c>, and would stop animating entirely whenever
    /// <c>PfeDebugSettings.SimTickEnabled</c> is off. That trade is the caller's to make; this class
    /// needs nothing but a renderer.</para>
    ///
    /// <para><b>What drives it.</b> <see cref="EnemyBrain.UpdateAnimation"/> selects the state
    /// (<see cref="SetState"/>) and poses a <c>stab</c> row (<see cref="SetStab"/>); the stepping and the
    /// cell indexing here are the oracle's. A unit whose brain never calls <see cref="SetState"/> stays on
    /// <c>stay</c> forever, exactly as AS3's constructor leaves it (<c>Unit.as:2860</c>).</para>
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class UnitAnimator : MonoBehaviour
    {
        /// <summary>
        /// The game's frame rate вЂ” AS3 <c>World.as:44</c>, <c>public static const fps:* = 30;</c>. It is
        /// not in the unit data: <c>AllData.as</c> carries no frame rate at all, and the oracle's own
        /// <c>BlitAnim</c> is driven by the stage's rate rather than by anything it owns.
        /// </summary>
        public const float FrameRate = 30f;

        UnitDefinition _definition;
        SpriteRenderer _renderer;

        string _stateName;
        AnimationFrame _state;
        float _frame;
        bool _stopped;

        /// <summary>
        /// Direct sheet-cell override for the bespoke robots whose AS3 <c>animate()</c> calls
        /// <c>vis.osn.gotoAndStop(frameNumber)</c> (<c>UnitRoller</c>, <c>UnitSpriteBot</c>) rather than
        /// naming a labelled clip state. <c>-1</c> = normal state-driven drawing.
        /// </summary>
        int _forcedCell = -1;

        /// <summary>Visual-only rotation, in Unity's z degrees. Applied after anchoring.</summary>
        float _visualRotationDegrees;

        /// <summary>Visual-only local offset in room pixels (y-up). Applied after anchoring.</summary>
        Vector2 _visualOffsetPixels;

        /// <summary>
        /// Visual-only scale, <c>(1, 1)</c> by default вЂ” the mega drone's
        /// <c>vis.osn.scaleX = vis.osn.scaleY = 1.5</c> (<c>UnitDron.as:74</c>). Re-applied on every
        /// cell so <see cref="UnitSpriteAnchor.ApplyResolved"/> cannot reset it when the sheet is
        /// redrawn.
        /// </summary>
        Vector2 _visualScale = Vector2.one;

        /// <summary>The scale the body sprite is currently drawn at.</summary>
        public Vector2 VisualScale => _visualScale;

        /// <summary>
        /// Whether the sprite is allowed on screen вЂ” AS3 <c>vis.visible</c>, which
        /// <c>UnitZombie.animate()</c> clears while a unit is buried in the floor
        /// (<c>UnitZombie.as:265-268</c>) and restores when it digs out or dies.
        ///
        /// <para><b>Why the flag lives here and not on the renderer.</b> <see cref="Draw"/> is the only
        /// thing that writes <c>renderer.enabled</c>, and it runs every animation frame. A caller that
        /// simply set <c>renderer.enabled = false</c> would be undone by the very next <see cref="Draw"/>
        /// вЂ” and only for units whose current state has frames, which is the shape of bug that looks
        /// like "hiding works for some enemies". The hidden unit keeps stepping its animation, exactly as
        /// the oracle does: <c>animate()</c>'s <c>aiState == 5</c> branch sets <c>vis.visible = false</c>
        /// and then falls through to the same <c>blit</c>/<c>step</c> tail as every other branch.</para>
        /// </summary>
        bool _visible = true;

        /// <summary>
        /// The cell currently on the renderer, so an unchanged cell is not reassigned every tick. Reset
        /// whenever the state changes, because the same index in a new state is a different cell.
        /// </summary>
        int _drawnCell = -1;

        /// <summary>
        /// The <b>alternative</b> sheet this instance is drawn from, or <c>null</c> to use the
        /// definition's own вЂ” AS3 <c>blitId = "sprEnclboss2"</c> (<c>UnitBossEncl.as:61</c>), where the
        /// <c>BitmapData</c> is swapped and every <c>BlitAnim</c> row keeps addressing it unchanged.
        ///
        /// <para><b>Why it lives on the animator and not on the definition.</b> The sheet is chosen per
        /// <i>instance</i> вЂ” three commanders share one <c>bossencl</c> row and differ only by
        /// <c>tr</c> вЂ” so writing it onto the shared <c>ScriptableObject</c> would redraw all three.
        /// The override is the port's equivalent of the oracle's per-object <c>blitId</c> field, and
        /// it is deliberately the same shape as the definition's grid so
        /// <see cref="CellIndexFor"/> does not need to know which one it is reading.</para>
        /// </summary>
        Sprite[] _sheetOverride;

        /// <summary>Columns of <see cref="_sheetOverride"/>; ignored while it is <c>null</c>.</summary>
        int _overrideColumns;

        /// <summary>Rows of <see cref="_sheetOverride"/>; ignored while it is <c>null</c>.</summary>
        int _overrideRows;

        /// <summary>The sheet id this animator is drawing, or <c>null</c> for the definition's own.</summary>
        public string SheetOverrideId { get; private set; }

        readonly float _frameDuration = 1f / FrameRate;
        float _timer;

        /// <summary>The AS3 animation id currently selected, e.g. <c>stay</c>. Empty before <see cref="Initialize"/>.</summary>
        public string StateName => _stateName;

        /// <summary>True when there is a state with frames and a renderer to draw them on.</summary>
        public bool HasAnimation =>
            _renderer != null && _definition != null && _state.HasFrames;

        /// <summary>
        /// True once the current state has reached its last cell and does not replay вЂ” AS3
        /// <c>BlitAnim.st</c>. A row authored <c>replay=false</c> (the death rows) holds its final
        /// frame here; the robot family uses this to step from <c>die</c> to <c>fall</c> when the
        /// corpse clip has finished.
        /// </summary>
        public bool IsStopped => _stopped;

        /// <summary>
        /// Whether this unit's sheet carries frames for <paramref name="as3Id"/> вЂ” AS3's
        /// <c>Boolean(anims["pre"])</c> (<c>UnitZombie.as:256, 261</c>).
        ///
        /// <para><b>Why a brain needs to ask before returning a state.</b> The oracle's super branches
        /// are <c>if(aiState == 4 &amp;&amp; anims["pre"])</c> вЂ” when the row is missing it <i>falls
        /// through</i> to the movement ladder and the zombie keeps walking. <see cref="SetState"/>
        /// instead switches to an empty state and holds the last drawn cell, which is a different
        /// picture: a variant with no <c>pre</c> row would freeze for the whole wind-up instead of
        /// walking. The brain uses this to reproduce the fall-through.</para>
        /// </summary>
        public bool HasState(string as3Id)
        {
            if (string.IsNullOrEmpty(as3Id) || _definition == null || _definition.animations == null)
            {
                return false;
            }

            return _definition.animations.Get(as3Id).HasFrames;
        }

        /// <summary>
        /// The index into <see cref="UnitDefinition.spriteSheet"/> that should be on screen, or
        /// <c>-1</c> when the state has no frames or its cell lies outside the sheet.
        /// </summary>
        public int CurrentCellIndex => _forcedCell >= 0 ? _forcedCell : CellIndexFor(_state, _frame);

        /// <summary>Number of cells in the bound sprite sheet, or 0 when none is bound.</summary>
        public int SheetCellCount => _definition != null && _definition.spriteSheet != null
            ? _definition.spriteSheet.Length
            : 0;

        /// <summary>
        /// Show a specific sheet cell directly, bypassing the labelled state rows. Used by
        /// <c>UnitRoller</c>/<c>UnitSpriteBot</c>, whose AS3 <c>animate()</c> selects frames by number.
        /// </summary>
        public void SetForcedCell(int cellIndex)
        {
            if (_forcedCell == cellIndex)
            {
                return;
            }

            _forcedCell = cellIndex;
            _drawnCell = -1;

            if (cellIndex >= 0)
            {
                DrawCell(cellIndex);
            }
            else if (_state.HasFrames)
            {
                Draw();
            }
        }

        /// <summary>Return to state-driven drawing вЂ” AS3 <c>gotoAndStop</c> handing control back to the state clip.</summary>
        public void ClearForcedCell() => SetForcedCell(-1);

        /// <summary>Rotate the visual child, in Unity's z-degree convention. Does not touch the anchor.</summary>
        public void SetVisualRotationDegrees(float degrees)
        {
            _visualRotationDegrees = degrees;
            transform.localRotation = Quaternion.Euler(0f, 0f, degrees);
        }

        /// <summary>
        /// Offset the visual child by a room-pixel delta (y-up). Re-applies the sprite anchor first so
        /// repeated calls do not compound the offset.
        /// </summary>
        public void SetVisualOffsetPixels(Vector2 offsetPixels)
        {
            _visualOffsetPixels = offsetPixels;
            if (_renderer != null && _renderer.sprite != null)
            {
                UnitSpriteAnchor.ApplyResolved(
                    _renderer, _renderer.sprite, _definition, _definition != null ? _definition.id : null,
                    _visualScale);
                ApplyPose();
                return;
            }

            transform.localPosition = WorldCoordinates.PixelToUnity(offsetPixels);
            transform.localRotation = Quaternion.Euler(0f, 0f, _visualRotationDegrees);
        }

        /// <summary>
        /// Set the body sprite's scale вЂ” AS3 <c>vis.osn.scaleX = vis.osn.scaleY = 1.5</c>
        /// (<c>UnitDron.as:74</c>) on the mega drone. The anchor is re-applied through
        /// <see cref="UnitSpriteAnchor.ApplyResolved(SpriteRenderer, Sprite, UnitDefinition, string, Vector2)"/>
        /// so the feet stay on the unit's origin: the scale shrinks the gap between the origin and
        /// the sprite's bottom edge, and the offset has to be scaled with it.
        /// </summary>
        public void SetVisualScale(Vector2 scale)
        {
            if (scale.x <= 0f || scale.y <= 0f)
            {
                scale = Vector2.one;
            }

            _visualScale = scale;

            if (_renderer != null && _renderer.sprite != null)
            {
                UnitSpriteAnchor.ApplyResolved(
                    _renderer, _renderer.sprite, _definition, _definition != null ? _definition.id : null,
                    _visualScale);
                ApplyPose();
                return;
            }

            transform.localScale = new Vector3(scale.x, scale.y, 1f);
        }

        /// <summary>Uniform scale overload — <c>vis.osn.scaleX = scaleY</c> for callers that
        /// only ever set one number. Delegates to the Vector2 form so the anchor is re-applied
        /// the same way.</summary>
        public void SetVisualScale(float scale)
        {
            if (scale <= 0f)
            {
                scale = 1f;
            }

            SetVisualScale(new Vector2(scale, scale));
        }

        /// <summary>
        /// The frame cursor inside the current state's clip, truncated to a whole frame. Exposed for
        /// the replication seam: a unit that replicates its animation needs the frame as well as the
        /// state name, and <see cref="CurrentCellIndex"/> is the packed sheet cell вЂ” a different
        /// number that happens to coincide only on a single-row sheet. The cursor itself is a float
        /// (it carries the sub-frame progress the clip's own step advances), so this is a read-only
        /// truncation rather than the raw field.
        /// </summary>
        public int CurrentFrame => (int)_frame;

        /// <summary>
        /// The renderer this animator draws the body on.
        ///
        /// <para>Read by a unit part that is drawn <i>beside</i> the body rather than on it and has to
        /// agree with it: the griffin's aiming arm
        /// (<c>PFE.Entities.Enemies.Archetypes.GriffinArmRig</c>) copies the body's sorting layer,
        /// sorting order and tint, because AS3 puts the arm on the same layer as <c>vis</c> and
        /// colour-transforms it with the same matrix (<c>UnitMerc.as:52-56</c>). Without the accessor
        /// the rig would have to guess a layer, and a guessed layer is a limb drawn behind the floor or
        /// in front of the player.</para>
        /// </summary>
        public SpriteRenderer Renderer => _renderer;

        /// <summary>
        /// Bind this animator to a unit and start it in <paramref name="initialState"/> вЂ” AS3's
        /// <c>animState = "stay"</c> at the end of the <c>Unit</c> constructor (<c>Unit.as:2860</c>).
        ///
        /// <para><b>Call it after the renderer already shows the resting frame.</b>
        /// <c>RoomUnitSpawner.ApplySprite</c> draws <see cref="UnitDefinition.sprite"/> first and this
        /// takes over from the next tick, so a unit with no animation keeps its static sprite and one
        /// with animation does not flicker through an empty first frame.</para>
        /// </summary>
        /// <returns>True when <paramref name="initialState"/> actually has frames to play.</returns>
        public bool Initialize(UnitDefinition definition, SpriteRenderer renderer, string initialState = "stay")
        {
            _definition = definition;
            _renderer = renderer;
            _stateName = null;
            _state = default;
            _frame = 0f;
            _stopped = false;
            _drawnCell = -1;
            _timer = 0f;
            _forcedCell = -1;
            _visualRotationDegrees = 0f;
            _visualOffsetPixels = Vector2.zero;
            _visualScale = Vector2.one;
            transform.localRotation = Quaternion.identity;
            // Do NOT reset transform.localScale here. UnitView.Configure already resets the
            // transform for pool reuse (localPosition/localScale/localRotation) and then anchors
            // the resting sprite. For a villager pony that anchor carries the SWF's 0.5463
            // osn->pon scale; wiping it here draws the 183x180 frame at 1.0 (1.83x too large)
            // and leaves the feet offset, which was computed with that scale, mis-anchored.

            // A different definition has a different sheet, so a surviving override would address the
            // new definition's rows through the old sheet's cells. Cleared here rather than in Rebind
            // so no future re-bind path can forget it.
            _sheetOverride = null;
            _overrideColumns = 0;
            _overrideRows = 0;
            SheetOverrideId = null;

            // A re-bound animator is a freshly spawned unit, so it starts visible. Leaving the previous
            // unit's hidden state in place would spawn a unit the caller cannot see and would not
            // connect to the ambush it was hidden for.
            _visible = true;

            return SetState(initialState);
        }

        /// <summary>
        /// Point an already-bound animator at a <b>different</b> definition and draw its first cell at
        /// once вЂ” the seam for a unit whose body is chosen after spawn.
        ///
        /// <para><b>Why it is not just <see cref="Initialize"/>.</b> <c>Initialize</c> deliberately
        /// leaves the renderer alone, because <c>RoomUnitSpawner.ApplySprite</c> has already drawn the
        /// resting frame and a spawn should not flicker through an empty cell. On a <i>re-bind</i> the
        /// resting frame on screen belongs to the <b>previous</b> definition, so waiting for the next
        /// animation step would show the wrong body for up to a frame. <see cref="Draw"/> runs here so
        /// the swap is complete before the caller returns.</para>
        ///
        /// <para>The one unit that needs it is the raider leader, whose <c>tr</c> attribute вЂ” and
        /// therefore its body вЂ” is only read once the placement is applied
        /// (<see cref="PFE.Entities.Enemies.Bosses.BossRaiderVariants"/>).</para>
        /// </summary>
        /// <returns>True when the new definition's <c>stay</c> row has frames to play.</returns>
        public bool Rebind(UnitDefinition definition)
        {
            bool playable = Initialize(definition, _renderer);

            // Draw early-returns on a null renderer's `CellIndexFor` path only for a null definition;
            // an unbound animator would otherwise reach UnitSpriteAnchor.ApplyTo with nothing to anchor.
            if (_renderer != null)
            {
                Draw();
            }

            return playable;
        }

        /// <summary>
        /// Draw this instance from a <b>different</b> sheet with the same grid, keeping every state and
        /// frame вЂ” the port of <c>blitId = "sprEnclboss2"</c> (<c>UnitBossEncl.as:61</c>, <c>:72</c>).
        ///
        /// <para><b>Not <see cref="Rebind"/>.</b> That one takes a different <see cref="UnitDefinition"/>
        /// and with it a different animation set; the three enclave commanders share one row and one set
        /// of <c>BlitAnim</c> rows and differ only in which bitmap the rows are cut from. Swapping the
        /// cells keeps <see cref="_state"/> вЂ” and therefore the cursor вЂ” exactly where it was.</para>
        ///
        /// <para><b>Draws immediately.</b> The cell on the renderer still belongs to the previous sheet,
        /// so waiting for the next animation step would show the wrong body for up to a frame вЂ” the same
        /// reason <see cref="Rebind"/> draws early.</para>
        ///
        /// <para><b>A malformed variant is refused, not partially applied.</b> A grid whose array is
        /// shorter than <c>columns * rows</c> would let <see cref="CellIndexFor"/> address past the end
        /// and blank the unit, so it falls back to the definition's own sheet and reports <c>false</c>.
        /// The previous override is cleared in that case: a caller that tried to swap and failed must
        /// not be left drawing the sheet it was trying to leave.</para>
        /// </summary>
        /// <returns>True when this animator now draws <paramref name="sheetId"/>.</returns>
        public bool SetSheetOverride(string sheetId, Sprite[] cells, int columns, int rows)
        {
            if (cells == null || columns <= 0 || rows <= 0 || cells.Length < columns * rows)
            {
                ClearSheetOverride();
                return false;
            }

            if (string.Equals(SheetOverrideId, sheetId, StringComparison.Ordinal)
                && ReferenceEquals(_sheetOverride, cells))
            {
                return true;
            }

            _sheetOverride = cells;
            _overrideColumns = columns;
            _overrideRows = rows;
            SheetOverrideId = sheetId;

            _drawnCell = -1;
            if (_renderer != null)
            {
                Draw();
            }

            return true;
        }

        /// <summary>
        /// Return to the definition's own sheet вЂ” the resting body. Idempotent, and a no-op when no
        /// override is set, so a caller can assert "draw the row's sheet" without knowing the history.
        /// </summary>
        public void ClearSheetOverride()
        {
            if (_sheetOverride == null)
            {
                return;
            }

            _sheetOverride = null;
            _overrideColumns = 0;
            _overrideRows = 0;
            SheetOverrideId = null;

            _drawnCell = -1;
            if (_renderer != null)
            {
                Draw();
            }
        }

        /// <summary>
        /// Show or hide the unit's sprite вЂ” AS3 <c>vis.visible</c>.
        ///
        /// <para>Not "disable the renderer": see <see cref="_visible"/> for why the flag has to be read
        /// by <see cref="Draw"/> rather than written onto the renderer. A null renderer is legal and is
        /// remembered, so a caller can set visibility before <see cref="Initialize"/> binds one.</para>
        /// </summary>
        public void SetVisible(bool visible)
        {
            _visible = visible;

            if (_renderer != null)
            {
                _renderer.enabled = visible;
            }
        }

        /// <summary>
        /// Select the AS3 animation state by id (<c>stay</c>, <c>walk</c>, <c>trot</c>, <c>run</c>,
        /// <c>jump</c>, <c>die</c>, <c>death</c>, <c>fall</c>, <c>sit</c>, <c>fly</c>, <c>dig</c>,
        /// <c>plav</c>, <c>polz</c>, <c>laz</c>, <c>pre</c>, <c>attack</c>, <c>derg</c>, <c>super</c> вЂ” see
        /// <see cref="AnimationSet.As3Ids"/>).
        ///
        /// <para><b>"Exists" means the unit's own sheet authors it, and the two ways it can fail are
        /// different.</b> An id with no field in <see cref="AnimationSet"/> is a port gap; an id that has
        /// a field but no row on <i>this</i> definition is a data/behaviour mismatch. Both return
        /// <c>false</c> and both leave <see cref="HasAnimation"/> false, which is the honest answer вЂ”
        /// <c>Draw</c> then leaves the sprite alone rather than showing a blank cell. The second case is
        /// the one that shipped a bug: the alicorn brain returned <c>pre</c> for a sheet with no
        /// <c>pre</c> row, so the alicorn vanished for up to 40 ticks after every spell.</para>
        ///
        /// <para><b>Re-selecting the current state is a no-op, on purpose.</b> The oracle restarts only
        /// when the state <i>changes</i> вЂ” <c>if(animState != animState2)</c> вЂ” so a caller that asserts
        /// its state every tick, which is what an AI will do, must not rewind the animation each time.
        /// Returning the current state's <c>HasFrames</c> rather than <c>true</c> keeps the return value
        /// meaning "this state is playable" in both branches.</para>
        /// </summary>
        /// <returns>True when the named state exists and has frames.</returns>
        public bool SetState(string as3Id)
        {
            if (string.IsNullOrEmpty(as3Id))
            {
                return false;
            }

            if (string.Equals(as3Id, _stateName, StringComparison.Ordinal))
            {
                return _state.HasFrames;
            }

            // Get() is the read-only accessor: an id with no field in the set yields `default`, whose
            // HasFrames is false. An earlier accessor used TrySet as a predicate and blanked the state it
            // read вЂ” see the note on AnimationSet.Get.
            AnimationFrame state = _definition != null && _definition.animations != null
                ? _definition.animations.Get(as3Id)
                : default;

            _stateName = as3Id;
            _state = state;
            _drawnCell = -1;
            _timer = 0f;
            state.Restart(ref _frame, ref _stopped);

            return state.HasFrames;
        }

        /// <summary>
        /// Pose a <c>stab</c> row from outside вЂ” AS3 <c>BlitAnim.setStab(progress)</c>
        /// (<c>BlitAnim.as:3741-3751</c>): <c>this.f = this.maxf * clamp(progress, 0, 0.999)</c>.
        ///
        /// <para><b>Why a state needs this at all.</b> A row declared <c>stab='1'</c> is
        /// <see cref="AnimationFrame.isStatic"/>, and <see cref="AnimationFrame.Step"/> returns
        /// immediately for it вЂ” so it never advances by itself and, without a caller here, it can only
        /// ever show its first cell. That is not hypothetical: the zombie's <c>jump</c> row is
        /// <c>stab='1'</c> (<c>AllData.as:80</c>, <c>&lt;blit id='jump' y='3' len='16' stab='1'/&gt;</c>)
        /// and the oracle drives it every airborne frame from
        /// <c>UnitZombie.as:308</c>, so a port that plays it as an ordinary self-advancing row shows a
        /// <b>frozen launch pose</b> for the whole arc вЂ” which reads as "the jump animation is wrong"
        /// rather than as "the row is not being driven".</para>
        ///
        /// <para><b>Call it before <see cref="SetState"/>, not after.</b> That is the oracle's order and
        /// it is load-bearing on exactly one frame: <c>setStab</c> is called at <c>:308</c> and the
        /// restart at <c>:318</c> (<c>if(animState != animState2) { anims[animState].restart(); }</c>),
        /// and <c>restart()</c> sets <c>f = firstf</c> вЂ” so on the frame the state <i>changes</i> into
        /// <c>jump</c> the pose is discarded and cell 0 is drawn. Posing after <see cref="SetState"/>
        /// would draw the velocity-derived cell one frame early and the launch pose would never be seen.
        /// </para>
        ///
        /// <para><b>Consequence, stated because it looks like a bug:</b> on that one change frame
        /// <c>_state</c> is still the <i>previous</i> row, so <see cref="AnimationFrame.FrameAtProgress"/>
        /// is asked for a cell of the row the unit is leaving. The result is harmless <i>only</i> because
        /// <see cref="SetState"/> discards it вЂ” which is the behaviour above, not an accident to be
        /// repaired. Do not move this call after <see cref="SetState"/> to "get the right row": that
        /// makes the pose survive the change frame and diverges from the oracle.
        /// </para>
        ///
        /// <para><b>The cursor is written unconditionally, like AS3's.</b> <c>setStab</c> does not test
        /// <c>stab</c>, so neither does this вЂ” the caller owns "only pose a row that is <c>stab</c>",
        /// which mirrors the oracle having exactly one call site. The last-drawn cell is invalidated
        /// because the cell <i>is</i> the cursor here: without that, <see cref="Draw"/>'s
        /// unchanged-cell guard would skip the redraw and the row would hold its previous pose.</para>
        /// </summary>
        /// <param name="progress">Normalised pose, <c>0</c> at the start of the row and <c>1</c> at its
        /// end. Clamped by <see cref="AnimationFrame.FrameAtProgress"/> below <c>1</c>, so the last cell
        /// stays reachable.</param>
        public void SetStab(float progress)
        {
            if (!_state.HasFrames)
            {
                return;
            }

            _frame = _state.FrameAtProgress(progress);
            _drawnCell = -1;
        }

        /// <summary>
        /// Park the current state on a 1-based frame and stop advancing вЂ” AS3
        /// <c>vis.osn.gotoAndStop(frame)</c>.
        ///
        /// <para><b>Why <see cref="SetStab"/> is not enough.</b> <c>setStab</c> poses a <c>stab</c>
        /// row from a progress fraction; this is the ordinary stop-on-frame call a MovieClip timeline
        /// gets вЂ” <c>UnitSpriteBot</c> holds frame 1 while asleep and frame 2 after <c>zlo()</c>
        /// (<c>UnitSpriteBot.as:59</c>, <c>:90-93</c>). <see cref="AnimationFrame.Restart"/> (run by
        /// <see cref="SetState"/> on a state change) clears the stop, matching Flash's <c>gotoAndPlay</c>.
        /// </para>
        /// </summary>
        /// <param name="frameNumber">1-based cell within the current state, AS3's frame number.</param>
        /// <returns>True when the current state has frames and the frame was held.</returns>
        public bool HoldFrame(int frameNumber)
        {
            if (!_state.HasFrames)
            {
                return false;
            }

            int offset = Mathf.Clamp(frameNumber - 1, 0, _state.length - 1);
            _frame = _state.firstFrame + offset;
            _stopped = true;
            _timer = 0f;
            _drawnCell = -1;
            if (_renderer != null)
            {
                Draw();
            }

            return true;
        }

        /// <summary>
        /// Advance exactly one animation frame and draw it вЂ” the oracle's whole loop body.
        ///
        /// <para>Public and separate from <see cref="FixedUpdate"/> so a test can drive it
        /// deterministically: <c>FixedUpdate</c> does not run in EditMode, and asserting on a 30 Hz
        /// accumulator would make every animation test a timing test.</para>
        ///
        /// <para>The draw happens <b>before</b> the step, and only while the state is not stopped вЂ” AS3
        /// <c>if(!anims[animState].st) { blit(...); } anims[animState].step();</c>. So the final cell of a
        /// non-replaying row is drawn once and then held, rather than being skipped.</para>
        /// </summary>
        public void AdvanceFrame()
        {
            if (!_state.HasFrames)
            {
                return;
            }

            if (!_stopped)
            {
                Draw();
            }

            _state.Step(ref _frame, ref _stopped);
        }

        void FixedUpdate()
        {
            if (!_state.HasFrames || _frameDuration <= 0f)
            {
                return;
            }

            _timer += Time.fixedDeltaTime;
            while (_timer >= _frameDuration)
            {
                _timer -= _frameDuration;
                AdvanceFrame();
            }
        }

        void Draw()
        {
            if (_forcedCell >= 0)
            {
                DrawCell(_forcedCell);
                return;
            }

            int index = CellIndexFor(_state, _frame);
            if (index < 0 || index == _drawnCell)
            {
                return;
            }

            DrawCell(index);
        }

        void DrawCell(int index)
        {
            if (_definition == null)
            {
                return;
            }

            Sprite[] sheet = _sheetOverride ?? _definition.spriteSheet;
            if (sheet == null || index < 0 || index >= sheet.Length)
            {
                return;
            }

            _drawnCell = index;
            Sprite cell = sheet[index];

            // Anchored, not just assigned: cells sliced from the sheet carry the oracle's pivot while the
            // per-frame resting frame does not, so a unit that starts animating would otherwise jump by
            // the difference. UnitSpriteAnchor derives the offset from the sprite actually drawn, so a
            // correctly-pivoted cell yields zero and a centre-pivoted one yields the correction.
            // `ApplyResolved` is the same single entry point the resting frame used, so a turret's
            // DisplayObject origin вЂ” and a DisplayObject unit's measured feet gap вЂ” cannot disagree
            // between the spawn and the first animated cell.
            UnitSpriteAnchor.ApplyResolved(
                _renderer, cell, _definition, _definition != null ? _definition.id : null, _visualScale);
            ApplyPose();
            _renderer.enabled = _visible && cell != null;
        }

        void ApplyPose()
        {
            if (_visualOffsetPixels != Vector2.zero)
            {
                transform.localPosition += WorldCoordinates.PixelToUnity(_visualOffsetPixels);
            }

            transform.localRotation = Quaternion.Euler(0f, 0f, _visualRotationDegrees);
        }

        /// <summary>
        /// Row-major index into the sliced sheet for a state and cursor, or <c>-1</c> when it cannot be
        /// addressed.
        ///
        /// <para><b>The bounds check is not defensive padding вЂ” it prevents a plausible wrong answer.</b>
        /// <see cref="UnitSheetLayout.CellIndex"/> is plain <c>row * columns + column</c>, so a row one
        /// past the last does not fail: it wraps onto the following row and draws a cell belonging to a
        /// different animation. The importer already reports those states as <c>OutOfRange</c> (11 of
        /// them), so this refuses to draw them instead of drawing something that looks like art.</para>
        ///
        /// <para><c>spriteSheetColumns</c>/<c>Rows</c> are <c>0</c> until the sprite import has run, which
        /// is the correct degradation: nothing is drawn and the resting sprite from
        /// <c>RoomUnitSpawner.ApplySprite</c> stays on screen.</para>
        /// </summary>
        int CellIndexFor(AnimationFrame state, float frame)
        {
            if (_definition == null || !state.HasFrames)
            {
                return -1;
            }

            int columns = _sheetOverride != null ? _overrideColumns : _definition.spriteSheetColumns;
            int rows = _sheetOverride != null ? _overrideRows : _definition.spriteSheetRows;
            if (columns <= 0 || rows <= 0)
            {
                return -1;
            }

            int column = state.CellFor(frame);
            if (state.row < 0 || state.row >= rows || column < 0 || column >= columns)
            {
                return -1;
            }

            return UnitSheetLayout.CellIndex(state.row, column, columns);
        }
    }
}
