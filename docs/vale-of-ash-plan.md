# Vale of Ash - plan

A modern take on the NES-era console RPG, built for nostalgia. The world,
maps, characters, art and music are all original.

## Where it stands (December 2026)

- Ashholt with its inn and store, and an overworld stretching east and south.
- The Kiln Caves: three floors, chests, and a boss that can't be run from.
- First quest: bring Tobin home past the Kiln-Mother.
- Turn-based battles, three fixed characters, levels, spells, items, coin.
- Saving at the inn, including opened chests and beaten bosses.

## Next, in order

1. **Play the first quest through** and tune encounter rate, boss strength and
   prices. Only map connectivity and simulated boss fights are tested so far.
2. **Menu outside battle:** status, items and healing spells.
3. **Equipment:** weapons and armour, bought in towns and found in chests.
4. **Choose your party:** four characters picked from classes at the start,
   with a title screen for new game and continue.
5. **A second region and town**, reached by canoe.
6. **The ship**, opening coasts, islands and more towns.
7. **More deep dungeons**, with locked doors, keys and traps.
8. **The main quest:** a few relics, each guarded in a different region.
9. **Flight**, then the final dungeon and an ending to the ash story.

## Known gaps

- No healing outside battle except at the inn.
- The eastern overworld is mostly scenery; the ridge is where region two
  should start.
- CI builds the game but neither publishes it nor runs the tests.

## Adding content

- Maps: `Majorsilence.Games.Rpg/assets/levels/*.json`. Entities are `door`,
  `spawnPoint`, `npc`, `chest`, `boss` and `sign`. `RpgLevelTest` checks that
  doors lead somewhere and nothing is walled off.
- Monsters, items, spells and the party: the JSON files in `assets/`.
- Art and music: `tools/generate-rpg-art.py` and
  `tools/generate-rpg-audio.py`.
