# Drivers — a Schedule I mod

Employees in Schedule I shuttle product between stations and shelves, but never off the
property. There is no way to automate getting stock from the barn to the bungalow, and no way
to have anyone put anything in a van.

This mod does three things:

1. **Loading bays become ordinary transit endpoints.** Any employee can use a loading dock —
   and whatever vehicle is parked in it — as a route source or destination. This works with
   plain handlers and the stock clipboard UI, with no driver hired.
2. **Drivers.** A new profession, hired from Manny the fixer like any other — with their own
   hi-vis uniform, their own "Driver" title everywhere the game names a role, and their own
   clipboard menu. A driver shuttles a van you own between two loading bays: handlers load it
   at one end, the driver runs it to the other, handlers empty it, and the driver brings it
   home.
3. **Deliveries keep right of way.** Drivers hold, reroute or clear out whenever a vanilla
   delivery is using — or heading for — one of their bays.

Requires [MelonLoader](https://melonwiki.xyz/) 0.7.3 or later.

## Install

Drop `Drivers.dll` into `Schedule I\Mods\`. Launch once so MelonLoader generates its interop
assemblies if you have never run a mod before.

## Loading bays

Nothing to configure. Open a handler's clipboard as usual, add a route, and you will find that
loading bays are selectable alongside shelves and stations. Park a van in the bay and the
handler will load it.

The bay stands for whatever is parked in it. An empty bay is not a valid destination, and the
employee will say so rather than pile crates on the tarmac.

A **delivery van** parked in a bay can be emptied by a handler route (out is allowed), but
nothing can be loaded into it — the delivery system decides when that van is empty and leaves.

## Drivers

### Hire one

Talk to Manny. The employee list now has a fifth line:

> **Driver** (drives loaded vehicles between loading bays)

Pick it, pick a property, pay the signing fee — exactly like hiring a handler. Drivers are
hired from the fixer only; they arrive in their hi-vis uniform, and every screen that names
their role says **Driver**.

A driver needs the same things any employee does: a bed/locker on their property and their
daily wage.

### Set them up

**The clipboard.** Select a driver with the management clipboard as you would any employee.
Instead of a handler's stations and routes, their panel has five rows of its own. Clicking a
row drops down a list of the eligible values — pick one and it is set:

- **Vehicle** — the van this driver drives, from your owned vehicles. One van, one driver:
  assigning a van that belongs to another driver takes it off them.
- **Collect from** — the loading bay the van is loaded at. Only bays on the driver's own
  property qualify. Click the row and pick from the dropdown.
- **Deliver to** — which property the run delivers to.
- **Delivery bay** — which of that property's loading bays.
- **Depart at** — the departure threshold, on a slider (1-100 units).

Their locker row works as normal — like any employee, a new driver needs to be greeted and
led in, given a locker, and paid before they will work. The same settings are also on the
**F8** driver panel and as console commands (`~`):

| Command | What it does |
| --- | --- |
| `driver bays` | Number every loading bay you own. |
| `driver list` | Your drivers, their runs, and what they are doing right now. |
| `driver source [d] <bay>` / `driver dest [d] <bay>` | The run's two ends (source must be on their property). |
| `driver threshold [d] <n>` | Cargo aboard before the driver sets off. |
| `driver vans` | Number every vehicle you own. |
| `driver van [d] <n>` | Assign vehicle `n` to the driver (`none` to clear). |
| `driver go [d]` / `driver stop [d]` | Start or pause the run. |
| `driver addrun [d]` | A second run to alternate with. |
| `driver why [d]` | Explain exactly what a driver is doing and what it is waiting for. |
| `driver taxi [d] <bay>` | Ride along: stand next to the parked van, and you arrive with it. |
| `driver come [d]` | Bring the van to the bay nearest you. |
| `driver fire [d]` | Back to normal duties, at their old wage. |

`[d]` is the number from `driver list`; omit it when you only have one driver.

### Give them a van

Assign one of your vehicles on the clipboard's **Vehicle** row (or `driver van`), then park
it in the run's **collect bay**. The driver only ever touches their own assigned van — a
vehicle you park somewhere for your own reasons stays yours. The driver will:

1. wait at the collect bay until handlers have loaded their van up to the threshold,
2. walk over, board the van, and **drive it across town** — the mod routes the journey over
   the game's own road network, one-way streets and all, and you can watch the van make the
   trip. When no road route exists (or the road is blocked mid-drive), the leg finishes
   off-screen on the game clock instead (`TravelGameHours`),
3. wait by the destination's idle area while handlers empty it,
4. bring it home and start over.

If nothing unloads the van for a few minutes, the driver brings it home with the cargo rather
than abandoning it at a far bay. If the player takes the wheel, the driver stands down
immediately. A van parked away from the run's bays is reported, never fetched — ask
`driver why` and they will tell you where to put it.

### Watch them from your phone

The **deliveries app** shows a status card for every driver alongside your active orders:
their run, current phase, cargo count, the van's inventory, and — while a leg is underway —
when they will arrive. Updated every in-game minute while the app is open.

The **map app** shows a marker for every driver whose van is en route — tracking the van
along the streets, or gliding along the leg while it travels off-screen. `MapMarkers = false`
turns them off.

### Catch a ride

Stand next to a parked van you own (in any loading bay) and run `driver taxi <bay>` — the
driver takes the van there and you arrive with it. `driver come` instead brings the van to
the bay nearest you. A taxi pauses the driver's normal run; `driver go` resumes it. Deliveries
keep right of way here too.

### Deliveries

Drivers give way to the delivery system in every case:

- A loaded van will not set off while a delivery is using its destination bay.
- A van never arrives into a bay a delivery is standing in or heading for — it waits out of
  sight until the bay clears.
- If a delivery is bound for the bay a driver's van is sitting in, the driver clears out:
  loaded vans take the trip early, a mid-unload van heads home with what is left.

## Settings

`UserData/MelonPreferences.cfg`, under `[Drivers]`:

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |
| `LoadingDockAccess` | `true` | Loading bays usable as route endpoints. |
| `BridgeDockSlots` | `true` | A bay reports the slots of the vehicle parked in it. |
| `DriverDailyWage` | `200` | Wage while driving. The old rate is restored on firing. |
| `MaxRoutesPerDriver` | `4` | Runs one driver can alternate between. |
| `MaxItemsPerTrip` | `20` | Default departure threshold for new runs. |
| `VisibleDriving` | `true` | Drive the city-street leg physically along the road network. |
| `DrivingStyle` | `realistic` | `realistic`: the game's vehicle AI drives (lights, braking); `glide`: the mod moves the van directly. |
| `StopAtLights` | `true` | Realistic driving stops for reds. Waiting never counts as stuck. |
| `MapMarkers` | `true` | A phone-map marker per driver while their van is en route. |
| `TravelGameHours` | `6` | In-game hours an off-screen cargo leg takes. |
| `TaxiGameMinutes` | `60` | In-game minutes an off-screen taxi ride takes. |
| `PanelKey` | `F8` | Key that opens the driver panel. Empty disables it. |
| `VerboseLogging` | `false` | Log every decision. Noisy. |
| `RunProbe` | `false` | Dump what the mod can see to `UserData/Drivers_probe.txt`, once. |

Troubleshooting switches (`PatchDockPermissions`, `PatchBehaviourGuard`, `PatchConsole`,
`PatchFixerHire`, `PatchDriverIdentity`, `PatchClipboard`, plus `BridgeDockSlots`) each turn
off one group of patches so a bad game update can be isolated without uninstalling.
Development switches (`AutoLoadLastSave`, `TestBridge`) should stay off for normal play.

## How the van drives

The game's own vehicle pathfinder never completes a request in this build (its own traffic
included — every search dies with `Path Failed`), so the mod does its own routing: it reads
the road-node graph the game ships, finds the route itself, and hands the finished path to
the vehicle's stock driving AI to steer. The van pulls onto the road outside its lot, drives
the streets at street speed, and parks into the bay at the far end.

When no road route exists, or `VisibleDriving` is off, the leg falls back to what earlier
versions always did: the van leaves the world for `TravelGameHours` of game time and arrives
when a working trip plausibly would. A drive that gets stuck mid-route (a blocked road, a
pile-up) finishes off-screen too, but only for about the time the remaining drive would have
taken — a minute or so, not the full journey allowance. A ride-along taxi always stays
off-screen — you are notionally inside it.

## Where your drivers are saved

`UserData/Drivers/<save name>.json`, one file per save — deliberately outside the game's own
save folder, which prunes files it does not recognise. Firing every driver, or deleting the
file, leaves perfectly ordinary employees; nothing in your save depends on this mod.

## Something not working?

`driver why` first — it lists every precondition standing between a driver and a delivery.
Then set `RunProbe = true`, load your save, and read `UserData/Drivers_probe.txt`.

## Building

```bash
dotnet build -c Release
```

Release builds copy themselves into `Schedule I\Mods\`. Point at a different install with
`-p:GameDir="D:\Games\Schedule I"`. The game must not be running (it locks the DLL).

The engine-free half — the trip planner and the save format — has its own harness that needs
no game files:

```bash
dotnet run --project tests
```
