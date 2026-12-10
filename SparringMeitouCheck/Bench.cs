using System.Collections;
using System.Numerics;
using System.Reflection;
using Meitou.Content;
using Meitou.Data;
using Meitou.Data.Gameplay;
using Meitou.Data.Gameplay.Bodies;
using Meitou.Data.Ogre;
using Meitou.Data.Save;
using Meitou.Data.World;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Construction;
using Meitou.Simulation.Factions;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Population;
using Meitou.Simulation.Saving;
using SparringMeitou;

namespace SparringMeitouCheck;

/// <summary>
/// A real Meitou world without a window: the game's own standard systems with the base game's records and animations on flat, empty ground, and
/// this mod's system in its place. No save and no other mod is read.
/// </summary>
sealed class Bench : IDisposable
{
    const float GroundY = 150;

    sealed record Setup(PopulationData Data, AnimationLengths Lengths, AnimationLibrary Library, string Record);

    /// <summary>
    /// Runs a test's action in the last step, after the game's own systems and before Sparring's.
    /// </summary>
    sealed class Before : ITickSystem
    {
        internal readonly Queue<Action<World>> Actions = new();

        public void SlowWorld(World world)
        {
            while (Actions.TryDequeue(out var action)) action(world);
        }
    }

    static Setup? s_setup;
    static PopulationData? s_withTowns;
    readonly Before _before = new();

    internal readonly World World;
    internal readonly SparSystem Spars;
    internal readonly CombatSystem Combat;
    internal readonly List<SparResult> SparResults = [];
    internal readonly List<PrisonerBoutResult> BoutResults = [];
    internal readonly List<string> Messages = [];
    readonly PopulationSystem _population;
    readonly PopulationData _data;

    internal static PopulationData Data => Load().Data;

    /// <summary>
    /// The same data with the world's towns, which a squad of the world needs as its home.
    /// </summary>
    static PopulationData WithTowns()
    {
        if (s_withTowns is { } made) return made;

        var install = GameInstall.Locate()!;
        var db = Load().Data.Db;
        return s_withTowns = PopulationData.Create(db, WorldLevelData.Load(install, includeInteriors: false).Towns().ToList(),
            new GeneratedAppearances(db, install.Root));
    }

    static Setup Load()
    {
        if (s_setup is { } made) return made;

        var install = GameInstall.Locate() ?? throw new InvalidOperationException("no Kenshi install found");
        var db = GameDatabase.Load(LoadOrder.BaseGame(install));
        var data = PopulationData.Create(db, [], new GeneratedAppearances(db, install.Root));
        var assets = new AssetLocator(install);
        var lengths = AnimationLengths.Load(install.Root, db, name => assets.Find(name));
        var start = NewGameStart.Find(NewGameStart.LoadAll(db), NewGameStart.DefaultName)!;
        string record = "";
        foreach (var link in start.Squad)
        {
            if (db.Find(link.Id) is not { } found) continue;
            record = SquadFactory.IsTemplate(found)
                ? SquadFactory.Plan(db, SquadTemplate.From(found), 1, 0, 0, IWorldStates.None).Members.First(m => !m.IsAnimal).RecordId
                : link.Id;
            break;
        }

        return s_setup = new Setup(data, lengths, AnimationLibrary.FromDatabase(db), record);
    }

    internal Bench(SparOptions options, ulong seed = 1, int threads = 1, int minPartition = 32, bool towns = false)
    {
        var setup = Load();
        SparOptions.Current = options;
        _data = towns ? WithTowns() : setup.Data;
        _data.Relations.Reset();
        var extensions = new SimulationExtensions();
        extensions.Systems.Add(new SystemFactory("Check", "before", SystemAnchor.End, _ => _before));
        extensions.Systems.Add(new SystemFactory("SparringMeitou", "sparring", SystemAnchor.End,
            build => new SparSystem(build.Data, build.Find<CombatSystem>())));
        var walk = new OpenGroundWalkability((_, _) => GroundY);
        var built = StandardSystems.Build(_data, walk, new StandardSystemOptions
        {
            SynchronousPaths = true, Extensions = extensions, Population = new PopulationSettings { Background = false },
            AnimationLengths = setup.Lengths, AnimationLibrary = setup.Library,
        });
        World = new World(new WorldSettings { Seed = seed, Threads = threads, MinPartitionSize = minPartition, PublishSnapshots = false }, walk, built.Systems);
        Spars = World.SystemOf<SparSystem>()!;
        Combat = World.SystemOf<CombatSystem>()!;
        _population = World.SystemOf<PopulationSystem>()!;
        SparringApi.SparEnded += SparResults.Add;
        SparringApi.PrisonerBoutEnded += BoutResults.Add;
    }

    /// <summary>
    /// Saves this world with the game's own writer into <paramref name="folder"/>, and this mod's data as the game keeps it.
    /// </summary>
    internal byte[] SaveTo(string folder)
    {
        using var stream = new MemoryStream();
        SaveCapture.Capture(World, _data, new SaveClock(1, 12, 0)).Write(folder);
        Spars.Write(stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Loads a save with the game's own loader into this new world, then this mod's data, in the game's order. Not ready yet
    /// (<see cref="World.TellReady(bool)"/>).
    /// </summary>
    internal void LoadFrom(string folder, byte[] data)
    {
        SaveLoader.Load(World, SaveGame.Load(folder), _data, new SaveLoadOptions { Appearances = _data.Appearances });
        Spars.Read(new MemoryStream(data));
    }

    public void Dispose()
    {
        SparringApi.SparEnded -= SparResults.Add;
        SparringApi.PrisonerBoutEnded -= BoutResults.Add;
        World.Dispose();
        foreach (var system in World.Systems) (system as IDisposable)?.Dispose();
    }

    internal CharacterId Player(float x, float z, float skill = 40) => Ready(_population.SpawnSandbox(World, Load().Record, new Vector2(x, z), player: true), skill);

    /// <summary>
    /// Someone of a faction that is neither the player's nor at war with it.
    /// </summary>
    internal CharacterId Stranger(float x, float z, float skill = 40)
    {
        var data = Data;
        int faction = Enumerable.Range(0, data.Factions.Count)
            .First(f => f != data.PlayerFaction && MathF.Abs(data.Relations.Get(f, data.PlayerFaction)) < 1 && data.Factions[f].Name == "Drifters"
                || f != data.PlayerFaction && data.Factions[f].Name == "Tech Hunters");
        return Ready(_population.SpawnSandbox(World, Load().Record, new Vector2(x, z), player: false, variant: 1 + (int)x % 50, faction: faction), skill);
    }

    /// <summary>
    /// The place on the map furthest from every town.
    /// </summary>
    internal Vector2 Wilderness()
    {
        var best = (Place: Vector2.Zero, Distance: 0f);
        for (float x = -90000; x <= 90000; x += 5000)
            for (float z = -90000; z <= 90000; z += 5000)
            {
                float near = _data.Sites.Min(s => SparRules.Flat(x, z, s.Position.X, s.Position.Z));
                if (near > best.Distance) best = (new Vector2(x, z), near);
            }

        return best.Place;
    }

    /// <summary>
    /// A squad of the world near a place (as a mod's own spawn makes one; the game saves it and makes it again after a load); its people.
    /// </summary>
    internal List<CharacterId> WorldSquad(Vector2 at, int members)
    {
        int faction = Enumerable.Range(0, _data.Factions.Count).First(f => _data.Factions[f].Name == "Drifters");
        int id = -1;
        foreach (var record in _data.Db.Records.Values.Where(r => r.Type == Meitou.Data.Fcs.FcsRecordType.SquadTemplate).OrderBy(r => r.StringId, StringComparer.Ordinal))
        {
            var plan = SquadFactory.Plan(_data.Db, SquadTemplate.From(record), 1, 0, 0, IWorldStates.None);
            if (plan.Members.Count < members || plan.Members.Any(m => m.IsAnimal)) continue;

            RunWith(world => id = _population.SpawnPlatoon(world, faction, record.StringId, 0, at, 100, 200, 0, members));
            if (id >= 0) break;
        }

        Send(new FocusCommand(new Vector3(at.X, GroundY, at.Y)) { Tick = Next });
        Until(() => World.Platoons.Find(id) is { SquadId: >= 0 }, 600);
        Run(5);
        return World.Platoons.Find(id) is { SquadId: >= 0 } made ? [.. World.Squads.Find(made.SquadId)!.Members] : [];
    }

    internal int PlatoonOf(CharacterId who) => World.Squads.Find(Cold(who).SquadId)?.PlatoonId ?? -1;

    CharacterId Ready(CharacterId id, float skill)
    {
        Stats(id, skill);
        return id;
    }

    internal void Stats(CharacterId id, float skill)
    {
        var stats = Cold(id).Stats!;
        foreach (var stat in (ReadOnlySpan<StatsEnumerated>)[StatsEnumerated.MeleeAttack, StatsEnumerated.MeleeDefence, StatsEnumerated.Strength,
            StatsEnumerated.Toughness, StatsEnumerated.Dexterity, StatsEnumerated.MartialArts, StatsEnumerated.Dodge, StatsEnumerated.Katanas,
            StatsEnumerated.Blunt, StatsEnumerated.HeavyWeapons, StatsEnumerated.Sabres, StatsEnumerated.Hackers, StatsEnumerated.Polearms])
            stats[stat] = skill;
    }

    internal float Skills(CharacterId id)
    {
        var stats = Cold(id).Stats!;
        return stats[StatsEnumerated.MeleeAttack] + stats[StatsEnumerated.MeleeDefence] + stats[StatsEnumerated.Strength]
            + stats[StatsEnumerated.Dexterity] + stats[StatsEnumerated.MartialArts] + stats[StatsEnumerated.Dodge] + stats[StatsEnumerated.Katanas]
            + stats[StatsEnumerated.Blunt] + stats[StatsEnumerated.HeavyWeapons] + stats[StatsEnumerated.Sabres] + stats[StatsEnumerated.Hackers]
            + stats[StatsEnumerated.Polearms];
    }

    /// <summary>
    /// A real Prisoner Cage of the player's, built and finished by the game's own construction system.
    /// </summary>
    internal Fixture Cage(float x, float z)
    {
        string record = _data.Db.Records.Values.Where(r => r.Type == Meitou.Data.Fcs.FcsRecordType.Building && r.Name == "Prisoner Cage")
            .OrderBy(r => r.StringId, StringComparer.Ordinal).First().StringId;
        BuildSite? site = null;
        RunWith(world => site = world.SystemOf<ConstructionSystem>()!
            .PlaceSites(world, [new PlannedBuilding(record, new Vector3(x, GroundY, z), Quaternion.Identity)], complete: true)[0]);
        Run(2);
        return World.Fixtures.OfBuilding((site ?? throw new InvalidOperationException("the game refused the cage")).Id).Single(f => f.Kind == FixtureKind.Cage);
    }

    /// <summary>
    /// A cage the game's construction cannot make here: someone else's, or one with no way out. It is put straight into the game's list of
    /// fixtures, which drops it again when a building of the player's changes.
    /// </summary>
    internal Fixture MadeUpCage(string name, float x, float z, bool exit = true, int? owner = null)
    {
        if (World.Tick == 0) Run(1);
        var cage = new Fixture
        {
            Id = name, Building = name + " building", Kind = FixtureKind.Cage, Owner = owner ?? _data.PlayerFaction,
            Position = new Vector3(x, GroundY, z), Lock = new LockState { Level = 20 },
            UseNodes = exit ? [new UseNode(new Vector3(0, 0, 12), 0)] : null,
        };
        typeof(FixtureRegistry).GetMethod("IndexBuilding", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(World.Fixtures, [cage.Building, new List<Fixture> { cage }]);
        return cage;
    }

    internal bool Lock(CharacterId who, Fixture cage) => World.Fixtures.Imprison(World, who, cage);

    /// <summary>
    /// Runs <paramref name="action"/> in the next tick, after the game's own systems and before Sparring's, and that tick.
    /// </summary>
    internal void RunWith(Action<World> action)
    {
        _before.Actions.Enqueue(action);
        Run(1);
    }

    internal CharacterCold Cold(CharacterId id) => World.Characters.Cold(id.Slot)!;

    internal Vector3 At(CharacterId id) => World.Characters.Previous[id.Slot].Position;

    internal float From(CharacterId id, Vector3 centre) => SparRules.Flat(At(id).X, At(id).Z, centre.X, centre.Z);

    internal bool Alive(CharacterId id) => World.Characters.IsAlive(id) && Cold(id).Medical is { Dead: false };

    internal long Next => World.Tick + 1;

    internal void Send(SimCommand command) => World.Commands.Enqueue(command);

    internal void Run(int ticks, Action? each = null)
    {
        for (int i = 0; i < ticks; i++)
        {
            World.RunTick();
            Messages.AddRange(World.TakeMessages());
            each?.Invoke();
        }
    }

    /// <summary>
    /// Runs until <paramref name="done"/>, at most <paramref name="limit"/> ticks; the ticks run, or -1.
    /// </summary>
    internal int Until(Func<bool> done, int limit, Action? each = null)
    {
        for (int i = 0; i < limit; i++)
        {
            if (done()) return i;
            Run(1, each);
        }

        return done() ? limit : -1;
    }
}
