# Cataclismo MP

This repository contains the co-op prototype for Windows Steam build `26567702`. It pairs two Steam clients, loads a new stock Skirmish on both, and compares their terrain. The host runs the simulation and sends the guest stockpile totals, units, player structures, positions, health, removals, and the match outcome. The guest can issue a move for one shared player unit at a time. Standard single placements, drag building, and placement from blueprints use the host's build catalog, placement checks, and shared stockpile.

## Try the Skirmish prototype

1. Install the same plugin binary on both clients and set `EnableSteamLobby = true` in `BepInEx/config/cataclismomp.prototype.cfg`. Restart both games.
2. In the host's main menu, choose **Host Co-op**, then **Invite a Steam friend**. Leave the guest at the main menu to accept. Both clients should show **Peer handshake verified**.
3. On the host, open **Skirmish** and choose **Start New Game** on a stock map. The guest loads the same scenario and difficulty. Wait for **Shared Skirmish ready** and the bowman count in the guest window.
4. On the guest, select shared player units and right-click walkable ground. For construction, rotate and place one available piece on a valid tile. Compare the placement and the cost on both screens. The guest's stock pause border and **Game Paused** banner follow the host.

Use a fresh Skirmish for this test. The expanded build catalog is awaiting a player-run check. For regular single-player, leave the prototype settings off.

With protocol 41 on both PCs, the guest can click **Resync Match** in the co-op HUD. The guest reloads the map and rejoins the host’s live match while the host keeps playing. Wait for **Shared Skirmish ready** before issuing orders again.

## Build and install

### Windows installer

Download `CataclismoMP-Setup.exe` from the [v0.1.2 release](https://github.com/jburton121/CataclismoMP/releases/tag/v0.1.2) and run it with Cataclismo closed. Both players need protocol 41. If the mod is already installed, setup replaces the mod in place and keeps your existing settings and saves.

Setup finds the Steam installation and checks build `26567702`. If Steam detection fails, select the folder containing `Cataclismo.exe`. On a fresh installation, setup enables co-op and downloads BepInEx 6 IL2CPP Windows x64 build 793 if needed. Windows may ask for administrator permission if the game is in a protected folder.

### Build from source

Install [BepInEx 6 for Unity IL2CPP Windows x64](https://docs.bepinex.dev/master/articles/user_guide/installation/unity_il2cpp.html) and launch Cataclismo once to generate `BepInEx/interop`. The project references those local assemblies. Build with a .NET SDK that supports C# 12.

```powershell
dotnet build -c Release
```

Pass `-p:GameDir="D:\SteamLibrary\steamapps\common\Cataclismo"` if your Steam library uses a different path. With Cataclismo closed, copy `bin/Release/net6.0/CataclismoMP.dll` into the game's `BepInEx/plugins` directory. Launch through Steam. Open `BepInEx/LogOutput.log` and look for the `Cataclismo MP` fingerprint.

Run `./installer/Build-Installer.ps1` from PowerShell on Windows to build `bin/installer/CataclismoMP-Setup.exe`. The script uses the same local game references. Pass `-GameDir` for a custom Steam library or `-Dotnet` for a specific SDK executable.

## Local diagnostics

On protocol 39, the guest can click **Share guest logs at match end** in the co-op HUD. This collects new co-op activity and Unity or IL2CPP warnings and errors for the current match. **Stop sharing guest logs** discards the buffer. After victory, defeat, or the host returning to the menu, the host can search `BepInEx/LogOutput.log` for `Co-op guest post-match diagnostics`. Keep both clients connected until the report arrives. A crash or disconnect can prevent delivery.

The buffer keeps up to 24 activity lines and 16 warning or error lines. It collects the first line of new messages after opt-in and omits local log files and stack dumps. A normal match sends one report of at most 16 KiB when it ends.

With protocol 40 on both PCs, choose **Share guest logs after match or crash**. A background worker saves a small checkpoint in the guest's local app data every five seconds when the buffer changes. After a crash, relaunch and accept another invite from the same host. The mod sends the last checkpoint once the Steam connection is established, even if the old match ended. On the host, search `BepInEx/LogOutput.log` for `Co-op guest recovered crash diagnostics`. The checkpoint may miss the last few seconds before a crash. Opting out or ending normally clears the checkpoint. Recovery expires after 24 hours.

In `BepInEx/config/cataclismomp.prototype.cfg`, set `TraceGameplay = true` to record level readiness, player entity IDs, moves, and placement results with resource totals. Set `EnableLocalOrders = true` to enable the development order reader. Both flags default to `false` and take effect on restart.

For a performance retest, set `TracePerformance = true` on both clients and leave `TraceGameplay = false`. During co-op, each client logs frame-time percentiles, living horrors, host game-time advance, and snapshot cadence every five seconds. This flag defaults to `false` and takes effect on restart.

Start a fresh Skirmish and use the log to find an archer's ID and a ground position from an ordinary move. Write `requestNumber entityId x y z` to `BepInEx/config/CataclismoMP.move`, using spaces and decimal points. Use a higher positive request number for each order. The log reports dispatch or rejection. Use a disposable match for this test.

With an ordinary build preview selected on the host, write `requestNumber x y z rotation` to `BepInEx/config/CataclismoMP.build`. Coordinates must be whole voxel positions and rotation must be `right`, `down`, `left`, or `up`. The order builds a plain 1×1×1 Stone Brick using the normal construction checks. Move and build requests have separate sequence numbers.

The [implementation plan](docs/implementation-plan.md) describes the manual test workflow and next check. The [investigation notes](docs/investigation.md) hold the evidence and test history.
