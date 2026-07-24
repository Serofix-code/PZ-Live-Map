# PZ Live Map

PZ Live Map is a Windows desktop companion for 64-bit Project Zomboid Build
41. It displays the local player on the interactive map at
map.projectzomboid.com and can keep the view centered while the player moves.

## Native live attachment

The viewer now starts `PZLiveMap.Loader.exe` automatically after it detects
`ProjectZomboid64.exe`. The loader uses HotSpot's dynamic-attach entry point to
load `PZLiveMap.NativeAgent.dll` into the game's JVM. The agent calls
`IsoPlayer.getInstance()` and the normal X/Y/Z getters every 200 ms, then
atomically writes:

`C:\Users\<you>\Zomboid\Lua\PZLiveMap_Player.json`

The JSON contract is unchanged:

```json
{"x":6347.685,"y":12115.796,"z":0,"timestamp":1784912334576}
```

Only the local player object is queried. There are no fixed memory addresses,
no other-player enumeration, and no terrain or fog-of-war changes.

## Run

1. Start 64-bit Project Zomboid and load a save.
2. Run `build\PZLiveMap.exe`.
3. Wait for the footer to show **Native attachment active**.

The red-and-white dot is the live position. Leave **Follow player** enabled to
keep the map centered, or turn it off to pan and zoom freely.

To teleport, right-click a destination on the map and select **Teleport
here**. The destination uses the player's current floor. Teleport is intended
for single-player games or servers where you have permission to use
administrative movement; a remote multiplayer server may reject or correct the
position.

When the player is seated in a vehicle, teleport moves the vehicle's Bullet
physics transform and the seated player together while preserving the vehicle's
rotation.

The same right-click menu has **Add persistent marker…**. Give the marker a
name such as `Car`, `Safehouse`, or `Generator`. Markers are restored whenever
the viewer starts and remain until you click the **×** on the marker. They are
stored in:

`C:\Users\<you>\AppData\Local\PZLiveMap\markers.json`

Select **Set waypoint** from the right-click menu to create one active
navigation target. The map displays a blue waypoint pin, a live route line from
the player toward the destination, remaining distance in tiles, and an
eight-direction compass heading. With **Follow player** enabled, this behaves
like a GTA-style minimap guide while walking or driving. Use the **×** on the
waypoint pin or guidance bar to clear it. The active waypoint survives restarts
in:

`C:\Users\<you>\AppData\Local\PZLiveMap\waypoint.json`

Guidance is direct-line navigation rather than turn-by-turn road routing.

The old **PZ Live Map Bridge** mod is no longer required. It remains in
`bridge-mod` as a fallback, but normally should be disabled so that only the
native agent writes the coordinate file.

Version 1.2 removes forced disk write-through from the 200 ms coordinate path.
Updates remain atomic, but they use the normal Windows file cache so the game
thread is not stalled by five physical storage flushes per second.

Version 1.3 also serializes coordinate reads and ignores older timestamps.
This prevents overlapping asynchronous map updates from applying stale player
positions after newer ones, while the viewer now checks for fresh samples every
100 ms.

Version 1.4 synchronizes follow-mode panning with marker placement. The old
animated viewport spring visibly trailed behind a correctly updated marker,
especially while driving; follow mode now applies both changes in the same
frame. Vehicle-aware teleport was also added.

Version 1.5 adds persistent waypoint guidance with a live route line,
distance, bearing, and clear controls.

## Build

Requirements:

- .NET 8 SDK
- Visual Studio 2022 Build Tools or Community with **Desktop development with
  C++**
- Windows 10 or Windows 11 SDK
- Microsoft Edge WebView2 Runtime to run the viewer

Close a running copy of PZ Live Map before rebuilding, then double-click:

`Build Release.cmd`

The script compiles the x64 native agent and loader, restores the WPF project,
and publishes the complete package into `build`.

You can also open `PZLiveMap.sln` in Visual Studio. The solution contains:

- `PZLiveMap` — .NET 8 WPF viewer
- `PZLiveMap.Agent` — x64 JNI native coordinate agent
- `PZLiveMap.Loader` — x64 HotSpot attachment loader

## Standalone loader

The viewer invokes the loader automatically. For diagnostics it can also be
run directly:

```powershell
.\build\PZLiveMap.Loader.exe `
  --pid <ProjectZomboid64 PID> `
  --agent .\build\PZLiveMap.NativeAgent.dll `
  --output "$env:USERPROFILE\Zomboid\Lua\PZLiveMap_Player.json"
```

If `--pid` is omitted, the loader waits until `ProjectZomboid64.exe` starts.
The loader and game must run as the same Windows user and at the same privilege
level.

Third-party source and license information is in
`native\THIRD-PARTY-NOTICES.md`.

Author: serofix
