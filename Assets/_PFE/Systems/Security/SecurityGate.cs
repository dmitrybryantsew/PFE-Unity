using System;
using System.Globalization;
using PFE.Systems.Map;
using UnityEngine;

namespace PFE.Systems.Security
{
    /// <summary>
    /// The presenter-facing half of the security subsystem: what the prompt says, how long the hold is,
    /// and whether the press was consumed.
    ///
    /// <para><b>Why a static gate rather than a component.</b> The two presenters that need it
    /// (<c>DoorPropPresenter</c>, <c>ContainerPropPresenter</c>) already own their object and their
    /// room, and the state they need lives on the object. A component would have to be added, wired and
    /// destroyed alongside each of them for no gain — and the one thing it would own (the tick) is
    /// already owned once, by <see cref="SecurityRuntime"/>.</para>
    /// </summary>
    public static class SecurityGate
    {
        /// <summary>Whether this object currently has a lock to work — AS3 <c>lock &gt; 0 &amp;&amp; lock &lt; 100</c>.</summary>
        public static bool IsLocked(ObjectInstance obj, RoomInstance room)
        {
            SecurityProfile profile = SecurityRuntime.ProfileFor(obj, room);
            return profile != null && (profile.IsLocked || profile.Mine > 0);
        }

        /// <summary>
        /// The prompt for a locked object — AS3 <c>Interact.update()</c>'s <c>actionText</c> table
        /// (<c>:715-776</c>).
        ///
        /// <para><b>A seized lock has no prompt.</b> AS3 sets <c>actionText = ""</c> for
        /// <c>lockTip == 0</c> and leaves the entry guards to refuse the press
        /// (<c>UnitPlayer.as:1964-1973</c>); a prompt that says "Pick lock" on a lock that can never
        /// open is worse than no prompt.</para>
        /// </summary>
        public static string Prompt(ObjectInstance obj, RoomInstance room, string fallback)
        {
            SecurityProfile profile = SecurityRuntime.ProfileFor(obj, room);
            if (profile == null) return fallback;

            if (profile.Mine > 0)
            {
                return profile.MineTip == 6 ? "Shut off" : "Defuse";
            }

            if (!profile.IsLocked) return fallback;

            switch (profile.LockTip)
            {
                case SecurityLockTip.Terminal:
                    return "Hack";
                case SecurityLockTip.Pick:
                    return "Pick lock";
                case SecurityLockTip.RepairWeapon:
                case SecurityLockTip.RepairPart:
                    return "Fix";
                default:
                    return string.Empty;
            }
        }

        /// <summary>
        /// Extra hold frames a locked object adds on top of its authored <c>time</c> — AS3
        /// <c>t_action = inter.t_action + pers.getLockPickTime(lock, tip)</c>
        /// (<c>UnitPlayer.as:1976</c>).
        ///
        /// <para><b>This is what makes a lock a decision rather than a click.</b> A pick is 30 ticks
        /// (one second) and 18 when the lock is below the actor's rank (<c>Pers.as:2381-2389</c>), so a
        /// player standing in a corridor is exposed for a full second per attempt.</para>
        ///
        /// <para><see cref="user"/> is the interacting actor. When omitted the local player is used
        /// as a legacy fallback for callers that have no user (the F2 readout); a remote peer's hold
        /// must pass the peer's body so the time is computed from their sheet.</para>
        /// </summary>
        public static int ExtraHoldFrames(ObjectInstance obj, RoomInstance room, GameObject user = null)
        {
            SecurityProfile profile = SecurityRuntime.ProfileFor(obj, room);
            if (profile == null) return 0;

            SecurityActor actor = SecurityRuntime.ReadActor(user ?? SecurityRuntime.PlayerObject);
            return SecurityRules.ExtraHoldFrames(profile, actor);
        }

        /// <summary>
        /// Whether a press that reached <paramref name="outcome"/> falls through to the object's own
        /// action (<c>actOsn</c>). AS3 <c>Interact.act()</c> runs <c>actOsn()</c> after a successful lock
        /// check only when <c>at_once &gt; 0</c> (<c>Interact.as:1224-1227</c>); otherwise the lock
        /// opens and the player must press again to loot/open.
        /// </summary>
        public static bool ShouldFallThrough(SecurityGateOutcome outcome, ObjectInstance obj)
        {
            return outcome == SecurityGateOutcome.NotLocked ||
                   (outcome == SecurityGateOutcome.Opened && SecurityRules.ReadAtOnce(obj));
        }

        /// <summary>
        /// Run one press against the object's lock. See <see cref="SecurityRuntime.TryWork"/>.
        /// </summary>
        public static SecurityGateOutcome TryWork(GameObject user, ObjectInstance obj, RoomInstance room)
        {
            SecurityGateOutcome outcome = SecurityRuntime.TryWork(user, obj, room, out SecurityAttemptResult result);

            if (outcome != SecurityGateOutcome.NotLocked)
            {
                Debug.Log($"[Security] {obj?.objectId}: {result.MessageKey} — {SecurityRuntime.Describe(result)}" +
                          (result.Delta != 0 ? $" (delta {result.Delta}, chance {result.SuccessChance:P0})" : string.Empty));

                // AS3 surfaces every lock/mine result through `gui.infoText` (Interact.as:1088-1135).
                if (!string.IsNullOrEmpty(result.MessageKey))
                {
                    string firstArg = result.MessageKey == "unTermLockFail" && result.LockAttAfter > 0f
                        ? Mathf.RoundToInt(result.LockAttAfter).ToString(CultureInfo.InvariantCulture)
                        : null;
                    SecurityFeedback.ShowInfo(result.MessageKey, firstArg);
                }
            }

            return outcome;
        }

        /// <summary>
        /// The <c>keyCrack</c> action (<c>UnitPlayer.as:2003-2012</c>, <c>Ctr.as:30</c>): use the
        /// <c>runa</c>/<c>reboot</c> bypass when the lock outmatches the actor, or trigger a signal
        /// mine. Returns true when the press did something.
        /// </summary>
        public static bool TryBypass(GameObject user, ObjectInstance obj, RoomInstance room)
        {
            if (obj == null) return false;

            bool used = SecurityRuntime.TryBypass(user, obj, room, out string messageKey);
            if (used && !string.IsNullOrEmpty(messageKey))
            {
                SecurityFeedback.ShowInfo(messageKey);
            }

            return used;
        }
    }

    /// <summary>
    /// The HUD seam for security <c>gui.infoText(key, …)</c> lines — terminal results, lock
    /// failures, and bypass confirmations. Static for the same reason
    /// <c>EnvironmentHazardFeedback</c> is: the publisher is a static rules class with no resolver,
    /// and the subscriber is the HUD bootstrapper. Nothing subscribed is a no-op.
    /// </summary>
    public static class SecurityFeedback
    {
        public static event Action<string, string> InfoShown;

        public static int ListenerCount => InfoShown?.GetInvocationList().Length ?? 0;

        public static void ShowInfo(string infoKey, string firstArgument = null)
        {
            if (string.IsNullOrEmpty(infoKey)) return;
            InfoShown?.Invoke(infoKey, firstArgument);
        }
    }

    /// <summary>
    /// A presenter whose GameObject stands for a map object that can carry a lock — implemented by
    /// <c>DoorPropPresenter</c> and <c>ContainerPropPresenter</c>.
    ///
    /// <para><b>Why an interface rather than two casts in the consumer.</b> The only consumer is the F2
    /// Security tab, which has to answer "what lock am I looking at" from
    /// <c>PlayerController.CurrentInteractTarget</c> — typed <c>IInteractable</c>, which says nothing
    /// about locks. Casting to the two presenter types would work today and would silently stop
    /// covering the third presenter that gains a lock tomorrow; the members already exist on both
    /// presenters under these exact names, so implementing this costs one word per class and no new
    /// state.</para>
    /// </summary>
    public interface ISecurityObject
    {
        /// <summary>The map object this presenter draws.</summary>
        ObjectInstance ObjectInstance { get; }

        /// <summary>The room the object belongs to — the scope its profile and alarm live in.</summary>
        RoomInstance Room { get; }
    }
}
