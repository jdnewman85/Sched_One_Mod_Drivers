using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using UnityEngine;
using Il2CppScheduleOne.Delivery;
using Il2CppScheduleOne.Employees;
using Il2CppScheduleOne.ItemFramework;
using Il2CppScheduleOne.Map;
using Il2CppScheduleOne.Storage;
using Il2CppScheduleOne.Vehicles;
using Il2CppScheduleOne.Vehicles.AI;

namespace Drivers
{
    /// <summary>
    /// Turns <see cref="TripPlanner"/> decisions into vehicle movement.
    ///
    /// A driver never touches an item. Handlers load the van at the source bay and empty it at
    /// the destination using their ordinary clipboard routes - which loading bays became legal
    /// endpoints for once <see cref="DockTransitAccess"/> lifted the restriction. All this
    /// class does is get the van from one bay to the other and back.
    /// </summary>
    internal static class DriveEngine
    {
        private sealed class TripState
        {
            public TripPhase Phase;
            public float PhaseEnteredAt;
            public int LastCargo = -1;
            public float CargoChangedAt;
            public int Failures;
            public float CooldownUntil;
            public int DriveAttempts;
            public float LastNavAt = float.NegativeInfinity;
            public float BestDistance = float.MaxValue;
            public float BestDistanceAt;
            public Vector3 Target;
            public bool Hidden;

            /// <summary>When this leg left, and how long it takes, in in-game minutes.</summary>
            public double TransitStartMinutes;
            public float TransitTotalMinutes;

            /// <summary>Where the van stood when it was stashed.</summary>
            public Vector3 StashedFrom;

            /// <summary>The bay this leg departed from - the safe place to reappear if the
            /// leg is aborted mid-transit.</summary>
            public BayRef DepartedBay;

            /// <summary>
            /// The run's two ends, pinned when the trip left Idle. Mid-trip run edits
            /// (panel arrows, 'driver addrun', clipboard picks) must not retarget an
            /// in-flight leg: a pending Park against a swapped destination aligned the
            /// van into a bay it never drove to. The live run is re-read once the trip
            /// is back at rest.
            /// </summary>
            public BayRef TripSource;
            public BayRef TripDest;

            /// <summary>Next time the unloading driver's position is checked.</summary>
            public float NextKeepBesideAt;

            /// <summary>Next time the walking driver's destination is re-issued.</summary>
            public float NextWalkOrderAt;

            /// <summary>Where the driver waits out the unload - near the destination's
            /// idle area, or beside the van when the property has none.</summary>
            public Vector3 RestSpot;

            /// <summary>When the van first became stationary near the route's end.</summary>
            public float NearEndStillSince;

            /// <summary>The driven polyline (mutable: launch hops trim its head).</summary>
            public List<Vector3> Route;

            /// <summary>Where and when this leg's launch (or re-launch) placed the van.</summary>
            public Vector3 LaunchPos;
            public float LaunchedAt;
            public int LaunchSkips;

            /// <summary>Mod-side driving progress: segment index and metres along it.</summary>
            public int SegIndex;
            public float SegT;
            public float DriveSpeed;

            /// <summary>Realistic style: the game's agent has the wheel (post-handoff).</summary>
            public bool AgentDriving;

            /// <summary>When the drivetrain first read pinned (throttle high, speed zero).</summary>
            public float PinnedSince;

            /// <summary>
            /// Where the van stood when the pin window opened. Pinned is judged by
            /// displacement from here over the window, not by instantaneous speed: a
            /// van rocking against an obstacle (the agent's own reverse recovery
            /// barely moving it - watched at the Barn curfew sign) keeps its speed
            /// blipping over any threshold, and the old check never fired.
            /// </summary>
            public Vector3 PinAnchor;
            public float PinAnchorAt;

            /// <summary>How often this leg's agent froze and was re-launched.</summary>
            public int Relaunches;

            /// <summary>Position-based speed, measured tick to tick. Wheel speed lies for
            /// kinematically driven vans (always zero), and trusting it once made the pin
            /// detector yank a perfectly driving agent off the wheel every six seconds.</summary>
            public Vector3 PrevPos;
            public float PrevPosAt;
            public float MeasuredSpeed;

            /// <summary>The native navigation callback reported failure - fall back now.</summary>
            public bool NativeNavFailed;

            /// <summary>When a deliberate agent wait (throttle idle) began.</summary>
            public float WaitingSince;

            /// <summary>A freshly computed native path is awaiting hairpin surgery.</summary>
            public bool TrimPathPending;

            /// <summary>The local player is seated in the van for a ride-along taxi.</summary>
            public bool PlayerRiding;

            /// <summary>A TestBridge probe drive: glide only. The realistic-style
            /// re-handoff to the native agent is minded by WatchAgentDrive, which only
            /// runs for real drivers - a probe that handed off was watched freezing
            /// mid-route with nothing to rescue it.</summary>
            public bool ProbeDrive;

            /// <summary>This leg is physically driven along the road network.</summary>
            public bool VisibleDrive;

            /// <summary>Where the driven route ends - the road node nearest the target bay.</summary>
            public Vector3 RouteEnd;

            /// <summary>Metres of driven route, for progress text.</summary>
            public float RouteLength;

            public string LastReason = string.Empty;

            /// <summary>
            /// The van this driver took. A bay chooses the van; it does not keep choosing it.
            /// Re-resolving from the bays every tick meant that the moment the van pulled out
            /// it stopped being "in a bay", the run aborted, and the van was orphaned in the
            /// road - which looked exactly like navigation never starting.
            /// </summary>
            public LandVehicle Vehicle;
        }

        private static readonly Dictionary<string, TripState> States =
            new Dictionary<string, TripState>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Vehicle pointer -> the driver GUID currently entitled to it.
        ///
        /// Without this, every driver whose run touches the same bay resolves the same van and
        /// they each call ExitPark and Navigate on it twice a second, cancelling one another's
        /// path request so it never moves at all. Seen in the wild with three drivers and one
        /// Veeper.
        /// </summary>
        private static readonly Dictionary<IntPtr, string> Claims = new Dictionary<IntPtr, string>();

        /// <summary>
        /// TaxiFrom property code meaning "collect the van from wherever it stands" -
        /// the stranded-van recovery. Never a real property code (the game's are all
        /// alphanumeric), and never persisted (taxis are not serialized).
        /// </summary>
        internal const string AnywhereBayCode = "*";

        internal static bool IsAnywhere(BayRef bay)
            => string.Equals(bay.PropertyCode, AnywhereBayCode, StringComparison.Ordinal);

        private const float CooldownSeconds = 5f;

        /// <summary>Stop driving and align in from here. Generous, because parking is an
        /// alignment onto the spot rather than a manoeuvre that has to be driven.</summary>
        private const float ParkRadius = 25f;

        /// <summary>How far out a *finished* route may leave us and still count as arrived.</summary>
        private const float ParkAttemptRadius = 70f;

        /// <summary>Close enough to the van to count as boarding it.</summary>
        private const float BesideVehicleRadius = 5f;

        /// <summary>Reaching this close to the driven route's end completes the road leg.</summary>
        private const float VisibleArriveRadius = 14f;

        /// <summary>
        /// A van that stops and stays stopped this close to the route's end has arrived,
        /// whatever its agent thinks: some final approaches (the Docks Warehouse entrance,
        /// measured at exactly (-34,-1,-58) from both directions) carry an obstruction the
        /// sensors brake for forever, 28 m short of the last node. The park-align covers
        /// anything within <see cref="ParkAttemptRadius"/>.
        /// </summary>
        private const float NearEndArriveRadius = 40f;
        private const float NearEndStillSeconds = 4f;

        /// <summary>
        /// A bay whose nearest road node is further than this gets the timed absence
        /// instead - popping a van onto a road half the map away would look worse than
        /// the disappearance ever did.
        /// </summary>
        private const float MaxBayToRoadMetres = 120f;

        internal static void ResetSceneState()
        {
            States.Clear();
            Claims.Clear();
            LastReported.Clear();
            LifecycleReleased.Clear();
            VehicleByGuid.Clear();
            _nextVehicleScanAt = 0f;
            _handlerRouteDocks.Clear();
            _handlerRoutesBuiltAt = float.NegativeInfinity;

            // A scene change mid-leg must not leave the global agent pace scaled.
            if (_agentSpeedBase >= 0f)
            {
                try { VehicleAgent.KinematicModeSpeedMultiplier = _agentSpeedBase; } catch { }
                _agentSpeedBase = -1f;
            }
        }

        /// <summary>True while this driver is mid-trip, so the game does not re-task them.</summary>
        internal static bool IsOnTrip(string employeeGuid)
            => States.TryGetValue(employeeGuid, out TripState s) &&
               s.Phase != TripPhase.Idle && s.Phase != TripPhase.Faulted;

        internal static string Describe(string employeeGuid)
            => States.TryGetValue(employeeGuid, out TripState s)
                ? s.Phase + " - " + s.LastReason
                : "idle (no trip state yet)";

        /// <summary>The van a driver is working with, resolvable outside the tick (UI use).</summary>
        internal static LandVehicle VehicleFor(DriverRecord record)
        {
            if (record == null) return null;
            if (States.TryGetValue(record.EmployeeGuid, out TripState s) && IsAlive(s.Vehicle))
                return s.Vehicle;
            return AssignedVehicle(record);
        }

        /// <summary>Units aboard the driver's van, or -1 when there is no van to read.</summary>
        internal static int CargoFor(DriverRecord record)
        {
            LandVehicle vehicle = VehicleFor(record);
            return vehicle == null ? -1 : CargoUnits(vehicle);
        }

        /// <summary>Distinct items aboard the driver's van, aggregated for display.</summary>
        internal static List<KeyValuePair<string, int>> VanContents(DriverRecord record)
        {
            var contents = new List<KeyValuePair<string, int>>();
            try
            {
                LandVehicle vehicle = VehicleFor(record);
                var slots = vehicle != null && vehicle.Storage != null
                    ? vehicle.Storage.ItemSlots : null;
                if (slots == null) return contents;

                for (int i = 0; i < slots.Count; i++)
                {
                    ItemSlot slot = slots[i];
                    if (slot == null || slot.ItemInstance == null || slot.Quantity <= 0) continue;

                    string name = null;
                    try { name = slot.ItemInstance.Name; } catch { }
                    if (string.IsNullOrEmpty(name))
                    {
                        try { name = slot.ItemInstance.ID; } catch { }
                    }
                    if (string.IsNullOrEmpty(name)) name = "item";

                    bool merged = false;
                    for (int c = 0; c < contents.Count; c++)
                    {
                        if (contents[c].Key == name)
                        {
                            contents[c] = new KeyValuePair<string, int>(name,
                                contents[c].Value + slot.Quantity);
                            merged = true;
                            break;
                        }
                    }
                    if (!merged) contents.Add(new KeyValuePair<string, int>(name, slot.Quantity));
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Reading van contents failed: " + ex.Message);
            }
            return contents;
        }

        /// <summary>A one-or-two-word phase, sized for small UI slots.</summary>
        internal static string PhaseWord(string employeeGuid)
        {
            if (!States.TryGetValue(employeeGuid, out TripState s)) return "Idle";
            // At most seven characters — the stock slot was designed around "Arrived".
            switch (s.Phase)
            {
                case TripPhase.WalkingToVan:
                case TripPhase.WalkingToVanHome:
                case TripPhase.Departing:
                case TripPhase.DepartingHome: return "Depart";
                case TripPhase.DrivingToDest:
                case TripPhase.DrivingToSource: return "Driving";
                case TripPhase.ArrivingAtDest:
                case TripPhase.ArrivingAtSource: return "Arrive";
                case TripPhase.Unloading: return "Unload";
                case TripPhase.Faulted: return "Stopped";
                default: return "Idle";
            }
        }

        /// <summary>The last decision's reason alone, without the phase prefix.</summary>
        internal static string ReasonFor(string employeeGuid)
            => States.TryGetValue(employeeGuid, out TripState s) ? s.LastReason : string.Empty;

        /// <summary>"arrives ~14:30 (2h 10m)" while a leg is underway, empty otherwise.</summary>
        internal static string EtaText(string employeeGuid)
        {
            if (!States.TryGetValue(employeeGuid, out TripState s)) return string.Empty;
            if (s.Phase != TripPhase.DrivingToDest && s.Phase != TripPhase.DrivingToSource)
                return string.Empty;

            // A physically driven leg has no clock - report distance instead.
            if (s.VisibleDrive)
            {
                LandVehicle vehicle = IsAlive(s.Vehicle) ? s.Vehicle : null;
                if (vehicle == null) return "on the road";
                int metres = (int)Vector3.Distance(vehicle.transform.position, s.RouteEnd);
                return "on the road - about " + metres + " m to go";
            }

            if (s.TransitTotalMinutes <= 0f || s.TransitStartMinutes <= 0.0) return string.Empty;

            double arrival = s.TransitStartMinutes + s.TransitTotalMinutes;
            int left = (int)Math.Ceiling(Math.Max(0.0, arrival - GameClock.TotalMinutes()));
            string leftText = left >= 60 ? (left / 60) + "h " + (left % 60) + "m" : left + "m";
            return "arrives ~" + GameClock.Clock(arrival) + " (" + leftText + ")";
        }

        /// <summary>
        /// Clear a fault so a stopped driver can be told to try again. An in-flight leg
        /// is restored first - forcing Idle over a hidden or driving van would strand it,
        /// because the restore ladder only runs off a planner abort and Idle never aborts.
        /// </summary>
        internal static void Restart(string employeeGuid)
        {
            if (!States.TryGetValue(employeeGuid, out TripState s)) return;

            if (s.Hidden || s.VisibleDrive)
            {
                DriverRecord record = Roster.Current.Find(employeeGuid);
                Employee employee = Roster.ResolveEmployee(employeeGuid);
                LandVehicle vehicle = IsAlive(s.Vehicle) ? s.Vehicle : null;
                if (record != null)
                {
                    if (s.Hidden) RestoreFromTransit(record, employee, vehicle, s);
                    if (s.VisibleDrive) AbandonVisibleDrive(record, employee, vehicle, s);
                }
            }

            s.Failures = 0;
            s.Phase = TripPhase.Idle;
            s.CooldownUntil = 0f;
        }

        /// <summary>
        /// Full teardown when a driver stops existing for the engine (fired, or their
        /// record orphan-dropped): restore any in-flight leg, then forget the trip state,
        /// the vehicle claim, and the map marker. Without this a mid-trip fire left the
        /// van invisible in the sky and its claim held by a ghost forever.
        /// </summary>
        internal static void AbortTrip(DriverRecord record, Employee employee)
        {
            if (record == null) return;
            string guid = record.EmployeeGuid;
            try
            {
                if (States.TryGetValue(guid, out TripState s))
                {
                    LandVehicle vehicle = IsAlive(s.Vehicle) ? s.Vehicle : null;
                    if (s.Hidden) RestoreFromTransit(record, employee, vehicle, s);

                    // This state is about to be forgotten, so "will retry" is a lie
                    // here: if the polished restore failed, fall back to the crudest
                    // one that cannot miss - visible again, exactly where it was
                    // stashed - rather than remove the record of an invisible van.
                    if (s.Hidden && vehicle != null)
                    {
                        try
                        {
                            vehicle.SetTransform(s.StashedFrom, vehicle.transform.rotation);
                            SetHidden(vehicle, employee, false);
                            Unstash(vehicle, s);
                            s.Hidden = false;
                        }
                        catch (Exception ex)
                        {
                            DriversMod.Warn("A fired driver's van could not be restored: " +
                                            ex.Message);
                        }
                    }

                    if (s.VisibleDrive) AbandonVisibleDrive(record, employee, vehicle, s);
                    States.Remove(guid);
                }
                ReleaseClaimBy(guid);
                DriverMapMarker.Hide(guid);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Trip teardown failed: " + ex.Message);
            }
        }

        // ------------------------------------------------------------------ tick

        internal static void Tick(DriverRecord record, Employee employee)
        {
            TripState state = StateFor(record.EmployeeGuid);

            DriverRun run = record.CurrentRun();
            if (run == null || !run.Enabled || !run.IsComplete)
            {
                // Only switch runs at rest. Advancing mid-phase retargets the in-flight
                // leg - the pending Park would align the van into the NEW run's
                // destination, a bay it never drove to. Held here, the planner sees the
                // stopped run, aborts, restores the van, and the switch happens next tick.
                if (state.Phase == TripPhase.Idle || state.Phase == TripPhase.Faulted)
                {
                    int before = record.ActiveRun;
                    if (!record.AdvanceRun()) run = null;
                    else
                    {
                        run = record.CurrentRun();
                        if (record.ActiveRun != before)
                        {
                            // ActiveRun is saved state like any other roster mutation.
                            Roster.MarkDirty();
                            Roster.Save();
                        }
                    }
                }
            }

            // A taxi is a synthetic one-shot run from wherever the van stood when it was
            // requested. It replaces the configured run until it completes or is cancelled.
            bool taxi = record.TaxiTarget.IsSet && record.TaxiFrom.IsSet;
            if (taxi)
            {
                run = new DriverRun
                {
                    Source = record.TaxiFrom,
                    Destination = record.TaxiTarget,
                    DepartThreshold = 1,
                    Enabled = true,
                };
            }

            // At rest the live run decides; once a trip is underway its two ends are
            // pinned, so editing the runs mid-flight cannot retarget the leg.
            bool atRest = state.Phase == TripPhase.Idle || state.Phase == TripPhase.Faulted;
            if (atRest)
            {
                state.TripSource = run != null ? run.Source : default;
                state.TripDest = run != null ? run.Destination : default;
            }
            else if (run != null && state.TripSource.IsSet && state.TripDest.IsSet &&
                     (!run.Source.Equals(state.TripSource) || !run.Destination.Equals(state.TripDest)))
            {
                run = new DriverRun
                {
                    Source = state.TripSource,
                    Destination = state.TripDest,
                    DepartThreshold = run.DepartThreshold,
                    ReturnThreshold = run.ReturnThreshold,
                    Enabled = run.Enabled,
                };
            }

            LoadingDock destination = run != null ? BayIndex.Resolve(run.Destination) : null;
            // The anywhere-taxi has no source bay; the destination stands in so the
            // planner's "source resolved" precondition holds. Departure comes from the
            // TaxiFromAnywhere flag, never from the van reading as parked there.
            bool anywhereTaxi = taxi && IsAnywhere(record.TaxiFrom);
            LoadingDock source = anywhereTaxi ? destination
                : run != null ? BayIndex.Resolve(run.Source) : null;
            LandVehicle vehicle = PickVehicle(state, record);
            if (!TryClaim(record, ref vehicle, state, hasWork: run != null)) return;

            TripSnapshot snapshot = Snapshot(record, employee, run, source, destination, vehicle, state);
            snapshot.TaxiRequested = taxi;
            snapshot.TaxiRideAlong = taxi && record.TaxiRideAlong;
            snapshot.TaxiFromAnywhere = anywhereTaxi;
            TripDecision decision = TripPlanner.Next(state.Phase, snapshot);

            if (decision.Phase != state.Phase)
            {
                state.Phase = decision.Phase;
                state.PhaseEnteredAt = Now;
                state.DriveAttempts = 0;
                state.NextWalkOrderAt = 0f;
                state.NextKeepBesideAt = 0f;
                // Each leg measures its own progress; carrying the previous leg's best distance
                // over would make the first tick of a new leg look like an instant stall.
                state.BestDistance = float.MaxValue;
                state.BestDistanceAt = Now;
                state.LastNavAt = float.NegativeInfinity;
                state.RestSpot = Vector3.zero;
                state.NearEndStillSince = 0f;
                // The cargo-stall clock restarts with the situation. Without this, a van
                // arriving at the destination carried "nothing has changed since loading
                // finished" straight into the unload wait, decided the unload had already
                // stalled, and pulled out one second after parking (seen live: an endless
                // source-destination boomerang with the cargo never touched).
                state.CargoChangedAt = Now;
            }
            state.LastReason = decision.Reason;

            // A leg that just died mid-transit brings its van back before anything else.
            bool legDied = decision.Phase == TripPhase.Faulted ||
                           decision.Action == TripAction.Abort ||
                           decision.Action == TripAction.Recover;
            if (state.Hidden && legDied)
                RestoreFromTransit(record, employee, vehicle, state);
            if (state.VisibleDrive && legDied)
                AbandonVisibleDrive(record, employee, vehicle, state);

            // A driver who cannot work right now (wage unpaid after a day roll, off shift)
            // is handed back to the vanilla behaviour while the van is safely parked - the
            // suppressed UpdateBehaviour is where the game runs exactly that bookkeeping,
            // so holding them mid-trip deadlocked the day: unpaid because suppressed,
            // suppressed because mid-trip. Seen live with a driver stranded overnight at
            // the destination.
            bool vanParkedPhase = state.Phase == TripPhase.Unloading ||
                                  state.Phase == TripPhase.WalkingToVan ||
                                  state.Phase == TripPhase.WalkingToVanHome;
            if (vanParkedPhase && !snapshot.DriverCanWork)
            {
                LifecycleReleased.Add(record.EmployeeGuid);
                // The unload window must not burn down while the driver is off collecting
                // their wage - handlers get their full grace once work resumes.
                state.CargoChangedAt = Now;
            }
            else
            {
                LifecycleReleased.Remove(record.EmployeeGuid);
            }

            // While the van is emptied at a foreign bay its driver waits over by that
            // property's idle area, not looming over the dock crew.
            if (state.Phase == TripPhase.Unloading && vehicle != null && snapshot.DriverCanWork)
                KeepDriverAtRest(employee, destination, vehicle, state);

            // Position-based speed for visible drives (wheel speed lies when kinematic),
            // then watch an agent-driven leg for the difference between waiting (fine,
            // clock frozen) and a frozen drivetrain (glide fallback). A navigation
            // failure reported by the native callback falls back without waiting.
            if (state.VisibleDrive && vehicle != null)
            {
                MeasureSpeed(vehicle, state);

                if (state.AgentDriving && state.NativeNavFailed)
                {
                    DriversMod.Verbose("Native navigation failed - the glide takes over.");
                    state.NativeNavFailed = false;
                    state.Relaunches++;
                    ResyncMoverToVehicle(vehicle, state);
                    DisarmSimulation(vehicle);
                    state.AgentDriving = false;
                    state.LaunchedAt = Now;
                }
                else if (state.AgentDriving)
                {
                    WatchAgentDrive(vehicle, state);
                }
            }


            switch (decision.Action)
            {
                case TripAction.WalkToVehicle: WalkDriverToVehicle(employee, vehicle, state); break;
                case TripAction.Unpark: Unpark(record, vehicle, source, destination, state); break;
                case TripAction.Drive: BeginTransit(record, employee, vehicle, run, decision, state); break;
                case TripAction.Park: Park(record, employee, vehicle, run, decision, state); break;
                case TripAction.Recover: Recover(record, vehicle, state, decision.Reason); break;
                case TripAction.Abort:
                    if (taxi)
                    {
                        // A taxi that cannot proceed is cancelled, not retried forever.
                        record.ClearTaxi();
                        Report(record, state, "taxi cancelled - " + decision.Reason);
                    }
                    else
                    {
                        Report(record, state, decision.Reason);
                    }
                    break;
                default: Report(record, state, decision.Reason); break;
            }

            UpdateMapMarker(record, vehicle, state);
        }

        /// <summary>
        /// The en-route map marker: on the van while it is visibly driving, gliding along
        /// the leg while it travels off-screen, gone the moment the leg is.
        /// </summary>
        private static void UpdateMapMarker(DriverRecord record, LandVehicle vehicle, TripState state)
        {
            bool driving = state.Phase == TripPhase.DrivingToDest ||
                           state.Phase == TripPhase.DrivingToSource;
            if (!driving)
            {
                DriverMapMarker.Hide(record.EmployeeGuid);
                return;
            }

            Vector3 position;
            if (state.Hidden)
            {
                float t = state.TransitTotalMinutes > 0f
                    ? Mathf.Clamp01((float)(GameClock.TotalMinutes() - state.TransitStartMinutes) /
                                    state.TransitTotalMinutes)
                    : 0f;
                position = Vector3.Lerp(state.StashedFrom, state.Target, t);
            }
            else if (IsAlive(vehicle))
            {
                position = vehicle.transform.position;
            }
            else
            {
                DriverMapMarker.Hide(record.EmployeeGuid);
                return;
            }

            DriverMapMarker.Show(record, position);
        }

        /// <summary>
        /// Make sure exactly one driver is acting on a given van. A driver that loses the race
        /// is told so and stands down; the claim is released the moment the winner goes idle,
        /// so a van is never locked to someone who has stopped using it.
        /// </summary>
        private static bool TryClaim(DriverRecord record, ref LandVehicle vehicle, TripState state,
                                     bool hasWork)
        {
            ReleaseStaleClaims();

            if (vehicle == null)
            {
                ReleaseClaimBy(record.EmployeeGuid);
                return true;   // planner will report "no van" for us
            }

            IntPtr key = vehicle.Pointer;
            if (Claims.TryGetValue(key, out string owner))
            {
                if (!string.Equals(owner, record.EmployeeGuid, StringComparison.OrdinalIgnoreCase))
                {
                    Report(record, state, "the " + SafeName(vehicle) + " is already being driven by " +
                                          NameOf(owner) + " - give this run its own van or its own bays.");
                    vehicle = null;
                    return false;
                }
                return true;
            }

            // Only take a van when we are actually going to do something with it; idling
            // drivers must not hoard the only vehicle on the property. "Something to do"
            // needs a run (or taxi) AND cargo aboard - a driver whose run is paused was
            // observed re-claiming a loaded van every tick, keeping it from anyone else.
            if (state.Phase == TripPhase.Idle && (!hasWork || CargoUnits(vehicle) < 1)) return true;

            ReleaseClaimBy(record.EmployeeGuid);
            Claims[key] = record.EmployeeGuid;
            return true;
        }

        private static void ReleaseStaleClaims()
        {
            if (Claims.Count == 0) return;
            List<IntPtr> drop = null;

            foreach (var pair in Claims)
            {
                if (States.TryGetValue(pair.Value, out TripState s) &&
                    s.Phase != TripPhase.Idle && s.Phase != TripPhase.Faulted) continue;

                (drop ?? (drop = new List<IntPtr>())).Add(pair.Key);
            }

            if (drop == null) return;
            foreach (IntPtr key in drop) Claims.Remove(key);
        }

        private static void ReleaseClaimBy(string employeeGuid)
        {
            List<IntPtr> drop = null;
            foreach (var pair in Claims)
            {
                if (string.Equals(pair.Value, employeeGuid, StringComparison.OrdinalIgnoreCase))
                    (drop ?? (drop = new List<IntPtr>())).Add(pair.Key);
            }
            if (drop == null) return;
            foreach (IntPtr key in drop) Claims.Remove(key);
        }

        private static string NameOf(string employeeGuid)
        {
            DriverRecord other = Roster.Current.Find(employeeGuid);
            return other != null ? other.DisplayName : "another driver";
        }

        private static string SafeName(LandVehicle vehicle)
        {
            try { return vehicle.VehicleName ?? "van"; }
            catch { return "van"; }
        }

        // ------------------------------------------------------------------ snapshot

        private static TripSnapshot Snapshot(DriverRecord record, Employee employee, DriverRun run,
                                             LoadingDock source, LoadingDock destination,
                                             LandVehicle vehicle, TripState state)
        {
            var s = new TripSnapshot
            {
                // RunPaused must come from the record: the tick nulls `run` when no
                // enabled run exists, so asking the run itself could never say "paused".
                RouteConfigured = run != null && run.IsComplete && run.Enabled,
                RunPaused = (run == null || !run.Enabled) && AnyCompleteRun(record),
                SourceBayResolved = source != null,
                DestBayResolved = destination != null,
                // Assigned = a van was chosen at all; Exists = it resolved to a live one.
                VehicleAssigned = !string.IsNullOrEmpty(record.VehicleGuid),
                VehicleExists = vehicle != null,
                DepartThreshold = run != null ? Math.Max(1, run.DepartThreshold) : int.MaxValue,
                ReturnThreshold = run != null ? Math.Max(0, run.ReturnThreshold) : 0,
                SecondsInPhase = Now - state.PhaseEnteredAt,
                ConsecutiveFailures = state.Failures,
                CooldownActive = Now < state.CooldownUntil,
                ArrivalRadius = ParkRadius,
                ParkAttemptRadius = ParkAttemptRadius,
                DistanceToTargetLot = float.MaxValue,
            };

            try { s.DriverCanWork = employee.CanWork(); } catch { s.DriverCanWork = false; }

            if (vehicle == null) return s;

            try
            {
                // Players only: IsOccupied also counts NPC occupants, and the driver
                // NPC seated for a visible drive must not read as "you took the wheel".
                s.PlayerInVehicle = vehicle.CurrentPlayerOccupancy > 0;
                s.VehicleUnparked = !vehicle.isParked && vehicle.CurrentParkingSpot == null;
                s.VehicleAtSourceBay = IsAtBay(vehicle, source);
                s.VehicleAtDestBay = IsAtBay(vehicle, destination);
                s.CargoUnits = CargoUnits(vehicle);

                try
                {
                    s.DriverBesideVehicle = employee != null &&
                        Vector3.Distance(employee.transform.position,
                                         vehicle.transform.position) <= BesideVehicleRadius;
                }
                catch { s.DriverBesideVehicle = false; }

                VehicleAgent agent = vehicle.Agent;
                if (agent != null)
                {
                    s.NavActive = agent.AutoDriving || agent.NavigationCalculationInProgress;
                    try { s.NavStuck = agent.GetIsStuck(); } catch { s.NavStuck = false; }
                }

                if (state.Target != Vector3.zero)
                {
                    s.DistanceToTargetLot = Vector3.Distance(vehicle.transform.position, state.Target);

                    // "Closer than it has ever been on this leg" is the progress test. Using the
                    // last tick's distance instead would count a van rocking back and forth as
                    // progress forever.
                    if (s.DistanceToTargetLot < state.BestDistance - 1f)
                    {
                        state.BestDistance = s.DistanceToTargetLot;
                        state.BestDistanceAt = Now;
                    }
                }

                s.VisibleDriveActive = state.VisibleDrive;
                if (state.VisibleDrive)
                {
                    // Arrived means "the driven route is done": at its end point, or sat
                    // still long enough close to it (an agent that stops short of the last
                    // node, or a blocked final approach, must read as arrival, not stall).
                    float toRouteEnd = Vector3.Distance(vehicle.transform.position, state.RouteEnd);

                    float visibleSpeed = state.AgentDriving ? state.MeasuredSpeed
                                                            : state.DriveSpeed;

                    if (toRouteEnd <= NearEndArriveRadius && visibleSpeed < 1f)
                    {
                        if (state.NearEndStillSince <= 0f) state.NearEndStillSince = Now;
                    }
                    else
                    {
                        state.NearEndStillSince = 0f;
                    }

                    s.VisibleDriveArrived = toRouteEnd <= VisibleArriveRadius ||
                        (state.NearEndStillSince > 0f &&
                         Now - state.NearEndStillSince >= NearEndStillSeconds);
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Reading vehicle state failed: " + ex.Message);
            }

            s.SourceBayHasFreeSpot = HasFreeSpot(source, vehicle);
            s.DestBayHasFreeSpot = HasFreeSpot(destination, vehicle);

            // Progress resets the stall clock. Without this a slow handler, which moves one
            // stack per trip, would look identical to nothing happening at all.
            if (s.CargoUnits != state.LastCargo)
            {
                state.LastCargo = s.CargoUnits;
                state.CargoChangedAt = Now;
            }
            s.SecondsSinceCargoChanged = Now - state.CargoChangedAt;

            s.SourceHandlerRouteExists = AnyHandlerRouteTouches(source);
            s.DestHandlerRouteExists = AnyHandlerRouteTouches(destination);

            if (run != null)
            {
                s.SourceBayDeliveryActive = DeliveryWatch.DeliveryActiveFor(run.Source);
                s.DestBayDeliveryActive = DeliveryWatch.DeliveryActiveFor(run.Destination);
            }

            s.TransitMinutesTotal = state.TransitTotalMinutes;
            s.TransitMinutesElapsed = state.TransitStartMinutes > 0.0
                ? (float)(GameClock.TotalMinutes() - state.TransitStartMinutes)
                : 0f;
            s.SecondsSinceNavIssued = Now - state.LastNavAt;
            s.SecondsSinceProgress = state.BestDistanceAt > 0f ? Now - state.BestDistanceAt : 0f;

            return s;
        }

        /// <summary>The driver has at least one fully specified run, enabled or not.</summary>
        private static bool AnyCompleteRun(DriverRecord record)
        {
            var runs = record != null ? record.Runs : null;
            if (runs == null) return false;
            for (int i = 0; i < runs.Count; i++)
            {
                DriverRun candidate = runs[i];
                if (candidate != null && candidate.IsComplete) return true;
            }
            return false;
        }

        /// <summary>
        /// Cargo measured as the sum of slot quantities. Deliberately not
        /// <c>StorageEntity.ItemCount</c>, whose meaning is opaque, and not
        /// <c>GetAllItems()</c>, which allocates a fresh native list on every call.
        /// </summary>
        private static int CargoUnits(LandVehicle vehicle)
        {
            try
            {
                StorageEntity storage = vehicle.Storage;
                var slots = storage != null ? storage.ItemSlots : null;
                if (slots == null) return 0;

                int total = 0;
                for (int i = 0; i < slots.Count; i++)
                {
                    ItemSlot slot = slots[i];
                    if (slot != null && slot.ItemInstance != null) total += slot.Quantity;
                }
                return total;
            }
            catch
            {
                return 0;
            }
        }

        private static bool IsAtBay(LandVehicle vehicle, LoadingDock dock)
        {
            if (vehicle == null || dock == null) return false;
            try
            {
                ParkingLot lot = dock.Parking;
                if (lot == null) return false;

                // Identity, not distance: a van in the lot is at the bay however it got there.
                if (vehicle.CurrentParkingLot != null && vehicle.CurrentParkingLot == lot) return true;

                LandVehicle occupant = DockTransitAccess.Occupant(dock);
                return occupant != null && occupant == vehicle;
            }
            catch
            {
                return false;
            }
        }

        private static bool HasFreeSpot(LoadingDock dock, LandVehicle vehicle)
        {
            ParkingSpot spot = FreeSpot(dock, vehicle);
            return spot != null;
        }

        private static ParkingSpot FreeSpot(LoadingDock dock, LandVehicle vehicle)
        {
            if (dock == null) return null;
            try
            {
                ParkingLot lot = dock.Parking;
                var spots = lot != null ? lot.ParkingSpots : null;
                if (spots == null) return null;

                for (int i = 0; i < spots.Count; i++)
                {
                    ParkingSpot spot = spots[i];
                    if (spot == null) continue;
                    LandVehicle occupant = spot.OccupantVehicle;
                    if (occupant == null || occupant == vehicle) return spot;
                }
            }
            catch
            {
                // fall through
            }
            return null;
        }

        /// <summary>Diagnostic only - never a gate. See the note on <see cref="TripPlanner"/>.</summary>
        private static bool AnyHandlerRouteTouches(LoadingDock dock)
        {
            if (dock == null) return false;

            // This feeds reason text only, so it may be seconds stale. Uncached it was the
            // mod's single largest cost: FindObjectsOfType scans the whole scene, and this
            // ran twice per driver per tick - measured as visible frame drops with a handful
            // of drivers hired.
            float now = Now;
            if (now - _handlerRoutesBuiltAt > HandlerRouteTtlSeconds)
            {
                _handlerRoutesBuiltAt = now;
                RebuildHandlerRouteIndex();
            }
            return _handlerRouteDocks.Contains(dock.Pointer);
        }

        private static readonly HashSet<IntPtr> _handlerRouteDocks = new HashSet<IntPtr>();
        private static float _handlerRoutesBuiltAt = float.NegativeInfinity;
        private const float HandlerRouteTtlSeconds = 10f;

        private static void RebuildHandlerRouteIndex()
        {
            _handlerRouteDocks.Clear();
            try
            {
                var employees = UnityEngine.Object.FindObjectsOfType<Packager>();
                if (employees == null) return;

                for (int i = 0; i < employees.Length; i++)
                {
                    Packager packager = employees[i];
                    if (packager == null) continue;
                    var config = packager.configuration;
                    var field = config != null ? config.Routes : null;
                    var routes = field != null ? field.Routes : null;
                    if (routes == null) continue;

                    for (int r = 0; r < routes.Count; r++)
                    {
                        var route = routes[r];
                        if (route == null) continue;
                        LoadingDock src = DockTransitAccess.AsDock(route.Source);
                        LoadingDock dst = DockTransitAccess.AsDock(route.Destination);
                        if (src != null) _handlerRouteDocks.Add(src.Pointer);
                        if (dst != null) _handlerRouteDocks.Add(dst.Pointer);
                    }
                }
            }
            catch
            {
                // an empty index just means blander reason text for a few seconds
            }
        }

        // ------------------------------------------------------------------ actions

        /// <summary>Remove every reservation lock on the van's storage slots.</summary>
        private static void ClearSlotLocks(LandVehicle vehicle)
        {
            try
            {
                var slots = vehicle != null && vehicle.Storage != null
                    ? vehicle.Storage.ItemSlots : null;
                if (slots == null) return;

                int cleared = 0;
                for (int i = 0; i < slots.Count; i++)
                {
                    ItemSlot slot = slots[i];
                    if (slot == null) continue;
                    try
                    {
                        if (slot.IsLocked)
                        {
                            slot.RemoveLock(false);
                            cleared++;
                        }
                    }
                    catch
                    {
                        // one unreadable slot must not stop the rest being freed
                    }
                }
                if (cleared > 0)
                    DriversMod.Verbose("Cleared " + cleared +
                                       " stale slot lock(s) on the departing van.");
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Clearing slot locks failed: " + ex.Message);
            }
        }

        private static void Unpark(DriverRecord record, LandVehicle vehicle, LoadingDock source,
                                   LoadingDock destination, TripState state)
        {
            if (vehicle == null) return;
            try
            {
                LoadingDock leaving = state.Phase == TripPhase.Departing ? source : destination;

                // Stop the bay advertising a van that is about to drive off. Only when the
                // van actually is that bay's occupant: an anywhere-taxi passes the
                // destination in as its stand-in source, and releasing a bay the van never
                // stood in would tear down another vehicle's bridge.
                if (leaving != null && DockTransitAccess.Occupant(leaving) == vehicle)
                    DockTransitAccess.ReleaseBay(leaving);

                // A handler already walking over holds a lock on the slot it reserved; once
                // the van leaves, that lock has no owner on site and blocks the slot for the
                // rest of the trip. Nothing may touch a van in transit anyway - clear them.
                // (The dock's bridged lists share these slot objects, so this covers both.)
                ClearSlotLocks(vehicle);

                ParkingLot lot = vehicle.CurrentParkingLot;
                bool useExit = lot != null && lot.UseExitPoint && lot.ExitPoint != null;

                ParkingSpot spot = vehicle.CurrentParkingSpot;
                if (vehicle.isParked || spot != null) vehicle.ExitPark(useExit);
                if (spot != null && spot.OccupantVehicle == vehicle) spot.SetOccupant(null);

                // The vehicle must stop reading as parked here, or the bay keeps treating
                // the departed van as its occupant for the whole journey.
                vehicle.CurrentParkingLot = null;
                vehicle.CurrentParkingSpot = null;
                if (leaving != null) leaving.RefreshOccupant();

                Report(record, state, "pulling out of " + BayName(leaving));
            }
            catch (Exception ex)
            {
                Fail(record, state, "could not leave the bay: " + ex.Message);
            }
        }

        /// <summary>
        /// Send the van on its way: physically driven along the road network when a route
        /// exists, or off the map for a timed absence when one does not.
        ///
        /// The driven leg is the mod's own work end to end - route found by
        /// <see cref="RoadRoute"/> (the game's A* never completes a request in this build),
        /// handed to the vehicle's stock <see cref="VehicleAgent"/> to steer. The timed
        /// absence remains both the fallback and the shape of a leg that stalls mid-drive:
        /// the planner re-issues Drive against an active visible leg to mean exactly
        /// "give up on the road and finish off-screen".
        /// </summary>
        private static void BeginTransit(DriverRecord record, Employee employee, LandVehicle vehicle,
                                         DriverRun run, TripDecision decision, TripState state)
        {
            if (vehicle == null) return;

            bool outbound = decision.Phase == TripPhase.DrivingToDest;
            if (run == null) return;

            LoadingDock target = BayIndex.Resolve(outbound ? run.Destination : run.Source);
            if (target == null) return;

            if (state.Hidden) return;   // already away

            try
            {
                ParkingLot lot = target.Parking;
                state.Target = lot != null && lot.EntryPoint != null
                    ? lot.EntryPoint.position
                    : vehicle.transform.position;
                state.DepartedBay = outbound ? run.Source : run.Destination;

                bool taxi = record.TaxiTarget.IsSet;

                if (state.VisibleDrive)
                {
                    // The planner has decided a visible drive is not getting there. Stop
                    // steering and finish the leg off-screen - charged at driving pace
                    // (metres at ~7 m/s, one game-minute per second), not at the journey
                    // allowance: a van one blocked corner from home must not vanish for
                    // five game hours (seen live, and it read as a bug).
                    EndVisibleDrive(vehicle, employee, state);
                    float remaining = Vector3.Distance(vehicle.transform.position, state.Target);
                    float pace = 7f * Prefs.SpeedFactor();
                    state.TransitStartMinutes = GameClock.TotalMinutes();
                    state.TransitTotalMinutes = taxi
                        ? Mathf.Clamp(remaining / pace, 5f, 60f)
                        : Mathf.Clamp(remaining / pace, 10f, 90f);
                    SetHidden(vehicle, employee, true);
                    Stash(vehicle, state);
                    state.Hidden = true;
                    Report(record, state, "the road ahead is blocked - continuing off-screen, " +
                                          "arriving around " +
                                          GameClock.Clock(state.TransitStartMinutes +
                                                          state.TransitTotalMinutes) + ".");
                    return;
                }

                // A ride-along taxi rides for real when the drive can be shown: the
                // player is seated in the van and arrives with it. Only when no visible
                // drive is possible does it stay a timed absence with the arrival teleport.
                bool wantVisible = Prefs.VisibleDriving.Value;
                if (wantVisible && TryBeginVisibleDrive(record, employee, vehicle, target, state))
                {
                    if (taxi && record.TaxiRideAlong)
                        SeatPlayerInVan(vehicle, state);
                    return;
                }

                // Journeys run on the game clock, like the game's own deliveries. With
                // visible driving on, an off-screen leg only happens when no road route
                // exists - typically a short same-property hop (both bays snap to the same
                // road node) - so it is charged at driving pace, not the full journey
                // allowance. With visible driving off, every leg is off-screen and
                // TravelGameHours keeps its meaning as the player's chosen trip length.
                state.TransitStartMinutes = GameClock.TotalMinutes();
                float directMetres = Vector3.Distance(vehicle.transform.position, state.Target);
                float drivePace = 7f * Prefs.SpeedFactor();
                state.TransitTotalMinutes = taxi
                    ? (Prefs.VisibleDriving.Value
                        ? Mathf.Clamp(directMetres / drivePace, 5f, 60f)
                        : Mathf.Max(1f, Prefs.TaxiGameMinutes.Value))
                    : (Prefs.VisibleDriving.Value
                        ? Mathf.Clamp(directMetres / drivePace, 5f, 90f)
                        : Mathf.Max(1f, Prefs.TravelGameHours.Value * 60f));

                SetHidden(vehicle, employee, true);
                Stash(vehicle, state);
                state.Hidden = true;

                Report(record, state, "set off for " + BayName(target) + " - arriving around " +
                                      GameClock.Clock(state.TransitStartMinutes +
                                                      state.TransitTotalMinutes) + ".");
            }
            catch (Exception ex)
            {
                Fail(record, state, "could not set off: " + ex.Message);
            }
        }

        /// <summary>
        /// Start a visibly driven leg: route the van along the road network and drive it
        /// with the mod's own mover. Returns false - leaving no residue - when the roads
        /// cannot serve this trip, in which case the timed absence takes over.
        /// </summary>
        private static bool TryBeginVisibleDrive(DriverRecord record, Employee employee,
                                                 LandVehicle vehicle, LoadingDock target,
                                                 TripState state)
        {
            try
            {
                if (!RoadRoute.Available) return false;

                Vector3 from = vehicle.transform.position;
                if (RoadRoute.DistanceToNetwork(from) > MaxBayToRoadMetres ||
                    RoadRoute.DistanceToNetwork(state.Target) > MaxBayToRoadMetres)
                    return false;

                List<Vector3> route = RoadRoute.FindRoute(from, state.Target);
                if (route == null || route.Count < 2)
                {
                    DriversMod.Verbose("No road route to " + BayName(target) +
                                       " - travelling off-screen instead.");
                    return false;
                }

                // Never materialise inside something solid: the Docks Warehouse road stub
                // taught this - its head node faces an obstruction. Blocked heads skipped.
                int skip = PickLaunchIndex(route);
                if (skip > 0)
                {
                    DriversMod.Verbose("Launch node blocked - starting " + skip +
                                       " node(s) further along the route.");
                    route.RemoveRange(0, skip);
                }
                if (route.Count < 2) return false;

                // The driver rides inside: invisible as an NPC for the duration.
                try { if (employee != null) employee.SetVisible(false, true); }
                catch { }

                state.Route = route;
                state.LaunchSkips = 0;
                state.Relaunches = 0;
                state.RouteEnd = route[route.Count - 1];
                state.RouteLength = RoadRoute.Length(route);
                state.TransitStartMinutes = GameClock.TotalMinutes();
                state.TransitTotalMinutes = 0f;

                // Realistic style drives natively, straight from the bay - the game's own
                // pathfinding covers the lot approach. The glide is the fallback ladder.
                if (RealisticStyle && TryNativeNavigate(vehicle, state))
                {
                    state.VisibleDrive = true;
                    state.SegIndex = 0;
                    state.SegT = 0f;
                    state.LaunchPos = vehicle.transform.position;
                    state.LaunchedAt = Now;
                }
                else
                {
                    ArmDrive(vehicle, state);
                    state.VisibleDrive = true;
                }

                Report(record, state, "driving to " + BayName(target) + " - " +
                                      (int)state.RouteLength + " m by road.");
                return true;
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Visible drive could not start: " + ex.Message);
                EndVisibleDrive(vehicle, employee, state);
                return false;
            }
        }

        /// <summary>Probe hook: drive an arbitrary van over a route via the mover.</summary>
        internal static bool BeginProbeDrive(LandVehicle vehicle, List<Vector3> route)
        {
            if (vehicle == null || route == null || route.Count < 2) return false;

            // The probe plays by the same claim rules as drivers - two steering sources
            // on one van overwrite each other's transforms every frame.
            if (Claims.TryGetValue(vehicle.Pointer, out string owner) &&
                !string.Equals(owner, "__probe__", StringComparison.OrdinalIgnoreCase))
                return false;

            TripState state = StateFor("__probe__");
            state.Vehicle = vehicle;
            state.ProbeDrive = true;
            state.Route = route;
            state.RouteLength = RoadRoute.Length(route);
            Claims[vehicle.Pointer] = "__probe__";
            // A non-Idle phase keeps ReleaseStaleClaims from freeing the claim mid-probe.
            state.Phase = TripPhase.DrivingToDest;
            ArmDrive(vehicle, state);
            state.VisibleDrive = true;
            return true;
        }

        internal static void EndProbeDrive()
        {
            if (!States.TryGetValue("__probe__", out TripState state)) return;
            EndVisibleDrive(IsAlive(state.Vehicle) ? state.Vehicle : null, null, state);
            States.Remove("__probe__");
            ReleaseClaimBy("__probe__");
        }

        /// <summary>
        /// Place the van at the route's head and hand it to the mod's OWN driver.
        ///
        /// Two rounds of live failures proved the stock agent cannot be trusted to launch:
        /// in physics mode it floors a sleeping drivetrain at full steering lock, and a
        /// hand-forced kinematic launch loses a race against the game's distance manager
        /// flipping the mode back mid-arm. So a visible leg is now moved by the mod every
        /// frame (<see cref="FrameTick"/>), with the game's simulation disarmed for the
        /// duration and re-disarmed each frame. Deterministic; nothing left that can pin.
        /// </summary>
        private static void ArmDrive(LandVehicle vehicle, TripState state)
        {
            List<Vector3> route = state.Route;

            // Ground-snap each node once: graph heights are close, but a van floated on
            // a raw node height reads as parked in the scenery.
            for (int i = 0; i < route.Count; i++) route[i] = GroundSnap(route[i]);
            state.RouteEnd = route[route.Count - 1];

            Vector3 startPoint = route[0];
            Quaternion facing = Quaternion.LookRotation(
                (route[1] - startPoint).normalized, Vector3.up);
            vehicle.SetTransform(startPoint + Vector3.up * 0.3f, facing);

            DisarmSimulation(vehicle);

            state.SegIndex = 0;
            state.SegT = 0f;
            state.DriveSpeed = 0f;
            state.AgentDriving = false;
            state.PinnedSince = 0f;
            state.Relaunches = 0;
            state.LaunchPos = startPoint;
            state.LaunchedAt = Now;

            DriversMod.Verbose("Launch armed: mod-driven, " + route.Count +
                               " node(s) from " + startPoint.ToString("0"));
        }

        /// <summary>Realistic style wanted and available.</summary>
        private static bool RealisticStyle
            => Prefs.DrivingStyle != null &&
               string.Equals(Prefs.DrivingStyle.Value, "realistic",
                             StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// The game's kinematic driving pace knob is a single static, shared by every
        /// vehicle agent, so the speed preference is applied while any driver leg is
        /// being agent-driven and restored when the last one ends. At the default
        /// multiplier of 1 nothing is ever touched. Distant traffic sharing the road
        /// during a scaled leg paces along with it - the trade for not fighting the
        /// agent's own speed logic per frame.
        /// </summary>
        private static float _agentSpeedBase = -1f;

        private static void ApplyAgentSpeedScale()
        {
            try
            {
                float factor = Prefs.SpeedFactor();
                if (_agentSpeedBase < 0f)
                {
                    if (factor == 1f) return;   // nothing to do, nothing to remember
                    _agentSpeedBase = VehicleAgent.KinematicModeSpeedMultiplier;
                }
                VehicleAgent.KinematicModeSpeedMultiplier = _agentSpeedBase * factor;
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not scale agent speed: " + ex.Message);
            }
        }

        private static void RestoreAgentSpeedScale()
        {
            if (_agentSpeedBase < 0f) return;
            foreach (var pair in States)
            {
                TripState other = pair.Value;
                if (other.VisibleDrive && other.AgentDriving) return;   // still needed
            }
            try
            {
                VehicleAgent.KinematicModeSpeedMultiplier = _agentSpeedBase;
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not restore agent speed: " + ex.Message);
            }
            _agentSpeedBase = -1f;
        }

        /// <summary>Would the game run this van under real physics right now (player near)?</summary>
        private static bool WouldRunPhysical(LandVehicle vehicle)
        {
            try { return vehicle.ShouldBePhysicallySimulated(); }
            catch { return true; }   // unknown - assume near; the glide is always safe
        }

        /// <summary>
        /// The real thing: the game's own <c>Navigate()</c>, exactly as its traffic uses
        /// it. The unlock, found by diffing a moving civilian car, is the settings pair
        /// <c>ensureProximityToGraph=true, teleportToGraphIfCalculationFails=true</c> -
        /// without it every request "searches all reachable nodes" and fails, which is the
        /// dead end two whole sessions were built around. With it, A* returns dense
        /// multi-stage paths (226 points where our Dijkstra had 23) and the agent drives
        /// natively - real physics near the player, kinematic far, its own mode swaps,
        /// working throttle. The callback reports failure into the state so the tick can
        /// fall back to the glide without waiting for a pin.
        /// </summary>
        private static bool TryNativeNavigate(LandVehicle vehicle, TripState state)
        {
            try
            {
                VehicleAgent agent = vehicle.Agent;
                if (agent == null) return false;

                // A glide fallback may have left the body hand-frozen; native driving
                // manages its own simulation and needs it back.
                try
                {
                    var rb = vehicle.Rb;
                    if (rb != null) rb.isKinematic = false;
                    vehicle.UpdatePhysicallySimulated(true);
                }
                catch { }

                if (!agent.enabled) agent.enabled = true;
                try { agent.InitializeVehicleData(); } catch { }
                try
                {
                    var flags = agent.Flags;
                    if (flags != null)
                        flags.IgnoreTrafficLights = !(Prefs.StopAtLights != null &&
                                                      Prefs.StopAtLights.Value);
                }
                catch { }
                state.WaitingSince = 0f;
                vehicle.HandbrakeApplied = false;
                vehicle.BrakesApplied = false;

                ApplyAgentSpeedScale();

                var settings = new NavigationSettings
                {
                    endAtRoad = false,
                    ensureProximityToGraph = true,
                    teleportToGraphIfCalculationFails = true,
                };

                state.NativeNavFailed = false;
                state.TrimPathPending = false;
                TripState captured = state;
                var callback = DelegateSupport.ConvertDelegate<VehicleAgent.NavigationCallback>(
                    (Action<VehicleAgent.ENavigationResult>)(result =>
                    {
                        DriversMod.Verbose("Native navigation result: " + result);
                        if (result.ToString().IndexOf("Fail", StringComparison.OrdinalIgnoreCase) >= 0)
                            captured.NativeNavFailed = true;
                        else
                            captured.TrimPathPending = true;
                    }));

                agent.Navigate(state.RouteEnd, settings, callback);

                // The success callback proved unreliable - arm the hairpin trim here
                // and let the frame loop apply it once the fresh path shows up.
                state.TrimPathPending = true;
                state.AgentDriving = true;
                state.PinnedSince = 0f;
                DriversMod.Verbose("Native Navigate issued from " +
                                   vehicle.transform.position.ToString("0") + " toward " +
                                   state.RouteEnd.ToString("0") + ".");
                return true;
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Native Navigate failed to issue: " + ex.Message);
                return false;
            }
        }

        /// <summary>Tick-cadence positional speed; truthful in every drive mode.</summary>
        private static void MeasureSpeed(LandVehicle vehicle, TripState state)
        {
            try
            {
                Vector3 position = vehicle.transform.position;
                if (state.PrevPosAt > 0f && Now > state.PrevPosAt)
                    state.MeasuredSpeed = Vector3.Distance(position, state.PrevPos) /
                                          (Now - state.PrevPosAt);
                state.PrevPos = position;
                state.PrevPosAt = Now;
            }
            catch
            {
                // keep the previous reading
            }
        }

        /// <summary>
        /// Watch an agent-driven leg. A LEGITIMATE wait (red light, obstacle braking) shows
        /// throttle near zero: the agent is choosing to hold, and the no-progress clock is
        /// frozen so the rescue never fires on it. A PIN shows the opposite signature -
        /// throttle commanded high with the van not moving - and after a few seconds the
        /// leg drops back to the glide, which cannot pin, and re-hands-off further along.
        /// </summary>
        private static void WatchAgentDrive(LandVehicle vehicle, TripState state)
        {
            try
            {
                // An agent that released the wheel mid-route (its own stuck logic, an
                // early arrival call) is not waiting for anything - glide the rest.
                bool autoDriving = false;
                try
                {
                    VehicleAgent a = vehicle.Agent;
                    autoDriving = a != null && a.AutoDriving;
                }
                catch { }
                if (!autoDriving)
                {
                    // Stopping near the route's end IS the arrival - leave it be and let
                    // the arrival rules park it. Mid-route, glide the rest.
                    if (Vector3.Distance(vehicle.transform.position, state.RouteEnd) <=
                        NearEndArriveRadius)
                        return;

                    DriversMod.Verbose("The agent released the wheel mid-route - gliding the rest.");
                    ResyncMoverToVehicle(vehicle, state);
                    DisarmSimulation(vehicle);
                    state.AgentDriving = false;
                    state.PinnedSince = 0f;
                    state.LaunchedAt = Now;
                    return;
                }

                float speed = state.MeasuredSpeed;
                float throttle = 0f;
                try { throttle = Mathf.Abs(vehicle.throttleOverride); } catch { }

                if (speed < 0.5f && throttle < 0.3f)
                {
                    // Holding on purpose - waiting is not stalling. But nothing on the
                    // road holds a van for over a minute: past that the "wait" is a
                    // beached agent (watched at the Barn junction: overshot the turn,
                    // throttle idle, would sit forever with the clock frozen).
                    if (state.WaitingSince <= 0f) state.WaitingSince = Now;
                    if (Now - state.WaitingSince > 75f && state.Relaunches < 10)
                    {
                        RescueToGlide(vehicle, state,
                            "Agent idle for 75s - beached, not waiting.");
                        return;
                    }
                    state.BestDistanceAt = Now;
                    state.PinnedSince = 0f;
                    state.PinAnchorAt = 0f;
                    return;
                }
                state.WaitingSince = 0f;

                // Pinned is judged by DISPLACEMENT over a window, not by instantaneous
                // speed: a van rocking against an obstacle while the agent's reverse
                // recovery fights it (watched at the Barn curfew sign) blips over any
                // speed threshold twice a second and the old check never fired. Escaping
                // the anchor by a body length is real movement; anything less inside
                // the window with the throttle working is a pin.
                if (throttle >= 0.3f)
                {
                    Vector3 position = vehicle.transform.position;
                    if (state.PinAnchorAt <= 0f ||
                        Vector3.Distance(position, state.PinAnchor) > 2.5f)
                    {
                        state.PinAnchor = position;
                        state.PinAnchorAt = Now;
                        return;
                    }
                    if (Now - state.PinAnchorAt > 6f && state.Relaunches < 10)
                    {
                        RescueToGlide(vehicle, state,
                            "Drivetrain pinned (throttle " + throttle.ToString("0.0") +
                            ", rocking in place).");
                    }
                    return;
                }

                state.PinnedSince = 0f;
                state.PinAnchorAt = 0f;
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Agent drive watch failed: " + ex.Message);
            }
        }

        /// <summary>Take the wheel off a stuck agent and glide on from here.</summary>
        private static void RescueToGlide(LandVehicle vehicle, TripState state, string why)
        {
            state.Relaunches++;
            DriversMod.Verbose(why + " Gliding on (re-launch " + state.Relaunches + ").");
            try
            {
                VehicleAgent agent = vehicle.Agent;
                if (agent != null)
                {
                    agent.StopNavigating();
                    agent.EndDriving();
                }
            }
            catch { }
            ResyncMoverToVehicle(vehicle, state);
            DisarmSimulation(vehicle);
            state.AgentDriving = false;
            state.PinnedSince = 0f;
            state.PinAnchorAt = 0f;
            state.WaitingSince = 0f;
            state.LaunchedAt = Now;   // schedules the next native handoff
        }

        /// <summary>Point the mover at wherever the vehicle actually is on the route.</summary>
        private static void ResyncMoverToVehicle(LandVehicle vehicle, TripState state)
        {
            List<Vector3> route = state.Route;
            Vector3 position = vehicle.transform.position;
            int nearest = 0;
            float bestSqr = float.MaxValue;
            for (int i = 0; i < route.Count; i++)
            {
                float d = (route[i] - position).sqrMagnitude;
                if (d < bestSqr)
                {
                    bestSqr = d;
                    nearest = i;
                }
            }
            state.SegIndex = Mathf.Min(nearest, route.Count - 2);
            state.SegT = 0f;
            state.DriveSpeed = 0f;
        }

        /// <summary>Kinematic body, no game simulation - the mover owns this vehicle.</summary>
        private static void DisarmSimulation(LandVehicle vehicle)
        {
            try
            {
                var rb = vehicle.Rb;
                if (rb != null && !rb.isKinematic)
                {
                    rb.WakeUp();
                    rb.isKinematic = true;
                }
                if (vehicle.IsPhysicallySimulated) vehicle.IsPhysicallySimulated = false;
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not disarm vehicle simulation: " + ex.Message);
            }
        }

        /// <summary>Road-surface height under a route node, or the node itself.</summary>
        private static Vector3 GroundSnap(Vector3 point)
        {
            try
            {
                UnityEngine.RaycastHit hit;
                if (UnityEngine.Physics.Raycast(point + Vector3.up * 3f, Vector3.down,
                                                out hit, 8f))
                    return new Vector3(point.x, hit.point.y, point.z);
            }
            catch
            {
                // keep the graph height
            }
            return point;
        }

        /// <summary>Metres per second on the open road; reads as unhurried town driving.
        /// Scaled by the DriveSpeedMultiplier preference wherever it is used.</summary>
        private const float CruiseSpeed = 11f;

        /// <summary>
        /// Advance every visibly driven van along its route. Called from the mod's
        /// OnUpdate every frame - driving is the one job here that cannot run at tick
        /// cadence.
        /// </summary>
        internal static void FrameTick()
        {
            if (States.Count == 0) return;
            float dt = UnityEngine.Time.deltaTime;
            if (dt <= 0f || dt > 0.5f) return;

            foreach (var pair in States)
            {
                TripState state = pair.Value;
                if (!state.VisibleDrive || state.Route == null) continue;

                if (state.AgentDriving)
                {
                    // Native driving: the game manages its own physics and mode swaps.
                    if (state.TrimPathPending && TrimPathHairpin(state.Vehicle))
                        state.TrimPathPending = false;
                    continue;
                }
                MoveAlongRoute(state, dt);
            }
        }

        /// <summary>
        /// The road graph's driveway connections can put a hairpin in the computed path:
        /// up into the junction mouth, ~180 degrees back, then off along the street.
        /// Watched at the Barn: the van overshoots the reversal into the trees and
        /// beaches. No car path legitimately reverses direction within a few metres of
        /// launch, so find the reversal tip and widen the cut until what remains is a
        /// corner a van can actually drive.
        /// </summary>
        private static bool TrimPathHairpin(LandVehicle vehicle)
        {
            try
            {
                if (!IsAlive(vehicle)) return true;
                var agent = vehicle.Agent;
                var path = agent != null ? agent.path : null;
                var points = path != null ? path.vectorPath : null;
                if (points == null) return false;   // path not assigned yet - retry
                if (points.Count < 12) return true;

                int count = points.Count;
                var pts = new Vector3[count];
                for (int i = 0; i < count; i++) pts[i] = points[i];

                // A stale path from an earlier leg starts somewhere else entirely -
                // keep retrying until the fresh calculation (starting at the van) lands.
                Vector3 position = vehicle.transform.position;
                if (Vector3.Distance(pts[0], position) > 25f) return false;
                int nearest = 0;
                float bestSqr = float.MaxValue;
                for (int i = 0; i < count; i++)
                {
                    float d = (pts[i] - position).sqrMagnitude;
                    if (d < bestSqr) { bestSqr = d; nearest = i; }
                }
                int floor = Mathf.Max(3, nearest + 3);

                // Look for a direction reversal in the launch stretch only.
                const float ScanArc = 90f;
                float arc = 0f;
                for (int r = floor; r < count - 4 && arc < ScanArc; r++)
                {
                    arc += Vector3.Distance(pts[r - 1], pts[r]);
                    Vector3 dirIn = pts[r] - pts[r - 3];
                    Vector3 dirOut = pts[r + 3] - pts[r];
                    if (dirIn.magnitude < 0.5f || dirOut.magnitude < 0.5f) continue;
                    if (Vector3.Dot(dirIn.normalized, dirOut.normalized) > -0.3f) continue;

                    // Reversal tip found. Widen [a..b] around it until the entry and
                    // exit headings form a corner of at most ~95 degrees.
                    int a = r, b = r;
                    for (int widen = 0; widen < 80; widen++)
                    {
                        Vector3 entry = pts[a] - pts[a - 3];
                        Vector3 exit = pts[b + 3] - pts[b];
                        if (entry.magnitude > 0.5f && exit.magnitude > 0.5f &&
                            Vector3.Dot(entry.normalized, exit.normalized) > -0.1f)
                            break;
                        bool canBack = a > floor;
                        bool canForward = b < count - 5;
                        if (!canBack && !canForward) break;
                        if ((widen % 2 == 0 && canForward) || !canBack) b++;
                        else a--;
                    }
                    // Land the splice on a straight stretch: exiting mid-corner leaves
                    // the van hugging the outside of the bend, aimed at the street
                    // furniture there (watched: the VMS board west of the Barn junction).
                    for (int extend = 0; extend < 12 && b < count - 7; extend++)
                    {
                        Vector3 d1 = pts[b + 3] - pts[b];
                        Vector3 d2 = pts[b + 6] - pts[b + 3];
                        if (d1.magnitude > 0.3f && d2.magnitude > 0.3f &&
                            Vector3.Dot(d1.normalized, d2.normalized) > 0.995f)
                            break;
                        b++;
                    }

                    // And require the drive line itself to be clear: the spliced chord
                    // and the first exit stretch are swept with the van-sized box, and
                    // the exit slides further down the street while either reads
                    // blocked - "straight" alone still sometimes aimed the corner exit
                    // at the curfew sign, close enough for the swing to clip it.
                    for (int extend = 0; extend < 15 && b < count - 5; extend++)
                    {
                        bool clear = SegmentClear(pts[a], pts[b]) &&
                                     SegmentClear(pts[b], pts[a]) &&
                                     SegmentClear(pts[b], pts[Mathf.Min(b + 4, count - 1)]);
                        if (clear) break;
                        b++;
                    }
                    if (b - a < 2) return true;

                    points.RemoveRange(a + 1, b - a - 1);
                    DriversMod.Verbose("Excised a path hairpin: " + (b - a - 1) +
                                       " points near " + pts[r].ToString("0") +
                                       " (corner now " + pts[a].ToString("0") + " -> " +
                                       pts[b].ToString("0") + ").");
                    return true;
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Path hairpin trim failed: " + ex.Message);
            }
            return true;
        }

        private static void MoveAlongRoute(TripState state, float dt)
        {
            try
            {
                LandVehicle vehicle = state.Vehicle;
                if (!IsAlive(vehicle)) return;
                if (state.AgentDriving) return;   // the agent has the wheel
                List<Vector3> route = state.Route;
                if (route.Count < 2 || state.SegIndex >= route.Count - 1) return;

                // Re-assert every frame: the game's distance manager keeps trying to hand
                // the body back to physics, and losing that race once froze a launch solid.
                DisarmSimulation(vehicle);

                // Ease into sharp corners and the final node; cruise otherwise. The player's
                // speed preference scales all of it - corners stay proportionally slower.
                float pace = Prefs.SpeedFactor();
                Vector3 a = route[state.SegIndex];
                Vector3 b = route[state.SegIndex + 1];
                float targetSpeed = CruiseSpeed * pace;
                if (Vector3.Distance(a, b) - state.SegT < 9f)
                {
                    if (state.SegIndex + 2 >= route.Count)
                    {
                        targetSpeed = 4f * pace;
                    }
                    else
                    {
                        float bend = Vector3.Angle(b - a, route[state.SegIndex + 2] - b);
                        if (bend > 60f) targetSpeed = 4f * pace;
                        else if (bend > 25f) targetSpeed = 7f * pace;
                    }
                }
                state.DriveSpeed = Mathf.MoveTowards(state.DriveSpeed, targetSpeed, 6f * pace * dt);

                state.SegT += state.DriveSpeed * dt;
                while (state.SegIndex < route.Count - 1)
                {
                    float segLen = Vector3.Distance(route[state.SegIndex],
                                                    route[state.SegIndex + 1]);
                    if (state.SegT < segLen) break;
                    state.SegT -= segLen;
                    state.SegIndex++;
                }

                Vector3 position;
                Vector3 forward;
                if (state.SegIndex >= route.Count - 1)
                {
                    position = route[route.Count - 1];
                    forward = route[route.Count - 1] - route[route.Count - 2];
                }
                else
                {
                    Vector3 from = route[state.SegIndex];
                    Vector3 to = route[state.SegIndex + 1];
                    float length = Mathf.Max(0.01f, Vector3.Distance(from, to));
                    position = Vector3.Lerp(from, to, state.SegT / length);
                    forward = to - from;
                }

                Transform t = vehicle.transform;
                t.position = position + Vector3.up * 0.3f;
                if (forward.sqrMagnitude > 0.001f)
                    t.rotation = Quaternion.Slerp(t.rotation,
                        Quaternion.LookRotation(forward.normalized, Vector3.up),
                        Mathf.Min(1f, 6f * dt));

                // Realistic style: the glide is only ever a fallback. Offer the wheel back
                // to native driving once things have settled, a few times at most. Never
                // for a probe - nothing minds a probe's agent, so a refused handoff
                // would freeze it mid-route.
                if (RealisticStyle && !state.ProbeDrive &&
                    Now - state.LaunchedAt > 4f &&
                    state.Relaunches < 3 &&
                    Vector3.Distance(position, state.RouteEnd) > 60f)
                {
                    TryNativeNavigate(vehicle, state);
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Frame drive failed: " + ex.Message);
            }
        }

        /// <summary>
        /// The first route node from which a van-sized box swept along the next segment
        /// hits nothing solid. Blocked heads (the Docks Warehouse stub) get skipped so the
        /// van never spawns nose-first into an obstruction.
        /// </summary>
        internal static int PickLaunchIndex(List<Vector3> route)
        {
            if (route == null || route.Count < 2) return 0;
            int limit = Mathf.Min(6, route.Count - 2);
            for (int i = 0; i <= limit; i++)
            {
                if (SegmentClear(route[i], route[i + 1])) return i;
            }
            return 0;   // nothing reads clear - launch from the head; the watch will hop
        }

        /// <summary>
        /// A van-sized box laid along a route segment, floated to body height (0.5-2.3 m,
        /// clear of kerbs below and signage above). Any solid collider inside it makes the
        /// segment a bad place to launch through.
        /// </summary>
        private static bool SegmentClear(Vector3 from, Vector3 to)
        {
            try
            {
                Vector3 direction = to - from;
                direction.y = 0f;
                float length = direction.magnitude;
                if (length < 0.5f) return true;
                direction /= length;

                float span = Mathf.Min(length, 14f);
                Vector3 centre = from + direction * (span * 0.5f) + Vector3.up * 1.4f;
                var rotation = Quaternion.LookRotation(direction, Vector3.up);
                var hits = UnityEngine.Physics.OverlapBox(
                    centre, new Vector3(1.2f, 0.9f, span * 0.5f), rotation);
                if (hits == null) return true;

                for (int i = 0; i < hits.Length; i++)
                {
                    var hit = hits[i];
                    if (hit == null) continue;
                    try { if (hit.isTrigger) continue; } catch { continue; }
                    return false;
                }
                return true;
            }
            catch
            {
                return true;   // an unreadable sweep must not veto the launch
            }
        }

        /// <summary>Stop the drive and let the driver out of the seat.</summary>
        private static void EndVisibleDrive(LandVehicle vehicle, Employee employee, TripState state)
        {
            state.VisibleDrive = false;
            state.Route = null;
            state.AgentDriving = false;
            RestoreAgentSpeedScale();

            // The taxi passenger gets out wherever the drive ends - the arrival
            // teleport only ever moves a player who is not already standing there.
            UnseatPlayer(vehicle, state);

            // The launch forced the van kinematic; give the body back to the game's own
            // distance-based management so nothing stays hand-frozen after the drive.
            try
            {
                if (vehicle != null)
                {
                    var rb = vehicle.Rb;
                    if (rb != null) rb.isKinematic = false;
                    vehicle.UpdatePhysicallySimulated(true);
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not restore vehicle physics: " + ex.Message);
            }
            try
            {
                VehicleAgent agent = vehicle != null ? vehicle.Agent : null;
                if (agent != null)
                {
                    agent.StopNavigating();
                    agent.EndDriving();
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not stop the driving agent: " + ex.Message);
            }
            try
            {
                if (vehicle != null && employee != null) vehicle.RemoveNPCOccupant(employee);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not unseat the driver: " + ex.Message);
            }
        }

        /// <summary>
        /// A visibly driven leg whose trip died (player took the wheel, run stopped, fault).
        /// Stop steering where it stands and put the driver back on the pavement beside it -
        /// the van is on a real road, so there is nothing to restore.
        /// </summary>
        private static void AbandonVisibleDrive(DriverRecord record, Employee employee,
                                                LandVehicle vehicle, TripState state)
        {
            EndVisibleDrive(vehicle, employee, state);
            try
            {
                if (employee != null)
                {
                    var movement = employee.Movement;
                    if (movement != null && vehicle != null)
                        movement.Warp(BesidePoint(null, vehicle, 2.5f));
                    employee.SetVisible(true, true);
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not put the driver beside the stopped van: " + ex.Message);
            }
            Report(record, state, "the drive was called off - the van is parked where it stopped.");
        }

        /// <summary>
        /// Drivers currently handed back to the vanilla behaviour so day-start bookkeeping
        /// (wage collection, shift state) can run. Consulted by the behaviour guard.
        /// </summary>
        private static readonly HashSet<string> LifecycleReleased =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal static bool IsLifecycleReleased(string employeeGuid)
            => LifecycleReleased.Contains(employeeGuid);

        /// <summary>
        /// While the van is being emptied at a foreign bay, its driver waits near that
        /// property's idle area - walking over from the van on arrival, and back to it via
        /// the WalkingToVanHome phase when the leg ends. The idle *points* belong to the
        /// destination's own workers, so the driver stands a couple of metres off the
        /// nearest one and never claims it. A driver already in place who starts moving
        /// off (a stale walk order from the game) is stopped where they stand - the fix
        /// for the old pace-to-the-exit-and-back loop.
        /// </summary>
        private static void KeepDriverAtRest(Employee employee, LoadingDock dock,
                                             LandVehicle vehicle, TripState state)
        {
            if (Now < state.NextKeepBesideAt) return;
            state.NextKeepBesideAt = Now + 1f;

            try
            {
                if (employee == null || vehicle == null) return;
                var movement = employee.Movement;
                if (movement == null) return;

                if (state.RestSpot == Vector3.zero)
                    state.RestSpot = RestSpotFor(dock, vehicle);
                if (state.RestSpot == Vector3.zero) return;

                float distance = Vector3.Distance(employee.transform.position, state.RestSpot);
                if (distance <= 3f)
                {
                    if (movement.IsMoving || movement.HasDestination) movement.Stop();
                    return;
                }

                if (distance <= 7f) return;   // already walking over; let them finish

                movement.SetDestination(state.RestSpot);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not keep the driver at the idle area: " + ex.Message);
            }
        }

        /// <summary>
        /// A step aside from the destination property's nearest idle point - or, when the
        /// property has none, a spot beside the van as before.
        /// </summary>
        private static Vector3 RestSpotFor(LoadingDock dock, LandVehicle vehicle)
        {
            Vector3 from = Vector3.zero;
            try { if (vehicle != null) from = vehicle.transform.position; } catch { }

            try
            {
                BayEntry entry = BayIndex.Find(BayIndex.KeyFor(dock));
                var property = entry != null ? entry.Property : null;
                var points = property != null ? property.EmployeeIdlePoints : null;
                if (points != null)
                {
                    Transform best = null;
                    float bestSqr = float.MaxValue;
                    for (int i = 0; i < points.Length; i++)
                    {
                        Transform point = points[i];
                        if (point == null) continue;
                        float d = (point.position - from).sqrMagnitude;
                        if (d < bestSqr)
                        {
                            bestSqr = d;
                            best = point;
                        }
                    }
                    if (best != null)
                    {
                        // Off to the side, toward the van: the point itself stays free
                        // for the workers whose property this is.
                        Vector3 aside = from - best.position;
                        aside.y = 0f;
                        aside = aside.sqrMagnitude > 0.01f
                            ? aside.normalized * 2f
                            : new Vector3(2f, 0f, 0f);
                        return best.position + aside;
                    }
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("No idle area found for the driver: " + ex.Message);
            }

            return BesidePoint(vehicle != null ? vehicle.CurrentParkingSpot : null, vehicle, 2.5f);
        }

        /// <summary>
        /// Walk the driver NPC over to the van before it departs. Best effort by design: the
        /// planner departs anyway after <see cref="TripPlanner.WalkToVanTimeoutSeconds"/>,
        /// so a driver stuck on a kerb delays a trip, never blocks one.
        /// </summary>
        private static void WalkDriverToVehicle(Employee employee, LandVehicle vehicle, TripState state)
        {
            if (Now < state.NextWalkOrderAt) return;
            state.NextWalkOrderAt = Now + 2.5f;

            try
            {
                if (employee == null || vehicle == null) return;
                var movement = employee.Movement;
                if (movement == null) return;
                movement.SetDestination(BesidePoint(vehicle.CurrentParkingSpot, vehicle, 2.5f));
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not walk the driver to the van: " + ex.Message);
            }
        }

        /// <summary>
        /// Take the van and driver out of the world, or put them back. The vehicle has its own
        /// visibility flag and the NPC has <c>SetVisible</c>; neither needs the GameObject
        /// disabling, which on a FishNet NetworkBehaviour would be asking for trouble.
        /// </summary>
        private static void SetHidden(LandVehicle vehicle, Employee employee, bool hidden)
        {
            try
            {
                // The method, not the IsVisible property - the property was observed doing
                // nothing to the rendered van.
                if (vehicle != null) vehicle.SetVisible(!hidden);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not change vehicle visibility: " + ex.Message);
            }

            // An off-screen leg stashes the van at ground level near the destination
            // (a sky stash used to save mid-transit as an airborne van). Invisible is
            // not enough: with its colliders live it was an invisible roadblock, so
            // they go off for the stash and back on for the world - and with no
            // colliders the body must be frozen too, or gravity drops it through the
            // road. Both are runtime-only state: a save taken mid-stash reloads as an
            // ordinary parked van, and every unhide path runs the symmetric restore.
            try
            {
                var colliders = vehicle != null
                    ? vehicle.GetComponentsInChildren<Collider>(true) : null;
                if (colliders != null)
                {
                    for (int i = 0; i < colliders.Length; i++)
                    {
                        Collider collider = colliders[i];
                        if (collider != null) collider.enabled = !hidden;
                    }
                }
                var rb = vehicle != null ? vehicle.Rb : null;
                if (rb != null) rb.isKinematic = hidden;
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not toggle vehicle colliders: " + ex.Message);
            }

            try
            {
                if (employee != null) employee.SetVisible(!hidden, true);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not change driver visibility: " + ex.Message);
            }
        }

        /// <summary>
        /// A travelling van leaves the world: renderers off via the game's own SetVisible,
        /// parked high above its bay via the networked SetTransform. Not under the map -
        /// the game's out-of-bounds recovery was observed fishing it back out and dropping
        /// it in mid-air over the bay. Physics is left to the game's own management
        /// (UpdatePhysicallySimulated); hand-freezing the rigidbody is what caused the
        /// floaty arrivals.
        /// </summary>
        private static void Stash(LandVehicle vehicle, TripState state)
        {
            try
            {
                state.StashedFrom = vehicle.transform.position;
                // On the ground at the destination-side road node, not 250 m in the sky:
                // a game save taken mid-transit (sleeping through a leg is the designed
                // flow) captured the airborne position into the vanilla save, which a
                // reload then dropped from height. A ground stash saves as an ordinarily
                // parked van and reads sanely even with the mod removed.
                Vector3? roadSpot = RoadRoute.NearestNodePosition(state.Target);
                Vector3 spot = roadSpot.HasValue
                    ? GroundSnap(roadSpot.Value) + Vector3.up * 0.3f
                    : state.StashedFrom + Vector3.up * 250f;   // no roads: old behaviour
                vehicle.SetTransform(spot, vehicle.transform.rotation);
                vehicle.UpdatePhysicallySimulated(true);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not stash the travelling van: " + ex.Message);
            }
        }

        /// <summary>Let the game re-decide how to simulate the van where it now stands.</summary>
        private static void Unstash(LandVehicle vehicle, TripState state)
        {
            try
            {
                if (vehicle != null) vehicle.UpdatePhysicallySimulated(true);
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not restore the van's physics: " + ex.Message);
            }
        }

        /// <summary>
        /// A leg that dies mid-transit (run stopped, taxi cancelled, repeated failures) must
        /// never leave the van under the map. It reappears at the bay it left - or, failing
        /// even that, exactly where it was stashed.
        /// </summary>
        private static void RestoreFromTransit(DriverRecord record, Employee employee,
                                               LandVehicle vehicle, TripState state)
        {
            if (!state.Hidden) return;
            if (vehicle == null)
            {
                state.Hidden = false;   // nothing to restore
                return;
            }

            try
            {
                LoadingDock home = BayIndex.Resolve(state.DepartedBay);
                ParkingSpot spot = FreeSpot(home, vehicle);
                if (spot != null && spot.AlignmentPoint != null)
                {
                    vehicle.AlignTo(spot.AlignmentPoint, spot.Alignment, true);
                    spot.SetOccupant(vehicle);
                    vehicle.CurrentParkingLot = spot.ParentLot;
                    vehicle.CurrentParkingSpot = spot;
                    home.RefreshOccupant();
                }
                else
                {
                    vehicle.SetTransform(state.StashedFrom, vehicle.transform.rotation);
                }

                Unstash(vehicle, state);
                SetHidden(vehicle, employee, false);
                // Only a completed restore clears the flag: cleared up front, one thrown
                // interop call left the van invisible in the sky with nothing retrying.
                state.Hidden = false;
                Report(record, state, "the trip was called off - the van is back at " +
                                      (spot != null ? BayName(home) : "where it left from") + ".");
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Could not bring an aborted trip's van back (will retry): " +
                                ex.Message);
            }
        }

        private static void Park(DriverRecord record, Employee employee, LandVehicle vehicle,
                                 DriverRun run, TripDecision decision, TripState state)
        {
            if (vehicle == null) return;

            bool outbound = decision.Phase == TripPhase.ArrivingAtDest;
            if (run == null) return;

            LoadingDock target = BayIndex.Resolve(outbound ? run.Destination : run.Source);
            ParkingSpot spot = FreeSpot(target, vehicle);
            if (target == null || spot == null) return;

            try
            {
                EndVisibleDrive(vehicle, employee, state);

                // Align and claim the spot directly rather than going through ParkData: this
                // is the same pair of operations, without depending on a save-data shape.
                if (spot.AlignmentPoint != null) vehicle.AlignTo(spot.AlignmentPoint, spot.Alignment, true);
                spot.SetOccupant(vehicle);
                vehicle.CurrentParkingLot = spot.ParentLot;
                vehicle.CurrentParkingSpot = spot;

                // Let the dock notice its new occupant straight away rather than at its own pace.
                Unstash(vehicle, state);
                SetHidden(vehicle, employee, false);
                state.Hidden = false;

                target.RefreshOccupant();

                // The driver rode the van, so their body belongs beside it - without this
                // they reappear standing at the bay they left from.
                WarpDriverBeside(employee, spot, vehicle);

                if (outbound && record.TaxiTarget.IsSet)
                {
                    bool rode = record.TaxiRideAlong;
                    record.ClearTaxi();
                    if (rode) TeleportPlayerBeside(spot, vehicle);
                    // A finished taxi ends the trip - straight back to rest. Left in
                    // ArrivingAtDest, the next tick (taxi flag already cleared) read
                    // "parked at the destination with cargo" against the REAL run and
                    // phantom-unloaded for three minutes before boomeranging home.
                    state.Phase = TripPhase.Idle;
                    state.PhaseEnteredAt = Now;
                    state.CargoChangedAt = Now;
                    Report(record, state, "taxi - arrived at " + BayName(target));
                }
                else
                {
                    // A cargo leg reaching its destination is the intro quest's last step.
                    if (outbound) DriverIntroQuest.NotifyDelivered();
                    Report(record, state, "parked at " + BayName(target));
                }
            }
            catch (Exception ex)
            {
                Fail(record, state, "could not park: " + ex.Message);
            }
        }

        /// <summary>Put the driver NPC next to the van it just parked.</summary>
        private static void WarpDriverBeside(Employee employee, ParkingSpot spot, LandVehicle vehicle)
        {
            try
            {
                if (employee == null) return;
                var movement = employee.Movement;
                if (movement == null) return;
                movement.Warp(BesidePoint(spot, vehicle, 2.5f));
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not warp the driver: " + ex.Message);
            }
        }

        /// <summary>Seat the local player as a passenger for a visible ride-along taxi.</summary>
        private static void SeatPlayerInVan(LandVehicle vehicle, TripState state)
        {
            try
            {
                var player = Il2CppScheduleOne.PlayerScripts.Player.Local;
                var seats = vehicle != null ? vehicle.Seats : null;
                if (player == null || seats == null) return;
                for (int i = 0; i < seats.Length; i++)
                {
                    var seat = seats[i];
                    if (seat == null || seat.isDriverSeat || seat.isOccupied) continue;
                    player.EnterVehicle(vehicle, seat);
                    state.PlayerRiding = true;
                    DriversMod.Verbose("Player seated for the taxi ride.");
                    return;
                }
                DriversMod.Verbose("No free passenger seat - the player arrives by teleport instead.");
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not seat the player: " + ex.Message +
                                   " - they arrive by teleport instead.");
            }
        }

        /// <summary>Let the taxi passenger out beside wherever the van now stands.</summary>
        private static void UnseatPlayer(LandVehicle vehicle, TripState state)
        {
            if (!state.PlayerRiding) return;
            state.PlayerRiding = false;
            try
            {
                var player = Il2CppScheduleOne.PlayerScripts.Player.Local;
                if (player == null || vehicle == null || !vehicle.LocalPlayerIsInVehicle) return;
                player.ExitVehicle(vehicle.GetClosestExitPoint(vehicle.transform.position));
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Could not unseat the player: " + ex.Message);
            }
        }

        /// <summary>Put the player next to the van at the end of a ride-along taxi.</summary>
        private static void TeleportPlayerBeside(ParkingSpot spot, LandVehicle vehicle)
        {
            try
            {
                var movement = UnityEngine.Object.FindObjectOfType<
                    Il2CppScheduleOne.PlayerScripts.PlayerMovement>();
                if (movement == null)
                {
                    DriversMod.Warn("Taxi arrived, but the player could not be moved.");
                    return;
                }
                // A player who rode along visibly is already standing at the van -
                // the teleport is only for the off-screen (or converted) ride.
                Vector3 point = BesidePoint(spot, vehicle, 3.5f);
                if (Vector3.Distance(movement.transform.position, point) < 30f) return;
                movement.Teleport(point, false);
            }
            catch (Exception ex)
            {
                DriversMod.Warn("Taxi arrived, but moving the player failed: " + ex.Message);
            }
        }

        /// <summary>A spot beside the parked van rather than inside it.</summary>
        private static Vector3 BesidePoint(ParkingSpot spot, LandVehicle vehicle, float metres)
        {
            Transform anchor = spot != null ? spot.AlignmentPoint : null;
            if (anchor != null) return anchor.position + anchor.right * metres + Vector3.up * 0.5f;
            if (vehicle != null)
                return vehicle.transform.position + vehicle.transform.right * metres + Vector3.up * 0.5f;
            return Vector3.zero;
        }

        private static void Recover(DriverRecord record, LandVehicle vehicle, TripState state, string why)
        {
            try
            {
                VehicleAgent agent = vehicle != null ? vehicle.Agent : null;
                if (agent != null)
                {
                    agent.StopNavigating();
                    agent.EndDriving();
                }
            }
            catch
            {
                // best effort
            }
            Fail(record, state, why);
        }

        private static void Fail(DriverRecord record, TripState state, string why)
        {
            state.Failures++;
            state.CooldownUntil = Now + CooldownSeconds;
            state.DriveAttempts = 0;
            state.Target = Vector3.zero;
            DriversMod.Log(record.DisplayName + ": " + why +
                           " (failure " + state.Failures + " of " + TripPlanner.MaxConsecutiveFailures + ")");
        }

        private static void Report(DriverRecord record, TripState state, string message)
        {
            string key = record.EmployeeGuid + "|" + state.Phase + "|" + message;
            if (LastReported.TryGetValue(key, out float when) && Now - when < 30f) return;
            LastReported[key] = Now;
            DriversMod.Log(record.DisplayName + ": " + message);
        }

        private static readonly Dictionary<string, float> LastReported = new Dictionary<string, float>();

        // ------------------------------------------------------------------ helpers

        /// <summary>
        /// Time.time, deliberately not realtimeSinceStartup: realtime keeps advancing
        /// while the player loop is suspended (alt-tab without runInBackground, OS
        /// sleep, pause), so every stall clock saw phantom minutes on resume and, e.g.,
        /// an alt-tab during an unload sent the van home full - the boomerang again.
        /// Time.time only advances with frames (resume jump capped by maximumDeltaTime).
        /// </summary>
        private static float Now => UnityEngine.Time.time;

        private static TripState StateFor(string guid)
        {
            if (States.TryGetValue(guid, out TripState state)) return state;
            state = new TripState { Phase = TripPhase.Idle, PhaseEnteredAt = Now, CargoChangedAt = Now };
            States[guid] = state;
            return state;
        }

        private static string BayName(LoadingDock dock)
            => dock != null ? BayIndex.Label(BayIndex.KeyFor(dock)) : "the bay";

        /// <summary>Owned vehicles by GUID string, rebuilt lazily; wrappers die with scenes.</summary>
        private static readonly Dictionary<string, LandVehicle> VehicleByGuid =
            new Dictionary<string, LandVehicle>(StringComparer.OrdinalIgnoreCase);
        private static float _nextVehicleScanAt;

        /// <summary>
        /// The van this driver drives: the one explicitly assigned to them, wherever it
        /// stands. Assignment replaced two earlier designs - "the source bay chooses" and
        /// then "the source bay only" - both of which drafted whatever the player happened
        /// to park there. The planner still only acts on the van at the run's own bays;
        /// elsewhere the driver reports its location and holds.
        /// </summary>
        internal static LandVehicle AssignedVehicle(DriverRecord record)
        {
            if (record == null || string.IsNullOrEmpty(record.VehicleGuid)) return null;

            if (VehicleByGuid.TryGetValue(record.VehicleGuid, out LandVehicle cached) &&
                IsAlive(cached))
                return cached;

            // Rebuild at most every few seconds: a sold or despawned van stays "missing"
            // until then, which only softens the reason text briefly.
            if (Now < _nextVehicleScanAt) return null;
            _nextVehicleScanAt = Now + 5f;
            RebuildVehicleIndex();

            return VehicleByGuid.TryGetValue(record.VehicleGuid, out cached) && IsAlive(cached)
                ? cached : null;
        }

        private static void RebuildVehicleIndex()
        {
            VehicleByGuid.Clear();
            try
            {
                var vehicles = UnityEngine.Object.FindObjectsOfType<LandVehicle>();
                if (vehicles == null) return;
                for (int i = 0; i < vehicles.Length; i++)
                {
                    LandVehicle vehicle = vehicles[i];
                    if (vehicle == null) continue;
                    try
                    {
                        if (!vehicle.IsPlayerOwned) continue;
                        VehicleByGuid[vehicle.GUID.ToString()] = vehicle;
                    }
                    catch
                    {
                        // skip the unreadable one
                    }
                }
            }
            catch (Exception ex)
            {
                DriversMod.Verbose("Vehicle index rebuild failed: " + ex.Message);
            }
        }

        /// <summary>Every owned vehicle, for assignment pickers. Freshly indexed.</summary>
        internal static List<KeyValuePair<string, LandVehicle>> OwnedVehicles()
        {
            _nextVehicleScanAt = 0f;
            RebuildVehicleIndex();
            var list = new List<KeyValuePair<string, LandVehicle>>();
            foreach (var pair in VehicleByGuid) list.Add(pair);
            list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            return list;
        }

        /// <summary>
        /// Which van this driver is working with right now.
        ///
        /// At rest, the assignment decides - reassign and the driver takes the new van from
        /// their next idle moment. Once moving, the van they took stays theirs for the rest
        /// of the trip, so a mid-trip reassignment cannot orphan a moving vehicle.
        /// </summary>
        private static LandVehicle PickVehicle(TripState state, DriverRecord record)
        {
            LandVehicle assigned = AssignedVehicle(record);

            if (state.Phase == TripPhase.Idle)
            {
                state.Vehicle = assigned;
                return assigned;
            }

            LandVehicle remembered = IsAlive(state.Vehicle) ? state.Vehicle : null;
            if (remembered != null) return remembered;

            state.Vehicle = assigned;
            return assigned;
        }

        private static bool IsAlive(LandVehicle vehicle)
        {
            if (vehicle == null) return false;
            try
            {
                // Touching a member is the only reliable liveness test for an interop wrapper
                // whose native object may already have been destroyed.
                return vehicle.transform != null;
            }
            catch
            {
                return false;
            }
        }

    }
}




