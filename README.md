# Mission Gunner

A BepInEx mod for Ravenfield.

## Install and activate AHEADS

Subscribe to [AHEADS DE on the Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3710594867)
with the Steam account you use to play Ravenfield. The Workshop item serves as the install page.
Install BepInEx 5 for Windows x64 and follow the [GitHub installation guide](https://github.com/HanzCEO/AHEADS#install-from-github).

Start or restart Ravenfield after subscribing. AHEADS verifies the current Steam account before
loading its mutators. If that account unsubscribes or changes while Ravenfield is running, AHEADS
stops and requires a restart after the subscription is restored.

## Refreshing the game decompilation

Run `powershell -NoProfile -ExecutionPolicy Bypass -File .\refresh-decompilation.ps1` after a game
update. It reads the installed game without launching it, preserves the previous reference set under
`..\_tools\RavenfieldRefs-history`, refreshes `..\_tools\RavenfieldRefs`, and exports the gameplay
assembly to `..\_tools\RavenfieldDecompiled\<assembly-hash>`. Each snapshot has a `snapshot.json`
with its full SHA-256 and source timestamp. The refresh keeps all completed snapshots and reuses
matching ones. Decompiled game source stays outside this mod's Git repository.

The December 12 refresh uses assembly SHA-256
`9DEEBD908AF32D1CFE2C1C98598685BE7ED0EC084FC4CE73CAF083E063C5DE69`.
`build.ps1` still builds against the installed game's assemblies. Neither script launches Ravenfield.

The December 12 game update changed only `Assembly-CSharp.dll`. Unity stayed at 2020.3.49f1, and
`Assembly-CSharp-firstpass.dll` and `AstarPathfindingProject.dll` are byte identical to December 3.

Run `powershell -NoProfile -ExecutionPolicy Bypass -File .\tests\run.ps1` for standalone callout
policy tests, `.\tests\run-math.ps1` for the direction-sector and magnification tests, and
`.\tests\run-callsigns.ps1` for the short callsign form. These tests exercise the production decision code with small game API
doubles.

`.\tests\run-voice.ps1` checks the voice server instead. It runs the real sidecar against the
Pocket TTS installed for the game and speaks the plugin's protocol to it, so it needs that install
but not the game. It covers a line streaming back in blocks, the cache, a request a worker cannot
read, two lines at once, and the case that used to silence a whole match: a synthesis process that
never reports its port.

## Enabling AHEADS mutators

Enable optional features in the mutator list. The game shows an AHEADS prefix before each name.
Tick the mutators you want when you set up a match. A feature runs when both its mutator and its own
settings box are enabled. The game saves your selections with the match setup.

Related features share a mutator.

| Mutator | Groups on its settings button |
| --- | --- |
| `Full Vegetation Render` | 1 - full vegetation render |
| `Vision Pro` | compass, Harp Visor, and optional View Controls |
| `Bot Mechanics` | 2 - concealment, 3 - bot navigation and milsim movement, 4 - bot route variety, 5 - ragdoll stance |
| `Ear Pro` | 9 - electronic hearing protection |
| `Suppression` | 11 - near misses, concussion, bots that will not walk into fire |
| `The Brotherhood` | fire team, command wheel, squad and platoon radio, squad tactics, and optional Field Map |
| `Nerve System` | 14 - what the player feels. It starts with dying |
| `FX` | 15 - explosions |
| `Inventory` | 16 - backpack, equipped gear, nearby loot, and custom items |
| `Shoot Through Walls` | 17 - what a round does to the cover it hits |
| `Ammunition` | 18 - individual magazines, inventory transfers, and ammo supply API |
| `VehicleSense` | 19 - friendly vehicle avoidance, ground navigation, and mounted gunnery |
| `Injuries & Medical` | localized injuries, bleeding, downed actors, and casualty rescue |
| `Stamina` | exertion, rest, and jumping |
| `Weapon Handling` | resting weapons, steady aim, blind fire, and malfunctions |
| `Explosives` | damaging fragments from explosive grenades |

Ticking a mutator does not switch its features on by itself. Each feature has its own tick box on
the mutator's settings button, under a header naming it, and every box starts enabled. Tick
`Bot Mechanics` to run all four bot features. Switch `Bot Route Variety` off there and the other
three keep running. That is the difference from unticking a mutator - the feature's settings
survive, so a later match with it on again has your sliders and dropdowns back.

Use each mutator's settings button in Instant Action to change its gameplay settings and save
them with your match setup. Vision Pro includes compass width and visor ranges. Bot Mechanics
includes navigation, route variation, concealment, ragdoll stance and milsim movement controls.
Suppression includes player effects and bot reactions. The Brotherhood includes fire team size,
wheel layout, voice volume, tactics and platoon controls.

### AHEADS input bindings

Scroll to the **AHEADS** section in **Settings > INPUTS**. Select a binding and press a key or chord.
Click the active binding to assign a mouse button. Escape cancels. Right-click a binding to clear it
or middle-click to restore its default. Changes save immediately and apply across matches. Shared
bindings display an inline warning naming the other AHEADS or Ravenfield actions using the key.

AHEADS imports shortcuts from your last saved Instant Action setup and older config entries
on the first content load. Changes made in Inputs take precedence over those old settings.
The default ammo shortcut follows the pickup key with Alt. The default support rifleman shortcut
follows Cover me with Shift. Set either action directly to give it an independent binding.

Where a feature table below lists a BepInEx config section, its gameplay values seed the corresponding
mutator controls. Saved match values take precedence. Config master switches still gate their
features, and the mod cache and load profiler use the config during startup.

The game only knows mutators from content mods, so the plugin adds these to its list
(`Mutators.cs`) whenever the game finishes loading content. The game renders a mutator's
`labels` as header rows, which is the grouping, and skips them when it saves the setup. A saved
mutator is matched by **name**, so renaming one drops it from setups saved before the rename.

## HUD and menu priority

Ravenfield's pause, settings, scoreboard, objectives, and loadout screens take focus first.
The commander map and expanded map show map labels, routes, and contacts. The commander's order
popup takes focus over those annotations. Inventory takes priority over the command palette and
hides the native gameplay HUD while open. The compass, visor, radio text, squad status, and
pickup prompt follow their own settings during regular gameplay. Ravenfield's stock HUD switch
controls its own HUD. Suppression and blast overlays draw behind those
mod HUD elements. The deployment notice appears while waiting to spawn outside loadout.

## Bot vehicle team-kill protection

The mod always blocks damage and knockdown when a bot-driven vehicle hits an allied bot. It also
blocks crash damage to vehicles carrying allied bots when another bot-driven vehicle hits them.
Protection still applies while a vehicle coasts after its bot driver gets out or dies.

## Feature 1 - full vegetation render, culled by distance

Ravenfield fades vegetation out very aggressively, and it does so the same way on every machine
regardless of your graphics settings.

| Where | What it does |
| --- | --- |
| `Options.Apply(bool)` | Multiplies `Terrain.detailObjectDistance` by `0.15` / `0.5`, or zeroes grass entirely on the lowest vegetation setting. Only raises basemap distance at the top terrain setting. |
| `MapMagicDemo.LodDisable.Update` | Walks every spawned tree/bush and sets `LODGroup.enabled = false` once the camera is beyond `maxDist` (500 m by default). |
| `MapMagic.Chunk.SetSettings` | Feeds MapMagic's own `treeDistance` / `treeBillboardStart` into each terrain chunk. |
| Unity terrain tree pipeline | Swaps trees for impostor billboards past `treeBillboardDistance`. |

This mod patches all of those, and then owns the distance question itself - full detail where it is
actually seen, cheaper levels of detail further out, and nothing at all past the draw distance.

### How vegetation is actually drawn

**The trees on these maps are ordinary GameObjects with `LODGroup`
components, not Unity terrain trees.** The terrain in this game reports `treeInstanceCount = 0` and
`treePrototypes.Length = 0`, so `treeDistance`, `treeBillboardDistance`, `treeLODBiasMultiplier` and
`treeMaximumFullLODCount` never affect a single tree. (They are still set, in case a map ever does use
terrain trees, but they are not what fixed this.)

Two Unity behaviours matter, and both caught us out.

1. `LODGroup.enabled = false` **freezes** the object on whatever LOD it already had, so distant
   vegetation stays on its cheapest mesh. It does not show full detail.
2. But `enabled = false` also stops the group **culling** the other levels, so all LOD meshes draw at
   once and appear stacked on top of each other.

Pinning every object to `ForceLOD(0)` with the group left enabled gives the no-LOD look, but it also
means the whole level draws at full resolution forever - that is the frame cost these maps show. So
`VegetationCuller` keeps each object in one of three distance bands around the camera, with 10%
hysteresis so nothing on a boundary flips every frame.

| Band | What happens | Why |
| --- | --- | --- |
| **Full** | `ForceLOD(0)` and enabled, inside `Full detail distance` | the no-LOD look, where it is actually seen |
| **LOD** | `ForceLOD(-1)`, normal Unity switching, out to `Vegetation distance` | the far half of the map draws its cheap meshes instead of its full mesh |
| **Culled** | every level's renderers switched off | nothing is submitted for it at all. `enabled = false` alone would draw every level |

`MapMagicDemo.LodDisable` is stopped outright (`StopAllCoroutines`, its pass disabled and its
distance pushed out of reach), because its own `enabled = false` culling is exactly the behaviour
above that made LOD groups need `ForceLOD` in the first place.

The culler learns about the vegetation once, then grows its list from MapMagic's own object pools as
they fill, with a 10 s scene check as a safety net. The per-frame work is one distance comparison per
object against a cached position - no `FindObjectsOfType`, no `Transform` access and no renderer
access on the hot path, and each object is only touched when it crosses into another band.

The concealment cover boxes (feature 2) come from the same cached bounds, so they are measured once
per object instead of on every sweep, and they are looked up on a 32 m grid instead of tested one by
one for every bot sight check.

### Settings

All of them are on the `Full Vegetation Render` mutator's settings button, saved with the
match setup, so the draw distances can be tuned per map and per match without editing a file. The
config file
keeps the feature's master switch, `[Vegetation] Full vegetation render`, which must be on as well.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | on | The feature's box on the mutator. |
| `Grass distance (m)` | `3000` | Grass/detail draw distance in metres. Ravenfield's own vegetation draw distance option is ignored. 100 to 20000. |
| `Full detail distance (m)` | `1000` | How close vegetation keeps its highest-detail mesh. Beyond it, its own cheaper LOD levels take over. 50 to 20000. |
| `Vegetation distance (m)` | `20000` | Spawned bush/rock/foliage draw distance. Past it objects are culled entirely. 100 to 20000. |
| `Tree distance (m)` | `20000` | Tree draw distance, and the distance at which billboards would start. 100 to 20000. |
| `LOD bias multiplier` | `100` | Only affects terrain trees, which these maps do not use. 1 to 1000. |
| `Max full LOD count` | `200000` | Same - terrain trees only. 150 to 2000000. |
| `Log diagnostics` | on | Logs terrain tree counts, and once a minute how the vegetation is split across the three bands. |

Because the values are configurable rather than hard-coded, the full-detail radius and the hard
cut-off stay under your control. A config file from an older version keeps its
`Grass distance` / `Vegetation distance` / `Full detail distance` / `Tree distance` keys and the whole
`[Trees]` section. Nothing reads them any more, and the panel's values are what apply.

## Feature 2 - foliage and vehicle concealment

Bots cannot acquire the player through foliage or through a vehicle hull, but a bot that has already
seen the player enter cover keeps hunting them for a while instead of forgetting instantly - so
hiding is not an escape once you have been spotted.

### Why foliage had to be measured rather than raycast

Ravenfield's vegetation is not what it looks like from the outside, and each wrong assumption costs a
test cycle.

| Assumption | Reality |
| --- | --- |
| Bushes and trees are Unity terrain trees | No - the terrain reports `treeInstanceCount = 0` and no prototypes. |
| They are terrain detail objects (grass/shrubs) | No - the terrain reports a `0x0` detail layer and zero detail prototypes. |
| A raycast will hit the leaves | No - each one only has a trunk mesh and a small `Vis Occluder` capsule at the trunk. |
| The `Vis Occluder` capsule describes the foliage | No - it sits at the trunk, so standing deep inside a wide canopy measures as metres away from "cover". |

They are ordinary GameObjects with a `LODGroup`, spawned by MapMagic's object output. The only
accurate description of the foliage is its mesh, so each `LODGroup`'s level-0 renderers are
encapsulated into a box and that box is the cover volume. Being inside a box conceals the player, and
with `Require full cover` a box lying across the sight line conceals them as well.

`ActorManager.DoCanSeeCheck` is the single choke point for bot sight, so that is what gets patched.
Note that `CanSeeRayTest` cannot be patched directly - it is a one-liner that Mono inlines into its
callers before Harmony can touch it.

### Vehicle hulls

The sight ray deliberately drops the vehicle layer whenever either party is seated.

`
CAN_SEE_RAY_NO_VEHICLE_MASK      = 8388609   // layers 0, 23
CAN_SEE_RAY_INCLUDE_VEHICLE_MASK = 8392705   // layers 0, 12, 23
int mask = (a.IsSeated() || b.IsSeated()) ? NO_VEHICLE : INCLUDE_VEHICLE;
`

So vanilla lets a bot see straight through a tank the moment you climb in - the hull is only treated
as an obstacle while *nobody* is seated. The mod reuses `Seat.enclosed`, which the game already uses
to mark "inside the hull" for armour rating and muffled audio, rather than inventing its own geometry.

Note this only conceals the *player*. The vehicle itself is still spotted and engaged through the
separate `Vehicle.canSeePlayer` path, which is untouched.

### Settings

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch for concealment. |
| `Require full cover` | `true` | On - foliage conceals when inside it *and* when it crosses the sight line. Off - only being inside counts. |
| `Vehicle concealment` | `EnclosedSeats` | `Off` / `EnclosedSeats` (tanks and APCs hide you, open jeeps do not) / `AnySeat`. |
| `Sight memory (seconds)` | `10` | How long a bot keeps hunting a player it has lost sight of. `0` = instant forget. |
| `Log diagnostics` | `false` | Logs cover setup and every sight line cover converted. |

## Feature 3 - bot navigation stabiliser

Bots in Ravenfield can look frantic - they shuffle left and right in a firefight, snap their
movement direction at every path corner, and sometimes run on the spot or reverse repeatedly. The
cause is not one bug but four behaviours that compound each other.

| Where | What it does |
| --- | --- |
| `AiActorController.Goto` | Starts a new A* path whenever the requested destination is more than 2 m from the current path end. It has no cooldown, so any caller that runs every frame can request a path every frame. |
| `AiActorController.AiTrack` | While a target is out of sight it calls `Goto(ExtrapolateLastSeenTargetPosition(2f))`. That projects the target's last velocity two seconds beyond the time already elapsed, so the destination keeps sliding away from where the player was actually last seen, and every slide triggers another repath. |
| `AiActorController.StrafeTarget` | Picks a random side, pathfinds 2 m sideways, and repeats as soon as its 1.4-3 s action ends. At close range this is the visible left-right shuffle. |
| `AiActorController.Velocity` | Points straight at the current waypoint. Movement direction snaps at every path corner even though the actor body turns slowly. |

The stabiliser adds a governor in front of those four behaviours rather than replacing the AI.

- **Path request cooldown and deadzone.** A bot may start at most one path per cooldown, and a
  destination within the deadzone of the previous one counts as the same order. A genuinely new
  objective (more than four deadzones away) is still allowed through immediately, so orders remain
  responsive.
- **Failed-path backoff.** When A* reports an error, the bot waits before retrying. This is what
  stops an unreachable patrol point or order destination from producing a path request every frame.
- **Chase lead clamp.** The last-seen point may only be projected a few metres forward, so bots
  search where the player actually went instead of chasing a target's stale velocity.
- **Strafe pause.** A short random pause is inserted between strafes, removing the constant
  back-and-forth while keeping combat movement.
- **Ground locomotion.** Infantry eases into movement and brakes for tight turns, steep slopes and
  arrivals. Bots blend their heading where a short ground probe finds support and clearance, and
  follow the path leg directly where they need precise footing. Sprint animations follow the
  resulting speed, and bots wait briefly before standing up again. Swimming, climbing, ladders,
  parachutes, vehicles, scripted paths and ragdolls use their native movement.

### Stance

Vanilla decides a bot's stance every frame from `AiActorController.GetWantsToCrouch`. It asks for a
crouch whenever an alert bot has no path, whenever it is taking fire, and whenever the player
leading its squad crouches. The first two are not decisions a soldier makes - a path that drops for
a single frame, or a bot braking at a waypoint, is enough to put it on one knee, and a bot walking
across the open under fire crouches instead of running. That is the erratic bobbing, and it fought
the stabiliser, which deliberately holds bots at zero velocity.

The stabiliser keeps only the native crouches that are deliberate:

| Native crouch | Kept? |
| --- | --- |
| Hiding behind cover while reloading or cooling down | Yes - that is what cover is for |
| Mirroring a crouched player squad leader | Yes - it is the player's own stance |
| A scripted path's own crouch stance | Yes - traversal is exempt |
| No path for a moment, or braking at a waypoint | No - this was the bobbing |
| Taking fire while walking | No - suppression decides when a man goes down |

Crouching is still forced by the features that mean it: suppression (feature 11), a fire team hold
(feature 7), and a manoeuvre element that has halted to cover (feature 8). Turning the navigation
stabiliser off restores the native stance.

### Diagnostics

With `Log diagnostics` on, the mod counts and logs the three signatures that identify a remaining
nav problem.

- `started N paths in one second` - a path-request storm (raise the cooldown or inspect the caller).
- `reversed heading N times in two seconds` - a destination that keeps flipping under the bot.
- `is stuck on a path` - it has a path and wants to move but its position barely changes.

Each line includes the actor index and, for path storms, the destination, so a bad map or order can
be narrowed down.

### Settings

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |
| `Path request cooldown` | `0.35` | Minimum seconds between new A* paths from one bot. `0` disables the limit. |
| `Repath deadzone` | `3` | Destinations this close to the previous one count as the same order. |
| `Failed path backoff` | `1` | Wait after an A* error before retrying. |
| `Chase lead limit` | `4` | Maximum metres the last-seen position may be projected forward. `0` = exact last-seen spot. |
| `Strafe cooldown` | `1` | Pause between combat strafes. `0` = vanilla frequency. |
| `Movement turn rate` | `720` | Degrees per second for steering toward the path. `0` disables ground locomotion smoothing. |
| `Log diagnostics` | `false` | Logs path storms, reversals and stuck bots. |

## Feature 4 - varied bot routes

The A* funnel modifier only emits the **corners** of a path. Across open ground that is a
two-point list - start and destination - so the path is a perfectly straight line. Nothing in the
route depends on which bot is walking it, which is why a squad marches in a single column and why a
bot that dies and respawns onto the same order retraces the identical line, again and again.

Reshaping the finished path is more reliable than trying to perturb A* itself.

- Long segments are subdivided and the new points are pushed sideways along a smooth curve, so a
  straight two-point path becomes a gentle bow or S-curve.
- Every bot gets a stable "walking style" - a preferred side and a bow amount - derived from its
  actor index and **how many times that slot has respawned**. The style is fixed for one life, so a
  bot does not wobble between repaths to the same place, but it changes after each death and differs
  from every other bot alive at the same time.
- The first and last waypoints never move, so a bot still starts where it stands and still arrives
  exactly on its cover point, vehicle seat or capture node.
- Every displaced point is checked against the infantry navmesh first. A bend that would put a bot
  over a ledge or into a wall is dropped (then retried at half strength) and the original A* point is
  used instead. Link nodes - ladders and jumps - are never moved or subdivided.
- Vehicles, swimmers, parachutists, ladders and scripted paths are left alone.

The bend also eases out at sharp corners, so it cannot cut through the obstacle A* routed around.

### Settings

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |
| `Bow distance` | `3.5` | Maximum metres a route may deviate sideways. `0` disables the curve. |
| `Side bias` | `2` | How strongly each bot prefers one side. This is what stops a squad forming a single column. |
| `Waypoint spacing` | `7` | Metres between inserted waypoints on a long straight segment. |
| `Log diagnostics` | `false` | Logs reshaped routes, bow sizes and rejected bends. |

## Feature 5 - crouch/prone survives a ragdoll

When an actor is shot and loses its balance it is ragdolled, and the game forgets the stance it was
in. Two separate resets are responsible.

| Where | What it does |
| --- | --- |
| `FpsActorController.StartRagdoll` | Calls `crouchInput.Reset()` and `proneInput.Reset()`. Crouch is a toggle by default, so the toggle is cleared and the player stands up as soon as the get-up animation ends. |
| `AiActorController.UpdateStance` | Re-derives the wanted stance from scratch every frame. A bot that was prone because it had no path and a target in sight stands up as soon as the ragdoll disturbs that condition. |

`Actor.stance` itself is *not* lost - `Actor.UpdateMovement` is the only thing that changes it and
`Actor.Update` skips that call while `fallenOver`. The stance read when `Actor.FinishGettingUp`
runs is therefore the stance the actor fell in, so the fix is to put it back there.

- `Actor.FinishGettingUp` postfix restores the remembered stance with `Actor.ForceStance`.
- For the player, the crouch/prone toggle is restored as well (`PlayerActionInput.useToggle`),
  otherwise the next `UpdateMovement` would ask for Stand again on the following frame. Hold-mode
  crouch reads the real key, so it is unaffected and standing up when you let go still works.
- For bots the stance is pinned for a short window, because their own stance logic runs every
  frame and would otherwise undo the restore immediately. After the window normal AI behaviour
  resumes.
- Water, parachute landings and vehicle seats are left alone - those paths force a standing stance
  deliberately.

### Settings

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |
| `Bot stance hold (seconds)` | `2.5` | How long a bot keeps the restored stance before its AI takes over again. `0` restores it for a single frame. |
| `Log diagnostics` | `false` | Logs every stance restored after a ragdoll. |

## Feature 6 - compass

A bearing strip sits at the top centre of the screen and follows the facing of one actor. It has no
backing plate - the ticks and labels are drawn straight over the world in the game's HUD font, with a
black outline so they stay legible against a bright sky.

It is deliberately **actor-driven, not camera-driven**. `Compass.Track(actor)` points it at any
actor, and the strip reads the tracked actor controller's `FacingDirection()`. With no actor set it
falls back to the local player. That is what lets other features share the same bearing frame - the
squad callouts in feature 7 are spoken in these world bearings, and the strip can follow a squad
leader instead of the player.

The facing comes from the controller rather than `actor.transform.eulerAngles.y` because the game
only writes the actor transform's yaw when the body turns to walk. A player standing still and
looking around never rotates it, which made the strip look frozen.

Unity's world axes are used directly. `+Z` is north (`0Â°`), `+X` is east (`90Â°`). The strip shows
`Â±60Â°` around the tracked heading, with a hairline tick every `1Â°`, a taller tick every `5Â°` and
`15Â°`, a label every `45Â°`, and a red centre marker for the exact facing. It is drawn with IMGUI, so
it needs no prefab, canvas or camera reference and works on maps that replace the stock HUD.

**Where the squad is going.** Whenever your own squad has an order with a single destination -
attack, defend, move or patrol-base - a gold triangle under the strip points up at that bearing,
with the order and the distance under it - "ATTACK Hilltop 320m". When the objective is outside the
visible `Â±60Â°` the triangle holds at the strip's edge, still saying which way to turn. The order is
read live from the squad itself, so a re-planned order moves the marker the moment the game
re-tasks the squad, and the same order is marked on the platoon map (feature 10). Roam, repair and
waypoint-patrol orders name no one place and are not pointed at.

### Settings

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Show the compass strip. |
| `Strip width` | `520` | Strip width in pixels at 1080p. The HUD scales with resolution. |

## Feature 7 - Long Live The Brotherhood

The player no longer drops in alone. Their spawn is held until enough friendly bots exist to fill a
fire team. Then the player spawns with those bots, and the squad is given four roles.
| Role | How the player selects it |
| --- | --- |
| **Team Leader** | Put the Squad Leader Kit in a gear slot. |
| **Grenadier** | Pick a grenade launcher as the primary, or a rifle with a grenade-launcher sub-weapon. |
| **Automatic Rifleman** | Pick a `SUPPORT`-tagged weapon, or an automatic weapon with a belt-sized magazine. |
| **Rifleman** | Anything else, including the standard assault rifle. |

The player's accepted loadout is read after spawning, so the choice is made in the normal loadout
screen. The other three roles are assigned to the three bots, one each. If the player is not the Team
Leader, the AI with the Team Leader role is installed as the squad leader. Otherwise the player leads.

A squad has **one leader**, not one per four men. Above four the team stops being a single fire team
and becomes a squad of two - the slots are laid out the way a squad is organised - leader, then
grenadier, automatic rifleman and rifleman round again - and the player takes one of those slots. A
seven-man team is therefore a leader plus two fire teams of three, not a leader and a second Team
Leader with a leader's kit and nobody to lead.

### When the leader goes down

The squad chooses a new leader from the men still on their feet, and the player is one of the men on
their feet. The game's own rule is list order - `members[0]` takes over - but the mod puts the AI
leader at the front of that list, so the man who succeeded him was always the first bot in it, and
the player, who is added to their own squad last, could never be picked. That is not the squad
deciding anything. It is a side effect of the list.

So when the fire team's leader is killed, one of the living members is elected - the player included,
and the player is the heavy candidate - he carries as many tickets in the draw as half the men still
standing, so with two left the player takes it every other time rather than one draw in three, and
in a full team he is the favourite but not a certainty. A bot that wins does so from the same hat,
and the log records the field.

```
lltb: the team leader is down - command goes to the player, one chance in 4.
```

If the player gets it, the squad bar switches to `TEAM LEADER - LEADER: YOU`, the AI leader's calls
stop (the player is the leader now), and the squad is laid out as if the player had the leader's slot.
no bot carries the leader's role and kit alongside them. It lasts for that life - command goes with
the leader's kit again on the next deployment, so a squad that forms around a rifleman gets its own
AI leader.

### The assault role

A fire team of four or fewer has no assaulter in it - everybody is either the base of fire or the
leader. Above four, the squad adds an **Assault** role, and the slot list becomes leader, grenadier,
automatic rifleman, **assault**, rifleman. An assaulter carries the same rifle a rifleman does - the
difference is what the squad does with him, not what he holds - so it is never detected from a loadout
and only ever assigned by the squad.

It matters in the drills. When the leader pushes forward under "cover me", the base of fire is the
riflemen and the automatic rifleman. The grenadier and the assaulters are the manoeuvre element and go
with the leader. A four-man team has one element and no assaulter, which is what a single fire team
is. A larger one has somebody whose job is to move with the leader instead of holding the line.

A squadmate's own weapon is left alone when it already does the job its role asks for, which is
almost always - the game's own loadout for the bot is the faction's and the era's. Only a bot whose
weapon genuinely does not fit the role is re-equipped, and the replacement is the best weapon for the
job that is also most like what it already had - so a Raven rifleman is never handed an Eagle support
weapon because it scored higher in a list of every gun in the game.

### Spawn hold

`GameModeBase.SpawnActorListDeferred` is the single place where a wave turns ready actors into
spawned ones. A prefix removes the player from that wave and starts a small coroutine. The
coroutine waits until a full squad of reserved bots is on its feet, then calls `Actor.SpawnAt` for
the player. `Actor.SpawnAt` is also postfixed, so game modes that do not use the deferred wave path
still get a squad as soon as the player appears.

The prefix also **reserves** up to three bots out of that same wave. Those reservations are the only
bots the fire team may be built from, so the player deploys with fresh spawns rather than with
whoever happens to be alive on the far side of the map.

The squad normally waits until it is full. While fewer bots than the squad needs have been reserved,
the reserved bots are taken out of the wave as well, so they stay dead. A bot that is dead and ready
turns up in every wave, so each later wave adds more reservations until the squad is full. That wave
then spawns all of them together, put at the front of the list so the active-soldier cap trims other
bots first. The target is lowered only when the team has fewer bots than the squad size.

When progress stalls for about two waves or `Give up waiting for squad after` expires, the team can
deploy with fewer members. The mod releases held squadmates and can draft living teammates. If the
team has eligible bots, the player waits for at least one to be available before deploying.

A `Squad.AddMember` prefix caps the player's squad at the configured size. The vanilla squad-call
key can therefore never grow the fire team past four.

### Squad respawn

The reserved bots are remembered by actor index. A capture point owns several child spawn transforms
and `SpawnPoint.GetSpawnPosition()` picks one at random, so asking it once per actor scattered the
squad over the whole capture zone. Instead one transform is picked per life and reused - the player
lands on it and the bots form a tight ring around it, so the fire team appears as one group at one
spawn location. Bots that the wave spawned at the AI commander's capture point are moved onto that
same transform when the player lands.

The pick is dropped when the player dies (a new life starts a new team) and when a different capture
point is selected. Only the wave the player deploys with is sent to that spot.

The squad is allowed to **deplete**. A squadmate that dies after the player has deployed is released
from the fire team for good - it respawns with the AI squads at the AI commander's capture point like
any other bot, and is never replaced or re-admitted. If every member is killed the player is left
alone until they respawn and a new full team is gathered.

A freshly spawned team forms a loose ring around its leader and holds it for a few seconds before
it starts moving. The AI's default movement is overridden for the duration, otherwise the follower
logic would immediately walk everyone back into formation. Set `Rally seconds` to `0` to disable it.

### Squad radio

The chat box is visible while the player has a squad. Only AI squadmates use it. The player has no
callout input.

It is drawn like Ravenfield's own bot chat - no panel, one `Name: message` line per entry, the name
in the speaker's team colour and the message in white, both with a black outline. Lines fade out over
their last second. The font is borrowed from the game's HUD (`IngameUI.overlayText`), and
`HudStyle.cs` holds this look for every overlay in the mod.

When an AI leads the squad (the player did not spawn as the Team Leader and did not take command when
the leader went down), the leader also says its commands.
`Squad.AssignOrder`, `Squad.EnterVehicle` and `Squad.ExitVehicle` are postfixed.

> Move out! We're taking ALPHA, to our front about 300 meters!
>
> Mount up, get in the Jeep, to our right, 30 meters!

Re-assigning the order the squad already has stays quiet, and the same command is not repeated within
ten seconds.

### Squad vehicles

The game's squad vehicles are made for all-AI squads, and with an AI leader they used to break the
fire team - a vehicle with too few seats kicked members out of the squad, a full vehicle split off
whoever was not seated (possibly the player), and the vehicle waited for the player without saying
where it was. Now the fire team rides together or walks together.

- A vehicle that cannot seat the whole team, player included, is refused. The team goes on foot.
- A vehicle the player has already got into is theirs, whatever the seat count says. The team rides
  what fits and the members who do not fit follow on foot, instead of everyone being dumped out of
  the vehicle the player just boarded.
- The leader gives the vehicle's direction and range from the player, and reminds the player every
  15 s while it waits (`Waiting on you, the Jeep, to our right, 30 meters!`).
- After 45 s without the player the leader gives the vehicle up (`Forget the Jeep, we move on
  foot!`) and does not take it again for a minute.
- If the player gets out of the team's vehicle, the team gets out too.
- Changing seats in the team's vehicle does not make the team get out and back in. The game's
  take-over path runs on every seat entry - a seat change is one - and kicks the squad that claimed
  the vehicle out of it, which is the fire team itself when it has no player leader.
- The player gets the seat they aim at, even with a squadmate in it. `Actor.EnterSeat` refuses an
  occupied seat when the vehicle's `allowPlayerSeatSwap` is off, which is how small vehicles are
  authored, so a boarded fire team used to leave the driver's seat as the only one the player could
  take - whichever one they pointed at. The squadmate stands up instead.
- The fire team is never split by a vehicle except for members who do not fit once the player is
  aboard - those are split off and walk, and the player keeps the vehicle.
- The fire team is never made to abandon a boat the player is sitting in. A watercraft in water that
  the game decides to dismount - a route it cannot walk, a leader finishing a segment, a take-over -
  keeps its crew. A boat that has been beached is left as planned.
- Command is not an exit order either - a squad keeps its objective for two minutes, so a pause in a
  boat no longer gets it re-tasked across the map (see *One objective at a time*).

A callout is phrased the way a soldier would say it, and each kind of callout has several wordings,
picked at random with the last three kept out of the draw, so a long firefight does not say one
sentence over and over. There are **61 kinds of line and 617 wordings between them** - the longest
lists are the contact reports and the drills, the shortest are one-line acknowledgements. The
wordings of one report are not one sentence with a different word in front: the shape varies too,
with the target leading in most, the direction and range leading in some, and the alert a word of
its own or left out. What never moves is the information - a target, a direction and a range, each
said once. What is *said* differs from what is *written* for figures and abbreviations - see [What
it says](#what-it-says) under squad voices.

> Enemy squad of 6 to our right, 100 meters!
>
> Contact! Enemy squad of 6 to our front, 100 meters!
>
> Taking fire, on our six!
>
> They're on us, enemy squad of 4, 20 meters!

- **What** - enemy infantry, the size of the enemy squad, or the enemy vehicle's name.
- **Where** - a clock-style direction *relative to the player's facing*, not a number - front,
  front right, right, rear right, six (directly behind), rear left, left, front left. The compass
  strip (feature 6) still gives the exact bearing for anyone who wants it. The radio says it the
  way a man under fire would.
- **How far** - the distance rounded to the nearest ten metre mark.

Squadmates report what the squad does not know yet, not what they see. Everything they see, every
hit from a known shooter and every burst of incoming fire updates the squad's picture of the enemy.
a list of threats, each an enemy group or vehicle with its last known position, or just a direction
for a shooter heard but not seen. Two groups within 40 m of each other are one threat. A report goes
out only when it adds information.

| News | Said when | Example |
| --- | --- | --- |
| Close | a threat is within 50 m (new, or known and now close) | `Enemy squad of 3 close, to our left, 40 meters!` |
| Vehicle | a vehicle is seen, or a known threat turns out to be one | `Vehicle! Enemy APC to our front, 200 meters!` |
| Contact | a new threat within the callout range (300 m), or a shooter so far only heard is seen | `Enemy squad of 6 to our right, 100 meters!` |
| Taking fire | fire from a direction no known threat explains | `Taking fire, on our six!` |
| Moved | a known threat has moved at least 40 m and is now 45 degrees round the squad from where it was reported | `Enemy squad of 4 moving, now to our rear right, 150 meters!` |

Only squadmates within 80 m of the player report. A squadmate driving off in a vehicle, or fighting
somewhere else, sees things the player cannot act on. Moved needs the threat itself to have moved, so
driving past a threat that stays put does not make it "moving".

**Ground operations keep their attention on the ground.** Infantry and ground vehicles both obey the
callout range. A vehicle on the far side of the map is not automatically news. A passing plane or
helicopter is not a contact report for ground troops, however close it looks on the compass. An aircraft
becomes worth warning about when there is evidence of an attack - a damaging blast (such as Cassowary
bombs), actual damage, or rounds passing within 12 m of the player or a squadmate. Attack evidence
lasts 30 s and is local to observers within 150 m of the impact/near miss. Smoke and cosmetic blasts
do not count. The warning identifies an **air attack**, uses actual three-dimensional range, and tells
the team to find cover, rather than describing a plane as a vehicle "rolling" past. Aircraft do not
generate repeated flank/movement reports as they circle overhead. An airborne observer can still
report other aircraft within 1 km.

The squad and platoon nets share this judgement. A harmless flyover does not start a covering advance,
become a ground flanking objective, or count as a firefight for the "all present" report. When the
game's engagement rules forbid firing on a spotted enemy (including unalerted patrols in Spec Ops),
the sighting is a calm observation - keep concealed and hold fire, not "engaging!". Automatic covering
advances need a relevant, engageable **ground** contact. These changes do not override the player's
fire controls or replace Ravenfield's own engagement rules.

Fire from within 30 degrees of a known threat is the same fight and is never reported again. A
threat not seen or heard from for the threat memory (45 s) is forgotten and reported afresh if it
comes back. At least 4 s separate two reports. Reports that have to wait go out most important first,
and are dropped after 6 s as old news. The leader announces a new order at most once every 30 s,
since the game re-plans squad orders often. The squad still follows every order.

The chat box clears the moment the player dies, so the next deployment starts empty. The squad bar
(`FIRE TEAM 3/4 - RIFLEMAN - LEADER: STORK`) sits directly on top of it, bottom-left of the screen.

### What the squad says about itself

A fire team spends about as much radio time on its own people as on the enemy, and that is what makes
it read as people rather than as a contact-reporting service. Three friendly reports join the callouts.

| Report | Said when |
| --- | --- |
| **Man down** | a squadmate that was on its feet is not any more. `Man down, Mole is hit!` |
| **Reloading** | a squadmate starts a reload. `Reloading!`, `Reloading, cover me!`. Once per bot every 20 s, so a long fight is not one man's magazine after another. |
| **Winchester** | a squadmate's weapon has nothing loaded and nothing spare. `Winchester, no ammo!` |
| **All present** | the fight goes quiet for 12 s after the squad was in one. `Squad's whole, all present!` |
| **Medic** | a squadmate goes down and is still alive. `Medic! I'm hit!`, `I'm down! Get a medic!`. The bot sent back answers by name (`Hang on Mole, I'm coming to you!`), and a treated casualty says he is up (`Patched up! I'm good!`). When the player is the casualty, the nearest squadmate on his feet answers instead. |

A dead bot drops out of the squad's member list. The radio keeps the roster for the current squad,
including members dropped between polls. Headcounts count both dead and missing squadmates as KIA
and count wounded members among those still alive in the squad. Status lines queue
behind anything the enemy is doing, give way to a waiting contact report, and are dropped rather than
said late - a net that interrupts a contact call with "I'm out of ammo" is worse than one that says
nothing. Medical traffic is the one exception to the spacing between friendly lines: a casualty call
jumps the queue, because a man bleeding on the ground cannot wait behind a reload report. It still
gives way to a contact report, since the squad has to shoot back before it can pick anybody up.

### Fire team orders

Press `B` to open the translucent squad command wheel. Hover a wedge for its description and
click to issue the order. The key works while you hold movement or stance keys. Press `B` again
or Escape to close it.
While leading on foot, use **Hold Here** to post the squad where it stands or aim at walkable ground
and use **Hold There** to deploy it to that position. Aim first when assigning **Support Position**
as well. **Consolidate** brings the squad back into formation, including after an order that had
them stop following you.

On the commander map, right-click terrain and choose **Hold Position** to send the squad there or
**Support Position** to send just the automatic rifleman. **Defend** deploys infantry around a
friendly objective and keeps them there. The fire team HUD shows how many squadmates are still
deploying and flags anyone who had to hold short. The squad holds until you give a new order
or regroup. With Squad Voices enabled, the player character speaks the orders.

Change the wheel shortcut in the **AHEADS** section of **Settings > INPUTS**. On **The Brotherhood** mutator,
`Command menu layout` lists the six actions clockwise from the top. Use `Cover`, `Support`,
`Break`, `Regroup`, `HoldHere` and `HoldThere`, separated by commas. Existing four-entry layouts
keep their configured actions and gain the two hold orders.

Two orders a fire team leader gives that the game's command wheel has no entry for. They are the
player's to give, so they are a key rather than a commander decision.

| Key | Default | Order |
| --- | --- | --- |
| `Cover me` | `H` | *"I'm going [somewhere], riflemen stay and cover me!"* |
| `Break contact` | `J` | *"Break contact!"* - the drill |

**Cover me** leaves the squad's base of fire - the rifleman and automatic rifleman roles - on
overwatch where they stand, while the leader and the specialists go on with the player. Aim the
crosshair at the objective before pressing - the call names it, and the riflemen take cover facing the
squad's fight - the enemy a squadmate has actually seen, or the ground the player is moving into when
nothing has been seen - so their cover is on the side the player is advancing from.

> **You** - I'm going Harbor, riflemen stay and cover me!
>
> **Stork** - Copy, we've got you covered!

They hold while the move lasts, and come back when it is over - the player has reached the spot they
named, or has been standing still for a few seconds out in the open. The configured `Riflemen cover
for` is only the longest they will wait for a move that never settles. They come back **by bounds** -
one element moves to the player while the other stays set and covers, then they swap - so nobody
stands up and walks back across the ground the squad was just covering. Pressing the key again
recalls them the same way. The squad bar reads `COVERING 32s` while they are out there, and
`REGROUPING` while they come back.

When the player is a rifleman themselves there is no rifleman left among the bots - the remaining
roles are the leader, the grenadier and the automatic rifleman - so the first follower takes the job
instead. A key that does nothing because of a loadout choice would just read as broken.

**The leader gives it too.** When the player is not the team leader, the AI leader calls its own base
of fire to hold and covers its advance - once the squad is on an attack or move order and in contact.

> **Stork** - Riflemen, hold! Cover me, I'm pushing forward!

The base of fire is addressed by role, never by name. A squad leader tells his riflemen to hold. He
does not single out the man next to him, and the player is a rifleman like any other when they picked
a rifleman's kit. `Riflemen` is plural when more than one is holding and `Rifleman` when the player is
the only one - so the line matches how many people it is actually being said to.

Those bot riflemen are actually held where they are for 25 s while the leader goes on with the
specialists. The player is asked, not moved - a mod does not take the player's movement away. It
happens at most once every 45 s, so it reads as a moment in a fight rather than a loop, and it never
starts while the player's own drill is running.

**The leader actually goes.** Saying "I'm moving up" and then standing still is worse than never
saying it - the player is holding a line for a move that is not happening, which is exactly what this
order used to do. The leader and the specialists are now given a bound toward the squad's objective
(20 m at a time, never past it) under the drill's own movement override, and a fresh bound every 7 s
for the length of the drill, so the element keeps closing while the base of fire covers it. When the
drill ends they are handed back to the squad's order and carry on from wherever they got to.

**Break contact** is the drill, not a retreat.

> **You** - Break contact!
>
> **Stork** - Copy, break contact! First team, set!
>
> **Mole** - Set!
>
> **Stork** - On!
>
> ...
>
> **Mole** - Set!
>
> **Stork** - Contact broken! On me!

The squad splits into two elements. The first gets set in cover facing the enemy and covers. The
second bounds eighteen metres back and takes cover in turn. Then they swap. The leader bounds with
the first element - a covering element with no leader has nobody to call the next bound. The bounds go
away from the nearest enemy the squad has seen or been shot by, or, with no contact, straight back
from where the player is facing. Each bound steps out and a little to alternating sides, so the route
is a withdrawal rather than a straight line back down the enemy's sights.

The drill ends when the **fire lifts**, not when a clock runs out. After two bounds the squad checks
whether anyone is still being shot at. If nobody is, contact is broken. If the enemy is still
shooting, the squad keeps bounding - up to six bounds, about a hundred metres of ground - and the
hard limit is a safety net, not the plan. That is the difference between breaking contact and walking
away from a fight that is still going on.

> **Stork** - Contact broken, all present! On me!

The headcount is part of the report. If the squad came back short, the leader reports the losses
as KIA (`Contact broken. Squad status: 1 KIA, 0 wounded.`).

Pressing the key again stops the drill where it stands and rallies instead. Boarding a vehicle,
dying, or losing the fire team also ends it - the drill never fights the vehicle logic.

Both orders use the game's own movement override, the switch the spawn rally uses to hold a team in
its ring - while it is set the bot ignores every path request except the ones the drill issues itself.
That is what stops the squad's follower logic from walking a rifleman off his cover, and what stops
the bounding doctrine or the going-to-ground reaction from freezing an element halfway through a
bound. It is a lease with an expiry, and the rally's stranded-bot safety net knows about it, so a
drill that fails halfway cannot leave a squadmate frozen for the rest of the match.

A cover order stops the squadmate's previous route. They look for shelter within 12 m of where
they were told to hold and check it again if fire comes from another direction. If no nearby
cover protects them, they crouch where they are. A new move, attack, defend, regroup or vehicle
order supersedes the drill from either the field or the commander map.

The drill timing and diagnostics use the config's `[Fire team orders]` section.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch for both drills. |
| `Riflemen cover for (seconds)` | `120` | The longest the riflemen hold before rejoining. They come back when the move is over, or at once if the key is pressed again. |
| `Log diagnostics` | `false` | Logs every drill - who holds where, who bounds where, and when it ends. |

### Settings

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch for the held spawn, fire team and callouts. |
| `Squad size` | `4` | Actors in the fire team, including the player. |
| `Give up waiting for squad after (seconds)` | `0` | Time before a partial squad can deploy. `0` uses the automatic stall detection. |
| `Threat memory (seconds)` | `45` | How long the squad remembers an enemy it has not seen or been shot by. |
| `Radio gap (seconds)` | `4` | At least this many seconds between two reports. |
| `Callout range (metres)` | `300` | Maximum range for infantry and ground vehicle reports. Aircraft need evidence of a nearby attack. |
| `Chat line lifetime (seconds)` | `24` | How long a callout stays in the chat box. |
| `Rally seconds` | `5` | How long a freshly spawned team circles its leader before moving. `0` disables it. |
| `Log diagnostics` | `false` | Logs spawn holds, squad composition, roles and callouts. |

### Squad voices

Squadmates also say their callouts and orders out loud. Enable `Squad Voices` on the
`The Brotherhood` mutator. The mod warms up the voice engine automatically in the
background. On later launches it starts warming up as soon as Mission Gunner loads, using the
last active voice device. Changing `Voice device` restarts the server, and the server exits with
the game.

Squad Voices uses Pocket TTS 18.2M ReFL. Contact and incoming-fire reports use the actor's
stressed recording, and orders use the calm recording. A line is played while it is still being
synthesised: the engine yields audio in 80 ms blocks, the mod feeds them into one streaming clip,
and the radio filter runs on the stream, so a transmission starts within about a tenth of a second
of the call instead of after it. A transmission is one voice from start to finish, so its waveform
is never cut and restarted. The squelch lead and tail still wrap the whole line. Pocket reuses
recently generated lines for the same voice and stress level.

Squad Voices runs on the CPU by default, in two synthesis processes, because this model is faster
that way than on a graphics card and because the card belongs to the game. A machine with fewer
than four cores or less than 6 GB of free memory gets one process, since each one commits about
2.2 GB and a worker that has to page its model in takes minutes to come up. Pick a GPU under
`Voice device` to run it there instead; a GPU gets one process, since each one costs its own
context on the card. The engine loads in the background as soon as Mission Gunner does, using the
last active voice device, and the processes exit with the game.

The first process is waited for and the rest join as they finish loading, so a process that is
slow to start costs only the extra capacity it would have added, and lines queue until a process
is free. A process that does not report ready in time is killed and named in the log. If the
server stops on its own, the mod starts it again, waiting longer after each failure, up to a
minute. A server that never reports ready is reported in the log rather than waited on forever.

Each bot keeps one voice for the whole level, and no two members of the fire team share one.
When you are a squad member, the radio sounds like it is coming from the teammate who is speaking.
It begins falling off after 3 m and fades by 5 dB at the distance set in `Voice falloff range (m)`
(120 by default), then holds that level while keeping the speaker's direction. The Ear Pro
`Squad radio in the ear` setting routes the transmission past the hear-through filter.
Squadmates can talk over each other, up to the limit set in `Overlapping voices` (3 by default).

When you lead, squad radio defaults to the left ear and platoon radio to the right.
Choose Left, Center, or Right for each channel in **Squad Voices**. Squad members hear only their
own squad and use positional radio unless you turn off that setting. Nobody talks over
themselves. A squadmate's next line waits until their last one ends. A line that has waited more
than 8 seconds is dropped. A new deployment clears the previous life's voice queue.

Team 1 and Team 2 can select English, French, or German independently. With the optional
language packs installed, spoken contacts, bearings, and common orders use the speaker's team
language. Chat text and calls without a localized phrase use English. Missing packs fall back
to the installed English model.

### What it says

Contact reports mix three-digit compass bearings with directions such as "to our left". Relative
directions use the line from the center of the living squad members to their current objective as
front. Without a usable objective heading, reports give compass bearings.

The chat box is read, so it shows an anti-air gun as `AA`. The voice is heard
once, with no chance to look again, so it says what a soldier would say.

| Chat | Voice | Why |
| --- | --- | --- |
| `100 meters` | *one zero zero meters* | A range is a figure - nobody mishears "one hundred" for "two hundred" and walks into the wrong field. |
| `Enemy squad of 12` | *Enemy squad of twelve* | A count is not - nobody counts a fire team thirty at a time, so a number that is not a figure is left to the synthesiser, which says it the way English does. |
| `AA` | *anti air* | An abbreviation is a shape on a screen and a noise in a mouth. |
| `APC` | *ay pee see* | Anything in capitals that is not in the table is spelled out, letter names spelled as words - a lone `A` is the article, not the letter. |

Figures are a number of three digits or more, or a number after `grid`, `range`,
`callsign` or `about`, or before `meters`, `clicks`, `km` or `degrees`. That is the whole rule, and it
is what keeps a two-digit count from being read out as digits while a range always is. Directions are
words now, not figures - `to our right` is already said the way English says it.

The line in the chat box is never changed - it is the one that has to be readable - and the spoken
version is made from it at the moment it is spoken. With `Log diagnostics` on, every line that is said
differently is logged both ways.

```
"Taking fire, to our right!" is spoken as "Taking fire, to our right!"
```

Settings, under `[Squad voices]`.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Speak squad chat lines. The device is picked in the mutator's settings. |
| `Volume` | `1` | Volume of squad voices. |
| `Stressed reports` | `true` | Contact and incoming-fire reports in the stressed voice, orders in the calm one. Off - everything calm. |
| `Overlapping voices` | `3` | How many squadmates may talk at once. 1 plays one line at a time. |

## Feature 8 - squad and team tactics

The game's infantry AI fights as individuals walking an order. This adds the decisions a team would
make, for both teams, on top of the vanilla AI rather than replacing it. Everything is based on what
the team's bots know - an enemy counts only once a bot on that team has spotted it.

| Behaviour | Vanilla | Now |
| --- | --- | --- |
| Cover when engaged | Temporary cover only inside close-quarters areas, and only with a spotted target | A bot under fire anywhere takes cover facing its target, or facing the direction the fire comes from. The game's own squad timer (16 s, then a 12 s cooldown) still gets it moving again. |
| Cover quality | The closest vacant cover point in one grid cell, distance the only measure | Every point within 25 m is scored - it must block the *actual* threat direction, then coverage wins, then a firing view, then distance. A bot in cover re-checks when the threat moves, so a squad no longer hides from an enemy that walked round its flank. |
| Support weapon | The automatic rifleman takes the same closest-point cover as everyone else, usually a hiding spot with no view | The gun seeks a *firing position* - cover that both protects against the contact and can see it, so the squad's heaviest weapon fights from behind something instead of from inside it. |
| Suppressive fire | A squad that knows where the enemy is but cannot see it does nothing | One member - the support weapon when it can - fires real rounds at the contact's known position in short bursts - real ammunition, noise, trajectories and heat, through the game's own weapon code. |
| Keep the squad together | The leader waits for lagging followers only on attack orders | On every order |
| Watch the contact | A bot without a target looks at random spawn points | Stationary squadmates watch the squad's last contact, fanned 12 degrees apart, for 20 s |
| Flanking support | Squads never help each other | A squad in a firefight gets one nearby squad (within 250 m, on an attack or move order, not fighting itself) sent to a point 80-200 m beside the enemy - about a third of the range to it, on the side it is already on, and set back from the enemy line. It holds there for 30 s supporting by fire before going back to its own order. If it is still fighting its way there after 20 s it gives up - it has become part of the problem. |
| Commander | Fixed order priorities | Defend +5 to +11 when enemies are known on or near the point, more for a point already ours. Attack +2 on a point lost in the last 90 s. Attack +1 on a neutral point with no enemy seen. Attack -2 where the known enemy strength outnumbers the squads already going there by more than 2 |
| One objective at a time | A squad with no leader path for 3 s after two movement re-issues is "stuck" - it drops its order and asks for a new one | It keeps the order it was given for two minutes, and its route is re-issued along the same segment meanwhile |
| Boats | A land point's vehicle filter stops a boat, and the squad dismounts into the water and looks for a ground vehicle | A point with a landing zone is reachable by boat, and `MoveToSpawnPoint` sails it ashore as it already means to |

Each squad joining an order lowers its priority by the squad's size. Attack and defend adjustments are
of that order of magnitude, so they steer the commander without overriding it - with one deliberate
exception. A defend order's base priority is **0** next to an attack's **4** (6 for an unsafe target),
so the old "defend +1 per enemy, up to 3" could never outrank even one attack order and the branch
never fired. Reinforcing a point the enemy is closing on is worth 5 to 11 now, which is what it takes
to actually save the point. Orders the player gives are never changed.

When the player's squad is in contact and another squad comes round the flank, its leader says so on
the radio. When the player's squad has an AI leader and is the one sent, the leader says where.

### What the commander remembers

The commander reads what its team has seen, and the picture has a memory. A sighting is kept for 40 s
rather than for one three-second pass - an enemy that walks behind a rock is still known to be there,
so a point under attack keeps being reinforced while the assault is going on. Without that the
commander forgot everything the moment nobody happened to be looking, which is exactly when it needed
to act.

Strength is counted rather than tallied. A crewed vehicle counts once, as four riflemen, instead of
once per man inside it - an APC with three men in it is not three riflemen, and counting it that way is
what let the commander feed a squad into armour on the arithmetic that it was only slightly
outnumbered.

### One objective at a time

Waiting is not being stuck, but the game cannot tell them apart. `Squad.UpdateOrders` gives a squad
two movement re-issues, then treats three seconds with no path on the leader as a failure - it drops
the order and calls `RequestNewOrder`, which asks the commander for something else. A squad that is
waiting for the player to mount up, for a lift, or for a landing therefore throws its objective away,
is handed one that can be anywhere on the map, and can do it again three seconds later.

In a boat it is unmistakable. The fire team waits alongside for the player, the commander re-tasks
it, the new order names a point inland, `Squad.MoveToSpawnPoint` sends a watercraft ashore at a
landing zone and marks the segment `exitVehicleOnComplete`, so the squad beaches the boat, dismounts
and drops the claim - and the new order, with no vehicle now, has it looking for a ground vehicle.
It reads as the commander changing his mind every few seconds.

A squad now keeps an order for two minutes. A finished order still gets the next one immediately -
that is what `RequestNewOrder` is for - and the hold is dropped for a player-issued order, for a squad
the player leads, and while a map script is deciding (`TriggerOnSquadRequestsNewOrder`), because a
scripted mode is entitled to its own answer. While held, the route is re-issued along the segment it
already had at most every 8 s (12 times per order), except while the squad is in a fight - it is
standing still on purpose there, and re-issuing a segment takes it out of cover. The segment is reused
rather than re-planned, because a re-planned watercraft route picks a fresh landing zone and walks the
boat up and down the shore.

### Boats stay in the water

Re-tasking is not the only way a squad ends up dismounting in open water. `Squad.CanReachSpawnPoint`
asks the *point's* vehicle filter whether the squad's vehicle belongs there, and a watercraft fails it
for anything inland - including a beach it can sail right up to. `Squad.CarryOutOrder` reads "cannot
reach" as a reason to get out - with a vehicle it calls `ExitVehicle` on the spot, and with none it
takes a Roam order from the spawn point it last reached, which hands it whatever ground vehicle is
parked there. A squad in a boat therefore steps out into the sea and goes looking for a truck.

The game already has the right answer for a boat. `Squad.MoveToSpawnPoint` sails a watercraft to one of
the point's landing zones, marks that segment `exitVehicleOnComplete`, and only then puts the squad
ashore to walk the rest of the way. A point that has a landing zone is therefore reachable by boat, and
the answer to `CanReachSpawnPoint` says so. Points with no shore are still out of reach, as before.

### How a squad fights its cover

Vanilla picks the closest vacant cover point in one grid cell, and distance is the only measure.
a bot under fire runs three metres to a fence post while a waist-high wall with a firing view sits
ten metres further on. The mod's selector scores every point within reach instead - it must block
the actual threat direction at crouched head height. Incoming fire takes priority when it comes
from a different direction than the bot's target. The selector scores the protected points for
coverage and distance, then checks the six best for a firing view. A bot in temporary cover
rechecks its position under fire, so an enemy moving around its flank can prompt a move.

The automatic rifleman gets a different rule, because he is a different weapon. A support gun that
takes the same closest-point cover as everyone else usually ends up in a hiding spot with no view,
and the squad's heaviest weapon stops firing - exactly when it matters most. The gun seeks a firing
position - cover that both protects against the contact and can see it, and it will reposition
further (40 m rather than 25) to get one. It is still one reposition per gun per twelve seconds,
so a moving contact does not march the gun around the field.

### Suppressive fire

A squad that knows where the enemy is - a located contact - but has nobody shooting at it (the
enemy has ducked back behind cover, or nobody has spotted him) keeps that ground dangerous - one
member fires real rounds at the contact's known position in short bursts, walked a little so the
beaten zone is a patch of ground rather than one man's footprints. The rounds are real - real
ammunition, real noise, real trajectories, real heat, through the game's own `Weapon.Fire` - so
suppression costs what it costs and the enemy's own bots feel it through this mod's feature 11.

Who fires is a decision, not a rotation - the support weapon when it can, otherwise the nearest man
with a working weapon. The suppressor must be standing, alert, not already fighting his own target,
not the one being shot at, inside the weapon's effective range and outside 25 m, and the squad's
own engagement rules (`MayEngageTarget`) still decide whether that enemy may be shot at at all.
Nobody on our side may be within a couple of metres of the firing line - the whole segment is
checked, not just the muzzle's forward ray, because a burst a squadmate walks across is the one
thing suppressive fire must never do.

### Settings

Under `[Squad tactics]`.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |
| `Cover when engaged` | `true` | Cover under fire everywhere, not only in close quarters. |
| `Better cover` | `true` | Score cover points for quality against the actual threat, not distance. |
| `Support firing positions` | `true` | The automatic rifleman seeks cover that can also see the contact. |
| `Suppressive fire` | `true` | Fire real rounds at a known contact nobody is shooting at. |
| `Keep squad together` | `true` | The leader does not sprint away from lagging followers. |
| `Watch the contact` | `true` | Idle squadmates watch the squad's last contact. |
| `Flanking support` | `true` | Send a nearby squad round the flank of a squad in contact. |
| `Infantry maneuvers` | `true` | Let AI infantry on both teams initiate flank attacks, covered advances, and withdrawals. |
| `Flanking range (metres)` | `250` | How far a squad may be from the enemy to be sent. |
| `Commander awareness` | `true` | Order priorities follow what the team has seen. |
| `Hold the objective` | `true` | A squad keeps its order for two minutes instead of being re-tasked as soon as it stops moving. |
| `Log diagnostics` | `false` | Log flanking moves, lost points and orders held. |

When a nearby squad is available, **Flanking support** can send it around the contact. A squad
fighting on its own can split into two elements with **Infantry maneuvers**.

- **Hammer and anvil.** The leader and support gunners establish a firing position. Once they can
  cover the move, the other element swings to the side and closes from that angle.
- **Covered advance.** When a flank is unavailable or the squad is too small for one, the two
  elements advance in turn, with one staying back to cover the other.
- **Withdrawal.** A squad taking heavy fire steps back in two groups. The first group gets set
  before the second leaves its position.

The squads keep their original objective and return to it after the maneuver. A blocked route
or a new order can end the maneuver early. Vehicle crews, scripted paths, and squads with a
player keep their existing orders.

## Feature 9 - ear pro

The player wears electronic hearing protection, modelled on the US Army's TCAPS (Tactical
Communication and Protective System). TCAPS earpieces seal the ear and play the outside world back
through microphones and a level-dependent amplifier - quiet sounds are raised, loud ones are held to
a safe level (about 82 dB) within a fraction of a millisecond, and the radio plays in the ear.

In game.
- **Hear-through.** Everything outside is heard through the earpieces - 150 Hz - 7 kHz, the
  bandwidth of earpiece microphones and speakers, so explosions lose their lowest rumble. Both ears
  share one gain, so a sound keeps its direction.
- **Noise cancelling.** Whatever has been sitting at the same level for about a second is background
  - a river, wind, an engine, a crowd - and is pushed down by `Noise cancelling` (18 dB). The
  canceller measures a slow envelope of the mix and compares the instant level against it - at the
  background level, it is background and goes down. Above it, it is something happening and comes
  through. A quiet background is left alone entirely (there is nothing worth taking out of a silent
  forest), a loud one is taken right down. The hear-through gain is deliberately not applied to the
  background either, so the figure is how far down it really is rather than how far down it is after
  being raised first. That is the point of it - a river you cannot hear over is a river that hides
  every footstep beside it, so the water drops and the footstep does not.
- **Situational awareness.** Quiet sounds - footsteps, movement, distant voices - come up by up to
  `Hear-through gain` (9 dB). Near silence is left alone, so nothing hisses between sounds.
- **Impulse protection.** Nothing plays louder than `Output limit` (-18 dB below full scale). A 1 ms
  look-ahead lets the gain clamp before a shot's edge arrives. Gunfire becomes a flat crack instead
  of a wall. The quiet sounds return over `Recovery` (150 ms) after each shot, the "pumping" of
  real level-dependent ear pro.
- **Radio in the ear.** Squad radio (feature 7) plays in the earpiece, past the hear-through, and
  stays clear over gunfire.
- **No ringing ears.** A blast or a heavy hit on your vehicle still knocks you about. But the
  game's deafened mix holds for 1 s instead of 5, then fades back over 2 s instead of 8.

The processing is a filter on the live `AudioListener`, so it acts on the game's whole mix after
its own mixer, music included. It runs while you are alive. The deploy screen and
spectating are heard as vanilla. Putting the earpieces in or taking them out crossfades over 50 ms.

### Settings

On the `Ear Pro` mutator's settings button, saved with the match setup.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Hear-through gain (dB)` | `9` | How much quiet sounds are raised. The earpieces' volume knob. 0 to 18. |
| `Output limit (dB below full)` | `-18` | The loudest the earpieces play. Lower clamps gunfire harder. -40 to 0. |
| `Noise cancelling (dB)` | `18` | How far a steady background is pushed down below its own level. 0 leaves the background where it is and only the hear-through gain applies to sounds. 0 to 30. |
| `Recovery after a shot (ms)` | `150` | How long quiet sounds take to come back after a shot. 20 to 1000. |
| `Squad radio in the ear` | on | Squad radio plays in the earpiece, past the hear-through. |
| `Deafness after a blast (s)` | `1` | How long the deafened mix holds. Vanilla is 5. 0 to 5. |

`[Ear pro] Enabled` in the config is the master switch.

## Feature 10 - platoon coordination

The friendly squads near you are your platoon, and it is a platoon, not the team - your own squad plus
the nearest friendly AI-led squads, up to `Platoon squads` (2 to 4, default 4). The rest of the team
is not on the net at all - those squads neither talk nor answer, and they never hear your calls.
Membership is sticky - a squad already in the platoon keeps its place while it is alive and within
`Platoon range`, so squads walking past each other do not swap the net over every second.

Their leaders talk on the platoon net, which is shown in the squad chat box. When you lead your
squad, the net is voiced in the right ear. Squads are called by
a callsign made of the NATO phonetic alphabet and their platoon number - "Alpha-One", "Bravo-One",
"Charlie-Two". The letter is the squad's place within its platoon, the number is the platoon. Squads
on a team are grouped four to a platoon in the order they are given a callsign, so the first four are
Alpha-One to Delta-One and the next four are Alpha-Two to Delta-Two - a team never runs past Delta
before its platoon number goes up. A callsign is fixed for the life of the squad, so a squad does not
change its name mid-firefight because another squad spawned or died. The squad net uses the same
callsigns when it names another squad, as in a flank.

A net that says everything is a net nobody listens to, so it only carries what the platoon does not
already know.

- **One fight, one report.** A contact another platoon squad has already called in, within 60 m of
  it and less than 25 s ago, is not said again. Five squads in the same firefight report it once.
- **Contacts cut in. Everything else waits.** While a contact is waiting to be said, objectives and
  moves are not queued at all, and they are the first to be dropped when three lines are already
  waiting.
- **One at a time.** One leader talks at a time, 4 s apart, and a line that waits more than 6 s is
  dropped as old news.

Every line has several wordings, picked at random with the last three kept out of the draw, so the
net does not repeat itself word for word.

On the net.
- **Contact.** A platoon squad that comes into contact after 20 s without one reports it once
  (at most every 45 s). It names the place against the nearest objective, as a platoon uses known
  reference points - "Charlie-One, contact, east of Harbor!", "Charlie-One, taking fire, east of
  Harbor!", "Charlie-One, enemy vehicle east of Harbor!". With no objective within 250 m it gives
  bearing and range from itself instead.
- **Support.** When squad tactics (feature 8) sends one platoon squad round the flank of
  another's contact, the pinned squad asks for support and the helper answers with its side.
- **Objectives.** A platoon squad within 150 m of an objective says when your team takes it
  ("Bravo-One, Harbor is secure.") or loses it. A point that changes hands again within 30 s is
  not announced again.
- **Movement.** A platoon squad given a new attack or defend order says where it is going, at most
  once a minute - "Delta-One, moving on Harbor.", "Delta-One, digging in at Harbor."

**Calling for support.** `Call for support` (N) calls in the spot under your crosshair, up to 1 km
away. Your call goes on the net with its bearing and range from you - "Platoon, Alpha-One,
requesting support at bearing 120, 300 meters." The nearest free platoon squad answers and moves to
a point beside it, on its own side, as in a flank - "Bravo-One, copy, moving to support, flanking
from the left." It then goes back to its own order once it arrives, meets the enemy, or after 60 s.
A squad is free when it is on foot, on an attack or move order and not fighting. With none free, the
nearest platoon squad says it is committed. Once every 10 s. This works whether or not the squad
tactics mutator is on.

### The platoon map

Hold the map key and the squads are named on it - each friendly squad is labelled at its leader's
position with its callsign in NATO short form - Alpha-One is `A1`, Charlie-Two is `C2` - the same
name the platoon net uses, so the map, the radio and the support call all call one squad one name.
The letter is the squad's place in its platoon and the digit is the platoon, which is the same two
facts the spoken callsign spells out.

The labels are placed through the map's own rectangle, not the screen - the game's expanded map is a
canvas image that can be scaled or pinned elsewhere and does not have to fill the screen edge to
edge, so a label lands on the leader's dot itself rather than drifting off it. Every callsign sits
on a dark plate sized to its text with a black outline, so one glance picks a squad out of any
terrain the map can show. Your own squad's plate is boxed in the team colour and its callsign is
bold, labels that land on the same patch of map push apart so two squads on one spot stay readable,
and the labels wait for the map to finish its slide open before they appear. With the Harp Visor
on, the open map also shows the team's recent enemy sightings.

**The order annotation.** Where your own squad's leader is taking it is marked on the map as well.
a gold diamond on the destination with the order in words under it - "ATTACK Hilltop" - read live
from the squad's current order. It is the same order the leader says on the squad radio (feature 7)
and the compass points at (feature 6), so what you hear, what you see on the strip and what the
map shows are one destination. An objective outside the map's frame is held at the edge, the way
the game clamps its own blips, so the marker still says which way out of the picture to go.

### Settings

Under `[Platoon coordination]`.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |
| `Platoon range (metres)` | `400` | How close a squad's leader must be to join the platoon. |
| `Platoon squads` | `4` | Squads in the platoon, your own included. 2 to 4. |
| `Call for support` | `N` | Calls in the spot under your crosshair. |
| `Squad callsigns on map` | `true` | Name every friendly squad on the map with its short callsign. |
| `Log diagnostics` | `false` | Logs every transmission, support call and platoon change. |

## Feature 11 - suppression

Ravenfield treats being shot at as almost nothing. A round that passes a metre from your head plays a
flyby sound and is otherwise invisible, and a nearby blast only deafens you - everything quieter for
five seconds, then eight seconds fading back, with nothing on screen at all. This feature makes both
readable, for you and for the bots.

**Near misses.** An exposed enemy round passing close to your head produces a pulse of edge
fringing, a vignette that leans toward the side of the pass, and a positional flyby sound. Each
round contributes once, with a weaker sound and visual effect near the edge of the detection radius.
Bursts build darker edges and drain more colour. The pulse clears first, and the sustained effect
fades over the next few seconds. Solid cover between you and the round blocks the reaction.
Flybys use the world audio mix and Ear Pro. Saturation and fringing run in the game's post-processing
stack.

**Concussion.** A blast concusses you, if it is close enough and big enough to.

- **Flash.** A white flash that fades in a third of a second.
- **Burn-in.** The frame the blast landed on is captured, shrunk to a small still, then laid back over
  the world as accumulated motion blur - 24 copies of it, each offset a little further along one slowly
  turning line and scaled a little further out from the centre, with a bell weighting. The offsets
  overlap almost completely, so they build into one continuous smear rather than separate ghosts - the
  frame lags behind a world that keeps moving underneath it, and pulls outward as you come round. About
  30% of the world shows through at full strength, so it reads as a still laid over a live world. The
  smear is at its longest right after the blast and pulls in as the world comes back, over
  `Afterimage` seconds.
- **Dark edges.** A vignette that fades with the concussion, on top of the burn-in.
- **No camera shake.** Being shot at and being blasted are things you see, not things that throw the
  camera about. The camera is shaken by damage, by feature 15, and only when a hit actually lands on
  you - a near miss does no damage, so it gets the vignette and the colour shift and none of the kick.
- **What counts as close.** A blast's reach comes from its own size, not from one number for every
  explosion - the game's damage radius decides it, and `Concussion radius` is only a ceiling on that. A
  grenade reaches about 8 m, a rocket about 10 m, a shell about 12 m. Overpressure falls away faster
  than linearly, so a blast at the edge of its reach is a fraction of one at your feet.
- **What does not count.** A blast you are fully behind a wall from does nothing at all - the same test
  the game uses to zero out blast damage, both to your feet and to your head. A blast with neither the
  radius nor the damage to have a shock wave - a smoke canister, a flare, a fuel drum popping, a
  scripted effect - does nothing either. And a blast no deeper than the one you are already concussed
  by does not restart it, so a burning wreck cannot keep the screen washed out for as long as it burns.

A blast deafens through `FpsActorController.Deafen` and the game's deafened mix.
`Ear Pro` (feature 9) shortens that effect.

**Fire lanes.** Bots remember where hostile projectiles actually travelled. At the default 10 m
fire-zone radius, one fresh round within about 7 m can make a bot stop and crouch. A round still in
flight only counts if the bot has a clear line to it, but a round that has stopped counts wherever it
landed inside the radius: the impact is heard through the cover that stopped it, so a burst into the
sandbag in front of a bot suppresses it just as surely as a round cracking past its ear. Repeated
fire builds enough pressure farther out. Bots also check the next few
metres of their movement and wait at a lane under fire, even when their destination is farther
away. They keep their path and resume when the lane clears or the crossing delay expires. A
bot can take a route away from a hot lane, and cover moves, player move orders, and scripted
paths take priority.

A suppressed bot is also shaken: its own shot cone widens with the square of the pressure on it, up
to three and a half times the weapon's spread. One round is a flinch, a sustained burst is a man
firing blind over his cover. That is the point of suppression - the enemy's fire has to get worse
while yours keeps him down.

Friendly fire has no suppression effect. Explosive projectiles are handled by the blast effects.

### The picture itself

The vignette, the flash and the burn-in are IMGUI, like the rest of the mod's overlays. The aberration
and the saturation shift are not, because they are not something on top of the image - they are a
change to the image. Both go through the game's own rendering stack instead, which it already ships.
the Post Processing Stack v2. Its volume renders `PostProcessingManager.ingameProfile`, the same
profile the level's colour grading is written into, and the stack re-reads that profile every frame.

So the effect is real post-processing on the GPU, in the single uber-shader pass the game already runs.
Chromatic aberration and colour grading are keywords in that same pass, so the cost is a couple of
texture samples, not a full-screen copy.

The profile belongs to the game, so this borrows it rather than owning it. It reads the level's own
saturation when it first takes over, writes only the two parameters it needs - the aberration's
intensity and a saturation shift on top of the level's - and puts the original values back the moment
suppression returns to nothing, the feature is switched off, or the level changes. Without that, the
last firefight would leave the world grey for the rest of the match.

The aberration is enabled by adding the effect to the profile at run time
(`PostProcessProfile.AddSettings`). The layer re-reads the profile's settings list at the end of every
render, so it starts working on the next frame. It is left there afterwards with an intensity of zero,
where it costs nothing - the renderer asks `IsEnabledAndSupported`, which answers false for a zero
intensity, so the shader keyword is never turned on. The layer also pre-creates a render bundle for
every effect type that carries a `[PostProcess]` attribute, so an effect added this late has one
waiting for it.

Colour grading is a graphics option in Ravenfield. With it switched off the stack drops the whole
effect and the saturation shift has nowhere to go. The aberration still works. The mod says so once in
the log rather than looking broken.

### Settings

On the `Suppression` mutator's settings button, saved with the match setup.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Flyby volume` | `0.9` | Volume of the suppression flyby sounds. 0 uses the game's flybys. |
| `Near-miss vignette` | `0.76` | How dark the screen edges go at full suppression. 0 turns off the near-miss vignette. |
| `Chromatic aberration` | `0.85` | How far the colour channels come apart at full suppression. 0 turns it off. |
| `Saturation shift` | `0.85` | How much colour incoming fire and blasts drain. 0 turns both off. |
| `Concussion strength` | `0.7` | How hard a blast right on top of you hits. 0 turns the concussion off. |
| `Afterimage (s)` | `4` | How long the flash and the burnt-in afterimage take to clear. 0.5 to 8. |

Under `[Suppression]`.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |
| `Near-miss radius (metres)` | `7.5` | Maximum distance for an exposed round to trigger player suppression. |
| `Concussion radius (metres)` | `20` | Ceiling on a blast's reach. Each explosion's own size decides the rest. |
| `Bot fire-zone radius (metres)` | `10` | Maximum distance bots consider for ducking and crossing holds. 0 disables both. |
| `Bot reluctance (seconds)` | `2.5` | Maximum delay at a crossing under fire. 0 disables crossing holds. |
| `Bot time down (seconds)` | `1.6` | Time down and shaken under heavy fire. 0 disables both bot reactions. |
| `Log diagnostics` | `false` | Logs concussions and every advance a bot holds off. |

### Squad guidance and support

When a cover assignment ends, the leader calls consolidation. Return to the leader and the rest of
the fire team. The squad status shows the leader's direction and distance. The squad resumes once
everyone is within 12 metres, with a 45-second fallback for members who cannot reach the group.

When leading the squad, aim at a reachable position and press Shift plus the cover key to send the
automatic rifleman there. The lane follows the direction in which you aimed. Press the cover key
again to recall the rifleman and consolidate.

The open platoon map shows the AI leader's current navigation path. A player squad leader can place
a reference marker on the minimap with Shift and right-click and issue a Support Position order
from the commander map's right-click menu. Squad leaders also see the current objectives of friendly
squads, while an AI-led player's map concentrates on their own squad's route and marker.

An AI-driven vehicle assigned to the player's fire team waits for the player to board. A helicopter
already airborne uses the game's landing controller to return toward the player's location.

## Feature 12 - the Harp Visor

A combat visor, worn rather than carried. It is not equipment - while its box on `Vision Pro`
is on it is simply on, with no slot, no pickup and nothing to hold. Press the toggle key (default
`P`, under `[Harp visor]`) to take it off or put it back on. The mutator's box stays the master
switch for whether the feature runs at all. It gives the player the two things a real one does - a
better picture of the field, and a better picture of the squad.

**Spotting.** Every enemy the player can actually see, inside `Spotting range (metres)` (350 m), is
marked with a small caret above the head and its range beside it, in the enemy's team colour. The
marker fades in over a fifth of a second instead of popping. Nothing is marked without line of
sight - the check is a fresh physics ray against world geometry, plus the game's own concealment
rules, so a target in a building, behind a hill or inside a canopy is not marked. At most 12 enemies are
marked at once, ordered by how close each is to the sight line rather than to the player, so a large
battle does not bury the man in front of you.

**Magnification.** Aiming down a scope is the visor at its best. The spotting range scales with the
scope's own magnification, so a marksman rifle spots as far as it shoots, and while scoped the
markers are drawn into the scope's own rendered picture rather than over the top of it - the
weapon's lens performs the final projection, so a marker sits on the target through magnification
and weapon sway the same way the crosshair does, on any scope, modded or stock. Markers keep clear
of the crosshair itself, and no range numbers are drawn inside the glass.

**Low clutter.** The old four-corner brackets are gone. A bracket that hugged a man at 10 m became a
wide frame at 300 m that sat over the one thing the player was trying to shoot. A marker that sits
above the head cannot cover the target no matter the range. While aiming down any sight the
friendly markers and edge ticks are switched off entirely - the sight picture belongs to the target.

**Shared eyes.** Each team shares its confirmed sightings across squads. A teammate's fresh sighting
can extend the player's visible marking range (indicated by an `S`), and the player's visor sightings
go back to the team. Bots within 350 m look toward their nearest recent contact when they are free
to look. Ravenfield's own detection, alert and engagement rules still govern target acquisition
and firing.

**Contact pings.** If a friendly bot spots an enemy within 350 m of the player, the visor can draw a
fading ring and range at the reported position. The nearest off-screen contact gets an edge cue.
While scoped, contact cues sit at the screen edge. Enemies already marked in view keep their
ordinary marker.

**Minimap.** The open map shows recent sightings from across the player's team as enemy-coloured
diamonds, including reports beyond 350 m. Pings and diamonds use the last confirmed position and
fade within 2.5 seconds of the relevant sighting. The map markers are part of the visor and work
with Platoon Coordination disabled.

**Who is who.** The fire team is labelled by role, not by the codename the game generated for each
body - the marker reads `TL`, `Gren`, `AR`, `Aslt` or `Rfm`, with the range appended once a man is
more than 25 m away. The tags are white and bold with a black outline rather than team-coloured - a
band of blue tags over a HUD whose own friendly marks are blue is camouflage, and white reads
against any background the fight can put behind a man. Close up the marker is the bar alone - the
men around you do not need labels - and the labels vanish entirely while aiming, as before.

### Settings

In the `Harp Visor` group on the `Vision Pro` mutator.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Marker size` | `1` | Scales the marker caret. 0.4 to 2.5. |
| `Spotting range (m)` | `350` | Enemies further away than this are not marked. Magnified while aiming. |

Under `[Harp visor]`.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |
| `Spotting range (metres)` | `350` | Enemies further away than this are not marked. Magnified while aiming. |
| `Squad range (metres)` | `400` | How far away a squadmate is still marked. 0 turns the markers off. |
| `Log diagnostics` | `false` | Logs the visor finding no camera, which happens while a level loads. |

## Feature 13 - milsim movement

This is part of feature 3, not a feature with a switch of its own - it and the navigation stabiliser
are resolved together by `BotDirector` (see *How a bot's movement is decided*), so they share the
`Bot Navigation` box on `Bot Mechanics`. `[Milsim movement] Enabled` in the config turns the
doctrine off without turning off the navigation work.

Vanilla infantry move as individuals - each one runs at its own waypoint at its own speed. A squad
therefore arrives as a scattered crowd, sprints straight through a firefight, and takes every corner
at full tilt. This feature puts a small set of trained-section habits on top of that.

All of it is a policy reported to `BotDirector` (see *How a bot's movement is decided*), so it applies
to every bot without touching the game's own order, cover or vehicle logic. Everything one-shot is
exempt - cover moves, player orders, scripted paths, vehicle entry and repair trips all have to be
allowed to finish.

**Bounding.** Under contact an advancing squad is split into two elements by formation slot - one
bounds forward while the other halts and covers, then they swap, every `Bound length` seconds. The
squad leader is never one of the held, and that is what makes it work - the rest of the squad has no
destination of its own - it paths to a formation slot around the leader - so holding the leader stops
the slots as well and the squad comes to a complete standstill for half of every cycle. With the
leader walking, one element halts and covers while the other bounds forward with it. Nothing is
teleported or re-ordered. Bounding only applies to a squad on an attack or move order that is
actually in the fight, and each squad runs its own cycle, so the whole battlefield does not move in
lockstep. **Your own fire team bounds too** - leaving it out made the one squad the player is actually
with the only squad on the map that walked through a firefight in formation. The player is the
exception rather than the squad - they are never held, the rest of the team follows them, and it still
goes where the player goes, a half at a time. Turn it off with `Bound by fire teams` and squads
advance as one group.

A bot that is held has to *say* it is held, not just stop. The walk animation is driven by
`IsMoving()`, which is `hasPath && !IsHalted()` and never looks at the velocity, so a bot held at zero
velocity still plays its walk cycle on the spot. A held bot therefore reports itself as not moving, and
stands still the way a soldier covering does.

**Walk, do not run.** A bot stops sprinting once a target it has seen is closer than `Walk inside`
(120 m), while it is taking fire, and while its squad is in a fight. A follower that has fallen behind
its leader may still run to catch up. Sprinting is for crossing ground nobody is shooting at.

**Corners.** A bend in a route is taken as a stop rather than as a swing - when a bot reaches a
waypoint and the next leg leaves at an angle, it pauses for `Corner check` seconds before it rounds
it. The corner is read from the path, not from the direction the bot happens to be moving, so a
re-route is not mistaken for one, and a bot that has a target in sight skips it altogether - in combat
the path is re-cut every time it strafes, and a strafe is a sharp change of direction by definition.

**Spacing.** A bot about to walk into the back of a squadmate eases off instead of crowding through
it, so a squad moves as a spaced line. Only squadmates ahead count. One behind is following, not
blocking. The slow-down bottoms out at 40% speed - enough to stop a crowd, not enough to turn a squad
into a shuffle.

**Going to ground.** That is feature 11's job and this defers to it - a bot with rounds cracking past
it stops where it is and gets low.

### Settings

In the `Bot Navigation` group on the `Bot Mechanics` mutator.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Bound length (s)` | `3.5` | How long each element bounds before they swap. 1 to 10. |
| `Corner check (s)` | `0.35` | How long a bot pauses at a sharp turn. 0 turns the pause off. |
| `Squad spacing (m)` | `3` | How close a bot may get to a squadmate ahead before it eases off. 0 turns it off. |

Under `[Milsim movement]`.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |
| `Bound by fire teams` | `true` | Off makes squads advance as one group. |
| `Walk inside (metres)` | `120` | A bot stops sprinting inside this range of a seen target. 0 turns it off. |
| `Log diagnostics` | `false` | Logs bots bounding and bots checking corners. |

## Feature 14 - nerve system

Everything about what the player feels rather than what the game tells them. It starts with dying.

Vanilla kills you the way a scoreboard does - the view stays exactly where it was, the HUD canvas
switches itself off, and a moment later you are somewhere else. There is no weight to it. With this
feature the world closes in instead - the edges of the screen darken first, the clear centre shrinks
until only what is straight ahead is left, and then that goes too. The fade is **exponential-out** -
most of the change in the first third and then a settle - so the lights go out rather than a wipe
crossing the screen. It stays black until you are back in the world, and then the view opens again on
the same curve. `Hold the black until you respawn` is on by default. Turning it off reveals the
scene after a moment. The tactical map and killer view are disabled while dead. The deployment
screen stays available for picking a spawn point.

**The black is held until the respawn, with no timer at all.** It used to open on a timer about a
second after the fade finished, which is a fraction of the wait - Ravenfield takes at least six seconds
to respawn the player, so the death screen appeared to "suddenly open up" while the player was still
dead and waiting. It opens for one reason only - the player is alive again - plus the cases where there
is no respawn coming at all - the match is over, or the game has put the player in the spectator view.

It does not lift after a long wait either. There used to be a 45 second backstop "so a death that can
never resolve cannot leave the screen black for the rest of the session", and 45 seconds is exactly the
kind of time a player takes to read the spawn map or step away from the keyboard - the screen came back
on a player who had not spawned. The question the hold asks is *is this death going to resolve?*, and
that is answered by the match state, not by a stopwatch.

**One fade per death.** The fade used to restart every couple of seconds while the player was dead.
it finished, the poll saw a still-dead player, and it began again. A death is now recorded once, and
the only thing that can start a new fade is a new death.

**You hear yourself die.** The radio does not cut out the instant you are hit. The squad is still out
there and the net is still live, so whatever is queued or in flight keeps playing over the death, and
the chat box keeps its lines for their normal lifetime - it is cleared on the next deployment instead,
because that traffic belonged to the previous life. A few seconds later (`Silence after death`, 3 s by
default) the whole mix goes - the game's own deafened snapshot takes the world down, muffled and quiet,
and the mod's own radio is faded by hand over the same time, because an `AudioSource` with no mixer
group does not pass through the mixer a snapshot controls.

**The sound goes out as fast as the light does.** The deafen takes `Blackout (s)` - the same second
the view takes to close - and uses the same exponential-out curve, so the world falls away and the
picture goes together instead of the screen going black and the player still hearing everything for
another three seconds. The radio gain uses the same curve, so the two do not drift apart.

There is one floor under it. `FpsActorController.Die` sets the mix back to `Default` over four seconds
the instant the player is killed, so a deafen that started in that same frame would be undone by it.
The deafen therefore starts a seventh of a second later, which is later than that call and shorter
than a blink. `Silence after death` at `0` means that floor and nothing more.

**The first deployment is black and silent, all at once.** The level's first spawn does not fade in
from a clear screen - the player is in black and in the deafened mix from the instant the world
appears, with nothing to fade from, and the reveal then opens both together over `RevealSeconds`. It
reads as waking up rather than as arriving. Coming back from a death is quicker (1.5 s), so the world
is already there when you can move again.

It is keyed to the **spawn**, not to "the player is alive" - the black is put on from the
`Actor.SpawnAt` postfix for the local player's actor, because the game can have a player actor a
moment before it actually spawns it, and a black-and-deafen started then opens again within the second
- so on a slow deployment the whole effect is gone before the player has seen the world, and the real
spawn has none.

Two things make it work.

- **It is drawn under the game's UI, not over it.** The fade is a quad drawn by the player's own
  camera, at the near plane, so the world goes dark and everything the game draws on a canvas stays
  on top of it. This mattered - the overlay used to be IMGUI, and IMGUI draws over every canvas, so a
  dead player's spawn countdown and loadout screen were under the black - the one screen they have to
  read and click. A camera-drawn quad is the layer just above the world and just below the UI, which
  is where a screen effect belongs. It is skipped while paused and while spectating.
- **Death is polled, not hooked.** `LocalPlayer.actor.dead` is set inside `Actor.Die` before anything
  else happens, and a dead actor is never cleared from `LocalPlayer` (only the next spawn replaces
  it), so watching the field cannot miss a death or mistake a respawn for one. A hook would have to
  name one overload of `Actor.Die`. The poll sees every way into it.

The blackout is a shrinking ring plus a flat black that finishes it, so the fade always ends truly
black rather than at a very dark edge. Both are baked into one 72x72 texture, rebuilt for each frame
of a fade and stretched over the camera's frustum - cheap enough to do without a shader, smooth once
bilinear filtering takes it to full screen, and one draw rather than two that a transparent queue is
free to order either way round.

### Settings

On the `Nerve System` mutator's settings button.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | on | The feature's box on the mutator. |
| `Blackout (s)` | `1` | How long the view takes to close in to black. 0.2 to 3. |
| `Hold the black until you respawn` | on | On holds it until you are back in the world. Off reveals the scene after a moment. |
| `Silence after death (s)` | `3` | How long you still hear the world and the radio after being killed, before it all fades out. 0 deafens as soon as the game's own death mix has been got past - a seventh of a second. 10 is a long last few seconds. |

Under `[Nerve system]` in the config.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |

## Feature 15 - explosion FX

An explosion in Ravenfield is a damage event with a prefab stuck on the projectile. A grenade and a
tank shell look much the same, the burst is over in a moment, nothing lights the ground, and nothing
is left behind. This feature draws its own blast over the vanilla one, in layers, each with the timing
that makes it read as a blast.

| Layer | Lifetime | What it does |
| --- | --- | --- |
| Flash | 0.13 s | A white-hot burst at the point of detonation, at full brightness on the first frame. |
| Core | 0.42 s | Three overlapping quads behind the flash, cooling from white through yellow to orange. |
| Fireball | 1.15 s | 14 puffs thrown outward and up, expanding and cooling, with a slow flicker so the ball boils. |
| Shockwave | 0.5 s | A thin ring across the ground, fast at first and then slowing. In the air it is a shell in the camera's plane instead. |
| Dust | 1.5 s | A second, slower ring of dust along the ground, as wide as the blast is big. |
| Sparks | 1 s | 26 streaks, stretched along their own velocity, thrown out under gravity and cooling. |
| Debris | 2.2 s | 12 dark chunks on ballistic arcs that settle on the ground. |
| Impact cloud | `Smoke (s)` | 7 dense puffs at the point of impact plus 16 of dust rolling out flat along the ground - what the blast hit, and the last thing to fade. An airburst gets none. |
| Smoke | `Smoke (s)` | 16 puffs that rise, expand, drift on a wind of their own and cool from warm grey to pale grey. |

On top of that, a blast close enough to hurt whites out the screen for a frame and lights the ground
through its pooled muzzle-flash light. The camera is shaken only when the blast actually hits you.
`Actor.Damage` is what drives it, on the `balanceDamage` the game applies to the people a blast
reached. A shell that goes off behind a wall, or just outside its own reach, does not move the camera.
Nor does one while you are seated in a vehicle - a vehicle camera is mounted to the hull, and a
vehicle's own gun puts an explosion into the ground every time it fires.

Two things about the drawing.

- **No shader of its own.** A mod cannot ship a shader asset and a Unity build cannot compile one at
  run time, so the effects are geometry - quads in one mesh, drawn through the game's own particle
  shaders (`Particles/Additive` and `Particles/Alpha Blended`, both present in the build) with
  textures generated in code at level load - a soft glow, a noise-filled smoke puff and a shockwave
  ring. See *Notes* for why brightness lives in the material tint rather than the vertex colours.
- **Found through the game's own event.** `ActorManager.OnExplosion` is a public
  `UnityEvent<ExplosionInfo>` the game invokes in `ActorManager.Explode`, and every path into a blast
  goes through that method - grenades, rockets, tank shells, C4, destructibles, scripts. Listening
  there catches all of them without a patch on a method with two overloads.

A blast under water is a column of steam and a ring on the surface rather than a fireball. Vehicle
wrecks explode through `Vehicle.Explode` and keep their own prefabs.

### Settings

On the `FX` mutator's settings button.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | on | The feature's box on the mutator. |
| `Explosion size` | `1` | Multiplies every drawn size. 0.4 to 2.5. |
| `Smoke (s)` | `4.5` | How long a blast's smoke hangs. 0 turns the smoke off. |
| `Camera shake` | `1` | How hard a blast that hits you rocks the camera. A blast you were not hit by never shakes it. 0 turns it off. |
| `Screen flash up close` | on | Off keeps the white-out off the screen. The world effect is unchanged. |

Under `[Explosion FX]` in the config.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |

## Feature 16 - inventory

Enable **AHEADS Inventory** and press `T` on foot. Hover an icon to see its name and any
ammunition details. Drag between **Vicinity**, **Backpack**, and **Equipped** to take, stow, equip, or
drop an item. Each item needs its own space, including duplicates. The preview shows whether the
footprint or slot fits before release. Hold the item and press `R` to rotate its footprint.

### Packing the bag before spawning

A **Bags** button sits under the native loadout section, below the gear row. It opens a bag screen of
its own, the same 6 × 6 backpack grid you get in the match, next to a list of supplies. The native
loadout panel goes away while the bag is up and comes back when you close it, so nothing is hidden
behind the buttons. Click a supply to pack one, click a bag item to take it back, or click the minus
beside a supply to take one back that way. **Back** or `Esc` puts the bag away and returns you to the
loadout screen, where `Esc` pauses the game as usual. The kit is issued into your backpack on every
spawn. It drops with the rest of your kit when you die and is there again on the next life.

Two things can be packed.

- **Field dressings.** One point each. They are what `N` spends to treat a wound. A bag without
them means no self-treatment unless you find some on a body.
- **Magazines.** Two points each, one whole spare magazine for one weapon in the loadout. The
weapon's own round count sets the size. A modded rifle therefore works the same as a vanilla one.
A magazine is an item, the same as a dressing. It takes a cell in the grid, it goes into your
backpack on spawn, and it drops with the rest of your kit when you die. Using it loads it into the
matching weapon, where the magazine HUD takes over. A magazine for a weapon you are not carrying
stays in the bag until you are.

The budget is the **Bag points** setting, ten by default. Points are only spent on what is in the
grid, so taking something back always gives its points back.

The vanilla **medipack** and **ammo box** are no longer offered to the player. Both are area supplies
with their own economy. A medipack heals everyone within six metres every three seconds. The bag
replaces them. Bots keep both. They now also carry a dressing or two and one spare magazine for
their primary, all of it on the body to be searched.

Drag any item into any equipment slot. The primary and sidearm slots each hold one item of any
size. In the gear row, an item uses adjacent slots based on the larger of its width and height, up
to all three gear slots. The preview highlights every slot it will occupy. Displaced items go into
the backpack if they fit and drop nearby otherwise. Drag equipped items into **Vicinity** to drop
them at your feet. In the backpack, drag one item onto another to exchange their positions when
both footprints fit.

Double-click ground loot to stow it, a carried item to equip it, or an equipped item to stow it.
Right-click a consumable in the backpack or equipment panel to use it. Equipped grenades,
medipacks, and ammo bags free their slots when you spend their last charge. The backpack and
equipped supplies drop on a normal death and reset between matches.

Quick interaction still uses `F` by default.

| Action | How | What happens |
| --- | --- | --- |
| **Drop** | the key (`F`), with nothing pickable under the crosshair | The weapon, gear or equipment in your hands goes on the ground in front of you, with the ammunition it has left, and the slot is freed. |
| **Pick up** | the key (`F`), with a dropped item under the crosshair | The item goes into its preferred slot or another free position. If it displaces equipment, the old items go into the backpack or drop nearby. |
| **Stow a duplicate** | the key (`F`), aiming at gear already equipped or in your backpack | The whole item goes into a separate backpack slot with its own ammunition or charges. If it cannot fit, it stays on the ground. |
| **Take ammo** | hold `Alt` and press the key (`F`) while aiming at a weapon that matches one you have equipped | Its loaded and spare rounds go into the equipped copy's reserve. Rounds that do not fit stay in the weapon. The weapon stays on the ground even if emptied. |
| **Take a custom item** | the key (`F`), aiming at a custom item | The item goes into the backpack if it fits. If there is no space, it stays on the ground. |
| **Loot the dead** | nothing - it happens by itself | A bot that dies leaves everything it was carrying where it fell, spread over about a metre. |

The quick-interaction prompt appears when your hands are free. **Vicinity** and quick pickup both
respect walls and reach.

Quick pickup prefers the primary slot for rifles, the sidearm slot for secondary weapons, and
the gear row for gear. It checks the other slots before displacing anything. Quick pickup draws
the weapon. Inventory drag and double-click preserve the weapon in your hands when it stays
equipped. Toggleable gear such as a flashlight stays in its slot until you activate it.

Ammunition is kept for the whole weapon, an underbarrel launcher's included, and the game's "carries
an ammo bag / medkit / repair tool / smoke" flags are re-read from the slots after every change - the
game sets them at spawn and never clears them, so a dropped ammo bag used to still count.

The rules that keep the key from fighting the game.

- **The game's use comes first.** `F` is the game's own use key - it gets in the seat, opens the door
  or presses the button its use ray is on, and with none of those it grabs a ladder in front of you.
  When the press is also the game's use and the game has one of those to act on, the drop half does
  nothing. This replaces an older rule that blocked dropping anywhere within 9 m of any vehicle,
  wrecks included, whichever key the drop was on.
- **An item under the crosshair wins.** The prompt has already said what the key does, so a pickup
  takes the press, and the game's own use of that press is cancelled the way the game cancels its own
  (a pickup beside a jeep used to put you in the driver's seat as well). The decision is made at the
  start of the game's `FpsActorController.UpdateInput`, before the game acts on the key.
- **Hands busy, the key does nothing.** Seated, on a ladder, swimming or knocked down, the game will
  not put a weapon in your hands. A pickup there used to destroy what you held without handing over
  the new one, and a drop pulled your next weapon out on the ladder. Only what is really in your hands
  can be dropped - not a rifle that is holstered for a ladder.
- **The crosshair looks past bodies.** Your own legs when you look down, a corpse lying across the rifle
  it dropped, and trigger volumes like capture zones are passed over. A wall is not. The item's box is
  fitted to its model once it is built, so the stock and the muzzle count, not just the middle.

**What a dropped item is.** The game's own weapon prefab, stripped exactly the way the game's blueprint
pickups strip it (`WeaponPickup`. `CullFpsObjects`, then keep the third-person transform), which throws
away the animator, the first-person parts and every script on it. It is built on approach rather than
at spawn - a squad's death can leave twenty-five items, and instantiating twenty-five weapon prefabs in
one frame is a visible hitch for something the player cannot see yet.

**Drops find the ground below them.** The drop point is found with a downward ray against the
game's own ground mask (`Actor.PROJECT_TO_GROUND_MASK`) that skips every actor, because the first thing
a ray from just above a dead bot hits is the bot itself - that is what used to lay its rifle out at
chest height. It also skips vehicles and loose props, which drive off or fall over and leave the item
hanging. The ray starts no more than 1.2 m above the feet of whoever dropped it, so indoors the rifle
lands on your floor and not on the ceiling or the floor above, and it reaches 500 m down, so a bot
shot out of a helicopter drops its kit on the ground under it. A drop is pulled back short of a wall
in front of it. Manual drops and equipment swaps require reachable ground for the displaced items.
If the drop cannot land safely, you keep your equipment. A death over deep water or without suitable
ground can still leave no loot.

**Dropped kit has no physics or pickup collider.** It sits on the nearest suitable ground as soon
as it drops. Inventory checks the crosshair against the item's own rotated bounds and uses a separate
ray to check for walls. Players, vehicles, and projectiles pass through the item from the moment it
appears.

When a weapon model loads, its visual mesh is aligned to the slope. Short ground checks under both
ends of the mesh account for small bumps around the resting point. The model stays inactive while
its gameplay and physics components are stripped.

**Ammunition is the item's, not a fresh loadout.** A rifle picked up off a corpse is exactly as loaded
as the man who dropped it, down to the half magazine. The game's own blueprint pickups write to the
shared weapon configuration asset instead, which every copy of that weapon in the match reads from. This
sets the instance's own counters, which is the only place they belong.

### Settings

On the `Inventory` mutator's settings button.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | on | The feature's box on the mutator. |
| `Items last (s)` | `90` | How long dropped kit stays on the ground before it is cleaned up. 10 to 300. |
| `Bag points` | `10` | The budget for the pre-spawn bag. A dressing costs one point and a magazine two. 4 to 30. |

Under `[Inventory system]` in the config.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |

### Custom items for C# add-ons

`InventoryApi.DescribeWeapon(entry)` and `DescribeEquipped(slot)` expose the same item metadata
for native gear. Native weapon definitions are read-only and their IDs last for the game session.
`Use item dimensions in the backpack` controls whether each item occupies its full footprint or
one cell. Change it before starting the match.

Reference `MissionGunner.dll` and declare `[BepInDependency("local.missiongunner")]` on your BepInEx
plugin. Register each definition once in `Awake` using a namespaced ID. An optional `Sprite` supplies
the inventory icon. Item footprints range from 1 × 1 to 6 × 6 cells.
Pass rows such as `new[] { "##", "#." }` in place of the width and height to define an irregular
footprint. A period leaves that cell available for another item. Supply a sprite with transparent
artwork in any empty cells.

```csharp
using MissionGunner;
using UnityEngine;

InventoryApi.Register(new InventoryItemDefinition(
    "example.fieldkit.salvage", "Salvage bundle", "Materials", 2, 1));

// Call from a gameplay event on Unity's main thread while Inventory is enabled.
InventoryApi.TrySpawn("example.fieldkit.salvage", worldPosition, 2);
InventoryApi.TryGive("example.fieldkit.salvage", 1);
int carried = InventoryApi.Count("example.fieldkit.salvage");
bool spent = InventoryApi.TryTake("example.fieldkit.salvage", 1);
```

`Find(id)` returns the registered definition. Duplicate IDs keep the original definition and
`Register` returns `false`. `TryGive` and `TrySpawn` create individual items. `TryGive` and
`TryTake` apply the full quantity or leave the backpack unchanged. The legacy `MaxStack` property
always returns one. For a consumable, pass `onUse: actor => ...` and return `true` only when the effect should
consume one unit. The callback runs on the main thread. The API manages the local player's backpack
and ground items for the current match.

At most 100 items are kept across the whole map. The hundred and first removes the one furthest from
you, not the oldest - in a big battle the oldest is often the one at your feet. An item whose time is
up stays while you are within reach of it, and goes once you step away. A bot the game removes from
play (a silent kill) leaves nothing, and neither does a second death of an actor already dead. A new
level clears them all.

## Feature 17 - shoot through walls

A round that hits cover it can get through keeps going instead of being spent on it, with less energy
on the far side. Vanilla is binary - a projectile hits a collider and dies, unless that collider carries
the `Piercable` tag, in which case the old "piercing" path disables it for one raycast, finds what is
behind within five metres, damages *that* - and kills the round anyway. So a fence in vanilla does not
save the man behind it, but it does eat the bullet, and a wall always does.

Two numbers decide it, and both are measured rather than guessed.

| Question | How it is answered |
| --- | --- |
| **How much wall is it?** | The thickness is measured where the round met it - a ray is cast back at the surface from just beyond it, restricted to static level geometry, and the distance from the entry face to the far face of the same collider is the thickness. A mesh with no far face within reach is treated as solid - guessing "thin" is how a round ends up flying through a warehouse. |
| **What is it made of?** | A `Piercable` collider is the game's own list of fences, railings and glass, and costs a round almost nothing. A collider whose name says it is flimsy - fence, wire, glass, window, plank, board, wood, door, sheet, grill - costs a third of its measured thickness. Everything else costs its full thickness. |

Each projectile carries a budget in metres of plain wall, taken from its own damage - a 5.56 rifle is
about **18 cm**, which is a plasterboard wall with room to spare and a concrete wall not at all. A
weapon with twice the damage gets twice the budget, which is roughly how full-power rifle and
machine-gun rounds behave against masonry. Ground absorbs outright, and so does anything with a
rigidbody - a crate is knocked over, not passed through - and so is a `Destructible`, because a pallet
or a fence panel is meant to be shot to pieces rather than shot through.

| Round | Crosses | Does not |
| --- | --- | --- |
| Rifle, 18 cm budget | A fence, a window, a plasterboard wall, a shed | A 30 cm concrete wall, a bunker, the ground |
| Pistol, 5 cm budget | A fence, a pane of glass, a plywood door | A plasterboard wall at distance |
| Rocket | Nothing by penetration - it passes a fence and detonates on the first wall behind it | - |

**What is left of it.** Crossing a surface costs a round part of its damage, in proportion to how much
of its budget the surface took - a chain-link fence barely touches it, a wall of its full thickness
costs the whole of `Damage kept per wall` (0.55 by default). That is why a rifle comes out of a fence
almost whole and out of a plasterboard wall doing a bit over half - and out of a brick wall not at all,
because it never gets that far. The velocity drops with it, so the round also slows, and drops a little
more over the distance left. Damage is scaled per projectile, never on the weapon's shared
configuration asset, which every round of that weapon reads from.

**A wall is not a shield.** The round is put down just past the far face of the surface it crossed,
not at the end of the frame's step, so a man standing a metre behind plasterboard is still in front of
it when it comes out. Without that a five-metre step would carry the round clean over him and the wall
would save him by accident. A man standing in the thickness being crossed - pressed against the far
face of a fence, or in a gap in a wall - is not skipped either: the round is held just short of the
nearest body the game would have hit, and his own raycast resolves it next frame. A ray that starts
inside a collider does not report it, which is why putting the round down past the far face was enough
to make a man hugging a fence unshootable.

**Cost.** Nothing per frame. The decision is hung on the projectile's own line-of-sight test, which the
game already performs once per frame per round. The answer is turned into "nothing there", and the only
added work is on the frame a round actually meets something it can cross - one probe raycast to measure
the surface, one short forward ray to find a body in the skipped thickness, against two reused
raycast buffers, and a dictionary lookup for its budget.

### Settings

On the `Shoot Through Walls` mutator's settings button.

| Setting | Default | Meaning |
| --- | --- | --- |
| `Enabled` | on | The feature's box on the mutator. |
| `Penetration power` | `1` | Scales every round's budget. `2` makes every wall half as thick and lets a rifle through brick. `0.5` turns a rifle into a pistol. 0.2 to 3. |
| `Walls per round` | `3` | The most *walls* one round may cross before it is spent. A fence panel or a pane of glass is not one of them - thin cover costs the round budget, not one of its three walls. 1 to 6. |
| `Damage kept per wall` | `0.55` | What is left of the round's damage after crossing a wall of its full thickness. A fence costs a fraction of that, because it costs a fraction of the round's budget. 0.1 to 1. |
| `Log every penetration` | off | Write every surface a round crosses to the log, with its measured thickness and what the round had left. |

Under `[Shoot through walls]` in the config.

| Key | Default | Meaning |
| --- | --- | --- |
| `Enabled` | `true` | Master switch. |

## Feature 18 - ammunition

Enable **AHEADS Ammunition** for individual magazines and **AHEADS Inventory** to carry or loot
them with their weapons. A reload exchanges the loaded magazine and retains the rounds left in it.
The HUD draws magazine silhouettes directly over the world. Blue marks the selected magazine, white
marks full spares, yellow marks partial spares, and black at 20% opacity marks empty spares.
For weapons with custom reloads, the HUD groups reserve rounds by the weapon's magazine capacity. Inventory shows
loaded rounds, reserve rounds, and spare magazine status on hover. Equipping a ground weapon
through Inventory transfers its loaded rounds and each spare magazine, including for a matching
weapon already in your kit. Hold `Alt` while pressing the quick pickup key to fill the equipped
weapon's reserve from a matching item on the ground.

Existing setups using the Workshop release of Magazine Nextgen (item 3705674324) start the match
with AHEADS Ammunition. The migration carries over the settings for skipping empty magazines.
Explicitly selecting AHEADS Ammunition uses its own settings. For a local copy of Magazine Nextgen,
switch its entry off in the picker and enable AHEADS Ammunition.

Magazines can also be packed before spawning, in the **Bags** screen under the loadout. Each one is a
whole spare magazine for one weapon entry, carried as a backpack item and drawn as its own icon on
the magazine HUD once it is loaded into the matching weapon. The vanilla ammo box is no longer
offered to the player, because the magazines replace it. Bots still carry theirs.

Each weapon starts with one loaded magazine plus its starting reserve divided by its magazine
capacity. A remainder gives one partially filled spare. Each tracked magazine keeps its HUD
position through reloads. The settings cover skipping empty magazines,
retaining a chambered round, and displaying the magazine HUD. Integral and incremental reloads,
single-shot weapons, mounted guns, and infinite ammo use Ravenfield's own reload rules. Crates
refill up to one magazine's worth per supply tick, capped by the weapon's resupply setting.

### Custom ammo boxes

Reference `MissionGunner.dll` and register your loaded weapon entry with a shared ammo type.
On Unity's main thread, use that type in an Inventory item callback. A successful call supplies
the entire box to reserve and consumes one box. A full reserve or incompatible weapon leaves
the box in the backpack. Use `AmmunitionApi.ReserveRoom(weapon)` for reserve capacity and
`AmmunitionApi.GetAmmoType(weapon)` to look up compatibility. An optional subweapon index on
`RegisterAmmoType` follows `Weapon.GetSubWeapon`.

```csharp
using MissionGunner;

const string AmmoType = "example.armory.556";
AmmunitionApi.RegisterAmmoType(rifleEntry, AmmoType);
InventoryApi.Register(new InventoryItemDefinition(
    "example.armory.556box", "5.56 mm ammo box", "Ammunition", 2, 1,
    onUse: actor => AmmunitionApi.TrySupplyRounds(actor.activeWeapon?.GetActiveSubWeapon(), AmmoType, 30)));
```

## Feature 19 - VehicleSense

Enable **AHEADS VehicleSense** in the mutator picker. **Predictive friendly infantry avoidance**
defaults to on. AI ground drivers use teammates' current movement, including the player's, to slow,
yield, or steer clear of a predicted crossing. Friendly collision damage protection is a backstop.
Turning off predictive avoidance keeps the original bot collision protection and the navigation and
gunnery improvements. Leaving the mutator unticked uses Ravenfield's vehicle behavior.

Ground vehicles use ground controls. A driver that stops making progress can try a short escape
turn, then request a new path to the same destination. Mounted gunners can pick up visible enemies
in front of them and fire when the gun is ready, aligned, and clear of friendly units and cover.

## Additional combat and field systems

| Workshop module | Current location |
| --- | --- |
| Body and Medic | **Injuries & Medical** |
| Hectic and view controls from Mechanism | **Vision Pro → View Controls** |
| Knock Out | **Injuries & Medical** for gameplay and **Nerve System** for the downed view and death blackout |
| Inventory | **Inventory** |
| Weapon controls from Mechanism and malfunctions from Uncertainty | **Weapon Handling** |
| Regiment | **The Brotherhood** for Field Map, command wheel, and voice settings |
| Stamina | **Stamina** |
| Suppression | **Suppression** |
| Damage variation and grenade fragmentation from Uncertainty | **Injuries & Medical** and **Explosives** |

**Injuries and medical.** Projectile hits can graze or disable limbs. Direct limb hits leave a
casualty alive and can lead to bleed-out. A serious injury can put a player or bot down until
treated or until they bleed out. Set the player's dominant hand to right, left, or random.
Losing the supporting arm increases recoil, and leg loss slows movement. Bullet damage variation
is configurable on the same mutator.

Any solid hit can also knock an actor down while they still have most of their health, at the
chance set by the mutator's "Chance a hit knocks an actor down" slider (eight percent by default,
zero turns it off). A graze never does. An actor on the ground is alive, keeps their health, and
lies there for 55 seconds. Bleeding cannot take them below one point during that window, so the
timer is what ends a casualty, not the loss of blood. A second hit on a downed actor is not held
back by any of this and still finishes them.

Tap `N` while aiming at a nearby injured teammate to treat them. Treatment spends a carried
field dressing or a medkit charge if medical supplies are required. When that requirement is off,
bleeding also stops above 70% health. Hold `N` while aiming at a fallen actor to drag them.
Eligible nearby bots can drag downed allies away from incoming fire and treat them. Deployed
vanilla medkits have a 15-second lifetime cap, and equipped medkits start with four charges.
A casualty also calls for a medic over the squad radio, the bot sent back for him answers, and a
treated man says he is up. The calls need `The Brotherhood` and its `Squad Voices` setting, and
are made in the same voices as the rest of the squad traffic.

**Stamina.** Walking, sprinting, crouching, crawling, and jumping spend stamina. Standing still
recovers at four times the baseline rate. Sitting or resting prone recovers at eight times the
baseline rate. Sprinting becomes available again after recovering from exhaustion.

**Weapon handling and view controls.** The weapon and muzzle sway even while standing still.
Movement increases sway, and crouching or going prone reduces it. The sway is the weapon's own
wobble, not a decoration on the model. The muzzle turns with it, and the round leaves that muzzle,
so a shot taken while the weapon is off its rest lands where the swayed muzzle points. The wobble
is a slow wander, a faster tremor and the breath, each weapon seeded on its own, so it drifts like
a held rifle instead of repeating on a stopwatch. Holding an aim for ten seconds costs a little
steadiness.

Both sway amounts are set on the `Weapon Handling` mutator. `Hip-fire sway` (default `1`) scales
the sway at all times, and `Sway while aiming` (default `0.5`) scales it again while you aim, so
the sights stay humane out of the box. They are world angles, so a magnified optic shows the same
wobble larger. Set either to `0` to remove that sway. Aim over a nearby surface to
brace your weapon and tighten its spread. View Controls also reduces sway while braced. Hold
Mouse 3 while aiming to greatly reduce sway, which spends stamina when the Stamina mutator is
active. Hold `X` and use your usual fire control to blind-fire while standing, crouching, or prone.
A left-handed player has the weapon model mirrored, and the optic camera under it is unmirrored
in the same step, so a scope's own picture stays upright while the model sits on the left.
The first-person muzzle rises near the top of the screen. It is centered horizontally when
upright and moves left or right with your lean, regardless of handedness. **MUZZLE BLOCKED**
appears when nearby cover crosses the shot path.
Release `X` to lower the weapon. Press Reload to clear a malfunction.
Hold Mouse 4 while on foot to freelook without turning your weapon. View Controls also offers
horizon stabilization and an option to hide damage direction and the kill feed. Rebind the held
controls in the **AHEADS** section of **Settings > INPUTS**.

**Casualty view and suppression.** Nerve System offers a first-person downed view and vignette
before its existing death effect. Suppression can apply temporary blast knockdowns and can
reassign heavily suppressed AI squads to defend the nearest reachable friendly capture point.
Both settings are opt-in. **Explosives** adds damaging grenade fragments that are blocked by
solid cover.

**Field map.** Enable Field Map under The Brotherhood. By default, the vanilla map key opens
the field map and hides the stock map during play. Turn that replacement off to retain the stock
map and open the field map with `P`. A squad leader can left-click reachable ground to place a
hold order or right-click to post the support rifleman. The command settings can also open the
custom wheel with the vanilla squad-order binding.

## Layout

`
src\MissionGunner\
  Plugin.cs                         entry point: config binding, Harmony, scene hooks, feature 1
  Patches.cs                        every Harmony patch, each forwarding to its feature
  Mutators.cs                       the AHEADS mutators, their groups, and the voice device list
  HudRunner.cs                      per-frame driver for the overlays
  HudStyle.cs                       shared Ravenfield-style look: game font, outlines, team colours
  Phrases.cs                        the wordings of one radio line: 61 kinds, 617 lines between them
  Speech.cs                         what a chat line sounds like said out loud: figures and abbreviations
  Callsigns.cs                      squad callsigns: NATO letter and platoon number, long and short ("A1")
  Features\
    Vegetation.cs                   feature 1 - terrain settings and the re-apply runner
    Concealment.cs                  feature 2
    BotNav.cs                       feature 3
    RouteVariety.cs                 feature 4
    RagdollStance.cs                feature 5
    Compass.cs                      feature 6
    Lltb\                           feature 7, one partial class split by concern:
      Lltb.cs                         config, state, reset
      Lltb.Spawn.cs                   spawn hold and squad spawn placement
      Lltb.Squad.cs                   forming the squad, rally, leadership, candidates
      Lltb.Roles.cs                   role detection and role loadouts
      Lltb.Radio.cs                   tick, leader orders, chat
      Lltb.Commands.cs                fire team orders: cover me, and the break-contact drill
      Lltb.Threats.cs                 the squad's picture of the enemy, and what is worth reporting
      Lltb.Status.cs                  the squad's reports about itself: casualties, dry weapons, all present
      Lltb.Vehicles.cs                the fire team rides together or walks together
      Lltb.Hud.cs                     deploy status, squad bar, chat box
      Lltb.Voice.cs                   squad voices: voice per bot, spoken where the man is, platoon radio
      Lltb.VoicePcmBuffer.cs          one transmission's audio, filtered and fed to the engine as it arrives
      VoiceClient.cs                  starts the voice server and talks to it
    Tactics.cs                      feature 8 - squad knowledge, flanks, the commander's memory
    Tactics.Combat.cs               feature 8 - cover quality, support firing positions, suppressing fire
    EarPro.cs                       feature 9 - the hear-through filter on the audio listener
    Platoon.cs                      feature 10 - the platoon net and calls for support
    SquadMap.cs                     feature 10 - squad callsigns drawn on the game's map
    Suppression.cs                  feature 11 - near misses and concussion
    Suppression.Fire.cs             feature 11 - projectile traces and bot fire-lane decisions
    Suppression.PostFx.cs           feature 11 - chromatic aberration and saturation, via the game's stack
    Visor.cs                        feature 12 - spotting, fire team markers, contact pings, scope drawing
    SightRules.cs                   one visibility question, asked the same way by visor and bots
    SquadPerception.cs              team sightings and nearby bot look cues
    PerceptionMath.cs               relative directions for callouts, and magnification math
    PlayerView.cs                   the local player's camera, and whether he is spectating
    Milsim.cs                       feature 13 - bounding, walk-not-sprint, corners and spacing
    NerveSystem.cs                  feature 14 - the death blackout, and what the player feels
    Fx.cs                           feature 15 - explosions: flash, fireball, shockwave, smoke
    Inventory.cs                    feature 16 - dropping and picking up kit, and what the dead leave
    Inventory.Backpack.cs           feature 16 - the bag, the dressing, and the carried supplies
    Inventory.Equipment.cs          feature 16 - the five equipment slots and what fits where
    Inventory.Drag.cs               feature 16 - drag, drop previews and the item tooltip
    Inventory.Panel.cs              feature 16 - the in-match inventory screen
    Inventory.Tiles.cs              feature 16 - one drawn item, its footprint and its icon
    Inventory.Layout.cs             feature 16 - where the inventory panels sit on any screen
    Inventory.Icons.cs              feature 16 - category silhouettes for items without art
    InventoryGrid.cs                feature 16 - the 6x6 grid every bag is packed into
    LoadoutKit.cs                   feature 16 - the pre-spawn bag, its budget and its spawn issue
    LoadoutKit.View.cs              feature 16 - the Bags editor under the native loadout
    Magazines.cs                    feature 18 - a spare magazine as an item, per weapon entry
    BotKit.cs                       feature 16 - what a bot carries besides its weapons
    Penetration.cs                  feature 17 - what a round does to the cover it hits
    BotDirector.cs                  the arbiter: one decision per bot, for every movement seam
  MissionGunner.cfg.example         default config template
build.ps1                           builds every .cs under src\MissionGunner and deploys
`

A new feature goes in its own file under `Features\`, with its Harmony hooks added to `Patches.cs`.
`build.ps1` picks up new files on its own.

## How a bot's movement is decided

Everything a bot does with its legs goes through one authority, `BotDirector`. It is not a feature
and it has no mutator - it is the arbiter the features report to.

The reason is that the same four seams used to be patched independently by four different features,
and they arbitrated by luck.

| Seam | Used to be written by |
| --- | --- |
| `AiActorController.Velocity()` | `Milsim` (holds, spacing), `BotNav` (direction smoothing) |
| `AiActorController.IsMoving()` | `Milsim` (held bots) |
| `AiActorController.UpdateSprintFlag()` | `Tactics`, `Milsim` |
| `AiActorController.Crouch()` | `RagdollStance`, `Suppression` |

Three bugs came out of that, all of the same shape - one feature stopped a bot, another feature did
not know, and they disagreed about whether it was moving. Now each feature is a **policy** that
answers a question, and `BotDirector` resolves the answers once per bot per frame, in a fixed order.

1. **Exempt** - scripted traversal uses native movement. Cover moves, player orders, vehicle entry,
   repair trips, smoke deployment and drills keep their movement authority and can use ground
   locomotion smoothing.
2. **Suppressed** - rounds are cracking past. The bot goes to ground. (feature 11)
3. **Bounding** - this element is covering while the other bounds. (feature 13)
4. **Corner** - a bend in the route, checked before it is rounded. (feature 13)
5. **Spacing** - ease off behind a squadmate. Scales the speed, never stops the bot. (feature 13)
6. **Default** - the chosen velocity with ground locomotion smoothing. (feature 3)

The decision is recorded, so `IsMoving()` and `UpdateSprintFlag()` read back the *same* answer
instead of computing their own. A held bot therefore reports not moving, and the walk animation -
which the game drives from `IsMoving()` alone - stops with it. `Crouch()` is the one seam that is
not a movement decision: it asks `BotDirector.WantsCrouch`, which keeps the deliberate native
crouches and suppresses the rest. That is what stops vanilla dropping a bot to a knee every time a
hold takes its path away for a frame.

**To add a behaviour, add a policy, not a patch.** Return what you want from a method, call it from
`BotDirector.Decide` at the priority you need, and let the director apply it. Do not add a second
postfix to any of those four methods. That is exactly how the conflicts above were created.

## Building

`powershell
.\build.ps1
`

Compiles against the game's own assemblies and copies the result to
`BepInEx\plugins\MissionGunner`. Close the game first, or the script will wait for the file lock.

Point it at a different install if needed.

`powershell
.\build.ps1 -GameDir "D:\SteamLibrary\steamapps\common\Ravenfield"
`

The build deploys Pocket TTS's server script and GPU probe into
`BepInEx\plugins\MissionGunner\voice\pocket`. Prepare Pocket TTS once, then use
`.\build.ps1 -Package` to build `dist\MissionGunner-player.zip` with the engine, portable Python,
PyTorch, models and voice presets. Players extract the ZIP into their BepInEx-enabled Ravenfield
install, launch normally and enable `Squad Voices` under `The Brotherhood`.

### Install Pocket TTS

Install `uv` and provide a local checkout of Kyutai's `kyutai/pocket-tts` model repository with
access to the cloning weights for `languages/english_18m_refl_2026-10`. The installer accepts
checked-out files or objects already in the checkout's Git LFS cache. Put the actor recordings
in `voice\build\references` as `voice_<id>.wav` and optional `voice_<id>_stressed.wav`, with IDs
matching `voice\pocket\voices.json`.

```powershell
.\build.ps1 -PocketModelRepo "D:\Models\pocket-tts"
```

The build installs a Python 3.12 environment in `BepInEx\plugins\MissionGunner\voice\pocket`,
copies the weights and tokenizer, and prepares the actor voice states. Subsequent builds refresh
the server script. Pass `-PocketModelRepo` again after changing the recordings or model checkout.

For French and German radio, fetch the `languages/french` and `languages/german` weights and
tokenizers in the same model checkout, then pass `-PocketRadioLanguages French,German` with
`-PocketModelRepo`. You can install either pack individually. The build prepares the language
packs from the same voice manifest, and the game loads them locally. [Pocket TTS model files](https://huggingface.co/kyutai/pocket-tts/tree/main/languages)

## Investigating the game code

dnSpyEx is installed at `..\_tools\dnSpyEx-6.6.0`. Open
`ravenfield_Data\Managed\Assembly-CSharp.dll` in it to read the real code. Reference assemblies are
mirrored in `..\_tools\RavenfieldRefs` and a type-name word list is at
`..\_tools\RavenfieldRefs\wordlist.txt` for dnSpy auto-completion.

The game is Unity 2020.3.49f1, Mono, x64 - so BepInEx 5 (not 6) is correct.

## Notes

- `_harmony.PatchAll()` **must** be called without a `Type` argument. `PatchAll(Type)` only scans that
  type's nested types and silently patches nothing here, which cost a long debugging session. The
  plugin now logs every patched method and errors if the count is zero.
- The re-apply guard (`TerrainApplier._reapplyQueued`) must be cleared when the reapply finishes,
  otherwise only the first scene load of a session is ever processed - which means the main menu, and
  no map ever after it. This was a real bug here. Do not remove `ReapplyHandled()`.
- Targets `netstandard2.0` and builds with the in-box .NET Framework compiler (`csc.exe`), so no
  .NET SDK is required.
- The `src\MissionGunner\MissionGunner.csproj` is the same project expressed for `dotnet build`, if
  you install an SDK later.
- `Options.Apply` is `private`. The patch binds it reflectively, so do not rename it in the patch
  without also updating `apply.ps1`-style hard-coded names.
- The bot navigation feature patches `AiActorController` and subscribes to its `OnPathComplete`
  callback, whose parameter type lives in `AstarPathfindingProject.dll`. Both `build.ps1` and the
  csproj reference that assembly from the game's `Managed` folder.
- Harmony binds patch arguments **by name**, not by type. A `Postfix(..., Path path)` on
  `OnPathComplete(Path p)` compiles fine and then throws at `PatchAll` time, so the patch silently
  never applies. This actually happened here - the `OnPathComplete` patch was dead until the
  parameter was renamed to `p`. Any new patch parameter must copy the original's parameter name
  exactly. Only `__instance`, `__result`, `__state` and `___field` are free-form.
- Route variety rebuilds `vectorPath` in place and replaces `isLinkNode` to match, so the two must
  always stay the same length. `OnPathComplete` can append a cover point or an append-node without a
  matching link entry, so any code walking them must bound-check `isLinkNode`.
- Route variety only touches the list when `ReferenceEquals(bot.vectorPath, path.vectorPath)`. If the
  game's own verify callback rejects a path, `OnPathComplete` returns before assigning, and
  reshaping the stale list would corrupt the path the bot is already following.
- Route variety skips any path containing a ladder. `LadderPathSection.enterWaypoint` stores an index
  into the waypoint list, so inserting points would make ladder traversal jump to the wrong place.
- `Actor.FinishGettingUp` is private and is reached both from the normal get-up and from
  `InstantGetUp` (parachute landing, water, entering a seat). The stance restore therefore reads
  `Actor.stance` at that moment instead of caching it at `FallOver` - the water and seat paths force
  `Stand` before getting up, so nothing is wrongly restored. Water, parachutes and seats are skipped
  explicitly as well.
- The stance feature needs `UnityEngine.AnimationModule.dll` for `Animator.SetBool`, so both
  `build.ps1` and the csproj reference it. Crouch/prone toggles live in the private
  `FpsActorController.crouchInput` / `proneInput` struct fields, so they are written reflectively.
  `PlayerActionInput.useToggle` itself is public.
- The compass HUD is IMGUI, so both `build.ps1` and the csproj also reference
  `UnityEngine.IMGUIModule.dll` and `UnityEngine.TextRenderingModule.dll` (`GUIStyle`, `TextAnchor`
  and `FontStyle` live there). Do not try to use `UnityEngine.Compass` - the game's input module
  already owns that name, which is why the class is `MissionGunner.Compass`.
- Long Live The Brotherhood removes the player from the `actorsToSpawn` list in a prefix on the
  `SpawnActorListDeferred` iterator. The prefix runs when the coroutine object is created, before its
  body starts, so the player never reaches vanilla's early "spawn the non-AI actor" branch.
- The squad is built from the normal `Squad` class. `Squad.members[0]` is treated as the leader in
  several places, so when the player is not the Team Leader the AI leader is moved to index 0 as
  well as installed with `Squad.MakeLeader`.
- `SayAsLeader` de-duplicates on an event key (`"mount:1234"`, `"order:Attack:Harbor"`), not on the
  text. The lines have several wordings now, so keying on the message would let the same command be
  said twice in a row just because the wording differed.
- The platoon net de-duplicates contacts by position, not by squad - five squads looking at the same
  enemy are one report. Do not key that on the squad either - each squad has its own 45 s cooldown
  already, and per-squad keys are what made the net unreadable.
- The platoon is a roster (`Platoon.Members`), not "every friendly squad in range". `InPlatoon` is
  the membership test, and it is what `Tactics.SendSupport` is given, so a squad outside the roster
  can neither talk nor be tasked. Membership is sticky and rebuilt once a second. Do not make it a
  bare distance test again - that put the whole team on one net.
- Squad callsigns are handed out by `Callsigns`, which keeps a squad's name for the life of the
  squad - the letter is its slot within its platoon, the number is the platoon, and four squads make
  a platoon. It is deliberately not `Squad.number`, which is a session-wide counter that never
  resets - after a few matches squad numbers are in the dozens and the letters would be nonsense.
  The phrase templates take the callsign as `{0}` and must not repeat the word "Squad" in front of
  it, because the callsign is now the whole name.
- `PhraseSet.Pick` draws from the variants other than the last three it gave, not just the one it
  gave last: a set that alternates two lines is still one sentence to the ear. It is main-thread
  only (`UnityEngine.Random`), which is where every callout is built.
- Callout de-duplication is keyed by the enemy squad number (or vehicle instance ID), not by the
  reporting bot. That is what collapses six spotted enemies into one report. Do not change the key
  to the actor index without also adding group de-duplication.
- The compass heading reads `ActorController.FacingDirection()`, not the actor transform. The game
  only rotates the actor transform when the body turns to walk, so a standing player looking around
  would otherwise leave the strip frozen. AI controllers expose the same call, so the strip works for
  any tracked actor.
- Squad respawns are handled by an `Actor.SpawnAt` prefix that rewrites the position for actors on
  the fire-team roster. The roster keeps dead members on purpose. `AiActorController.Die` drops a bot
  from its `Squad`, so without the roster there is nothing left to recognise it by when it respawns.
  `RememberRoster` therefore keeps dead entries instead of rebuilding the list from the live squad.
- The roster is cleared in `HoldPlayerSpawn`, not when the death is noticed. `HoldPlayerSpawn` fires
  exactly once per life - the player is removed from that wave's list - so that is the one race-free
  moment to start a new fire team. Clearing it in the death branch of `Tick` could drop reservations
  that a wave had already made in the same frame.
- Do not re-add arbitrary bots to a short squad. `Tick` only calls `FormSquad` with
  `rosterOnly: true`, so a squad that loses people stays short until those same bots respawn.
  Pulling a nearby bot in as a replacement made the squad effectively immortal and read as a dead
  teammate instantly respawning.
- The spawn position itself is cached per life (`SquadSpawnPosition`). Do not go back to calling
  `SpawnPoint.GetSpawnPosition()` per actor - it returns a random child transform of the capture
  point, so every member of the squad lands somewhere else inside the zone. The cache is keyed by
  spawn point plus a generation counter that is bumped when the player dies.
- `PlaceSquadAtSpawn` teleports reserved bots onto the player's spawn transform. It has to - the wave
  spawns its bots at the AI commander's order source, which is usually not the capture point the
  player chose. It only runs when `_placeOnSpawn` is set by the deploy coroutine, so a bot take-over
  (which also calls `Actor.SpawnAt`) does not yank the squad across the map.
- The spawn rally calls `AiActorController.OverrideDefaultMovement` and `Goto(..., true)` on every
  member. The override must always be released - `ReleaseRally` runs on player death and on scene
  load, otherwise a death during the rally would freeze the squad's movement for the rest of the
  match.
- `isDefaultMovementOverridden` is how a bot is taken off its own movement decisions entirely.
  `Goto`, `GotoCheckCachedTargetNode`, `GotoDirect`, `GotoAndEnterVehicle`, `CancelPath`,
  `RecalculatePath` and `LeaveVehicle` all return early while it is set - unless the call passes
  `isMovementOverride: true`, which is why the rally and the drills use `Goto(point, true)`. It stops
  new path requests, not the path the bot is already walking, so a cover move has to be issued
  *before* the override is set. Issued after, the game drops it.
- The fire team drills (`Lltb.Commands.cs`) are the override's second owner, so `EnforceRally` - which
  releases any overridden member of the player's squad it does not recognise - must leave them alone
  (`Lltb.Drilling`). Without that check the rally's safety net releases every drilled bot on the next
  0.2 s tick and a drill dies the moment it starts. The drills also lease the override with an expiry
  instead of trusting their own state machine to finish.
- `AiActorController.FindCoverTowards(direction)` takes the direction fire comes *from*
  (`CoverManager.GetCoverPositionAgainstDirection`), not the direction to shoot in - pass the enemy
  position minus the bot's position.
- A drill starts by refusing to run during the spawn rally, and `BeginRally` ends a drill that is
  already running. The two share the same override, so the rally would otherwise steal every bot the
  drill is holding.
- `Squad.AddMember` is prefixed to enforce the fire-team size. `Squad` constructors call
  `AddMember`, but during the player's solo-squad construction `FpsActorController.playerSquad`
  still points at the previous squad, so the prefix correctly treats it as a different squad.
- Suppression records `Projectile.Travel` up to the resolved collision point, including the
  final step before the projectile is returned to the pool. Explosive rounds use the blast hook.
  `Projectile.Update` continues to feed the squad callout context separately.
- `ActorManager.Explode(ExplosionInfo, bool)` is prefixed, not postfixed, on purpose. The blast's
  damage runs inside `Explode`, and the damage calls `FpsActorController.Deafen`, which ear pro
  shortens. Starting the visual concussion in the prefix means the still that gets burned in is the
  frame the blast landed on, not one after the damage had already changed the screen.
- The suppression vignette is the mod's own IMGUI texture, not `DamageUI.ShowVignette`. The game's
  version restarts a `TimedAction` on every call, so calling it once per near miss would pin the
  action's ratio at 0 and show nothing at all. The texture is 256x256 and stretched to the window,
  so the vignette follows the screen's aspect instead of being a circle.
- The concussion burn-in captures the frame in a coroutine after `WaitForEndOfFrame`, which is the
  only point where a screenshot is of a finished frame. The overlay is suppressed for exactly that
  one frame (`_suppressFrame`) or the still would come back with its own flash painted into it.
- A second blast while a burn-in is showing deepens the one that is there. It does not take a fresh
  still. A fresh one would be a photograph of the burn-in. The still is released when it has faded,
  so the next blast captures again.
- A blast's reach comes from `ExplosionInfo.configuration`, not from `Concussion radius` alone. Every
  explosion used to be measured against the same flat radius, so a smoke canister and a shell
  concussed you from the same distance and a grenade twenty metres away still flashed the screen. The
  reach is now `max(damageRange, balanceRange) * BlastReach`, with the configured radius as a
  ceiling. If you are changing how sensitive the concussion is, change `BlastReach` and
  `FalloffPower`, not the radius - the radius is a safety cap.
- Cover is the game's own rule, copied from `ActorManager.Explode` - a blast blocked both to your feet
  and to your head gives no health damage at all, so it gives no concussion either. It used to take
  a third and still flash the screen, which was the largest single source of concussions that were
  not one.
- A blast with neither the radius nor the damage to have a shock wave does nothing (`MinBlastRange`,
  `MinBlastDamage`). Smoke, flares, popping fuel drums and scripted effects are not blasts.
- A blast no deeper than the one already burning in does not restart it. A burning wreck pops every
  few frames, and each pop used to restart the whole flash, so a wreck kept the screen washed out for
  as long as it burned.
- The burn-in is accumulated motion blur, not a ghost - many heavily overlapping copies of the still,
  offset along one line and scaled about the centre. Few copies read as distinct ghosts, which is
  what "not enough motion blur" looks like. Every copy is scaled up by `1 + 2 * smear / min(width,
  height)` so that even the furthest-offset one still reaches past every edge of the screen. Without
  that, copies smaller than the screen show their edges once they are offset.
- The copies are scaled about the screen centre, not grown in place. Growing a rect by the same
  number of pixels in width and height changes its aspect ratio and stretches the still visibly.
- Concussion audio was tried and removed - a muffled filter plus a noise ring on the audio listener
  replaced the game's deafened mix, and it did not sound like a real blast injury. The game's own
  `Deafen` is left alone now, and this feature is visual only. Do not re-add an audio filter without
  the same objection being answered.
- `BotDirector` applies suppression to actual movement while retaining the nav path. Recent
  travel segments are merged per projectile and kept in a bounded buffer. Bot exposure and crossing
  checks run on short timers, with geometry queried only for nearby hostile traces.
- A round still in flight is tested for exposure, because a supersonic crack only reaches an ear
  along a clear line. A round that has stopped is not: the impact is heard through the cover that
  stopped it. Requiring exposure for terminal impacts was the reason blind fire into a bot's cover
  did nothing - the bot's own cover blocked the test - while a round cracking past in the open
  worked. `FirePressure` therefore skips `Exposed` only for the final segment of a trace, and only
  when the closest approach is that terminal point.
- Suppression has to cost the suppressed bot something, or blind fire is only noise. A bot under
  suppression has its shot cone widened through `Weapon.GetCurrentSpreadMagnitude`, scaled by the
  square of the pressure (`SuppressionResponse.ShakenSpread`). The weapon's own spread is the only
  per-shot error the AI has, so it is the honest lever. The player's spread is never touched.
- The visor's line-of-sight check is its own `SightRules` ray pair, not `ActorManager.CanSeeRayTest`.
  the game's own test was the reason a target behind a wall could be marked, because its answer is
  cached and sampled with jittered endpoints. The visor raycasts both directions along the sight
  line against world geometry and the vehicle hull the viewer sits in, and treats an ambiguous full
  raycast buffer as blocked. Concealment (feature 2) is consulted too, so a man in a bush is not
  marked through the leaves.
- The spotting ray tests run at 10 Hz, not per frame. Only the projection and the drawing are
  per-frame. Projecting an actor is a matrix multiply, a ray test is a physics query, and the answer
  does not change inside a tenth of a second. The `DrawScope` path is the one exception - it runs
  per-frame, because it draws into the scope camera's own render texture and the target moves
  through the glass with weapon sway. It only draws, never tests - the 10 Hz `SightRules` answer
  decides what is on the list.
- `LocalPlayer.GetCurrentCameraIncludeSpectator()` must never be called bare. It ends at
  `FpsActorController.GetActiveCamera`, which does `if (this.tpCamera.enabled)` with no null check.
  During a level transition the controller is still alive while its camera children have already been
  destroyed, so that line throws a `NullReferenceException` - 602 times in one session here. Every
  caller goes through `PlayerView.Current()` instead, which catches it and returns null. This was the
  bug that made the visor look like it switched itself off - the throw was inside `Visor.Refresh`, so
  the markers were never collected, and it aborted the rest of `HudRunner.Update` and `OnGUI` with
  it, taking the compass and the squad overlay down too.
- `HudRunner` runs each overlay step through `Guard`. One feature throwing must not cost the rest of
  the HUD. The first failure of each kind is logged with its stack trace and the others are silent.
- The visor does not check `IngameUI.IsVisible()`. That is the game's own HUD canvas, which is
  switched off while dead, during the victory animation and when the HUD is hidden with `End`. The
  visor is worn, not part of the HUD, so it follows the player instead of the canvas.
- The death blackout (feature 14) has to ignore that canvas for the opposite reason. `IngameUI.ShowUI`
  is `playerUIEnabled && !player.dead && !playingVictoryAnimation`, so the canvas is off for the whole
  of the one moment the blackout exists for. It checks `GameManager.IsPaused()` instead, which keeps it
  off the pause menu without tying it to a canvas that is already hidden.
- The blackout polls `LocalPlayer.actor.dead` rather than patching `Actor.Die`. `Die` is private and
  there is more than one way a player ends up on the death path (`Actor.Damage`, a scripted kill, the
  game over sequence). `dead` is set at the top of `Die`, and `LocalPlayer.actor` is only ever
  replaced when the next controller is created, so the poll sees every death and no respawn as one.
- The explosion FX listens on `ActorManager.OnExplosion`, not on `ActorManager.Explode`. Both
  overloads of `Explode` funnel into the one that invokes that `UnityEvent`, and a patch would have to
  pick one of them - or both - to see every blast. `ActorManager.instance` is rebuilt with each level,
  so the listener is re-attached whenever the instance changes. The event on a destroyed manager is
  gone with it and does not need removing.
- The FX quads are drawn with `Graphics.DrawMesh` against an explicit camera. That is what keeps them
  out of the first-person view-model camera, which renders the same scene from a different transform.
  without the camera argument every quad would be drawn twice, once slightly offset.
- A mesh vertex colour is quantised to bytes and cannot carry a value above 1, so an explosion cannot
  be made to bloom through its vertex colours. Brightness above white is the material's `_TintColor`
  instead, and the per-quad colour only carries hue and alpha. The legacy particle shaders multiply
  their output by two, so the tints here are set to about half of the colour that is wanted.
- `PlayerFpParent.ApplyScreenshake` clamps both of its arguments (magnitude to 50, iterations to 15)
  and each iteration is 0.17 s, so passing a bigger number does not shake harder - it just runs a
  two-and-a-half-second wobble at the maximum. The FX numbers are kept inside that range so the shake
  is as long as it was meant to be.
- The FX textures are generated at level load, not on the first grenade. Two of them are 256x256 with
  four octaves of value noise, a few milliseconds that are invisible during a load and a visible hitch
  in the middle of a firefight.
- One mesh per material is rebuilt each frame and its vertex arrays are reused across frames. Several
  blasts at once with fresh arrays per draw call was megabytes of garbage a second.
- The suppression post-effects borrow the game's own `ingameProfile` and must give it back. The level's
  colour grading is written into that same profile (`PostProcessingManager.ApplyLevelGrading`), so a
  saturation shift that is not restored leaves the world grey until the next level load. The original
  value and its `overrideState` are captured the first time the effect takes the profile over and put
  back whenever suppression returns to nothing.
- `PostProcessVolume.profile` is not a plain getter. It creates and caches a *clone* of `sharedProfile`
  when the game has not assigned one, so merely asking for it can change which profile renders. Read
  the private `m_InternalProfile` field, which is what the renderer's `profileRef` actually uses, and
  fall back to `sharedProfile`.
- `PostProcessProfile.AddSettings` throws `InvalidOperationException("Effect already exists in the
  stack")` rather than returning the existing one. Always `TryGetSettings` first.
- Adding an effect to the profile at run time does work, and for a reason worth knowing - the layer
  builds its render list from every effect type that carries a `[PostProcess]` attribute, filtering on
  the effect's event and not on whether it is active, so a late addition is already in the list. What
  decides at render time is `IsEnabledAndSupported`, which for chromatic aberration is
  `enabled && intensity > 0`. A zero-intensity effect therefore costs nothing, which is why it is left
  in the profile instead of being removed and re-added on every firefight.
- `ParameterOverride<T>`'s implicit conversion returns `value` and ignores `overrideState`, but volume
  blending only copies parameters whose `overrideState` is true. Writing `.value` alone changes nothing
  on screen. Use `.Override(v)`, which sets both.
- `FirstSeenCleanup` runs before the marker lists are cleared, not after. Pruning against a list that
  had just been emptied dropped every marker's timestamp every two seconds, so every bracket blinked
  out and faded back in on a two-second cycle.
- The line-of-sight test falls back to the player's own centre when the camera's ray is blocked. In
  first person the two are the same point, but in third person and in a vehicle the camera sits
  behind the player and the ray is stopped by the player's own body, which left a seated player with
  no markers at all.
- Thermal vision was removed. It was a CPU pass over an asynchronously read-back frame, plus a second
  camera hook for the weapon, and it was the most fragile part of the feature - the weapon camera is
  only registered for HDR (`PostProcessingManager.RegisterFirstPersonViewModelCamera`), so giving it
  an image effect changed how it composited onto the world. Do not re-add it without answering that,
  and without checking `PlayerView.Current()` first.
- Bots clipping through walls was feature 4, not the navigation patches. A bent route was checked
  waypoint by waypoint, but a bot walks the *lines between* waypoints, and two points can both be on
  the navmesh with a wall between them. Every rebuilt leg is now sampled before the route is
  adopted, and a route that fails is dropped entirely in favour of the A* one, which is guaranteed
  clear. The turn-rate limiter had the same bug from the other side - it rounded corners, and the
  rounded diagonal cuts through the corner - so a heading change past `SharpTurn` is now taken
  exactly instead of blended.
- A bot that is on a path and has not moved for two seconds is now unstuck - its path is dropped so
  the AI asks for a fresh one. The cancellation also clears the path cooldown, so the new request is
  not held back. Without this a bot that walked into a wall stood there for the rest of the match.
- Milsim bounding must **never** hold the squad leader. An AI squad does not give its members
  destinations of their own - they path to formation slots around the leader
  (`Squad.GetFollowerPosition`). Holding the leader therefore stops the slots too, the moving element
  walks to its slot and stops there, and the squad stands still for half of every cycle. The leader
  stays in the moving set. The followers are split into the two alternating elements. Do not "fix" a
  straggling element by holding the leader - it stops the whole squad.
- A held bot must report `IsMoving() == false`, or it animates a walk it is not doing. The walk
  animation is driven straight off `IsMoving()`, which is `hasPath && !IsHalted()` and never looks at
  the velocity, so zeroing `Velocity()` alone leaves the bot with a path, playing its walk cycle on
  the spot. That is what "they walk but they do not go anywhere" was. `BotDirector.Holding` is checked
  from a postfix on `AiActorController.IsMoving`. Its only other reader is `ShouldCrouch`, where "not
  moving" is exactly right for an element that has halted to cover.
- The hold decision is stamped with `Time.frameCount` and ignored if it is more than two frames old.
  A bot whose velocity stops being evaluated is not being held by anything, and a stale `true` would
  freeze its animation.
- `Velocity`, `IsMoving`, `UpdateSprintFlag` and `Crouch` must stay single-patch. `BotDirector` is the
  only writer, and the features are policies it calls. Adding a second postfix to any of them is how
  the walking-in-place, frozen-squad and stranded-squad bugs all happened - two features each decided
  the same thing and disagreed. Add a policy and give it a priority instead.
- A feature that wants a switch of its own must own a decision `BotDirector` does not make. Milsim
  movement had one, and it was wrong - it is a set of policies the director resolves in the same pass
  as the navigation smoothing, so two switches controlled one behaviour and either could be ticked
  without the other. It is on the `Bot Navigation` box now, which the navigation work shares.
- Features are grouped into seven picker entries (`Mutators.Toggles`), not one per feature, because the
  picker is a choice of how to play rather than a menu of fourteen switches. Each feature keeps its
  own tick box on the entry's settings button (`MutatorConfiguration.bools`), under a header naming
  it (`MutatorConfiguration.labels`, which the game renders as a full-width row and skips when it
  saves a setup). Ticking the entry switches nothing on by itself. Every box starts on, so ticking
  the entry is still the whole feature set. A merged feature must keep its box id - the game
  deserialises a saved mutator config **by id** (`ConfigurationData.Deserialize`), and an id that
  changed loses its saved value.
- Renaming a mutator renames a saved setup's entry. The game matches a saved mutator by **name**
  (`SerializedMutatorInfo.GetMatchingMutator`), so a setup saved with the old AHEADS mutators
  for Milsim Movement, Compass, or any other pre-merge name logs "Could not deserialize Mutator Info with
  name ..." and drops it. Set the match up again and tick the merged mutator that now carries it.
  The config-file settings were never part of the setup and are untouched.
- The bound cycle is staggered per squad (`Squad.number` spread by the golden ratio). A phase taken
  straight from `Time.time` is the same for every squad in the match, so every squad halted and
  advanced in lockstep - the whole battlefield pulsed, which is what "ridiculously broken" looked
  like.
- A corner is read from the path (`currentWaypoint` / `futureWaypoint`), never from the movement
  direction. Reading the velocity meant every strafe, chase and re-route was a "corner", so bots
  froze for a third of a second in the middle of firefights. The leg also has to have been walked for
  `LegSeconds` so a repath is not mistaken for a bend, and a bot with a target in sight skips the
  pause entirely - in combat its path is re-cut on every strafe.
- Spacing has a floor (`Lerp(0.4, 1, t)`). The first version reached 15% speed at contact distance,
  which turned every squad in the match into a shuffle.
- Sprint gating must leave fleeing and melee-charging bots alone, and must let a follower that has
  fallen behind its leader run to catch up. Vanilla returns `true` for a fleeing bot. Overriding that
  makes it walk away from a fight at 3 m/s.
- The player's own fire team is deliberately not bounded. The player sets the pace, and half of the
  squad stopping while the player walks reads as broken rather than as doctrine.
- The vegetation draw distances and other native mutator fields follow the match setup. Previously
  config-only gameplay settings use their existing BepInEx values as initial defaults. Runtime
  queries read the saved panel value when present. Keep existing mutator names and field IDs so
  older match setups retain their settings.
- Those values are read through `Mutators.Range` / `Mutators.Bool` with the old config defaults as
  fallbacks, so a feature still behaves before the mutators exist (early start-up, no content loaded
  yet). `Mutators.Range` returns the fallback on a missing or malformed field. Never dereference a
  `ConfigEntry` that no longer exists.
- A seat change is a seat entry. `Actor.SwitchSeat` leaves the old seat and enters the new one
  through `Actor.EnterSeat`, which calls `ActorController.StartSeated`. `FpsActorController`'s
  version calls `Squad.PlayerSquadTakeOverSquadVehicle`, which calls `Vehicle.KickOutSquad(false)`.
  Its `allowKickingPlayerSquad` off means "do not take the vehicle off the player's squad", tested as
  "the claiming squad has a player leader" - and an AI-led fire team has none, so every seat change in
  its vehicle made the team bail out ("Everybody out!") and `PlayerOrderEnterVehicle` sent it straight
  back in. The `Vehicle.KickOutSquad` prefix skips the kick when the claiming squad is the player's
  own. Another squad's vehicle and `allowKickingPlayerSquad` on (a trigger emptying the vehicle) are
  left to the game.
- "The squad is stuck" and "the squad is waiting" are the same signal to the game - no leader path for
  3 s. Do not fix a squad that stands still by re-tasking it - re-tasking is what produced the order
  churn, and a new order names a new point, which for a watercraft means a new landing zone. Give the
  squad its route again instead. `Squad.ReissueLastMoveSegment` re-uses the segment it already had, so
  the boat does not walk up and down the shore. `IssueMovement` re-plans the whole route, and for a
  watercraft re-plans the landing zone with it.
- A vehicle is claimed from a spawn point, not from where the squad is. `Squad.FindSquadVehicle`
  asks the *order's source point* for a vehicle. So a squad that loses its claim is handed whatever
  that point has, which is how a squad that beached a boat ends up hunting a ground vehicle inland.
- `Squad.CanReachSpawnPoint` is not about distance - it asks the target's vehicle filter whether the
  squad's vehicle may go there, so a boat fails it for every inland point, shore or no shore.
  `CarryOutOrder` then either exits the vehicle on the spot or takes a Roam order, which is why the
  `CanReachSpawnPoint` postfix is the right place to give a boat the landing zones it can reach
  rather than teaching `CarryOutOrder` about water. Never answer true for a boat and a point with no
  landing zone. `MoveToSpawnPoint`'s boat branch needs one, and without it the squad is stuck.
- `FpsActorController.StartSeated` orders the player's squad into the vehicle through
  `Squad.PlayerOrderEnterVehicle`, which is **not** `Squad.EnterVehicle` and so never reaches the
  seat-count check - the fire team boards a vehicle that cannot hold it. The "stranded" split then
  fires, and dismounting everyone for it emptied the player's own boat. Boarding that comes from the
  player's seat must be handled where the split is decided (the player being aboard means split off
  the extras, not dismount), not only where the commander claims a vehicle.
- Seat entry is the player's. `FpsActorController.UseButtonHeld` calls
  `Actor.EnterSeat(useRayHoverSeat, kickOutOccupant: true, ignoreLock: false)`, and the seat is
  whatever the use ray last hovered on layer 11. `Seat.IsDriverSeat` is simply "I am `seats[0]`", so
  there is no separate driver-seat rule to defeat - the fix for "the game makes me drive" is that an
  occupied seat must not silently refuse the player, which is what `allowPlayerSeatSwap == false`
  does.
- Every dismount funnels through `Squad.ExitVehicle`, and Harmony runs a postfix even when the prefix
  skipped the original. A refused exit leaves `squadVehicle` set - `DropSquadVehicleClaim` is the last
  thing the vanilla method does - so the postfix tests `HasSquadVehicle()` before announcing anything,
  or a blocked exit still says "Everybody out!".

- A defend order's base priority is 0 and an attack order's is 4 (6 when the target is not safe), so
  the commander's old "defend +1 per enemy, up to 3" could never change a decision. A bonus has to be
  read against the base priorities it competes with, not against an abstract scale. The branch is now
  worth 5 to 11 and is logged once so it can be seen working.
- The commander's intel used to be cleared at the end of every three-second pass, so an enemy counted
  only while somebody was looking at it. A sighting now decays over 40 s. Anything the commander is
  meant to act on needs a memory longer than the pass that collected it, or it can only ever react to
  what is visible this instant.
- Force ratios count combat power, not men. Three bots in an APC are one vehicle, worth four riflemen,
  not three riflemen - otherwise the commander happily feeds a squad into armour on arithmetic that
  says it is only slightly outnumbered.
- A squad's dead members are dropped from `squad.aiMembers` by the game, so a casualty cannot be seen
  by reading the member list - it is detected as a name that was there last pass and is gone now. The
  name has to be kept for exactly that purpose.
- `IsTakingFire` is the end condition a break drill needs, not a distance. Bounding a fixed number of
  metres and declaring victory let a squad "break contact" while still inside the enemy's beaten zone.
  The drill now runs until the fire lifts or six bounds are used up.
- A base of fire is recalled by a signal, not a clock - the player reaching the point they named, or
  standing still after actually moving. A timer alone pulls the riflemen off overwatch in the middle of
  the assault the drill exists to support.
- `Milsim.IsCovering` exempted every squad with a player leader, which made the player's own team the
  only squad on the map that walked through a firefight in formation. The player is the exception - they
  are not an `aiMember` and so are never held - not the squad.

- IMGUI draws over every canvas the game has, and a canvas draws over everything the camera draws. The
  death fade therefore has to be camera-drawn - as an IMGUI texture it covered the spawn countdown and
  the loadout screen, which is the one UI a dead player has to read and click. Anything that must sit
  under the game's UI is a quad in the camera's pass at its near plane, not `OnGUI`.
- `Actor.Die` drops all five weapon slots itself, destroying the weapon objects, so a postfix cannot
  read what a bot was carrying. The kit is read in a prefix and the items are spawned in the postfix,
  which also runs after the actor has left its seat - a bot killed in a vehicle does not drop its rifle
  inside the hull.
- `Actor.DropWeapon` destroys the weapon but leaves the destroyed object in `weapons[slot]`. A
  switch in the same frame unholsters it, so a slot being dropped on purpose must be set to null by
  hand.
- The game's own `WeaponPickup` writes spare ammunition into `weapon.configuration.spareAmmo`, which
  is the shared ScriptableObject every copy of that weapon in the match reads from. Only the instance's
  own `ammo`/`spareAmmo` may be set. The configuration is not per weapon.
- A dropped item's model is the game's weapon prefab stripped the way `WeaponPickup` strips it, and it
  is built when the player comes within 80 m rather than when it is dropped - a squad's death can leave
  twenty-five items, and twenty-five weapon prefabs in one frame is a hitch for something not on screen.

- `Actor.EquipNewWeaponEntry` holsters, drops the old slot, spawns the new weapon and unholsters it -
  but it never moves `activeWeaponSlot`. The game's cycling, the HUD's active slot and the weapon in
  the hands are then three different answers, which is what made switching weapons refuse. Any pickup
  that equips into a slot must set `activeWeaponSlot` to it.
- A pickup belongs in the slot its weapon belongs in, not in the slot the player happens to be holding.
  `WeaponSlot.Primary` is 0, `Secondary` 1, `LargeGear` 3, and small gear is 2 or 4. Putting a
  primary into the pistol slot leaves the primary slot empty, and the game skips empty slots when the
  player cycles - so the dropped weapon's slot becomes unreachable.
- `Actor.Position()` is the actor's feet (it is `movementPosition`, or the ragdoll's position once
  dead). A downward ray from just above a dead bot therefore hits the bot itself first, which is how
  dropped weapons used to end up at chest height. Ground rays for dropped kit skip every actor.
- A bullet's `DamageInfo` leaves `balanceDamage` at zero. An explosion sets it from its own
  configuration (hundreds at the point, clamped to 20 through cover). That makes it the gate for camera
  shake - a hit that cost the player their footing moves the camera, and a near miss - which does no
  damage at all - stays a picture effect.
- The death fade restarted because the death poll ran in every phase - the fade finished, the player was
  still dead, and Idle saw a dead player and began again. A poll-driven effect needs to remember the
  state it has already handled, not just the state it sees.

- There is no convention for how a weapon prefab's axes are laid out - some are barrel-along-Z, some are
  rotated by `thirdPersonRotation`. A fixed tilt therefore stands some of them on end. Turn the
  measured *shortest* axis vertical instead - a rotation keeps perpendicular axes perpendicular, so the
  longest one is then horizontal without being asked, and it does not matter which axis the barrel is
  on.
- `AudioManager.AudioSnapshot` is how the game does deafness (`FpsActorController.Deafen`). `Deaf`
  is low-passed and quiet, `Default`/`Enclosed` are normal, and `TransitionToSnapshot` takes a
  time, so a gradual fade is a transition rather than a volume ramp. The mod's radio is not on a mixer
  group, so a snapshot cannot reach it. Its gain has to be faded by hand over the same seconds.
- `FpsActorController.Die` sets the mix to `Default` over 4 s itself, so anything the mod wants to
  do to the sound of dying has to be later than that and win the race - a deafen at
  death + `Silence after death` does, a deafen at the instant of death is immediately undone. Even
  `Silence after death` at 0 has to wait a frame or two for the same reason.
- A noise canceller on a mix, rather than on one source, cannot know which part of the signal is the
  river - there is one waveform and it is all of it. What it can do is measure a *slow* envelope and
  treat anything at that level as background. A river sits still for seconds and is measured. A
  footstep or a voice is above it for a few hundred milliseconds and is not. The gain has to move
  slowly in both directions, though - a canceller that slams shut on every transient clicks and
  pumps audibly, which is worse than the river.
- `RoleSetFor` takes the squad size including the player, so a four-man team is leader plus three and
  a fifth man is the one who tips it into two fire teams. The assault role exists only above that
  line - a single fire team has nothing for an assaulter to do that a rifleman is not already doing.
- A "backstop" on a hold is just a timer with a longer number. The death black is held until the
  player is alive again, and the only way out for a death that will never resolve is asking whether
  the match is over or the player has been put in the spectator view. 45 s looked generous and was
  not - reading the spawn map, picking a loadout and stepping away all take longer, and the screen came
  back on a player who had not spawned.
- "The player is alive" is not "the player has spawned". The game can have the local player's actor
  while it is still on its way into the world, and an effect started on that actor is spent before the
  deployment happens. `Actor.SpawnAt` for the actor whose `controller` is an `FpsActorController` is
  the moment itself.
- `Squad.DropMember` promotes `members[0]` when the leader is dropped, and the mod had moved the AI
  leader to index 0 itself - so "the next man takes over" was really "the first bot in a list the mod
  writes". A squad is the men still standing, and the player is one of them. The election is over all
  of them, and the log says what the odds were. A leader is installed through `Squad.MakeLeader`
  *and* the front of `members`, because the game reads both.
- A squadmate's radio transmission keeps its 3D direction for a squad member. When the player leads,
  the squad and platoon nets use separate stereo channels. Both routes use `bypassListenerEffects`
  when Ear Pro's in-ear radio is active.
- Three wordings of one line is not variety, it is a rotation - a squad that calls the same contact
  four times in a minute says the same sentence every fourth time. What the ear notices is not the
  count but whether a sentence could plausibly be said twice in ten seconds. Every set is now long
  enough that a match does not get round it - 617 lines over 61 kinds, the busiest being contact
  reports (14) and drills (9 to 13). Adding a wording is also the cheapest change in the mod, so
  there is no reason for any line to be short of them.
- A set is not a sentence with a different word in front. Five variants of "Enemy squad of 6, to our
  right, 100 meters!" with five different verbs are five ways of saying one sentence, and the ear
  hears the shape rather than the verb. The shapes differ now: the target leads in most wordings,
  the direction and range lead in some, the alert is a word of its own or left out. Only the
  information is fixed, so a call can still be written down as it is heard.
- The risk in a phrase set is the placeholders. `CloseReport` takes a target, a bearing and a range,
  and a wording with the bearing and range the other way round is a call nobody can act on. Every
  variant in a set has to carry the same `{n}` holes. That is worth checking whenever a set is
  edited, not by reading 617 strings but by diffing the placeholder signature of each one.
- Text that is read and text that is spoken are two different products. The chat box can be scanned at
  leisure and a bearing written `69` is unambiguous on a screen. A voice is heard once, over gunfire,
  and "sixty nine" against "seventy nine" is a call pointing the squad at the wrong hill. So the chat
  line is never altered and the spoken line is derived from it - figures digit by digit, abbreviations
  as words. Anywhere the two differ, the reason is that one of them is being listened to and the other
  is being looked at.
- A lone capital is not a letter to any synthesiser. `A` is the article and comes out as a schwa. An
  abbreviation that has to be spelled out is written as letter *names* - `ay pee see` - not as capitals
  with spaces between them. And "niner" is not in the lexicon either, but the neural G2P reads it the
  way a CMUdict-trained model reads `-iner` - /ˈnaɪnər/, which is what is wanted, so it needs no help.
- The game's own `piercing` path is not penetration - it disables the piercable collider for exactly one
  raycast, finds what is behind it, damages that instead, and then spends the round anyway. A fence
  therefore does not protect the man behind it in vanilla, but it does eat the bullet - which is why
  shooting through a chain-link fence reads as the fence stopping the round.
- A projectile's hit test is `ProjectileRaycast`, one call per round per frame, and it is called with
  twice the frame's step. Turning its answer into "nothing there" is the whole mechanism. `Travel` then
  moves the round its normal step, which is what carries it through. The reach asked for is therefore
  exactly half of a distance already known, which is how the round can be placed precisely past the far
  face instead of at the end of a five-metre jump - and a round that jumps five metres through a wall
  skips the man standing behind it.
- The thickness has to come from the *same collider* the round met, not from the first thing the probe
  ray finds - casting back from beyond a wall passes through whatever else is standing behind it first.
  Matching the collider is also what makes a 4 cm fence panel and a 40 cm bunker distinguishable with
  one raycast.
- Projectiles are pooled, so anything hung on one has to be cleared when it is fired again as well as
  when it is put back - the instance id of the round that crossed a wall is the instance id of the next
  round out of that pool.
- Harmony does accept a `ref` parameter in a postfix for a method's `out` parameter, and the value the
  method wrote is there. That was checked outside the game before being relied on, because a postfix
  that fails to bind fails silently.
