# Party Sight

A BepInEx plugin for TaleSpire: players see only what their party can see. Rooms behind walls are fogged until a
party mini has line of sight into them -- no fog painting, no hide volumes.

TaleSpire already computes each party mini's view (the same depth view that hides minis behind walls) and clears fog
of war from it. Party Sight lays the fog itself, on each player's machine only, over every loaded zone while that
player is not in GM mode. Nothing is sent to other clients.

It is on exactly while the GM has vision limits on for that player (the GM's "enable vision limits" button);
players have no switch. The reveal margins are fixed in code (props 0.5 tile, tiles 0). The config
(`BepInEx/config/org.chibi.partysight.cfg`) holds only performance settings: `FogChecksPerFrame` (1-256) and
`RefreshSeconds` (0.05-1).

Build: `cd src && dotnet build -c Release`, then copy `bin/Release/net472/PartySight.dll` to
`BepInEx/plugins/PartySight/` in the r2modman profile. It builds against the game's own runtime libraries
(`TaleSpire_Data/Managed`), paths in `src/PartySight.csproj`.

## Status

0.8.1: a board's own fog is kept out of its save even when the game saves it after the board change (the last
board's zones stay known until the next change); fog masks are read only after the game's write job finishes.
0.8: the plugin's fog is never saved (Harmony postfix on Zone.CollectDataForSector drops party fog from zones
Party Sight created); leaving lifts only fog it created, never the GM's; hidden pieces are restored only if the
shader-state id still belongs to the same piece, clearing only the bits Party Sight set; the hide pass visits only
zones whose fog changed (plus neighbours), with a full pass every 2 s.
0.7: no player-side switches (toggle, Enabled, FollowVisionLimits gone); margins fixed in code.
0.6: follows the GM's vision limits for this player (FollowVisionLimits, default on).
0.5: margins split: PropRevealMargin 0.5 (props), TileRevealMargin 0 (any tile margin shows a row behind walls).
0.4: RevealMargin (default 1): also show pieces within that many tiles of a seen cell.
0.3: fog checks batched (FogChecksPerFrame, default 32; the game does one a frame), refresh 0.1 s.
0.2: TaleSpire's own fog mesh is placeholder art (flat teal boxes, material `DummyMaterial`), so Party Sight stops
it being built and instead hides every tile and prop whose cells are all still fogged, with the hide-volume
"placeables hidden" bit -- for a player, not drawn, as if outside the mini's vision range. Revealed ground stays
revealed, as the game's fog does. Next: hide again what no party mini can currently see.

Fog of war is saved with the board's zones; since 0.8 fog that exists only because Party Sight made it is dropped
from what gets saved.

## Packaging

`package/` holds the Thunderstore-style `manifest.json` and `icon.png`. A release zip is those two, `README.md`,
`LICENSE` and `PartySight.dll`, named `Chibi-PartySight-<version>.zip` (a player pack build makes it).

## License

MIT, see `LICENSE`.
