using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MelonLoader.Utils;
using Il2CppInterop.Runtime;
using UnityEngine;
using Il2CppScheduleOne.Delivery;
using Il2CppScheduleOne.ItemFramework;
using Il2CppScheduleOne.Map;
using Il2CppScheduleOne.Storage;
using Il2CppScheduleOne.Vehicles;
using GameConsole = Il2CppScheduleOne.Console;

namespace Drivers
{
    /// <summary>
    /// A file-driven remote control, so the mod can be exercised without a human at the
    /// keyboard.
    ///
    /// Write commands to <c>UserData/Drivers_cmd.txt</c>; the answer appears in
    /// <c>UserData/Drivers_out.txt</c>, ending with a <c>#done &lt;n&gt;</c> marker so a script
    /// can tell a finished reply from a partial one. The game's own console is reachable too,
    /// which brings <c>teleport</c>, <c>additem</c>, <c>settime</c> and the rest along for free.
    ///
    /// Off by default, and deliberately so: a mod that executes commands from a file it polls
    /// is a fine debugging tool and a poor thing to ship switched on.
    /// </summary>
    internal static class TestBridge
    {
        private static DateTime _lastSeen = DateTime.MinValue;
        private static float _nextPoll;
        private static int _sequence;

        private const float PollSeconds = 0.5f;

        private static string CommandPath => Path.Combine(MelonEnvironment.UserDataDirectory, "Drivers_cmd.txt");
        private static string OutputPath => Path.Combine(MelonEnvironment.UserDataDirectory, "Drivers_out.txt");

        internal static void ResetSceneState()
        {
            _lastSeen = DateTime.MinValue;
            _nextPoll = 0f;
        }

        internal static void Tick()
        {
            if (Prefs.TestBridge == null || !Prefs.TestBridge.Value) return;

            FollowTick();

            float now = Time.realtimeSinceStartup;
            if (now < _nextPoll) return;
            _nextPoll = now + PollSeconds;

            try
            {
                if (!File.Exists(CommandPath)) return;

                DateTime stamp = File.GetLastWriteTimeUtc(CommandPath);
                if (stamp <= _lastSeen) return;
                _lastSeen = stamp;

                string[] lines = File.ReadAllLines(CommandPath);
                var output = new List<string>();
                _sequence++;

                foreach (string raw in lines)
                {
                    string line = (raw ?? string.Empty).Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;

                    output.Add("> " + line);
                    try
                    {
                        output.AddRange(Execute(line));
                    }
                    catch (Exception ex)
                    {
                        output.Add("  !! " + ex.Message);
                    }
                }

                Write(output);
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Test bridge failed: " + ex.Message);
            }
        }

        private static void Write(List<string> output)
        {
            var sb = new StringBuilder();
            foreach (string line in output) sb.AppendLine(line);
            sb.AppendLine("#done " + _sequence);
            File.WriteAllText(OutputPath, sb.ToString());
        }

        // ------------------------------------------------------------------ commands

        private static List<string> Execute(string line)
        {
            string verb = line.Split(' ')[0].ToLowerInvariant();
            string rest = line.Length > verb.Length ? line.Substring(verb.Length).Trim() : string.Empty;

            switch (verb)
            {
                case "driver":
                    return Commands.RunCaptured(line);

                case "game":
                    GameConsole.SubmitCommand(rest);
                    return new List<string> { "  sent to the game console" };

                case "test":
                    return Test(rest);

                default:
                    return new List<string> { "  unknown verb '" + verb + "' (use driver / game / test)" };
            }
        }

        private static List<string> Test(string rest)
        {
            var words = rest.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string what = words.Length > 0 ? words[0].ToLowerInvariant() : "help";

            switch (what)
            {
                case "load": return Load(Arg(words, 1));
                case "loadstatus": return LoadStatus();
                case "status": return Status();
                case "parkvan": return ParkVan(Arg(words, 1), Arg(words, 2));
                case "cargo": return Cargo(Arg(words, 1), Arg(words, 2));
                case "vans": return Vans();
                case "fixer": return FixerDialogue(Arg(words, 1));
                case "deliveries": return Deliveries();
                case "hiredriver": return HireDriver(Arg(words, 1));
                case "panel": return Panel();
                case "fakedelivery": return FakeDelivery(Arg(words, 1));
                case "configpanel": return ConfigPanelDump(Arg(words, 1));
                case "statuscard": return StatusCardDump();
                case "drivercards": return DriverCards();
                case "openconfig": return OpenConfig(Arg(words, 1));
                case "paydriver": return PayDriver(Arg(words, 1));
                case "homedriver": return HomeDriver(Arg(words, 1));
                case "clickrow":
                {
                    string row = Arg(words, 1) ?? "source";
                    bool clicked = DriverConfigPanel.ClickRow(row);
                    var reply = new List<string> { clicked ? "  clicked " + row + " row"
                                                           : "  no bound row to click" };
                    List<string> options = DriverConfigPanel.PopupLabels();
                    for (int i = 0; i < options.Count; i++) reply.Add("  option " + i + ": " + options[i]);
                    string indexText = Arg(words, 2);
                    if (indexText != null && int.TryParse(indexText, out int optionIndex))
                    {
                        // Clicking a row toggles its dropdown; if that just closed it,
                        // click again so there is a list to pick from.
                        if (DriverConfigPanel.PopupLabels().Count == 0 &&
                            DriverConfigPanel.ClickRow(row))
                            reply.Add("  (reopened the dropdown)");
                        reply.Add(DriverConfigPanel.ClickOption(optionIndex)
                            ? "  picked option " + optionIndex
                            : "  no option " + optionIndex + " to pick");
                    }
                    return reply;
                }
                case "workissues": return WorkIssues();
                case "traffic": return Traffic();
                case "cardump": return CarDump();
                case "nav2": return NativeNav(Arg(words, 1));
                case "transferdriver": return TransferDriver(Arg(words, 1), Arg(words, 2));
                case "graphs": return Graphs();
                case "route": return Route(Arg(words, 1), Arg(words, 2));
                case "drive": return Drive(Arg(words, 1), Arg(words, 2));
                case "nav": return Nav(Arg(words, 1), Arg(words, 2));
                case "agentprobe": return AgentProbe();
                case "wake":
                {
                    if (_probeVehicle == null) return new List<string> { "  no probe vehicle" };
                    try
                    {
                        var rb = _probeVehicle.Rb;
                        if (rb != null) { rb.WakeUp(); return new List<string> { "  rigidbody woken" }; }
                        return new List<string> { "  no rigidbody" };
                    }
                    catch (Exception ex) { return new List<string> { "  wake threw: " + ex.Message }; }
                }
                case "push":
                {
                    if (_probeVehicle == null) return new List<string> { "  no probe vehicle" };
                    try
                    {
                        var rb = _probeVehicle.Rb;
                        if (rb == null) return new List<string> { "  no rigidbody" };
                        rb.WakeUp();
                        rb.velocity = _probeVehicle.transform.forward * 6f;
                        return new List<string> { "  woken and pushed forward at 6 m/s" };
                    }
                    catch (Exception ex) { return new List<string> { "  push threw: " + ex.Message }; }
                }
                case "drivestat": return DriveStat();
                case "agentpath": return AgentPath();
                case "follow": return Follow(Arg(words, 1));
                case "drivestop": return DriveStop();
                case "whatshere": return WhatsHere(Arg(words, 1), Arg(words, 2), Arg(words, 3));
                case "quests": return Quests();
                case "introquest": return IntroQuest(Arg(words, 1));
                case "speed":
                {
                    string valueText = Arg(words, 1);
                    if (valueText != null && float.TryParse(valueText,
                            System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out float mult))
                        Prefs.DriveSpeedMultiplier.Value = mult;
                    return new List<string> { "  DriveSpeedMultiplier=" +
                        Prefs.DriveSpeedMultiplier.Value + " (effective " + Prefs.SpeedFactor() + ")" };
                }
                default:
                    return new List<string>
                    {
                        "  test load [slot]       load a save (default: last played)",
                        "  test loadstatus        what the load manager thinks it is doing",
                        "  test status            every bay, van and driver",
                        "  test vans              vehicles and who owns them",
                        "  test parkvan <bay>     put a van you own into that bay",
                        "  test cargo <bay> <n>   load n units into the van in that bay",
                        "  test fixer [filter]    dump dialogue containers (default: fixer-ish ones)",
                        "  test deliveries        active deliveries and their status",
                        "  test hiredriver [bay]  hire a driver through the fixer flow (property of that bay)",
                        "  test panel             toggle the driver management panel",
                        "  test fakedelivery <bay>|clear   inject a far-off delivery, or remove them",
                        "  test graphs            pathfinding graphs and the road-route index",
                        "  test route <a> <b>     road route between two bays (no movement)",
                        "  test drive <a> <b>     drive the van in bay a to bay b, outside the trip logic",
                        "  test drivestat         telemetry for the probe drive",
                        "  test clickrow <row> [i]  open a clipboard dropdown, optionally pick option i",
                    };
            }
        }

        private static string Arg(string[] words, int index)
            => index < words.Length ? words[index] : null;

        // ------------------------------------------------------------------ loading

        /// <summary>
        /// Start a save directly. <c>LoadLastSave()</c> returns without doing anything when the
        /// main menu has not put the manager in the state it expects, so go through
        /// <c>StartGame</c> with an explicit SaveInfo instead.
        /// </summary>
        private static List<string> Load(string slotText)
        {
            var manager = UnityEngine.Object.FindObjectOfType<Il2CppScheduleOne.Persistence.LoadManager>();
            if (manager == null) return new List<string> { "  no LoadManager in the scene" };

            var output = new List<string>();
            Il2CppScheduleOne.Persistence.SaveInfo chosen = null;

            var saves = Il2CppScheduleOne.Persistence.LoadManager.SaveGames;
            if (int.TryParse(slotText, out int slot) && saves != null)
            {
                for (int i = 0; i < saves.Length; i++)
                {
                    var info = saves[i];
                    if (info == null) continue;
                    try
                    {
                        if (info.SaveSlotNumber == slot) { chosen = info; break; }
                    }
                    catch
                    {
                        // skip
                    }
                }
                if (chosen == null) output.Add("  no save in slot " + slot + "; using the last played one");
            }

            if (chosen == null) chosen = Il2CppScheduleOne.Persistence.LoadManager.LastPlayedGame;
            if (chosen == null) return new List<string> { "  no save to load" };

            try
            {
                output.Add("  starting " + chosen.OrganisationName + " (slot " + chosen.SaveSlotNumber + ")");
            }
            catch
            {
                output.Add("  starting a save");
            }

            manager.StartGame(chosen, false, true);
            return output;
        }

        private static List<string> LoadStatus()
        {
            var manager = UnityEngine.Object.FindObjectOfType<Il2CppScheduleOne.Persistence.LoadManager>();
            if (manager == null) return new List<string> { "  no LoadManager in the scene" };

            var output = new List<string>();
            try
            {
                output.Add("  status=" + manager.LoadStatus + "  loaded=" + manager.IsGameLoaded +
                           "  loading=" + manager.IsLoading + "  inGameScene=" + manager.IsInGameScene);
                output.Add("  folder=" + (manager.LoadedGameFolderPath ?? "<none>"));

                var saves = Il2CppScheduleOne.Persistence.LoadManager.SaveGames;
                int count = saves != null ? saves.Length : 0;
                output.Add("  saves=" + count);
                for (int i = 0; i < count; i++)
                {
                    var info = saves[i];
                    if (info == null) continue;
                    output.Add("    slot " + info.SaveSlotNumber + ": " + info.OrganisationName);
                }
            }
            catch (Exception ex)
            {
                output.Add("  could not read: " + ex.Message);
            }
            return output;
        }

        // ------------------------------------------------------------------ world helpers

        private static List<string> Status()
        {
            var output = new List<string>();

            double now = GameClock.TotalMinutes();
            output.Add("  time: " + GameClock.Clock(now) + "  (day " + (int)(now / 1440.0) + ")");

            foreach (BayEntry bay in BayIndex.All())
            {
                LandVehicle van = DockTransitAccess.Occupant(bay.Dock);
                string vanText = "<empty>";
                if (van != null)
                {
                    try
                    {
                        vanText = van.VehicleName + " owned=" + van.IsPlayerOwned + " cargo=" + CargoIn(van);
                    }
                    catch
                    {
                        vanText = "<unreadable>";
                    }
                }

                int inSlots = 0, outSlots = 0;
                bool accepting = false;
                try
                {
                    inSlots = bay.Dock.InputSlots != null ? bay.Dock.InputSlots.Count : 0;
                    outSlots = bay.Dock.OutputSlots != null ? bay.Dock.OutputSlots.Count : 0;
                    accepting = bay.Dock.IsAcceptingItems;
                }
                catch
                {
                    // leave defaults
                }

                output.Add("  bay " + BayIndex.All().IndexOf(bay) + ": " + bay.Label +
                           "  accepting=" + accepting + "  in=" + inSlots + " out=" + outSlots +
                           "  van=" + vanText);
            }

            foreach (DriverRecord d in Roster.Current.Drivers)
            {
                output.Add("  driver " + Roster.Current.Drivers.IndexOf(d) + ": " + d.DisplayName +
                           " - " + DriveEngine.Describe(d.EmployeeGuid));
            }

            try
            {
                int markers = 0;
                var pois = UnityEngine.Object.FindObjectsOfType<Il2CppScheduleOne.Map.POI>();
                for (int i = 0; i < pois.Length; i++)
                {
                    if (pois[i] != null &&
                        pois[i].gameObject.name.StartsWith("Drivers_MapMarker", StringComparison.Ordinal))
                        markers++;
                }
                output.Add("  active driver map markers: " + markers);
            }
            catch
            {
                // diagnostic only
            }

            return output;
        }

        private static List<string> Vans()
        {
            var output = new List<string>();
            var vehicles = UnityEngine.Object.FindObjectsOfType<LandVehicle>();
            if (vehicles == null) return output;

            for (int i = 0; i < vehicles.Length; i++)
            {
                LandVehicle v = vehicles[i];
                if (v == null) continue;
                try
                {
                    if (!v.IsPlayerOwned) continue;
                    output.Add("  " + v.VehicleName + "  parked=" + v.isParked +
                               "  cargo=" + CargoIn(v) + "  pos=" + v.transform.position.ToString("0"));
                }
                catch
                {
                    // skip
                }
            }
            if (output.Count == 0) output.Add("  no vehicles you own found");
            return output;
        }

        private static List<string> ParkVan(string bayText, string vanText = null)
        {
            var output = new List<string>();
            List<BayEntry> bays = BayIndex.All();

            if (!int.TryParse(bayText, out int index) || index < 0 || index >= bays.Count)
                return new List<string> { "  give a bay index 0.." + Math.Max(0, bays.Count - 1) };

            BayEntry bay = bays[index];

            // Optional second arg picks by the 'test vans' / 'driver vans' ordering
            // (sorted by GUID); without it the first owned vehicle found is used.
            LandVehicle van = null;
            if (vanText != null && int.TryParse(vanText, out int vanIndex))
            {
                var owned = DriveEngine.OwnedVehicles();
                if (vanIndex < 0 || vanIndex >= owned.Count)
                    return new List<string> { "  give a van index 0.." + Math.Max(0, owned.Count - 1) };
                van = owned[vanIndex].Value;
            }
            else
            {
                var vehicles = UnityEngine.Object.FindObjectsOfType<LandVehicle>();
                if (vehicles != null)
                {
                    for (int i = 0; i < vehicles.Length; i++)
                    {
                        LandVehicle v = vehicles[i];
                        if (v == null) continue;
                        try
                        {
                            if (v.IsPlayerOwned) { van = v; break; }
                        }
                        catch
                        {
                            // skip
                        }
                    }
                }
            }

            if (van == null) return new List<string> { "  no vehicle you own exists" };

            ParkingLot lot = bay.Dock.Parking;
            var spots = lot != null ? lot.ParkingSpots : null;
            if (spots == null || spots.Count == 0) return new List<string> { "  that bay has no parking spots" };

            ParkingSpot spot = null;
            for (int i = 0; i < spots.Count; i++)
            {
                if (spots[i] == null) continue;
                LandVehicle occupant = spots[i].OccupantVehicle;
                if (occupant == null || occupant == van) { spot = spots[i]; break; }
            }
            if (spot == null) spot = spots[0];

            // Free whatever spot it is leaving, or the old one keeps reporting it.
            try
            {
                ParkingSpot previous = van.CurrentParkingSpot;
                if (previous != null && previous.OccupantVehicle == van) previous.SetOccupant(null);
            }
            catch
            {
                // best effort
            }

            try
            {
                var agent = van.Agent;
                if (agent != null) { agent.StopNavigating(); agent.EndDriving(); }
            }
            catch
            {
                // best effort
            }

            if (spot.AlignmentPoint != null) van.AlignTo(spot.AlignmentPoint, spot.Alignment, true);
            spot.SetOccupant(van);
            van.CurrentParkingLot = spot.ParentLot;
            van.CurrentParkingSpot = spot;
            bay.Dock.RefreshOccupant();

            output.Add("  parked " + van.VehicleName + " at " + bay.Label);
            return output;
        }

        private static List<string> Cargo(string bayText, string qtyText)
        {
            List<BayEntry> bays = BayIndex.All();
            if (!int.TryParse(bayText, out int index) || index < 0 || index >= bays.Count)
                return new List<string> { "  give a bay index 0.." + Math.Max(0, bays.Count - 1) };
            if (!int.TryParse(qtyText, out int qty) || qty <= 0)
                return new List<string> { "  give a positive quantity" };

            LandVehicle van = DockTransitAccess.Occupant(bays[index].Dock);
            if (van == null) return new List<string> { "  nothing is parked in " + bays[index].Label };

            StorageEntity storage = van.Storage;
            if (storage == null) return new List<string> { "  that vehicle has no storage" };

            // Clone something that already exists rather than trying to mint an ItemDefinition
            // from nothing - the world is full of stock and a copy stacks exactly like it.
            ItemInstance template = AnyItemInWorld();
            if (template == null) return new List<string> { "  found no item anywhere to copy" };

            ItemInstance copy = template.GetCopy(qty);
            storage.InsertItem(copy, true);

            return new List<string>
            {
                "  put " + qty + " x " + SafeId(copy) + " into " + van.VehicleName +
                " (now " + CargoIn(van) + ")",
            };
        }

        // ------------------------------------------------------------------ discovery probes

        /// <summary>
        /// Dump dialogue container assets: every node, choice and link, with labels. This is
        /// how the exact label strings for the Fixer's hire flow were discovered - method
        /// bodies are absent from interop assemblies, so the labels can only be read from the
        /// live asset.
        /// </summary>
        private static List<string> FixerDialogue(string filter)
        {
            var output = new List<string>();
            var containers = UnityEngine.Resources.FindObjectsOfTypeAll<
                Il2CppScheduleOne.Dialogue.DialogueContainer>();
            if (containers == null || containers.Length == 0)
                return new List<string> { "  no DialogueContainer assets loaded" };

            bool all = string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase);
            string match = all || string.IsNullOrEmpty(filter) ? null : filter.ToLowerInvariant();

            var names = new List<string>();
            for (int i = 0; i < containers.Length; i++)
            {
                var c = containers[i];
                if (c == null) continue;
                string name;
                try { name = c.name ?? "<unnamed>"; }
                catch { continue; }
                names.Add(name);

                bool interesting = all;
                if (!interesting)
                {
                    string probe = match ?? "fixer";
                    interesting = name.ToLowerInvariant().Contains(probe);
                }
                if (!interesting && match == null)
                {
                    string lower = name.ToLowerInvariant();
                    interesting = lower.Contains("employee") || lower.Contains("hire") ||
                                  lower.Contains("recruit");
                }
                if (!interesting) continue;

                output.Add("  === container '" + name + "'  allowExit=" + SafeAllowExit(c));
                DumpContainer(c, output);
            }

            output.Add("  --- all " + names.Count + " containers: " + string.Join(", ", names));
            return output;
        }

        private static string SafeAllowExit(Il2CppScheduleOne.Dialogue.DialogueContainer c)
        {
            try { return c.allowExit.ToString(); }
            catch { return "?"; }
        }

        private static void DumpContainer(Il2CppScheduleOne.Dialogue.DialogueContainer c,
                                          List<string> output)
        {
            // Node guid -> label, so links can be printed readably.
            var labels = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var nodes = c.DialogueNodeData;
                for (int n = 0; n < nodes.Count; n++)
                {
                    var node = nodes[n];
                    if (node == null) continue;
                    labels[node.Guid ?? ""] = node.DialogueNodeLabel ?? "<nolabel>";
                }
                var branches = c.BranchNodeData;
                if (branches != null)
                {
                    for (int b = 0; b < branches.Count; b++)
                    {
                        var br = branches[b];
                        if (br == null) continue;
                        labels[br.Guid ?? ""] = "branch:" + (br.BranchLabel ?? "<nolabel>");
                    }
                }

                for (int n = 0; n < nodes.Count; n++)
                {
                    var node = nodes[n];
                    if (node == null) continue;
                    string text = (node.DialogueText ?? "").Replace("\n", " ");
                    if (text.Length > 70) text = text.Substring(0, 70) + "...";
                    output.Add("    node '" + node.DialogueNodeLabel + "': \"" + text + "\"");

                    var choices = node.choices;
                    if (choices == null) continue;
                    for (int ch = 0; ch < choices.Length; ch++)
                    {
                        var choice = choices[ch];
                        if (choice == null) continue;
                        string target = "?";
                        try
                        {
                            var link = c.GetLink(choice.Guid);
                            if (link != null && labels.TryGetValue(link.TargetNodeGuid ?? "", out string l))
                                target = l;
                        }
                        catch
                        {
                            // leave ?
                        }
                        output.Add("      choice label='" + choice.ChoiceLabel + "' text='" +
                                   choice.ChoiceText + "' -> " + target);
                    }
                }

                if (branches != null)
                {
                    for (int b = 0; b < branches.Count; b++)
                    {
                        var br = branches[b];
                        if (br == null) continue;
                        output.Add("    branch '" + br.BranchLabel + "' options=" +
                                   (br.options != null ? br.options.Length : 0));
                    }
                }
            }
            catch (Exception ex)
            {
                output.Add("    <failed: " + ex.Message + ">");
            }
        }

        private static List<string> Deliveries()
        {
            var output = new List<string>();
            try
            {
                var manager = UnityEngine.Object.FindObjectOfType<DeliveryManager>();
                if (manager == null) return new List<string> { "  no DeliveryManager in the scene" };

                var deliveries = manager.Deliveries;
                int count = deliveries != null ? deliveries.Count : 0;
                output.Add("  " + count + " active delivery(ies)");
                for (int i = 0; i < count; i++)
                {
                    var d = deliveries[i];
                    if (d == null) continue;
                    output.Add("    " + d.DeliveryID + ": " + d.StoreName + " -> " +
                               d.DestinationCode + "/" + d.LoadingDockIndex +
                               "  status=" + d.Status + "  eta=" + d.TimeUntilArrival + "min");
                }
            }
            catch (Exception ex)
            {
                output.Add("  could not read deliveries: " + ex.Message);
            }
            return output;
        }

        /// <summary>
        /// Run the fixer hire end-to-end the way the dialogue would: our choice label through
        /// ChoiceCallback (exercising the rewrite patch), a property selection, Confirm. Only
        /// the mouse clicks are skipped - every patched code path is the real one.
        /// </summary>
        private static List<string> HireDriver(string bayText)
        {
            var output = new List<string>();

            var controller = UnityEngine.Object.FindObjectOfType<
                Il2CppScheduleOne.Dialogue.DialogueController_Fixer>();
            if (controller == null) return new List<string> { "  no DialogueController_Fixer in the scene" };

            List<BayEntry> bays = BayIndex.All();
            if (bays.Count == 0) return new List<string> { "  no owned property with a loading bay" };
            int index = 0;
            if (!string.IsNullOrEmpty(bayText)) int.TryParse(bayText, out index);
            if (index < 0 || index >= bays.Count) index = 0;

            var money = UnityEngine.Object.FindObjectOfType<Il2CppScheduleOne.Money.MoneyManager>();
            float before = money != null ? money.cashBalance : -1f;
            int driversBefore = Roster.Current.Drivers.Count;

            controller.ChoiceCallback(FixerHire.ChoiceLabel);
            output.Add("  after choice: selectedEmployeeType=" + controller.selectedEmployeeType);

            controller.selectedProperty = bays[index].Property;
            controller.Confirm();

            float after = money != null ? money.cashBalance : -1f;
            output.Add("  cash " + before.ToString("0") + " -> " + after.ToString("0"));
            output.Add("  drivers " + driversBefore + " -> " + Roster.Current.Drivers.Count);
            if (Roster.Current.Drivers.Count > driversBefore)
            {
                DriverRecord newest = Roster.Current.Drivers[Roster.Current.Drivers.Count - 1];
                output.Add("  hired: " + newest.DisplayName + " (" + newest.EmployeeGuid + ")");
            }
            return output;
        }

        private static List<string> Panel()
        {
            DriverPanel.Toggle();
            return new List<string> { "  panel is now " + (DriverPanel.IsOpen ? "open" : "closed") };
        }

        /// <summary>
        /// Put a synthetic delivery for a bay into the real DeliveryManager (hours away, so
        /// the game will not act on it during the test), or clear synthetic ones out.
        /// </summary>
        private static List<string> FakeDelivery(string arg)
        {
            var manager = UnityEngine.Object.FindObjectOfType<DeliveryManager>();
            if (manager == null) return new List<string> { "  no DeliveryManager in the scene" };

            if (string.Equals(arg, "clear", StringComparison.OrdinalIgnoreCase))
            {
                int removed = 0;
                var list = manager.Deliveries;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var d = list[i];
                    if (d != null && d.DeliveryID != null && d.DeliveryID.StartsWith("driverstest_"))
                    {
                        list.RemoveAt(i);
                        removed++;
                    }
                }
                return new List<string> { "  removed " + removed + " fake delivery(ies)" };
            }

            List<BayEntry> bays = BayIndex.All();
            if (!int.TryParse(arg, out int index) || index < 0 || index >= bays.Count)
                return new List<string> { "  give a bay index 0.." + Math.Max(0, bays.Count - 1) };

            BayEntry bay = bays[index];
            var delivery = new DeliveryInstance(
                "driverstest_" + DateTime.Now.Ticks,
                "Test Store",
                bay.Ref.PropertyCode,
                bay.Ref.DockIndex,
                new Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<
                    Il2CppScheduleOne.DevUtilities.StringIntPair>(0),
                EDeliveryStatus.InTransit,
                6000);
            manager.Deliveries.Add(delivery);

            return new List<string>
            {
                "  injected an InTransit delivery for " + bay.Label + " (eta 6000 min)",
                "  DeliveryWatch sees it: " + DeliveryWatch.DeliveryActiveFor(bay.Ref),
            };
        }

        /// <summary>
        /// Dump the Packager config panel prefab's hierarchy - names, components, label
        /// texts - so custom rows can target real objects instead of guessed ones.
        /// </summary>
        private static List<string> ConfigPanelDump(string which)
        {
            var output = new List<string>();
            var management = FindManagement();
            if (management == null)
                return new List<string> { "  no ManagementInterface anywhere (even inactive)" };

            Il2CppScheduleOne.Management.UI.ConfigPanel prefab;
            if (string.Equals(which, "live", StringComparison.OrdinalIgnoreCase))
            {
                prefab = management.loadedPanel;
                if (prefab == null) return new List<string> { "  no live panel is loaded" };
            }
            else
            {
                prefab = management.GetConfigPanelPrefab(
                    Il2CppScheduleOne.Management.EConfigurableType.Packager);
            }
            if (prefab == null) return new List<string> { "  no Packager config panel prefab" };

            var packagerPanel = prefab.TryCast<Il2CppScheduleOne.UI.Management.PackagerConfigPanel>();
            if (packagerPanel != null)
            {
                output.Add("  BedUI=" + PathOf(packagerPanel.BedUI));
                output.Add("  StationsUI=" + PathOf(packagerPanel.StationsUI));
                output.Add("  RoutesUI=" + PathOf(packagerPanel.RoutesUI));
            }

            DumpTransform(prefab.transform, 0, output);
            return output;
        }

        /// <summary>Dump the deliveries app's status card prefab tree.</summary>
        private static List<string> StatusCardDump()
        {
            var output = new List<string>();
            try
            {
                var apps = UnityEngine.Resources.FindObjectsOfTypeAll<
                    Il2CppScheduleOne.UI.Phone.Delivery.DeliveryApp>();
                if (apps == null || apps.Length == 0)
                    return new List<string> { "  no DeliveryApp found" };

                var prefab = apps[0].StatusDisplayPrefab;
                if (prefab == null) return new List<string> { "  no StatusDisplayPrefab" };
                DumpTransform(prefab.transform, 0, output);
            }
            catch (Exception ex)
            {
                output.Add("  failed: " + ex.Message);
            }
            return output;
        }

        /// <summary>Force-build the phone app's driver status cards and report them.</summary>
        private static List<string> DriverCards()
        {
            var output = new List<string>();
            try
            {
                var apps = UnityEngine.Resources.FindObjectsOfTypeAll<
                    Il2CppScheduleOne.UI.Phone.Delivery.DeliveryApp>();
                if (apps == null || apps.Length == 0)
                    return new List<string> { "  no DeliveryApp found" };

                DeliveryAppDrivers.Refresh(apps[0]);
                output.Add("  built " + DeliveryAppDrivers.CardCount + " card(s)");

                var container = apps[0].StatusDisplayContainer;
                if (container != null)
                {
                    for (int i = 0; i < container.childCount; i++)
                    {
                        var child = container.GetChild(i);
                        if (!child.name.StartsWith("Drivers_Status_")) continue;
                        output.Add("  " + child.name + ":");

                        var tmps = child.GetComponentsInChildren<Il2CppTMPro.TextMeshProUGUI>(true);
                        for (int t = 0; t < tmps.Length; t++)
                        {
                            var label = tmps[t];
                            output.Add("    [" + (label.gameObject.activeInHierarchy ? "on " : "off") +
                                       "] " + label.gameObject.name + ": " +
                                       (label.text ?? "").Replace("\n", " | "));
                        }
                        var texts = child.GetComponentsInChildren<UnityEngine.UI.Text>(true);
                        for (int t = 0; t < texts.Length; t++)
                        {
                            var label = texts[t];
                            output.Add("    [" + (label.gameObject.activeInHierarchy ? "on " : "off") +
                                       "] " + label.gameObject.name + " (Text): " +
                                       (label.text ?? "").Replace("\n", " | "));
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                output.Add("  failed: " + ex.Message);
            }
            return output;
        }

        /// <summary>Clear the vanilla work gates on a driver so a trip can be exercised.</summary>
        private static List<string> PayDriver(string driverText)
        {
            List<DriverRecord> drivers = Roster.Current.Drivers;
            if (!int.TryParse(driverText, out int index) || index < 0 || index >= drivers.Count)
                return new List<string> { "  give a driver index 0.." + Math.Max(0, drivers.Count - 1) };

            var employee = Roster.ResolveEmployee(drivers[index].EmployeeGuid);
            if (employee == null) return new List<string> { "  driver is not in the world" };

            var output = new List<string>();
            try
            {
                output.Add("  before: canWork=" + employee.CanWork() +
                           " paid=" + employee.PaidForToday +
                           " waitingOutside=" + employee.IsWaitingOutside);
                employee.SetIsPaid();
                employee.SetWaitOutside(false);
                output.Add("  after SetIsPaid+SetWaitOutside(false): canWork=" + employee.CanWork() +
                           " paid=" + employee.PaidForToday +
                           " waitingOutside=" + employee.IsWaitingOutside);
            }
            catch (Exception ex)
            {
                output.Add("  failed: " + ex.Message);
            }
            return output;
        }

        /// <summary>Assign the first free employee home to a driver (vanilla setup, scripted).</summary>
        private static List<string> HomeDriver(string driverText)
        {
            List<DriverRecord> drivers = Roster.Current.Drivers;
            if (!int.TryParse(driverText, out int index) || index < 0 || index >= drivers.Count)
                return new List<string> { "  give a driver index 0.." + Math.Max(0, drivers.Count - 1) };

            var employee = Roster.ResolveEmployee(drivers[index].EmployeeGuid);
            if (employee == null) return new List<string> { "  driver is not in the world" };

            var output = new List<string>();
            try
            {
                // A bed is assigned through the employee's own configuration ObjectField
                // (what the clipboard's Bed row writes) - EmployeeHome.SetAssignedEmployee
                // alone leaves GetHome() null and the employee unable to work.
                var packager = employee.TryCast<Il2CppScheduleOne.Employees.Packager>();
                var config = packager != null
                    ? packager.configuration.TryCast<
                        Il2CppScheduleOne.Management.PackagerConfiguration>()
                    : null;
                if (config == null || config.Home == null)
                    return new List<string> { "  no packager configuration with a Home field" };

                var homes = UnityEngine.Object.FindObjectsOfType<Il2CppScheduleOne.Employees.EmployeeHome>();
                Il2CppScheduleOne.Employees.EmployeeHome chosen = null;
                Il2CppScheduleOne.Employees.EmployeeHome taken = null;
                int total = homes != null ? homes.Length : 0;
                for (int i = 0; i < total; i++)
                {
                    if (homes[i] == null) continue;
                    if (homes[i].AssignedEmployee == null) { chosen = homes[i]; break; }
                    if (taken == null) taken = homes[i];
                }
                if (chosen == null && taken != null)
                {
                    // Test-only: steal a colleague's bed in this disposable dev save.
                    var evicted = taken.AssignedEmployee;
                    output.Add("  (took the bed from " +
                               (evicted != null ? evicted.FirstName : "nobody") + ")");
                    chosen = taken;
                }
                if (chosen == null)
                    return new List<string> { "  no employee home among " + total };

                var buildable = chosen.GetComponentInParent<
                    Il2CppScheduleOne.EntityFramework.BuildableItem>();
                if (buildable == null)
                    return new List<string> { "  home has no BuildableItem parent" };

                config.Home.SetObject(buildable, true);
                output.Add("  set config Home; canWork=" + employee.CanWork() +
                           " home=" + (employee.GetHome() != null) +
                           " waitingOutside=" + employee.IsWaitingOutside);
            }
            catch (Exception ex)
            {
                output.Add("  failed: " + ex.Message);
            }
            return output;
        }

        /// <summary>The management UI, even while its GameObject is inactive.</summary>
        private static Il2CppScheduleOne.Management.ManagementInterface FindManagement()
        {
            try
            {
                var instance = Il2CppScheduleOne.DevUtilities.Singleton<
                    Il2CppScheduleOne.Management.ManagementInterface>.Instance;
                if (instance != null) return instance;
            }
            catch { }

            try
            {
                var all = UnityEngine.Resources.FindObjectsOfTypeAll<
                    Il2CppScheduleOne.Management.ManagementInterface>();
                if (all != null && all.Length > 0) return all[0];
            }
            catch { }
            return null;
        }

        private static string PathOf(UnityEngine.Component c)
        {
            if (c == null) return "<null>";
            try
            {
                var parts = new List<string>();
                var t = c.transform;
                while (t != null) { parts.Insert(0, t.name); t = t.parent; }
                return string.Join("/", parts);
            }
            catch { return "<unreadable>"; }
        }

        private static void DumpTransform(UnityEngine.Transform t, int depth, List<string> output)
        {
            if (t == null || depth > 6 || output.Count > 220) return;
            try
            {
                var sb = new StringBuilder();
                sb.Append("  ").Append(new string(' ', depth * 2)).Append(t.name);
                if (!t.gameObject.activeSelf) sb.Append(" (inactive)");
                if (depth <= 1)
                {
                    var rect = t.TryCast<RectTransform>();
                    if (rect != null)
                        sb.Append("  @").Append(rect.anchoredPosition.ToString("0"))
                          .Append(" size ").Append(rect.rect.size.ToString("0"));
                }

                var comps = t.GetComponents<UnityEngine.Component>();
                if (comps != null)
                {
                    var names = new List<string>();
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var comp = comps[i];
                        if (comp == null) continue;
                        string typeName = comp.GetIl2CppType().Name;
                        if (typeName == "RectTransform" || typeName == "CanvasRenderer") continue;
                        names.Add(typeName);

                        try
                        {
                            var tmp = comp.TryCast<Il2CppTMPro.TextMeshProUGUI>();
                            if (tmp != null && !string.IsNullOrEmpty(tmp.text))
                                names[names.Count - 1] += "('" + tmp.text + "')";
                        }
                        catch { }
                    }
                    if (names.Count > 0) sb.Append("  [").Append(string.Join(", ", names)).Append(']');
                }
                output.Add(sb.ToString());

                for (int i = 0; i < t.childCount; i++)
                    DumpTransform(t.GetChild(i), depth + 1, output);
            }
            catch (Exception ex)
            {
                output.Add("  <dump failed: " + ex.Message + ">");
            }
        }

        /// <summary>Open the config panel for a driver programmatically, if the game allows.</summary>
        private static List<string> OpenConfig(string driverText)
        {
            var output = new List<string>();
            List<DriverRecord> drivers = Roster.Current.Drivers;
            if (!int.TryParse(driverText, out int index) || index < 0 || index >= drivers.Count)
                return new List<string> { "  give a driver index 0.." + Math.Max(0, drivers.Count - 1) };

            var employee = Roster.ResolveEmployee(drivers[index].EmployeeGuid);
            if (employee == null) return new List<string> { "  driver is not in the world" };

            var packager = employee.TryCast<Il2CppScheduleOne.Employees.Packager>();
            if (packager == null) return new List<string> { "  driver is not a Packager underneath" };

            var management = FindManagement();
            if (management == null) return new List<string> { "  no ManagementInterface anywhere" };

            var list = new Il2CppSystem.Collections.Generic.List<
                Il2CppScheduleOne.Management.IConfigurable>();
            list.Add(packager.Cast<Il2CppScheduleOne.Management.IConfigurable>());

            try
            {
                management.Open(list, null);
                output.Add("  opened config for " + drivers[index].DisplayName);
            }
            catch (Exception ex)
            {
                output.Add("  Open threw: " + ex.Message);
            }
            return output;
        }

        /// <summary>Every employee's current "why I'm not working" list, verbatim.</summary>
        private static List<string> WorkIssues()
        {
            var output = new List<string>();
            try
            {
                var employees = UnityEngine.Object.FindObjectsOfType<
                    Il2CppScheduleOne.Employees.Employee>();
                if (employees == null) return new List<string> { "  no employees found" };

                for (int i = 0; i < employees.Length; i++)
                {
                    var employee = employees[i];
                    if (employee == null) continue;
                    string name = "?", role = "";
                    try { name = employee.gameObject.name; } catch { }
                    try
                    {
                        role = Roster.Current.Find(employee.GUID.ToString()) != null
                            ? " [DRIVER]" : "";
                    }
                    catch { }

                    var issues = employee.WorkIssues;
                    int count = issues != null ? issues.Count : 0;
                    output.Add("  " + name + role + ": " + count + " issue(s)");
                    for (int r = 0; r < count; r++)
                    {
                        var issue = issues[r];
                        if (issue == null) continue;
                        output.Add("    reason: " + issue.Reason);
                        output.Add("    fix:    " + issue.Fix + "  (priority " + issue.Priority + ")");
                    }
                }
            }
            catch (Exception ex)
            {
                output.Add("  workissues threw: " + ex.Message);
            }
            return output;
        }

        /// <summary>
        /// Every vehicle in the world and how it is being simulated right now - the ground
        /// truth on whether, and how, the game itself drives cars.
        /// </summary>
        private static List<string> Traffic()
        {
            var output = new List<string>();
            try
            {
                var vehicles = UnityEngine.Object.FindObjectsOfType<LandVehicle>();
                if (vehicles == null || vehicles.Length == 0)
                    return new List<string> { "  no vehicles in the world" };

                for (int i = 0; i < vehicles.Length; i++)
                {
                    LandVehicle vehicle = vehicles[i];
                    if (vehicle == null) continue;
                    try
                    {
                        var agent = vehicle.Agent;
                        var rb = vehicle.Rb;
                        output.Add("  " + (vehicle.VehicleName ?? "?") +
                                   "  owned=" + vehicle.IsPlayerOwned +
                                   "  pos=" + vehicle.transform.position.ToString("0") +
                                   "  physSim=" + vehicle.IsPhysicallySimulated +
                                   "  rbKin=" + (rb != null && rb.isKinematic) +
                                   "  auto=" + (agent != null && agent.AutoDriving) +
                                   "  kinMode=" + (agent != null && agent.KinematicMode) +
                                   "  wheelKmh=" + vehicle.Speed_Kmh.ToString("0") +
                                   "  throttle=" + vehicle.currentThrottle.ToString("0.00"));
                    }
                    catch (Exception ex)
                    {
                        output.Add("  <unreadable: " + ex.Message + ">");
                    }
                }
            }
            catch (Exception ex)
            {
                output.Add("  traffic probe threw: " + ex.Message);
            }
            return output;
        }

        /// <summary>Everything about the first MOVING unowned vehicle - the working example.</summary>
        private static List<string> CarDump()
        {
            var output = new List<string>();
            try
            {
                var vehicles = UnityEngine.Object.FindObjectsOfType<LandVehicle>();
                LandVehicle car = null;
                for (int i = 0; i < vehicles.Length; i++)
                {
                    var vehicle = vehicles[i];
                    if (vehicle == null) continue;
                    try
                    {
                        if (!vehicle.IsPlayerOwned && Math.Abs(vehicle.Speed_Kmh) > 5f)
                        {
                            car = vehicle;
                            break;
                        }
                    }
                    catch { }
                }
                if (car == null) return new List<string> { "  no unowned vehicle is moving right now - retry" };

                var agent = car.Agent;
                var rb = car.Rb;
                output.Add("  " + car.VehicleName + "  at " + car.transform.position.ToString("0"));
                output.Add("  vehicle: physSim=" + car.IsPhysicallySimulated +
                           " wheelKmh=" + car.Speed_Kmh.ToString("0.0") +
                           " currentThrottle=" + car.currentThrottle.ToString("0.00") +
                           " throttleOvr=" + car.throttleOverride.ToString("0.00") +
                           " steerOvr=" + car.steerOverride.ToString("0.00") +
                           " brakes=" + car.BrakesApplied +
                           " handbrake=" + car.HandbrakeApplied +
                           " handbrakeOvr=" + car.handbrakeOverride);
                int npcs = 0, npcSlots = -1;
                try
                {
                    var occupants = car.OccupantNPCs;
                    npcSlots = occupants != null ? occupants.Length : -1;
                    if (occupants != null)
                        for (int i = 0; i < occupants.Length; i++)
                            if (occupants[i] != null) npcs++;
                }
                catch { }
                output.Add("  occupants: npcSlots=" + npcSlots + " npcs=" + npcs +
                           " IsOccupied=" + car.IsOccupied +
                           " localDriver=" + car.LocalPlayerIsDriver);
                if (agent != null)
                {
                    int pathPoints = -1;
                    try
                    {
                        pathPoints = agent.path != null && agent.path.vectorPath != null
                            ? agent.path.vectorPath.Count : -1;
                    }
                    catch { }
                    output.Add("  agent: enabled=" + agent.enabled +
                               " auto=" + agent.AutoDriving +
                               " kinMode=" + agent.KinematicMode +
                               " targetSpeed=" + agent.targetSpeed.ToString("0.0") +
                               " steer=" + agent.targetSteerAngle_Normalized.ToString("0.00") +
                               " pathPts=" + pathPoints +
                               " navSettings=" + (agent.currentNavigationSettings != null) +
                               " calcInProgress=" + agent.NavigationCalculationInProgress);
                    try
                    {
                        var settings = agent.currentNavigationSettings;
                        if (settings != null)
                            output.Add("  navSettings: endAtRoad=" + settings.endAtRoad +
                                       " proximity=" + settings.ensureProximityToGraph +
                                       " teleportOnFail=" + settings.teleportToGraphIfCalculationFails);
                    }
                    catch { }
                    try
                    {
                        var flags = agent.Flags;
                        if (flags != null)
                            output.Add("  flags: overrideSpeed=" + flags.OverrideSpeed + "/" +
                                       flags.OverriddenSpeed.ToString("0") +
                                       " limitMult=" + flags.SpeedLimitMultiplier.ToString("0.0") +
                                       " useRoads=" + flags.UseRoads +
                                       " obstacle=" + flags.ObstacleMode +
                                       " lights=" + flags.IgnoreTrafficLights);
                    }
                    catch { }
                }
                if (rb != null)
                    output.Add("  rigidbody: isKinematic=" + rb.isKinematic +
                               " sleeping=" + rb.IsSleeping() +
                               " vel=" + rb.velocity.magnitude.ToString("0.0"));
                if (agent != null)
                {
                    try
                    {
                        output.Add("  seekers: road=" + (agent.roadSeeker != null ? "present" : "NULL") +
                                   "/" + (agent.roadSeeker != null && agent.roadSeeker.enabled) +
                                   "  general=" + (agent.generalSeeker != null ? "present" : "NULL") +
                                   "/" + (agent.generalSeeker != null && agent.generalSeeker.enabled));
                    }
                    catch (Exception ex)
                    {
                        output.Add("  seeker probe threw: " + ex.Message);
                    }
                }
            }
            catch (Exception ex)
            {
                output.Add("  cardump threw: " + ex.Message);
            }
            return output;
        }

        /// <summary>Does the game's own Navigate() work today? Traffic suggests it might.</summary>
        private static List<string> NativeNav(string bayText)
        {
            var output = new List<string>();
            List<BayEntry> bays = BayIndex.All();
            if (!int.TryParse(bayText, out int bayIndex) || bayIndex < 0 || bayIndex >= bays.Count)
                return new List<string> { "  usage: test nav <bayIndex>" };

            var vehicles = DriveEngine.OwnedVehicles();
            if (vehicles.Count == 0) return new List<string> { "  no owned vehicle" };
            LandVehicle van = vehicles[0].Value;
            var agent = van.Agent;
            if (agent == null) return new List<string> { "  no agent" };

            try
            {
                // Start ON the road, like every traffic car does: the game's A* start-snap
                // was the original suspect, and our vans always begin ~30-50 m off-network
                // in a bay.
                Vector3 target = LotAnchor(bays[bayIndex]);
                List<Vector3> road = RoadRoute.FindRoute(van.transform.position, target);
                if (road != null && road.Count >= 2)
                {
                    var spot = van.CurrentParkingSpot;
                    if (van.isParked || spot != null) van.ExitPark(false);
                    if (spot != null && spot.OccupantVehicle == van) spot.SetOccupant(null);
                    van.CurrentParkingLot = null;
                    van.CurrentParkingSpot = null;
                    Quaternion facing = Quaternion.LookRotation(
                        (road[1] - road[0]).normalized, Vector3.up);
                    van.SetTransform(road[0] + Vector3.up * 0.5f, facing);
                    van.UpdatePhysicallySimulated(true);
                    van.HandbrakeApplied = false;
                    output.Add("  placed on the road at " + road[0].ToString("0"));
                }

                if (!agent.enabled) agent.enabled = true;
                var settings = new Il2CppScheduleOne.Vehicles.AI.NavigationSettings
                {
                    endAtRoad = false,
                    ensureProximityToGraph = true,
                    teleportToGraphIfCalculationFails = true,
                };
                agent.Navigate(target, settings, null);
                _probeVehicle = van;
                _probeRouteEnd = target;
                _probeRouteLength = 0f;
                output.Add("  Navigate() issued from " + van.transform.position.ToString("0") +
                           " to " + _probeRouteEnd.ToString("0"));
                output.Add("  calcInProgress=" + agent.NavigationCalculationInProgress +
                           "  poll with: test drivestat");
            }
            catch (Exception ex)
            {
                output.Add("  Navigate threw: " + ex.Message);
            }
            return output;
        }

        /// <summary>Transfer a driver through the game's own flow, to test run clearing.</summary>
        private static List<string> TransferDriver(string driverText, string bayText)
        {
            var drivers = Roster.Current.Drivers;
            if (!int.TryParse(driverText, out int index) || index < 0 || index >= drivers.Count)
                return new List<string> { "  usage: test transferdriver <driver> <bayIndex>" };

            List<BayEntry> bays = BayIndex.All();
            if (!int.TryParse(bayText, out int bayIndex) || bayIndex < 0 || bayIndex >= bays.Count)
                return new List<string> { "  give a bay index 0.." + Math.Max(0, bays.Count - 1) };

            var employee = Roster.ResolveEmployee(drivers[index].EmployeeGuid);
            if (employee == null) return new List<string> { "  driver not in the world" };

            string code = bays[bayIndex].Ref.PropertyCode;
            try
            {
                employee.SendTransfer(code);
                return new List<string> { "  sent transfer of " + drivers[index].DisplayName +
                                          " to '" + code + "'" };
            }
            catch (Exception ex)
            {
                return new List<string> { "  transfer threw: " + ex.Message };
            }
        }

        // ------------------------------------------------------------------ road routing probes

        /// <summary>What the pathfinding scene actually contains, before trusting RoadRoute.</summary>
        private static List<string> Graphs()
        {
            var output = new List<string>();
            try
            {
                var astar = Il2Cpp.AstarPath.active;
                if (astar == null) return new List<string> { "  no AstarPath in the scene" };

                var graphs = astar.data != null ? astar.data.graphs : null;
                if (graphs == null) return new List<string> { "  AstarPath has no graphs" };

                for (int i = 0; i < graphs.Length; i++)
                {
                    var graph = graphs[i];
                    if (graph == null) { output.Add("  graph " + i + ": <null>"); continue; }

                    string name = "?", type = "?";
                    int nodes = -1, walkable = -1;
                    try { name = graph.name; } catch { }
                    try { type = graph.GetIl2CppType().Name; } catch { }
                    try
                    {
                        var point = graph.TryCast<Il2CppPathfinding.PointGraph>();
                        if (point != null && point.nodes != null)
                        {
                            nodes = 0; walkable = 0;
                            var arr = point.nodes;
                            for (int n = 0; n < arr.Length; n++)
                            {
                                if (arr[n] == null) continue;
                                nodes++;
                                try { if (arr[n].Walkable) walkable++; } catch { }
                            }
                        }
                    }
                    catch { }
                    output.Add("  graph " + i + ": '" + name + "' (" + type + ") nodes=" +
                               nodes + " walkable=" + walkable);
                }

                output.Add("  agent graph names: vehicle='" +
                           Il2CppScheduleOne.Vehicles.AI.VehicleAgent.VehicleGraphName +
                           "' road='" +
                           Il2CppScheduleOne.Vehicles.AI.VehicleAgent.RoadGraphName + "'");

                output.Add("  RoadRoute: " + RoadRoute.Describe());
            }
            catch (Exception ex)
            {
                output.Add("  graphs probe threw: " + ex.Message);
            }
            return output;
        }

        /// <summary>Route between two bays without moving anything.</summary>
        private static List<string> Route(string fromText, string toText)
        {
            var output = new List<string>();
            List<BayEntry> bays = BayIndex.All();
            if (!int.TryParse(fromText, out int fromIndex) || fromIndex < 0 || fromIndex >= bays.Count ||
                !int.TryParse(toText, out int toIndex) || toIndex < 0 || toIndex >= bays.Count)
                return new List<string> { "  usage: test route <fromBay> <toBay>  (0.." +
                                          Math.Max(0, bays.Count - 1) + ")" };

            Vector3 from = LotAnchor(bays[fromIndex]);
            Vector3 to = LotAnchor(bays[toIndex]);
            output.Add("  from " + bays[fromIndex].Label + " " + from.ToString("0") +
                       "  (road " + (int)RoadRoute.DistanceToNetwork(from) + " m away)");
            output.Add("  to   " + bays[toIndex].Label + " " + to.ToString("0") +
                       "  (road " + (int)RoadRoute.DistanceToNetwork(to) + " m away)");

            List<Vector3> route = RoadRoute.FindRoute(from, to);
            if (route == null)
            {
                output.Add("  NO ROUTE  (" + RoadRoute.Describe() + ")");
                return output;
            }

            output.Add("  route: " + route.Count + " points, " + (int)RoadRoute.Length(route) + " m");
            for (int i = 0; i < route.Count && i < 5; i++)
                output.Add("    [" + i + "] " + route[i].ToString("0"));
            if (route.Count > 5)
                output.Add("    ... [" + (route.Count - 1) + "] " +
                           route[route.Count - 1].ToString("0"));
            return output;
        }

        private static LandVehicle _probeVehicle;
        private static Vector3 _probeRouteEnd;
        private static float _probeRouteLength;

        /// <summary>
        /// Drive the van parked in one bay to another bay's road point, outside the trip
        /// machinery - the minimal end-to-end test of route + agent steering.
        /// </summary>
        private static List<string> Drive(string fromText, string toText)
        {
            var output = new List<string>();
            List<BayEntry> bays = BayIndex.All();
            if (!int.TryParse(fromText, out int fromIndex) || fromIndex < 0 || fromIndex >= bays.Count ||
                !int.TryParse(toText, out int toIndex) || toIndex < 0 || toIndex >= bays.Count)
                return new List<string> { "  usage: test drive <fromBay> <toBay>" };

            LandVehicle van = DockTransitAccess.Occupant(bays[fromIndex].Dock);
            if (van == null || !van.IsPlayerOwned)
                return new List<string> { "  no van you own in " + bays[fromIndex].Label };

            Vector3 to = LotAnchor(bays[toIndex]);
            List<Vector3> route = RoadRoute.FindRoute(van.transform.position, to);
            if (route == null || route.Count < 2)
                return new List<string> { "  no route (" + RoadRoute.Describe() + ")" };

            int launchSkip = DriveEngine.PickLaunchIndex(route);
            if (launchSkip > 0)
            {
                route.RemoveRange(0, launchSkip);
                output.Add("  (launch node blocked - starting " + launchSkip +
                           " node(s) further along)");
            }
            if (route.Count < 2) return new List<string> { "  route too short after skip" };

            try
            {
                // Same sequence the engine uses: unpark, then hand to the mod's mover.
                var spot = van.CurrentParkingSpot;
                if (van.isParked || spot != null) van.ExitPark(false);
                if (spot != null && spot.OccupantVehicle == van) spot.SetOccupant(null);
                van.CurrentParkingLot = null;
                van.CurrentParkingSpot = null;

                if (!DriveEngine.BeginProbeDrive(van, route))
                    return new List<string> { "  the mover refused the route" };

                _probeVehicle = van;
                _probeRouteEnd = route[route.Count - 1];
                _probeRouteLength = RoadRoute.Length(route);

                output.Add("  driving " + (int)_probeRouteLength + " m via the mod mover");
                output.Add("  poll with: test drivestat");
            }
            catch (Exception ex)
            {
                output.Add("  drive threw: " + ex.Message);
            }
            return output;
        }

        // -- one-session diagnostic: which agent update methods actually run? -------------
        private static bool _agentProbeApplied;
        internal static int FixedUpdateCalls, UpdateSpeedCalls, UpdateSteeringCalls,
                            UpdateKinematicCalls, LateUpdateCalls;

        /// <summary>
        /// Count calls into the agent's drive chain. Debug-only, applied on demand from the
        /// bridge, never in normal play - these methods run per vehicle per physics tick.
        /// </summary>
        private static List<string> AgentProbe()
        {
            if (_agentProbeApplied)
                return new List<string>
                {
                    "  fixed=" + FixedUpdateCalls + " speed=" + UpdateSpeedCalls +
                    " steering=" + UpdateSteeringCalls + " kinematic=" + UpdateKinematicCalls +
                    " late=" + LateUpdateCalls +
                    " vehThrottle=" + VehUpdateThrottleCalls +
                    " vehApply=" + VehApplyThrottleCalls,
                };

            try
            {
                var harmony = new HarmonyLib.Harmony("Drivers.AgentProbe");
                Type agentType = typeof(Il2CppScheduleOne.Vehicles.AI.VehicleAgent);
                string[] names = { "FixedUpdate", "UpdateSpeed", "UpdateSteering",
                                   "UpdateKinematic", "LateUpdate" };
                string[] hooks = { nameof(Count_FixedUpdate), nameof(Count_UpdateSpeed),
                                   nameof(Count_UpdateSteering), nameof(Count_UpdateKinematic),
                                   nameof(Count_LateUpdate) };
                for (int i = 0; i < names.Length; i++)
                {
                    var original = HarmonyLib.AccessTools.Method(agentType, names[i]);
                    if (original == null) continue;
                    harmony.Patch(original, postfix: new HarmonyLib.HarmonyMethod(
                        typeof(TestBridge).GetMethod(hooks[i],
                            System.Reflection.BindingFlags.Static |
                            System.Reflection.BindingFlags.NonPublic)));
                }
                Type vehicleType = typeof(LandVehicle);
                string[] vNames = { "UpdateThrottle", "ApplyThrottle" };
                string[] vHooks = { nameof(Count_VehUpdateThrottle), nameof(Count_VehApplyThrottle) };
                for (int i = 0; i < vNames.Length; i++)
                {
                    var original = HarmonyLib.AccessTools.Method(vehicleType, vNames[i]);
                    if (original == null) continue;
                    harmony.Patch(original, postfix: new HarmonyLib.HarmonyMethod(
                        typeof(TestBridge).GetMethod(vHooks[i],
                            System.Reflection.BindingFlags.Static |
                            System.Reflection.BindingFlags.NonPublic)));
                }
                _agentProbeApplied = true;
                return new List<string> { "  agent+vehicle probe armed - drive, then call again" };
            }
            catch (Exception ex)
            {
                return new List<string> { "  probe failed: " + ex.Message };
            }
        }

        private static void Count_FixedUpdate() => FixedUpdateCalls++;
        private static void Count_UpdateSpeed() => UpdateSpeedCalls++;
        private static void Count_UpdateSteering() => UpdateSteeringCalls++;
        private static void Count_UpdateKinematic(float deltaTime) => UpdateKinematicCalls++;
        private static void Count_LateUpdate() => LateUpdateCalls++;
        internal static int VehUpdateThrottleCalls, VehApplyThrottleCalls;
        private static void Count_VehUpdateThrottle() => VehUpdateThrottleCalls++;
        private static void Count_VehApplyThrottle() => VehApplyThrottleCalls++;

        private static string _navResult = "no Navigate() issued yet";

        /// <summary>
        /// Let the game's own Navigate() try, aimed at a road node - the one target its
        /// pipeline should always be able to snap. Result arrives via callback; read it
        /// with a later drivestat.
        /// </summary>
        private static List<string> Nav(string fromText, string toText)
        {
            var output = new List<string>();
            List<BayEntry> bays = BayIndex.All();
            if (!int.TryParse(fromText, out int fromIndex) || fromIndex < 0 || fromIndex >= bays.Count ||
                !int.TryParse(toText, out int toIndex) || toIndex < 0 || toIndex >= bays.Count)
                return new List<string> { "  usage: test nav <fromBay> <toBay>" };

            LandVehicle van = DockTransitAccess.Occupant(bays[fromIndex].Dock);
            if (van == null) van = _probeVehicle;
            if (van == null) return new List<string> { "  no van in " + bays[fromIndex].Label };
            var agent = van.Agent;
            if (agent == null) return new List<string> { "  no agent" };

            // Aim at the road node nearest the destination bay, not the bay itself.
            Vector3 to = LotAnchor(bays[toIndex]);
            List<Vector3> route = RoadRoute.FindRoute(van.transform.position, to);
            Vector3 target = route != null && route.Count > 0 ? route[route.Count - 1] : to;

            try
            {
                if (!agent.enabled) agent.enabled = true;
                van.HandbrakeApplied = false;

                // A freshly purchased van may never have had its agent data initialized
                // the way a traffic spawner initializes its cars.
                try
                {
                    agent.InitializeVehicleData();
                    output.Add("  InitializeVehicleData() called");
                }
                catch (Exception ex)
                {
                    output.Add("  InitializeVehicleData threw: " + ex.Message);
                }
                try
                {
                    output.Add("  seekers: road=" + (agent.roadSeeker != null ? "present" : "NULL") +
                               "/" + (agent.roadSeeker != null && agent.roadSeeker.enabled) +
                               " mask=" + (agent.roadSeeker != null
                                   ? agent.roadSeeker.graphMask.value.ToString() : "?") +
                               "  general=" + (agent.generalSeeker != null ? "present" : "NULL") +
                               "/" + (agent.generalSeeker != null && agent.generalSeeker.enabled) +
                               " mask=" + (agent.generalSeeker != null
                                   ? agent.generalSeeker.graphMask.value.ToString() : "?"));
                }
                catch (Exception ex)
                {
                    output.Add("  seeker probe threw: " + ex.Message);
                }

                // Copy a working traffic car's seeker graph masks onto ours: a start
                // snapped into the wrong graph is exactly the "searched all reachable
                // nodes" flood the original sessions measured.
                try
                {
                    var vehicles2 = UnityEngine.Object.FindObjectsOfType<LandVehicle>();
                    for (int i = 0; i < vehicles2.Length; i++)
                    {
                        var candidate = vehicles2[i];
                        if (candidate == null || candidate == van) continue;
                        try
                        {
                            if (candidate.IsPlayerOwned) continue;
                            var otherAgent = candidate.Agent;
                            if (otherAgent == null || otherAgent.roadSeeker == null ||
                                otherAgent.generalSeeker == null) continue;
                            output.Add("  traffic masks: road=" +
                                       otherAgent.roadSeeker.graphMask.value +
                                       " general=" + otherAgent.generalSeeker.graphMask.value);
                            if (agent.roadSeeker != null)
                                agent.roadSeeker.graphMask = otherAgent.roadSeeker.graphMask;
                            if (agent.generalSeeker != null)
                                agent.generalSeeker.graphMask = otherAgent.generalSeeker.graphMask;
                            output.Add("  copied traffic seeker masks onto the van");
                            break;
                        }
                        catch { }
                    }
                }
                catch (Exception ex)
                {
                    output.Add("  mask copy threw: " + ex.Message);
                }

                var settings = new Il2CppScheduleOne.Vehicles.AI.NavigationSettings
                {
                    endAtRoad = false,
                    ensureProximityToGraph = true,
                    teleportToGraphIfCalculationFails = true,
                };
                _navResult = "calculating...";
                _probeVehicle = van;
                _probeRouteEnd = target;
                var callback = DelegateSupport.ConvertDelegate<
                    Il2CppScheduleOne.Vehicles.AI.VehicleAgent.NavigationCallback>(
                    (Action<Il2CppScheduleOne.Vehicles.AI.VehicleAgent.ENavigationResult>)(r =>
                    {
                        _navResult = r.ToString();
                        DriversMod.Log("Navigate() callback: " + r);
                    }));
                agent.Navigate(target, settings, callback);
                output.Add("  Navigate() issued toward " + target.ToString("0") +
                           " - result via 'test drivestat'");
            }
            catch (Exception ex)
            {
                output.Add("  Navigate threw: " + ex.Message);
            }
            return output;
        }

        private static List<string> DriveStat()
        {
            if (_probeVehicle == null) return new List<string> { "  no probe drive running" };
            var output = new List<string>();
            try
            {
                var agent = _probeVehicle.Agent;
                Vector3 position = _probeVehicle.transform.position;
                output.Add("  pos=" + position.ToString("0") +
                           "  toEnd=" + (int)Vector3.Distance(position, _probeRouteEnd) + " m" +
                           "  AutoDriving=" + (agent != null && agent.AutoDriving) +
                           "  speed=" + _probeVehicle.Speed_Kmh.ToString("0") + " km/h" +
                           "  stuck=" + (agent != null && agent.GetIsStuck()));
                output.Add("  navResult=" + _navResult +
                           "  activeInHierarchy=" + (agent != null && agent.gameObject.activeInHierarchy));
                if (agent != null)
                {
                    int pathPoints = -1;
                    try
                    {
                        pathPoints = agent.path != null && agent.path.vectorPath != null
                            ? agent.path.vectorPath.Count : -1;
                    }
                    catch { }
                    output.Add("  agent: enabled=" + agent.enabled +
                               " kinematic=" + agent.KinematicMode +
                               " targetSpeed=" + agent.targetSpeed.ToString("0.0") +
                               " steer=" + agent.targetSteerAngle_Normalized.ToString("0.00") +
                               " pathPts=" + pathPoints +
                               " navSettings=" + (agent.currentNavigationSettings != null));
                    var flags = agent.Flags;
                    if (flags != null)
                        output.Add("  flags: overrideSpeed=" + flags.OverrideSpeed + "/" +
                                   flags.OverriddenSpeed.ToString("0") +
                                   " limitMult=" + flags.SpeedLimitMultiplier.ToString("0.0") +
                                   " useRoads=" + flags.UseRoads +
                                   " obstacle=" + flags.ObstacleMode +
                                   " unmarked=" + Il2CppScheduleOne.Vehicles.AI.VehicleAgent
                                       .UnmarkedSpeed.ToString("0"));
                }
                output.Add("  vehicle: physSim=" + _probeVehicle.IsPhysicallySimulated +
                           " throttle=" + _probeVehicle.currentThrottle.ToString("0.00") +
                           " brakes=" + _probeVehicle.BrakesApplied +
                           " handbrake=" + _probeVehicle.HandbrakeApplied +
                           " occupied=" + _probeVehicle.IsOccupied);
                output.Add("  overrides: throttle=" + _probeVehicle.throttleOverride.ToString("0.00") +
                           " steer=" + _probeVehicle.steerOverride.ToString("0.00") +
                           " handbrakeOvr=" + _probeVehicle.handbrakeOverride +
                           " throttlePID=" + (agent != null && agent.throttlePID != null) +
                           " steerPID=" + (agent != null && agent.steerPID != null));
                try
                {
                    var rb = _probeVehicle.Rb;
                    if (rb != null)
                        output.Add("  rigidbody: isKinematic=" + rb.isKinematic +
                                   " sleeping=" + rb.IsSleeping() +
                                   " velocity=" + rb.velocity.magnitude.ToString("0.0"));
                }
                catch { }
            }
            catch (Exception ex)
            {
                output.Add("  drivestat threw: " + ex.Message);
            }
            return output;
        }

        // ------------------------------------------------------------------ follow

        private static bool _follow;
        private static float _nextFollowAt;
        private static float _followResolveAt;
        private static LandVehicle _followVehicle;
        private static Il2CppScheduleOne.PlayerScripts.PlayerMovement _followMovement;

        /// <summary>Keep the local player teleported just behind the driving van so the
        /// whole route runs under player-proximity physics - the observed case.</summary>
        private static void FollowTick()
        {
            if (!_follow) return;
            float now = Time.realtimeSinceStartup;
            if (now < _nextFollowAt) return;
            _nextFollowAt = now + 0.5f;
            try
            {
                if (now > _followResolveAt)
                {
                    _followResolveAt = now + 2f;
                    LandVehicle driving = null;
                    LandVehicle firstOwned = null;
                    foreach (var vehicle in UnityEngine.Object.FindObjectsOfType<LandVehicle>())
                    {
                        if (vehicle == null || !vehicle.IsPlayerOwned) continue;
                        if (firstOwned == null) firstOwned = vehicle;
                        try
                        {
                            var a = vehicle.Agent;
                            if (a != null && a.AutoDriving) { driving = vehicle; break; }
                            var rb = vehicle.Rb;
                            if (driving == null && rb != null && rb.isKinematic &&
                                !vehicle.IsPhysicallySimulated)
                                driving = vehicle;   // mod glide leg
                        }
                        catch { }
                    }
                    _followVehicle = driving != null ? driving : firstOwned;
                    if (_followMovement == null)
                        _followMovement = UnityEngine.Object.FindObjectOfType<
                            Il2CppScheduleOne.PlayerScripts.PlayerMovement>();
                }

                var v = _followVehicle;
                if (v == null || _followMovement == null) return;
                Vector3 target = v.transform.position -
                                 v.transform.forward * 10f + Vector3.up * 1.5f;
                _followMovement.Teleport(target, false);
            }
            catch
            {
                // test harness only - never let it take the frame down
            }
        }

        private static List<string> Follow(string arg)
        {
            if (string.Equals(arg, "on", StringComparison.OrdinalIgnoreCase)) _follow = true;
            else if (string.Equals(arg, "off", StringComparison.OrdinalIgnoreCase))
            {
                _follow = false;
                _followVehicle = null;
            }
            return new List<string>
            {
                "  follow=" + _follow +
                "  vehicle=" + (_followVehicle != null ? _followVehicle.VehicleName : "<none>"),
            };
        }

        /// <summary>Dump the native agent's path geometry for whichever owned van is
        /// agent-driving right now - shows where the game's A* actually routes it.</summary>
        private static List<string> AgentPath()
        {
            var output = new List<string>();
            try
            {
                LandVehicle target = null;
                var vehicles = UnityEngine.Object.FindObjectsOfType<LandVehicle>();
                if (vehicles != null)
                {
                    foreach (var vehicle in vehicles)
                    {
                        if (vehicle == null || !vehicle.IsPlayerOwned) continue;
                        try
                        {
                            var a = vehicle.Agent;
                            if (a != null && a.AutoDriving) { target = vehicle; break; }
                            if (target == null && a != null && a.path != null) target = vehicle;
                        }
                        catch { }
                    }
                }
                if (target == null)
                    return new List<string> { "  no owned vehicle with an agent path" };

                var agent = target.Agent;
                var path = agent != null ? agent.path : null;
                var points = path != null ? path.vectorPath : null;
                Vector3 position = target.transform.position;
                output.Add("  " + (target.VehicleName ?? "?") +
                           "  pos=" + position.ToString("0") +
                           "  auto=" + (agent != null && agent.AutoDriving) +
                           "  pts=" + (points != null ? points.Count : -1));
                if (points == null || points.Count == 0) return output;

                // Nearest path point = where the agent thinks it is on its own path.
                int nearest = 0;
                float bestSqr = float.MaxValue;
                for (int i = 0; i < points.Count; i++)
                {
                    float d = (points[i] - position).sqrMagnitude;
                    if (d < bestSqr) { bestSqr = d; nearest = i; }
                }
                output.Add("  nearest path index=" + nearest +
                           " at " + points[nearest].ToString("0") +
                           " (" + Mathf.Sqrt(bestSqr).ToString("0.0") + " m away)");

                // Full geometry, thinned to keep the dump readable.
                int step = Mathf.Max(1, points.Count / 60);
                for (int i = 0; i < points.Count; i += step)
                {
                    string mark = Mathf.Abs(i - nearest) < step ? "  <-- here" : "";
                    output.Add("  [" + i + "] " + points[i].ToString("0.0") + mark);
                }
                if ((points.Count - 1) % step != 0)
                    output.Add("  [" + (points.Count - 1) + "] " +
                               points[points.Count - 1].ToString("0.0"));
            }
            catch (Exception ex)
            {
                output.Add("  agentpath threw: " + ex.Message);
            }
            return output;
        }

        /// <summary>Colliders around a world point - what a van might be braking for.</summary>
        private static List<string> WhatsHere(string xText, string yText, string zText)
        {
            // Invariant, like every other parser here - '.' decimals must work on
            // comma-decimal locales.
            var style = System.Globalization.NumberStyles.Float;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (!float.TryParse(xText, style, inv, out float x) ||
                !float.TryParse(yText, style, inv, out float y) ||
                !float.TryParse(zText, style, inv, out float z))
                return new List<string> { "  usage: test whatshere <x> <y> <z>" };

            var output = new List<string>();
            try
            {
                var hits = UnityEngine.Physics.OverlapSphere(new Vector3(x, y, z), 8f);
                if (hits == null || hits.Length == 0)
                    return new List<string> { "  nothing within 8 m" };

                var seen = new HashSet<string>();
                for (int i = 0; i < hits.Length && output.Count < 30; i++)
                {
                    var hit = hits[i];
                    if (hit == null) continue;
                    string path;
                    try
                    {
                        Transform t = hit.transform;
                        path = t.name;
                        if (t.parent != null) path = t.parent.name + "/" + path;
                        if (t.parent != null && t.parent.parent != null)
                            path = t.parent.parent.name + "/" + path;
                        path += "  layer=" + hit.gameObject.layer +
                                "  trigger=" + hit.isTrigger +
                                "  at=" + t.position.ToString("0");
                    }
                    catch { path = "<unreadable>"; }
                    if (seen.Add(path)) output.Add("  " + path);
                }
            }
            catch (Exception ex)
            {
                output.Add("  whatshere threw: " + ex.Message);
            }
            return output;
        }

        /// <summary>Every quest the game knows, with entry states - ours included.</summary>
        private static List<string> Quests()
        {
            var output = new List<string>();
            try
            {
                var quests = Il2CppScheduleOne.Quests.Quest.Quests;
                if (quests == null) return new List<string> { "  no quest list" };
                for (int i = 0; i < quests.Count; i++)
                {
                    var quest = quests[i];
                    if (quest == null) continue;
                    string line;
                    try
                    {
                        line = "  " + i + ": '" + quest.GetQuestTitle() + "' state=" + quest.State +
                               " tracked=" + quest.IsTracked + " guid=" + quest.GUID;
                    }
                    catch { line = "  " + i + ": <unreadable>"; }
                    output.Add(line);

                    try
                    {
                        var entries = quest.Entries;
                        if (entries != null)
                        {
                            for (int e = 0; e < entries.Count; e++)
                            {
                                var entry = entries[e];
                                if (entry == null) continue;
                                output.Add("      entry " + e + ": '" + entry.Title +
                                           "' state=" + entry.State);
                            }
                        }
                    }
                    catch { output.Add("      <entries unreadable>"); }
                }
                output.Add("  " + DriverIntroQuest.Describe(Roster.Current));
            }
            catch (Exception ex)
            {
                output.Add("  quests threw: " + ex.Message);
            }
            return output;
        }

        /// <summary>Intro quest control: 'test introquest' status, 'reset' to replay it,
        /// 'deliver' to fake the delivered signal.</summary>
        private static List<string> IntroQuest(string verb)
        {
            var roster = Roster.Current;
            if (roster == null) return new List<string> { "  no roster" };
            switch ((verb ?? "").ToLowerInvariant())
            {
                case "reset":
                    roster.IntroStep = 0;
                    roster.IntroDone = false;
                    Roster.MarkDirty();
                    Roster.Save();
                    return new List<string> { "  intro quest progress reset (rebuilds on the " +
                                              "next scene load; use test load to see it fresh)" };
                case "deliver":
                    DriverIntroQuest.NotifyDelivered();
                    return new List<string> { "  delivered signal sent" };
                default:
                    return new List<string> { "  " + DriverIntroQuest.Describe(roster) };
            }
        }

        /// <summary>End a probe drive so the next test's teleport-park is uncontested.</summary>
        private static List<string> DriveStop()
        {
            if (_probeVehicle == null) return new List<string> { "  no probe drive to stop" };
            try
            {
                DriveEngine.EndProbeDrive();
                _probeVehicle = null;
                return new List<string> { "  probe drive stopped" };
            }
            catch (Exception ex)
            {
                return new List<string> { "  drivestop threw: " + ex.Message };
            }
        }

        /// <summary>Where routing aims for a bay: its lot entry, like the engine.</summary>
        private static Vector3 LotAnchor(BayEntry bay)
        {
            try
            {
                ParkingLot lot = bay.Dock.Parking;
                if (lot != null && lot.EntryPoint != null) return lot.EntryPoint.position;
                return bay.Dock.transform.position;
            }
            catch
            {
                return Vector3.zero;
            }
        }

        private static ItemInstance AnyItemInWorld()
        {
            var storages = UnityEngine.Object.FindObjectsOfType<StorageEntity>();
            if (storages == null) return null;

            for (int i = 0; i < storages.Length; i++)
            {
                StorageEntity s = storages[i];
                if (s == null) continue;
                try
                {
                    var slots = s.ItemSlots;
                    if (slots == null) continue;
                    for (int j = 0; j < slots.Count; j++)
                    {
                        ItemSlot slot = slots[j];
                        if (slot != null && slot.ItemInstance != null && slot.Quantity > 0)
                            return slot.ItemInstance;
                    }
                }
                catch
                {
                    // skip
                }
            }
            return null;
        }

        private static int CargoIn(LandVehicle van)
        {
            try
            {
                var slots = van.Storage != null ? van.Storage.ItemSlots : null;
                if (slots == null) return 0;
                int total = 0;
                for (int i = 0; i < slots.Count; i++)
                {
                    if (slots[i] != null && slots[i].ItemInstance != null) total += slots[i].Quantity;
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        private static string SafeId(ItemInstance item)
        {
            try { return item.ID ?? "item"; }
            catch { return "item"; }
        }
    }
}

