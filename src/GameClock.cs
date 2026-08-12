using System;
using Il2CppScheduleOne.GameTime;

namespace Drivers
{
    /// <summary>
    /// The game's clock as one monotonic number of minutes, so a journey can be measured in
    /// in-game time. Built from <c>ElapsedDays</c> and <c>CurrentTime</c> (24-hour int, e.g.
    /// 1430), both of which jump forward through sleep - a driver on the road overnight has
    /// arrived by morning, exactly like the game's own deliveries.
    /// </summary>
    internal static class GameClock
    {
        private static TimeManager _manager;
        private static float _managerLookedUpAt = float.NegativeInfinity;
        private const float ManagerTtlSeconds = 30f;

        internal static void ResetSceneState()
        {
            _manager = null;
            _managerLookedUpAt = float.NegativeInfinity;
        }

        /// <summary>
        /// Total in-game minutes since the save began. Falls back to real seconds (which at
        /// the game's default pace is the same scale: one real second per game minute) if the
        /// time manager is not up yet.
        /// </summary>
        internal static double TotalMinutes()
        {
            try
            {
                TimeManager manager = Manager();
                if (manager != null)
                {
                    int time = manager.CurrentTime;
                    int minutes = (time / 100) * 60 + (time % 100);
                    return manager.ElapsedDays * 1440.0 + minutes;
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not read the game clock: " + ex.Message);
            }
            return UnityEngine.Time.realtimeSinceStartup;
        }

        /// <summary>"07:45"-style clock text for a total-minutes value.</summary>
        internal static string Clock(double totalMinutes)
        {
            int ofDay = (int)(totalMinutes % 1440.0);
            if (ofDay < 0) ofDay += 1440;
            return (ofDay / 60).ToString("00") + ":" + (ofDay % 60).ToString("00");
        }

        private static TimeManager Manager()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (_manager == null || now - _managerLookedUpAt > ManagerTtlSeconds)
            {
                _managerLookedUpAt = now;
                try
                {
                    _manager = Il2CppScheduleOne.DevUtilities.NetworkSingleton<TimeManager>.Instance;
                }
                catch
                {
                    _manager = null;
                }
                if (_manager == null)
                {
                    try { _manager = UnityEngine.Object.FindObjectOfType<TimeManager>(); }
                    catch { _manager = null; }
                }
            }
            return _manager;
        }
    }
}
