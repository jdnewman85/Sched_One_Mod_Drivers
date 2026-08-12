using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace Drivers
{
    /// <summary>
    /// On-screen output for the mod's commands.
    ///
    /// The game's console is input-only - <c>ConsoleUI</c> has an <c>InputField</c> and a
    /// <c>Container</c> and no text output anywhere - so a command that prints has nowhere to
    /// print to. Every reply went to the MelonLoader log and was invisible in game. This draws
    /// the last few lines over the screen for a while instead.
    /// </summary>
    internal static class Feedback
    {
        private static readonly List<string> Lines = new List<string>();
        private static float _hideAt;
        private static GUIStyle _style;

        private const int MaxLines = 24;
        private const float VisibleSeconds = 30f;

        internal static void Clear()
        {
            Lines.Clear();
            _hideAt = 0f;
            _joined = null;
        }

        /// <summary>When set, output is also copied here - used by the test bridge.</summary>
        private static List<string> _capture;

        internal static void BeginCapture() => _capture = new List<string>();

        internal static List<string> EndCapture()
        {
            List<string> captured = _capture ?? new List<string>();
            _capture = null;
            return captured;
        }

        /// <summary>Show a line on screen and record it in the log.</summary>
        internal static void Say(string message)
        {
            DriversMod.Log(message);
            _capture?.Add("  " + message);

            Lines.Add(message ?? string.Empty);
            while (Lines.Count > MaxLines) Lines.RemoveAt(0);
            _hideAt = Time.realtimeSinceStartup + VisibleSeconds;
            _joined = null;
        }

        /// <summary>Begin a fresh block of output, so one command does not stack on the last.</summary>
        internal static void Begin()
        {
            Lines.Clear();
            _joined = null;
        }

        /// <summary>The lines as one string, rebuilt only when they change.</summary>
        private static string _joined;

        internal static void Draw()
        {
            if (Lines.Count == 0 || Time.realtimeSinceStartup > _hideAt) return;

            // Pure display, absolute rects, no controls - only the Repaint pass matters,
            // and OnGUI fires several other events per frame that can all be skipped.
            if (Event.current.type != EventType.Repaint) return;

            try
            {
                // Fresh every draw: a style cached across frames is il2cpp state the il2cpp
                // GC may collect, which was seen killing the driver panel's overlay.
                _style = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 14,
                    richText = false,
                    wordWrap = false,
                    alignment = TextAnchor.UpperLeft,
                };
                _style.normal.textColor = Color.white;

                if (_joined == null)
                {
                    var sb = new StringBuilder();
                    for (int i = 0; i < Lines.Count; i++) sb.AppendLine(Lines[i]);
                    _joined = sb.ToString();
                }
                string text = _joined;

                float width = 720f;
                float height = 22f + Lines.Count * 17f;
                var box = new Rect(16f, 16f, width, height);

                Color previous = GUI.color;
                GUI.color = new Color(0f, 0f, 0f, 0.72f);
                GUI.Box(box, GUIContent.none);
                GUI.color = previous;

                GUI.Label(new Rect(box.x + 10f, box.y + 8f, width - 20f, height - 16f), text, _style);
            }
            catch
            {
                // A GUI exception every frame would be worse than losing the overlay. The
                // usual cause is the il2cpp GC collecting the cached style, so drop it and
                // let the next draw rebuild it rather than staying broken for the session.
                _style = null;
                Lines.Clear();
            }
        }
    }
}
