# Changelog

## 0.8.3

- Fails safely if a TaleSpire update changes something it uses: it stops once, puts the fog and hidden pieces back
  as far as it can, and says why in the BepInEx log, instead of failing every frame.
- Its hook in the game's board save can no longer stop a save: if it can't keep Party Sight's fog out of a save, that
  save goes ahead as the game made it and Party Sight turns itself off (lifting its fog, so later saves are clean).
- Its faster fog checks hand the game's own fog loop back if anything goes wrong in them (reveals are just slower).
- Each game hook is installed on its own; if the save hook can't be, Party Sight stays off rather than risk its fog
  being saved into the board.

## 0.8.2

- Fog checks still running when you move to another board are cancelled (they kept pointing at the old board).
- An unexpected error in the fog pass is logged once, everything is put back and Party Sight turns itself off,
  instead of failing ten times a second.

## 0.8.1

- A board's own fog is kept out of its save even when the game saves it after the board change.
- Fog is read only after the game has finished writing it.

## 0.8

- Party Sight's fog is never saved with the board.
- Leaving lifts only the fog Party Sight created, never the GM's.
- Hidden pieces are restored only if they are still the same pieces.
- Only the parts of the board whose fog changed are revisited, with a full pass every 2 seconds.

## 0.7

- The GM's vision limits are the only switch; the player-side toggle and settings are gone. Reveal margins are fixed.

## 0.6

- Follows the GM's vision limits for each player.

## 0.5

- Separate reveal margins: props half a tile, tiles none (any tile margin showed a row behind walls).

## 0.4

- Pieces near a seen cell are shown too.

## 0.3

- Fog checks are batched (32 a frame; the game does one) and refreshed every 0.1 seconds.

## 0.2

- TaleSpire's own player fog mesh is placeholder art, so Party Sight hides every tile and prop whose cells are still
  fogged instead, the way pieces outside a mini's vision range are hidden.
