# cs2-osm-importer

A **Cities: Skylines 2** mod that imports real-world data from **[OpenStreetMap](https://wiki.openstreetmap.org/wiki/About_OpenStreetMap) (OSM)** XML files and generates it inside the game world. It builds the road network, and it can also add rail, parks, lakes, zoning and more, so you can jumpstart rebuilding your favorite cities.

![Comparison of mapped OSM data and the generated Cities: Skylines2 map of New York](cs2-osm-importer/Properties/01-new-york-osm-data-to-game.jpg)

## What it generates
- Roads of every type
- Pedestrian pathways
- Bridges and tunnels
- Railways, light rail and street trams

### Extras (optional)
- Parks, parking lots, lakes and piers
- Land zoning (Note this data is not always reliable in OSM)
- Public services (i.e., schools, hospitals, fire stations)

|                                                          New York                                                           |
|:---------------------------------------------------------------------------------------------------------------------------:|
| ![A game of NYC (Central Park) started with the OSM importer mod](cs2-osm-importer/Properties/02-new-york-central-park.jpg) |

|                                                      Seattle                                                      |
|:-----------------------------------------------------------------------------------------------------------------:|
| ![A game of Seattle started with the OSM importer mod](cs2-osm-importer/Properties/07-seattle-neighbourhoods.jpg) |

#### Dependencies
* Unified Icon Library
* I18n EveryWhere

Map data: © [OpenStreetMap contributors](https://www.openstreetmap.org/copyright) (ODbL).

## Usage
### 1. Download OSM Data
OSM data can be downloaded from a variety of sources. \
I recommend [terraining.ateliernonta.com](https://terraining.ateliernonta.com) (see the [GitHub repo](https://github.com/nonta1234/terraining-heightmap-generator#readme) for details).

> [!NOTE]
> It is recommended that you also download heightmap data at the website [terraining.ateliernonta.com](https://terraining.ateliernonta.com).
> 
> [Learn more about heightmaps in Cities Skylines II](https://cs2.paradoxwikis.com/Map_Creation#Heightmaps)

### 2. Launch editor
Open the in-game editor.

![Image of open-editor button](cs2-osm-importer/Properties/open_editor_button.png)

### 3. Open OSM Importer Tool
Select **OSM Importer Tool** in the editor to open the mod tool panel.

![Image of Mod Toggle button](cs2-osm-importer/Properties/mod_toggle_button.png)

### 4. Import the OSM Data
Use **OSM file path** to pick your `.osm` file. Adjust options if needed, then click **Load OSM Data** and **Continue**.

To prioritize important roads, optionally set **Priority roads file** to a `.txt` file with one road name per line. Matching roads are imported first, but only when their road type is selected in the import filter.

> [!NOTE]
> Loading may freeze the game for a few seconds while the file is parsed.

### 5. Generate roads
Choose which loaded road types to generate, then click **Generate Roads**.

> [!NOTE]
> Generation can take some time, especially for a whole city. Full Seattle (about 47,000 mapped ways) takes about two minutes for the roads, then the lakes keep filling for a few minutes and the panel shows "Lakes filling" until they are done. Wait for that to go away before saving the map. Set the heightmap and the sea level before generating (see Known issues).

![The mod tool panel in the map editor, with the generate options open](cs2-osm-importer/Properties/04-mod-panel.jpg)

### 6. Start a city
Save the map and start a new city on it. Zoning (if ticked) is applied when the city starts.

## Known issues

<details>
<summary>Show the known issues</summary>

- **Some parking lots are not connected to a street.** A small share of imported surface parking lots (under 3% in the
  test areas) are built with their pavement and stalls, but cars cannot reach them. Known causes:
  - Another network lies between the lot and the street at the entrance point, such as a separately mapped bike path
    (cycleway) or tram line. The lot's entrance links to that network instead of the street.
  - The entrance is aimed at a tight bend in the street (suspected, not confirmed).
- **Roads can overlap railways.** Street trams mapped along a road are built as tram tracks on that road, with a
  curved track at each corner where the line turns onto another street. Service roads running along rail tracks
  (rail yards) are left out, and one-way carriageways either side of a track in a median (Martin Luther King Jr Way)
  are moved out to clear it. Streets with freight track mapped along them (Colorado Ave S, the Marginal Ways in
  Seattle) still lie on the track.
- **Zoning is applied when the city starts, not kept in the map.** With **Zoning** ticked, Generate zones the land
  along the roads from what OSM records there: building types (house, apartments, retail, office, warehouse...), land-use
  areas, and shops and offices mapped inside buildings. Schools, parks, churches, rail land and the like stay unzoned.
  With **Zone gaps from neighbours**, frontage OSM records nothing about takes the zone of the zoned frontage next to it.
  A saved map does not keep zoning, so Generate also writes it to `ModsData/cs2_osm_importer/zoning`, and a new city
  zones itself from the file that matches its roads (the 20 newest files are kept). A map generated again without
  zoning still matches its older file, so delete that file to start the city unzoned. The game grows its own buildings
  on the zones as demand allows. Map tiles the city has not bought block zoning, so only the starting tiles are zoned,
  unless the map was generated with **Unlock all tiles** (on by default: every city on the map then unlocks all tiles and
  is zoned whole; untick it to buy tiles as usual).
  Cells within 25 m of the playable map edge, or beyond it, are never zoned (generate option `ZoneEdgeInsetMeters`):
  houses that grew there stood where the streets are cut off, with no pavements, pipes or power (273 "No Pedestrian
  Access" icons on full Seattle). The option `ZoneOnlyAreas` zones only inside given rectangles, for testing one part
  of a city: `name:south,west,north,east` in degrees, areas separated by `;` (OSM has no neighbourhood outlines, only a
  point per neighbourhood). With six rectangles round Downtown, South Lake Union, Westlake, Queen Anne, Capitol Hill
  and Beacon Hill, full Seattle zones 34,489 columns (92,797 cells) instead of over 500,000.
- **Only some public services get a building.** With **Service buildings** ticked (off by default), Generate places
  OSM schools, colleges and universities, hospitals and clinics, cemeteries, fire and police stations, prisons, town
  halls and post offices as the largest vanilla service building of their kind that fits, front on a street. Each
  group has its own tick box. A building fits when it stays inside the service's grounds (school grounds, a campus) or
  covers the service's own building without covering the buildings next to it, and stands on no street. Inside the
  grounds, the campus's own driveways, footpaths, parking lots and the importer's garages and park buildings under it
  are removed; streets, cycleways and railways never are. The vanilla buildings are large next to city blocks (the
  smallest school is 48 x 64 m, the hospital 184 x 80 m), so in dense areas many do not fit and are left out with a
  log line: on full Seattle 97 of 330 services are placed, and a hospital campus often gets a clinic. CS2 has no
  library, kindergarten or courthouse building, so those are not placed. A city started on the map pays upkeep for
  each building from the start; they work like built ones (staff, students, patients) but count towards no milestone,
  and they cannot be moved (bulldozing works). Every placed building is set at the ground height of its front, not of its middle: on a slope the game links a
  building to a street only when they are within a few metres of the same height, and a building without that link
  shows "No Car Access" or "No Pedestrian Access". Garages, park buildings, the OSM-sited services and the essential
  services also go only where their own roads and paths reach the street along the whole front (a clinic's car entrance
  sits 32 m to one side of its middle), clear of junctions and street ends (garages and park buildings also clear of
  footpath ends); the street a service faces must lie in front of its front edge and stay: not an alley or driveway deleted
  for it or for a building planned just before it (12 of 79 water towers once stood with no street and no pipe). A few vanilla pocket parks still come out with "No Pedestrian Access" that nothing clears (3 of 17
  PocketPark01 on the six-area Seattle city; the cause is unknown). Nobody could walk to them, so when a city starts
  from the map, park buildings (CityPark, PocketPark) that still carry the icon after the re-check are deleted, and a
  log line names them; the park's grass and trees stay.
- **Power and water come in from outside the map.** With **Power and water** ticked (on by default), Generate builds
  the OSM transmission lines (power=line as high-voltage lines, power=cable as ground cables) and a transformer station
  at each substation a line reaches; the lines that leave the map end past its edge, where the city imports power (on
  full Seattle: 100 km of line, 10 imports, 8 transformer stations). CS2 streets carry the low voltage and the water
  and sewage pipes themselves, and OSM barely maps distribution lines or mains, so neither is imported: a water pipe
  runs from a street that leaves the map out past the edge instead, for fresh water in and sewage out. Only 1 is
  built by default (the generate option `MaxWaterConnections`; more are spread round the map sides, -1 builds one
  beside every street that leaves the map, 56 on full Seattle, 0 none). The game's water pipe solver gets much slower
  with each connection on a city-sized network: on full Seattle 1 pipe left the simulation at about 47 frames a second,
  4 pipes caused about seven 1.5 s stalls in 40 s, 16 cost the main thread 244 ms a frame and 56 cost 454 ms with
  stalls of 10 s and more.
  A transformer station that does not fit at its substation is left out; lines ending there meet at the
  substation so power still passes on. A substation no mapped line reaches gets no station (Seattle's downtown
  feeders are underground and unmapped). In a full-Seattle city built with 56 water pipes, 96% of buildings had power
  and 97% water. A pipe from the map edge supplies little by itself: with 1 pipe and no local source, a city five
  minutes old (210 buildings) had its water network in one piece and no pipe at capacity, yet only about 2,200 units
  reached the buildings nearest the pipe, and homes showed "not enough water" and "backed up sewer". More pipes help
  coverage but cost frame time on a grown, zoned city (measured at about 5 minutes, 30 s profile): 1 pipe supplied
  87 of 165 buildings (22 frames a second), 4 pipes 137 of 150 (14 fps, two stalls over 1 s), 8 pipes 64 of 70
  (1.6 fps, 10 s stalls), 16 pipes 70 of 76 (2.8 fps). So the default stays at 1. A local water source does far more:
  each vanilla water pumping station or tower adds 15,000 units of capacity inside the city, and the two OSM water
  towers placed on full Seattle raised what 1 pipe delivered from about 2,200 to about 17,000 units.
  **Essential services** (generate option `GenerateEssentials`, off by default, needs Zoning): where OSM maps few of
  them, Generate places water towers (30,000 units each, no water source needed: the pumping station draws surface
  water and delivers nothing away from a shore), sewage plants, landfills, cemeteries and police and fire stations and
  clinics for the housing the zoning made room for, about one tower per 2,000 citizens of zoning, one plant per 15,000 and
  one of each other building per 3,000-8,000, by the same placement rules as the OSM services (a spot near the wanted one,
  on a street, nothing in the way, at least 120 m inside the map edge). On the six areas of full Seattle it placed 149 of
  184 (73 towers, 14 plants, 13 cemeteries, 26 clinics, 19 police stations, a landfill; no room for 35, most of them
  fire stations and landfills). A city played to 5,000 citizens on it needed no hand-placed building: 20 water and 27 sewage
  notifications at 5,083 citizens, against about 100 and 40 at 5,400 citizens with the 10 sewage plants and 48 pumps
  placed by hand in the first playthrough.
  Water, sewage and power facilities that OSM maps (water towers, water works, water pumping stations, wastewater
  plants, power plants by fuel, wind turbines) are placed as vanilla buildings by the same rules as the public services
  below, with this option, not **Service buildings**. A point with no building around it gets 60 m (or 140 m) grounds. On
  full Seattle 2 of 18 are placed (two water towers, which the game builds as pumping stations): the mapped ones are small sewer pump stations, siphons and
  overflow structures in dense blocks, and the vanilla treatment plant (96 x 80 m) and power plants do not fit between the
  streets there. Pump stations that pump sewage and rooftop solar panels are not placed.
- **Faster water network.** The game's water pipes run a second calculation (pollution carried through the pipes) on
  top of the supply. On a city-sized network it cost 25 ms a frame (1 s worst) with only the OSM sources and 113 ms (3.9 s
  worst) with 13 sources; with it off the cost is gone, render 11.9 -> 18 fps and simulation 50 -> 76 frames a second in
  the same city, and supply works as before. The mod setting **Faster water network** (Settings > Performance, on by
  default) turns it off in any city with 50,000 or more street edges, new or loaded (the game does not save the flag).
  Pollution in the pipes was not tested with it off.
- **Only about 150 park buildings are built.** Every park keeps its grass and trees, but the vanilla park buildings
  (the ones that give leisure and attractiveness) are limited by the generate option `MaxParkBuildings` (default 150,
  -1 = no limit). Each park building carries a service coverage list over the street network that the game recomputes
  in the background; on full Seattle the 828 buildings an unlimited import builds (15.6 million list entries) cost about
  seven 1 s stalls in 40 s and a simulation at 51 frames a second, 300 gave 110 frames a second with brief hitches, and
  150 gave 137 frames a second with no update over 100 ms (188 with none). Each park's share (one building per 6000 m²,
  at most 12) is scaled down alike with at least one, and the biggest parks are served first: on full Seattle 150
  buildings stand in 104 of 481 parks.
- **The import is cut at the edge of the playable area.** OSM extracts hold whole ways, which run past the 14.3 km square
  the game builds on. Ways are clipped at its edge: motorways, trunk, primary, secondary and tertiary roads and railways
  end just past it, where the game makes each an outside connection (on full Seattle: I-5, I-90, SR 520, SR 99 and about
  60 arterials, and 23 railway lines); other roads and paths end 10 m inside it. Parks and parking lots outside are left
  out, and parking lots that cross the edge are cut back 10 m inside it.
- **Starting tiles only.** With this option Generate builds only the map's starting tiles, and across the whole map the
  highways (with their ramps) and railways that tie them to the outside connections; with **Keep arterials outside**,
  primary roads too. Other streets end at the edge of the starting tiles.
- **Import only some areas.** The generate option `ImportOnlyAreas` does the same cut for rectangles you give, in the format
  of `ZoneOnlyAreas` (`name:south,west,north,east;...`, degrees): streets, parks, parking lots and services outside them
  are left out, streets end just inside the edge, and highways and railways still run across the whole map. Useful to
  build one neighbourhood, or a city that is zoned in one part of the map without empty street grids around it. Not in the
  panel yet; it is passed with the generate options (for example by the agent bridge).
- **Streets that carry a tram get no painted bike lanes.** Cyclists ride in the road's own lanes there: with both on
  a street, trams could not be routed along it. (On full Seattle, trams can run both street tram lines end to end
  in both directions.)
- **Some bridges still sit too low over what they cross.** A bridge is lifted to clear what passes under it, and
  where it cannot rise enough the road, path or railway below dips under it. Where a junction is close to the
  crossing on both of them, neither can move far enough, and the deck clips the way below (about 240 of 2100 such
  crossings on full Seattle, mostly short footbridges in dense spots). A path that joins a bridge in the middle of
  its span is sometimes left unconnected there.
- **Generate lowers the ground under some bridges.** Heightmaps made from bare-earth elevation data fill in the ground
  under a bridge (the I-5 trench under Yesler Way is a bank in the Seattle heightmap), so a road passing under a bridge
  dips into a cut and the bridge would stand on walls instead of pillars. Where that happens, Generate lowers the map's
  heightmap in a trench under the bridge to the height of the way below (476 places on full Seattle). The lowered
  ground stays when the roads are deleted. Bridge points that would put a pillar in a road below are moved along the
  bridge to a clear spot when one is within 15 m; where none is, the pillar can still stand in the road.
- **Some marina docks are not connected to the shore.** Piers mapped as areas become walkways, and a free end joins
  the nearest path within 4 m; docks whose gangway to land is not mapped stay walkways of their own that citizens
  cannot reach (most of the failed walks in the Lake Union and Ship Canal test areas).
- **Lakes only fill where the heightmap has a lake bed below the shore.** Lakes, ponds and reservoirs are filled with
  constant-level water sources at the height of the ground just outside their OSM outline. That needs the heightmap's
  lake bed to sit below that shore (it does on Green Lake). A lake whose bed is at the same height as its shore is
  skipped, with a log line. Water bodies under 1000 m2 and rivers, streams and canals are not filled.
- **Lakes that would spill are left dry.** A water source keeps its level for as long as the city runs, so a lake whose
  rim has a gap or a low corner (a reservoir on a hillside) would feed a stream down the hill and slowly flood the valley
  below it over the game's first days (the Volunteer Park Reservoir raised the Lake Union valley to 46 m). Before filling,
  Generate floods the terrain below the lake's level from inside its outline; a lake whose water gets more than 60 m past
  its bounding box is not filled, with a log line ("would run over the shore"). Lakes are filled last, after the roads are
  built, because the roads cut into rims and slopes (the roads around the Volunteer Park Reservoir cut its rim from 126 m
  down to about 114 m), so the level and the check go by the finished terrain. The import itself finishes as soon as the
  lakes are started; they keep rising for a few minutes afterwards (the panel says "Lakes filling"), and the map should
  not be saved until that line is gone, or the sources stay at the level they had reached.
- **Generate removes the map's own trees that stand in water.** A map keeps its trees when a heightmap is imported onto it,
  so many end up in the new lakes and sea (on the Plains map with the Seattle heightmap, 84,000 of its 190,000 trees).
  Generate deletes the map's trees inside OSM water areas (lakes, rivers, canals, reservoirs; islands kept) and on
  ground below the sea level. Delete Generated does not bring them back.
- **Set the heightmap and the sea level before generating.** The importer does not set the sea level; it reads the
  map's. A lake at or below it gets no water sources of its own: the sea fills it (in the Seattle heightmap, Lake
  Union, Portage Bay and the Ship Canal sit at 0 m together with Puget Sound, so they only have water once the sea
  level is set above 0). Pier decks and shore paths are placed at generation from the lake or sea level, whichever is
  higher, so changing the sea level afterwards leaves them too low or too high. The water takes a few minutes to rise
  after the sea level is set; when piers stand in the sea, Generate waits for it ("Waiting for the sea to rise") before
  building, because the game would otherwise put some pier nodes on the still-rising water and the piers would end up
  under it. The wait gives up after 10 minutes with a log warning.
- **Raised shore paths add node offsets.** Paths along a lake shore that the heightmap's lake bed reaches under are
  raised 1 m above the water. With a higher water level more of them are raised, and the connectivity scan reports
  more nodes the game moved a few meters ("offset"): on the Lake Union test area 186 instead of 157 with the sea level
  at 2 m instead of 0 m (overlapping and dead-end counts unchanged). Offsets are usually harmless, and the link to the
  raised points is suspected, not confirmed.
- **Lakes take a few minutes to fill.** The water rises slowly while the roads are built (filling a deep basin all at
  once sloshes over low spots of the shore), and the import finishes once the lakes are full. Deleting the generated
  network removes the water sources; the water already there drains away on its own.
- **Piers are walkways, and a few marina joints stay open.** `man_made=pier` lines become footways on a deck 1 m above
  the water. Pier areas get a walkway down their middle (their skeleton); shapes it cannot read are skipped, with a
  log line. Pier ends near a path or another pier are joined to it. A pier with no path within 35 m (a swimming raft
  out in the lake) is left out. A dock mapped twice (a line and an area, or two lines within 3.5 m) is built once. On
  the Lake Union test area (about 400 piers), a few joints near piers still do not connect: two pier ends stop about
  3 m short of a bike path, and a few short dead-end stubs sit where an added shore connector meets a sloped bank.
  Where the lake has no water (see above), the piers stand over a dry bed.

</details>

## How it works (for developers)

The mod follows CS2's **ECS pattern**. Everything it builds starts as a creation definition tagged with a custom `OsmImportDefinition` component, and the game applies those the same way it applies the ones its own tools make.

The pieces, most of them registered in `Mod.cs`:

- **`OsmImportSystem`** does the work. It is one big class split into partial files by feature (`.Lakes`, `.Parks`, `.Zoning`, `.Services`, `.Utilities` and so on). It runs as a state machine over many frames: load the data, queue the roads, wait for the game to apply them, then add the extras (parking lots, parks, zoning, services, power and water). Lakes are started last and keep rising after the import itself has finished.
- **`OsmImportPanelSystem`** and **`OsmImportToolSystem`** are the editor side: the panel you see in the map editor and the tool behind it.
- **`OsmCityStartSystem`** runs when a new city starts from a saved map. Some things do not survive the trip (buildings lose their road link, junctions lose crosswalk lanes), so it marks them for the game to rebuild.
- **`OsmImporterUISystem`** connects the React UI in `ui/` to the C# side with `ValueBinding` and `TriggerBinding`.

Reading the OSM file is `OsmParser`, split into partial files the same way (ways, parks, parking, power, services and so on).

Some code is wrapped in `#if DEBUG`, so it only exists in Debug builds. Publishing builds in Release, so anything outside those blocks that calls into them will not compile there. After changing code near a `#if DEBUG`, build both configurations.

### Version bumping

Use `bump-version.ps1` to update both the mod publish version and `ui/mod.json` in one step:

```powershell
./bump-version.ps1 patch
./bump-version.ps1 minor
./bump-version.ps1 major
```

If you omit the argument, it defaults to `patch`.

## References

- [Cities Skylines II Modding Toolchain](https://cs2.paradoxwikis.com/Modding_Toolchain) - helpful for getting modding development environment
- [CS2 Modding documentation](https://cs2.paradoxwikis.com/Modding)
- This project was based off of the [Cities Skylines OSM Import mod](https://steamcommunity.com/sharedfiles/filedetails/?id=1957515502).
- Related tools/mods:
  - [cs2-minneapolis-osm-toolkit](https://github.com/Osyanne/cs2-minneapolis-osm-toolkit): Real-world GIS data from OpenStreetMap
- Mod [Find It](https://mods.paradoxplaza.com/mods/77240/Windows) was vital in the development of this project. It is incredibly useful for referencing prefabs



### Feedback
Report bugs, request features, or provide general feedback by creating an [issue on the Github repo](https://github.com/digiphreniac/cs2-osm-importer/issues). \
Please look at the existing issues before creating one to avoid creating duplicates.
