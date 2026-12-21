using System;
using System.Globalization;
using PFE.Core;
using PFE.Data.Definitions;
using PFE.Systems.Campaign;
using PFE.Systems.Interaction;
using PFE.Systems.Map;
using PFE.Systems.Map.Scripting;
using PFE.Systems.Security;
using PFE.Sim.Units;
using UnityEngine;

namespace PFE.Entities.Units
{
    /// <summary>
    /// The captive unit — the port of <c>UnitCaptive</c> (<c>UnitCaptive.as:16-150</c>): the
    /// lockpick-gated <c>free()</c> interaction, the opened cage that remains in the room, the 500 XP
    /// reward, the quest increment and the periodic neutral chatter.
    ///
    /// <para><b>The lock is the default difficulty 1.</b> <c>UnitCaptive.as:62-65</c>:
    /// <c>if(param3 == null || param3.@lock.length() == 0) inter.lock = 1;</c>. The captive uses the
    /// same <c>IHoldInteractableForUser</c> + <c>SecurityRules</c> pipeline as a locked door or
    /// container: holding the interaction key runs one physical-lock attempt for
    /// <c>getLockPickTime(lock, tip)</c> ticks, and a successful attempt opens the lock. With the
    /// oracle's default <c>at_once = 0</c> the cage is freed on the <i>next</i> press.</para>
    /// </summary>
    public class UnitCaptiveController : UnitController, IInteractable, IInteractableName,
        IHoldInteractable, IHoldInteractableForUser
    {
        public const string ControllerId = "UnitCaptive";
        public const string MetalDoorOpenSoundId = "metal_door_open";
        public const string CageDisplayId = "cage";
        public const int FreeXpReward = 500;
        public const int DefaultLockDifficulty = 1;
        public const int DefaultLockHp = 10;
        public const int ChatterMinTicks = 1000;
        public const int ChatterMaxTicksExclusive = 1500;

        string _questId = "";
        int _statusCapt;
        int _tr = 1;
        int _sr;
        bool _msex;
        bool _novoi;
        SecurityProfile _lockProfile;

        public string QuestId => _questId;
        public bool IsFreed => _statusCapt > 0;
        public int Tr => _tr;
        public int PonyIndex => _tr;
        public int CageFrame => _sr;
        public int StatusCapt => _statusCapt;

        /// <summary>AS3 <c>novoi</c> — the silent captive (<c>tr == 12</c>): never barks, not even
        /// on release (<c>UnitCaptive.as:58-61, 116-119, 140-143</c>).</summary>
        public bool IsNovoi => _novoi;

        /// <summary>AS3 <c>msex</c> — <c>tr &gt;= 9</c> (<c>UnitCaptive.as:50-57</c>).</summary>
        public bool IsMale => _msex;

        public int LockDifficulty => _lockProfile != null ? _lockProfile.Lock : 0;
        public bool IsLocked => _lockProfile != null && _lockProfile.IsLocked;
        public bool IsSeized => _lockProfile != null && _lockProfile.Lock >= SecurityRules.SeizedLockValue;

        /// <summary>The speech cooldown in ticks — AS3 <c>t_replic</c>, also the chatter timer.</summary>
        public int ReplicCooldownTicks => _replicCooldown;

        /// <summary>Seam for fixtures: receives the XP payout (amount, world position). Null uses the
        /// live player's <c>CharacterStats.AddXp</c>.</summary>
        public Action<int, Vector3> XpGrant { get; set; }

        /// <summary>Seam for fixtures: receives (<c>questId</c>, delta) instead of
        /// <c>CampaignManager.IncQuests</c>.</summary>
        public Action<string, int> QuestIncrement { get; set; }

        /// <summary>Seam for fixtures: receives the quest id instead of starting the land's
        /// <c>itemScripts[questId]</c> via the player's <c>LandItemScriptRunner</c>.</summary>
        public Action<string> QuestItemScript { get; set; }

        /// <summary>Raised when the cage opens (before <see cref="Free"/>'s rewards) so presentation
        /// can play its own open clip even where the unit animator has no <c>open</c> row.</summary>
        public event Action CageOpened;

        public string DisplayName
        {
            get
            {
                if (_statusCapt > 0)
                {
                    return PFE.UI.Common.PfeTextTableProvider.Shared.Text("u", CageDisplayId);
                }

                UnitDefinition def = Definition;
                if (def == null || string.IsNullOrEmpty(def.id))
                {
                    return "captive";
                }

                return PFE.UI.Common.PfeTextTableProvider.Shared.Text("u", def.id);
            }
        }

        public string ActionText
        {
            get
            {
                if (IsFreed) return string.Empty;
                return IsLocked ? "Pick lock" : "free";
            }
        }

        /// <summary>
        /// AS3 <c>UnitCaptive</c>'s constructor (<c>UnitCaptive.as:16-84</c>) reading the placement:
        /// <c>tr</c> (random 1..11 by default, 12 = <c>novoi</c>, &gt;= 9 male), <c>sr</c> (cage frame),
        /// <c>st</c>/<c>statusCapt</c>, and <c>lock</c> (default <c>1</c> when the placement omits it).
        /// </summary>
        public override void ApplyPlacement(UnitInstance placement)
        {
            base.ApplyPlacement(placement);

            _questId = placement != null
                ? (placement.GetAttribute("qid", string.Empty) ?? string.Empty)
                : string.Empty;

            int tr = 0;
            if (placement == null ||
                !int.TryParse(placement.GetAttribute("tr", string.Empty), NumberStyles.Integer,
                              CultureInfo.InvariantCulture, out tr))
            {
                tr = UnityEngine.Random.Range(1, 12);
            }
            _tr = tr;

            _sr = ParseAttributeInt(placement, "sr", 0);

            string statusRaw = placement != null ? placement.GetAttribute("statusCapt", string.Empty) : string.Empty;
            if (string.IsNullOrEmpty(statusRaw) && placement != null)
            {
                statusRaw = placement.GetAttribute("st", string.Empty);
            }
            int.TryParse(statusRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out _statusCapt);

            _msex = _tr >= 9;
            _novoi = _tr == 12;

            string lockRaw = placement != null ? placement.GetAttribute("lock", string.Empty) : string.Empty;
            int lockDifficulty = DefaultLockDifficulty;
            if (!string.IsNullOrEmpty(lockRaw) &&
                int.TryParse(lockRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLock))
            {
                lockDifficulty = parsedLock;
            }

            _lockProfile = new SecurityProfile
            {
                Lock = lockDifficulty,
                LockTip = SecurityLockTip.Pick,
                LockHp = ParseAttributeInt(placement, "lockhp", DefaultLockHp),
                LockLevel = ParseAttributeInt(placement, "locklevel", 0),
                LockAtt = -100f,
            };

            // `t_replic = Math.random() * 1500` (`UnitCaptive.as:83`) — truncated to 0..1499.
            ResetReplicCooldown();
            _replicCooldown = UnityEngine.Random.Range(0, ChatterMaxTicksExclusive);

            if (_statusCapt > 0)
            {
                // Constructor's already-open branch (`UnitCaptive.as:73-81`): no sound, no XP, no
                // quest, no vse — the cage is simply already a cage.
                ApplyOpenedState();
            }
        }

        static int ParseAttributeInt(UnitInstance placement, string key, int fallback)
        {
            if (placement == null) return fallback;
            string raw = placement.GetAttribute(key, string.Empty);
            if (string.IsNullOrEmpty(raw)) return fallback;
            return int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? value
                : fallback;
        }

        /// <summary>AS3 <c>UnitCaptive.control()</c>'s periodic <c>replic("neutral")</c>
        /// (<c>UnitCaptive.as:138-150</c>): every 1000..1499 ticks while the cage is closed and the
        /// captive is not <c>novoi</c>.</summary>
        public override void TickControl()
        {
            base.TickControl();

            if (_statusCapt > 0 || _novoi || !IsAlive) return;

            if (_replicCooldown > 0)
            {
                _replicCooldown--;
            }

            if (_replicCooldown <= 0)
            {
                TryReplic(ReplicKind.Neutral);
                _replicCooldown = UnityEngine.Random.Range(ChatterMinTicks, ChatterMaxTicksExclusive);
            }
        }

        public override bool ReplicUsesMaleForms => _msex;

        public bool CanInteract(GameObject user) => !IsFreed && !IsSeized && IsAlive && IsVisible;

        public int HoldFrames => HoldFramesFor(SecurityRuntime.PlayerObject);

        /// <summary>
        /// AS3 <c>t_action = inter.t_action + pers.getLockPickTime(lock, tip)</c>
        /// (<c>UnitPlayer.as:1976</c>) — a locked captive is held for the pick time (30 ticks, 18
        /// when the lock is below the actor's rank). An unlocked cage is an instant press.
        /// </summary>
        public int HoldFramesFor(GameObject user)
        {
            if (_statusCapt > 0 || _lockProfile == null || !_lockProfile.IsLocked)
            {
                return 0;
            }

            SecurityActor actor = SecurityRuntime.ReadActor(user);
            return SecurityRules.ExtraHoldFrames(_lockProfile, actor);
        }

        public void Interact(GameObject user)
        {
            if (!CanInteract(user)) return;

            if (SimAuthorityContext.PeerRole == SimPeerRole.Client)
            {
                if (HasEntityId) SimInteractCommandLatch.RaiseUnitInteract(EntityId.Hash);
                return;
            }

            if (IsLocked)
            {
                TryPickLock(user);
                return;
            }

            Free();
        }

        void TryPickLock(GameObject user)
        {
            if (_lockProfile == null || !_lockProfile.IsLocked) return;

            SecurityActor actor = SecurityRuntime.ReadActor(user);
            SecurityAttemptResult result = SecurityRules.Resolve(
                _lockProfile, actor, SecurityRuntime.Rng, hasPin: actor.Pins > 0, hasKey: false);

            if (!string.IsNullOrEmpty(result.MessageKey))
            {
                SecurityFeedback.ShowInfo(result.MessageKey);
            }

            // AS3 `Interact.at_once` defaults 0 for a captive: a successful pick clears the lock
            // (`ApplyUnlocked` writes `profile.Lock = 0`), and the next press runs `free()`.
        }

        /// <summary>
        /// AS3 <c>UnitCaptive.free()</c> (<c>UnitCaptive.as:108-136</c>): sound, optional <c>vse</c>,
        /// open visual, interaction off, id → <c>cage</c>, 500 XP, <c>npc = false</c>, faction 0,
        /// quest item script + increment, <c>statusCapt = 1</c>. The opened cage stays in the room.
        /// </summary>
        public void Free()
        {
            if (_statusCapt > 0) return;

            PlayFreeSound();

            ResetReplicCooldown();
            if (!_novoi)
            {
                TryReplic(ReplicKind.Vse);
            }

            _statusCapt = 1;
            if (_lockProfile != null) _lockProfile.Lock = 0;

            PlayOpenVisual();
            AwardExperience();

            SetRuntimeIsNpc(false);
            SetRuntimeFaction(FactionType.Neutral);

            if (!string.IsNullOrEmpty(_questId))
            {
                StartQuestItemScript(_questId);
                IncrementQuest(_questId);
            }
        }

        void ApplyOpenedState()
        {
            if (_lockProfile != null) _lockProfile.Lock = 0;
            SetRuntimeIsNpc(false);
            SetRuntimeFaction(FactionType.Neutral);
        }

        void PlayFreeSound()
        {
            InteractionSoundService?.Play(MetalDoorOpenSoundId, transform.position);
        }

        void PlayOpenVisual()
        {
            UnitAnimator animator = GetComponentInChildren<UnitAnimator>(true);
            if (animator != null && animator.HasState("open"))
            {
                animator.SetState("open");
            }

            CageOpened?.Invoke();
        }

        void AwardExperience()
        {
            if (XpGrant != null)
            {
                XpGrant(FreeXpReward, transform.position);
                return;
            }

            var player = SinglePlayerSlotContext.Current.GetPlayer(0);
            if (player != null && player.CharacterStats != null)
            {
                player.CharacterStats.AddXp(FreeXpReward, transform.position.x, transform.position.y);
            }
        }

        void StartQuestItemScript(string questId)
        {
            if (QuestItemScript != null)
            {
                QuestItemScript(questId);
                return;
            }

            var player = SinglePlayerSlotContext.Current.GetPlayer(0);
            LandItemScriptRunner runner = player != null
                ? player.GetComponent<LandItemScriptRunner>()
                : null;
            runner?.TryRunFor(questId);
        }

        void IncrementQuest(string questId)
        {
            if (QuestIncrement != null)
            {
                QuestIncrement(questId, 1);
                return;
            }

            CampaignManager campaign = CampaignManager.Current;
            if (campaign != null)
            {
                campaign.IncQuests(questId, 1, null, _ => false);
            }
        }

        public override bool Command(string verb, string value)
        {
            if (string.Equals(verb, "free", StringComparison.OrdinalIgnoreCase))
            {
                Free();
                return true;
            }

            return base.Command(verb, value);
        }
    }
}
