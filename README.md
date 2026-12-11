# ULTRAKILL RE Assist

Two BepInEx 5 plugins for ULTRAKILL's Unity Mono build. They are a practical way to see how
the game exposes enemies, cameras and parries.

- **UltrakillESP** draws boxes, names, health and distance on visible enemies, plus a weakpoint dot.
- **UltrakillAutoParry** calls the game's own parry methods when a target is ready and in range.

No game files are included. MIT licensed.

## What they do

ESP:
- Cyan boxes for normal enemies, yellow for bosses.
- Boxes follow `Collider.bounds`, so small enemies and bosses get different sizes.
- Name, current health and distance from the camera.
- Optional weakpoint dot.
- `Insert` toggles it.

Auto-Parry:
- Projectiles: reads `Punch.ppz` / `ProjectileParryZone.projs`, with a throttled fallback scan.
- Melee: watches `Enemy.parryable` and `partiallyParryable`, or `SpiderBody.parryable`.
- Uses the same readiness checks as `Punch.Update`: `ready`, `!shopping`, `fistCooldown <= 0`, `punchStamina >= 1`, `FistControl.activated`.
- `F2` toggles it.

Both plugins call `DontDestroyOnLoad` so they survive level changes.

## Install

1. Install BepInEx 5.4.23 or newer, Windows x64, into the folder with `ULTRAKILL.exe`.
2. Start the game once to generate `BepInEx\config\BepInEx.cfg`.
3. In that file set `[Chainloader] HideManagerGameObject = true`. If it stays `false`, the BepInEx manager object is destroyed on level load and the plugins stop updating.
4. Copy the two plugin assemblies into `BepInEx\plugins\`.
5. Restart the game.

## Config

Keys are configurable in `BepInEx\config\`. Defaults are `Insert` and `F2`.

`ShowDebugHud` is off by default. Turn it on to see camera sizes, zone counts, parry state and the last reason a parry was skipped.

ESP options: colours, box thickness, weakpoint dot.
Auto-Parry options: projectile reach (5 m), melee reach (4.25 m), trigger interval (0.2 s).

## Build

Use the .NET 8 SDK. Target is .NET Framework 4.7.2 because `Assembly-CSharp.dll` depends on
`pcon.core.dll`, which needs 4.7.1. A `net462` target makes MSBuild drop the game reference.

```powershell
dotnet build -c Release -p:ULTRAKILL_DIR="C:\Games\ULTRAKILL"
```

Point `ULTRAKILL_DIR` at the folder with `ULTRAKILL.exe`, `BepInEx\` and `ULTRAKILL_Data\`.
You can also copy `Directory.Build.props.example` to `Directory.Build.props` and set it there.

Output goes to `dist\`. Copy the plugin assemblies from there into your game's plugins folder.

## Reverse engineering notes

Observed in `Assembly-CSharp.dll` with static inspection. Tokens are build-specific.

- The world camera can render to a downscaled RenderTexture, so `WorldToScreenPoint` returns pixels in `cam.pixelWidth x cam.pixelHeight`, not `Screen.width x Screen.height`. That put boxes in the bottom-left corner. Use `WorldToViewportPoint`, scale by `Screen.width/height`, flip Y for IMGUI, then apply `GUI.matrix.inverse`.
- `CameraController.cam` is the world camera. `hudCamera` is a separate overlay camera.
- `ProjectileParryZone.projs` is a private list filled by trigger events, and `OnTriggerEnter` only accepts layer 14. `Punch.ppz` is private and lazy, resolved from the parent of the punch transform.
- `TryParryProjectile(Transform, bool)` never reads the bool. It swaps the transform for `ParryHelper.target` when present, then looks for a `Projectile`.
- `Enemy.parryable`, `partiallyParryable` and `parryFramesLeft` live on `Enemy`. `Zombie`, `Machine` and `Statue` inherit them. `SpiderBody` does not, so it needs its own check.
- `Punch.Update` gates `PunchStart()` on a literal `punchStamina >= 1`, not `cooldownCost`. `WeaponCharges.Charge` moves stamina toward 2 at 1.25 per second.
- `Punch.ActiveFrame` uses a 4 m constant for its main casts. The default melee reach here is 4.25 m.

Use mods only where the game's terms allow it.
