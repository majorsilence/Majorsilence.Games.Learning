using Majorsilence.Games.Core.Levels;
using Majorsilence.Games.Core.Tilemaps;
using Majorsilence.Games.Rpg;
using Xunit;

namespace Majorsilence.Games.Core.Tests;

/// <summary>Checks the shipped RPG maps hang together: doors lead somewhere and nothing is walled off.</summary>
public class RpgLevelTest
{
    private static readonly Dictionary<string, LevelMap> Levels = Directory
        .GetFiles("assets/rpg-levels", "*.json")
        .ToDictionary(path => "assets/levels/" + Path.GetFileName(path), LevelLoader.Load);

    private static string TypeAt(LevelMap level, int column, int row) => level.Legend[level.Tiles[row][column]];

    [Fact]
    public void EveryRowIsTheSameWidthAndEveryTileHasArt()
    {
        Assert.All(Levels.Values, level =>
        {
            Assert.Single(level.Tiles.Select(row => row.Length).Distinct());
            Assert.All(level.Tiles.SelectMany(row => row).Distinct(),
                symbol => Assert.True(level.TileFrames.ContainsKey(level.Legend[symbol])));
        });
    }

    [Fact]
    public void EveryDoorArrivesAtANamedSpot()
    {
        Assert.All(Levels.Values.SelectMany(l => l.Entities).Where(e => e.Type == "door"), door =>
        {
            var target = Levels[door.Properties["target"]];
            var spawn = door.Properties.GetValueOrDefault("spawn", "");
            Assert.Contains(target.Entities,
                e => e.Type == "spawnPoint" && e.Properties.GetValueOrDefault("name") == spawn);
        });
    }

    /// <summary>With every boss beaten, each door, chest and person can be walked up to from each way in.</summary>
    [Fact]
    public void NothingIsWalledOff()
    {
        foreach (var (name, level) in Levels)
        {
            var people = level.Entities.Where(e => e.Type == "npc").Select(e => (e.Column, e.Row)).ToHashSet();
            var bosses = level.Entities.Where(e => e.Type == "boss").Select(e => (e.Column, e.Row)).ToHashSet();

            foreach (var start in level.Entities.Where(e => e.Type is "spawnPoint" or "playerStart"))
            {
                var reached = Walk(level, (start.Column, start.Row),
                    tile => !people.Contains(tile)
                            && (bosses.Contains(tile) || !level.Solid.Contains(TypeAt(level, tile.Column, tile.Row))));

                foreach (var entity in level.Entities)
                {
                    var (column, row) = (entity.Column, entity.Row);
                    var ok = entity.Type == "door"
                        ? reached.Contains((column, row))
                        // Two tiles for people, who can be spoken to over a counter.
                        : new[] { 0, 1, 2 }.Any(d => reached.Contains((column + d, row)) || reached.Contains((column - d, row))
                                                     || reached.Contains((column, row + d)) || reached.Contains((column, row - d)));
                    Assert.True(ok, $"{name}: {entity.Type} at {column},{row} can't be reached from {start.Column},{start.Row}");
                }
            }
        }
    }

    [Fact]
    public void ChestsAndBossesNameThingsThatExist()
    {
        var items = ItemBook.Load("assets/items.json");
        var monsters = MonsterBook.Load("assets/monsters.json");

        foreach (var level in Levels.Values)
        {
            Assert.All(level.Encounters, key => Assert.True(monsters.Contains(key), key));
            foreach (var entity in level.Entities)
            {
                if (entity.Type == "chest")
                {
                    Assert.Equal("chest", TypeAt(level, entity.Column, entity.Row));
                    if (entity.Properties.TryGetValue("item", out var item)) Assert.True(items.Contains(item), item);
                }

                if (entity.Type == "boss") Assert.True(monsters.Contains(entity.Properties["monsters"]));
            }
        }
    }

    [Theory]
    [InlineData(0, 320, 0, 19)]   // map flush with the screen
    [InlineData(-24, 320, 1, 21)] // scrolled part-way through a tile
    [InlineData(100, 320, 0, 13)] // a gap to the left of the map
    public void OnlyTilesOnScreenAreDrawn(int origin, int viewport, int first, int last)
    {
        Assert.Equal((first, last), FlatTilemap.VisibleRange(origin, viewport, 16, 100));
    }

    /// <summary>A party that has done some fighting and packed salves should usually win; a fresh one should not.</summary>
    [Theory]
    [InlineData(5, 3, 0.75, 1.0)]
    [InlineData(1, 0, 0.0, 0.1)]
    public void TheKilnMotherRewardsPreparation(int level, int salves, double atLeast, double atMost)
    {
        const int fights = 200;
        var wins = 0;
        for (var seed = 0; seed < fights; seed++) wins += WinsAgainstTheBoss(level, salves, seed) ? 1 : 0;

        Assert.InRange(wins / (double)fights, atLeast, atMost);
    }

    /// <summary>Plays the obvious way: burn, mend whoever is below half, otherwise hit it.</summary>
    private static bool WinsAgainstTheBoss(int level, int salves, int seed)
    {
        var spells = SpellBook.Load("assets/spells.json");
        var party = Party.Load("assets/party.json", spells);
        party.AwardExperience(Party.ExperienceForLevel(level));
        party.Bag.Add("salve", salves);
        var boss = MonsterBook.Load("assets/monsters.json")["kiln-mother"].Spawn();
        var battle = new Battle(party, new[] { boss }, spells, ItemBook.Load("assets/items.json"),
            new Random(seed), canRun: false);

        for (var press = 0; press < 2000 && battle.Phase != BattlePhase.Over; press++)
        {
            if (battle.Phase == BattlePhase.Command) Choose(battle);
            else if (battle.Phase == BattlePhase.Spell)
            {
                // Each caster's first spell is the cheap single-target one.
                battle.Confirm();
                if (battle.Phase == BattlePhase.AllyTarget) AimAtWeakest(battle);
            }
            else if (battle.Phase == BattlePhase.Item)
            {
                battle.Confirm();
                if (battle.Phase == BattlePhase.AllyTarget) AimAtWeakest(battle);
            }

            battle.Confirm();
        }

        return battle.Outcome == BattleOutcome.Victory;
    }

    private static void Choose(Battle battle)
    {
        var who = battle.Planning!;
        var hurt = battle.Party.Any(m => m.IsAlive && m.Health * 2 < m.MaxHealth);
        var mender = who.Spells.Contains("mend");

        var want = who.CanCast && who.Mana >= 3 && (!mender || hurt) ? BattleCommand.Magic
            : hurt && battle.Bag.Has("salve") ? BattleCommand.Item
            : BattleCommand.Fight;

        while (battle.Command != want) battle.MoveCursor(1);
    }

    private static void AimAtWeakest(Battle battle)
    {
        var weakest = battle.Party.Where(m => m.IsAlive).MinBy(m => m.Health / (double)m.MaxHealth);
        for (var i = 0; i < battle.Party.Count && !ReferenceEquals(battle.Party[battle.AllyIndex], weakest); i++)
            battle.MoveCursor(1);
    }

    private static HashSet<(int Column, int Row)> Walk(LevelMap level, (int Column, int Row) start,
        Func<(int Column, int Row), bool> open)
    {
        var seen = new HashSet<(int Column, int Row)> { start };
        var next = new Queue<(int Column, int Row)>(seen);
        while (next.TryDequeue(out var at))
        {
            foreach (var step in new[] { (at.Column + 1, at.Row), (at.Column - 1, at.Row), (at.Column, at.Row + 1), (at.Column, at.Row - 1) })
            {
                var (column, row) = step;
                if (row < 0 || row >= level.Tiles.Length || column < 0 || column >= level.Tiles[0].Length) continue;
                if (open(step) && seen.Add(step)) next.Enqueue(step);
            }
        }

        return seen;
    }
}
