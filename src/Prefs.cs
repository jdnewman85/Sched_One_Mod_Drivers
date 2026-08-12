using MelonLoader;

namespace Drivers
{
    /// <summary>
    /// Every tunable the mod exposes, in one place. Written to
    /// <c>UserData/MelonPreferences.cfg</c> under the <c>Drivers</c> category.
    /// </summary>
    public static class Prefs
    {
        private static MelonPreferences_Category _cfg;

        // -- master switches ---------------------------------------------------

        public static MelonPreferences_Entry<bool> Enabled;
        public static MelonPreferences_Entry<bool> DockAccess;
        public static MelonPreferences_Entry<bool> VerboseLogging;
        public static MelonPreferences_Entry<bool> RunProbe;
        public static MelonPreferences_Entry<bool> AutoLoadLastSave;
        public static MelonPreferences_Entry<bool> TestBridge;

        // -- patch groups ------------------------------------------------------
        // These gate whether a patch is *applied at all*, not just whether it acts. A bad
        // detour in an IL2CPP game takes the process down before any managed guard can run,
        // so isolating one has to happen at patch time.

        public static MelonPreferences_Entry<bool> PatchDockPermissions;
        public static MelonPreferences_Entry<bool> PatchBehaviourGuard;
        public static MelonPreferences_Entry<bool> PatchConsole;
        public static MelonPreferences_Entry<bool> PatchFixerHire;
        public static MelonPreferences_Entry<bool> PatchDriverIdentity;
        public static MelonPreferences_Entry<bool> PatchClipboard;

        /// <summary>Not a patch - a managed sweep. See DockTransitAccess.SyncOccupiedDocks.</summary>
        public static MelonPreferences_Entry<bool> BridgeDockSlots;

        // -- economy -----------------------------------------------------------

        public static MelonPreferences_Entry<float> DriverDailyWage;

        // -- behaviour ---------------------------------------------------------

        public static MelonPreferences_Entry<int> MaxRoutesPerDriver;
        public static MelonPreferences_Entry<int> MaxItemsPerTrip;
        public static MelonPreferences_Entry<float> TravelGameHours;
        public static MelonPreferences_Entry<float> TaxiGameMinutes;
        public static MelonPreferences_Entry<bool> VisibleDriving;
        public static MelonPreferences_Entry<string> DrivingStyle;
        public static MelonPreferences_Entry<bool> StopAtLights;
        public static MelonPreferences_Entry<float> DriveSpeedMultiplier;
        public static MelonPreferences_Entry<bool> MapMarkers;
        public static MelonPreferences_Entry<bool> IntroQuest;
        public static MelonPreferences_Entry<string> PanelKey;

        /// <summary>The speed multiplier as a safe factor, whatever was typed into the cfg.</summary>
        public static float SpeedFactor()
        {
            float value = DriveSpeedMultiplier != null ? DriveSpeedMultiplier.Value : 1f;
            if (float.IsNaN(value) || float.IsInfinity(value)) return 1f;
            return value < 0.25f ? 0.25f : value > 4f ? 4f : value;
        }

        public static void Initialize()
        {
            _cfg = MelonPreferences.CreateCategory("Drivers", "Drivers");

            Enabled = _cfg.CreateEntry("Enabled", true,
                description: "Master switch for the whole mod.");

            DockAccess = _cfg.CreateEntry("LoadingDockAccess", true,
                description: "Let employees use loading docks - and any vehicle parked in one - as a " +
                             "transit route source or destination. This is what makes 'move product " +
                             "into the van' possible; it works for ordinary handlers too, with no " +
                             "driver hired.");

            VerboseLogging = _cfg.CreateEntry("VerboseLogging", false,
                description: "Log every decision instead of only state changes. Noisy.");

            RunProbe = _cfg.CreateEntry("RunProbe", false,
                description: "Dump what the mod can see about loading docks, vehicles and employees to " +
                             "UserData/Drivers_probe.txt shortly after a save loads, then reset to false. " +
                             "Turn this on if something is not working and share the file.");

            PatchDockPermissions = _cfg.CreateEntry("PatchDockPermissions", true,
                description: "Apply the patches that let loading bays be picked as route endpoints. " +
                             "Troubleshooting switch - turn off if the game will not start.");

            BridgeDockSlots = _cfg.CreateEntry("BridgeDockSlots", true,
                description: "Make a loading bay report the slots of the vehicle parked in it, when " +
                             "the bay reports none of its own. Runs as a periodic sweep - an earlier " +
                             "version did this by patching the bay's slot getter, which crashed the " +
                             "game on startup. Do not reintroduce that.");

            PatchBehaviourGuard = _cfg.CreateEntry("PatchBehaviourGuard", true,
                description: "Apply the patches that stop the game re-tasking a driver mid-trip. " +
                             "Troubleshooting switch.");

            PatchConsole = _cfg.CreateEntry("PatchConsole", true,
                description: "Apply the console hook that provides the 'driver' commands. " +
                             "Troubleshooting switch - with this off there is no way to manage drivers.");

            PatchFixerHire = _cfg.CreateEntry("PatchFixerHire", true,
                description: "Add 'Driver' to the professions Manny the fixer offers. " +
                             "Troubleshooting switch.");

            PatchDriverIdentity = _cfg.CreateEntry("PatchDriverIdentity", true,
                description: "Show 'Driver' instead of 'Handler' wherever the game names a " +
                             "driver's role, and dress drivers in their hi-vis uniform. " +
                             "Troubleshooting switch.");

            PatchClipboard = _cfg.CreateEntry("PatchClipboard", true,
                description: "Give drivers their own clipboard menu (source and destination " +
                             "bay) instead of the handler's stations and routes. " +
                             "Troubleshooting switch.");

            AutoLoadLastSave = _cfg.CreateEntry("AutoLoadLastSave", false,
                description: "Development switch. Loads your most recent save automatically a few " +
                             "seconds after the main menu appears, so an unattended run can reach the " +
                             "world. Only useful together with RunProbe; leave this off for normal play.");

            TestBridge = _cfg.CreateEntry("TestBridge", false,
                description: "Development switch. Executes commands written to " +
                             "UserData/Drivers_cmd.txt and writes the reply to Drivers_out.txt, " +
                             "so the mod can be driven by a script. Leave this off: a mod that " +
                             "runs commands from a file it polls is not something to ship enabled.");

            DriverDailyWage = _cfg.CreateEntry("DriverDailyWage", 200f,
                description: "Daily wage for a driver, paid on the same schedule as other employees.");

            MaxRoutesPerDriver = _cfg.CreateEntry("MaxRoutesPerDriver", 4,
                description: "How many source->destination runs one driver can be assigned.");

            MaxItemsPerTrip = _cfg.CreateEntry("MaxItemsPerTrip", 20,
                description: "Default departure threshold for newly created runs - cargo units " +
                             "aboard before the driver sets off. Each run's own threshold is " +
                             "set on the clipboard or with 'driver threshold'.");

            TravelGameHours = _cfg.CreateEntry("TravelGameHours", 6f,
                description: "In-game hours an off-screen cargo leg takes - the fallback when " +
                             "VisibleDriving is off. Time spent asleep counts, like the game's " +
                             "own deliveries. (A visible drive that has to give up mid-route " +
                             "finishes off-screen too, but is charged at driving pace instead.)");

            TaxiGameMinutes = _cfg.CreateEntry("TaxiGameMinutes", 60f,
                description: "In-game minutes a taxi ride takes. Kept much shorter than a cargo " +
                             "leg because the player is waiting on it.");

            DrivingStyle = _cfg.CreateEntry("DrivingStyle", "realistic",
                description: "How a visible drive moves the van. 'realistic': the van is " +
                             "launched rolling and then driven by the game's own vehicle AI - " +
                             "suspension, wheels, obstacle braking; a frozen drivetrain is " +
                             "detected and self-heals. 'glide': the mod moves the van along " +
                             "the route directly - perfectly reliable, visually simpler.");

            DriveSpeedMultiplier = _cfg.CreateEntry("DriveSpeedMultiplier", 1f,
                description: "Scales how fast a driver's van moves on a visible drive, and how " +
                             "long a converted off-screen leg is charged for. 1 = normal town " +
                             "pace, 2 = twice as fast. Used between 0.25 and 4. In 'realistic' " +
                             "style the scale applies while the game simulates the van at a " +
                             "distance; up close, real physics and the road's own speed win.");

            StopAtLights = _cfg.CreateEntry("StopAtLights", true,
                description: "Realistic driving stops for red lights. Waiting at a light " +
                             "never counts as being stuck. Turn off to run the empty town's " +
                             "reds like earlier versions did.");

            IntroQuest = _cfg.CreateEntry("IntroQuest", true,
                description: "Offer the short introductory quest that walks through hiring a " +
                             "driver and setting up a first run. Completing it turns it off " +
                             "for that save on its own.");

            MapMarkers = _cfg.CreateEntry("MapMarkers", true,
                description: "Show a marker on the phone map for each driver whose van is " +
                             "en route - tracking the van on the street, or gliding along " +
                             "the leg while it travels off-screen.");

            VisibleDriving = _cfg.CreateEntry("VisibleDriving", true,
                description: "Drive the city-street portion of a trip physically along the road " +
                             "network (the mod computes the route itself). When no route exists, " +
                             "or the road drive stalls, the leg finishes off-screen as before. " +
                             "Turn off to make every leg a timed absence.");

            PanelKey = _cfg.CreateEntry("PanelKey", "F8",
                description: "Key that opens the driver management panel. Any UnityEngine.InputSystem " +
                             "Key name works (F8, F9, Backquote, ...). Empty disables the panel.");
        }

        /// <summary>Persist a changed value straight away (used by the one-shot probe flag).</summary>
        public static void Save()
        {
            if (_cfg != null) _cfg.SaveToFile(false);
        }
    }
}

