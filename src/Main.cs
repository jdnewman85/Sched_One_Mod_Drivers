using System;
using MelonLoader;
using Drivers;

[assembly: MelonInfo(typeof(DriversMod), "Drivers", "1.0.0", "jdnewman85")]
[assembly: MelonGame("TVGS", "Schedule I")]
[assembly: MelonColor(255, 235, 160, 60)]

namespace Drivers
{
    /// <summary>
    /// Schedule I employees can shuttle product between stations and shelves, but never into
    /// a loading dock - so there is no way to automate getting product off a property. This
    /// mod opens loading docks (and whatever vehicle is parked in one) up as ordinary transit
    /// endpoints, then adds a Driver employee who runs product between properties.
    ///
    /// The class is deliberately not called <c>Core</c>: <c>using Il2CppScheduleOne;</c> pulls
    /// in the nested <c>Il2CppScheduleOne.Core</c> namespace, which makes a bare <c>Core</c>
    /// ambiguous (CS0104) in the assembly-level attributes above.
    /// </summary>
    public class DriversMod : MelonMod
    {
        internal static DriversMod Instance { get; private set; }

        private const float TickIntervalSeconds = 0.5f;

        private bool _probeQueued;
        private float _probeAt;
        private bool _rosterLoaded;
        private float _readyAt;
        private float _nextTick;
        private float _autoLoadAt;
        private bool _autoLoadDone;

        public static void Log(string message) => Instance?.LoggerInstance.Msg(message);

        public static void Warn(string message) => Instance?.LoggerInstance.Warning(message);

        public static void Verbose(string message)
        {
            if (Prefs.VerboseLogging != null && Prefs.VerboseLogging.Value) Log(message);
        }

        public override void OnInitializeMelon()
        {
            Instance = this;
            Prefs.Initialize();

            if (!Prefs.Enabled.Value)
            {
                LoggerInstance.Msg("Disabled via preferences - no patches applied.");
                return;
            }

            DockTransitAccess.Apply(HarmonyInstance);
            if (Prefs.PatchBehaviourGuard.Value) DriverBehaviourGuard.Apply(HarmonyInstance);
            if (Prefs.PatchConsole.Value) Commands.Apply(HarmonyInstance);
            if (Prefs.PatchFixerHire.Value) FixerHire.Apply(HarmonyInstance);
            if (Prefs.PatchDriverIdentity.Value) DriverIdentity.Apply(HarmonyInstance);
            if (Prefs.PatchClipboard.Value) DriverConfigPanel.Apply(HarmonyInstance);
            if (Prefs.PatchDriverIdentity.Value) DeliveryAppDrivers.Apply(HarmonyInstance);
            DriverIntroQuest.Apply(HarmonyInstance);

            LoggerInstance.Msg("Initialised. Patch groups: docks=" + Prefs.PatchDockPermissions.Value +
                               " guard=" + Prefs.PatchBehaviourGuard.Value +
                               " console=" + Prefs.PatchConsole.Value +
                               "; dock slot bridge=" + Prefs.BridgeDockSlots.Value);
        }

        public override void OnSceneWasInitialized(int buildIndex, string sceneName)
        {
            if (!Prefs.Enabled.Value) return;

            if (!string.Equals(sceneName, "Main", StringComparison.OrdinalIgnoreCase))
            {
                // Menu. Disarm the tick: left running here it resolves no employees, and
                // after the 120 s missing-grace it would drop every driver record and
                // save the emptied roster over the real one.
                if (_rosterLoaded) Roster.Save();   // flush anything still marked dirty
                _readyAt = 0f;
                _rosterLoaded = false;
                _probeQueued = false;
                Net.ResetSceneState();

                // An unattended probe run needs someone to press Continue.
                if (Prefs.AutoLoadLastSave.Value && !_autoLoadDone)
                    _autoLoadAt = UnityEngine.Time.realtimeSinceStartup + 6f;
                return;
            }

            DockTransitAccess.ResetSceneState();
            DriverController.ResetSceneState();
            DriveEngine.ResetSceneState();
            BayIndex.ResetSceneState();
            Roster.ResetSceneState();
            FixerHire.ResetSceneState();
            DriverPanel.ResetSceneState();
            DeliveryWatch.ResetSceneState();
            DriverBehaviourGuard.ResetSceneState();
            DriverIdentity.ResetSceneState();
            DriverConfigPanel.ResetSceneState();
            DeliveryAppDrivers.ResetSceneState();
            GameClock.ResetSceneState();
            RoadRoute.ResetSceneState();
            DriverMapMarker.ResetSceneState();
            Net.ResetSceneState();
            DriverIntroQuest.ResetSceneState();

            // The world is not fully spawned the instant the scene initialises; give the
            // property loaders a few seconds to place docks, vehicles and employees.
            _rosterLoaded = false;
            _readyAt = UnityEngine.Time.realtimeSinceStartup + 8f;

            if (Prefs.RunProbe.Value)
            {
                _probeQueued = true;
                _probeAt = _readyAt;
            }
        }

        // Only force-save a roster that was actually loaded: quitting from the menu (or
        // as a multiplayer client) must not write an empty file over a real one.
        public override void OnApplicationQuit()
        {
            if (_rosterLoaded) Roster.Save(force: true);
        }

        /// <summary>
        /// The mod's own output surface. The game's console takes input but has nowhere to
        /// display a reply, so command output is drawn here instead.
        /// </summary>
        public override void OnGUI()
        {
            if (Prefs.Enabled == null || !Prefs.Enabled.Value) return;
            Feedback.Draw();
            DriverPanel.Draw();
        }

        public override void OnUpdate()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;

            // The bridge deliberately runs before the save-loaded gate, so a script can query
            // and steer from the menu too. It also keeps the game ticking while unfocused -
            // without that, a scripted launch stalls the moment the window loses focus and the
            // save never finishes loading.
            if (Prefs.TestBridge != null && Prefs.TestBridge.Value)
            {
                if (!UnityEngine.Application.runInBackground) UnityEngine.Application.runInBackground = true;
                TestBridge.Tick();
            }

            if (_autoLoadAt > 0f && now >= _autoLoadAt)
            {
                _autoLoadAt = 0f;
                _autoLoadDone = true;
                try
                {
                    var manager = UnityEngine.Object.FindObjectOfType<
                        Il2CppScheduleOne.Persistence.LoadManager>();
                    var lastSave = Il2CppScheduleOne.Persistence.LoadManager.LastPlayedGame;
                    if (manager == null || lastSave == null)
                    {
                        Warn("AutoLoadLastSave: no LoadManager or no last save.");
                    }
                    else
                    {
                        // StartGame, not LoadLastSave: the latter silently no-ops from
                        // the menu (measured; the TestBridge load verb exists because
                        // of it).
                        Log("AutoLoadLastSave: loading your most recent save.");
                        manager.StartGame(lastSave, false, true);
                    }
                }
                catch (Exception ex)
                {
                    Warn("AutoLoadLastSave failed: " + ex.Message);
                }
            }

            if (_probeQueued && now >= _probeAt)
            {
                _probeQueued = false;
                try
                {
                    Probe.Run();
                }
                catch (Exception ex)
                {
                    Warn("Probe failed: " + ex);
                }
                finally
                {
                    // One shot. Leaving it on would rewrite the file every load.
                    Prefs.RunProbe.Value = false;
                    Prefs.Save();
                }
            }

            if (_readyAt <= 0f || now < _readyAt) return;

            // A joining multiplayer client owns none of this state - employees, vehicles
            // and docks are all server-authoritative. The host's mod does the work;
            // this instance stays idle (and never loads or saves a roster).
            if (!Net.IsAuthority) return;

            if (!_rosterLoaded)
            {
                _rosterLoaded = true;
                try
                {
                    Roster.Load();
                }
                catch (Exception ex)
                {
                    Warn("Loading the driver roster failed: " + ex.Message);
                }
            }

            // Only the key edge, cursor re-assert and the van mover need per-frame
            // treatment; everything else waits for the tick. EnsureChoiceInjected in
            // particular scans loaded assets until the fixer container appears, which at
            // per-frame cadence was a measurable drain on saves where that takes a while.
            DriverPanel.HandleToggleKey();
            DriveEngine.FrameTick();

            // Drivers are a background chore, not a per-frame one. Ticking a few times a
            // second keeps the cost invisible and still feels responsive.
            if (now < _nextTick) return;
            _nextTick = now + TickIntervalSeconds;

            try
            {
                if (Prefs.PatchFixerHire.Value)
                {
                    FixerHire.EnsureChoiceInjected();
                    FixerHire.TickPendingPromotion();
                }
                if (Prefs.PatchDriverIdentity.Value) DriverIdentity.TickRestyle();

                // Keep occupied bays showing their vehicle's storage before anyone plans a
                // route against them.
                DockTransitAccess.SyncOccupiedDocks();
                DriverController.Tick(Roster.Current);
                DriverIntroQuest.Tick(Roster.Current);
            }
            catch (Exception ex)
            {
                Warn("Driver tick failed: " + ex.Message);
                _nextTick = now + 10f;
            }
        }
    }
}
