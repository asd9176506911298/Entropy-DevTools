# Entropy DevTools (BepInEx 5 plugin
- https://github.com/BepInEx/BepInEx/releases/latest
- BepInEx_win_x64_5.x.xx.x.zip
- Forces `GameManager.debugBuild = true` and turns `Cheats.cheatsOn` on at startup (both configurable).
- Free camera keyboard controls, faster flight, Shift boost, mouse look.
- Collider overlay (F9).
# Cheat Engine Table (.ct)
- https://github.com/asd9176506911298/Cheat-Engine-CT/tree/main/Entropy
## Build

1. Install the .NET SDK (6 or newer) or Visual Studio.
2. Open `EntropyDevTools.csproj` and set `GameDir` to your Entropy folder.
3. `dotnet build -c Release`
   The DLL is copied to `<GameDir>\BepInEx\plugins` automatically if that folder exists.
   Otherwise copy `bin\Release\net472\EntropyDevTools.dll` there by hand.

If the build stops with `CS0012: The type ... is defined in an assembly that is not referenced`,
add the named DLL from `Entropy_Data\Managed` as another `<Reference>`.

## Controls

| Key | Action |
|---|---|
| `1` | Toggle free camera (built-in cheat key, needs cheats on) |
| W A S D | Move |
| Q / E | Down / Up |
| Arrow keys | Rotate |
| Right mouse + move | Mouse look |
| Z / C | Roll |
| **Shift** (hold) | Speed boost (default x10) |
| `[` / `]` | Decrease / increase speed |
| F (hold) | Snap to the main camera |
| R | Reset rotation |
| **F9** | Toggle collider overlay |
| **PageUp / PageDown** | Collider radius +5 / -5 (in game) |
| **F10** | Toggle surface probes (red = too steep to walk, finds invisible walls) |

Collider colors: green = solid, orange = trigger, cyan = mesh / bounding box, magenta = character controller.

## Config

`BepInEx\config\local.entropy.devtools.cfg` is created on first run. Options include
base / max speed, boost amount, mouse sensitivity, collider radius, toggle key, and whether the
world is soft-paused while the free camera is on.

## Troubleshooting

On startup `BepInEx\LogOutput.log` should contain these lines from `Entropy DevTools`:

```
Entropy DevTools loaded. Collider overlay key: F9
Harmony patch on GameManager.Update applied
Overlay object created
Driver running via: harmony
```

The plugin does not rely on its own GameObject surviving: logic is driven from a Harmony postfix on
`GameManager.Update`, and the OnGUI overlay lives on a separate hidden object that is re-created if destroyed.
If `Driver running via: overlay` appears instead of `harmony`, the Harmony patch did not apply (see the error above it).

## Reading the overlay

- Box, sphere, capsule and character-controller outlines are the real collider parameters (center, size, radius x object scale).
- **Cyan = MeshCollider.** Unless the mesh is readable and small, only its world-space bounding box is drawn. That box is bigger than the real shape and is NOT the real wall.
- Some obstacles are not colliders at all: the game has slope/climb prevention (`useClimbPrevention`, "illegal climb, attempting revert") and the player's CharacterController has a slope limit. Turn on the probes (F10): red ticks are surfaces steeper than the slope limit.
