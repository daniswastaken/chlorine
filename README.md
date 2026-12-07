# Chlorine

A performance optimization and anti-aliasing mod for **Spaceflight Simulator** (`v1.6.00.16`, Unity Mono / `.NET Framework 4.8`), focused on high-part-count rockets and integrated/low-power GPUs.

## Features

- **Static & Dormant Mesh Batching + Deduplication:** Combines static and dormant animated `BaseMesh` submeshes by shared material/shader property block state and deduplicates stacked identical geometry at the same transform.
- **Box2D Physics & Inertia Preservation:** Culls interior and stacked non-trigger colliders while sampling and restoring exact vanilla `Rigidbody2D.inertia`, disables idle engine heat triggers, and sleeps solo-flight docking port triggers.
- **Stacked RCS Coalescing & True Behaviour Sleep:** Coalesces co-located identical RCS parts into a scaled leader per propellant group and disables inactive `RcsModule`, `DockingPortModule`, `DisableOnNoFlow`, and idle `WheelModule` behaviours.
- **Aerodynamics & Mass Caching:** Deduplicates quantized drag segments, caches `AeroModule.GetExposedSurfaces` across small airflow angle deltas with double-buffered zero-alloc output lists, and incrementally evaluates dynamic tank mass.
- **iGPU Pass Reduction & Anti-Aliasing:** Pulses `TranslucentImageSource` blur at 2 Hz with generation-checked UI updates, caps `WorldParticle` counts, keeps SFS FXAA synchronized with Video Settings, and enables configurable hardware MSAA (`4×` default) on all cameras.
- **Build Grid Broadphase:** Adds AABB broadphase culling and zero-LINQ intersection checks during blueprint assembly.
- **On-Demand Debug HUD:** Disabled by default for clean gameplay; press `F8` to inspect real-time FPS, Unity frame-phase timings (`Fix`, `Box2D`, `Upd`, `Late`, `Rnd`, `Wait`), draw calls, active colliders, active RCS modules, and active AA mode.

## Controls

- **`F8`**: Toggle the live debug & profiler HUD overlay (off by default).
- **`F1` Developer Console**:
  - `chlorine help` — List all commands
  - `chlorine status` — Print FPS, draw calls, colliders, RCS, and AA state
  - `chlorine profile` — Print detailed frame-phase timings
  - `chlorine hud` — Toggle the F8 HUD overlay
  - `chlorine msaa <0|2|4|8>` — Set hardware MSAA sample count live (default `4`)
  - `chlorine toggle fxaa` — Toggle SFS FXAA override live
  - `chlorine toggle <mesh|buildmesh|phys|mass|aero|reentry|parts|rcs|build|burn|flame|ui|gpu|post|fxaa|prof|autolog>` — Toggle individual subsystems
  - `chlorine rebuild` — Force RCS, mesh batch, and collider rebuild

Configuration is stored in `Mods/Chlorine/settings.json` after first launch or setting change.

## Building from Source

Requires the `.NET SDK` (`net48` targeting pack / MSBuild) and a Spaceflight Simulator PC installation (`1.6.00.16`) for managed assembly references (`Assembly-CSharp.dll`, `0Harmony.dll`, Unity modules, `Newtonsoft.Json.dll`).

```powershell
dotnet build Chlorine.csproj -c Release -p:GameDir="C:\Path\To\Spaceflight Simulator Game"
```

If `GameDir` exists, the post-build target automatically copies `Chlorine.dll` into `$(GameDir)\Mods\Chlorine\`.

## License

Licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see [LICENSE](LICENSE) for full terms.
