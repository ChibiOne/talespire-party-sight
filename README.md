# Party Sight

A BepInEx plugin for TaleSpire: players see only what their party can see. Rooms behind walls stay hidden until a
party mini has line of sight into them. No fog painting and no hide volumes: the board is revealed as the party
explores it.

## Features

- **Line-of-sight fog for players.** Tiles and props a party mini cannot see stay hidden; a room appears as soon as a
  mini can see into it. Revealed ground stays revealed, as TaleSpire's own fog of war does.
- **The GM is in charge.** It is on for a player exactly while the GM has vision limits on for that player
  (TaleSpire's own per-player vision setting). Players have no switch of their own, and the GM, in GM mode, always
  sees the whole board.
- **Nothing is shared or saved.** Each player's fog is laid on that player's machine only; nothing is sent to other
  players, and the fog is never written into the board's save. The GM's own fog of war is left untouched.
- **Built on the game's own vision.** TaleSpire already works out what each party mini can see (the same view that
  hides minis behind walls); Party Sight uses it rather than guessing.

## Install

With r2modman (or another Thunderstore mod manager): install **PartySight**. BepInExPack for TaleSpire is installed
with it. Start TaleSpire with **Start modded**.

By hand: install BepInExPack for TaleSpire, then put `PartySight.dll` in `BepInEx/plugins/PartySight/`.

Every player who should see line-of-sight fog needs the plugin; a player without it sees the board as usual. The GM
does not need it.

## Use

1. The GM turns on vision limits for the players who should explore under fog.
2. Players move their party minis; what the minis can see is revealed.
3. To show a player everything again, the GM turns vision limits off for them. Changing boards, or a player entering
   GM mode, also lifts the fog Party Sight laid.

## Settings

`BepInEx/config/org.chibi.partysight.cfg` holds two performance settings; the defaults suit most boards.

| Setting | Default | Range | What it does |
|---|---|---|---|
| `FogChecksPerFrame` | 32 | 1-256 | Fog checks sent to the GPU each frame (the game sends one). Higher reveals faster after a mini moves. |
| `RefreshSeconds` | 0.1 | 0.05-1 | How often to look for newly loaded parts of the board and re-hide what the party has not seen. |

## Known limits

- Ground once revealed stays revealed; moving a mini away does not hide it again.
- Reveal margins are fixed: props within half a tile of a seen cell are shown, tiles only when their own cells are seen.

## Building from source

```
cd src
dotnet build -c Release
```

The DLL is `src/bin/Release/net472/PartySight.dll`. It builds against TaleSpire's own libraries and BepInEx from an
r2modman profile, found at Steam's and r2modman's default places. If yours are elsewhere, copy
`src/local.props.example` to `src/local.props` and set the two paths, or pass `-p:TaleSpire=... -p:Profile=...`.

## License

MIT, see `LICENSE`.
