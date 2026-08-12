# Handoff — Drivers for Schedule I

## Goal

A "Driver" profession: hired from the fixer, configured in a UI, shuttling player-owned
vehicles between loading bays, compatible with the vanilla delivery system.

## Architecture in one paragraph

A driver is a **stock Handler employee** flagged by GUID in a mod-side roster file
(`UserData/Drivers/<save>.json`) — never an injected IL2CPP type (Employee is a FishNet
`NetworkBehaviour`; runtime-injected subclasses lack its compile-time codegen; see memory
`il2cpp-dont-inject-networkbehaviour`). A run is **bay → bay**, a bay is **(property code,
dock index)** — the game's own persistence convention. Handlers load and empty the van via
their ordinary clipboard routes (which `DockTransitAccess` makes legal for docks); the driver
only moves the van. All decisions are made by `TripPlanner`, a pure function of
(phase, snapshot) with the engine-free test harness in `tests/`; `DriveEngine` measures the
world into the snapshot and executes the decided action.

| File | What it is |
| --- | --- |
| `src/TripPlanner.cs` | The whole decision surface, pure and tested (see tests/) |
| `src/DriveEngine.cs` | Snapshot gathering, van claims, walk/unpark/drive/park actions |
| `src/RoadRoute.cs` | Mod-side Dijkstra over the game's road-node graph |
| `src/DriverMapMarker.cs` | Phone-map POI per driver while their van is en route |
| `src/DockTransitAccess.cs` | Docks as transit endpoints + occupant slot bridging |
| `src/FixerHire.cs` | "Driver" choice in Manny's dialogue + promote-on-spawn |
| `src/DriverPanel.cs` | F8 IMGUI management panel |
| `src/DeliveryWatch.cs` | Read-only view of DeliveryManager for right-of-way |
| `src/Commands.cs` | `driver …` console verbs |
| `src/Roster.cs` / `src/DriverModel.cs` | Persistence, promote/demote, wage swap |
| `src/DriverBehaviourGuard.cs` | Stops vanilla re-tasking a driver mid-trip |
| `src/TestBridge.cs` | File-driven remote control for unattended testing |
| `src/Probe.cs` | One-shot world dump |

## Everything below is verified live unless marked otherwise

- **Fixer hire**: the `Fixer` DialogueContainer's ENTRY node carries an injected fifth choice
  (`Drivers_Driver` → SELECT_LOCATION). `ChoiceCallback`/`CheckChoice` prefixes rewrite that
  label to `Packager` so property selection, fees and spawn run the stock path; a pending
  flag promotes the spawned employee into the roster. Verified: choice present, correct
  `selectedEmployeeType`, cash charged, promotion landed (it can arrive a few frames after
  Confirm — both `CreateEmployee_Server` and `RpcLogic___CreateEmployee_…` are hooked, plus a
  guid-retry from the tick).
- **Full run loop**: driver walks to the van (`WalkingToVan`/`WalkingToVanHome` phases,
  presentation-only - a 45 s timeout departs anyway) → pull out → **visible street drive**
  (or hidden transit fallback) → park at destination → unload wait → walk to van → home.
  Watched end-to-end live, both legs driven.
- **Delivery right of way**: with a delivery (real or injected via `test fakedelivery`)
  addressed to the destination bay, an Idle loaded van reports
  "loaded, but a delivery is using the destination bay — holding here". The other rules
  (never arrive into an active delivery's bay, vacate a bay a delivery wants, depart early
  with cargo) are unit-tested; the vacate path was additionally observed live.
- **Ownership rule for bridging**: a delivery van's dock gets OUTPUT slots only and no
  `IsAcceptingItems` grant — handlers may empty a delivery, nothing may load into it. Seen in
  `test status`: delivery bay `accepting=False in=0 out=16`.
- **Panel**: draws, opens/closes, cursor management works. NOT verified: actual mouse clicks
  on its buttons (no remote input) — the button handlers call the same code the console verbs
  do.

## Rules bought with crashes (do not relearn these)

1. **Never Harmony-patch an IL2CPP property getter that returns a generic collection** and is
   called from native during Awake (`LoadingDock.get_InputSlots` postfix = coreclr.dll
   access violation before the first scene loads). The slot bridge is a managed sweep instead
   (`SyncOccupiedDocks`), and byref-string postfixes are fine. See memory
   `il2cpp-dont-patch-hot-getters`.
2. **The game rebuilds dock slot lists at its own pace** (occupant refresh, distance-gated
   vehicle detector). A bridge laid once was observed empty minutes later, so the bridge
   ledger re-verifies `list.Count` every sweep and re-lays when the game wiped it.
3. **The il2cpp GC may collect a cached `GUIStyle`** ("Object was garbage collected in IL2CPP
   domain", seen on the panel's first frame). On any draw failure, null the cached styles and
   rebuild next frame; only close the panel after repeated failures.
4. **A van must be claimed, not re-resolved every tick** — resolving "the van in the bay"
   after it pulls out orphans the trip; and two drivers resolving the same van cancel each
   other's work forever. `DriveEngine.Claims` maps vehicle → driver GUID.
5. **Build with the game closed** — it holds `Mods/Drivers.dll`; MSBuild's copy fails after
   10 retries but the *compile* succeeds, which reads like success in a hurry.

## Visible street driving (works; the whole recipe is hard-won)

The van now physically drives the city-street leg. The game's A* stays broken — a native
`Navigate()` aimed dead-on a road node still returns `Failed` — but the graph *data* is
fine, so `RoadRoute.cs` copies it into managed arrays once per scene and runs its own
Dijkstra. The layout, live-probed with `test graphs`:

- graph 0 `'General Vehicle Graph'` is a **RecastGraph** (this is what path searches flood);
- graph 1 `'Road Nodes'` is a **PointGraph**: 227 walkable nodes, 289 *directed* edges
  (one-way streets are real - outbound and return routes differ, keep the edges directed).

Handing the route to the stock `VehicleAgent` needs FIVE things, each measured missing in
turn (`test drive`/`test drivestat`/`test agentprobe` reproduce the ladder):

1. `agent.path = SmoothedPath { vectorPath }` (+ `InitializePath()`), `AutoDriving = true`,
   `TargetLocation` = route end. `NavigationCalculationCallback(Success, path)` does NOT
   arm the agent when called from outside its own coroutine - set the properties directly.
2. `agent.currentNavigationSettings` must be non-null or the drive loop never computes a
   target speed (AutoDriving=true, targetSpeed=0 forever).
3. The vehicle needs an **NPC occupant** (`vehicle.AddNPCOccupant(employee)`): an empty
   vehicle re-applies its handbrake every tick. Seating the driver is also the fiction.
4. The parked rigidbody is asleep and nothing in the chain wakes it - the agent commands
   `throttleOverride=1.00` into wheels that never simulate. `Rb.WakeUp()` plus a ~5 m/s
   nudge along the first segment gets it rolling; the game then flips the vehicle to
   kinematic mode on its own and it follows the path at street speed (~40-50 km/h).
5. `TripSnapshot.PlayerInVehicle` must read `CurrentPlayerOccupancy > 0`, NOT `IsOccupied` -
   the seated driver NPC otherwise reads as "you are driving it" and aborts the trip.

The van starts from the road node nearest its lot (`SetTransform` onto the street - the lot
interiors are not on the road graph) and the existing park-align covers the far end. Arrival
is by distance (`VisibleArriveRadius`, or agent-stopped within `ParkAttemptRadius`). A stall
(60 s without a new best distance, `GetIsStuck`, or the 240 s `VisibleDriveMaxSeconds`
ceiling that a creeping van cannot reset) converts the leg to the old **timed absence** -
charged at driving pace (`remaining metres / 7`, clamped 10-90 game-min), NOT the
`TravelGameHours` allowance: the fraction-based version made a van one blocked corner from
home vanish for five game hours, and the player read it as a bug. The full allowance remains
the fallback when no route exists at all, when a bay is > `MaxBayToRoadMetres` from the
network, and when `VisibleDriving` is off (ride-along taxis, which once always hid, now ride
visibly with the player seated - see the Player taxi section). Verified live, full round
trip through the real trip machinery: 450 m outbound in
31 s, 270 m return (different one-way route), parked into the bay at both ends; a real
stuck return leg was watched converting off-screen.

## The feedback round (stall clock, safeties, map markers)

Player-reported, both reproduced from the verbose log before touching code:

- **"Leaves the destination without unloading"**: the cargo-stall clock
  (`SecondsSinceCargoChanged`) survived phase changes, so a van arrived at the destination
  already carrying "nothing has changed since loading finished", tripped the 180 s
  `UnloadStallSeconds` check on its FIRST Unloading tick, and pulled out one second after
  parking - an endless source-destination boomerang with the cargo never touched. Fix: the
  engine resets `CargoChangedAt` on every phase transition, so the unload window is measured
  from arrival. Verified live: parked, "47 left to unload", still parked a minute later.
- **Countdown log flood**: the off-screen "on the road, about Xh Ym out" reason ticked every
  game-minute = one log line per real second. The planner now buckets the countdown (30 min
  buckets over an hour out, 10 under), which also keeps `Report`'s 30 s dedupe effective.
- **Map markers** (`DriverMapMarker.cs`): the phone map is fed by `POI` MonoBehaviours whose
  world position it projects each frame (`AutoUpdatePosition`). A marker is an empty world
  GameObject + stock `POI` (safe to AddComponent - plain MonoBehaviour, not a
  NetworkBehaviour), `UIPrefab` borrowed from any live scene POI (plain preferred over
  `NPCPoI`, whose prefab wants a mugshot). Build it INACTIVE, set the prefab and label, then
  activate - OnEnable is what registers it with the map. The engine moves it every tick:
  on the van while visibly driving, `Lerp(StashedFrom, Target, elapsed/total)` while hidden;
  markers pool per driver and deactivate between legs (OnDisable unregisters). Verified
  live: 1 active marker during a drive, 0 after parking. `MapMarkers` pref gates it.

## Round three (all reproduced or probed live before coding)

- **TMP_InputField is a dead end in this game**: a field built at runtime focuses and
  carets, but never receives a single key - the game feeds uGUI pointer events only, and
  no stock panel contains a text field to prove otherwise. The threshold row is instead a
  clone of the game's own numeric control, `NumberFieldUI` (a slider + value/min/max
  labels, donor found via `Resources.FindObjectsOfTypeAll`, the MixingStation row).
  Strip the NumberFieldUI component, give the slider a fresh SliderEvent (also drops the
  prefab's persistent listener into the destroyed component), rewrite the Description TMP
  (the clone arrives narrating its mixing-station life), and wire onValueChanged.
- **Unpaid driver deadlock**: wage collection and day-roll bookkeeping happen inside the
  very `UpdateBehaviour` the guard suppresses mid-trip - a driver caught at the
  destination by the day roll could never become workable again. `DriveEngine` now flags
  drivers `IsLifecycleReleased` while `CanWork` is false in a parked phase (Unloading,
  either walking phase) and the guard lets vanilla run for them; the unload stall clock
  is refreshed during the hold so handlers get their full grace after. Verified live:
  4 AM mid-unload -> released with a clear reason, 9 AM -> resumed, leg completed.
- **Idle-area wait**: during Unloading the driver stands two metres off the destination
  property's nearest `EmployeeIdlePoints` entry (never on it - those belong to the
  property's own workers), walking over from the van and back via WalkingToVanHome.
  Falls back to beside-the-van when a property has no idle points.
- **Cloned-row icon bleed**: the bed row clone carries `Selection/Icon` ACTIVE once a
  locker is assigned - BuildRow now disables Icon/Multiple/SelectedFrame in the clone.
- **Crosshair prompt**: the clipboard's "Manage Handler" hover caption is
  `ManagementWorldspaceCanvas.ShowCrosshairPrompt`/`SetCrosshairPromptMessage`; a prefix
  rewrites Handler->Driver when `HoveredConfigurable` casts to a roster driver.
- **Slot locks**: a handler mid-walk holds a reservation lock on a van slot; departure now
  clears every lock on the van's storage (`ItemSlot.RemoveLock`) - the dock's bridged
  lists share the same slot objects.
- The DW bay 2 return leg has stalled at its first road node twice now (different
  sessions); the safeties handle it (60 s rescue, driving-pace remainder), but the exit
  node geometry there deserves a look if it keeps happening.

## Round four

- **"Why aren't you working?" dialogue**: employees submit complaints through
  `Employee.SubmitNoWorkReason(reason, fix, priority)` into `WorkIssues`, which the
  work-issue dialogue renders. A driver is a Packager, so its stock complaints are
  handler-shaped ("no routes assigned", "nothing to do / assigned stations"). A prefix
  rewrites exactly those for roster drivers with the real situation: no run set up / run
  paused / the live planner reason plus a fix naming the mod's own controls. Verified
  live via `test workissues` (dumps every employee's list verbatim): the driver reported
  "My run: no van you own is parked in either bay." while every stock employee's
  complaints passed through untouched. Filter matches route/station in reason OR fix,
  plus the generic "nothing for me to do".
- **"Manage Handler" prompt survived round three's patch**: `HoveredConfigurable` is not
  yet populated when the prompt text is composed, and IL2CPP may additionally have
  inlined `ShowCrosshairPrompt` into `UpdateInputPrompt` (patched stubs never run for
  inlined copies). Fix is twofold: the driver check falls back to the live
  `GetHoveredConfigurable()` raycast, and a `UpdateInputPrompt` POSTFIX re-reads
  `_currentPromptMessage` and re-sets it through the real method - which dodges inlining
  entirely. When a patched IL2CPP method seems not to fire, suspect inlining first.

## Round five

- **Vans come from the driver's own site only**: `ResolveVehicle` reads the run's SOURCE
  bay and nothing else - the old destination fallback meant a van the player parked at
  the far end for their own reasons could be commandeered from across the map. With no
  van at the collect bay the driver reports "no van you own is parked at my collect bay"
  and stays put. A trip already underway keeps its claimed van (PickVehicle), so
  mid-session recovery is unchanged; only cross-reload recovery of a van stranded at the
  destination is gone (player fetches it, or `driver come`).
- **Transfers clear runs**: `DriverController.MaintainAssignment` checks every tick that
  each run's collect bay sits on the driver's LIVE property (`Employee.AssignedProperty`)
  - deliberately not a patch on the transfer flow, so any mechanism that moves an
  employee is caught. On mismatch: runs + taxi cleared, record follows the property, log
  says to set up a new run. Verified through the game's real flow
  (`Employee.SendTransfer`, via `test transferdriver <d> <bay>`): cleared within a tick,
  and the no-work dialogue then reads "I don't have a run set up." Note the game itself
  drops the employee's locker on transfer - vanilla, not ours.

## Round six: explicit vehicle assignment

`DriverRecord.VehicleGuid` (the game's own `LandVehicle.GUID`, persisted by its save like
employee GUIDs) replaces every flavour of auto-claiming. The clipboard gained a Vehicle
row (dropdown of owned vans, steal-with-message on conflict, "none" to clear; five rows
now, spaced 1.8 height-steps), plus `driver vans` / `driver van [d] <n|none>`.
`DriveEngine.AssignedVehicle` resolves by GUID through a lazily rebuilt owned-vehicle
index; `OwnedVehicles()` feeds the pickers. Rules: the planner acts on the assigned van
only at the run's own bays - loaded-away/empty-away "resume the leg" rows are GONE (the
player may have borrowed the van; report "bring it to one of my bays" and hold).
Unassigned and assigned-but-missing get their own abort reasons pointing at the
clipboard. Taxi/come now use the assigned van exclusively (player must stand by THAT
van; come fetches it from whatever bay it occupies). Destination-bay recovery after a
reload works again - the assigned van at the dest bay is unambiguously theirs, which the
bay-occupancy designs could not know.

## The reliability battery (route/position tuning; blockades deferred)

`scratchpad/battery.ps1` drives every ordered bay pair through `test drive`/`test
drivestat` and logs OK / OK-NEAR / STUCK / UNROUTABLE with positions. Findings, each
fixed and re-verified:

- **Traffic lights were every mid-route stall.** The town's lights cycle but nothing
  else drives; an agent honouring them sits out whole red phases - long enough to trip
  both the battery's stall detector and the engine's 60 s rescue (the nondeterminism:
  whatever phase the light was in). All our drives set `Flags.IgnoreTrafficLights`.
- **The Docks Warehouse road stub pins launches.** A van spawned at its head node
  (-62,-2,-65) in PHYSICS mode (player nearby) commands full throttle into sleeping
  wheels at full steering lock and never moves; kinematic mode (player away) is immune.
  Layered fix: `PickLaunchIndex` skips launch nodes whose next segment a van-sized
  OverlapBox reads as blocked; `WatchLaunch` hops one node forward when a launch has
  not moved 5 m in 8 s (max 5 hops); `KeepRolling` re-wakes and pushes a sub-walking-
  speed van along the path while within 45 m of its launch point. The stub also stops
  INBOUND drives 28 m short - absorbed by `NearEndArriveRadius` (stationary within
  40 m of route end for 4 s = arrived; park-align covers it).
- **Same-property pairs are unroutable by construction** (both bays snap to the same
  road node) - now a distance-scaled off-screen hop (metres/7 game-min, clamp 5-90)
  instead of the full TravelGameHours, which only keeps its old meaning when
  VisibleDriving is off.
- Final engine-path validation: DW1->Barn 23 s (kinematic), Barn->DW2 35 s (arrival
  beside player), DW2->Barn 39 s (physics-mode launch beside player). All other pair
  families OK in 23-58 s. Blockades (dynamic obstacles mid-route) remain deferred: the
  60 s no-progress rescue converts those off-screen at driving-pace cost.
- **ACTUAL FINAL FORM - native Navigate works; the "broken A*" was a settings bug.**
  The user's challenge ("what do you mean there's no traffic?") forced a re-measure:
  `test traffic` found civilian cars driving PHYSICALLY (throttle transfer working,
  a real NPC seated). Diffing a moving car (`test cardump`) against our van found the
  unlock: `NavigationSettings { ensureProximityToGraph=true,
  teleportToGraphIfCalculationFails=true }` - the pair no prior session ever tried
  together. With it, `agent.Navigate()` returns dense 226-point paths and drives the
  van natively FROM THE BAY: real physics near the player (wheels, suspension), its
  own kinematic/physical swaps, working throttle, lights per `StopAtLights`. Seeker
  graph masks were already correct (road=2 general=1, same as traffic); the earlier
  "seekers/init/endpoint" theories were all wrong. Realistic mode = TryNativeNavigate
  with the glide as an instant fallback ladder (the callback reports Failed in ~100 ms;
  the tick re-glides; up to 3 native retries per leg). KNOWN ASYMMETRY: Navigate
  toward the Barn road node (165,0,25) fails from everywhere while the opposite
  direction works - those legs run on the glide. Tuning levers not yet tried:
  endAtRoad=true, targeting the lot entry instead of the road node, or a different
  terminal node. Verified live: Barn->DW fully native 32 s (player watching at the
  Barn); DW->Barn glide 30 s after three fast native refusals; zero stalls either way.
- **FINAL FORM - agent steers, mod holds the mode.** (superseded - the held-kinematic
  agent variant remains as dead reckoning in history; the pin detector, wait-freeze
  and positional speed all carried forward) `DrivingStyle` pref:
  "realistic" (default) arms the agent's path at launch and lets it drive
  KINEMATICALLY - its own pacing, corner speeds, obstacle braking, and red lights per
  `StopAtLights` - while `FrameTick` re-asserts `Rb.isKinematic=true` +
  `IsPhysicallySimulated=false` EVERY FRAME, which is the race the mode manager can no
  longer win. "glide" is the mod mover alone. Watchdogs: positional speed only
  (`MeasuredSpeed` - wheel speed reads zero when kinematic, and trusting it once made
  the pin detector yank a healthy agent every 6 s, felt as "the agent never drives");
  throttle-high + no-motion 6 s = pinned -> glide fallback, re-arm 3 s later (10/leg
  cap); throttle-low + no-motion = WAITING (light, obstacle) and the no-progress clock
  is frozen so the rescue never fires on a wait; agent releasing the wheel mid-route ->
  glide the rest. Phase ceiling 420 s. Verified live: agent drove Barn->DW 450 m/29 s
  and DW-stub->Barn 270 m/20 s, zero pins, zero fallbacks.
- **Post-postscript: the agent is out entirely.** (superseded by FINAL FORM above -
  kept for the reasoning) The kinematic-forced launch below
  ALSO failed live - the game's distance manager re-flips `IsPhysicallySimulated` when
  the player stands close, and a body left `isKinematic=true` under a physical-mode
  agent is bolted to the road (user watched it "spawned in trees", frozen 60 s). Visible
  legs are now driven by the MOD, per frame (`DriveEngine.FrameTick` from OnUpdate →
  `MoveAlongRoute`): kinematic glide along the ground-snapped polyline, 11 m/s cruise,
  corner slow-down, simulation re-disarmed EVERY frame so the manager cannot win a race.
  `ArmDrive` only places the van; no agent state is touched any more (the whole
  five-step agent recipe above is history - keep it only as a record of why not).
  Probe drives share the mover via `BeginProbeDrive`/`EndProbeDrive`. Verified: round
  trip with the player standing at each launch - Barn out 450 m/36 s, docks stub back
  270 m/25 s. The mover is pure math; it cannot pin.
- **Postscript, learned from a live user report: physics-mode launches are simply not
  trustworthy.** The KeepRolling velocity assist that passed at the docks failed at the
  BARN spawn the moment a player stood watching (throttle into sleeping wheels again;
  the van froze 62 s and converted off-screen). Every kinematic launch ever attempted
  worked first time, so `ArmDrive` now FORCES the launch kinematic
  (`Rb.isKinematic = true`, `IsPhysicallySimulated = false` - the game's own mode for
  AI vehicles) and `EndVisibleDrive` hands physics back
  (`isKinematic = false` + `UpdatePhysicallySimulated(true)`). The game's distance
  logic takes over once the van moves, the same handoff a far van makes when it drives
  toward the player. Re-verified in the exact reported scenario, both directions,
  player standing at the launch: Barn out 31 s, docks stub back 40 s, telemetry line
  "Launch armed: kinematic=True" in the log. Do not reintroduce physics launches.

## The old dead end, for context

Everything the previous session measured stands: native path *searches* never complete
(`Path Failed … Searched Nodes 2010`, the RecastGraph's component), for the game's own
traffic too. Do not re-try `Navigate()`/`CalculatePath` - route by hand as above.

## Facts about the game worth keeping

- `EEmployeeType` = {Botanist, Handler, Chemist, Cleaner}; `EmployeeManager` switches over
  four prefabs. In-game name "Handler" = class `Packager`.
- Fixer flow: container `Fixer`, nodes ENTRY → SELECT_LOCATION → FINALIZE (choice `CONFIRM`)
  → branch IS_FIRST_WORKER. Property choices in SELECT_LOCATION are runtime-generated.
  `DialogueController_Fixer` has `selectedEmployeeType`, `selectedProperty`, `Confirm()`.
- `DeliveryManager.Deliveries` (`DeliveryInstance`: `DestinationCode`, `LoadingDockIndex`,
  `Status` ∈ {InTransit, Waiting, Arrived, Completed}, `LoadingDock`, `ActiveVehicle`), plus
  `IsLoadingBayFree(Property, int)`. A `DeliveryVehicle` wraps a non-player-owned
  `LandVehicle`, so `IsPlayerOwned` alone keeps drivers off delivery vans.
- `LoadingDock` implements `ITransitEntity`; its working methods are C# default interface
  methods driven by `InputSlots`/`OutputSlots`/`IsAcceptingItems`. Probed: every dock reports
  `IsAcceptingItems=false` always, 0 slots of its own; the game natively populates OUTPUT
  slots for an occupied dock at load, but not inputs.
- Docks exist on Barn (2), Bungalow (1), Storage Unit (1), Docks Warehouse (2), and unowned
  Hyland Manor (3).
- Dialogue containers are ScriptableObject assets, enumerable via
  `Resources.FindObjectsOfTypeAll<DialogueContainer>()`, editable at runtime (that is how the
  Driver choice is added — no list-typed Harmony patch needed). `test fixer` dumps them all.
- Interop inspection: memory `melonloader-cecil-interop-inspection`.

## The test harness

`TestBridge = true` in prefs, then `scratchpad/gamecmd.ps1 '<cmd>' '<cmd>' …` writes
`UserData/Drivers_cmd.txt` and waits for `#done` in `Drivers_out.txt`. Verbs: every `driver …`
console command, `game …` (the game's own console), and `test …`:
`load` (works from the menu — uses `StartGame`, since `LoadLastSave()` silently no-ops),
`status`, `vans`, `parkvan <bay>`, `cargo <bay> <n>`, `fixer [filter|all]` (dialogue dump),
`deliveries`, `hiredriver [bay]` (fixer flow minus the mouse), `panel`,
`fakedelivery <bay>|clear`, `graphs` (pathfinding graphs + road index), `route <a> <b>`,
`drive <a> <b>` + `drivestat` (drive a van outside the trip logic and watch it),
`clickrow <row> [i]` (clipboard dropdowns), `homedriver`/`paydriver` (employee lifecycle:
the bed must go through `PackagerConfiguration.Home.SetObject(buildable, true)` — setting
`EmployeeHome.AssignedEmployee` alone leaves `GetHome()` null and the employee unable to
work). The bridge sets `Application.runInBackground = true`, without which an unfocused game
never finishes loading.

Boot-crash bisection: `scratchpad/boottest.ps1` (judges runs by `SM_Component` in the log +
APPCRASH events, not process exit). Probe runs: `scratchpad/proberun.ps1`.

## Player taxi (implemented and verified live)

`driver taxi [d] <bay>` (player must stand within 15 m of an owned van parked in a bay) and
`driver come [d]` (bring the van to the bay nearest the player). Both are a **synthetic
one-shot run** — `DriverRecord.TaxiFrom/TaxiTarget/TaxiRideAlong`, deliberately not
serialized — pushed through the ordinary phase machine with `TripSnapshot.TaxiRequested`
letting an empty van depart. On arrival the driver NPC is warped beside the van
(`Employee.Movement.Warp`) and, for a ride-along, the player is teleported too
(`PlayerMovement.Teleport(pos, false)`, offset via the spot's alignment transform). Issuing a
taxi pauses the active run so it cannot reclaim the van; an impossible taxi (planner Abort)
cancels itself. Deliveries keep right of way over the taxi's target bay.

Both variants watched end-to-end in a live session (player faked into position with
`game teleport barn`): a ride-along that teleported the player to the destination bay with
the van, and a `driver come` fetch between the two Docks Warehouse bays. The "already at that
bay" reply to a repeated `driver taxi` doubles as the player-arrival check.

**Ride-alongs now ride for real.** When the leg can be a visible drive, the player is
seated as a passenger at departure (`Player.Local.EnterVehicle(vehicle, seat)` on the first
free non-driver seat from `vehicle.Seats`; `TripState.PlayerRiding`) and let out by
`EndVisibleDrive` (`Player.ExitVehicle(GetClosestExitPoint(...))`) wherever the drive ends -
normal arrival, stall conversion, or abandonment. Three rules make it hold together:
(1) the planner's "you are driving it" abort is exempted for `TaxiRequested && TaxiRideAlong`
(`TripSnapshot.TaxiRideAlong`) - the seated passenger trips `CurrentPlayerOccupancy > 0`
every tick and would otherwise cancel their own ride; (2) `TeleportPlayerBeside` skips
players already within 30 m of the spot, so it only moves off-screen riders and
mid-route-converted riders, never someone who just stepped out of the van; (3) a failed
seat attempt (no free seat, API error) degrades to the old fiction - the visible drive
continues and the player arrives by teleport. Verified live end-to-end: seated at the Barn,
66 s fully physical drive (physSim=True the whole route - the player aboard IS the
proximity), traffic-light stop honoured mid-route, let out on foot at the Docks bay
(capsule seen at the spot), taxi cleared, paused run intact. A player seated in the van
keeps every leg under real physics, so a ride-along is also the strongest live test of
the native-driving stack. Test harness: `test follow on|off` teleports the player 10 m
behind the driving van every 0.5 s (TestBridge.FollowTick) for player-close validation
without a taxi.

Known cosmetic gap: the driver NPC stays hidden during a ride-along (the mod hides the
employee for every visible drive), so the driver's seat looks empty from the passenger
seat. Seating the NPC visibly is untried (`AddNPCOccupant` exists; the hide has been the
fiction since the first visible drives).

## Rule 6, bought with the panel: no GUILayout options in MelonLoader IMGUI

`GUILayout.Width/MinWidth` construct a managed-side `GUILayoutOption` whose interop
dependency the il2cpp GC eventually collects — after which **every** such call throws
`ObjectCollectedException` for the rest of the session (stack:
`Il2CppObjectBase.get_Pointer → GUILayoutOption..ctor → GUILayout.MinWidth`). Optionless
GUILayout calls keep working. The panel therefore autosizes everything, rebuilds its styles
every draw, resets its failure counter on success and only closes after 30 consecutive bad
events. Zero failures in the final soak. See memory `il2cpp-imgui-object-collected`.

## The redesign round (perf + identity + clipboard)

Driven by live feedback ("performance issues; drivers shouldn't be repurposed handlers"):

- **Performance**: the frame drops came from scene-wide scans on hot paths. Rules now in
  force: no `FindObjectsOfType` reachable from the tick without a TTL cache (handler-route
  index 10 s, occupant reads 0.25 s with explicit invalidation in `ReleaseBay`); the dock
  sweep runs every 2 s over owned bays only; `EnsureChoiceInjected` retries every 3 s from
  the tick (it used to scan all loaded assets per frame); the behaviour-guard prefix
  memoizes pointer→guid and exits before any interop when the roster is empty; IMGUI styles
  build once per frame (Layout pass), and the Feedback overlay draws on Repaint only.
- **Fixer-only**: the `driver hire` console promotion and `DriverSigningFee` are gone;
  `Roster.Promote` is only reachable from the fixer spawn hooks.
- **Identity** (`DriverIdentity.cs`): drivers wear a hi-vis tint (all body layers +
  accessories re-tinted via a cloned `AvatarSettings` and `Avatar.LoadAvatarSettings`;
  re-applied on `Employee.InitializeAppearance` postfix and a 5 s roster sweep — only the
  appearance *index* persists in saves). "Handler"→"Driver" rewrites on: DialogueCanvas
  body text (per-call string only — the choice objects are shared assets and must not be
  renamed), SelectionInfoUI caption (Set + Update, flag-gated), Packager.CreateWorldspaceUI
  title, ContactsDetailPanel type label.
- **Clipboard** (`DriverConfigPanel.cs`): postfix on `PackagerConfigPanel.BindInternal`.
  For a single roster-driver selection: Stations + Routes rows `SetActive(false)`, four rows
  cloned from the Bed row (probed shape: Title/Description TMPs + Selection[Button] >
  Label + Clear + QuietTriggers — the latter three disarmed, description forced visible).
  Buttons get fresh `ButtonClickedEvent`s via `DelegateSupport.ConvertDelegate<UnityAction>`.
  Clicking a row opens a **dropdown**: a full-panel transparent scrim (click closes) plus a
  panel of entries cloned from the row's own Selection button, hand-stacked with anchors
  (no layout group), parented last so uGUI draws them on top. Eligibility as before -
  source only on `Roster.AssignedPropertyCode`, destination any other bay. Writes go
  straight to the roster run (single source of truth — deliberately NOT the game's
  RouteListField). The world-space `TransitEntitySelector` stays rejected: its
  `ObjectFilter` delegate (`bool(ITransitEntity, ref string)`) is the marshalling shape the
  first design already avoided. Test hooks: `test clickrow <row> [i]` lists the open
  dropdown's options and picks one; verified live (pick changed the run, labels updated).
- **Ghost records**: the mod roster saves instantly but the game saves on its own schedule,
  so a hire followed by an unsaved quit leaves a record with no employee. Records missing
  for 120 s of continuous ticking are dropped with an explanatory log line. In dev loops,
  `game save` via the TestBridge right after `test hiredriver` makes hires stick.
- **Probing tools**: `test configpanel [live]` dumps the Packager panel prefab (or the
  currently open panel) as a tree with active flags and TMP texts; `test openconfig <d>`
  opens a driver's panel programmatically (`ManagementInterface.Open(list, null)` works);
  `test clickrow source|dest` presses the injected rows through the real uGUI path.

A fresh fixer hire still needs the vanilla employee lifecycle satisfied before working —
locker assigned (the Bed row kept working in the driver panel) and daily wage paid.
`driver why` names both when they block.

## The polish round (phone cards, game-time transit, honest occupancy)

- **Phone status cards** (`DeliveryAppDrivers.cs`): one card per driver inside the delivery
  app's active-orders tab, cloned from `StatusDisplayPrefab`. The prefab is an empty shell
  whose content the stock `DeliveryStatusDisplay` builds at startup — that component must be
  `DestroyImmediate`d (deferred Destroy let it paint placeholder shop data first). The
  card's named legacy `UI.Text` fields map cleanly: StoreName = driver, StoreDescription =
  detail/ETA, Destination = compact route, LoadingDock = cargo count, Text = a <=7-char
  phase word (the slot was sized for "Arrived"). The items grid is repurposed as the van's
  inventory (clone the inactive ItemEntry template; icons off). Refresh on `SetOpen` and
  `OnMinPass`. Field writes must match by name over the Text components — containers can
  shadow field names in a plain transform search.
- **Game-clock transit** (`GameClock.cs`): legs take `TravelGameHours` (6 h) of game time,
  taxis `TaxiGameMinutes` (60), measured via `TimeManager.ElapsedDays*1440 + CurrentTime`
  minutes (sleep counts). Departure logs the arrival clock; `EtaText` feeds the phone card.
  `settime <HHMM>` (24 h, e.g. `settime 1430`) sets the clock — verified; `test status`
  prints the current game time.
- **Transit stash**: hide via `LandVehicle.SetVisible(false)` (the METHOD — the IsVisible
  property setter visibly does nothing), move via the networked `SetTransform` to +250 m
  ABOVE the bay (under the map gets fished out by `UpdateOutOfBounds`/`RecoverVehicle` and
  dropped mid-air), physics via `UpdatePhysicallySimulated(true)` only (hand-frozen
  rigidbodies float on arrival).
- **Honest dock occupancy**: `DynamicOccupant`/`StaticOccupant` go stale — a departed van
  was still registered as the bay's occupant, so the bay stayed bridged to a van in transit
  and handlers "loaded an empty bay" (cargo rose mid-flight). `Occupant()` now believes a
  registration only if the vehicle is parked in that dock's lot or physically within 20 m
  (delivery vans are placed, not parked — they carry no lot reference). Unpark also nulls
  the vehicle's lot/spot refs and calls `RefreshOccupant`.
- **Driver waits by the van** while unloading, checked every 1 s: within 5 m of the van any
  active walk order is *stopped in place* (`NPCMovement.Stop`) - a stale order pointed at
  the exit otherwise walked them a lap of the car park before the old 8 m re-point caught
  it, which read as endless pacing. Beyond 9 m they are re-pointed at the van-side spot;
  the 5-9 m band lets a walk-back finish. Trip end releases the agenda as before.
- **ASCII only in string literals**: an em-dash had been byte-corrupted into mojibake in
  several literals (junk glyphs in-game), and the game fonts lack some glyphs entirely.
  Everything user-facing is plain ASCII now; keep it that way.

## Native path hairpins at driveway joins (solved)

The "Barn launch clips trees" bug (user-observed: the van fails to turn left onto the
street, swings right/forward into the trees, sometimes beaches there with idle
throttle) was neither speed nor steering. Dumping `agent.path.vectorPath` right after
Navigate (`test agentpath`) showed the game's own A* path contains a **hairpin** at
the driveway-to-road join: it crosses the street line at (149.8, 12.4), continues 7 m
past it into the junction mouth at (152, 19), then doubles back ~180 degrees to rejoin
the street at (136.8, 12.6). No car can drive that reversal; the agent overshoots the
tip into the trees. A 12 km/h launch speed cap was tried first and did NOT fix it -
the geometry is wrong at any speed.

Fix (`DriveEngine.TrimPathHairpin`): after every Navigate, once the fresh path lands
(`TrimPathPending`, retried each FrameTick until `path.vectorPath` exists and starts
within 25 m of the van - the success callback proved unreliable, it only fires on
termination as `Stopped`), scan the first 90 m for a direction reversal
(dot(dirIn, dirOut) < -0.3 over 3-point windows), then widen the cut around the tip
until entry/exit headings form a corner of at most ~95 degrees, then keep extending
the exit until the path is locally straight - exiting mid-corner left the van hugging
the outside of the bend aimed at the VMS board at (135, 15), where the obstacle logic
halted the kinematic follower while the throttle PID maxed out (the throttle=1.0 /
speed=0 pin signature 2 m past the splice). `vectorPath.RemoveRange` in place is safe;
the follower re-reads it. Verified end-to-end: excision logs 23 points near (152,19),
corner becomes (150,8)->(137,13), the van crosses the junction at (142,10) on the
street line, no pin, no rescue, clean arrival at Docks.

Related fix in the same round: a "legitimate wait" (throttle < 0.3, speed < 0.5) now
only freezes the rescue clock for 75 s (`WaitingSince`); past that it is a beached
agent, not a red light, and the glide takes over. Before this, a van beached with
idle throttle waited forever.

## The release round (1.0.0: quest, speed, multiplayer gating, recovery)

- **Intro quest** (`DriverIntroQuest.cs`): five journal steps (hire, assign vehicle, set
  run, settle in, first delivery). `Quest` is a plain MonoBehaviour and CAN be built at
  runtime, but the recipe is exact (each rule bought with a live failure; S1API's source
  confirmed the shape):
  1. A runtime-added Quest has NULL in every serialized UnityEvent field - construct all
     six (`onQuestBegin`, `onQuestEnd`, `onActiveState`, `onComplete`,
     `onInitialComplete`, `onTrackChange`) or `InitializeQuest` NREs.
  2. Never pass entry data to `InitializeQuest` - it grows entries from the array ON TOP
     of any you made (measured: every step doubled). Hand-build the `QuestEntry`
     children, `quest.Entries.Add` them, then call `InitializeQuest(title, desc,
     EMPTY-array, guid)`.
  3. A runtime quest also lacks the journal/icon/PoI prefab refs every scene quest
     carries - borrowed from a donor (`CopyDonorCosmetics`, preferring a never-activated
     stock quest whose `journalEntry` still points at the pristine prefab) or activation
     throws "The Object you want to instantiate is null".
  4. Entries without a `PoILocation` NRE in `CreateCompassElement` - prefix skips it for
     our entries only (S1API guards the same method).
  5. Do NOT patch `Quest.ShouldSave` (or, presumably, any ISaveable method): it is
     called from native during boot and the detour crashed the process before the menu
     - rule 1's family. The live quest therefore leaves ONE benign entry in the game's
     Quests.json mirroring its state; unmatched entries are skipped on load (verified
     with three present), and stale ones drop off at the next save.
  All state changes use `network:false` (host only). Progress is measured from the
  roster/world every second (steps only advance), persisted as `introStep`/`introDone`
  in the roster JSON, quest object rebuilt from the counter after a reload. Step 5 fires
  from `Park` on any non-taxi outbound arrival (`NotifyDelivered`). `test quests` dumps
  every quest + entries; `test introquest [reset|deliver]` controls it.
- **DriveSpeedMultiplier** (0.25-4, `Prefs.SpeedFactor()`): scales the glide (cruise,
  corners, accel), the off-screen conversion pace (metres / (7 * factor)), and - in
  realistic style - `VehicleAgent.KinematicModeSpeedMultiplier`, which turned out to be
  a STATIC shared by every agent: it is scaled while any driver leg is agent-driven and
  restored when the last ends (`ApplyAgentSpeedScale`/`RestoreAgentSpeedScale`), so at
  factor 1 nothing is ever touched. Distant traffic paces along during a scaled leg -
  accepted trade, documented in the pref text.
- **Multiplayer gating** (`Net.cs`): `Il2CppFishNet.InstanceFinder.IsServer` is true for
  solo and MP host; `IsClientOnly` marks a joiner. The whole roster tick, FrameTick,
  panel key and dock sweep sit behind `Net.IsAuthority` (cached 5 s, exceptions default
  to solo); a client logs one line and idles. `OnApplicationQuit` only force-saves a
  roster that was actually loaded, and returning to the menu flushes dirty state.
- **`driver go` no longer interrupts a live trip**: `SetEnabled(true)` called
  `DriveEngine.Restart` unconditionally, and Restart is a hard interrupt - watched
  cancelling a healthy mid-street drive and stranding the van ("the drive was called
  off"). Now a go on an already-enabled, on-trip run just reports what the driver is
  doing. A paused run also reports "my run is paused - 'driver go' starts it again"
  instead of "no run set up" (`TripSnapshot.RunPaused`).
- **Stranded-van recovery**: `driver come` now fetches a van that is in no bay at all
  (quit mid-drive, abandoned borrow). Mechanism: an "anywhere" taxi -
  `TaxiFrom = BayRef("*", 0)` (`DriveEngine.AnywhereBayCode`), the destination dock
  stands in as the planner's source so preconditions resolve, and the new
  `TripSnapshot.TaxiFromAnywhere` lets FromIdle depart without `VehicleAtSourceBay`.
  `Unpark` only releases a bay whose occupant IS the departing van (the stand-in dock
  must not lose its bridge). Explicit player command only - the "never draft a van the
  player parked deliberately" rule stands.
- **Roster quarantine**: a roster file with content that does not parse is copied to
  `<save>.json.unreadable` before the mod starts empty - the quit-time force-save used
  to overwrite the evidence.
- **Threshold hint**: a part-loaded van untouched for 5 min (`CargoStallHintSeconds`)
  gets "- nothing new loaded for a while; if the van is full, lower my threshold".
- **Mono compat evaluated and deferred**: ~160 Il2Cpp-prefixed references plus 56
  interop-only API uses; `.Pointer`-keyed dictionaries (claims, bridges, caches) would
  need an identity redesign; MelonLoader Mono needs a different TFM and direct
  Assembly-CSharp refs; the alternate branch is not installed to test against. README
  states IL2CPP-only.
- Version 1.0.0 (MelonInfo + csproj), LICENSE (MIT), CHANGELOG.md added. The tests
  print their own count; do not quote it here, it goes stale.

## The curfew-sign round (user-reported: Barn exit clips the sign, backup barely moves)

Reported live: exiting the Barn the van sometimes hits the curfew/VMS sign near
(135, 15), then "attempts to back up and right itself, but barely moves". Root causes,
both measured in the session log:

- **The hairpin trim's exit point varies.** Two of three excisions that session cut
  the corner to (150,8)->(142,15) - an exit aimed right past the sign - versus the
  clean (137,13). Fix: after the "locally straight" extension, the splice's drive
  line (chord both directions plus the first exit stretch) is swept with the
  van-sized OverlapBox and the exit slides further down the street while any sweep
  reads blocked.
- **The pin detector never fired on a rocking van** - zero pinned/beached lines in
  the whole session while the user watched it struggle. The agent's own reverse
  recovery rocks the van, instantaneous speed blips over the 0.5 m/s threshold twice
  a second, and the 6 s clock reset every blip. Fix: pinned is now judged by
  DISPLACEMENT - an anchor position, reset only when the van escapes 2.5 m; throttle
  >= 0.3 with 6 s inside the anchor radius = pinned -> glide rescue
  (`RescueToGlide`, shared with the 75 s idle-beach path).

Same round, found while verifying: **a taxi that parks while the run is enabled left
the phase in ArrivingAtDest**, and the next tick - taxi flag already cleared - read
"parked at a bay with cargo" against the REAL run and phantom-unloaded for 180 s
before boomeranging home. Park's taxi branch now returns the trip to Idle directly.
And `driver stop` now cancels a pending taxi (it was the documented cancel, but only
cleared the run). Verified live: post-fix taxi arrival reads Idle within a tick, and
a Barn->Docks leg tracked the street line clean past the sign with a legitimate
red-light wait en route.

## Loose ends / future work
- **Native Navigate fails toward the Barn road node (165,0,25)** from everywhere,
  while the opposite direction works - those legs run on the glide. Untried levers:
  endAtRoad=true, lot-entry target, different terminal node.
- **Panel click-through**: mouse look still receives input while the panel is open.
- **Multiplayer**: host-side gating is in and a client instance idles cleanly, but a
  real two-player session has never been run. The README says experimental.
- **Fixer FINALIZE text**: quotes the stock Handler fee/wage; accurate at default prefs,
  cosmetically wrong if `DriverDailyWage` is changed.
- **Mono / alternate branch**: deferred, see the release round notes.
