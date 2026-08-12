using System;

namespace Drivers
{
    /// <summary>Where a driver is in the round trip between two loading bays.</summary>
    public enum TripPhase
    {
        Idle,
        /// <summary>Walking over to the van before the outbound leg.</summary>
        WalkingToVan,
        Departing,
        DrivingToDest,
        ArrivingAtDest,
        Unloading,
        /// <summary>Walking over to the van before the return leg.</summary>
        WalkingToVanHome,
        DepartingHome,
        DrivingToSource,
        ArrivingAtSource,
        /// <summary>Given up after repeated failures. Only a manual restart clears this.</summary>
        Faulted,
    }

    /// <summary>What the engine glue should do about it this tick.</summary>
    public enum TripAction
    {
        Wait,
        /// <summary>Send the driver NPC to stand beside the vehicle.</summary>
        WalkToVehicle,
        Unpark,
        Drive,
        Park,
        /// <summary>Something went wrong mid-leg; stop navigating and go back to Idle.</summary>
        Recover,
        /// <summary>The run cannot proceed at all.</summary>
        Abort,
    }

    public readonly struct TripDecision
    {
        public readonly TripPhase Phase;
        public readonly TripAction Action;
        public readonly string Reason;

        public TripDecision(TripPhase phase, TripAction action, string reason)
        {
            Phase = phase;
            Action = action;
            Reason = reason;
        }

        public override string ToString() => Phase + "/" + Action + " (" + Reason + ")";
    }

    /// <summary>
    /// Everything the planner may know, gathered once per tick by the glue.
    ///
    /// Deliberately all plain scalars: the glue measures, the planner only compares. That is
    /// what lets the whole decision surface be tested without a running game - which matters
    /// more here than usual, because both ends of a bay-to-bay run are normally off-screen.
    /// </summary>
    public struct TripSnapshot
    {
        public bool RouteConfigured;

        /// <summary>A complete run exists but is switched off - reported as paused, not absent.</summary>
        public bool RunPaused;

        public bool SourceBayResolved;
        public bool DestBayResolved;

        public bool VehicleAssigned;
        public bool VehicleExists;
        public bool PlayerInVehicle;
        public bool DriverCanWork;

        /// <summary>Parked in the bay's own lot - identity, not distance.</summary>
        public bool VehicleAtSourceBay;
        public bool VehicleAtDestBay;

        /// <summary>Clear of its parking spot and free to drive.</summary>
        public bool VehicleUnparked;

        /// <summary>Sum of ItemSlot.Quantity across the vehicle's storage.</summary>
        public int CargoUnits;

        public int DepartThreshold;
        public int ReturnThreshold;

        public bool SourceBayHasFreeSpot;
        public bool DestBayHasFreeSpot;

        public bool NavActive;
        public bool NavStuck;
        public float DistanceToTargetLot;

        /// <summary>Close enough to stop driving and align into the bay.</summary>
        public float ArrivalRadius;

        /// <summary>
        /// Close enough to align in once navigation has *finished*. Wider than
        /// <see cref="ArrivalRadius"/> because the path deliberately ends at the road beside
        /// the lot rather than inside it.
        /// </summary>
        public float ParkAttemptRadius;

        public float SecondsInPhase;
        public float SecondsSinceCargoChanged;

        /// <summary>Since the last <c>Navigate</c> call, so we do not restart the path every tick.</summary>
        public float SecondsSinceNavIssued;

        /// <summary>Since the vehicle last got meaningfully closer to its target.</summary>
        public float SecondsSinceProgress;

        /// <summary>
        /// How far through this leg the van is, in in-game minutes. The van is off the map
        /// while the total elapses; time skipped by sleeping counts.
        /// </summary>
        public float TransitMinutesElapsed;
        public float TransitMinutesTotal;
        public bool CooldownActive;
        public int ConsecutiveFailures;

        /// <summary>Diagnostic only - never a gate. See the note on TripPlanner.</summary>
        public bool SourceHandlerRouteExists;
        public bool DestHandlerRouteExists;

        /// <summary>
        /// A vanilla delivery (in transit, waiting, or standing in the bay) is addressed to
        /// this run's bay. Deliveries always have right of way: the driver clears out of a
        /// bay a delivery wants and never parks into one it is using.
        /// </summary>
        public bool SourceBayDeliveryActive;
        public bool DestBayDeliveryActive;

        /// <summary>
        /// This "run" is a one-shot player taxi: depart regardless of cargo. The bays in the
        /// snapshot are the taxi's, not the configured run's.
        /// </summary>
        public bool TaxiRequested;

        /// <summary>The taxi carries the player - being inside the van is the point.</summary>
        public bool TaxiRideAlong;

        /// <summary>
        /// The taxi collects the van from wherever it stands rather than from a bay - the
        /// recovery for a van left mid-street (a drive interrupted by a quit, a borrow the
        /// player abandoned). Only ever set for an explicit player request, so the "never
        /// fetch a van the player may have parked deliberately" rule still holds.
        /// </summary>
        public bool TaxiFromAnywhere;

        /// <summary>The driver NPC is standing close enough to the van to take the wheel.</summary>
        public bool DriverBesideVehicle;

        /// <summary>
        /// This leg is being physically driven along the road network rather than run as a
        /// timed absence. Arrival is then a matter of distance, not the clock.
        /// </summary>
        public bool VisibleDriveActive;

        /// <summary>A visibly driven vehicle has reached the end of its road route.</summary>
        public bool VisibleDriveArrived;
    }

    /// <summary>
    /// The driver's decision-making, as a pure function of (phase, world snapshot).
    ///
    /// A driver only drives. Handlers load the van at the source bay and empty it at the
    /// destination, using their ordinary clipboard routes - which is why nothing here moves
    /// an item or names one.
    ///
    /// One deliberate non-rule: whether a handler actually has a route touching a bay is
    /// carried in the snapshot but never gates anything. It is neither necessary (the player
    /// may load the van by hand) nor sufficient (a half-finished unload leaves the route in
    /// place and the van stranded), and gating the *return* leg on it is precisely what would
    /// abandon a van at a remote bay forever. It informs the reason text and nothing else;
    /// <see cref="TripSnapshot.SecondsSinceCargoChanged"/> is the real safety net.
    /// </summary>
    public static class TripPlanner
    {
        public const float UnloadStallSeconds = 180f;
        public const float DriveTimeoutSeconds = 240f;

        /// <summary>A part-loaded van untouched this long earns the lower-your-threshold hint.</summary>
        public const float CargoStallHintSeconds = 300f;

        /// <summary>
        /// Minimum gap between path requests. <c>AutoDriving</c> flickers false between ticks,
        /// so reacting to it immediately re-issues <c>Navigate</c> twice a second; each request
        /// restarts the calculation and the van only ever inches forward before being
        /// interrupted again.
        /// </summary>
        public const float RenavigateCooldownSeconds = 6f;

        /// <summary>How long a vehicle may fail to get closer before we call it stuck.</summary>
        public const float NoProgressSeconds = 60f;
        public const float UnparkTimeoutSeconds = 10f;
        public const float ParkTimeoutSeconds = 20f;
        public const int MaxConsecutiveFailures = 3;

        /// <summary>
        /// How long the driver may spend walking to the van before the trip proceeds without
        /// the ceremony. NPC pathing can fail for reasons that must never stall a delivery -
        /// the walk is presentation, not a precondition.
        /// </summary>
        public const float WalkToVanTimeoutSeconds = 45f;

        /// <summary>
        /// How long a visibly driven van may fail to get closer before the leg gives up on
        /// the road and finishes off-screen instead. Routes top out around 450 m, so a
        /// minute without a new best distance cannot be a working drive.
        /// </summary>
        public const float VisibleDriveStallSeconds = 60f;

        /// <summary>
        /// The hard ceiling on a visibly driven leg. Generous, because a leg that stops
        /// for red lights and brakes for obstacles waits legitimately (the engine freezes
        /// the progress clock during those waits) - but a van creeping forever still has
        /// to resolve eventually.
        /// </summary>
        public const float VisibleDriveMaxSeconds = 420f;

        public static TripDecision Next(TripPhase phase, TripSnapshot s)
        {
            // ---- global preconditions, whatever the phase -------------------

            if (!s.RouteConfigured || !s.SourceBayResolved || !s.DestBayResolved)
                return new TripDecision(TripPhase.Idle, TripAction.Abort,
                    !s.RouteConfigured
                        ? (s.RunPaused ? "my run is paused - 'driver go' starts it again"
                                       : "no run set up")
                        : !s.SourceBayResolved ? "source bay no longer exists"
                        : "destination bay no longer exists");

            if (!s.VehicleAssigned)
                return new TripDecision(TripPhase.Idle, TripAction.Abort,
                    "no van assigned to me - pick one on my clipboard or with 'driver van'");

            if (!s.VehicleExists)
                return new TripDecision(TripPhase.Idle, TripAction.Abort,
                    "my assigned van no longer exists - pick another on my clipboard");

            // Never fight the player for their own van - unless they are the taxi
            // passenger, in which case being inside is the whole point.
            if (s.PlayerInVehicle && !(s.TaxiRequested && s.TaxiRideAlong))
                return new TripDecision(TripPhase.Idle, TripAction.Abort, "you are driving it");

            if (s.ConsecutiveFailures >= MaxConsecutiveFailures)
                return new TripDecision(TripPhase.Faulted, TripAction.Wait,
                    "given up after " + s.ConsecutiveFailures + " failed attempts - 'driver go' to retry");

            if (phase == TripPhase.Faulted)
                return new TripDecision(TripPhase.Faulted, TripAction.Wait, "faulted");

            if (!s.DriverCanWork)
                return new TripDecision(phase, TripAction.Wait,
                    "cannot work right now (wage unpaid or off shift) - the trip resumes " +
                    "once they have sorted themselves out");

            if (s.CooldownActive)
                return new TripDecision(phase, TripAction.Wait, "settling");

            switch (phase)
            {
                case TripPhase.Idle: return FromIdle(s);
                case TripPhase.WalkingToVan: return FromWalkingToVan(s, outbound: true);
                case TripPhase.Departing: return FromDeparting(s, outbound: true);
                case TripPhase.DrivingToDest: return FromDriving(s, outbound: true);
                case TripPhase.ArrivingAtDest: return FromArriving(s, outbound: true);
                case TripPhase.Unloading: return FromUnloading(s);
                case TripPhase.WalkingToVanHome: return FromWalkingToVan(s, outbound: false);
                case TripPhase.DepartingHome: return FromDeparting(s, outbound: false);
                case TripPhase.DrivingToSource: return FromDriving(s, outbound: false);
                case TripPhase.ArrivingAtSource: return FromArriving(s, outbound: false);
                default:
                    return new TripDecision(TripPhase.Idle, TripAction.Wait, "unknown phase");
            }
        }

        /// <summary>
        /// Idle doubles as the entire recovery table. No phase is persisted across a reload,
        /// so a driver that was halfway to the motel when the game closed has to work out
        /// where it is from the world alone - which these rows do.
        /// </summary>
        private static TripDecision FromIdle(TripSnapshot s)
        {
            // A taxi decides first, before any cargo row: its snapshot bays are the
            // taxi's own, and a LOADED van being fetched must never read "at the
            // destination with cargo" and detour into an Unloading it can never leave
            // (the synthetic run has no real return leg). It sets off from its pickup
            // bay, or - for the stranded-van recovery - from wherever the van stands;
            // a delivery still has right of way over the destination.
            if (s.TaxiRequested)
            {
                if (s.VehicleAtSourceBay || s.TaxiFromAnywhere)
                {
                    if (s.DestBayDeliveryActive)
                        return new TripDecision(TripPhase.Idle, TripAction.Wait,
                            "taxi - a delivery is using that bay, waiting for it to clear");
                    return new TripDecision(TripPhase.WalkingToVan, TripAction.WalkToVehicle,
                        "taxi - setting off");
                }
                return new TripDecision(TripPhase.Idle, TripAction.Wait,
                    "taxi - the van is not at its pickup bay any more; " +
                    "bring it back or cancel with 'driver stop'");
            }

            // A run acts on the assigned van only where it belongs: at one of the run's two
            // bays. Anywhere else - the player borrowed it, a trip died on the street - the
            // driver reports and holds rather than fetching it from across the map. The
            // earlier "resume the leg from wherever it stands" rows are deliberately gone.
            if (s.CargoUnits > 0 && s.VehicleAtDestBay)
                return new TripDecision(TripPhase.Unloading, TripAction.Wait, "waiting on a handler to unload");

            if (s.CargoUnits <= s.ReturnThreshold && s.VehicleAtDestBay)
                return new TripDecision(TripPhase.WalkingToVanHome, TripAction.WalkToVehicle,
                    "empty - heading home");

            if (s.VehicleAtSourceBay)
            {

                // A delivery has right of way over the bay the van is sitting in. With cargo
                // aboard the trip is simply taken early; an empty van has nowhere useful to
                // go, and the delivery system's own Waiting state covers that case.
                if (s.SourceBayDeliveryActive && s.CargoUnits >= 1)
                    return new TripDecision(TripPhase.WalkingToVan, TripAction.WalkToVehicle,
                        "making way for a delivery with " + s.CargoUnits + " aboard");

                if (s.CargoUnits >= s.DepartThreshold)
                {
                    if (s.DestBayDeliveryActive)
                        return new TripDecision(TripPhase.Idle, TripAction.Wait,
                            "loaded, but a delivery is using the destination bay - holding here");

                    return new TripDecision(TripPhase.WalkingToVan, TripAction.WalkToVehicle,
                        "loaded with " + s.CargoUnits + " - heading out");
                }

                string why = "waiting for cargo (" + s.CargoUnits + "/" + s.DepartThreshold + ")";
                if (s.SourceBayDeliveryActive)
                    why += " - a delivery wants this bay";
                else if (!s.SourceHandlerRouteExists)
                    why += " - no handler has a route loading this bay";
                else if (s.CargoUnits >= 1 && s.SecondsSinceCargoChanged > CargoStallHintSeconds)
                    // A part-loaded van nothing has touched in minutes usually means the
                    // threshold is set above what the handlers can supply (van full, shelf
                    // empty). Only a hint - the driver keeps waiting, as configured.
                    why += " - nothing new loaded for a while; if the van is full, " +
                           "lower my threshold";
                return new TripDecision(TripPhase.Idle, TripAction.Wait, why);
            }

            return new TripDecision(TripPhase.Idle, TripAction.Wait,
                "my van is parked away from my run's bays - bring it to one and I'll take it from there");
        }

        /// <summary>
        /// The driver walks over and boards the van before it moves. Purely presentation:
        /// if the walk cannot finish (blocked nav mesh, driver stuck behind a door) the trip
        /// proceeds anyway rather than let theatre stall a delivery.
        /// </summary>
        private static TripDecision FromWalkingToVan(TripSnapshot s, bool outbound)
        {
            TripPhase self = outbound ? TripPhase.WalkingToVan : TripPhase.WalkingToVanHome;
            TripPhase departing = outbound ? TripPhase.Departing : TripPhase.DepartingHome;

            if (s.DriverBesideVehicle)
                return new TripDecision(departing, TripAction.Unpark, "at the van - pulling out");

            if (s.SecondsInPhase > WalkToVanTimeoutSeconds)
                return new TripDecision(departing, TripAction.Unpark,
                    "could not reach the van in time - departing anyway");

            return new TripDecision(self, TripAction.WalkToVehicle, "walking to the van");
        }

        private static TripDecision FromDeparting(TripSnapshot s, bool outbound)
        {
            TripPhase driving = outbound ? TripPhase.DrivingToDest : TripPhase.DrivingToSource;

            if (s.VehicleUnparked)
                return new TripDecision(driving, TripAction.Drive, "on the road");

            if (s.SecondsInPhase > UnparkTimeoutSeconds)
                return new TripDecision(TripPhase.Idle, TripAction.Recover, "could not leave the bay");

            return new TripDecision(outbound ? TripPhase.Departing : TripPhase.DepartingHome,
                TripAction.Wait, "pulling out");
        }

        /// <summary>
        /// A leg is either physically driven along the road network (the mod computes the
        /// route itself - the game's own A* never completes a request in this build) or, when
        /// no route can be found or the road drive stalls, a timed absence: the van and driver
        /// leave the world for the journey and reappear at the far end.
        /// </summary>
        private static TripDecision FromDriving(TripSnapshot s, bool outbound)
        {
            TripPhase self = outbound ? TripPhase.DrivingToDest : TripPhase.DrivingToSource;
            TripPhase arriving = outbound ? TripPhase.ArrivingAtDest : TripPhase.ArrivingAtSource;

            if (s.VisibleDriveActive)
            {
                // Arrival goes through FromArriving, never straight to Park: its rows
                // are where deliveries keep right of way and free spots are checked -
                // a direct Park on the arrival tick was sidestepping both.
                if (s.VisibleDriveArrived)
                    return FromArriving(s, outbound);

                // A blocked road must not strand the trip: give up on the show and finish
                // the leg off-screen. The engine treats Drive-while-visibly-driving as that
                // conversion. The phase-time ceiling catches a van creeping just often
                // enough to keep resetting the progress clock.
                if (s.NavStuck || s.SecondsSinceProgress > VisibleDriveStallSeconds ||
                    s.SecondsInPhase > VisibleDriveMaxSeconds)
                    return new TripDecision(self, TripAction.Drive,
                        "the road is blocked - continuing off-screen");

                return new TripDecision(self, TripAction.Wait, "on the road");
            }

            if (s.TransitMinutesElapsed >= s.TransitMinutesTotal)
                return FromArriving(s, outbound);

            // Coarse buckets, deliberately: this reason is logged on change, and a countdown
            // that ticks every game-minute writes a log line every real second.
            int left = (int)Math.Ceiling(s.TransitMinutesTotal - s.TransitMinutesElapsed);
            int bucket = left > 60 ? 30 : 10;
            int shown = System.Math.Max(bucket, (left + bucket - 1) / bucket * bucket);
            string leftText = shown >= 60 ? (shown / 60) + "h " + (shown % 60) + "m" : shown + "m";
            return new TripDecision(self, TripAction.Wait, "on the road, about " + leftText + " out");
        }

        private static TripDecision FromArriving(TripSnapshot s, bool outbound)
        {
            TripPhase self = outbound ? TripPhase.ArrivingAtDest : TripPhase.ArrivingAtSource;
            bool parked = outbound ? s.VehicleAtDestBay : s.VehicleAtSourceBay;
            bool hasSpot = outbound ? s.DestBayHasFreeSpot : s.SourceBayHasFreeSpot;
            bool deliveryActive = outbound ? s.DestBayDeliveryActive : s.SourceBayDeliveryActive;

            if (parked)
                return outbound
                    ? new TripDecision(TripPhase.Unloading, TripAction.Wait,
                        "parked - waiting for them to unload my van")
                    : new TripDecision(TripPhase.Idle, TripAction.Wait, "home");

            // Deliveries have right of way: even into a technically free spot, do not arrive
            // while one is using or heading for this bay.
            if (deliveryActive)
                return new TripDecision(self, TripAction.Wait, "waiting for a delivery to clear the bay");

            // Stay away rather than materialise on top of another vehicle. This is the "arrive
            // when the bay becomes open" case, and there is no time limit on it - a van waiting
            // out of sight costs nothing, whereas one appearing inside another does.
            if (!hasSpot)
                return new TripDecision(self, TripAction.Wait, "waiting for a bay spot to free up");

            return new TripDecision(self, TripAction.Park, "parking");
        }

        private static TripDecision FromUnloading(TripSnapshot s)
        {
            // The driver already stands beside the van while it is unloaded, so these walk
            // phases usually resolve on their next tick; they exist so a driver who drifted
            // still boards before the van moves.
            if (s.CargoUnits <= s.ReturnThreshold)
                return new TripDecision(TripPhase.WalkingToVanHome, TripAction.WalkToVehicle,
                    "emptied - heading home");

            // A delivery is bound for the bay the van is being unloaded in. Give it up and
            // take the leftovers home; the run will bring them back once the bay is clear.
            if (s.DestBayDeliveryActive)
                return new TripDecision(TripPhase.WalkingToVanHome, TripAction.WalkToVehicle,
                    "making way for a delivery - heading home with " + s.CargoUnits);

            // Nobody is unloading it. Going home with the cargo still aboard beats parking a
            // van at a far bay indefinitely, and the reason says which case this was.
            if (s.SecondsSinceCargoChanged > UnloadStallSeconds)
            {
                string why = "nothing has unloaded me in " + (int)(s.SecondsSinceCargoChanged / 60f) +
                             " min - heading home with " + s.CargoUnits;
                if (!s.DestHandlerRouteExists)
                    why += " (no handler has a route emptying this bay)";
                return new TripDecision(TripPhase.WalkingToVanHome, TripAction.WalkToVehicle, why);
            }

            return new TripDecision(TripPhase.Unloading, TripAction.Wait,
                "waiting for them to unload my van - " + s.CargoUnits + " left");
        }
    }
}
