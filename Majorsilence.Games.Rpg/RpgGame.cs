using Majorsilence.Games.Core;
using Majorsilence.Games.Core.Audio;
using Majorsilence.Games.Core.GameObjects;
using Majorsilence.Games.Core.Input;
using Majorsilence.Games.Core.Levels;
using Majorsilence.Games.Core.Physics;
using Majorsilence.Games.Core.Rendering;
using Majorsilence.Games.Core.Textures;
using Majorsilence.Games.Core.Tilemaps;

namespace Majorsilence.Games.Rpg;

/// <summary>
/// The exploration half of the game: whichever map is loaded, the hero walking
/// around it, the townsfolk standing on it, and the doorways between maps.
///
/// Maps are ordinary engine levels (LevelLoader JSON) declaring
/// perspective "topdown", rendered through FlatTilemap - the same orthogonal
/// renderer the side-scrolling rooms use. What differs is the body attached to
/// the walker: TopDownBody, which walks in both axes with no gravity.
///
/// A map is rebuilt from scratch on every transition rather than mutated, so
/// there's no partly-torn-down state to reason about - the same approach the
/// Titanic game takes with its rooms.
/// </summary>
public class RpgGame : IDisposable
{
    private const int TileSize = 16;
    private const float WalkSpeed = 64f;
    private const float DoorCooldownSeconds = 0.4f;

    private const string BattleMusicPath = "assets/audio/rpg/battle.wav";

    /// <summary>Where a defeat puts you back: the town square you started from.</summary>
    private const string DefeatMap = "assets/levels/ashholt.json";
    private const string DefeatSpawn = "";

    /// <summary>
    /// How many tiles ahead a "talk" reaches. Two, not one, so the hero can lean
    /// over a shop counter to the keeper behind it - but the second tile only
    /// counts when the first is solid, so this never becomes shouting across an
    /// empty room.
    /// </summary>
    private const int TalkReachTiles = 2;

    private readonly Renderer _renderer;
    private readonly string _fontPath;
    private readonly Dictionary<string, SpriteSheet> _sheets = new();

    private FlatTilemap _tilemap = null!;
    private LevelMap _level = null!;
    private string[,] _tileTypes = new string[0, 0];
    private readonly List<Door> _doors = new();
    private readonly List<Folk> _folk = new();
    private readonly Dictionary<string, (int Column, int Row)> _spawns = new();
    private readonly HashSet<(int Column, int Row)> _occupied = new();
    private readonly Sound? _confirmSound;
    private readonly Sound? _cancelSound;
    private readonly Sound? _doorSound;
    private readonly Sound? _victorySound;
    private readonly MonsterBook _monsterBook;
    private readonly SpellBook _spellBook;
    private readonly ItemBook _itemBook;
    private readonly Random _random;
    private float _doorCooldown;
    private Folk? _talkingTo;

    /// <summary>What to do once the dialogue window is read through - open a counter, start a boss fight. Cancel drops it.</summary>
    private Action? _afterDialogue;

    /// <summary>Things that stay done across maps and saves: chests emptied, bosses beaten.</summary>
    private readonly HashSet<string> _flags = new();

    private readonly List<Chest> _chests = new();
    private readonly List<Boss> _bosses = new();
    private readonly Dictionary<(int Column, int Row), string> _signs = new();

    /// <summary>The boss being fought right now, or null for an ordinary fight.</summary>
    private Boss? _fighting;

    /// <summary>What this map can throw at you, and how often - both from the level file.</summary>
    private List<string> _encounterTable = new();
    private float _encounterRate;
    private string _mapMusic = "";

    /// <summary>
    /// The tile the last encounter check ran on. Encounters are rolled per tile
    /// entered rather than per frame, so standing still is safe and walking is
    /// what carries the risk.
    /// </summary>
    private (int Column, int Row) _lastEncounterTile = (-1, -1);
    private bool _victoryPlayed;

    public RpgGame(Renderer renderer, string fontPath, AudioDevice? audio = null, int? seed = null)
    {
        _renderer = renderer;
        _fontPath = fontPath;
        // Seeded on request so a scripted run fights a reproducible battle;
        // otherwise every run rolls its own.
        _random = seed is { } value ? new Random(value) : new Random();
        Camera = new Camera { Axis = ScrollAxis.Free };
        Dialogue = new DialogueBox(renderer, fontPath);
        Hero = new Walker(GetSheet("assets/artwork/rpg/hero.png")) { Speed = WalkSpeed, ZIndex = 1 };
        Music = new MusicDirector(audio);

        _monsterBook = MonsterBook.Load("assets/monsters.json");
        BattleScreen = new BattleScreen(renderer, fontPath,
            new SpriteSheet(Texture.CreateImageTexture(renderer, "assets/artwork/rpg/monsters.png"), 32, 32));
        ShopScreen = new ShopScreen(renderer, fontPath);

        _spellBook = SpellBook.Load("assets/spells.json");
        _itemBook = ItemBook.Load("assets/items.json");
        Roster = Rpg.Party.Load("assets/party.json", _spellBook);

        // Sound is optional the same way it is in the Titanic game: no audio
        // device (a test run, a machine with no card) means a silent game, not a
        // crashed one.
        if (audio is not null)
        {
            _confirmSound = new Sound(audio, "assets/audio/rpg/confirm.wav") { Volume = 0.5f };
            _cancelSound = new Sound(audio, "assets/audio/rpg/cancel.wav") { Volume = 0.5f };
            _doorSound = new Sound(audio, "assets/audio/rpg/door.wav") { Volume = 0.6f };
            _victorySound = new Sound(audio, "assets/audio/rpg/victory.wav") { Volume = 0.6f };
        }
    }

    public MusicDirector Music { get; }

    /// <summary>
    /// Who you travel with. The Walker on the map draws the leader; the rest are
    /// with them, and everyone turns up in a fight - battle cares about numbers
    /// and the map cares about pixels, so the two are kept apart.
    /// </summary>
    public Party Roster { get; }

    public BattleScreen BattleScreen { get; }

    public ShopScreen ShopScreen { get; }

    /// <summary>The counter being stood at, or null when free to walk. Non-null suspends walking, like a battle does.</summary>
    public Shop? Shop => ShopScreen.Shop;

    /// <summary>The fight in progress, or null when out on the map. Non-null means walking is suspended.</summary>
    public Battle? Battle => BattleScreen.Battle;

    /// <summary>Raised just after the game writes itself to disk - what a scripted run listens to in order to prove a save happened.</summary>
    public event Action? Saved;

    /// <summary>Banked experience, shared by the whole party.</summary>
    public int Experience => Roster.Experience;

    public Camera Camera { get; }
    public DialogueBox Dialogue { get; }
    public Walker Hero { get; }

    /// <summary>Which map is loaded, and where the hero stands on it - what a scripted run prints to show where it got to.</summary>
    public string MapName { get; private set; } = "";

    /// <summary>The path the current map was loaded from - what a save writes down so it can put you back.</summary>
    public string MapPath { get; private set; } = "";

    public (int Column, int Row) HeroTile =>
        Hero.Body?.CenterTile(Hero.PreciseX, Hero.PreciseY) ?? (0, 0);

    /// <summary>Everything the render loop draws, rebuilt per map (the hero and the dialogue window persist across maps).</summary>
    public List<GameObject> GameObjects { get; } = new();

    private record Door(int Column, int Row, string Target, string Spawn);

    private record Chest(int Column, int Row, string Item, int Count, int Coin);

    private record Boss(int Column, int Row, string Flag, string[] Monsters, string Name, string Says, string FloorTile);

    /// <summary>
    /// A townsperson: where they stand, what they say, and how far through it
    /// they are. The line index lives per person, so walking away mid-story and
    /// coming back later picks up where that person left off rather than
    /// wherever the last conversation in town happened to end.
    /// </summary>
    private class Folk
    {
        public required Walker Walker { get; init; }
        public required string Name { get; init; }
        public required string[] Lines { get; init; }
        public required int Column { get; init; }
        public required int Row { get; init; }
        public int NextLine { get; set; }

        /// <summary>Item keys this one sells. Empty for somebody who only talks.</summary>
        public string[] Sells { get; init; } = Array.Empty<string>();

        /// <summary>Price of a bed here, or 0 for somebody who isn't an innkeeper.</summary>
        public int InnPrice { get; init; }

        public bool Trades => Sells.Length > 0 || InnPrice > 0;
    }

    public void LoadMap(string path, string spawnName = "")
    {
        _level = LevelLoader.Load(path);
        MapPath = path;
        MapName = Path.GetFileNameWithoutExtension(path);
        if (!_level.Perspective.Equals("topdown", StringComparison.OrdinalIgnoreCase))
            throw new MajorsilenceException($"Map '{path}' is not a topdown level.");

        _doors.Clear();
        _folk.Clear();
        _spawns.Clear();
        _occupied.Clear();
        _chests.Clear();
        _bosses.Clear();
        _signs.Clear();
        GameObjects.Clear();
        _afterDialogue = null;
        Dialogue.Close();
        ShopScreen.Shop = null;
        _talkingTo = null;

        var rows = _level.Tiles.Length;
        var columns = rows == 0 ? 0 : _level.Tiles[0].Length;
        _tileTypes = new string[rows, columns];
        for (var row = 0; row < rows; row++)
        for (var column = 0; column < columns; column++)
            _tileTypes[row, column] = _level.Legend[_level.Tiles[row][column]];

        var tiles = LevelLoader.ResolveTileIndices(_level, _level.TileFrames);
        var tileset = GetSheet(_level.TilesetPath);
        _tilemap = new FlatTilemap(tiles, tileset, _level.TileWidth, _level.TileHeight) { ZIndex = 0 };
        GameObjects.Add(_tilemap);

        BuildEntities();
        ShowWhatIsAlreadyDone();

        Hero.Body = new TopDownBody
        {
            IsSolid = IsSolid,
            TileWidth = _level.TileWidth,
            TileHeight = _level.TileHeight
        };
        GameObjects.Add(Hero);
        GameObjects.Add(Dialogue);
        GameObjects.Add(ShopScreen);
        GameObjects.Add(BattleScreen);

        _encounterRate = _level.EncounterRate;
        _encounterTable = _level.Encounters.Where(_monsterBook.Contains).ToList();

        var start = ResolveStart(spawnName);
        Hero.SnapTo(start.Column * _level.TileWidth, start.Row * _level.TileHeight);

        Camera.Target = Hero;
        Camera.MinX = 0;
        Camera.MaxX = _tilemap.PixelWidth;
        Camera.MinY = 0;
        Camera.MaxY = _tilemap.PixelHeight;
        Camera.Update();

        // After the map is up, so a track named by a level that fails to load
        // never starts playing over a broken screen. A map loaded while a fight
        // is on keeps the battle music - the map is only being staged behind it.
        _mapMusic = _level.MusicPath;
        if (Battle is null) Music.Play(_mapMusic);

        // Arriving somewhere doesn't roll for an encounter; the first step does.
        _lastEncounterTile = HeroTile;
        _doorCooldown = DoorCooldownSeconds;
    }

    private (int Column, int Row) ResolveStart(string spawnName)
    {
        if (spawnName != "" && _spawns.TryGetValue(spawnName, out var spawn)) return spawn;
        var playerStart = _level.Entities.FirstOrDefault(e => e.Type == "playerStart");
        return playerStart is not null ? (playerStart.Column, playerStart.Row) : (1, 1);
    }

    private void BuildEntities()
    {
        foreach (var entity in _level.Entities)
        {
            switch (entity.Type)
            {
                case "door":
                    _doors.Add(new Door(entity.Column, entity.Row,
                        entity.Properties.GetValueOrDefault("target", ""),
                        entity.Properties.GetValueOrDefault("spawn", "")));
                    break;

                case "spawnPoint":
                    var name = entity.Properties.GetValueOrDefault("name", "");
                    if (name != "") _spawns[name] = (entity.Column, entity.Row);
                    break;

                case "chest":
                    _chests.Add(new Chest(entity.Column, entity.Row,
                        entity.Properties.GetValueOrDefault("item", ""),
                        int.TryParse(entity.Properties.GetValueOrDefault("count", "1"), out var count) ? count : 1,
                        int.TryParse(entity.Properties.GetValueOrDefault("coin", "0"), out var coin) ? coin : 0));
                    break;

                case "boss":
                    _bosses.Add(new Boss(entity.Column, entity.Row,
                        entity.Properties.GetValueOrDefault("flag", ""),
                        entity.Properties.GetValueOrDefault("monsters", "")
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                        entity.Properties.GetValueOrDefault("name", ""),
                        entity.Properties.GetValueOrDefault("says", "..."),
                        entity.Properties.GetValueOrDefault("floor", "caveFloor")));
                    break;

                case "sign":
                    _signs[(entity.Column, entity.Row)] = entity.Properties.GetValueOrDefault("says", "...");
                    break;

                case "npc":
                    var sheet = GetSheet("assets/artwork/rpg/folk.png");
                    // Each townsperson is an 8-frame block in the shared sheet.
                    var look = int.TryParse(entity.Properties.GetValueOrDefault("look", "0"), out var l) ? l : 0;
                    var walker = new Walker(sheet, look * 8) { ZIndex = 1 };
                    walker.SnapTo(entity.Column * _level.TileWidth, entity.Row * _level.TileHeight);
                    // Some people have different things to say once something
                    // has happened: "after" names the flag, "saysAfter" the lines.
                    var done = _flags.Contains(entity.Properties.GetValueOrDefault("after", ""));
                    var says = done && entity.Properties.TryGetValue("saysAfter", out var later)
                        ? later
                        : entity.Properties.GetValueOrDefault("says", "");
                    walker.FaceTowards(0, int.TryParse(entity.Properties.GetValueOrDefault("facing", "1"), out var f) ? f : 1);
                    _folk.Add(new Folk
                    {
                        Walker = walker,
                        Name = entity.Properties.GetValueOrDefault("name", ""),
                        Lines = says.Split('|', StringSplitOptions.RemoveEmptyEntries),
                        Column = entity.Column,
                        Row = entity.Row,
                        Sells = entity.Properties.GetValueOrDefault("sells", "")
                            .Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(key => key.Trim())
                            .ToArray(),
                        InnPrice = int.TryParse(entity.Properties.GetValueOrDefault("inn", "0"), out var bed) ? bed : 0
                    });
                    // A person is as solid as a wall to walk into - without this
                    // the hero strolls straight through the person they are
                    // talking to, which looks like a bug even though nothing
                    // breaks.
                    _occupied.Add((entity.Column, entity.Row));
                    GameObjects.Add(walker);
                    break;
            }
        }
    }

    private string ChestFlag(Chest chest) => $"chest:{MapName}:{chest.Column},{chest.Row}";

    /// <summary>A map is rebuilt from its file, so anything already opened or beaten has to be shown that way again.</summary>
    private void ShowWhatIsAlreadyDone()
    {
        foreach (var chest in _chests.Where(c => _flags.Contains(ChestFlag(c))))
            ChangeTile(chest.Column, chest.Row, "chestOpen");

        foreach (var boss in _bosses.Where(b => _flags.Contains(b.Flag)))
            ChangeTile(boss.Column, boss.Row, boss.FloorTile);
        _bosses.RemoveAll(b => _flags.Contains(b.Flag));
    }

    /// <summary>Swaps one tile on the loaded map, both what is drawn and what it collides as.</summary>
    private void ChangeTile(int column, int row, string tileType)
    {
        _tileTypes[row, column] = tileType;
        _tilemap.SetTile(column, row, _level.TileFrames[tileType]);
    }

    public bool IsSolid(int column, int row)
    {
        var rows = _tileTypes.GetLength(0);
        var columns = rows == 0 ? 0 : _tileTypes.GetLength(1);
        // Off the edge of the map is a wall - a map's own border tiles are the
        // intended boundary, this just guarantees one.
        if (column < 0 || column >= columns || row < 0 || row >= rows) return true;
        if (_occupied.Contains((column, row))) return true;
        return _level.Solid.Contains(_tileTypes[row, column]);
    }

    public void Update(float deltaTime)
    {
        if (_doorCooldown > 0f) _doorCooldown -= deltaTime;

        if (Battle is { } battle)
        {
            UpdateBattle(battle);
            return;
        }

        if (Shop is { } shop)
        {
            UpdateShop(shop);
            return;
        }

        if (Dialogue.IsOpen)
        {
            // Conversation holds the world still: no walking, no re-triggering
            // the doorway underfoot, just paging through what's being said.
            Hero.DirectionX = 0;
            Hero.DirectionY = 0;
            if (InputActions.IsJustPressed(InputAction.Confirm))
            {
                _confirmSound?.Play();
                if (!Dialogue.Advance())
                {
                    _talkingTo = null;
                    var next = _afterDialogue;
                    _afterDialogue = null;
                    next?.Invoke();
                }
            }
            if (InputActions.IsJustPressed(InputAction.Cancel))
            {
                _cancelSound?.Play();
                Dialogue.Close();
                _talkingTo = null;
                _afterDialogue = null;
            }
            return;
        }

        ReadWalkInput();

        if (InputActions.IsJustPressed(InputAction.Confirm)) TryInteract();
    }

    /// <summary>
    /// Battle input. Any direction moves whichever cursor the current phase owns
    /// - command, spell, monster or companion - because the menus are one row or
    /// one column and which axis you reach for shouldn't matter. Confirm commits
    /// what is in front of you; Cancel steps back a stage, and from the first
    /// stage takes back the previous character's orders.
    /// </summary>
    private void UpdateBattle(Battle battle)
    {
        Hero.DirectionX = 0;
        Hero.DirectionY = 0;

        if (battle.Phase == BattlePhase.Over)
        {
            EndBattle(battle);
            return;
        }

        if (InputActions.IsJustPressed(InputAction.MoveUp) || InputActions.IsJustPressed(InputAction.MoveLeft))
            battle.MoveCursor(-1);
        if (InputActions.IsJustPressed(InputAction.MoveDown) || InputActions.IsJustPressed(InputAction.MoveRight))
            battle.MoveCursor(1);

        if (InputActions.IsJustPressed(InputAction.Confirm))
        {
            _confirmSound?.Play();
            battle.Confirm();

            if (battle.Outcome == BattleOutcome.Victory && !_victoryPlayed)
            {
                _victoryPlayed = true;
                Music.Play("");
                _victorySound?.Play();
            }
        }
        else if (InputActions.IsJustPressed(InputAction.Cancel))
        {
            _cancelSound?.Play();
            battle.Cancel();
        }
    }

    private void OpenShop(Folk keeper)
    {
        var kind = keeper.InnPrice > 0 ? ShopKind.Inn : ShopKind.Goods;
        ShopScreen.Shop = new Shop(keeper.Name, kind, keeper.Sells, keeper.InnPrice, _itemBook, Roster);
    }

    /// <summary>Shop input: the cursor walks the list, Confirm buys or rests, Cancel backs out and then leaves.</summary>
    private void UpdateShop(Shop shop)
    {
        Hero.DirectionX = 0;
        Hero.DirectionY = 0;

        if (shop.Phase == ShopPhase.Closed)
        {
            ShopScreen.Shop = null;
            // Give the doorway a moment, so leaving a counter that stands on a
            // door tile doesn't immediately walk back through it.
            _doorCooldown = DoorCooldownSeconds;
            return;
        }

        if (InputActions.IsJustPressed(InputAction.MoveUp) || InputActions.IsJustPressed(InputAction.MoveLeft))
            shop.MoveCursor(-1);
        if (InputActions.IsJustPressed(InputAction.MoveDown) || InputActions.IsJustPressed(InputAction.MoveRight))
            shop.MoveCursor(1);

        if (InputActions.IsJustPressed(InputAction.Confirm))
        {
            _confirmSound?.Play();
            shop.Confirm();

            // A night at the inn is the save point, the way it is in the games
            // this is built after.
            if (shop.Rested)
            {
                shop.Rested = false;
                SaveToDisk();
                Saved?.Invoke();
            }
        }
        else if (InputActions.IsJustPressed(InputAction.Cancel))
        {
            _cancelSound?.Play();
            shop.Cancel();
        }
    }

    /// <summary>
    /// Four-way walking: the axes are mutually exclusive, the way a NES-era RPG
    /// moves. Holding two directions keeps the one pressed most recently, so
    /// turning a corner doesn't stall on the frame both keys overlap.
    /// </summary>
    private void ReadWalkInput()
    {
        var left = InputActions.IsPressed(InputAction.MoveLeft);
        var right = InputActions.IsPressed(InputAction.MoveRight);
        var up = InputActions.IsPressed(InputAction.MoveUp);
        var down = InputActions.IsPressed(InputAction.MoveDown);

        var dirX = left && !right ? -1 : right && !left ? 1 : 0;
        var dirY = up && !down ? -1 : down && !up ? 1 : 0;

        if (dirX != 0 && dirY != 0)
        {
            // Whichever axis was newly pressed this frame wins the tie.
            if (InputActions.IsJustPressed(InputAction.MoveLeft) || InputActions.IsJustPressed(InputAction.MoveRight))
                dirY = 0;
            else
                dirX = 0;
        }

        Hero.DirectionX = dirX;
        Hero.DirectionY = dirY;
    }

    /// <summary>
    /// Talks to, opens or confronts whatever the hero is facing. Direction-based
    /// rather than proximity-based: standing between two people and pressing
    /// Confirm should address the one you turned toward, not whichever the list
    /// happens to hold first.
    /// </summary>
    private void TryInteract()
    {
        if (Hero.Body is null) return;

        var (column, row) = Hero.Body.CenterTile(Hero.PreciseX, Hero.PreciseY);
        var (stepX, stepY) = Hero.Facing switch
        {
            Facing.Up => (0, -1),
            Facing.Down => (0, 1),
            Facing.Left => (-1, 0),
            _ => (1, 0)
        };

        for (var step = 1; step <= TalkReachTiles; step++)
        {
            var target = (Column: column + stepX * step, Row: row + stepY * step);

            var folk = _folk.FirstOrDefault(f => f.Column == target.Column && f.Row == target.Row);
            if (folk is not null)
            {
                Hero.FaceTowards(stepX, stepY);
                folk.Walker.FaceTowards(-stepX, -stepY);
                _confirmSound?.Play();
                Talk(folk);
                return;
            }

            // Chests, bosses and signs are touched, not shouted at.
            if (step == 1 && TryUse(target.Column, target.Row)) return;

            // Nobody there - reach further only if what's in the way is
            // something to lean over.
            if (!IsSolid(target.Column, target.Row)) return;
        }
    }

    private void Talk(Folk folk)
    {
        // A trader says their piece first, each line once, and after that the
        // counter opens straight away.
        if (folk.Trades && folk.NextLine >= folk.Lines.Length)
        {
            OpenShop(folk);
            return;
        }

        if (folk.Lines.Length == 0) return;

        _talkingTo = folk;
        Dialogue.Show(folk.Name, folk.Lines[folk.NextLine]);
        if (folk.Trades)
        {
            folk.NextLine++;
            _afterDialogue = () => OpenShop(folk);
        }
        else
        {
            folk.NextLine = (folk.NextLine + 1) % folk.Lines.Length;
        }
    }

    private bool TryUse(int column, int row)
    {
        var chest = _chests.FirstOrDefault(c => c.Column == column && c.Row == row);
        if (chest is not null)
        {
            _confirmSound?.Play();
            OpenChest(chest);
            return true;
        }

        var boss = _bosses.FirstOrDefault(b => b.Column == column && b.Row == row);
        if (boss is not null)
        {
            _confirmSound?.Play();
            Dialogue.Show(boss.Name, boss.Says);
            _afterDialogue = () =>
            {
                _fighting = boss;
                StartBattle(boss.Monsters.Select(key => _monsterBook[key].Spawn()).ToList(), canRun: false);
            };
            return true;
        }

        if (_signs.TryGetValue((column, row), out var text))
        {
            _confirmSound?.Play();
            Dialogue.Show("", text);
            return true;
        }

        return false;
    }

    private void OpenChest(Chest chest)
    {
        if (!_flags.Add(ChestFlag(chest)))
        {
            Dialogue.Show("", "The chest is empty.");
            return;
        }

        var found = new List<string>();
        if (chest.Item != "" && _itemBook.Contains(chest.Item))
        {
            Roster.Bag.Add(chest.Item, chest.Count);
            found.Add($"{chest.Count} {_itemBook[chest.Item].Name}");
        }

        if (chest.Coin > 0)
        {
            Roster.Bag.EarnCoin(chest.Coin);
            found.Add($"{chest.Coin} coin");
        }

        ChangeTile(chest.Column, chest.Row, "chestOpen");
        Dialogue.Show("", found.Count == 0 ? "The chest is empty." : $"Inside: {string.Join(" and ", found)}.");
    }

    /// <summary>
    /// Rolls for a random encounter, once per tile the hero steps onto. Runs
    /// after movement alongside CheckDoors. Safe places declare no encounter
    /// rate, so towns and interiors never call the dice at all.
    /// </summary>
    public bool CheckEncounters()
    {
        if (Battle is not null || Shop is not null || Dialogue.IsOpen || Hero.Body is null) return false;
        if (_encounterRate <= 0f || _encounterTable.Count == 0) return false;

        var tile = Hero.Body.CenterTile(Hero.PreciseX, Hero.PreciseY);
        if (tile == _lastEncounterTile) return false;
        _lastEncounterTile = tile;

        if (_random.NextDouble() >= _encounterRate) return false;

        StartBattle(_monsterBook.RollGroup(_encounterTable, _random));
        return true;
    }

    /// <summary>Stages a fight against named monsters from the book - how a scripted run gets into a specific battle without walking the road until one turns up.</summary>
    public void StartBattle(IEnumerable<string> monsterKeys) =>
        StartBattle(monsterKeys.Select(key => _monsterBook[key].Spawn()).ToList());

    /// <summary>Drops the hero into a fight with the given group.</summary>
    public void StartBattle(List<Combatant> monsters, bool canRun = true)
    {
        if (monsters.Count == 0) return;

        Dialogue.Close();
        _talkingTo = null;
        Hero.DirectionX = 0;
        Hero.DirectionY = 0;

        _victoryPlayed = false;
        BattleScreen.Battle = new Battle(Roster, monsters, _spellBook, _itemBook, _random, canRun);
        Music.Play(BattleMusicPath);
    }

    private void EndBattle(Battle battle)
    {
        BattleScreen.Battle = null;
        var boss = _fighting;
        _fighting = null;

        if (battle.Outcome == BattleOutcome.Victory && boss is not null)
        {
            _flags.Add(boss.Flag);
            ShowWhatIsAlreadyDone();
        }

        if (battle.Outcome == BattleOutcome.Defeat)
        {
            // Losing costs you the road rather than the save: the party wakes
            // back in Ashholt, whole. A harsher rule can come with saving, when
            // there is something to reload.
            Roster.RestoreAll();
            LoadMap(DefeatMap, DefeatSpawn);
            return;
        }

        // Back to whatever this map plays. The encounter tile is already the one
        // underfoot, so surviving a fight doesn't immediately start another.
        Music.Play(_mapMusic);
        _lastEncounterTile = HeroTile;
    }

    /// <summary>Everything worth keeping: who the party are, what they carry, and where they stand.</summary>
    public SaveGame CaptureSave()
    {
        var (column, row) = HeroTile;
        return new SaveGame
        {
            MapPath = MapPath,
            Column = column,
            Row = row,
            Flags = _flags.ToList(),
            Experience = Roster.Experience,
            Coin = Roster.Bag.Coin,
            Bag = Roster.Bag.Keys.ToDictionary(key => key, Roster.Bag.CountOf),
            Members = Roster.Members.Select(m => new SavedMember
            {
                Name = m.Name,
                Level = m.Level,
                Health = m.Health,
                MaxHealth = m.MaxHealth,
                Mana = m.Mana,
                MaxMana = m.MaxMana,
                Attack = m.Attack,
                Defense = m.Defense,
                Agility = m.Agility
            }).ToList()
        };
    }

    /// <summary>
    /// Puts a saved game back. Members are matched by name rather than by
    /// position, so a save still loads if the roster file gains somebody or
    /// changes their order; anyone the save doesn't mention keeps their starting
    /// numbers rather than vanishing.
    /// </summary>
    public void ApplySave(SaveGame save)
    {
        Roster.Restore(save.Experience, save.Members);

        Roster.Bag.Clear();
        Roster.Bag.EarnCoin(save.Coin);
        foreach (var (key, count) in save.Bag)
        {
            if (_itemBook.Contains(key)) Roster.Bag.Add(key, count);
        }

        _flags.Clear();
        _flags.UnionWith(save.Flags);

        LoadMap(save.MapPath);
        Hero.SnapTo(save.Column * _level.TileWidth, save.Row * _level.TileHeight);
        Camera.Update();
        _lastEncounterTile = HeroTile;
    }

    /// <summary>Writes the current state to disk. The inn is the only place that calls this - beds are where a console RPG saves.</summary>
    public void SaveToDisk() => CaptureSave().Save();

    /// <summary>Walking onto a doorway tile loads the map behind it. Runs after movement, so it sees where the hero actually ended up this frame.</summary>
    public bool CheckDoors()
    {
        if (_doorCooldown > 0f || Dialogue.IsOpen || Shop is not null || Hero.Body is null) return false;

        var (column, row) = Hero.Body.CenterTile(Hero.PreciseX, Hero.PreciseY);
        var door = _doors.FirstOrDefault(d => d.Column == column && d.Row == row);
        if (door is null) return false;

        _doorSound?.Play();
        LoadMap(door.Target, door.Spawn);
        return true;
    }

    public void Dispose()
    {
        Music.Dispose();
        _confirmSound?.Dispose();
        _cancelSound?.Dispose();
        _doorSound?.Dispose();
        _victorySound?.Dispose();
    }

    private SpriteSheet GetSheet(string path)
    {
        if (_sheets.TryGetValue(path, out var sheet)) return sheet;
        var texture = Texture.CreateImageTexture(_renderer, path);
        sheet = new SpriteSheet(texture, TileSize, TileSize);
        _sheets[path] = sheet;
        return sheet;
    }
}
