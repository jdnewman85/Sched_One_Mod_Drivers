# Changelog

## 1.0.0 - 2026-08-12

First public release.

- **Loading bays as transit endpoints** - any employee can route into or out of a
  loading dock and whatever player-owned vehicle is parked in it.
- **The Driver profession** - hired from Manny, hi-vis uniform, own clipboard menu
  (vehicle, collect bay, delivery property and bay, departure threshold), F8 panel and
  `driver` console commands.
- **Visibly driven trips** - the van drives the streets over the game's own road
  network, in `realistic` (game vehicle AI) or `glide` style, with off-screen
  game-clock fallbacks when no route exists or a road is blocked.
- **Delivery right of way** - drivers hold, reroute or vacate for vanilla deliveries.
- **Player taxi** - `driver taxi` rides along in the passenger seat; `driver come`
  fetches the assigned van, including one stranded mid-street by an interrupted trip.
- **Phone integration** - status cards in the deliveries app, live map markers.
- **Introductory quest** - a five-step journal quest from hire to first delivery.
- **`DriveSpeedMultiplier`** - scales visible driving and the driving-pace charge of
  converted off-screen legs (`TravelGameHours` itself is left alone).
- **Multiplayer-aware** - all logic is host-side; joining clients idle safely
  (untested beyond that - see README).
- IL2CPP (main branch) only; the Mono `alternate` beta branch is not supported.
