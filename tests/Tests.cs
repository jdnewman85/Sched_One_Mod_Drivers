using System;
using System.Collections.Generic;
using Drivers;

internal static class Tests
{
    private static int _passed;
    private static int _failed;

    private static int Main()
    {
        TripGuards();
        TripIdleAndReloadRecovery();
        TripWalkToVan();
        TripOutbound();
        TripVisibleDrive();
        TripUnloadStall();
        TripReturn();
        TripHysteresis();
        TripDeliveryRightOfWay();
        TripThresholdHint();
        BayRefModel();
        RunModel();
        RosterJsonV2();
        RosterMigrationV1();

        Console.WriteLine();
        Console.WriteLine(_failed == 0
            ? _passed + " passed."
            : _passed + " passed, " + _failed + " FAILED.");
        return _failed == 0 ? 0 : 1;
    }

    // ---------------------------------------------------------------- planner

    /// <summary>A healthy driver sitting loaded at the source bay. Tests bend one field.</summary>
    private static TripSnapshot Loaded() => new TripSnapshot
    {
        RouteConfigured = true,
        SourceBayResolved = true,
        DestBayResolved = true,
        VehicleAssigned = true,
        VehicleExists = true,
        PlayerInVehicle = false,
        DriverCanWork = true,
        VehicleAtSourceBay = true,
        VehicleAtDestBay = false,
        VehicleUnparked = false,
        CargoUnits = 20,
        DepartThreshold = 20,
        ReturnThreshold = 0,
        SourceBayHasFreeSpot = true,
        DestBayHasFreeSpot = true,
        NavActive = false,
        NavStuck = false,
        DistanceToTargetLot = 500f,
        ArrivalRadius = 25f,
        ParkAttemptRadius = 70f,
        TransitMinutesElapsed = 0f,
        TransitMinutesTotal = 360f,
        SecondsInPhase = 1f,
        SecondsSinceCargoChanged = 1f,
        SecondsSinceNavIssued = 999f,
        SecondsSinceProgress = 0f,
        CooldownActive = false,
        ConsecutiveFailures = 0,
        SourceHandlerRouteExists = true,
        DestHandlerRouteExists = true,
    };

    private static void TripGuards()
    {
        TripSnapshot s = Loaded();
        s.RouteConfigured = false;
        Check("unconfigured run aborts", TripPlanner.Next(TripPhase.Idle, s).Action, TripAction.Abort);
        Check("unconfigured run reads as absent",
            TripPlanner.Next(TripPhase.Idle, s).Reason.Contains("no run set up"), true);

        // A paused run is reported as paused, with the way to resume it - not as missing.
        s = Loaded();
        s.RouteConfigured = false;
        s.RunPaused = true;
        TripDecision paused = TripPlanner.Next(TripPhase.Idle, s);
        Check("paused run still aborts the trip", paused.Action, TripAction.Abort);
        Check("paused run says it is paused", paused.Reason.Contains("paused"), true);

        s = Loaded();
        s.DestBayResolved = false;
        Check("missing destination bay aborts",
            TripPlanner.Next(TripPhase.DrivingToDest, s).Action, TripAction.Abort);

        s = Loaded();
        s.VehicleExists = false;
        Check("vanished vehicle aborts", TripPlanner.Next(TripPhase.DrivingToDest, s).Action, TripAction.Abort);

        // No van assigned at all is its own message, pointing at the assignment controls.
        s = Loaded();
        s.VehicleAssigned = false;
        TripDecision unassigned = TripPlanner.Next(TripPhase.Idle, s);
        Check("unassigned van aborts", unassigned.Action, TripAction.Abort);
        Check("unassigned van points at the clipboard", unassigned.Reason.Contains("clipboard"), true);

        // The player taking their own van back must win, from any phase.
        s = Loaded();
        s.PlayerInVehicle = true;
        Check("player at the wheel aborts", TripPlanner.Next(TripPhase.DrivingToDest, s).Action, TripAction.Abort);
        Check("player at the wheel says so",
            TripPlanner.Next(TripPhase.DrivingToDest, s).Reason.Contains("you are driving"), true);

        s = Loaded();
        s.ConsecutiveFailures = 3;
        TripDecision d = TripPlanner.Next(TripPhase.Idle, s);
        Check("repeated failure faults", d.Phase, TripPhase.Faulted);
        Check("faulting waits", d.Action, TripAction.Wait);

        // Faulted is sticky: only a manual restart clears it.
        s = Loaded();
        Check("faulted stays faulted", TripPlanner.Next(TripPhase.Faulted, s).Phase, TripPhase.Faulted);

        s = Loaded();
        s.DriverCanWork = false;
        d = TripPlanner.Next(TripPhase.DrivingToDest, s);
        Check("off-shift driver waits", d.Action, TripAction.Wait);
        Check("off-shift driver holds its phase", d.Phase, TripPhase.DrivingToDest);

        s = Loaded();
        s.CooldownActive = true;
        Check("cooldown waits", TripPlanner.Next(TripPhase.Idle, s).Action, TripAction.Wait);
    }

    private static void TripIdleAndReloadRecovery()
    {
        // Departure begins with the driver walking over to the van, not with the van moving.
        TripSnapshot s = Loaded();
        TripDecision d = TripPlanner.Next(TripPhase.Idle, s);
        Check("loaded van starts the departure walk", d.Action, TripAction.WalkToVehicle);
        Check("loaded van enters WalkingToVan", d.Phase, TripPhase.WalkingToVan);

        s = Loaded();
        s.CargoUnits = 7;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("under threshold waits", d.Action, TripAction.Wait);
        Check("under threshold reports the count", d.Reason.Contains("7/20"), true);

        // No phase is persisted, so Idle has to reconstruct the trip from the world alone.
        // A van away from both bays is REPORTED, never fetched: the player may have
        // borrowed their driver's van, and it must not drive off from under them.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.CargoUnits = 12;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("cargo away from both bays holds", d.Action, TripAction.Wait);
        Check("holding away stays Idle", d.Phase, TripPhase.Idle);
        Check("holding away says where to put the van", d.Reason.Contains("bring it"), true);

        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 12;
        Check("cargo at the destination waits to unload",
            TripPlanner.Next(TripPhase.Idle, s).Phase, TripPhase.Unloading);

        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 0;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("empty at the destination heads home", d.Phase, TripPhase.WalkingToVanHome);
        Check("heading home walks to the van first", d.Action, TripAction.WalkToVehicle);

        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.CargoUnits = 0;
        Check("empty away from both bays also holds",
            TripPlanner.Next(TripPhase.Idle, s).Action, TripAction.Wait);

        // A missing handler route explains the wait but never blocks it.
        s = Loaded();
        s.CargoUnits = 0;
        s.SourceHandlerRouteExists = false;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("missing handler route still only waits", d.Action, TripAction.Wait);
        Check("missing handler route is explained", d.Reason.Contains("no handler"), true);

        // ...and it must not block a loaded van from leaving.
        s = Loaded();
        s.SourceHandlerRouteExists = false;
        Check("missing handler route does not block departure",
            TripPlanner.Next(TripPhase.Idle, s).Action, TripAction.WalkToVehicle);
    }

    private static void TripWalkToVan()
    {
        // The walk holds until the driver reaches the van...
        TripSnapshot s = Loaded();
        TripDecision d = TripPlanner.Next(TripPhase.WalkingToVan, s);
        Check("walking driver keeps walking", d.Action, TripAction.WalkToVehicle);
        Check("walking driver stays in WalkingToVan", d.Phase, TripPhase.WalkingToVan);

        // ...then the van pulls out.
        s = Loaded();
        s.DriverBesideVehicle = true;
        d = TripPlanner.Next(TripPhase.WalkingToVan, s);
        Check("driver at the van unparks", d.Action, TripAction.Unpark);
        Check("driver at the van enters Departing", d.Phase, TripPhase.Departing);

        // The walk is presentation: a driver who cannot get there must never stall a trip.
        s = Loaded();
        s.SecondsInPhase = TripPlanner.WalkToVanTimeoutSeconds + 1f;
        d = TripPlanner.Next(TripPhase.WalkingToVan, s);
        Check("overlong walk departs anyway", d.Action, TripAction.Unpark);
        Check("overlong walk explains itself", d.Reason.Contains("anyway"), true);

        // Same shape on the way home.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 0;
        s.DriverBesideVehicle = true;
        d = TripPlanner.Next(TripPhase.WalkingToVanHome, s);
        Check("home walk completes into DepartingHome", d.Phase, TripPhase.DepartingHome);
        Check("home walk completion unparks", d.Action, TripAction.Unpark);
    }

    private static void TripOutbound()
    {
        TripSnapshot s = Loaded();
        Check("departing waits while still parked",
            TripPlanner.Next(TripPhase.Departing, s).Action, TripAction.Wait);

        s.VehicleUnparked = true;
        TripDecision d = TripPlanner.Next(TripPhase.Departing, s);
        Check("unparked starts driving", d.Action, TripAction.Drive);
        Check("unparked enters DrivingToDest", d.Phase, TripPhase.DrivingToDest);

        s = Loaded();
        s.SecondsInPhase = 11f;
        d = TripPlanner.Next(TripPhase.Departing, s);
        Check("stuck in the bay recovers", d.Action, TripAction.Recover);
        Check("stuck in the bay returns to Idle", d.Phase, TripPhase.Idle);

        // A leg is a timed absence now, not a driven route: the game's vehicle pathfinder never
        // completed a single request in a whole session, so the van and driver leave the world
        // for the journey and reappear at the far end. The clock is the game's, in minutes.
        s = Loaded();
        s.VehicleUnparked = true;
        s.TransitMinutesTotal = 360f;
        s.TransitMinutesElapsed = 90f;
        TripDecision midway = TripPlanner.Next(TripPhase.DrivingToDest, s);
        Check("mid-journey waits", midway.Action, TripAction.Wait);
        Check("mid-journey stays in transit", midway.Phase, TripPhase.DrivingToDest);
        Check("mid-journey reports time left", midway.Reason.Contains("4h 30m out"), true);

        // The countdown is bucketed (30 min over an hour out, 10 min under) so the logged
        // reason does not change - and get logged - every game-minute.
        s.TransitMinutesElapsed = 85f;
        Check("countdown rounds up to its bucket",
            TripPlanner.Next(TripPhase.DrivingToDest, s).Reason.Contains("5h 0m out"), true);
        s.TransitMinutesElapsed = 355f;
        Check("short countdown uses ten-minute buckets",
            TripPlanner.Next(TripPhase.DrivingToDest, s).Reason.Contains("10m out"), true);

        s.TransitMinutesElapsed = 360f;
        TripDecision landed = TripPlanner.Next(TripPhase.DrivingToDest, s);
        Check("journey time elapsed arrives", landed.Action, TripAction.Park);
        Check("journey time elapsed enters ArrivingAtDest", landed.Phase, TripPhase.ArrivingAtDest);
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        Check("parked at the destination unloads",
            TripPlanner.Next(TripPhase.ArrivingAtDest, s).Phase, TripPhase.Unloading);

        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.DestBayHasFreeSpot = false;
        d = TripPlanner.Next(TripPhase.ArrivingAtDest, s);
        Check("no free spot waits", d.Action, TripAction.Wait);
        Check("no free spot says why", d.Reason.Contains("bay spot to free up"), true);
    }

    private static void TripVisibleDrive()
    {
        // A visibly driven leg arrives by distance, not by the clock.
        TripSnapshot s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleUnparked = true;
        s.VisibleDriveActive = true;
        s.TransitMinutesElapsed = 0f;
        TripDecision d = TripPlanner.Next(TripPhase.DrivingToDest, s);
        Check("visible drive underway waits", d.Action, TripAction.Wait);
        Check("visible drive ignores the transit clock", d.Phase, TripPhase.DrivingToDest);

        s.VisibleDriveArrived = true;
        d = TripPlanner.Next(TripPhase.DrivingToDest, s);
        Check("visible arrival parks", d.Action, TripAction.Park);
        Check("visible arrival enters ArrivingAtDest", d.Phase, TripPhase.ArrivingAtDest);

        // A blocked road converts the leg to the timed absence rather than stranding it.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleUnparked = true;
        s.VisibleDriveActive = true;
        s.SecondsSinceProgress = TripPlanner.VisibleDriveStallSeconds + 1f;
        d = TripPlanner.Next(TripPhase.DrivingToDest, s);
        Check("stalled visible drive re-issues Drive", d.Action, TripAction.Drive);
        Check("stalled visible drive stays in its phase", d.Phase, TripPhase.DrivingToDest);
        Check("stalled visible drive says why", d.Reason.Contains("off-screen"), true);

        s.SecondsSinceProgress = 0f;
        s.NavStuck = true;
        Check("stuck agent also converts off-screen",
            TripPlanner.Next(TripPhase.DrivingToDest, s).Action, TripAction.Drive);

        // A van creeping forward a metre at a time resets the progress clock forever;
        // the phase-time ceiling still ends the leg.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleUnparked = true;
        s.VisibleDriveActive = true;
        s.SecondsSinceProgress = 1f;
        s.SecondsInPhase = TripPlanner.VisibleDriveMaxSeconds + 1f;
        Check("overlong visible drive converts off-screen",
            TripPlanner.Next(TripPhase.DrivingToDest, s).Action, TripAction.Drive);

        // Return leg, same rules.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.CargoUnits = 0;
        s.VisibleDriveActive = true;
        s.VisibleDriveArrived = true;
        Check("visible return arrival parks",
            TripPlanner.Next(TripPhase.DrivingToSource, s).Phase, TripPhase.ArrivingAtSource);
    }

    private static void TripUnloadStall()
    {
        TripSnapshot s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 12;
        Check("cargo remaining keeps waiting",
            TripPlanner.Next(TripPhase.Unloading, s).Action, TripAction.Wait);

        s.CargoUnits = 0;
        TripDecision d = TripPlanner.Next(TripPhase.Unloading, s);
        Check("emptied van heads home", d.Phase, TripPhase.WalkingToVanHome);
        Check("heading home boards the van first", d.Action, TripAction.WalkToVehicle);

        // The safety net: a van must never be abandoned at a far bay because nothing came to
        // empty it. It goes home with the cargo rather than sitting there forever.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 12;
        s.SecondsSinceCargoChanged = 181f;
        d = TripPlanner.Next(TripPhase.Unloading, s);
        Check("stalled unload gives up and goes home", d.Phase, TripPhase.WalkingToVanHome);
        Check("stalled unload explains itself", d.Reason.Contains("nothing has unloaded me"), true);

        s.DestHandlerRouteExists = false;
        Check("stalled unload names the missing handler route",
            TripPlanner.Next(TripPhase.Unloading, s).Reason.Contains("no handler"), true);

        // A partial unload counts as progress and must reset the stall clock, which the glue
        // does â€” so just below the limit we keep waiting.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 12;
        s.SecondsSinceCargoChanged = 179f;
        Check("stall clock just under the limit keeps waiting",
            TripPlanner.Next(TripPhase.Unloading, s).Action, TripAction.Wait);
    }

    private static void TripReturn()
    {
        TripSnapshot s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 0;
        s.VehicleUnparked = true;
        Check("departing home starts the return drive",
            TripPlanner.Next(TripPhase.DepartingHome, s).Phase, TripPhase.DrivingToSource);

        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.CargoUnits = 0;
        s.TransitMinutesElapsed = s.TransitMinutesTotal;
        Check("arriving home parks", TripPlanner.Next(TripPhase.DrivingToSource, s).Phase,
            TripPhase.ArrivingAtSource);

        s = Loaded();
        s.CargoUnits = 0;
        TripDecision d = TripPlanner.Next(TripPhase.ArrivingAtSource, s);
        Check("home again goes idle", d.Phase, TripPhase.Idle);
        Check("home again waits", d.Action, TripAction.Wait);

        // A non-zero return threshold means "close enough to empty".
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 2;
        s.ReturnThreshold = 2;
        Check("at the return threshold heads home",
            TripPlanner.Next(TripPhase.Unloading, s).Phase, TripPhase.WalkingToVanHome);
    }

    private static void TripHysteresis()
    {
        // Once committed, a van that dips below the departure threshold because a handler took
        // something back must not turn around. Departure is only ever decided in Idle.
        TripSnapshot s = Loaded();
        s.VehicleUnparked = true;
        s.CargoUnits = 19;
        s.NavActive = true;
        TripDecision d = TripPlanner.Next(TripPhase.DrivingToDest, s);
        Check("dipping under threshold mid-leg does not turn back", d.Phase, TripPhase.DrivingToDest);
        Check("dipping under threshold mid-leg keeps driving", d.Action, TripAction.Wait);

        // Arrival is now a clock, not a distance. A van part-way through its journey must not
        // be pulled back by cargo dipping under the departure threshold — departure is only
        // ever decided in Idle.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.TransitMinutesTotal = 360f;
        s.TransitMinutesElapsed = 359.9f;
        Check("just short of the journey time keeps going",
            TripPlanner.Next(TripPhase.DrivingToDest, s).Phase, TripPhase.DrivingToDest);

        // A bay that is occupied when the van turns up means waiting out of sight rather than
        // materialising on top of whatever is already parked there.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.DestBayHasFreeSpot = false;
        TripDecision blocked = TripPlanner.Next(TripPhase.ArrivingAtDest, s);
        Check("occupied bay keeps the van away", blocked.Action, TripAction.Wait);
        Check("occupied bay stays in the arriving phase", blocked.Phase, TripPhase.ArrivingAtDest);
    }

    private static void TripDeliveryRightOfWay()
    {
        // A loaded van never sets off while a delivery is using the destination bay; it holds
        // at the source where the player can still see and reach it.
        TripSnapshot s = Loaded();
        s.DestBayDeliveryActive = true;
        TripDecision d = TripPlanner.Next(TripPhase.Idle, s);
        Check("loaded van holds while a delivery uses the destination", d.Action, TripAction.Wait);
        Check("holding stays in Idle", d.Phase, TripPhase.Idle);
        Check("holding says why", d.Reason.Contains("delivery"), true);

        // A delivery bound for the bay the van is sitting in gets the bay: with anything
        // aboard the driver simply takes the trip early.
        s = Loaded();
        s.CargoUnits = 3;                 // below the departure threshold of 20
        s.SourceBayDeliveryActive = true;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("delivery inbound to the source bay departs early", d.Action, TripAction.WalkToVehicle);
        Check("early departure starts the walk", d.Phase, TripPhase.WalkingToVan);
        Check("early departure says why", d.Reason.Contains("way for a delivery"), true);

        // An empty van cannot usefully vacate; it stays and the reason explains the delivery.
        s = Loaded();
        s.CargoUnits = 0;
        s.SourceBayDeliveryActive = true;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("empty van stays put despite the delivery", d.Action, TripAction.Wait);
        Check("empty van's reason mentions the delivery", d.Reason.Contains("delivery"), true);

        // Never materialise into a bay a delivery is using or heading for — even if a parking
        // spot is technically free right now.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.DestBayDeliveryActive = true;
        s.DestBayHasFreeSpot = true;
        d = TripPlanner.Next(TripPhase.ArrivingAtDest, s);
        Check("arrival waits out an active delivery", d.Action, TripAction.Wait);
        Check("arrival stays in the arriving phase", d.Phase, TripPhase.ArrivingAtDest);

        // ...including on the very tick the journey completes: the arrival decision must
        // route through the same guards, not park directly.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.DestBayDeliveryActive = true;
        s.TransitMinutesElapsed = s.TransitMinutesTotal;
        d = TripPlanner.Next(TripPhase.DrivingToDest, s);
        Check("the arrival tick itself yields to a delivery", d.Action, TripAction.Wait);

        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VisibleDriveActive = true;
        s.VisibleDriveArrived = true;
        s.DestBayDeliveryActive = true;
        Check("a visible arrival also yields to a delivery",
            TripPlanner.Next(TripPhase.DrivingToDest, s).Action, TripAction.Wait);

        // Same on the way home.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.CargoUnits = 0;
        s.SourceBayDeliveryActive = true;
        d = TripPlanner.Next(TripPhase.ArrivingAtSource, s);
        Check("return leg waits out a delivery at the source", d.Action, TripAction.Wait);

        // Mid-unload, a delivery claiming the bay sends the van home with what is left.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 9;
        s.DestBayDeliveryActive = true;
        d = TripPlanner.Next(TripPhase.Unloading, s);
        Check("unloading vacates for a delivery", d.Action, TripAction.WalkToVehicle);
        Check("vacating heads home", d.Phase, TripPhase.WalkingToVanHome);
        Check("vacating keeps its cargo count in the reason", d.Reason.Contains("9"), true);

        // But an emptied van heading home is not delayed by a delivery bound for this bay —
        // leaving is exactly what the delivery needs.
        s = Loaded();
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.CargoUnits = 0;
        s.DestBayDeliveryActive = true;
        d = TripPlanner.Next(TripPhase.Unloading, s);
        Check("emptied van still leaves promptly", d.Action, TripAction.WalkToVehicle);

        // -- taxi ----------------------------------------------------------

        // A taxi departs on request, cargo or no cargo.
        s = Loaded();
        s.CargoUnits = 0;
        s.TaxiRequested = true;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("taxi departs an empty van", d.Action, TripAction.WalkToVehicle);
        Check("taxi starts with the walk", d.Phase, TripPhase.WalkingToVan);
        Check("taxi says so", d.Reason.Contains("taxi"), true);

        // But a delivery still owns the destination bay.
        s = Loaded();
        s.CargoUnits = 0;
        s.TaxiRequested = true;
        s.DestBayDeliveryActive = true;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("taxi waits out a delivery at the target", d.Action, TripAction.Wait);
        Check("taxi's delivery wait says why", d.Reason.Contains("delivery"), true);

        // The ride-along passenger sitting in the van is the point, not a takeover.
        s = Loaded();
        s.CargoUnits = 0;
        s.TaxiRequested = true;
        s.TaxiRideAlong = true;
        s.PlayerInVehicle = true;
        d = TripPlanner.Next(TripPhase.DrivingToDest, s);
        Check("a seated taxi passenger does not abort the ride", d.Action != TripAction.Abort, true);

        // A plain van fetch with the player at the wheel is still theirs to keep.
        s = Loaded();
        s.CargoUnits = 0;
        s.TaxiRequested = true;
        s.TaxiRideAlong = false;
        s.PlayerInVehicle = true;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("a player-held van still cancels a van fetch", d.Action, TripAction.Abort);
        Check("the fetch cancel says why", d.Reason.Contains("driving"), true);

        // -- the stranded-van recovery ------------------------------------
        // An anywhere-taxi departs with the van in no bay at all - that is the point.
        s = Loaded();
        s.CargoUnits = 0;
        s.VehicleAtSourceBay = false;
        s.TaxiRequested = true;
        s.TaxiFromAnywhere = true;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("anywhere-taxi departs a van outside any bay", d.Action, TripAction.WalkToVehicle);
        Check("anywhere-taxi starts with the walk", d.Phase, TripPhase.WalkingToVan);

        // The delivery right of way is not weakened by the recovery path.
        s = Loaded();
        s.CargoUnits = 0;
        s.VehicleAtSourceBay = false;
        s.TaxiRequested = true;
        s.TaxiFromAnywhere = true;
        s.DestBayDeliveryActive = true;
        Check("anywhere-taxi still waits out a delivery",
            TripPlanner.Next(TripPhase.Idle, s).Action, TripAction.Wait);

        // Without the anywhere flag, a taxi whose van moved away just reports and holds.
        s = Loaded();
        s.CargoUnits = 0;
        s.VehicleAtSourceBay = false;
        s.TaxiRequested = true;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("a bay taxi does not chase a moved van", d.Action, TripAction.Wait);
        Check("the moved-van hold says where to put it", d.Reason.Contains("bring it"), true);

        // A LOADED van being fetched must never read "at the destination with cargo"
        // and detour into Unloading - the synthetic taxi run has no real return leg.
        s = Loaded();
        s.CargoUnits = 30;
        s.VehicleAtSourceBay = true;
        s.VehicleAtDestBay = true;   // taxi target measured as the dest
        s.TaxiRequested = true;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("a loaded taxi never detours into Unloading", d.Phase != TripPhase.Unloading, true);

        s = Loaded();
        s.CargoUnits = 30;
        s.VehicleAtSourceBay = false;
        s.VehicleAtDestBay = true;
        s.TaxiRequested = true;
        s.TaxiFromAnywhere = true;
        d = TripPlanner.Next(TripPhase.Idle, s);
        Check("a loaded anywhere-fetch never detours into Unloading",
            d.Phase != TripPhase.Unloading, true);
    }

    private static void TripThresholdHint()
    {
        // A part-loaded van nothing has touched for minutes earns the threshold hint.
        TripSnapshot s = Loaded();
        s.CargoUnits = 12;
        s.DepartThreshold = 40;
        s.SecondsSinceCargoChanged = TripPlanner.CargoStallHintSeconds + 1f;
        TripDecision d = TripPlanner.Next(TripPhase.Idle, s);
        Check("stalled part-load still waits", d.Action, TripAction.Wait);
        Check("stalled part-load hints at the threshold", d.Reason.Contains("threshold"), true);

        // A van being actively loaded gets no such nag.
        s = Loaded();
        s.CargoUnits = 12;
        s.DepartThreshold = 40;
        s.SecondsSinceCargoChanged = 10f;
        Check("an actively loading van is not nagged",
            TripPlanner.Next(TripPhase.Idle, s).Reason.Contains("threshold"), false);

        // An empty van gets the plain waiting message even when nothing is happening.
        s = Loaded();
        s.CargoUnits = 0;
        s.DepartThreshold = 40;
        s.SecondsSinceCargoChanged = 999f;
        Check("an empty van is not told to lower the threshold",
            TripPlanner.Next(TripPhase.Idle, s).Reason.Contains("threshold"), false);
    }

    // ---------------------------------------------------------------- model

    private static void BayRefModel()
    {
        var a = new BayRef("barn", 0);
        Check("bay with a code and index is set", a.IsSet, true);
        Check("bay without a code is unset", new BayRef("", 0).IsSet, false);
        Check("bay with a negative index is unset", new BayRef("barn", -1).IsSet, false);

        Check("same bay compares equal", a.Equals(new BayRef("barn", 0)), true);
        Check("bay codes are case-insensitive", a.Equals(new BayRef("BARN", 0)), true);
        Check("different dock differs", a.Equals(new BayRef("barn", 1)), false);
        Check("different property differs", a.Equals(new BayRef("bungalow", 0)), false);
        Check("equal bays hash equally", a.GetHashCode(), new BayRef("BARN", 0).GetHashCode());
    }

    private static void RunModel()
    {
        var run = new DriverRun { Source = new BayRef("barn", 0), Destination = new BayRef("bungalow", 0) };
        Check("run with two bays is complete", run.IsComplete, true);

        run.Destination = new BayRef("", 0);
        Check("run missing a bay is incomplete", run.IsComplete, false);

        // Shuttling a van to the bay it is already in would loop forever.
        run.Destination = new BayRef("BARN", 0);
        Check("run to its own source is incomplete", run.IsComplete, false);

        var record = new DriverRecord();
        record.Runs.Add(new DriverRun
        {
            Source = new BayRef("barn", 0), Destination = new BayRef("bungalow", 0), Enabled = false,
        });
        record.Runs.Add(new DriverRun { Source = new BayRef("barn", 1), Enabled = true });
        record.Runs.Add(new DriverRun
        {
            Source = new BayRef("barn", 0), Destination = new BayRef("storageunit", 0), Enabled = true,
        });

        Check("advance finds the only runnable run", record.AdvanceRun(), true);
        Check("advance selects it", record.ActiveRun, 2);
        Check("advance wraps back to it", record.AdvanceRun(), true);
        Check("advance stays on it", record.ActiveRun, 2);

        var barren = new DriverRecord();
        barren.Runs.Add(new DriverRun { Source = new BayRef("barn", 0), Enabled = true });
        Check("no runnable run reports false", barren.AdvanceRun(), false);
        Check("empty record has no current run", new DriverRecord().CurrentRun() == null, true);
    }

    private static void RosterJsonV2()
    {
        var roster = new DriverRoster();
        var record = new DriverRecord
        {
            EmployeeGuid = "guid-1",
            PropertyCode = "barn",
            DisplayName = "Sal \"Wheels\" Vega",   // quotes must survive escaping
            VehicleGuid = "veeper-guid-9",
            OriginalDailyWage = 137.5f,
            ActiveRun = 1,
        };
        record.Runs.Add(new DriverRun
        {
            Source = new BayRef("barn", 0), Destination = new BayRef("bungalow", 1),
            DepartThreshold = 15, ReturnThreshold = 2, Enabled = true,
        });
        record.Runs.Add(new DriverRun
        {
            Source = new BayRef("storageunit", 0), Destination = new BayRef("barn", 1),
            DepartThreshold = 5, Enabled = false,
        });
        roster.Drivers.Add(record);

        DriverRoster round = DriverRoster.FromJson(roster.ToJson());
        Check("roster keeps its drivers", round.Drivers.Count, 1);

        DriverRecord back = round.Find("guid-1");
        Check("driver is findable by guid", back != null, true);
        Check("property survives", back.PropertyCode, "barn");
        Check("quoted name survives", back.DisplayName, "Sal \"Wheels\" Vega");
        Check("assigned vehicle survives", back.VehicleGuid, "veeper-guid-9");
        Check("absent vehicle field reads as unassigned",
            DriverRoster.FromJson("{\"drivers\":[{\"guid\":\"g9\"}]}").Find("g9").VehicleGuid, "");
        Check("original wage survives", back.OriginalDailyWage, 137.5f);
        Check("active run survives", back.ActiveRun, 1);
        Check("runs survive", back.Runs.Count, 2);
        Check("source bay survives", back.Runs[0].Source.Equals(new BayRef("barn", 0)), true);
        Check("destination bay survives", back.Runs[0].Destination.Equals(new BayRef("bungalow", 1)), true);
        Check("depart threshold survives", back.Runs[0].DepartThreshold, 15);
        Check("return threshold survives", back.Runs[0].ReturnThreshold, 2);
        Check("enabled survives", back.Runs[0].Enabled, true);
        Check("disabled survives", back.Runs[1].Enabled, false);

        Check("find is case-insensitive", round.Find("GUID-1") != null, true);
        Check("remove works", round.Remove("guid-1"), true);
        Check("remove of a ghost is false", round.Remove("guid-1"), false);

        // A corrupt or hand-edited file must not take the save down with it.
        Check("null json yields an empty roster", DriverRoster.FromJson(null).Drivers.Count, 0);
        Check("garbage json yields an empty roster", DriverRoster.FromJson("not json").Drivers.Count, 0);
        Check("empty object yields an empty roster", DriverRoster.FromJson("{}").Drivers.Count, 0);
        Check("driver with no guid is dropped",
            DriverRoster.FromJson("{\"drivers\":[{\"property\":\"x\"}]}").Drivers.Count, 0);

        // Intro quest progress rides in the same file.
        var progressed = new DriverRoster { IntroStep = 3, IntroDone = false };
        DriverRoster progressedBack = DriverRoster.FromJson(progressed.ToJson());
        Check("intro step survives", progressedBack.IntroStep, 3);
        Check("intro not done survives", progressedBack.IntroDone, false);

        var done = new DriverRoster { IntroStep = 5, IntroDone = true };
        Check("intro done survives", DriverRoster.FromJson(done.ToJson()).IntroDone, true);
        Check("old file with no intro fields reads as step 0",
            DriverRoster.FromJson("{\"drivers\":[]}").IntroStep, 0);
        Check("old file with no intro fields reads as not done",
            DriverRoster.FromJson("{\"drivers\":[]}").IntroDone, false);
    }

    private static void RosterMigrationV1()
    {
        // v1 addressed endpoints by arbitrary transit-entity GUID, meaningless under bay-to-bay.
        // The hire is still worth keeping: the player paid for it, and the wage swap has to stay
        // reversible. Only the routes are dropped.
        const string v1 =
            "{\"version\":1,\"drivers\":[{\"guid\":\"g1\",\"property\":\"barn\",\"name\":\"Old Hand\"," +
            "\"activeRoute\":0,\"originalWage\":200," +
            "\"routes\":[{\"source\":\"abc\",\"destination\":\"def\",\"item\":\"\",\"maxPerTrip\":20,\"enabled\":true}]}]}";

        DriverRoster migrated = DriverRoster.FromJson(v1);
        Check("v1 driver survives migration", migrated.Drivers.Count, 1);
        Check("v1 name survives", migrated.Find("g1").DisplayName, "Old Hand");
        Check("v1 wage survives so demotion still works", migrated.Find("g1").OriginalDailyWage, 200f);
        Check("v1 routes are dropped", migrated.Find("g1").Runs.Count, 0);
        Check("v1 migration is counted", migrated.MigratedFromV1, 1);

        // Round-tripping a migrated roster must produce clean v2.
        DriverRoster again = DriverRoster.FromJson(migrated.ToJson());
        Check("migrated roster re-reads", again.Drivers.Count, 1);
        Check("re-read roster is no longer flagged as migrating", again.MigratedFromV1, 0);
    }

    // ---------------------------------------------------------------- harness

    private static void Check<T>(string name, T actual, T expected)
    {
        if (EqualityComparer<T>.Default.Equals(actual, expected))
        {
            _passed++;
            Console.WriteLine("  ok    " + name);
        }
        else
        {
            _failed++;
            Console.WriteLine("  FAIL  " + name + "  (expected " + expected + ", got " + actual + ")");
        }
    }
}



