# Seattle playthrough report

Full Seattle (47,167 OSM ways, 14.3 km map) imported onto the built-in Plains map with the mod's defaults plus
**Zoning** and **Service buildings** on, one water pipe to the map edge, all content unlocked, unlimited money, 3x
speed. Played from an empty city to **10,000 citizens** (game "Population" 10,023 at the milestone, 10,438 when paused).

- City start 16:43, 10,000 reached 19:52 (about 3 h 10 min at 3x).
- Population by half-hour: 1,629 (17:13) · 3,638 (17:43) · 5,405 (18:13) · 6,887 (18:43) · 8,154 (19:13) · 9,656 (19:43).
- At the end: 3,831 buildings (3,066 residential, 76 commercial, 349 industrial), 7,090 households, 5,258 workers,
  7,638 cars, happiness 50, health 55. **No agent had a failed or stuck path at any of the ~60 samples** (8,543 agents
  at the end, 23 pending).
- Performance at 10k: 24.5 fps render, 37 simulation frames a second, longest world update 94 ms.

## Saved city

The game was paused at the end. The save is the 20:03 autosave (about a minute before the pause):

- `Saves/76561199673393687/19-November-20-03-09.cok` (the game's own autosave, in the Load Game list)
- `Saves/76561199673393687/Seattle-10000-playthrough.cok` (a copy under a clear name, with a new `.cid`)

Both are under `C:\Users\game\AppData\LocalLow\Colossal Order\Cities Skylines II\`. If the copy does not show in the
Load Game list, load the autosave. The city runs paused at speed 0; unpause in the game.

## What I had to do by hand (a player would too)

The importer did not make these, and the city failed without them:

| Action | Why | Count |
|---|---|---|
| Wastewater treatment plants | 300+ "Sewage Notification" at 330 citizens; fell to ~35 after the first 7 | 10 |
| Water pumping stations | local supply (a single edge pipe delivers only to the buildings nearest it) | about 48, plus 7 from OSM |
| Landfills | the city had no garbage facility; 314,856 garbage stored by 5.5k citizens | 2 |
| Police stations / fire stations | importer placed 1 police and 4 fire houses for 7,000 people | 4 / 3 |
| Cemeteries | 26 "Hearse Notification" at 10k; the importer placed 1 | 5 |

Hospitals did not fit anywhere within 900 m of three population centres. Landfills fitted in 2 of 7 tries.

## What failed, and the plan for each

Ordered by how much of the city it affects and how cheap the fix looks.

### 1. Zones and houses beyond the playable map edge (273 "No Pedestrian Access", ~30-60 "No Car Access", utilities)
- **Seen:** three clusters exactly on the boundary: north edge (-4740, 7140: houses at z = 7188.5-7189.3, playable edge 7168), south-west corner (-7200, -5520) and south edge (-3720, -7200). Each house carries 27-53 "No Pedestrian Access" icons and Water, Sewage and Electricity notifications together. `connectivity` at the south-west corner: car lanes 73% and pedestrian lanes 58% in the largest group.
- **Cause (likely):** zone blocks along the last street segments reach past the playable area, where pavements, pipes and lines are clipped.
- **Plan:** do not zone cells outside, or within about 25 m of, the playable boundary (the zoning pass already has the block cells); clip edge streets with the same inset. Add a check to the zoning log: "cells outside playable area skipped". Verify by re-running and expecting the three clusters to disappear.

### 2. Water and sewage supply (the largest gameplay failure)
- **Seen:** with 1 edge pipe, only about 2,200 units reached the buildings nearest it; homes showed "not enough water" and "backed up sewer". More edge pipes help coverage but cost frame time (4 pipes 14 fps, 8 pipes 1.6 fps with 10 s freezes). Local pumping stations fixed it (two OSM towers raised 1 pipe from ~2,200 to ~17,000 units).
- **Cause:** the game's solver delivers little over long distances, and every added source or sink costs solver time.
- **Plan (in order):**
  1. Keep importing OSM water facilities (7 of 18 now fit; relaxed placement done).
  2. Add an opt-in **Essential services** option: for each cluster of zoned residential cells, place one pumping station and one treatment plant per ~3,000 citizens' worth of zoning, near the cluster's streets, using the same placement code as services. Off by default.
  3. Mention in the README that cities with few mapped facilities start with limited water.

### 3. Water solver frame cost (the "fluid flow" pass)
- **Seen:** `WaterPipeFlowSystem` took 25.6 ms a frame (1.09 s worst) with only the OSM sources, and 113 ms (3.9 s worst) with 13 sources. Setting its public `fluidFlowEnabled` to false made it vanish from the profile (render 11.9 -> 18.1 fps, sim 49.8 -> 75.8 f/s) and supply still worked: 341 of 391 consumers supplied, 108,020 of 112,777 units.
- **Not yet known:** what `fluidFlowEnabled` simulates in play (likely water pollution travelling through pipes); I did not test pollution.
- **Plan:** add a mod setting "Faster water network (turns off pipe pollution flow)", default on for imports above ~50,000 edges, and test pollution (a polluted source) with it on and off before shipping.

### 4. Pumping stations that produce nothing
- **Seen:** 35 of 35 `WaterPumpingStation01` showed "Not Enough Surface Water"; 15 of 49 had capacity 0 (the rest worked). Placed without checking water.
- **Plan:** when the importer places a pumping station, check the game's groundwater/surface water at the spot and prefer spots with water; skip or move spots without it; log how many were moved.

### 5. Importer parking garages (33 `ParkingHall`)
- **Seen:** 3 of 33 carry "No Car Access" (8 icons each, at (-2190,-1268), (574,4197), (-110,3698)); `route_test` out of the first garage finds a 1.2 km car route, so the graph reaches it. 18 of 33 run below 50% efficiency; 21 carry "MissingUneducatedWorkers" (they hire staff the city lacks).
- **Cause:** not found for "No Car Access". Staffing is how vanilla garages work.
- **Plan:** compare the three garages' lanes and connection nodes with a healthy one (`component_dump` on their sub-nets) and fix the entrance; an option for fewer garages or none (surface lots only).

### 6. Importer surface parking lots barely used
- **Seen:** 2,773 lots, 33,763 stalls (all connected), but 279,275 parking lanes in the city and 942 parked cars (0.3%) at 2,600 citizens. In a sample of 75 parked cars, ~64 stood on street lanes, 4 on importer lot decals. 52 lots have stalls but no street link; 1,704 have no stalls. Seven parked-car records sit on Highway edges.
- **Plan:** the lots cost 30,000+ lanes; test the city with lots off and compare frame time and parked-car spread; fix the 52 unlinked; check the highway "parked" records (probably cars parked at outside connections).

### 7. Importer network leftovers present from the first frame
- 101 "Dead End" icons (never changed): road stubs that end inside the map. **Plan:** list them with `scan_breaks`, then trim stubs under ~20 m or join them to the next node.
- 30 "Track Not Connected": rail ends not joined to anything. **Plan:** join to the rail outside connection or trim.
- 17 "Powerline Not Connected": high-voltage line gaps, e.g. two ends 2.2 m apart at (-3121, 3404). **Plan:** weld line ends within 3 m and join them to a node; add a count of unjoined ends to the utilities log.
- 4 "Pipeline Not Connected" at the edge pipe end (-7147, -4778). **Plan:** connect the pipe's last node to the outside connection node or document why it needs no link (supply still works).
- 21 "No Car Access" at start (before any citizen), 14 "No Pedestrian Access" at start: the same families as items 1 and 5.

### 8. Public service coverage gaps
- **Seen:** the importer placed 1 hospital, 1 police station, 4 fire houses and 1 cemetery. At 10k: 26 hearse notifications, 1 fire and 1 ambulance notification, 6 garbage notifications. OSM has no landfill or recycling, so the city had no garbage facility at all.
- **Plan:** same "Essential services" option as item 2: one landfill, one cemetery, and police/fire/clinic per N citizens of zoning, placed with the relaxed utility rule (distance to a target point, not covering a mapped building). Relax the rule for fire and police too (they are small).

### 9. Almost no commercial buildings
- **Seen:** 76 commercial buildings against 3,066 residential at 10k; commercial demand 0-1 throughout; happiness fell from 60 to 50.
- **Cause (found later):** not the import. It is the game's own commercial demand rule; see "Known limits: few shops" below.
- **Decision:** not fixed in the importer; it is gameplay balance, outside what an importer should control.

### 10. Scattered building-level problems
- 52 "Electricity Notification" (95-97% of demand supplied), about 23 buildings with water/sewage cooldown at 2,000 citizens (2%), 11 "Water Destroyed" near the east pumping station. Not investigated beyond counting. **Plan:** trace 3 of each with `inspect_point` and `component_dump` to find whether they are the pockets of items 1 and 7 or something new.

### 11. Tooling and stability
- The importer's placement code returns "no street in front" in a running city until `CacheTerrainHeightData()` is called (every street reads as an overpass otherwise). **Plan:** call it at the start of any in-city placement.
- The game crashed at the `play_map` step in roughly 1 of 5 import runs, with free memory, cause unknown. **Plan:** collect the crash dump from the next one; it is not the importer's placement code (it happens before placement).
- Growth was demand-limited at 40-90 citizens a minute; getting to 10,000 took 3 h 10 min. Residential building demand read zero for most of the run.

## Not seen

- No failed or stuck paths, no traffic gridlock (5 "Traffic Bottleneck", 2 accidents at 10k), no homeless crisis (5 homeless households).
- Power: 10 power imports and 10 transformer stations carried 97% of 489,867 units; the unpowered buildings are items 1 and 7.

## Tools I added (git-ignored bridge)

`component_stats`, `pipe_islands`, `city_stats`, `icon_report` (with a density grid), `place_building` (the importer's own placement
rules around a point), `zone_area`, `system_set`, `entity_delete`. `component_stats type=ParkedCar top=...` plus
`component_dump` gave the parking sample.

---

# Second playthrough: after the fixes

Same map and settings, with the importer changes below, zoning limited to six areas (Downtown, South Lake Union,
Westlake, Queen Anne, Capitol Hill, Beacon Hill, as rectangles) and everything else left to the importer: **no building
placed by hand.** Played from an empty city to **5,000 citizens** (5,083 at the milestone, 5,295 when paused), 22:58 to 00:40
(1 h 42 min at 3x).

## Saved city

The game is at its main menu. The save is the 00:43 autosave (about a minute after the 5,000 mark), paused at 5,295 citizens:

- `Saves/76561199673393687/20-November-00-43-09.cok` (the game's autosave)
- `Saves/76561199673393687/Seattle-six-areas-5000.cok` (a copy under a clear name, new `.cid`)

Both under `C:\Users\game\AppData\LocalLow\Colossal Order\Cities Skylines II\`. Load Game, pick either, and unpause. The
first playthrough's saves (`19-November-20-03-09`, `Seattle-10000-playthrough`) are still there.

## At 5,000 citizens, against the first playthrough at about 5,400

| | First | Second |
|---|---|---|
| Hand-placed buildings | about 80 | 0 |
| Water notifications | ~100 | 20 |
| Sewage notifications | ~40 | 27 |
| "No Pedestrian Access" | 162 (273 at 10k) | 42 |
| "No Car Access" | 25-61 | 104 (72 on one fire station beyond the edge, see below) |
| Water demand supplied | 96.7% | 98.8% (195,045 of 200,816) |
| Electricity supplied | 97% | 96% (423,683 of 440,606) |
| Happiness | 54 | 67 |
| Failed or stuck paths | 0 | 0 (6,403 agents) |
| Render / simulation | 20 fps / 49 f/s | 26 fps / 43 f/s |

## What changed, item by item

| # | Item | Status | Evidence / what is left |
|---|---|---|---|
| 1 | Zones beyond the playable edge | **Fixed** (`ZoneEdgeInsetMeters`, default 25 m) | 1,972 columns skipped; "No Pedestrian Access" 162 -> 42. The 42 left were not traced. |
| 2 | Water and sewage supply | **Fixed** (option `GenerateEssentials`: water towers, sewage plants) | 149 of 184 placed on the six areas; water 98.8% supplied, sewage notifications 27 |
| 3 | Water solver frame cost | **Done** (setting "Faster water network", on by default) | The mod turned the flag off by itself in a city of 181,628 street edges. Pollution through pipes untested with it off. |
| 4 | Pumping stations with no water | **Fixed for essentials** (towers need no source) | OSM water works and pump stations still get the pumping station: mapping them to towers crashed the game (see below) |
| 5 | Garages "No Car Access" | **Mostly fixed** (see "One missing lane") | In a fresh six-area city, buildings with their own roads and an access icon: 19 of 444 before, 5 of 432 after; garages 3 -> 1 |
| 6 | Surface parking lots barely used | Not changed | Not measured again |
| 7a | Dead-end icons (102) | Left as is | Only 6 of 71 sit on the map edge; the rest are scattered interior stubs (real cul-de-sacs most likely). Not a measured failure. |
| 7b | Track Not Connected (30) | Not fixed | Cause found: street tram rails break at junctions (nodes 2.6 m apart at (-786,-2659)); needs junction geometry work |
| 7c | Powerline Not Connected (17) | **Not fixed** | A line-end snap (joined 4 of 17) was written and removed after the crashes below; it was never shown to be the cause (see below). Worth re-adding and testing. |
| 7d | Pipeline Not Connected (15+3) | Not re-measured | 18 icons, up from 5; probably on the new water towers and plants, not traced to buildings. Towers have no road links, so the missing-lane fixes do not touch them |
| 8 | Service gaps | **Fixed** (essentials) | Hearse notifications did not appear by 5,000; 2 garbage notifications with one landfill (10 more found no room) |
| 9 | Almost no commercial | **Cause found, not an importer fault** | 84 commercial vs 1,624 residential at 5,083 citizens; commercial demand 0. The game's stock-based rule; see "Known limits: few shops" |
| 10 | Scattered building problems | Not investigated | 23 electricity, 2 garbage |
| 11 | Tooling | Partly | In-city placement needs the terrain cache (done in the bridge); play_map was failing because the bridge client gave up after 300 s on a larger map (fixed: 1,200 s) |

## New findings

**One missing lane (item 5): found and mostly fixed.** The game's ConnectionWarningSystem gives a building "No Car
Access" when its own car lanes do not join the street's lanes in both directions. Measured by rebuilding faulty buildings
in the saved city (bridge: `rebuild_building`, `building_nets`, `building_links`), two causes:

1. **Height on a slope.** Buildings were set at the ground under their middle. Their front, where their roads meet the
   street, can be 5-10 m higher or lower, and the game links only within a few metres of height. A clinic at a 30 %
   slope had no street link at the ground height of its middle; 6 m higher it linked and its two icons went away.
   Fix: `AtFrontHeight` in `QueueBuildingWithSubElements` sets the height to the ground at the middle of the front.
   Alone it cleared 4 of the 15 faulty buildings.
2. **A front end beyond the street.** A building's roads and paths end at several points along its front: the clinic
   is 88 m wide and its car entrance sits 32 m to one side of the middle, the police station is 96 m wide with a car
   entrance 41 m to the side. Placement only looked at the street at the front's middle, so where the street ended or
   turned beside the middle that entrance hung on nothing: a lane short, no car access. Fix: `FrontLinks` reads the
   loose sub-net ends at a prefab's front, and placement requires an entrance street within 5 m (garages, park
   buildings) or 7 m (essential services) of each.

Result on a fresh six-area city: 5 of 432 buildings with their own roads show an access icon, against 19 of 444 (garages
1 of 19 against 3 of 26, clinics 0 against 5, police 1 of 19 against 4). Left: one garage whose fourth entrance is
taken by a footpath beside the street (the importer's rival check covers pedestrian streets and highways, not
footpaths); one police station; 3 pocket parks "No Pedestrian Access" (3 before). The OSM-sited services (the Services
step, 104 placed) get the height fix but not the front check: with it, four runs in a row crashed (next paragraph).
The essential services lose 4-5 buildings to the stricter rule (144 of 184 against 148).

**The last two "No Car Access" faults (22 November): both found and fixed.** Read from the icons' positions and the
buildings' lanes (bridge: `component_dump` on the building's `IconElement`, then each `Icon`):

- *Garage (ParkingHall04, 9 icons).* All nine icons sat on the upper floor. That floor is a one-way loop whose only way
  in is the fourth entrance ramp, and that ramp's end lay 0.7 m from the loose end of an OSM footway: the game joined
  the ramp to the footpath's end node instead of the street, so no car could enter the upper floor. The street was
  within reach (4.3 m from its edge), so the front check passed. Fix: garage placement also rejects a front link with
  a footpath's loose end within 4 m (`ParkNetIndex.HasFreeEndNear`).
- *Police station (PoliceStation01, 53 icons).* Its lot's north entrance, the only two-way way into most of its roads,
  stood 13 m beside and 2.5 m past the start of its street, where the street turns into a cycleway (a node with two
  edges of different kinds). The game builds no connection lane in that node's area. The street's edge was within 7 m,
  so the check passed. Fix: a front link now counts only if the nearest point of the street is not within 5 m of a
  junction, a dead end or a point where the street turns into another kind of net (`LinkMeetsStreet`).

Result on a fresh six-area city: "No Car Access" 62 to 0; the only access icons left are the 3 pocket parks'
11 "No Pedestrian Access". 429 buildings with their own roads, 3 with an icon. The essentials placed 142 of 184 (143
with the junction rule alone, 144 before both). First attempt with the street-end rule also widening the junction list
used for lot entrances: two crashes and a timeout in three tries (the placement-dependent crash above); keeping it to
the link check, the third try went through. The crash is still unsolved, so more placement rules may make it more
frequent; nothing here proves that.

**The front check is now on for the OSM-sited services too (22 November).** `_checkFrontLinks` is gone: every placement
through `PlaceOnSite` (public services, utilities, essentials) requires the front links to meet an entrance street within
7 m, clear of junctions and street ends. A fresh six-area import: 3 of 3 generations ran through (no crash; the older
14-of-15 crashes below were with the earlier version of the check), 97 of 348 public services placed (104 before; 17 more
"its roads and paths would not reach the street"), 142 of 184 essentials, and the city started from the saved map shows no
"No Car Access" icon (178 icons: Dead End 96, Track Not Connected 30, Powerline Not Connected 17, Pipeline Not Connected 13,
the 3 pocket parks' 11 "No Pedestrian Access"). Not a before/after on the OSM services alone: the baseline already had no
"No Car Access" after the last fixes, so this guards against it; I did not check whether the 7 services that are no longer
placed (104 to 97) had a hanging entrance. Two of the three tries then timed out in `play_map` (1,200 s, after a
successful generation) and in the third the game died after `play_map` had entered the city; relaunching and `new_game`
from the saved map worked, as in the earlier run. The generation crash below is not reproduced by this check, and still
unexplained.

**A crash that depends on placement (investigated, cause not found).** With the front check also on for the OSM-sited
services, or with a 7 m reach for garages and park buildings, generation crashed in 14 of 15 runs at the start of the
utilities step, against 0 of 6 with the 5 m reach and the check off for the Services step. Findings:
- The game's `EntityQueryManager` throws a NullReference (`IsMatchingArchetype`, from `AddAdditionalArchetypes`) the
  next time anything creates a new entity layout: one of its registered queries has gone bad. It is the same error as
  the water-works crash below and is the first of the `CleanUpSystem` errors in the log.
- A probe that creates a new entity layout once a second (removed again) passed through every earlier step and failed
  at the first game frame after the 10 transformer stations were queued. The queueing call itself, probed right
  before and after, is fine; the break happens while the game processes those buildings.
- It is not the transformers' positions (identical in a crashing and a passing run), not deleting and creating in one
  frame (the transformer step deleted nothing; a settle step changed nothing), not the building heights, not memory
  (24 GB private, 13 GB resident of 31 GB, in passing runs too), and not FindIt (it crashed with FindIt really
  excluded; two earlier "FindIt out" runs were invalid, because the game also loads mods from any folder under its
  user-data directory, where I had put it). The two Paradox mods (Free Range Camera, Asset Icon Library) could not be
  excluded from here: the game downloads them again at launch, and switching them off in the local playset file made
  no difference (the active playset comes from the Paradox account; 2 more crashes in 2 runs with that edit).
  UnifiedIconLibrary is a dependency of this mod.
- What changes between a crashing and a passing run is only how many garages and park buildings, and which, were
  placed earlier. A few more garages move the odds from 0 to nearly every run.
- Other mods are not the cause: with Free Range Camera, Asset Icon Library (switched off in the Paradox Mods playset)
  and FindIt excluded, only this mod, the bridge and Unified Icon Library (a dependency) loaded, and generation
  crashed 3 times in 3 runs. The crash is between the game and this importer.
- It does not need the transformer stations: with them left out, one of two runs still crashed with the same
  `CleanUpSystem` error (the other ran through).
Open: which query goes bad is still unknown (the next step would be logging the game's query list around each
importer step, or a native-memory check on the game's jobs). (Update, 22 November: the check is on for the Services step
again, in its current form with junction and street-end clearance, and 3 of 3 runs generated without a crash.)
(Second update, 22 November: I read the Entities IL: the game's registered-query list only grows, so a bad entry has to be
created or corrupted during the session, which points at native memory corruption rather than a bad query we create.
A temporary diagnostic walked that list through reflection every frame during three more six-area runs with the garage and
park front reach raised from 5 m to 7 m, the setting that crashed before. All three generated without a crash, the query
count only rose from 1614 to 1626, and no entry changed state. So the crash did not reproduce and the diagnostic saw
nothing; the diagnostic was removed again and the reach is back at 5 m. The cause is still unknown.)

**A fire station beyond the map edge (fixed, checked in a fresh run: no fire station carries an icon).** The essentials step put one fire station 5 m
past the playable edge at (199.6, -7173.1): 156 car lanes and 72 of the 104 "No Car Access" icons. Essentials spots now
keep 120 m inside the edge. A fresh six-area run places 2 fire stations and none carries an icon.

**A crash I caused and found.** Mapping OSM water works and pump stations to water towers crashed the game at the
start of the utilities step, every time (4 runs), with an entity-query corruption in `CleanUpSystem`; reverting that one
mapping made the same run survive. Why a tower there corrupts the game is not known. The line-end snap I had added in the
same period was removed on suspicion; the later experiments showed the water-tower mapping alone is enough to crash.

**Building while the game runs wipes the mod.** `dotnet build` clears `Mods\cs2_osm_importer` first, fails on the locked
DLL, and leaves almost nothing there (the running game keeps working, the next launch has no mod). I hit this once and
rebuilt normally with the game closed. Compile-checking with another `CSII_USERDATAPATH` does not help: the toolchain's
deploy path ignores it.

**"Powerline Not Connected": 17 icons, 15 real dead ends in the OSM data, fixed by cutting them back (23 November).** Each icon sits on the free end
node of a high-voltage line (the game raises it for a line end that is not at a transformer, a line or the map edge). Matching the 17 to the
OSM lines: 14 are 4 m from a real end of an OSM way with no other line within 80 m or more (branches whose continuation is not mapped, and
isolated pieces 1-3 km from anything), 2 are two ends 26 m apart and one is 15 m short of another line, one is a transformer, one a ground
cable ending in a substation. `TidyPowerLines` (OsmParser.Power.cs) now joins a free end to a point of another line of the same kind within
30 m (5 ends) and cuts every remaining dead end back to the last point where lines meet or a substation (within 30 m) or the map edge,
repeating until nothing changes (6.2 km of 94 km dropped; they carried power to nothing). The log line reports the free ends left (0 offline).
First six-area import (first version, which cut back in one pass only): "Powerline Not Connected" 17 -> 2, no new icons of another kind
that I could tie to it, the transformer icon gone. One of the two was a bug in that first pass (a piece cut back after its neighbour was
checked left the neighbour's end free); fixed by repeating, checked offline (0 free ends) and in a second six-area import: 17 -> 1 (369 icons in the city, 383 before). The one left is the ground cable
ending in the transformer-less substation at (-189, -6485): a cable and an overhead line meeting there did not join. Not fixed.

## Known limits: few shops

The imported city grows far fewer shops than the OSM city has. This is the game's rule, not the import, and the importer does not change it.

- **Rule (read from Game.dll 1.6.4f1):** commercial demand is per resource. A resource has demand only while the shops' available service is under `DemandParameterData.m_CommercialStorageMinimum` (40%). `ZoneSpawnSystem` grows a commercial building only if the demand for the resources it sells is above 0. Shops sit at about 50% stock whatever their number, so demand is 100 for the first ~16 shops and then 0.
- **Measured (six-area city, vanilla demand):** 48 shops in 42 commercial buildings for 10.5k citizens (4.6 per 1,000 citizens), each shop at about 2,200 of 2,500 stock. About 13.8k commercial-zoned cells stayed unused, so zoning and spawning are not the limit. Shopping works: of 52,103 citizen searches, 73% succeeded, 21% could not afford, 3,240 found a stale destination, 9 hit empty stock, 24 failed to path.
- **Demand mods do not fix it:** InfiniteDemand and DemandMasterControl "Maximum Demand" mostly add residential and mixed buildings that stand empty; shop counts stayed at 6-8 pure commercial buildings. `m_UnlimitedDemand` only sets the aggregate demand, not the per-resource demand that shop growth checks. DemandMasterControl does not expose the storage minimum. So neither is listed as a recommended mod.
- **The one lever that works:** setting `m_CommercialStorageMinimum` to 80 gave 226 shops for 3,634 citizens after 40 minutes (62 per 1,000) and demand stayed 100, growing about 25 properties per 5 minutes with shops idle at ~50% stock. It is on/off, not a dial: above ~50 it never stops. A proper fix would need a controller that raises the value until a target shop density is reached and then restores 40. That is gameplay balance and was left out of the importer on purpose; a demand mod would be the right home for it.

## Not verified

- The essentials edge fix, and anything that needs a new generate.
- Pollution in the water pipes with fluid flow off.
- The six rectangles are my approximations of the neighbourhoods (OSM has only a point for each); "West Lake" I took to be Westlake on the west shore of Lake Union.

## Verification run: fresh Seattle import after the missing-lane fixes (21 November)

Same six neighbourhoods, same settings as the second playthrough, nothing placed by hand, final build (height fix
everywhere, front check at 5 m for garages and park buildings and at 7 m for the essentials, not for the OSM-sited
services). Import and city start worked on the first try (104 of 348 services, 144 of 184 essentials, 10 transformer
stations, 930 power-line edges). The city reached 5,045 citizens in about 1 h 35 min at 3x speed and was paused at
6,187 citizens (population 5,176 on the autosave); saved as `Seattle-verify-5000`.

| | Second playthrough (5,083) | This run (5,045-5,176) |
|---|---|---|
| Agents with a failed or stuck path | 0 | 0 of 6,536 |
| Water notifications | 20 | 35 |
| Sewage notifications | 27 | 42 |
| Electricity notifications | not counted | 33 |
| Garbage notifications | 2 | 12 |
| Average happiness | 67 | 65 |
| "No Car Access" | 104 (72 on one fire station) | 62: 53 on one police station (153.8, -3372.6), 9 on one garage (-2190.9, -1268.6) |
| "No Pedestrian Access" | 42 | 227: 216 on one ParkingHall01 garage at (-1451.2, -2894.1) |
| Dead End / Track Not Connected / Powerline Not Connected | 102 / 30 / 17 | 96 / 30 / 17 |

Three buildings carry 278 of the 756 icons. New this run: the large garage (ParkingHall01, 95 x 112 m) shows 216 "No
Pedestrian Access". Its ground-level street links are fine (`building_links`), but `route_sweep` finds 178 isolated
pedestrian lanes inside it, on its upper floors and ramps. In the editor right after generation it showed no icons
(131 pedestrian lanes) and in the unfixed city it showed 2; I did not find out what changes in the running city. Not
checked whether the height or front-check change caused it: the earlier city's save could not be loaded to compare
(the game does not list copied save files).

**The garage's 216 icons were stale, and are fixed.** Marking the garage Updated cleared all 216 (the police station's 53
and the other garage's 9 "No Car Access" stayed: those are real). A fresh ParkingHall01 placed in the same city has the
same 178 isolated lanes on its upper floors and never gets an icon, so the lanes are how the vanilla garage is built.
The icon came from the city start: this mod marks every junction Updated once so the game rebuilds their lanes, and a
building checked while a street's lanes were half rebuilt keeps a "No Pedestrian Access" or "No Car Access" icon, because
the game's connection check only runs again when the building's own lanes change. The access counts of the verification
city were identical (227 and 62) at every snapshot over 1.5 hours. Fix: `OsmCityStartSystem` marks buildings that still
carry an access icon Updated once, 900 frames after the junction refresh (`RecheckAccessWarnings`). On a fresh import:
"No Pedestrian Access" 227 -> 11, "No Car Access" 62 -> 62 (the real ones), 6 buildings re-checked.

Also seen: a `System.ArgumentOutOfRangeException` from the editor's prefab-hierarchy UI
(`EditorHierarchyUISystem`) once per frame during the editor import (12,756 times), and as an error dialog
("Continue" or "Quit game") in the main menu afterwards. It does not recur in the running city; cause not found.


**The three unreachable pocket parks (22 November): cause not found, so they are removed at the city start.** All three
"No Pedestrian Access" icons left after the access re-check were on PocketPark01 (3 of 17; none of the other 76 park,
playground and dog-park buildings). Read from the game (`ConnectionWarningSystem`, `CheckOwnersJob`): the icon is raised
on a lane the building owns (here the connection lanes of its two Hangaround Areas) when that lane's path nodes are not
shared with any other lane. Marking one park Updated did not clear it. What did not tell the bad parks from the healthy
ones: curve position on the street edge, distance and angle to the street, setback, road type (Small Road and Large
Road Divided in both groups), nearby footpaths, the height difference to the sidewalk lane (0.8, 3.4 and 0.0 m against
-1.1 to 1.8 m), the sub-areas (two Hangaround Areas and a Tiles Surface in all) and the lane flags. Rebuilding a bad park
in place with the bridge's `rebuild_building` made the game exit without a log, twice. Mitigation: `OsmCityStartSystem`
deletes CityPark and PocketPark buildings that still carry "No Pedestrian Access" 900 frames after the re-check
(`RemoveUnreachableParkBuildings`). On the saved six-area city it removed exactly the three, the game kept running, and
no building carries an access icon (14 PocketPark01 left).

**"Pipeline Not Connected": 12 water towers with no street, fixed (23 November).** The 13 icons were 12 water towers and one
street. All 12 towers were essentials (the step that sizes water towers to the zoned housing) and had no road link, so their
pipe marker node (a single node in front of the building) joined no street. Logging each tower's plan (position, front, gap to
the nearest street, edges deleted for it) and matching it to the loose ones in the city showed two causes. Nine had the street
they faced removed: an alley or driveway under the footprint (the placement deletes "minor" nets under a building on a site, and
the street index counts an alley as an entrance street), a stub chain, or an edge deleted for a building planned just before (the
index was not updated for earlier plans). Two small towers stood 4 m from a wide street with their front facing along it, not
towards it, and the game links no road to that. One more shared a street with a tower that took it away. Fixes in
`TryPlaceService`: a candidate is rejected when no entrance street within 6 m of the front middle would remain once its deletions
are counted (`ServiceNetIndex.Hit.Street`), and when the nearest street is not within 60 degrees of the front direction
(`StreetFacesFront`). Same import, six areas: towers with a pipeline icon 12 -> 0, buildings without a road link at city start
32 -> 21, "Pipeline Not Connected" 13 -> 1 (the one left is a street), icons in the city 199 -> 151, no access icon anywhere.
Services placed 97 of 348 (unchanged), essentials 141 of 184 (142 before; one police station fewer).
Also found: `play_map` started the city in the editor's process and the game exited within seconds of the city start, twice (the
full Seattle city after the editor's memory use). The same map started with `new_game` in a fresh process runs fine, so the
test scripts now save the map, restart the game and start the city from the main menu.
Left: "Track Not Connected" (30: street tram lanes, 15 pairs, central-west) and "Powerline Not Connected" (17: 15 high-voltage line
pieces, a ground cable and a transformer station, mid-map).

**"Track Not Connected" on the street trams: 13 clusters, 9 of them real line ends, one fixed (23 November).** The 30 icons sit on tram
lanes (the game raises it for any tram-capable lane end with no lane to continue on) in 13 clusters of 2-5 icons. Matching them to
the OSM tram ways (railway=tram, 32 ways, 9 free ends): nine clusters are within 1-63 m of a real end of a way (the Westlake terminus
of the South Lake Union line, the Capitol Hill and Pioneer Square ends of the First Hill line, and the dead-end yard tracks of both
maintenance spurs), so the game is right that the track stops there and nothing is to fix in the import. The other four are on the
line itself (2-34 m from the OSM way): breaks in a continuous line, at junctions where the street edges before and after do not both
carry the track. One was a street sliver: a turn curve leaves 1.3 m of street between its end and the junction, and
`OnTramStretch` gave that edge tram tracks because its middle lay 0.65 m past the stretch's end, inside the 3 m reach, so the track
led into the junction and stopped. An edge now counts only when its middle is no further beyond a stretch's end than a quarter of its
own length (`TramStretchOvershootShare`). Same import, six areas: tram edges 343 -> 341, "Track Not Connected" 30 -> 28 (the sliver's
cluster is gone), nothing else changed. Left: the three line breaks near (-1676, 740) and (-1883, 712) on the South Lake Union line
(the street run stops at a junction with a pair of turn curves through the next node; the next street edge carries no track) and at
(-220, -2245) on the First Hill line; not traced further.


**The three line breaks traced: one fixed, two left (23 November).** The parser bench (`agent-bridge/parser-bench`) only simplifies road points
and checks heights when run with `--terrain`; without it the tram matching differs, so use it for tram checks.
(1) (-1676, 740): `MergeStreetTrams` matched a tram point to a street in the street's direction (`OnRoad`, which also sets where the
right-of-way piece joins the street) but recorded the street's track stretch from the nearest point on the street (`ProjectOnWay`), which at
this junction was the junction itself. The street carried track from the junction while the piece joined 6 m further on: a spur ending in
the junction. The stretch now starts at the same match the piece joins at, and zero-length stretches are no longer recorded. Fixed: "Track Not
Connected" 28 -> 26, nothing new.
(2) (-1883, 712): the Terry Avenue street run reaches the junction with Valley Street and the right-of-way track starts there, heading
east: a 90 degree turn inside a five-way junction, which the game does not link. Needs a turn curve from a street onto a right-of-way
track (`BuildTramTurn` only does street to street). Not done.
(3) (-220, -2245): a tram point between the two one-way carriageways of South Jackson Street was matched to the other carriageway, so the
westbound one lost 13 m of track before the junction. Extending such stretches to the junction (11 places) put the track there, but the
carriageway turns 60 degrees at a vertex 6 m before the junction, the two track edges meet at that corner and the game does not link
them: same icon, so the extension was taken out again. Fixing it needs the corner smoothed in the road itself.
