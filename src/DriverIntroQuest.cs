using System;
using UnityEngine;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Il2CppScheduleOne.Quests;
using Il2CppScheduleOne.Persistence.Datas;

namespace Drivers
{
    /// <summary>
    /// The five-step introductory quest: hire a driver, give them a van, set up a run,
    /// settle them in, watch the first load arrive. It lives in the game's own journal -
    /// <see cref="Quest"/> is a plain MonoBehaviour with runtime initialization (the
    /// game builds its delivery contracts the same way), so the mod can own one safely.
    ///
    /// Progress is measured from the world every tick rather than event-hooked: each step
    /// asks "is this true of any driver right now?", steps only ever advance, and the
    /// step counter is persisted in the roster file. A reload rebuilds the quest object
    /// from that counter, so the journal survives restarts without touching the game's
    /// quest save data.
    /// </summary>
    internal static class DriverIntroQuest
    {
        private const string QuestGuid = "a3f6d0c4-0d2b-4c7e-9b71-2f8f5d3adcd1";
        private const string Title = "The Driver";
        private const string Description =
            "Word is Manny knows someone who will drive a van between your properties " +
            "for a wage. Handlers load it, the driver runs it across town, handlers " +
            "empty it - product moves while you do something better with your day.";

        private static readonly string[] Steps =
        {
            "Hire a Driver from Manny",
            "Assign them one of your vehicles (clipboard, Vehicle row)",
            "Set a run: collect bay and delivery bay",
            "Settle them in: locker assigned, wage paid",
            "Start the run and get a load delivered",
        };

        private static Quest _quest;
        private static int _createAttempts;
        private static float _nextAttemptAt;
        private static bool _deliveredThisSession;
        private static float _nextCheckAt;

        internal static void ResetSceneState()
        {
            _quest = null;
            _createAttempts = 0;
            _nextAttemptAt = 0f;
            _deliveredThisSession = false;
            _nextCheckAt = 0f;
        }

        /// <summary>
        /// One guard patch. NOTE: an earlier build also patched <c>Quest.ShouldSave</c>
        /// to keep the mod's quest out of the game's quest save - that method is called
        /// FROM NATIVE during boot and the detour crashed the process before the menu
        /// (same family as the hot-getter rule). The quest therefore does get one
        /// benign entry in Quests.json mirroring its live state; the game skips
        /// unmatched entries on load (verified with three of them present).
        /// </summary>
        internal static void Apply(HarmonyLib.Harmony harmony)
        {
            try
            {
                // A quest entry with no location cannot build its compass waypoint -
                // the game's method dereferences PoILocation unguarded. Ours never
                // have locations; stock entries are untouched.
                var original = HarmonyLib.AccessTools.Method(typeof(QuestEntry),
                    "CreateCompassElement");
                var prefix = typeof(DriverIntroQuest).GetMethod(nameof(Pre_CreateCompassElement),
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                if (original != null && prefix != null)
                    harmony.Patch(original, prefix: new HarmonyLib.HarmonyMethod(prefix));
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Compass guard not applied: " + ex.Message);
            }
        }

        private static bool Pre_CreateCompassElement(QuestEntry __instance)
        {
            try
            {
                var go = __instance != null ? __instance.gameObject : null;
                if (go != null && go.name.StartsWith("Drivers_", StringComparison.Ordinal))
                    return __instance.PoILocation != null;
            }
            catch { }
            return true;
        }

        /// <summary>Called by the engine when any non-taxi outbound leg parks at its
        /// destination - the moment "a load was delivered" becomes true.</summary>
        internal static void NotifyDelivered() => _deliveredThisSession = true;

        internal static void Tick(DriverRoster roster)
        {
            if (roster == null) return;
            if (Prefs.IntroQuest == null || !Prefs.IntroQuest.Value) return;
            if (roster.IntroDone) return;

            float now = UnityEngine.Time.time;
            if (now < _nextCheckAt) return;
            _nextCheckAt = now + 1f;

            int step = Mathf.Clamp(roster.IntroStep, 0, Steps.Length);

            // Steps advance strictly in order and never regress - firing the driver after
            // hiring one does not un-tick the journal, exactly like the game's own
            // employee quests.
            int advanced = step;
            while (advanced < Steps.Length && StepSatisfied(advanced, roster)) advanced++;

            // The journal is presentation; the step counter is truth. Progress persists
            // even when the quest object cannot be built (a game update breaking the
            // recipe must not freeze step tracking, only its display).
            bool journalUp = _quest != null || EnsureQuest(step);

            if (advanced != step)
            {
                if (journalUp)
                {
                    for (int i = step; i < advanced; i++) SetEntryState(i, EQuestState.Completed);
                    if (advanced < Steps.Length) SetEntryState(advanced, EQuestState.Active);
                }

                roster.IntroStep = advanced;
                Roster.MarkDirty();
                Roster.Save();
            }

            if (advanced >= Steps.Length)
            {
                if (journalUp) CompleteQuest();
                else DriversMod.Log("Intro quest complete - your first load has been delivered.");
                roster.IntroDone = true;
                Roster.MarkDirty();
                Roster.Save();
            }
        }

        private static bool StepSatisfied(int step, DriverRoster roster)
        {
            try
            {
                switch (step)
                {
                    case 0:
                        return roster.Drivers != null && roster.Drivers.Count > 0;

                    case 1:
                        foreach (DriverRecord d in roster.Drivers)
                            if (d != null && !string.IsNullOrEmpty(d.VehicleGuid)) return true;
                        return false;

                    case 2:
                        foreach (DriverRecord d in roster.Drivers)
                        {
                            if (d == null || d.Runs == null) continue;
                            foreach (DriverRun run in d.Runs)
                                if (run != null && run.IsComplete) return true;
                        }
                        return false;

                    case 3:
                        foreach (DriverRecord d in roster.Drivers)
                        {
                            var employee = Roster.ResolveEmployee(d.EmployeeGuid);
                            try { if (employee != null && employee.CanWork()) return true; }
                            catch { }
                        }
                        return false;

                    case 4:
                        return _deliveredThisSession;

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Intro quest step check failed: " + ex.Message);
                return false;
            }
        }

        // ------------------------------------------------------------------ quest object

        /// <summary>
        /// Build the journal quest to match the persisted step. Runs at most every few
        /// seconds and gives up for the session after repeated failures - the quest is
        /// presentation, and a game update that breaks it must not break the mod.
        ///
        /// Two live-measured rules: <c>InitializeQuest</c> creates the QuestEntry
        /// children itself from the data array (hand-made entries came out doubled),
        /// and a runtime-added Quest component is missing the serialized UI prefab
        /// references every stock quest carries - copied here from a donor quest, or
        /// activation throws "The Object you want to instantiate is null".
        /// </summary>
        private static bool EnsureQuest(int step)
        {
            float now = UnityEngine.Time.time;
            if (now < _nextAttemptAt || _createAttempts >= 3) return false;
            _nextAttemptAt = now + 5f;
            _createAttempts++;

            GameObject go = null;
            string stage = "create";
            try
            {
                go = new GameObject("Drivers_IntroQuest");
                go.SetActive(false);

                try
                {
                    var manager = Il2CppScheduleOne.DevUtilities.
                        NetworkSingleton<QuestManager>.Instance;
                    var container = manager != null ? manager.QuestContainer : null;
                    if (container != null) go.transform.SetParent(container, false);
                }
                catch { }

                stage = "component";
                Quest quest = go.AddComponent<Quest>();
                quest.autoInitialize = false;
                quest.title = Title;
                quest.StaticGUID = QuestGuid;
                quest.TrackOnBegin = true;
                quest.AutoCompleteOnAllEntriesComplete = false;
                quest.AutoStartFirstEntry = false;
                quest.PlayQuestCompleteSound = true;
                quest.CompletionXP = 0;
                quest.ShouldSendExpiryReminder = false;
                quest.ShouldSendExpiredNotification = false;

                // A runtime-added component has null in every serialized UnityEvent
                // field (the scene deserializer normally builds them) - the game
                // invokes these unguarded, which was this quest's original NRE.
                stage = "events";
                quest.onQuestBegin = new UnityEngine.Events.UnityEvent();
                quest.onQuestEnd = new UnityEngine.Events.UnityEvent<EQuestState>();
                quest.onActiveState = new UnityEngine.Events.UnityEvent();
                quest.onComplete = new UnityEngine.Events.UnityEvent();
                quest.onInitialComplete = new UnityEngine.Events.UnityEvent();
                quest.onTrackChange = new UnityEngine.Events.UnityEvent<bool>();

                stage = "donor";
                CopyDonorCosmetics(quest);

                stage = "activate";
                go.SetActive(true);

                // Entries are hand-built BEFORE InitializeQuest and the data array left
                // empty: handing InitializeQuest entry data makes it grow its own set
                // (measured: five handed + five data-grown = every step doubled).
                stage = "entries";
                if (quest.Entries == null)
                    quest.Entries =
                        new Il2CppSystem.Collections.Generic.List<QuestEntry>();
                for (int i = 0; i < Steps.Length; i++)
                {
                    var entryGo = new GameObject("Drivers_IntroQuest_Entry" + i);
                    entryGo.transform.SetParent(go.transform, false);
                    QuestEntry entry = entryGo.AddComponent<QuestEntry>();
                    entry.PoILocation = null;
                    entry.AutoCreatePoI = false;
                    entry.AutoUpdatePoILocation = false;
                    entry.AutoComplete = false;
                    entry.CompleteParentQuest = false;
                    entry.SetEntryTitle(Steps[i]);
                    quest.Entries.Add(entry);
                }

                stage = "initialize";
                quest.InitializeQuest(Title, Description,
                    new Il2CppReferenceArray<QuestEntryData>(0L), QuestGuid);

                // A fresh quest begins with the "quest started" fanfare; a rebuilt one
                // (mid-progress after a reload) resumes quietly.
                stage = "begin";
                if (step <= 0)
                {
                    quest.Begin(false);
                }
                else
                {
                    quest.SetQuestState(EQuestState.Active, false);
                    quest.SetIsTracked(true);
                }

                stage = "entry states";
                for (int i = 0; i < Steps.Length; i++)
                {
                    quest.SetQuestEntryState(i,
                        i < step ? EQuestState.Completed
                            : i == step ? EQuestState.Active
                            : EQuestState.Inactive,
                        false);
                }

                _quest = quest;
                DriversMod.Verbose("Intro quest ready at step " + step + ".");
                return true;
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Could not build the intro quest (attempt " + _createAttempts +
                                " of 3, failed while '" + stage + "'): " + ex.Message);
                // Leave the husk parked inactive rather than Destroy it: the Quests
                // registry may already hold it, and the game iterating a destroyed
                // wrapper is a worse outcome than an invisible inactive object.
                try { if (go != null) go.SetActive(false); } catch { }
                return false;
            }
        }

        /// <summary>
        /// A runtime-built quest has none of the serialized UI references the stock
        /// quests carry (journal row prefab, HUD icon, PoI prefab). Borrow them from a
        /// donor - preferring a quest that has never activated, whose journalEntry
        /// field still points at the pristine prefab rather than a live instance.
        /// </summary>
        private static void CopyDonorCosmetics(Quest target)
        {
            Quest donor = null;
            try
            {
                var quests = Quest.Quests;
                if (quests != null)
                {
                    for (int pass = 0; pass < 2 && donor == null; pass++)
                    {
                        for (int i = 0; i < quests.Count; i++)
                        {
                            Quest candidate = quests[i];
                            if (candidate == null) continue;
                            try
                            {
                                if (candidate.gameObject != null &&
                                    candidate.gameObject.name.StartsWith("Drivers_",
                                        StringComparison.Ordinal)) continue;
                                if (candidate.journalEntry == null) continue;
                                if (pass == 0 && candidate.State != EQuestState.Inactive) continue;
                                donor = candidate;
                                break;
                            }
                            catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("No donor quest found: " + ex.Message);
            }
            if (donor == null) return;

            try { target.journalEntry = donor.journalEntry; } catch { }
            try { target.entryTitleRect = donor.entryTitleRect; } catch { }
            try { target.trackedRect = donor.trackedRect; } catch { }
            try { target.entryTimeLabel = donor.entryTimeLabel; } catch { }
            try { target.criticalTimeBackground = donor.criticalTimeBackground; } catch { }
            try { target.detailPanel = donor.detailPanel; } catch { }
            try { target.IconPrefab = donor.IconPrefab; } catch { }
            try { target.PoIPrefab = donor.PoIPrefab; } catch { }
            DriversMod.Verbose("Borrowed quest UI prefabs from '" + SafeTitle(donor) + "'.");
        }

        private static string SafeTitle(Quest quest)
        {
            try { return quest.GetQuestTitle(); }
            catch { return "a quest"; }
        }

        private static void SetEntryState(int index, EQuestState state)
        {
            try
            {
                if (_quest != null) _quest.SetQuestEntryState(index, state, false);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Intro quest entry update failed: " + ex.Message);
            }
        }

        private static void CompleteQuest()
        {
            try
            {
                if (_quest != null) _quest.Complete(false);
                DriversMod.Log("Intro quest complete - your first load has been delivered.");
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Intro quest completion failed: " + ex.Message);
            }
        }

        /// <summary>One line for `driver list` / probes.</summary>
        internal static string Describe(DriverRoster roster)
        {
            if (roster == null) return "intro quest: no roster";
            if (roster.IntroDone) return "intro quest: done";
            if (Prefs.IntroQuest == null || !Prefs.IntroQuest.Value) return "intro quest: off";
            int step = Mathf.Clamp(roster.IntroStep, 0, Steps.Length);
            return "intro quest: step " + step + "/" + Steps.Length +
                   (_quest != null ? " (journal up)" : " (journal not built)");
        }
    }
}
