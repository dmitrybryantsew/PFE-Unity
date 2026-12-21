using UnityEngine;

namespace PFE.Systems.Combat
{
    /// <summary>
    /// How a transmitter is bolted to the world — AS3 <c>UnitTransmitter.cep</c>
    /// (<c>putLoc():45-67</c>). <see cref="Free"/> is the oracle's <c>-1</c>.
    /// </summary>
    public enum TransmitterMountKind
    {
        /// <summary><c>cep == -1</c> — no surface found; the row's resting art and no <c>fixed</c>.</summary>
        Free = -1,

        /// <summary><c>cep == 0</c> — the shelf-box placement (<c>new UnitTransmitter("box")</c>).</summary>
        Box = 0,

        /// <summary><c>cep == 1</c> — hung from a ceiling tile.</summary>
        Ceiling = 1,

        /// <summary><c>cep == 2</c> — bolted to a left wall.</summary>
        LeftWall = 2,

        /// <summary><c>cep == 3</c> — bolted to a right wall.</summary>
        RightWall = 3
    }

    /// <summary>
    /// One resolved <c>putLoc()</c> branch: where the body moves, which frame of the two-cell
    /// <c>transmitter</c> sheet it draws, how it is turned, and whether it is pinned.
    /// </summary>
    public readonly struct TransmitterMountPlacement
    {
        public TransmitterMountPlacement(
            TransmitterMountKind kind, Vector2 offsetPixels, int visualFrameIndex,
            float rotationDegrees, bool mirrorVisual, bool isFixed)
        {
            Kind = kind;
            OffsetPixels = offsetPixels;
            VisualFrameIndex = visualFrameIndex;
            RotationDegrees = rotationDegrees;
            MirrorVisual = mirrorVisual;
            IsFixed = isFixed;
        }

        public readonly TransmitterMountKind Kind;

        /// <summary>Room-local pixel delta applied to the spawn position, y-up.</summary>
        public readonly Vector2 OffsetPixels;

        /// <summary>Zero-based index into <c>transmitter</c>'s two-cell sheet.</summary>
        public readonly int VisualFrameIndex;

        /// <summary>Visual-only z rotation in Unity degrees.</summary>
        public readonly float RotationDegrees;

        /// <summary><c>vis.osn.scaleX = -1</c> for the right-wall mount.</summary>
        public readonly bool MirrorVisual;

        /// <summary>AS3 <c>fixed = true</c> — gravity and motor position writes skip the body.</summary>
        public readonly bool IsFixed;

        public bool IsMounted => Kind != TransmitterMountKind.Free;

        /// <summary>The oracle's untouched branch: frame 1, no offset, no pin.</summary>
        public static TransmitterMountPlacement FreeStanding =>
            new TransmitterMountPlacement(TransmitterMountKind.Free, Vector2.zero, 0, 0f, false, false);

        /// <summary><c>new UnitTransmitter("box")</c> — cep 0, frame 1, pinned to its shelf.</summary>
        public static TransmitterMountPlacement ShelfBox =>
            new TransmitterMountPlacement(TransmitterMountKind.Box, Vector2.zero, 0, 0f, false, true);
    }

    /// <summary>
    /// The transmitter's arithmetic, offline-testable: AS3 <c>UnitTransmitter</c>
    /// (<c>fe/unit/UnitTransmitter.as</c>) — the constructor's <c>dist</c>/<c>distdam</c>
    /// (<c>:9-13</c>), <c>putLoc():38-67</c>, <c>expl():69-72</c> and <c>control():89-136</c>.
    ///
    /// <para><b>Why a separate class.</b> Same reason as <see cref="ThunderHeadRules"/>: the module
    /// that drives it is a plain decision engine, so every number the behaviour turns on lives here
    /// where a fixture can pin it without a <c>GameObject</c>, a room or a <c>TileQuery</c>.</para>
    ///
    /// <para><b>The damage is not linear, and that is the whole point of the oracle's two-step.</b>
    /// <c>_loc1_ = (distdam - rasst) / distdam</c> then <c>if(_loc1_ &lt; 0.5) _loc1_ *= 2; else
    /// _loc1_ = 1</c> — a <b>plateau of 1.0 for the inner half</b> of the radius and a doubled-slope
    /// taper over the outer half. The previous port used the raw linear term, so a transmitter dealt
    /// <i>half</i> damage at 200 px where the oracle deals full — and half again as much as it should
    /// at every distance below 200.</para>
    /// </summary>
    public static class TransmitterRules
    {
        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  Constants (UnitTransmitter.as:9-13, :69-136)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary><c>:11</c> — <c>dist = 1000</c>: the hum and particle radius.</summary>
        public const float HumRangePixels = 1000f;

        /// <summary><c>:13</c> — <c>distdam = 400</c>: the damage radius.</summary>
        public const float DamageRangePixels = 400f;

        /// <summary><c>:95</c> — <c>upKoef += 0.05</c> on every third tick.</summary>
        public const float RampStep = 0.05f;

        /// <summary><c>:91</c> — the ramp's cadence, <c>aiTCh % 3 == 1</c>.</summary>
        public const int RampIntervalTicks = 3;

        /// <summary><c>:105</c> — <c>necronoise</c> on <c>aiTCh % 15 == 1</c>.</summary>
        public const int ParticleIntervalTicks = 15;

        /// <summary><c>:117</c> — the damage pulse on <c>aiTCh % 30 == 1</c>.</summary>
        public const int DamageIntervalTicks = 30;

        /// <summary><c>:71</c> — <c>newPart("metal", 4)</c>.</summary>
        public const int MetalPartsOnDeath = 4;

        /// <summary><c>:1</c> — the row's own <c>&lt;snd run='transmitter'&gt;</c>.</summary>
        public const string SoundId = "transmitter";

        /// <summary><c>:107</c> — <c>Emitter.emit("necronoise", …)</c>.</summary>
        public const string ParticleId = "necronoise";

        /// <summary><c>:107</c> — <c>Y - 10</c> in AS3's y-down space, i.e. <b>10 px above</b> the feet.</summary>
        public const float NecroNoiseOffsetPixels = 10f;

        /// <summary><c>:42</c> — <c>getAbsTile(param2, param3 + 10).phis == 0</c>.</summary>
        public const float GroundProbeBelowPixels = 10f;

        /// <summary><c>:44</c> — <c>getAbsTile(param2, param3 - 50).phis</c>.</summary>
        public const float CeilingProbeAbovePixels = 50f;

        /// <summary><c>:50, :58</c> — <c>getAbsTile(param2 ± 40, param3 - 10).phis</c>.</summary>
        public const float WallProbePixels = 40f;

        /// <summary>The same probes' <c>param3 - 10</c> in AS3, i.e. 10 px above the feet.</summary>
        public const float WallProbeAbovePixels = 10f;

        /// <summary><c>:46</c> — a ceiling mount moves up (<c>param3 -= 10</c>, y-down).</summary>
        public const float CeilingOffsetPixels = 10f;

        /// <summary>The <c>1</c> in <c>(40 - scX) / 2 - 1</c> (<c>:52, :60</c>).</summary>
        public const float WallOffsetInsetPixels = 1f;

        /// <summary><c>:46, :52, :60</c> — <c>vis.osn.gotoAndStop(2)</c>, the mounted frame.</summary>
        public const int MountedVisualFrameIndex = 1;

        /// <summary><c>:40</c> — the constructor's <c>vis.osn.gotoAndStop(1)</c>, the standing frame.</summary>
        public const int FreeVisualFrameIndex = 0;

        /// <summary>
        /// <c>:46</c> — <c>vis.osn.rotation = 90</c>. Flash rotates <b>clockwise</b> and Unity's
        /// positive z is counter-clockwise, so the same picture is <c>-90</c> here.
        /// </summary>
        public const float CeilingRotationDegrees = -90f;

        /// <summary>
        /// AS3 <c>Obj.getRasst2()</c> (<c>Obj.as:196-206</c>) measures the PLAYER from
        /// <c>Y - scY * 0.75</c> — three quarters up the body, not the feet.
        /// </summary>
        public const float PlayerAimHeightFraction = 0.75f;

        /// <summary>The same formula's own side: <c>Y - scY / 2</c>, the body centre.</summary>
        public const float SelfCentreHeightFraction = 0.5f;

        /// <summary>The attribute <c>Location.as:2015</c> tests on a shelf box.</summary>
        public const string ShelfBoxAttribute = "transm";

        /// <summary>The value that attribute carries on the 15 shipped <c>rooms_canter</c> boxes.</summary>
        public const string ShelfBoxAttributeValue = "1";

        /// <summary>The marker the box spawn writes so <c>putLoc</c> keeps cep 0.</summary>
        public const string BoxMountMarker = "box";

        /// <summary>AS3's <c>Box.Y1 - 1</c>: one pixel above the box's top edge.</summary>
        public const float ShelfTopInsetPixels = 1f;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  Falloff (UnitTransmitter.as:89-136)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// The oracle's two-step falloff, for any radius:
        /// <c>f = (range - d) / range; if(f &lt; 0.5) f *= 2; else f = 1;</c>.
        /// </summary>
        /// <remarks>
        /// <b>The <c>else</c> is what makes the plateau.</b> A value at or above 0.5 snaps to 1
        /// instead of staying where the division put it, so anything inside the inner half of the
        /// radius is full strength. Below 0.5 the doubling turns the remaining half into a straight
        /// 1 → 0 taper. The result is clamped to 0..1 because AS3 lets the raw term go negative past
        /// the radius and every caller gates on distance first anyway.
        /// </remarks>
        public static float ProximityFactor(float distancePixels, float rangePixels)
        {
            if (rangePixels <= 0f) return 0f;

            float factor = (rangePixels - distancePixels) / rangePixels;
            if (factor < 0.5f)
            {
                factor *= 2f;
            }
            else
            {
                factor = 1f;
            }

            return Mathf.Clamp01(factor);
        }

        /// <summary><c>distdam = 400</c>: 1.0 through 200 px, then 0.5 at 300, 0 at 400.</summary>
        public static float DamageFactor(float distancePixels)
            => ProximityFactor(distancePixels, DamageRangePixels);

        /// <summary><c>dist = 1000</c>: the same shape, plateau through 500 px.</summary>
        public static float HumFactor(float distancePixels)
            => ProximityFactor(distancePixels, HumRangePixels);

        /// <summary><c>upKoef += 0.05</c> — the warm-up that fades the hum and the particles in.</summary>
        /// <remarks>
        /// AS3 never clamps the accumulator; it is only ever read through
        /// <c>_loc1_ &gt; this.upKoef</c> against a term that is itself at most 1, so a value above 1
        /// has no effect. Clamping here keeps the field a volume and stops a long-lived transmitter
        /// from carrying a meaningless 47.
        /// </remarks>
        public static float AdvanceUpKoef(float upKoef)
            => Mathf.Min(1f, upKoef + RampStep);

        /// <summary>
        /// <c>if(_loc1_ &gt; this.upKoef) _loc1_ = this.upKoef;</c> (<c>:100-103</c>) — the proximity
        /// term capped by the warm-up.
        /// </summary>
        public static float AudibleVolume(float proximity, float upKoef)
            => Mathf.Clamp01(Mathf.Min(proximity, upKoef));

        /// <summary><c>aiTCh % 3 == 1</c> — the hum, the ramp and the particle gate all share it.</summary>
        public static bool IsRampTick(int tickIndex) => tickIndex % RampIntervalTicks == 1;

        /// <inheritdoc cref="IsRampTick"/>
        public static bool IsParticleTick(int tickIndex) => tickIndex % ParticleIntervalTicks == 1;

        /// <inheritdoc cref="IsRampTick"/>
        public static bool IsDamageTick(int tickIndex) => tickIndex % DamageIntervalTicks == 1;

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  Distance (Obj.as:196-206)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>Obj.getRasst2()</c> for a transmitter against the player: <c>dx</c> feet-to-feet,
        /// <c>dy</c> from <b>three quarters up the player</b> to <b>halfway up the transmitter</b>.
        /// </summary>
        /// <remarks>
        /// <b>It is not a centre-to-centre distance.</b> <c>Obj.as:204-206</c> overrides the ordinary
        /// half-height pair when the target is <c>World.w.gg</c>: <c>player.Y - player.scY * 0.75</c>
        /// against <c>this.Y - this.scY / 2</c>. Both are AS3 y-down pixel coordinates, so the port's
        /// y-up feet plus the same fractions produce the same length.
        /// </remarks>
        public static float DistancePixels(
            Vector2 selfFeetPixels, Vector2 selfSizePixels,
            Vector2 playerFeetPixels, Vector2 playerSizePixels)
        {
            float dx = playerFeetPixels.x - selfFeetPixels.x;
            float selfY = selfFeetPixels.y + selfSizePixels.y * SelfCentreHeightFraction;
            float playerY = playerFeetPixels.y + playerSizePixels.y * PlayerAimHeightFraction;
            float dy = playerY - selfY;
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        // ─────────────────────────────────────────────────────────────────────────────────────────
        //  putLoc (UnitTransmitter.as:38-67)
        // ─────────────────────────────────────────────────────────────────────────────────────────

        /// <summary>
        /// <c>param2 ± ((40 - scX) / 2 - 1)</c> — the 4 px nudge toward the wall for the 30 px
        /// transmitter body.
        /// </summary>
        public static float WallOffsetPixels(float spriteWidthPixels)
            => (WallProbePixels - spriteWidthPixels) / 2f - WallOffsetInsetPixels;

        /// <summary>
        /// <c>putLoc()</c>'s branch ladder, in the oracle's order.
        /// </summary>
        /// <param name="groundEmpty">
        /// <c>getAbsTile(X, Y + 10).phis == 0</c> — already y-up translated. <b>False short-circuits
        /// the whole method</b>: a transmitter standing on something is left exactly where it was
        /// placed, with cep still -1.
        /// </param>
        /// <param name="ceilingSolid"><c>getAbsTile(X, Y - 50).phis</c>.</param>
        /// <param name="leftWallSolid"><c>getAbsTile(X - 40, Y - 10).phis</c>.</param>
        /// <param name="rightWallSolid"><c>getAbsTile(X + 40, Y - 10).phis</c>.</param>
        /// <param name="spriteWidthPixels">AS3 <c>scX</c> — 30 for <c>transmitter</c>.</param>
        /// <remarks>
        /// <b>The order is the oracle's and it is not symmetric.</b> Ceiling wins over either wall,
        /// and the left wall wins over the right; only the three <c>else if</c> arms set
        /// <c>fixed</c>. The frame is 2 (index 1) in every mounted branch.
        /// </remarks>
        public static TransmitterMountPlacement ResolveMount(
            bool groundEmpty, bool ceilingSolid, bool leftWallSolid, bool rightWallSolid,
            float spriteWidthPixels)
        {
            if (!groundEmpty)
            {
                return TransmitterMountPlacement.FreeStanding;
            }

            if (ceilingSolid)
            {
                return new TransmitterMountPlacement(
                    TransmitterMountKind.Ceiling,
                    new Vector2(0f, CeilingOffsetPixels),
                    MountedVisualFrameIndex,
                    CeilingRotationDegrees,
                    mirrorVisual: false,
                    isFixed: true);
            }

            float wallShift = WallOffsetPixels(spriteWidthPixels);

            if (leftWallSolid)
            {
                return new TransmitterMountPlacement(
                    TransmitterMountKind.LeftWall,
                    new Vector2(-wallShift, 0f),
                    MountedVisualFrameIndex,
                    0f,
                    mirrorVisual: false,
                    isFixed: true);
            }

            if (rightWallSolid)
            {
                return new TransmitterMountPlacement(
                    TransmitterMountKind.RightWall,
                    new Vector2(wallShift, 0f),
                    MountedVisualFrameIndex,
                    0f,
                    mirrorVisual: true,
                    isFixed: true);
            }

            return TransmitterMountPlacement.FreeStanding;
        }

        /// <summary>
        /// <c>Location.as:2015-2018</c> — should this box carry a shelf transmitter?
        /// </summary>
        /// <remarks>
        /// AS3's gate is <c>Location.createTransmitter</c>: <c>if(Box.wall || !Box.shelf) return
        /// false;</c> (<c>:1279-1282</c>). <c>ObjectInstance.IsShelf</c> already folds in the
        /// <c>wall</c> and <c>scX &lt; 40</c> rules, so the caller passes its answer; the two string
        /// tests are the placement fact. A procedural land's 50 % roll is deliberately not modelled
        /// here — all 15 shipped carriers are authored rooms.
        /// </remarks>
        public static bool SpawnsShelfTransmitter(bool isBoxPlacement, string transmAttribute, bool isShelf)
        {
            return isBoxPlacement
                   && isShelf
                   && string.Equals((transmAttribute ?? string.Empty).Trim(),
                                    ShelfBoxAttributeValue, System.StringComparison.Ordinal);
        }

        /// <summary><c>Box.Y1 - 1</c> — the transmitter's feet, one pixel above the box's top.</summary>
        public static float ShelfTransmitterFeetY(float boxFeetY, float boxHeightPixels)
            => boxFeetY + boxHeightPixels + ShelfTopInsetPixels;
    }
}
