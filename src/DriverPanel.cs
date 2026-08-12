using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using Il2CppScheduleOne.Delivery;
using Il2CppScheduleOne.Vehicles;

namespace Drivers
{
    /// <summary>
    /// The driver management panel: every run's source bay, destination bay, threshold and
    /// start/stop as buttons, so day-to-day use never needs the console. Opened with the key
    /// in <see cref="Prefs.PanelKey"/> (F8 by default).
    ///
    /// Plain IMGUI on purpose. The game's own management UI hangs off ConfigPanel and the
    /// closed EConfigurableType enum, which a mod cannot extend without type injection; an
    /// overlay panel needs none of that and works from the first frame of any scene.
    /// <c>GUI.Window</c> is avoided too - it would hand IL2CPP a managed delegate to call
    /// back through, and a fixed <c>GUILayout.BeginArea</c> needs no marshalling at all.
    /// </summary>
    internal static class DriverPanel
    {
        private static bool _open;
        private static int _driverIndex;
        private static bool _fireArmed;
        private static Vector2 _scroll;

        private static Key _key = Key.None;
        private static string _keyParsedFrom;

        // Rebuilt every draw. These are il2cpp objects, and the il2cpp GC was observed
        // collecting a style cached across frames ("Object was garbage collected in IL2CPP
        // domain") - the panel holds no il2cpp state between frames because of it.
        private static GUIStyle _title;
        private static GUIStyle _small;

        private const float Width = 640f;

        internal static void ResetSceneState()
        {
            _open = false;
            _driverIndex = 0;
            _fireArmed = false;
        }

        internal static bool IsOpen => _open;

        /// <summary>Programmatic toggle, for the test bridge.</summary>
        internal static void Toggle()
        {
            _open = !_open;
            _fireArmed = false;
            if (_open) FreeCursor(); else RestoreCursor();
        }

        /// <summary>Called every frame from OnUpdate once a save is loaded.</summary>
        internal static void HandleToggleKey()
        {
            try
            {
                Key key = ParsedKey();
                if (key == Key.None) return;

                Keyboard keyboard = Keyboard.current;
                if (keyboard == null) return;
                if (keyboard[key].wasPressedThisFrame)
                {
                    _open = !_open;
                    _fireArmed = false;
                    if (!_open) RestoreCursor();
                }

                // The game re-locks the pointer every frame during play, so while the panel
                // is open the unlock has to be re-asserted just as often.
                if (_open) FreeCursor();
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Panel key handling failed: " + ex.Message);
            }
        }

        private static Key ParsedKey()
        {
            string wanted = Prefs.PanelKey != null ? Prefs.PanelKey.Value : "F8";
            if (string.Equals(wanted, _keyParsedFrom, StringComparison.Ordinal)) return _key;

            _keyParsedFrom = wanted;
            _key = Key.None;
            if (!string.IsNullOrEmpty(wanted))
            {
                if (Enum.TryParse(wanted, true, out Key parsed)) _key = parsed;
                else DriversMod.Warn("PanelKey '" + wanted + "' is not a key name; panel disabled.");
            }
            return _key;
        }

        private static void FreeCursor()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }

        private static void RestoreCursor()
        {
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
        }

        // ------------------------------------------------------------------ drawing

        internal static void Draw()
        {
            if (!_open) return;

            string stage = "start";
            try
            {
                stage = "styles";
                EnsureStyles();

                stage = "box";
                float height = Mathf.Min(Screen.height - 80f, 560f);
                var area = new Rect((Screen.width - Width) / 2f, 40f, Width, height);

                Color previous = GUI.color;
                GUI.color = new Color(0.06f, 0.06f, 0.08f, 0.93f);
                GUI.Box(new Rect(area.x - 8f, area.y - 8f, area.width + 16f, area.height + 16f),
                        string.Empty);
                GUI.color = previous;

                stage = "header";
                GUILayout.BeginArea(area);
                GUILayout.BeginHorizontal();
                GUILayout.Label("Drivers", _title);
                GUILayout.FlexibleSpace();
                GUILayout.Label("[" + (Prefs.PanelKey != null ? Prefs.PanelKey.Value : "F8") +
                                "] closes", _small);
                GUILayout.EndHorizontal();

                stage = "body";
                _scroll = GUILayout.BeginScrollView(_scroll);
                DrawBody();
                GUILayout.EndScrollView();
                GUILayout.EndArea();

                _drawFailures = 0;
            }
            catch (Exception ex)
            {
                // The il2cpp GC occasionally collects something IMGUI relies on for a frame
                // ("Object was garbage collected in IL2CPP domain", observed in one burst of
                // OnGUI events after minutes of clean drawing). One bad frame is invisible to
                // the player, so log it, rebuild the styles, and try again - the panel only
                // closes when failures are genuinely continuous.
                _title = null;
                _small = null;
                _drawFailures++;
                if (_drawFailures == 1)
                    DriversMod.Verbose("Panel draw failure at '" + stage + "': " + ex.Message +
                                       "\n" + (ex.StackTrace ?? "<no stack>"));
                if (_drawFailures >= 30)
                {
                    _drawFailures = 0;
                    _open = false;
                    RestoreCursor();
                    DriversMod.Warn("Driver panel kept failing to draw (" + ex.Message + ") - closed.");
                }
            }
        }

        private static int _drawFailures;

        private static void EnsureStyles()
        {
            // Fresh per frame (the il2cpp GC collects styles cached across frames), but not
            // per event: the styles built on the Layout pass are reused by the same frame's
            // Repaint - cross-frame collection was the observed hazard, same-frame is not.
            if (_title != null && _small != null && Event.current.type != EventType.Layout) return;
            _title = new GUIStyle(GUI.skin.label) { fontSize = 18, fontStyle = FontStyle.Bold };
            _small = new GUIStyle(GUI.skin.label) { fontSize = 11 };
            _small.normal.textColor = new Color(0.8f, 0.8f, 0.8f);
        }

        private static void DrawBody()
        {
            List<DriverRecord> drivers = Roster.Current.Drivers;
            if (drivers.Count == 0)
            {
                GUILayout.Space(8f);
                GUILayout.Label("No drivers yet.");
                GUILayout.Label("Hire one from Manny the fixer - the employee list has a 'Driver' option.");
                return;
            }

            if (_driverIndex >= drivers.Count) _driverIndex = 0;

            // -- driver tabs ------------------------------------------------
            GUILayout.BeginHorizontal();
            for (int i = 0; i < drivers.Count; i++)
            {
                bool selected = i == _driverIndex;
                string label = (selected ? "> " : "") + drivers[i].DisplayName;
                if (GUILayout.Button(label) && !selected)
                {
                    _driverIndex = i;
                    _fireArmed = false;
                }
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            DriverRecord record = drivers[_driverIndex];
            GUILayout.Space(4f);
            GUILayout.Label(DriveEngine.Describe(record.EmployeeGuid), _small);
            GUILayout.Space(4f);

            // -- run selector -----------------------------------------------
            DriverRun run = record.CurrentRun();
            if (record.Runs.Count > 1 || run == null)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label("Run " + (record.ActiveRun + 1) + " of " + record.Runs.Count);
                if (GUILayout.Button("<") && record.Runs.Count > 0)
                {
                    record.ActiveRun = (record.ActiveRun + record.Runs.Count - 1) % record.Runs.Count;
                    Roster.MarkDirty();
                    Roster.Save();
                }
                if (GUILayout.Button(">") && record.Runs.Count > 0)
                {
                    record.ActiveRun = (record.ActiveRun + 1) % record.Runs.Count;
                    Roster.MarkDirty();
                    Roster.Save();
                }
                DrawRunListButtons(record);
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
                run = record.CurrentRun();
            }
            else
            {
                GUILayout.BeginHorizontal();
                DrawRunListButtons(record);
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
            }

            if (run == null)
            {
                GUILayout.Label("This driver has no runs. Add one.");
                DrawFireRow(record);
                return;
            }

            // -- the run itself ---------------------------------------------
            List<BayEntry> bays = BayIndex.All();

            // Sources come from the driver's own property; destinations from anywhere else.
            string home = Roster.AssignedPropertyCode(record);
            List<BayEntry> homeBays = bays;
            if (!string.IsNullOrEmpty(home))
            {
                homeBays = new List<BayEntry>();
                foreach (BayEntry bay in bays)
                {
                    if (string.Equals(bay.Ref.PropertyCode, home, StringComparison.OrdinalIgnoreCase))
                        homeBays.Add(bay);
                }
            }

            GUILayout.Space(6f);
            DrawBayPicker("Collect from (their property)", homeBays, run.Source, chosen =>
            {
                if (run.Destination.IsSet && run.Destination.Equals(chosen))
                {
                    Feedback.Say("Source and destination have to be different bays.");
                    return;
                }
                run.Source = chosen;
                Roster.MarkDirty();
                Roster.Save();
            });

            GUILayout.Space(6f);
            DrawBayPicker("Deliver to", bays, run.Destination, chosen =>
            {
                if (run.Source.IsSet && run.Source.Equals(chosen))
                {
                    Feedback.Say("Source and destination have to be different bays.");
                    return;
                }
                run.Destination = chosen;
                Roster.MarkDirty();
                Roster.Save();
            });

            // -- threshold --------------------------------------------------
            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            GUILayout.Label("Leave once the van holds:");
            if (GUILayout.Button("-5")) BumpThreshold(run, -5);
            if (GUILayout.Button("-1")) BumpThreshold(run, -1);
            GUILayout.Label(run.DepartThreshold.ToString());
            if (GUILayout.Button("+1")) BumpThreshold(run, +1);
            if (GUILayout.Button("+5")) BumpThreshold(run, +5);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            // -- start / stop ----------------------------------------------
            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            if (!run.Enabled)
            {
                bool can = run.IsComplete;
                GUI.enabled = can;
                if (GUILayout.Button("Start this run"))
                {
                    run.Enabled = true;
                    DriveEngine.Restart(record.EmployeeGuid);
                    Roster.MarkDirty();
                    Roster.Save();
                }
                GUI.enabled = true;
                if (!can) GUILayout.Label("needs both bays set", _small);
            }
            else if (GUILayout.Button("Stop this run"))
            {
                run.Enabled = false;
                Roster.MarkDirty();
                Roster.Save();
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();

            GUILayout.Space(10f);
            DrawFireRow(record);
        }

        private static void DrawRunListButtons(DriverRecord record)
        {
            if (record.Runs.Count < Prefs.MaxRoutesPerDriver.Value &&
                GUILayout.Button("Add run"))
            {
                record.Runs.Add(new DriverRun
                {
                    DepartThreshold = Prefs.MaxItemsPerTrip.Value,
                    Enabled = false,
                });
                record.ActiveRun = record.Runs.Count - 1;
                Roster.MarkDirty();
                Roster.Save();
            }

            if (record.Runs.Count > 1 && GUILayout.Button("Remove run"))
            {
                record.Runs.RemoveAt(record.ActiveRun);
                if (record.ActiveRun >= record.Runs.Count) record.ActiveRun = record.Runs.Count - 1;
                Roster.MarkDirty();
                Roster.Save();
            }
        }

        private static void BumpThreshold(DriverRun run, int delta)
        {
            run.DepartThreshold = Math.Max(1, run.DepartThreshold + delta);
            Roster.MarkDirty();
            Roster.Save();
        }

        private static void DrawBayPicker(string caption, List<BayEntry> bays, BayRef current,
                                          Action<BayRef> choose)
        {
            GUILayout.Label(caption + ": " +
                            (current.IsSet ? BayIndex.Label(current) : "<not set>"));

            if (bays.Count == 0)
            {
                GUILayout.Label("  (no eligible loading bays)", _small);
                return;
            }

            const int perRow = 2;
            for (int i = 0; i < bays.Count; i += perRow)
            {
                GUILayout.BeginHorizontal();
                for (int j = i; j < Math.Min(i + perRow, bays.Count); j++)
                {
                    BayEntry bay = bays[j];
                    bool selected = current.IsSet && current.Equals(bay.Ref);
                    string extra = OccupantText(bay);
                    string label = (selected ? "* " : "") + bay.Label + extra;
                    GUI.enabled = !selected;
                    if (GUILayout.Button(label))
                        choose(bay.Ref);
                    GUI.enabled = true;
                }
                GUILayout.EndHorizontal();
            }
        }

        // OnGUI runs several events per frame; occupant lookups cross the interop boundary
        // repeatedly per bay, so they are cached for a second rather than re-read per event.
        private static readonly Dictionary<IntPtr, string> _occupantText = new Dictionary<IntPtr, string>();
        private static float _occupantsReadAt = float.NegativeInfinity;

        private static string OccupantText(BayEntry bay)
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                if (now - _occupantsReadAt > 1f)
                {
                    _occupantsReadAt = now;
                    _occupantText.Clear();
                }

                IntPtr key = bay.Dock.Pointer;
                if (_occupantText.TryGetValue(key, out string cached)) return cached;

                LandVehicle van = DockTransitAccess.Occupant(bay.Dock);
                string text = van == null
                    ? ""
                    : van.IsPlayerOwned ? "  [" + van.VehicleName + "]" : "  [delivery]";
                _occupantText[key] = text;
                return text;
            }
            catch
            {
                return "";
            }
        }

        private static void DrawFireRow(DriverRecord record)
        {
            GUILayout.BeginHorizontal();
            if (!_fireArmed)
            {
                if (GUILayout.Button("Fire from driver duty..."))
                    _fireArmed = true;
            }
            else
            {
                GUILayout.Label("Back to normal duties at their old wage - sure?");
                if (GUILayout.Button("Yes, fire"))
                {
                    _fireArmed = false;
                    string name = record.DisplayName;
                    if (Roster.Demote(record.EmployeeGuid))
                        Feedback.Say(name + " is back on normal duties.");
                }
                if (GUILayout.Button("Keep them"))
                    _fireArmed = false;
            }
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }
    }
}
