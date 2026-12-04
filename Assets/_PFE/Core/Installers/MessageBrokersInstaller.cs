using System;
using VContainer;
using VContainer.Unity;
using MessagePipe;
using PFE.Core;
using PFE.Core.Input;
using PFE.Core.Messages;
using PFE.Core.Time;
using PFE.Systems.Audio;
using PFE.Systems.Combat;
using PFE.Data.Definitions;
using PFE.Data.Definitions.Campaign;
using PFE.Systems.Map;
using PFE.Systems.Map.Rendering;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Physics;
using PFE.Systems.Particles;
using PFE.Systems.Particles.Adapters;
using PFE.Systems.Particles.Rendering;
using PFE.Data;
using PFE.Entities.Player;
using PFE.Entities.Units;
using PFE.Systems.Weapons;
using PFE.Core.Rng;
using PFE.Core.Ids;
using PFE.Core.Scripting;
using PFE.Sim.State;
using PFE.Systems.Campaign;
using PFE.Systems.Trade;
using PFE.UI.Common;
using PFE.UI.PipBuck;
using UnityEngine;

/// <summary>
/// The MessagePipe brokers, one per message type. Nothing else in the container is registered here, and
/// nothing here may move: a message type used without a broker publishes into nothing.
///
/// <para>One slice of <see cref="GameLifetimeScope.Configure"/>'s body, moved verbatim: the
/// registration order across the six installers is the boot order and is the contract.</para>
/// </summary>
internal static class MessageBrokersInstaller
{
    public static void Install(IContainerBuilder builder, GameLifetimeScope owner)
    {
        // === MessagePipe Event System ===
        var pipe = builder.RegisterMessagePipe();
        // Input messages
        builder.RegisterMessageBroker<JumpMessage>(pipe);
        builder.RegisterMessageBroker<AttackMessage>(pipe);
        builder.RegisterMessageBroker<InteractMessage>(pipe);
        builder.RegisterMessageBroker<DashMessage>(pipe);
        builder.RegisterMessageBroker<TeleportMessage>(pipe);
        // R. Registered here because the publisher (InputReader) and the subscriber (PlayerController)
        // both already existed once the action was added — an unregistered broker publishes into
        // nothing, which is exactly how HealMessage was dead (see below).
        builder.RegisterMessageBroker<ReloadMessage>(pipe);
        // Spells. C (keyDef, supportive cast), T (keyMagic, magic weapon) and Z/X (keySpell1/2) — the
        // four keys AS3 binds to magic (Ctr.as:24-25, :62-65). All three brokers are registered in the
        // same pass that added the actions, because the HealMessage failure mode is invisible: an
        // unregistered broker accepts the publish and delivers to nobody, with no error anywhere.
        // SpellHotkeyMessage carries its own Slot, so one broker serves all four slots.
        builder.RegisterMessageBroker<SpellCastMessage>(pipe);
        builder.RegisterMessageBroker<MagicWeaponMessage>(pipe);
        builder.RegisterMessageBroker<GrenadeMessage>(pipe);
        builder.RegisterMessageBroker<SpellHotkeyMessage>(pipe);
        // Punch (the unarmed attack, bound to the same key as AttackMessage). Missing exactly like
        // HealMessage below was: InputReader publishes it, LocalPlayerInputSampler and PlayerController
        // subscribe it, and no broker existed — so the whole unarmed path was dead with no error. The
        // completeness test (MessagePipeBrokerCompletenessTests) is what found it; that fixture now
        // fails on any message type that is used without a registration.
        builder.RegisterMessageBroker<PunchMessage>(pipe);
        // Combat messages
        builder.RegisterMessageBroker<DamageDealtMessage>(pipe);
        builder.RegisterMessageBroker<DamageTakenMessage>(pipe);
        // HealMessage was declared in GameMessages.cs and consumed by
        // PFE.Systems.Combat.FloatingTextManager, but never registered — so every heal published
        // into a broker that did not exist and no floating "+N" ever appeared. Registering the
        // broker is the whole fix; both publisher and subscriber already existed.
        builder.RegisterMessageBroker<HealMessage>(pipe);
        builder.RegisterMessageBroker<WeaponFiredMessage>(pipe);
        builder.RegisterMessageBroker<WeaponReloadStartedMessage>(pipe);
        builder.RegisterMessageBroker<WeaponReloadCompletedMessage>(pipe);
        builder.RegisterMessageBroker<WeaponDurabilityChangedMessage>(pipe);
        // Map messages
        builder.RegisterMessageBroker<LandTransitionMessage>(pipe);
        // The one request that actually rebuilds the world: CampaignManager publishes, MapBridge builds.
        builder.RegisterMessageBroker<LandBuildRequestMessage>(pipe);
        // The camp's wall map (allact='map') and a `travel` NPC both publish this.
        builder.RegisterMessageBroker<TravelMapOpenedMessage>(pipe);
        // A trader NPC publishes this; PipBuckBootstrapper's subscriber opens page 4 with the vendor
        // context. Registered here because a broker that does not exist accepts the publish and
        // delivers to nobody, silently — the HealMessage failure above.
        builder.RegisterMessageBroker<VendorOpenedMessage>(pipe);
        // A doctor (`doc`/`vdoc`, or `adoc` past its first repair) publishes this; the bootstrapper's
        // subscriber opens page 6. Page 6 is still a stub, and that is the point: the Oracle's answer
        // to a doctor is "open the clinic", so the port's answer is "open the clinic, which is a stub
        // that says so" rather than "consume the interaction and do nothing".
        builder.RegisterMessageBroker<ClinicOpenedMessage>(pipe);
        builder.RegisterMessageBroker<TutorialPromptMessage>(pipe);
        builder.RegisterMessageBroker<ObjectiveMarkerMessage>(pipe);
        // Campaign event surface (CampaignControl C3). The campaign used to mutate its own trigger and
        // quest collections and tell nobody, so nothing could bind a hook to "a quest advanced". These
        // four are the equivalent of the LandTransitionMessage seam, for progression rather than travel.
        builder.RegisterMessageBroker<TriggerChangedMessage>(pipe);
        builder.RegisterMessageBroker<QuestStateChangedMessage>(pipe);
        builder.RegisterMessageBroker<LandEnteredMessage>(pipe);
        builder.RegisterMessageBroker<CheckpointActivatedMessage>(pipe);
        // Script presentation surface. AS3 routes `dial`/`dialog`/`inform`/`landlevel` through one
        // function (GUI.dialText), so there is one message; `control off/on` is a second because the
        // lock is held and released by name; `gui off/on`, `black` and `dblack` are a third because
        // they drive one overlay. Registered here for the same reason as HealMessage above — a broker
        // that does not exist accepts the publish and delivers to nobody, silently.
        builder.RegisterMessageBroker<ScriptDialogueMessage>(pipe);
        builder.RegisterMessageBroker<ScriptControlLockMessage>(pipe);
        builder.RegisterMessageBroker<ScriptOverlayMessage>(pipe);
        // RPG messages
        builder.RegisterMessageBroker<LevelUpMessage>(pipe);
        builder.RegisterMessageBroker<SkillLevelChangedMessage>(pipe);
        builder.RegisterMessageBroker<StatsChangedMessage>(pipe);
        builder.RegisterMessageBroker<XpGainedMessage>(pipe);
        builder.RegisterMessageBroker<PerkAddedMessage>(pipe);
        builder.RegisterMessageBroker<TraumaChangedMessage>(pipe);

    }
}
