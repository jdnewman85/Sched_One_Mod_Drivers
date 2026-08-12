using System;
using Il2CppScheduleOne.Delivery;

namespace Drivers
{
    /// <summary>
    /// Read-only view of the game's delivery system, so drivers can stay out of its way.
    ///
    /// A delivery addresses its bay exactly the way a <see cref="BayRef"/> does - by
    /// (property code, dock index) - so telling whether one is bound for a driver's bay is a
    /// straight comparison. Anything not <c>Completed</c> counts as active: <c>InTransit</c>
    /// will occupy the bay shortly, <c>Waiting</c> is stuck until the bay frees up (all the
    /// more reason to clear out), and <c>Arrived</c> is standing in it right now.
    /// </summary>
    internal static class DeliveryWatch
    {
        private static DeliveryManager _manager;
        private static float _managerLookedUpAt = float.NegativeInfinity;
        private const float ManagerTtlSeconds = 30f;

        internal static void ResetSceneState()
        {
            _manager = null;
            _managerLookedUpAt = float.NegativeInfinity;
        }

        /// <summary>Is any not-yet-completed delivery addressed to this bay?</summary>
        internal static bool DeliveryActiveFor(BayRef bay)
        {
            if (!bay.IsSet) return false;

            try
            {
                DeliveryManager manager = Manager();
                var deliveries = manager != null ? manager.Deliveries : null;
                if (deliveries == null) return false;

                for (int i = 0; i < deliveries.Count; i++)
                {
                    DeliveryInstance delivery = deliveries[i];
                    if (delivery == null) continue;
                    if (delivery.Status == EDeliveryStatus.Completed) continue;
                    if (delivery.LoadingDockIndex != bay.DockIndex) continue;
                    if (!string.Equals(delivery.DestinationCode, bay.PropertyCode,
                                       StringComparison.OrdinalIgnoreCase)) continue;
                    return true;
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not read deliveries: " + ex.Message);
            }
            return false;
        }

        private static DeliveryManager Manager()
        {
            float now = UnityEngine.Time.realtimeSinceStartup;
            if (_manager == null || now - _managerLookedUpAt > ManagerTtlSeconds)
            {
                _managerLookedUpAt = now;
                try
                {
                    _manager = UnityEngine.Object.FindObjectOfType<DeliveryManager>();
                }
                catch
                {
                    _manager = null;
                }
            }
            return _manager;
        }
    }
}
