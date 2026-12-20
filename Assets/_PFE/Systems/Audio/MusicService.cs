using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace PFE.Systems.Audio
{
    /// <summary>
    /// IMusicService implementation.
    ///
    /// Two AudioSources (_trackA / _trackB) are used as a ping-pong pair for
    /// crossfading. The "active" source is always the one currently audible;
    /// the "inactive" source fades in as the new track while the active one fades out.
    ///
    /// Priority queue:
    ///   - Ambient track: priority 0, set via PlayAmbient().
    ///   - Combat tracks: any priority > 0, registered via PlayCombat().
    ///   - The highest registered priority wins. Ties keep the current track.
    ///   - When all combat claims at a given priority are released, the next
    ///     highest priority (or ambient at priority 0) takes over.
    ///
    /// Scene setup: Add this component to the AudioManager GameObject. Assign
    /// MusicCatalog asset. Then reference in GameLifetimeScope._musicService.
    /// </summary>
    public class MusicService : MonoBehaviour, IMusicService
    {
        [Header("Catalog")]
        [SerializeField] private MusicCatalog _catalog;

        [Header("Settings")]
        [SerializeField] [Range(0f, 1f)] private float _musicVolume = 0.2f;
        [SerializeField] private float _crossfadeDuration = 3f; // matches original 100 frames @ 30fps

        // ---- Audio sources (ping-pong crossfade) ----
        private AudioSource _trackA;
        private AudioSource _trackB;
        private bool _aIsActive; // which source is currently "playing" the old track

        // ---- State ----
        private string _ambientTrackId;
        private string _activeTrackId;
        private bool _activeTrackLoops = true;
        private int _switchGeneration;

        // Combat priority queue: priority → trackId. Multiple entries at different priorities.
        // Highest priority value wins.
        private readonly SortedDictionary<int, string> _combatQueue =
            new SortedDictionary<int, string>(Comparer<int>.Create((a, b) => b.CompareTo(a))); // descending

        // Number of live claims per priority. Several enemies share priority 1 (AS3 `sndMusicPrior`),
        // so releasing one must not silence the remaining ones.
        private readonly Dictionary<int, int> _combatClaims = new Dictionary<int, int>();

        // ---- Crossfade cancellation ----
        private CancellationTokenSource _fadeCts;

        // ---- IMusicService ----

        public float MusicVolume
        {
            get => _musicVolume;
            set
            {
                _musicVolume = Mathf.Clamp01(value);
                ApplyVolumeToBothSources();
            }
        }

        // ---------------------------------------------------------------

        private void Awake()
        {
            _trackA = CreateSource("MusicTrack_A");
            _trackB = CreateSource("MusicTrack_B");
            _aIsActive = true; // _trackA will be the "fade out" source first
        }

        private void OnDestroy()
        {
            CancelFade();
        }

        // ---------------------------------------------------------------
        // IMusicService
        // ---------------------------------------------------------------

        public void PlayAmbient(string trackId)
        {
            _ambientTrackId = trackId;

            // Only switch if no combat track is active
            if (_combatQueue.Count == 0)
                SwitchTo(trackId);
        }

        public void PlayTrack(string trackId, int loops)
        {
            if (string.IsNullOrEmpty(trackId)) return;

            // AS3 playMusic replaces the current music and resets the base track that combat
            // falls back to when t_combat expires.
            _ambientTrackId = trackId;
            SwitchTo(trackId, loops <= 0, loops);
        }

        public void PlayCombat(string trackId, int priority)
        {
            _combatClaims.TryGetValue(priority, out int claims);
            _combatClaims[priority] = claims + 1;
            _combatQueue[priority] = trackId;
            RefreshActiveTrack();
        }

        public void ReleaseCombat(int priority)
        {
            if (_combatClaims.TryGetValue(priority, out int claims))
            {
                if (claims > 1)
                {
                    _combatClaims[priority] = claims - 1;
                    return;
                }
                _combatClaims.Remove(priority);
            }

            _combatQueue.Remove(priority);
            RefreshActiveTrack();
        }

        public void PlayOneShot(string trackId)
        {
            if (_catalog == null || !_catalog.TryGet(trackId, out var clip)) return;

            // Play on the currently-inactive source so it doesn't interrupt the loop.
            // We do NOT update _activeTrackId so the priority queue resumes afterwards.
            var oneShot = InactiveSource();
            oneShot.clip = clip;
            oneShot.volume = _musicVolume;
            oneShot.loop = false;
            oneShot.Play();
        }

        public void StopAll()
        {
            CancelFade();
            _trackA.Stop();
            _trackB.Stop();
            _activeTrackId = null;
            _activeTrackLoops = true;
            _ambientTrackId = null;
            _combatQueue.Clear();
            _combatClaims.Clear();
            _switchGeneration++;
        }

        // ---------------------------------------------------------------
        // Internal helpers
        // ---------------------------------------------------------------

        private void RefreshActiveTrack()
        {
            // Highest priority combat track wins; fall back to ambient if none.
            string target = _combatQueue.Count > 0
                ? GetHighestPriorityCombatTrack()
                : _ambientTrackId;

            SwitchTo(target);
        }

        private string GetHighestPriorityCombatTrack()
        {
            foreach (var kv in _combatQueue) // SortedDictionary is descending
                return kv.Value;
            return null;
        }

        private void SwitchTo(string trackId, bool loop = true, int plays = 1)
        {
            if (string.IsNullOrEmpty(trackId)) return;
            if (trackId == _activeTrackId && loop == _activeTrackLoops) return; // already playing

            if (_catalog == null || !_catalog.TryGet(trackId, out var clip))
            {
                Debug.LogWarning($"[MusicService] Unknown track ID '{trackId}' — not in catalog.");
                return;
            }

            _activeTrackId = trackId;
            _activeTrackLoops = loop;
            int generation = ++_switchGeneration;
            CrossfadeTo(clip, trackId, generation, loop, plays).Forget();
        }

        private async UniTaskVoid CrossfadeTo(AudioClip clip, string trackId, int generation, bool loop, int plays)
        {
            CancelFade();
            _fadeCts = new CancellationTokenSource();
            var token = _fadeCts.Token;

            var fadeOut = ActiveSource();
            var fadeIn  = InactiveSource();

            // Prepare the incoming track
            fadeIn.clip = clip;
            fadeIn.volume = 0f;
            fadeIn.loop = loop;
            fadeIn.Play();

            // Swap active designation immediately so SwitchTo won't restart mid-fade
            _aIsActive = !_aIsActive;

            float elapsed = 0f;
            float startVolOut = fadeOut.volume;

            while (elapsed < _crossfadeDuration)
            {
                if (token.IsCancellationRequested) return;

                elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / _crossfadeDuration);

                fadeOut.volume = Mathf.Lerp(startVolOut, 0f, t);
                fadeIn.volume  = Mathf.Lerp(0f, _musicVolume, t);

                await UniTask.Yield(PlayerLoopTiming.Update, token);
            }

            // Ensure exact final values
            fadeOut.Stop();
            fadeOut.clip = null;
            fadeIn.volume = _musicVolume;

            if (loop) return;

            // Finite cue (AS3 playMusic(val, n)): let the clip finish and replay for the remaining
            // repeat count, then clear the active id so the same track can be triggered again.
            int remainingPlays = Mathf.Max(1, plays) - 1;
            float remaining = Mathf.Max(0f, clip.length - _crossfadeDuration);

            while (true)
            {
                float elapsedSinceStart = 0f;
                while (elapsedSinceStart < remaining)
                {
                    if (token.IsCancellationRequested) return;
                    elapsedSinceStart += Time.unscaledDeltaTime;
                    await UniTask.Yield(PlayerLoopTiming.Update, token);
                }

                if (token.IsCancellationRequested) return;

                if (remainingPlays > 0)
                {
                    fadeIn.Play();
                    remainingPlays--;
                    remaining = clip.length;
                    continue;
                }

                fadeIn.Stop();
                fadeIn.clip = null;
                break;
            }

            if (_switchGeneration == generation && _activeTrackId == trackId)
            {
                _activeTrackId = null;
                _activeTrackLoops = true;
            }
        }

        private void CancelFade()
        {
            if (_fadeCts != null)
            {
                _fadeCts.Cancel();
                _fadeCts.Dispose();
                _fadeCts = null;
            }
        }

        /// <summary>The source currently playing the "old" track (being faded out).</summary>
        private AudioSource ActiveSource()  => _aIsActive ? _trackA : _trackB;

        /// <summary>The source that will carry the new track (being faded in).</summary>
        private AudioSource InactiveSource() => _aIsActive ? _trackB : _trackA;

        private void ApplyVolumeToBothSources()
        {
            // Only raise volume on whichever source is the current "active" one.
            // The other may be mid-fade or stopped.
            // Guard: sources are created in Awake; setter may be called before that.
            var active = _aIsActive ? _trackB : _trackA; // after swap _trackB is the faded-in one
            if (active != null && active.isPlaying)
                active.volume = _musicVolume;
        }

        private AudioSource CreateSource(string goName)
        {
            var go = new GameObject(goName);
            go.transform.SetParent(transform);
            var src = go.AddComponent<AudioSource>();
            src.playOnAwake = false;
            src.spatialBlend = 0f; // 2D music, no panning
            src.volume = 0f;
            src.loop = true;
            return src;
        }
    }
}
