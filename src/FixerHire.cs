using System;
using System.Reflection;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppScheduleOne.Dialogue;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.Property;

namespace Drivers
{
    /// <summary>
    /// Makes "Driver" a profession you hire from Manny like any other, instead of a console
    /// promotion.
    ///
    /// The Fixer's hire conversation lives in a DialogueContainer asset named "Fixer": an
    /// ENTRY node with one choice per profession (labels Cleaner / Botanist / Packager /
    /// Chemist), each linked to SELECT_LOCATION, then FINALIZE and a CONFIRM choice. This
    /// class appends a fifth choice to that asset at runtime - editing the loaded
    /// ScriptableObject is ordinary interop, where patching ModifyChoiceList (whose signature
    /// carries a byref IL2CPP generic list) would be exactly the patch shape that crashed the
    /// game once before.
    ///
    /// Underneath, a driver hire IS a Handler hire: choosing Driver sets a pending flag and
    /// the choice label is rewritten to "Packager" before the game sees it, so property
    /// selection, bed checks, the signing fee and the spawn all run the stock path. When
    /// EmployeeManager creates the employee, the pending flag promotes them into the driver
    /// roster. A new IL2CPP employee type is deliberately not injected - Employee is a FishNet
    /// NetworkBehaviour, and a runtime-injected subclass has none of the compile-time codegen
    /// (SyncVars, RPCs) the game expects.
    /// </summary>
    internal static class FixerHire
    {
        internal const string ChoiceLabel = "Drivers_Driver";
        private const string HandlerLabel = "Packager";

        /// <summary>Driver was chosen in the current conversation; consumed by Confirm.</summary>
        private static bool _driverSelected;

        /// <summary>Confirm ran with Driver selected; consumed by the next employee spawn.</summary>
        private static bool _promoteNextHire;
        private static float _promoteArmedAt;

        /// <summary>A pending promotion older than this is stale - the spawn never happened.</summary>
        private const float PromoteWindowSeconds = 60f;

        private static bool _choiceInjected;
        private static float _nextInjectAttempt;

        internal static void ResetSceneState()
        {
            _driverSelected = false;
            _promoteNextHire = false;
            _choiceInjected = false;
            _nextInjectAttempt = 0f;
            _pendingGuid = null;
        }

        // ------------------------------------------------------------------ patches

        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            int applied = 0;
            applied += Patch(harmony, typeof(DialogueController_Fixer), "ChoiceCallback",
                new[] { typeof(string) }, prefix: nameof(Pre_ChoiceCallback));
            applied += Patch(harmony, typeof(DialogueController_Fixer), "CheckChoice",
                new[] { typeof(string), typeof(string).MakeByRefType() },
                prefix: nameof(Pre_CheckChoice));
            applied += Patch(harmony, typeof(DialogueController_Fixer), "Confirm",
                Type.EmptyTypes, prefix: nameof(Pre_Confirm));

            // The spawn itself. CreateEmployee_Server exists and returns the Employee, but
            // the fixer's confirm was observed (cash charged, employee spawned) without it
            // ever being entered - the live path is the FishNet server-logic method. Both are
            // hooked; whichever fires first consumes the pending flag.
            applied += Patch(harmony, typeof(EmployeeManager), "CreateEmployee_Server",
                null, postfix: nameof(Post_CreateEmployee));
            applied += Patch(harmony, typeof(EmployeeManager),
                "RpcLogic___CreateEmployee_311954683", null, postfix: nameof(Post_CreateEmployeeRpc));

            if (applied < 5)
                DriversMod.Warn("Fixer hire: only " + applied + " of 5 patches applied - " +
                                "hiring a driver from the fixer may not work.");
            else
                DriversMod.Log("Fixer hire ready: Manny can offer drivers.");
        }

        private static int Patch(HarmonyLib.Harmony harmony, Type target, string method,
                                 Type[] args, string prefix = null, string postfix = null)
        {
            try
            {
                MethodInfo original = args == null
                    ? AccessTools.Method(target, method)
                    : AccessTools.Method(target, method, args);
                if (original == null)
                {
                    DriversMod.Warn("Could not find " + target.Name + "." + method + ".");
                    return 0;
                }

                MethodInfo pre = prefix != null
                    ? typeof(FixerHire).GetMethod(prefix, BindingFlags.Static | BindingFlags.NonPublic)
                    : null;
                MethodInfo post = postfix != null
                    ? typeof(FixerHire).GetMethod(postfix, BindingFlags.Static | BindingFlags.NonPublic)
                    : null;
                harmony.Patch(original,
                    prefix: pre != null ? new HarmonyMethod(pre) : null,
                    postfix: post != null ? new HarmonyMethod(post) : null);
                return 1;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Patching " + target.Name + "." + method + " failed: " + ex.Message);
                return 0;
            }
        }

        /// <summary>
        /// Route our choice through the stock Handler path, and notice when the player picks
        /// an ordinary profession instead so a driver choice from earlier in the conversation
        /// does not linger.
        /// </summary>
        private static void Pre_ChoiceCallback(ref string choiceLabel)
        {
            if (string.Equals(choiceLabel, ChoiceLabel, StringComparison.Ordinal))
            {
                _driverSelected = true;
                choiceLabel = HandlerLabel;
                DriversMod.Verbose("Fixer: driver selected - continuing as a Handler hire.");
                return;
            }

            if (choiceLabel == "Cleaner" || choiceLabel == "Botanist" ||
                choiceLabel == "Packager" || choiceLabel == "Chemist")
                _driverSelected = false;
        }

        /// <summary>Let whatever gating applies to a Handler hire apply to ours too.</summary>
        private static void Pre_CheckChoice(ref string choiceLabel)
        {
            if (string.Equals(choiceLabel, ChoiceLabel, StringComparison.Ordinal))
                choiceLabel = HandlerLabel;
        }

        private static void Pre_Confirm()
        {
            if (!_driverSelected) return;
            _driverSelected = false;
            _promoteNextHire = true;
            _promoteArmedAt = UnityEngine.Time.realtimeSinceStartup;
            DriversMod.Verbose("Fixer: confirm with driver selected - watching for the spawn.");
        }

        private static bool PromoteWindowOpen()
        {
            if (!_promoteNextHire) return false;
            if (UnityEngine.Time.realtimeSinceStartup - _promoteArmedAt <= PromoteWindowSeconds)
                return true;
            // The confirm this flag belonged to never produced an employee; whatever spawns
            // now is something else (another player's hire, a load).
            _promoteNextHire = false;
            return false;
        }

        private static void Post_CreateEmployee(EEmployeeType type, string firstName,
                                                string lastName, Employee __result)
        {
            if (!PromoteWindowOpen() || type != EEmployeeType.Handler || __result == null) return;
            _promoteNextHire = false;
            PromoteSpawned(__result, (firstName + " " + lastName).Trim());
        }

        private static void Post_CreateEmployeeRpc(EEmployeeType type, string firstName,
                                                   string lastName, string guid)
        {
            if (!PromoteWindowOpen() || type != EEmployeeType.Handler) return;
            _promoteNextHire = false;

            Employee spawned = Roster.ResolveEmployee(guid, forceRefresh: true);
            if (spawned != null)
            {
                PromoteSpawned(spawned, (firstName + " " + lastName).Trim());
                return;
            }

            // Not findable in the same frame it was instantiated - finish from the tick.
            _pendingGuid = guid;
            _pendingName = (firstName + " " + lastName).Trim();
            _pendingUntil = UnityEngine.Time.realtimeSinceStartup + PromoteWindowSeconds;
            DriversMod.Verbose("Fixer: new driver " + guid + " not resolvable yet; will retry.");
        }

        private static string _pendingGuid;
        private static string _pendingName;
        private static float _pendingUntil;

        /// <summary>Called from the mod tick: finish a promotion whose employee spawned late.</summary>
        internal static void TickPendingPromotion()
        {
            if (string.IsNullOrEmpty(_pendingGuid)) return;

            if (UnityEngine.Time.realtimeSinceStartup > _pendingUntil)
            {
                DriversMod.Warn("Hired a driver from the fixer, but their employee never " +
                                "appeared (guid " + _pendingGuid + ").");
                _pendingGuid = null;
                return;
            }

            Employee spawned = Roster.ResolveEmployee(_pendingGuid, forceRefresh: true);
            if (spawned == null) return;

            string name = _pendingName;
            _pendingGuid = null;
            PromoteSpawned(spawned, name);
        }

        private static void PromoteSpawned(Employee employee, string fallbackName)
        {
            try
            {
                DriverRecord record = Roster.Promote(employee, out string problem);
                if (record == null)
                {
                    DriversMod.Warn("Hired from the fixer, but could not mark them as a driver: " +
                                    (problem ?? "unknown"));
                    return;
                }
                if (string.IsNullOrEmpty(record.DisplayName) || record.DisplayName == "Driver")
                    record.DisplayName = string.IsNullOrEmpty(fallbackName) ? "Driver" : fallbackName;

                if (record.Runs.Count == 0)
                    record.Runs.Add(new DriverRun
                    {
                        DepartThreshold = Prefs.MaxItemsPerTrip.Value,
                        Enabled = false,
                    });
                Roster.MarkDirty();
                Roster.Save();

                if (Prefs.PatchDriverIdentity.Value) DriverIdentity.RestyleNow(employee);

                Feedback.Say(record.DisplayName + " hired as a driver. Set their bays with " +
                             "the clipboard, the driver panel, or 'driver' commands.");
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Promoting the fixer hire failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ choice injection

        /// <summary>
        /// Add the Driver line to the fixer's profession list. Idempotent, and a no-op until
        /// the container asset is loaded; call again after every scene change.
        /// </summary>
        internal static void EnsureChoiceInjected()
        {
            if (_choiceInjected) return;

            // Scanning every loaded DialogueContainer is not free; until the fixer's asset
            // shows up, look for it only every few seconds.
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now < _nextInjectAttempt) return;
            _nextInjectAttempt = now + 3f;

            try
            {
                DialogueContainer fixer = FindFixerContainer();
                if (fixer == null) return;   // asset not loaded yet - try again next tick

                DialogueNodeData entry = fixer.GetDialogueNodeByLabel("ENTRY");
                if (entry == null || entry.choices == null)
                {
                    DriversMod.Warn("Fixer dialogue has no ENTRY choices - cannot offer drivers.");
                    _choiceInjected = true;
                    return;
                }

                DialogueChoiceData handler = null;
                for (int i = 0; i < entry.choices.Length; i++)
                {
                    DialogueChoiceData c = entry.choices[i];
                    if (c == null) continue;
                    if (string.Equals(c.ChoiceLabel, ChoiceLabel, StringComparison.Ordinal))
                    {
                        _choiceInjected = true;   // an earlier pass already added it
                        return;
                    }
                    if (string.Equals(c.ChoiceLabel, HandlerLabel, StringComparison.Ordinal))
                        handler = c;
                }
                if (handler == null)
                {
                    DriversMod.Warn("Fixer dialogue has no Handler choice - cannot offer drivers.");
                    _choiceInjected = true;
                    return;
                }

                NodeLinkData handlerLink = fixer.GetLink(handler.Guid);
                if (handlerLink == null)
                {
                    DriversMod.Warn("Fixer dialogue's Handler choice has no link - cannot offer drivers.");
                    _choiceInjected = true;
                    return;
                }

                var choice = new DialogueChoiceData
                {
                    Guid = Guid.NewGuid().ToString(),
                    ChoiceText = "Driver (drives loaded vehicles between loading bays)",
                    ShowWorldspaceDialogue = handler.ShowWorldspaceDialogue,
                };
                choice.ChoiceLabel = ChoiceLabel;

                var expanded = new Il2CppReferenceArray<DialogueChoiceData>(entry.choices.Length + 1);
                for (int i = 0; i < entry.choices.Length; i++) expanded[i] = entry.choices[i];
                expanded[entry.choices.Length] = choice;
                entry.choices = expanded;

                fixer.NodeLinks.Add(new NodeLinkData
                {
                    BaseDialogueOrBranchNodeGuid = handlerLink.BaseDialogueOrBranchNodeGuid,
                    BaseChoiceOrOptionGUID = choice.Guid,
                    TargetNodeGuid = handlerLink.TargetNodeGuid,
                });

                _choiceInjected = true;
                DriversMod.Log("The fixer now offers drivers.");
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Could not add the driver hire option: " + ex.Message);
                _choiceInjected = true;   // do not retry a crash every tick
            }
        }

        /// <summary>
        /// The hire conversation's container, found by the shape that matters - an ENTRY node
        /// offering the four professions - rather than only by name, so a rename in a game
        /// update degrades to a warning instead of a wrong match.
        /// </summary>
        private static DialogueContainer FindFixerContainer()
        {
            var containers = UnityEngine.Resources.FindObjectsOfTypeAll<DialogueContainer>();
            if (containers == null) return null;

            for (int i = 0; i < containers.Length; i++)
            {
                DialogueContainer c = containers[i];
                if (c == null) continue;
                try
                {
                    if (!string.Equals(c.name, "Fixer", StringComparison.OrdinalIgnoreCase)) continue;
                    DialogueNodeData entry = c.GetDialogueNodeByLabel("ENTRY");
                    if (entry == null || entry.choices == null) continue;
                    for (int ch = 0; ch < entry.choices.Length; ch++)
                    {
                        DialogueChoiceData choice = entry.choices[ch];
                        if (choice != null &&
                            string.Equals(choice.ChoiceLabel, HandlerLabel, StringComparison.Ordinal))
                            return c;
                    }
                }
                catch
                {
                    // an unloadable asset is not the one we want
                }
            }
            return null;
        }
    }
}
