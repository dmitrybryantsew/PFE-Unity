// Opt-in, in-world "expected vs actual" overlay for multiplayer sync.
//
// WHY THIS EXISTS
// netcheck turns most visual questions into numbers, but the one thing numbers cannot show is the
// SHAPE of a desync: "the peer's body is 9 px behind" reads identically whether the ghost is
// smoothly trailing, frozen at a stale sample, or snapping back and forth. This overlay draws the
// three facts side by side on the frame that has the fault, so a reviewer needs two seconds instead
// of a video scrub:
//
//   * a marker where this machine DRAWS the peer  (what the player sees)
//   * a marker where the HOST says the peer is    (the newest replicated sample)
//   * a tether between them, coloured by error    (green < 4 px, yellow 4-16, red > 16)
//
// Plus a facing tick, the aim pair (what the peer's command carried vs what the mount used), and a
// small status bar that names extrapolation/starvation/snap above the body.
//
// WHY IT COSTS NOTHING WHEN DISABLED
// The component is only ADDED to the session's GameObject when
// <see cref="PFE.Core.Profiling.PfeNetHarnessFlags.VisualDebug"/> is set at initialise time. With the
// flag off there is no component, so there is no OnGUI callback and no allocation — not "an early
// return per frame", which still pays for the callback and still shows up in a profile.
//
// WHY IMGUI AND NOT GIZMOS OR GL
// Debug.DrawLine and OnDrawGizmos are Scene-view / editor-only and draw nothing in a built player,
// which is exactly where a review run happens. Immediate-mode GL requires a material and a
// post-render hook and is easy to get subtly wrong on a target this project has to keep working in
// both windowed and headless modes. GUI.DrawTexture with the built-in white texture is one call per
// primitive and works identically in a player and the editor.
//
// This class reads the session's internal fields on purpose: it exists to show live state, and a
// snapshot type would be a copy that can disagree with what is drawn.

using System.Globalization;
using PFE.Core.Profiling;
using UnityEngine;

namespace PFE.Net
{
    internal sealed class PfeNetSyncDebugOverlay : MonoBehaviour
    {
        // Error bands, in game pixels. Green is "a frame of interpolation", yellow is "visible if you
        // look for it", red is "a player would call this desynced".
        private const float GreenMaxPx = 4f;
        private const float YellowMaxPx = 16f;

        private const float MarkerSize = 7f;
        private const int TetherDashes = 12;
        private const float DashSize = 2f;
        private const float StatusBarWidth = 46f;
        private const float StatusBarHeight = 4f;

        private PfeReplicationSession _session;
        private Camera _camera;
        private GUIStyle _label;
        private Texture2D _white;

        internal void Init(PfeReplicationSession session)
        {
            _session = session;
        }

        private void OnGUI()
        {
            // The flag is re-checked rather than trusted: the component can outlive a session that
            // was reconfigured, and a review run that turned the overlay off must stop drawing.
            if (!PfeNetHarnessFlags.VisualDebug) return;
            if (_session == null) return;

            if (_camera == null) _camera = Camera.main;
            if (_camera == null) return;

            if (_white == null) _white = Texture2D.whiteTexture;
            if (_label == null)
            {
                _label = new GUIStyle(GUI.skin.label);
                _label.fontSize = 10;
            }

            DrawBodies();
            DrawLocalPlayerReconcile();
        }

        private void DrawBodies()
        {
            var bodies = _session._bodies;
            for (int i = 0; i < bodies.Count; i++)
            {
                PfeRemoteBody body = bodies[i];
                if (body == null || !body.HasReplicatedTarget) continue;

                Vector2 drawn;
                Vector2 truth;
                if (!TryProject(body.WorldPosition, out drawn)) continue;
                if (!TryProject(body.ReplicatedTargetWorld, out truth)) continue;

                float drift = body.DisplayDriftPixels;
                Color tint = drift <= GreenMaxPx ? Color.green
                    : drift <= YellowMaxPx ? Color.yellow
                    : Color.red;

                DrawMarker(drawn, Color.cyan);   // what is drawn here
                DrawMarker(truth, tint);         // what the wire said
                DrawTether(drawn, truth, tint);

                // Facing: a short tick from the drawn marker in the direction the sprite faces.
                int facing = body.RootFacing;
                DrawRect(new Rect(drawn.x + (facing < 0 ? -MarkerSize * 2f : MarkerSize),
                                  drawn.y - 1f, MarkerSize * 2f, 2f), Color.magenta);

                // Aim pair, only for a simulated body: a display body has no mount to disagree with.
                if (body.IsSimulated)
                {
                    DrawRay(drawn, body.LastCommandAimDegrees, Color.white);
                    DrawRay(drawn, body.LastMountedAimDegrees, Color.grey);
                }

                // Status bar: full width = a healthy window, narrowing = the display is starving.
                float window = Mathf.Max(0.0001f, PfeRemoteInterpolationRules.WindowSeconds);
                float fill = Mathf.Clamp01(body.InterpolationAgeSeconds / window);
                Rect bar = new Rect(drawn.x - StatusBarWidth * 0.5f, drawn.y - MarkerSize - 8f,
                                    StatusBarWidth, StatusBarHeight);
                DrawRect(bar, new Color(0f, 0f, 0f, 0.6f));
                DrawRect(new Rect(bar.x, bar.y, bar.width * fill, bar.height),
                         fill >= 1f ? Color.red : Color.Lerp(Color.green, Color.yellow, fill));

                GUI.color = Color.white;
                GUI.Label(new Rect(drawn.x + MarkerSize + 2f, drawn.y + 2f, 220f, 14f),
                          "slot " + body.Slot + "  drift " +
                          drift.ToString("0.0", CultureInfo.InvariantCulture) + "px",
                          _label);
            }
        }

        /// <summary>
        /// The client's own prediction error, drawn at the screen's top-left. The reconciler already
        /// computes this number; without it on screen a rubber-band is only visible as motion, which
        /// is exactly what a still frame cannot show.
        /// </summary>
        private void DrawLocalPlayerReconcile()
        {
            if (_session._config == null || _session._config.IsHost) return;

            string text = "reconcile err " +
                          _session._reconcileErrorPixels.ToString("0.0", CultureInfo.InvariantCulture) +
                          "px  snaps " + _session._reconcileSnaps.ToString(CultureInfo.InvariantCulture) +
                          "  jitter " +
                          (_session._emaSnapshotJitter * 1000f).ToString("0.0", CultureInfo.InvariantCulture) +
                          "ms";
            GUI.color = Color.white;
            GUI.Label(new Rect(8f, 8f, 420f, 16f), text, _label);
        }

        /// <summary>
        /// World point to GUI point, or false when it is behind the camera.
        ///
        /// <para><c>WorldToScreenPoint</c> returns a NEGATIVE z for a point behind the camera, and
        /// GUI's origin is the top-left while screen space starts at the bottom-left — so the flip is
        /// required, not cosmetic. A marker drawn at the un-flipped y lands mirrored about the middle
        /// of the screen, which looks like a plausible but wrong position.</para>
        /// </summary>
        private bool TryProject(Vector3 world, out Vector2 gui)
        {
            gui = Vector2.zero;
            Vector3 screen = _camera.WorldToScreenPoint(world);
            if (screen.z <= 0f) return false;
            gui = new Vector2(screen.x, Screen.height - screen.y);
            return true;
        }

        private void DrawMarker(Vector2 at, Color color)
        {
            DrawRect(new Rect(at.x - MarkerSize * 0.5f, at.y - MarkerSize * 0.5f, MarkerSize, MarkerSize),
                     color);
        }

        private void DrawRay(Vector2 from, float degrees, Color color)
        {
            float rad = degrees * Mathf.Deg2Rad;
            Vector2 to = from + new Vector2(Mathf.Cos(rad), -Mathf.Sin(rad)) * 26f;
            DrawTether(from, to, color);
        }

        /// <summary>
        /// A dashed line, drawn as small squares. GUI has no line primitive; a rotated texture would
        /// need a matrix push per segment, and a dozen 2x2 quads is cheaper than that and reads as a
        /// tether rather than as a solid bar over the game.
        /// </summary>
        private void DrawTether(Vector2 a, Vector2 b, Color color)
        {
            for (int i = 0; i < TetherDashes; i++)
            {
                float t = (i + 0.5f) / TetherDashes;
                float x = Mathf.Lerp(a.x, b.x, t);
                float y = Mathf.Lerp(a.y, b.y, t);
                DrawRect(new Rect(x - DashSize * 0.5f, y - DashSize * 0.5f, DashSize, DashSize), color);
            }
        }

        private void DrawRect(Rect rect, Color color)
        {
            Color previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, _white);
            GUI.color = previous;
        }
    }
}
