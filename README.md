# Pixel Perfect Placement (BTD6 mod)

<img src="Icon.png" alt="Pixel Perfect Placement icon" width="128" align="right">

Hold **Left Shift** while placing a tower. The ghost jumps to the tightest legal spot near your cursor:
flush against the track, another monkey, water or a blocked area. Spots where the tower touches two things
at once (track corners, the pocket between the track and a monkey, the gap between two monkeys) win when
they are close. Scroll while holding Shift to switch between nearby spots; see-through ghosts show the others.
Click to place. Let go of Shift to place freely again.

Also works with water monkeys (they snap into the water, even with the cursor on land), with Silas and Arctic Wind
zones that let monkeys stand on water, and in co-op.

## Installing

Requires [MelonLoader](https://github.com/LavaGang/MelonLoader) and
[BloonsTD6 Mod Helper](https://github.com/gurrenm3/BTD-Mod-Helper).

- In game: open Mod Helper's **Mod Browser**, search for *Pixel Perfect Placement* and download it.
- Or by hand: download `PixelPerfectPlacement.dll` from the latest [release](../../releases/latest) and put it in
  the game's `Mods` folder.

For best results, turn off Nudge Mode in the game's settings.

## Settings (Mod Helper > Mods > Pixel Perfect Placement)

| Setting | Default | What it does |
|---|---|---|
| Snap Key | Left Shift | Hold to snap |
| Always Snap | off | Snap all the time; the key then turns snapping off |
| Snap Range | 25 | How far the tower may jump from the cursor (game units) |
| Corner Magnet | 1.25 | How strongly two-contact spots win, in tower radii. 0 = no preference |
| Show Ghost Previews | on | See-through ghosts at the other snap spots |
| Ghost Preview Count | 4 | How many other spots to preview |
| Ghost Preview Opacity | 0.35 | How visible the preview ghosts are |
| Debug Logging | off | Logs each snap to `MelonLoader/Latest.log` |

## How it works

- `SnapSolver.cs`: for each nearby obstacle it builds the curve of positions where the tower exactly touches it,
  takes the closest point on each curve and the crossings of two curves, then tightens every spot with the
  game's own placement check (binary search to about 0.0001 units). Corners get an extra zig-zag pass so they
  touch both sides even if the game's footprint sizes differ from what the mod assumes.
- Areas follow the game's own rule (`Map.CanPlace`): the area under the tower's center is the first area in the
  map's list that contains it, and the tower must be allowed on it (`TowerModel.IsPlaceableInAreaType`, so shallow
  water works for everyone). Other areas only count if they sit 0 to 5 units higher, and are checked against a
  circle of 0.75x the tower's radius. If that circle hangs over the edge of the area under the tower, another area
  within 5 units up or down that contains the center has to allow the tower and hold the whole circle; that's why a
  Buccaneer's footprint must stay fully on the water, and why water monkeys snap into the water when the cursor is
  on land. If the mod's model of this ever rules out every spot, it falls back to asking the game directly.
- Placement zones: Silas, Arctic Wind Ice Monkeys and anything else with the game's `FreezeNearbyWater` behavior
  let land monkeys stand on water while the monkey's center is inside the zone (`CreateNearbyWater` does the same
  for water monkeys on land). Inside a zone the shore stops counting as an obstacle, and the zone's edge becomes
  one wherever water lies just outside it, so you can snap to the edge of the ice or tuck into a pocket between
  the edge and another monkey.
- `Snapper.cs` + `Patches.cs`: hooks the game's `InputManager.Update`. The snapped position is handed to
  `UnityToSimulation.QueryPlacementPosition` (ghost position + valid/invalid), and written to
  `entityPositionWorld` / `lastValidPosition`, which `InputManager.TryPlace` places at. The mouse is never moved.
  When snapping stops, the game's ghost is handed back to the cursor (otherwise Nudge Mode would carry on from the
  snap spot).
- `Ghosts.cs`: bakes every piece of the placement ghost (the model plus any effects the game loads with it) into a
  static see-through copy and shows it at the other spots, rebuilding it when another piece finishes loading.

## Building

Needs the .NET SDK. `dotnet build -c Release` compiles the mod and copies `PixelPerfectPlacement.dll` into the
game's `Mods` folder. If BTD6 isn't in the default Steam folder, create a `Local.props` file next to the project
(git ignores it) with your path:

```xml
<Project>
    <PropertyGroup>
        <BloonsTD6>D:\Games\Steam\steamapps\common\BloonsTD6</BloonsTD6>
    </PropertyGroup>
</Project>
```

## Tests

`Tests/SolverTests` checks the snapping math offline, against an independent copy of the game's placement rule
(tracks, towers, layered areas, water, zones). Run it with `dotnet run -c Release` in that folder.

## License

MIT, see [LICENSE](LICENSE).
