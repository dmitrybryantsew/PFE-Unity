using PFE.Character;
using PFE.Sim.Replication;
using UnityEngine;

namespace PFE.Net
{
    /// <summary>
    /// The one place a body's colours cross between the runtime model and the wire.
    ///
    /// <para><b>Why a codec and not two conversions.</b> The loadout builder writes the appearance and
    /// the remote body reads it back; if each kept its own channel order or its own rounding, a peer
    /// would arrive tinted one way and be redrawn another, and the mismatch would look like a
    /// replication fault rather than a copy-paste one. Both directions live here so a change to the
    /// channel list cannot be made on only one side.</para>
    ///
    /// <para><b>Rounding.</b> Every channel in <see cref="CharacterAppearance"/> is authored as a
    /// <c>Color32</c>, whose <c>Color</c> conversion is exactly <c>value / 255</c>, so the round trip is
    /// lossless. <c>RoundToInt</c> rather than a truncating cast is still load-bearing: a cast would
    /// take a white coat of <c>232</c> down to <c>231</c> on every hop, and the host's copy of the peer
    /// would drift one shade per re-announcement.</para>
    /// </summary>
    public static class PfePeerAppearanceCodec
    {
        public static SimPeerAppearance ToWire(CharacterAppearance appearance)
        {
            if (appearance == null)
            {
                // Five black channels are an invisible pony. A null appearance means "nobody chose
                // one", which the receiver must draw as the shipped default body.
                appearance = CharacterAppearance.CreateDefault();
            }

            return new SimPeerAppearance
            {
                Fur = ToWireColor(appearance.furColor),
                PrimaryHair = ToWireColor(appearance.primaryHairColor),
                SecondaryHair = ToWireColor(appearance.secondaryHairColor),
                Eye = ToWireColor(appearance.eyeColor),
                Magic = ToWireColor(appearance.magicColor),
                HairStyle = ClampStyle(appearance.hairStyle),
                EyeStyle = ClampStyle(appearance.eyeStyle),
                ShowSecondaryHair = appearance.showSecondaryHair,
            };
        }

        /// <summary>
        /// The reverse direction. A fresh instance every time, never a shared one: the body assigns it
        /// to its own assembler, and a cached object would let two peers share one appearance — the
        /// exact aliasing bug <c>CharacterProfile.Clone</c> exists to prevent.
        /// </summary>
        public static CharacterAppearance FromWire(in SimPeerAppearance wire)
        {
            var appearance = CharacterAppearance.CreateDefault();
            appearance.furColor = FromWireColor(wire.Fur);
            appearance.primaryHairColor = FromWireColor(wire.PrimaryHair);
            appearance.secondaryHairColor = FromWireColor(wire.SecondaryHair);
            appearance.eyeColor = FromWireColor(wire.Eye);
            appearance.magicColor = FromWireColor(wire.Magic);
            appearance.hairStyle = wire.HairStyle;
            appearance.eyeStyle = wire.EyeStyle;
            appearance.showSecondaryHair = wire.ShowSecondaryHair;
            return appearance;
        }

        private static SimPeerColor ToWireColor(Color color)
        {
            return new SimPeerColor(ToByte(color.r), ToByte(color.g), ToByte(color.b), ToByte(color.a));
        }

        private static byte ToByte(float channel)
        {
            return (byte)Mathf.Clamp(Mathf.RoundToInt(channel * 255f), 0, 255);
        }

        private static Color FromWireColor(SimPeerColor color)
        {
            return new Color32(color.R, color.G, color.B, color.A);
        }

        /// <summary>The style indices are <c>[Range(1, 10)]</c> in the runtime model and the assembler
        /// indexes sprite tables by them, so an out-of-range value is clamped rather than passed
        /// through — the reader clamps too, for a sender that is not this codec.</summary>
        private static byte ClampStyle(int style)
        {
            if (style < SimPeerAppearance.MinStyle) return SimPeerAppearance.MinStyle;
            return style > SimPeerAppearance.MaxStyle ? SimPeerAppearance.MaxStyle : (byte)style;
        }
    }
}
