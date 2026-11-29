using System;
using System.Collections.Generic;

namespace PFE.Core.Scripting
{
    /// <summary>
    /// The Up/Down walk over the console's command list — the whole of it, with no IMGUI and no
    /// Unity, so the edge cases can be pinned by a fixture instead of by pressing keys.
    ///
    /// <para><b>Why this is not three fields on the view.</b> The rules are not obvious and each one
    /// has a failure that looks like something else:</para>
    /// <list type="bullet">
    /// <item>The first Up must <b>stash the draft</b>, or the line the user was half-way through
    /// typing is gone the moment they peek at history.</item>
    /// <item>Walking past the newest entry must <b>restore that draft</b>, not leave the newest
    /// command sitting in the buffer — otherwise "Down, Down" silently re-submits something.</item>
    /// <item>Up at the oldest entry is a <b>stop, not a wrap</b>. A wrap is indistinguishable from
    /// "Up skipped the entire list".</item>
    /// <item>Typing while walking must <b>leave the walk</b>, or the next Up jumps from a line that
    /// no longer exists.</item>
    /// </list>
    ///
    /// <para>The list itself is owned by <see cref="DeveloperConsoleService.CommandHistory"/>; this
    /// cursor holds only a position, so it survives the console view being destroyed and rebuilt.</para>
    /// </summary>
    [LocalOnly]
    public sealed class CommandRecallCursor
    {
        /// <summary>Index into the history, or -1 when the buffer is the user's own text.</summary>
        private int _index = -1;

        /// <summary>What was in the buffer when the walk started.</summary>
        private string _draft = string.Empty;

        /// <summary>
        /// The exact text this cursor last produced. Compared against what the input field hands
        /// back: any difference means the user edited a recalled line. Tracked here rather than in
        /// the view because "did the buffer change because of me or because of the user" is the one
        /// question the walk cannot answer about itself.
        /// </summary>
        private string _value;

        /// <summary>True while the buffer holds a recalled line rather than the user's draft.</summary>
        public bool IsWalking => _index >= 0;

        /// <summary>Forget the walk and the draft. The buffer is left alone.</summary>
        public void Reset()
        {
            _index = -1;
            _draft = string.Empty;
            _value = null;
        }

        /// <summary>
        /// True when <paramref name="text"/> is not what this cursor produced, i.e. the user typed
        /// into a recalled line. Callers should <see cref="Reset"/> and keep the edit.
        /// </summary>
        public bool WasEdited(string text)
        {
            return _value != null && !string.Equals(text, _value, StringComparison.Ordinal);
        }

        /// <summary>
        /// Step one entry older. <paramref name="buffer"/> is stashed as the draft on the first step.
        /// </summary>
        /// <returns>The text to put in the buffer, or <c>null</c> when nothing changed.</returns>
        public string Older(IReadOnlyList<string> history, string buffer)
        {
            if (history == null || history.Count == 0)
            {
                return null;
            }

            if (_index < 0)
            {
                _draft = buffer ?? string.Empty;
                _index = history.Count - 1;
            }
            else if (_index > 0)
            {
                _index--;
            }
            else
            {
                // At the oldest entry. Stopping is the answer: wrapping would look like a skip.
                return null;
            }

            _value = history[_index];
            return _value;
        }

        /// <summary>
        /// Step one entry newer, and past the newest back to the stashed draft.
        /// </summary>
        /// <returns>The text to put in the buffer, or <c>null</c> when nothing changed.</returns>
        public string Newer(IReadOnlyList<string> history)
        {
            if (_index < 0)
            {
                return null;
            }

            int count = history != null ? history.Count : 0;
            _index++;

            if (_index >= count)
            {
                string draft = _draft;
                Reset();
                return draft;
            }

            _value = history[_index];
            return _value;
        }
    }
}
