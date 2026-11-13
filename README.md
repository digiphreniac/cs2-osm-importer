# cs2-osm-importer

A **Cities: Skylines 2** mod that imports real-world road network data from **[OpenStreetMap](https://wiki.openstreetmap.org/wiki/About_OpenStreetMap) (OSM)** XML files and procedurally generates the corresponding road networks inside the game world.

#### Dependencies
* Unified Icon Library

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
> Loading may freeze the game for a few seconds while the file is parse.

### 5. Generate roads
Choose which loaded road types to generate, then click **Generate Roads**.

> [!NOTE]
> Generation can take some time, especially for dense road networks.

| ![Image of Import Data tool menu section](cs2-osm-importer/Properties/mod_tool_menu_p1.png) | ![Image of Generate Roads tool menu section](cs2-osm-importer/Properties/mod_tool_menu_p2.png) |
|:-------------------------------------------------------------------------------------------:|:----------------------------------------------------------------------------------------------:|
|                                       1: Import Data                                        |                                       2: Generate Roads                                        |

## Known issues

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
  and they cannot be moved (bulldozing works).
- **Power and water come in from outside the map.** With **Power and water** ticked (on by default), Generate builds
  the OSM transmission lines (power=line as high-voltage lines, power=cable as ground cables) and a transformer station
  at each substation a line reaches; the lines that leave the map end past its edge, where the city imports power (on
  full Seattle: 100 km of line, 10 imports, 8 transformer stations). CS2 streets carry the low voltage and the water
  and sewage pipes themselves, and OSM barely maps distribution lines or mains, so neither is imported: a water pipe
  runs from each street that leaves the map out past the edge instead (56 on full Seattle), for fresh water in and
  sewage out. A transformer station that does not fit at its substation is left out; lines ending there meet at the
  substation so power still passes on. A substation no mapped line reaches gets no station (Seattle's downtown
  feeders are underground and unmapped). In a full-Seattle city 96% of buildings had power and 97% water.
- **The import is cut at the edge of the playable area.** OSM extracts hold whole ways, which run past the 14.3 km square
  the game builds on. Ways are clipped at its edge: motorways, trunk, primary, secondary and tertiary roads and railways
  end just past it, where the game makes each an outside connection (on full Seattle: I-5, I-90, SR 520, SR 99 and about
  60 arterials, and 23 railway lines); other roads and paths end 10 m inside it. Parks and parking lots outside are left
  out, and parking lots that cross the edge are cut back 10 m inside it.
- **Starting tiles only.** With this option Generate builds only the map's starting tiles, and across the whole map the
  highways (with their ramps) and railways that tie them to the outside connections; with **Keep arterials outside**,
  primary roads too. Other streets end at the edge of the starting tiles.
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

## How it works (for developers)

The mod follows CS2's **ECS pattern** with a custom `OsmImportDefinition` component and two systems:

- **`OsmImportSystem`** (extends `GameSystemBase`) — handles the full import pipeline via a **state machine** (`WorkPhase`: `Idle` → `LoadData` → `QueueDefinitions` → `WaitForGameApply` → `DeleteRoads`). Road segment generation is **frame-budgeted** (128 segments per frame) to avoid blocking the game loop.
- **`OsmImporterUISystem`** (extends `UISystemBase`) — bridges the in-game UI to the import system.

The UI registers React components into the game UI and communicates with the C# backend through `ValueBinding`/`TriggerBinding` data bindings.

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
