# Party Sight

A BepInEx plugin for TaleSpire: players see only what their party can see. Rooms behind walls are fogged until a
party mini has line of sight into them -- no fog painting, no hide volumes.

TaleSpire already computes each party mini's view (the same depth view that hides minis behind walls) and clears fog
of war from it. Party Sight lays the fog itself, on each player's machine only, over every loaded zone while that
player is not in GM mode. Nothing is sent to other clients.

Toggle: Ctrl+Alt+F (config: `BepInEx/config/org.chibi.partysight.cfg`).

Build: `cd src && dotnet build -c Release`, then copy `bin/Release/net472/PartySight.dll` to
`BepInEx/plugins/PartySight/` in the r2modman profile. It builds against the game's own runtime libraries
(`TaleSpire_Data/Managed`), paths in `src/PartySight.csproj`.

## Status

0.1 is the experiment: fill and let the game reveal; revealed ground stays revealed. Next: re-fog what no party
mini can currently see.

**Test on a scratch board.** Fog of war is saved with the board's zones, and the game's own reveals mark a zone's
fog as changed. On a machine that saves the board (the GM's), fog laid by the plugin could be saved into it.
