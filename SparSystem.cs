using System.Numerics;
using System.Reflection;
using Meitou.Data.Gameplay.Ai;
using Meitou.Modding;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;
using Meitou.Simulation.Population;

namespace SparringMeitou;

/// <summary>
/// Start a spar between two of the player's characters.
/// </summary>
public sealed record SparCommand(CharacterId A, CharacterId B) : SimCommand;

/// <summary>
/// End the spar or prisoner bout this character is in.
/// </summary>
public sealed record StopSparCommand(CharacterId Who) : SimCommand;

/// <summary>
/// The spars and prisoner bouts of one world. Everything here runs serially on the tick thread, except the hooks in SparSystem.Hooks.cs and the
/// circle's pull, which read only what <see cref="Publish"/> made. The window thread reads only <see cref="Fighters"/>, <see cref="ApiView"/> and
/// <see cref="Status"/> and asks for changes with commands.
/// </summary>
internal sealed partial class SparSystem(PopulationData data, CombatSystem? combat)
    : ITickSystem, IModSaveData, IStateHashed, ICombatHitFilter, ICombatHitObserver, ICombatEngageFilter, IExperienceFilter,
        ICharacterDeathObserver, IWorldReady
{
    /// <summary>
    /// The toggles that would keep a fighter out of a melee: Block (no attacks of its own), Passive, Hold, Ranged, and Jobs. Switched off for the
    /// spar, and those that were on come back after it.
    /// </summary>
    const CharacterOrders Managed = CharacterOrders.Block | CharacterOrders.Passive | CharacterOrders.Hold | CharacterOrders.Ranged | CharacterOrders.Jobs;

    const int TicksPerSecond = 30;
    const int ReorderTicks = TicksPerSecond;

    /// <summary>
    /// A prisoner with no order is free to walk off, so it gets its fight order again much sooner than a player's character.
    /// </summary>
    const int PrisonerReorderTicks = 3;
    const int NoContactTicks = 60 * TicksPerSecond;
    const int SweepTicks = 3 * TicksPerSecond;
    const int CareTicks = 10 * 60 * TicksPerSecond;

    /// <summary>
    /// The fighters must get this much closer (world units, 10 = 1 m) for walking towards each other to count as still trying.
    /// </summary>
    const float Closing = 5;

    /// <summary>
    /// In a spar with a circle, the partner waiting in the middle starts fighting when the other one is this near, however small the circle.
    /// </summary>
    const float MeetAt = 30;

    /// <summary>
    /// The system of the world now running.
    /// </summary>
    internal static volatile SparSystem? Current;

    /// <summary>
    /// Cast to <see cref="SparEndReason"/>: the same members in the same order.
    /// </summary>
    internal enum End : byte { KnockedOut, Died, TooHurt, Carried, Attacked, Ordered, Stopped, NoContact, Gone, Replaced, TimeUp, Refused }

    sealed class Fighter
    {
        public required CharacterId Id;
        public LastingId Lasting, FollowLasting;

        /// <summary>What the player had set on it, put back afterwards.</summary>
        public CharacterId Follow = CharacterId.None;
        public CharacterOrders Cleared;
        public Vector3? Hold;
        public bool Guard;

        public int Hits;
        public float Damage;

        /// <summary>It is in the circle, and kept there.</summary>
        public bool Inside;

        /// <summary>The walk to the circle this system gave it (none after a load).</summary>
        public OrderEntry? Walk;

        /// <summary>The cage a prisoner was in when its bout was asked for; null for a player's character.</summary>
        public Cell? Cell;

        /// <summary>It was let out of its cage for the bout.</summary>
        public bool Out;

        public bool Eliminated;
        public bool Dead;
        public CharacterId Killer = CharacterId.None;
    }

    /// <summary>
    /// A prisoner's cage and what letting it out clears.
    /// </summary>
    internal sealed record Cell(string Cage, double SentenceStart, float SentenceLength, bool Kidnapped);

    sealed class Bout
    {
        public required Fighter A, B;
        public Fighter[] ExtraA = [], ExtraB = [];
        Fighter[]? _members;

        public bool IsTeam => ExtraA.Length + ExtraB.Length > 0;
        public Fighter[] Members => _members ??= [A, B, .. ExtraA, .. ExtraB];
        public bool OnA(Fighter fighter) => ReferenceEquals(fighter, A) || Array.IndexOf(ExtraA, fighter) >= 0;
        public bool Opposes(Fighter fighter, Fighter other) => OnA(fighter) != OnA(other);
        public bool Opposes(CharacterId a, CharacterId b) => Of(a) is { } first && Of(b) is { } second && Opposes(first, second);
        public long Started, OrderedAt, NextOrder, LastContact;
        public float Nearest = float.MaxValue;
        public bool Attacked;

        /// <summary>The circle in world units (0: none).</summary>
        public float Radius;
        public Vector3 Centre;

        /// <summary>
        /// Not fighting yet. A spar: the partner waits in the middle of the circle for the other one. A prisoner bout: the cages are still shut.
        /// </summary>
        public bool Waiting;

        /// <summary>A prisoner bout's id and rules; null rules: a spar.</summary>
        public long Id;
        public PrisonerBoutRules? Rules;

        /// <summary>
        /// The end of a fight to the death, while one of them is knocked out: since when (-1: not now), who finishes it, whether it has reached the
        /// other one, and its blows.
        /// </summary>
        public long KillingSince = -1, NextBlow;
        public Fighter? Killer;
        public bool Striking;
        public int Blows;

        public bool ToTheDeath => Rules is { ToTheDeath: true };

        /// <summary>A prisoner bout whose cages are still shut.</summary>
        public bool Locked => Waiting && Rules is not null;

        public Fighter? Of(CharacterId id)
        {
            if (id.IsNone) return null;
            foreach (var fighter in Members)
                if (fighter.Id == id) return fighter;
            return null;
        }

        public Fighter Other(Fighter f) => ReferenceEquals(f, A) ? B : A;
    }

    /// <summary>
    /// A fighter knocked out in a spar, watched until it is up so that it does not bleed to death from the spar. <paramref name="Rule"/>: a prisoner
    /// bout's safety, which does not follow the player's setting.
    /// </summary>
    sealed record Care(CharacterId Who, LastingId Lasting, CharacterId Opponent, long Until, bool Rule, CharacterId[]? OtherOpponents = null);

    /// <summary>
    /// A fighter let go: an opponent's blow can leave it a target after the stop, and each one gets another stop while that is so.
    /// </summary>
    sealed record Sweep(CharacterId Who, long Until, CharacterId Follow, bool Guard);

    readonly List<Bout> _bouts = [];
    readonly List<Care> _care = [];
    readonly List<Sweep> _sweep = [];
    SparOptions _options = SparOptions.Current;

    /// <summary>
    /// Who is sparring with whom, for the menu (spars only).
    /// </summary>
    internal volatile IReadOnlyDictionary<CharacterId, CharacterId> Fighters = new Dictionary<CharacterId, CharacterId>();
    internal volatile SparApiView ApiView = SparApiView.Empty;

    volatile string _status = "Sparring: nobody is sparring";

    static readonly Lazy<Func<CharacterId, bool>?> ArenaBout = new(FindArenaBout);

    internal SparSystem() : this(null!, null) { }

    int DamageOf(Bout bout) => bout.Rules?.DamagePercent ?? _options.DamagePercent;

    int ExperienceOf(Bout bout) => bout.Rules?.ExperiencePercent ?? _options.ExperiencePercent;

    bool SafeOf(Bout bout) => bout.Rules is { } rules ? rules is { KeepSafe: true, ToTheDeath: false } : _options.KeepSafe;

    // ---------- the steps ----------

    /// <summary>
    /// Step 1: this tick's settings, then the commands due.
    /// </summary>
    public void Inputs(World world, IReadOnlyList<SimCommand> commands)
    {
        if (!ReferenceEquals(Current, this)) Current = this;
        _options = SparOptions.Current;
        foreach (var command in commands)
        {
            switch (command)
            {
                case TeamSparCommand teams:
                    StartTeams(world, teams);
                    break;
                case SparCommand start:
                    Start(world, start.A, start.B);
                    break;
                case StopSparCommand stop when Find(stop.Who) is { } bout:
                    Finish(world, bout, End.Stopped);
                    break;
                case PrisonerBoutCommand start:
                    StartPrisoners(world, start);
                    break;
                case StopPrisonerBoutCommand stop when FindBout(stop.Id) is { } bout:
                    Finish(world, bout, End.Stopped);
                    break;
            }
        }

        Publish();
    }

    /// <summary>
    /// Step 2: the finishing blows. They are struck here and not in the last step because the combat system keeps what a blow does to a fighter
    /// only between its own second and last steps (<see cref="CombatSystem.Schedule"/>); flying bolts land here too.
    /// </summary>
    public void Schedule(World world)
    {
        for (int i = _bouts.Count - 1; i >= 0; i--)
            if (_bouts[i].Striking) Strike(world, _bouts[i]);
    }

    /// <summary>
    /// The last serial step: watches every bout.
    /// </summary>
    public void SlowWorld(World world)
    {
        RestoreSaved(world);
        for (int i = _bouts.Count - 1; i >= 0; i--)
        {
            var bout = _bouts[i];
            if (bout.IsTeam) WatchTeams(world, bout);
            else Watch(world, bout);
        }
        WatchCare(world);
        WatchSweep(world);
        Publish();
        PublishApiView(world);
    }

    // ---------- start ----------

    void Start(World world, CharacterId a, CharacterId b)
    {
        var table = world.Characters;
        if (a == b || !table.TryResolveNext(a, out int sa) || !table.TryResolveNext(b, out int sb)) return;
        var ca = table.Cold(sa);
        var cb = table.Cold(sb);
        if (ca is null || cb is null) return;

        if (Refusal(ca) is { } whyA) { world.Post($"{ca.Name} cannot spar: {whyA}."); return; }
        if (Refusal(cb) is { } whyB) { world.Post($"{cb.Name} cannot spar: {whyB}."); return; }
        if (InArena(a) || InArena(b)) { world.Post("A fighter in an arena bout cannot spar."); return; }

        if (Find(a) is { IsTeam: true } || Find(b) is { IsTeam: true })
        {
            world.Post("Stop the team spar before starting another match with one of its fighters.");
            return;
        }

        if (Find(a) is { } oldA) Finish(world, oldA, End.Replaced);
        if (Find(b) is { } oldB) Finish(world, oldB, End.Replaced);

        long now = world.Tick;
        var bout = new Bout
        {
            A = new Fighter { Id = a }, B = new Fighter { Id = b },
            Started = now, LastContact = now, NextOrder = now + ReorderTicks,
            Radius = _options.Circle, Centre = table.Next[sb].Position, Waiting = _options.Circle > 0,
        };
        Enter(world, bout.A, sa);
        Enter(world, bout.B, sb);
        _bouts.Add(bout);
        Order(world, bout, bout.A);
        if (bout.Waiting) world.Defer(new StopCommand([b]) { Tick = now + 1 });   // the partner stands where it is: the middle of the circle
        else Order(world, bout, bout.B);
        SparringMod.Context?.Log($"spar started: {ca.Name} ({a}) and {cb.Name} ({b}), tick {now}");
    }

    string? Refusal(CharacterCold c)
    {
        if (!c.IsPlayer) return "not in your squad";
        if (Unfit(c) is { } unfit) return unfit;
        if (c.IsImprisoned) return "imprisoned";
        return _options.KeepSafe && TooHurt(c.Medical!) ? "too badly hurt" : null;
    }

    /// <summary>
    /// Why nobody could fight in this state; null when it can (it then has a body).
    /// </summary>
    static string? Unfit(CharacterCold c)
    {
        if (c.Fighter is not { IsAnimal: false }) return "animals do not spar";
        if (c.Medical is not { Incapacitated: false }) return "down";
        return c.CarriedBy.IsNone ? null : "being carried";
    }

    /// <summary>
    /// Notes what the fight changes on a fighter, and switches off the player's toggles that would keep it out (an NPC has none).
    /// </summary>
    static void Prepare(World world, CharacterCold cold, Fighter fighter)
    {
        if (!cold.IsPlayer) return;

        fighter.Cleared = cold.Orders & Managed;
        fighter.Hold = cold.HoldPoint;
        fighter.Follow = cold.FollowOrder;
        fighter.FollowLasting = cold.FollowOrder.IsNone ? LastingId.None : world.LastingIds.GetOrGive(cold.FollowOrder);
        fighter.Guard = cold.Guarding;
        cold.Orders &= ~(Managed & ~CharacterOrders.Jobs);
        cold.HoldPoint = null;
        if ((fighter.Cleared & CharacterOrders.Jobs) != 0)
            world.Defer(new OrdersCommand([fighter.Id], CharacterOrders.Jobs, false) { Tick = world.Tick + 1 });
    }

    /// <summary>
    /// Orders a fighter to fight its opponent, at once, as the player's own attack order.
    /// </summary>
    static void Order(World world, Bout bout, Fighter fighter)
    {
        Give(world, fighter, TaskType.FocusedMeleeAttack, bout.Other(fighter).Id, default);
        bout.OrderedAt = world.Tick;
    }

    /// <summary>
    /// Gives a fighter an order, in place of any other. One an NPC cannot follow now is taken away again: left waiting, it would walk the NPC off
    /// when it no longer has anything to do with us. False when the order cannot start.
    /// </summary>
    static bool Give(World world, Fighter fighter, TaskType row, CharacterId? target, Vector3 point)
    {
        bool runs = world.GiveOrder(fighter.Id, row, target, point: point).CanRun;
        if (!runs && world.Characters.TryResolveNext(fighter.Id, out int slot) && world.Characters.Cold(slot) is { IsPlayer: false } npc)
            npc.OrderQueue.Clear();
        return runs;
    }

    // ---------- the watch ----------

    void Watch(World world, Bout bout)
    {
        var table = world.Characters;
        if (!table.TryResolveNext(bout.A.Id, out int a) || !table.TryResolveNext(bout.B.Id, out int b)
            || table.Cold(a) is not { Medical: { } ma } ca || table.Cold(b) is not { Medical: { } mb } cb)
        {
            Finish(world, bout, bout.A.Dead || bout.B.Dead ? End.Died : End.Gone);
            return;
        }

        if (bout.Locked) { WatchLocked(world, bout, a, ca, b, cb); return; }
        if (ma.Dead || mb.Dead) { Finish(world, bout, End.Died); return; }

        bool oneDown = ma.Unconscious || mb.Unconscious;
        if (oneDown && !bout.ToTheDeath) { Finish(world, bout, End.KnockedOut); return; }
        if (!ca.CarriedBy.IsNone || !cb.CarriedBy.IsNone || ca.IsImprisoned || cb.IsImprisoned) { Finish(world, bout, End.Carried); return; }
        if (bout.Attacked) { Finish(world, bout, End.Attacked); return; }
        if (oneDown) { WatchKilling(world, bout, a, ca, b, cb); return; }
        if (bout.KillingSince >= 0) BackToFighting(world, bout);

        // Bleeding to death needs blood far below the point that knocks a fighter out, so it is the watch after the spar (WatchCare) that meets it.
        if (SafeOf(bout) && (TooHurt(ma) || TooHurt(mb))) { Finish(world, bout, End.TooHurt); return; }

        long now = world.Tick;
        if (bout.Rules is { TimeLimitSeconds: > 0 and var limit } && now - bout.Started > (long)limit * TicksPerSecond)
        {
            Finish(world, bout, End.TimeUp);
            return;
        }

        var atA = table.Next[a].Position;
        var atB = table.Next[b].Position;
        WatchCircle(bout, bout.A, ca, atA);
        WatchCircle(bout, bout.B, cb, atB);
        if (bout.Waiting && SparRules.Flat(atA.X, atA.Z, bout.Centre.X, bout.Centre.Z) <= MathF.Max(bout.Radius, MeetAt))
        {
            bout.Waiting = false;
            Order(world, bout, bout.B);
        }

        if (now <= bout.OrderedAt + 1) return;

        // An order of the player's replaced ours: the spar is over, and the new order stands.
        if (OtherOrder(ca, bout.A, bout.B.Id) || OtherOrder(cb, bout.B, bout.A.Id)) { Finish(world, bout, End.Ordered); return; }

        if (ca.InCombat && cb.InCombat) bout.LastContact = now;
        Closer(bout, Vector3.Distance(atA, atB), now);
        if (now - bout.LastContact > NoContactTicks) { Finish(world, bout, End.NoContact); return; }

        if (now < bout.NextOrder) return;
        bout.NextOrder = now + (bout.Rules is null ? ReorderTicks : PrisonerReorderTicks);
        if (!Fighting(table, a, ca, bout.B.Id)) Order(world, bout, bout.A);
        if (!bout.Waiting && !Fighting(table, b, cb, bout.A.Id)) Order(world, bout, bout.B);
    }

    /// <summary>
    /// Getting closer (to the opponent, or to the circle) counts as still trying.
    /// </summary>
    static void Closer(Bout bout, float distance, long now)
    {
        if (distance >= bout.Nearest - Closing) return;

        bout.Nearest = distance;
        bout.LastContact = now;
    }

    static bool IsOurOrder(OrderEntry entry, CharacterId opponent) =>
        entry.Target == opponent && entry.Row is TaskType.FocusedMeleeAttack or TaskType.UnprovokedFocusedMeleeAttack;

    /// <summary>
    /// Whether the fighter's first order is someone else's. The game gives a body its own orders in front of the others (to stumble, get up, stand
    /// up: <see cref="BodyOrders"/>); they are nobody's wish and pass by themselves.
    /// </summary>
    static bool OtherOrder(CharacterCold cold, Fighter fighter, CharacterId opponent) =>
        cold.SavedOrders is null && cold.OrderQueue.Front is { } front && front.Owner is not BodyOrders
        && !ReferenceEquals(front, fighter.Walk) && !IsOurOrder(front, opponent);

    static bool Fighting(CharacterTable table, int slot, CharacterCold cold, CharacterId opponent) =>
        cold.SavedOrders is not null || cold.OrderQueue.Front is not null
        || (table.Next[slot].Task == (byte)CharacterTask.Attack && cold.Running?.Target == opponent);

    static bool CanBeHit(HealthPart part) => part.Flesh > -part.MaxHp && part.Limb is not (LimbState.Stump or LimbState.Crushed);

    static bool TooHurt(MedicalState medical)
    {
        foreach (var part in medical.Parts)
            if (CanBeHit(part) && SparRules.TooHurt(part.Flesh, part.Stun, part.Rig, part.MaxHp)) return true;
        return false;
    }

    MedicalContext? Context(World world, int slot, CharacterCold cold) => cold.Race is not { } race ? null : new MedicalContext(data.Bodies.Constants, data.Bodies.Options, race)
    {
        Toughness = cold.Stats?.ScaledToughness ?? 0,
        Strength = cold.Stats?.Strength ?? 50,
        HasStats = cold.Stats is not null,
        Seed = world.Seed,
        CharacterKey = Rng.Key(world.Characters.IdOf(slot)),
    };

    bool Dying(World world, int slot, CharacterCold cold, MedicalState medical) =>
        Context(world, slot, cold) is { } context && SparRules.Dying(medical.Blood, medical.Capacity(context));

    void Heal(World world, int slot, CharacterCold cold, MedicalState medical)
    {
        if (Context(world, slot, cold) is { } context) medical.Heal(context);
    }

    void WatchCare(World world)
    {
        var table = world.Characters;
        for (int i = _care.Count - 1; i >= 0; i--)
        {
            var care = _care[i];
            if (!(care.Rule || _options.KeepSafe) || world.Tick > care.Until || !table.TryResolveNext(care.Who, out int slot)
                || table.Cold(slot) is not { Medical: { Dead: false, Unconscious: true } medical } cold)
            {
                _care.RemoveAt(i);
                continue;
            }

            if (!Dying(world, slot, cold, medical)) continue;
            Heal(world, slot, cold, medical);
            _care.RemoveAt(i);
            SparringMod.Context?.Log($"spar: {cold.Name} healed: bleeding to death after a spar");
        }
    }

    void WatchSweep(World world)
    {
        if (combat is null) { _sweep.Clear(); return; }

        var table = world.Characters;
        for (int i = _sweep.Count - 1; i >= 0; i--)
        {
            var entry = _sweep[i];
            if (world.Tick > entry.Until || Find(entry.Who) is not null || !table.TryResolveNext(entry.Who, out int slot)
                || table.Cold(slot) is not { Medical: { Dead: false } medical } cold)
            {
                _sweep.RemoveAt(i);
                continue;
            }

            if (medical.Unconscious || cold.InCombat || table.Next[slot].Task == (byte)CharacterTask.Attack) continue;
            if (combat.TargetOf(entry.Who.Slot, entry.Who.Generation).Slot < 0 || cold.OrderQueue.Front is not null) continue;

            world.Defer(new StopCommand([entry.Who]) { Tick = world.Tick + 1 });
            Resume(world, entry.Who, entry.Follow, entry.Guard, world.Tick + 2);
        }
    }

    // ---------- the end ----------

    void Finish(World world, Bout bout, End why, string? refusal = null)
    {
        if (bout.IsTeam) { FinishTeams(world, bout, why); return; }

        _bouts.Remove(bout);
        StopKilling(world, bout);
        var table = world.Characters;
        long now = world.Tick;
        var names = (Name(table, bout.A.Id), Name(table, bout.B.Id));
        var shapes = (ShapeOf(table, bout.A), ShapeOf(table, bout.B));

        Release(world, bout, bout.A);
        Release(world, bout, bout.B);

        // Only a knockout is watched. The safety of a spar is the player's setting at the time; that of a prisoner bout is its rule.
        if (why == End.KnockedOut && (bout.Rules is null || SafeOf(bout)))
        {
            AddCare(bout, bout.A, shapes.Item1, now);
            AddCare(bout, bout.B, shapes.Item2, now);
        }

        string length = $"{(now - bout.Started) / (float)TicksPerSecond:0.#} s";
        SparringMod.Context?.Log($"{(bout.Rules is null ? "spar" : $"prisoner bout {bout.Id}")} ended ({why}{(refusal is null ? "" : ": " + refusal)}) after "
            + $"{(bout.Locked ? "0 s" : length)}: {names.Item1} {bout.A.Hits} hits / {bout.A.Damage:0} damage, "
            + $"{names.Item2} {bout.B.Hits} hits / {bout.B.Damage:0} damage");

        if (bout.Rules is null) EndSpar(world, bout, why, names, shapes);
        else EndBout(world, bout, bout.Rules, why, refusal, names, shapes);
    }

    void EndSpar(World world, Bout bout, End why, (string A, string B) names, (SparRules.Shape A, SparRules.Shape B) shapes)
    {
        bool aOut = shapes.A >= SparRules.Shape.Out, bOut = shapes.B >= SparRules.Shape.Out;
        var winner = why is End.KnockedOut or End.Died && aOut != bOut ? aOut ? bout.B.Id : bout.A.Id : CharacterId.None;
        string? line = why switch
        {
            End.KnockedOut when winner.IsNone => $"{names.A} and {names.B} knocked each other out sparring.",
            End.KnockedOut when winner == bout.B.Id => $"{names.B} won the spar against {names.A}.",
            End.KnockedOut => $"{names.A} won the spar against {names.B}.",
            End.TooHurt => $"The spar between {names.A} and {names.B} was stopped before anyone got badly hurt.",
            End.Attacked => $"The spar between {names.A} and {names.B} was broken off: someone else attacked.",
            End.NoContact => $"{names.A} and {names.B} could not reach each other, so the spar ended.",
            _ => null,
        };
        if (line is not null && _options.Announce) world.Post(line);

        Publish();
        PublishApiView(world);
        SparringApi.RaiseEnded(new SparResult(bout.A.Id, bout.B.Id, winner, (SparEndReason)why,
            bout.A.Hits, bout.A.Damage, bout.B.Hits, bout.B.Damage));
    }

    void AddCare(Bout bout, Fighter fighter, SparRules.Shape shape, long now)
    {
        if (shape == SparRules.Shape.Out)
            _care.Add(new Care(fighter.Id, fighter.Lasting, bout.Other(fighter).Id, now + CareTicks, bout.Rules is not null));
    }

    /// <summary>
    /// How a fighter is now. One no longer in the world counts as dead only when its death was reported.
    /// </summary>
    static SparRules.Shape ShapeOf(CharacterTable table, Fighter fighter)
    {
        if (!table.TryResolveNext(fighter.Id, out int slot) || table.Cold(slot)?.Medical is not { } medical)
            return fighter.Dead ? SparRules.Shape.Dead : SparRules.Shape.Fine;
        if (medical.Dead) return SparRules.Shape.Dead;
        if (medical.Unconscious) return SparRules.Shape.Out;
        return TooHurt(medical) ? SparRules.Shape.Hurt : SparRules.Shape.Fine;
    }

    /// <summary>
    /// A fighter is let go: its toggles back, and unless the player gave it a new order, its fight stopped and what it was following resumed. A
    /// prisoner still in its cage was never touched.
    /// </summary>
    void Release(World world, Bout bout, Fighter fighter)
    {
        var table = world.Characters;
        if (fighter.Cell is not null && !fighter.Out) return;
        if (!table.TryResolveNext(fighter.Id, out int slot) || table.Cold(slot) is not { } cold) return;

        long now = world.Tick;
        cold.Orders |= fighter.Cleared & ~CharacterOrders.Jobs;
        if ((fighter.Cleared & CharacterOrders.Hold) != 0) cold.HoldPoint ??= fighter.Hold;
        if ((fighter.Cleared & CharacterOrders.Jobs) != 0)
            world.Defer(new OrdersCommand([fighter.Id], CharacterOrders.Jobs, true) { Tick = now + 1 });

        // Nothing may wait in a prisoner's queue: it would run the day it is free.
        bool other = bout.IsTeam ? HasOtherTeamOrder(cold, bout, fighter) : OtherOrder(cold, fighter, bout.Other(fighter).Id);
        if (!cold.IsPlayer || fighter.Out) cold.OrderQueue.Clear();
        else if (other) return;
        if (cold.Medical is not { Dead: false }) return;

        TaskStart.End(world, slot, TaskEnd.Stopped);
        world.Defer(new StopCommand([fighter.Id]) { Tick = now + 1 });
        Resume(world, fighter.Id, fighter.Follow, fighter.Guard, now + 2);
        _sweep.RemoveAll(s => s.Who == fighter.Id);
        _sweep.Add(new Sweep(fighter.Id, now + SweepTicks, fighter.Follow, fighter.Guard));
    }

    static void Resume(World world, CharacterId who, CharacterId follow, bool guard, long tick)
    {
        if (!follow.IsNone) world.Defer(new FollowOrder([who], follow) { Guard = guard, Tick = tick });
    }

    // ---------- small things ----------

    Bout? Find(CharacterId id)
    {
        foreach (var bout in _bouts)
            if (bout.Of(id) is not null) return bout;
        return null;
    }

    Bout? FindBout(long id)
    {
        foreach (var bout in _bouts)
            if (bout.Rules is not null && bout.Id == id) return bout;
        return null;
    }

    static string Name(CharacterTable table, CharacterId id) =>
        table.TryResolveNext(id, out int slot) && table.Cold(slot) is { } cold ? cold.Name : "someone";

    /// <summary>
    /// Whether Proving Grounds has this character in an arena bout (its public API; null when that mod is not running).
    /// </summary>
    static bool InArena(CharacterId id)
    {
        try { return ArenaBout.Value?.Invoke(id) == true; }
        catch (Exception) { return false; }
    }

    static Func<CharacterId, bool>? FindArenaBout()
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic || assembly.GetName().Name?.Contains("ProvingGrounds", StringComparison.OrdinalIgnoreCase) != true) continue;
            if (assembly.GetType("ProvingGrounds.ProvingGroundsApi") is not { } api) continue;
            if (api.GetMethod("InBout", BindingFlags.Public | BindingFlags.Static, [typeof(CharacterId)]) is { } method)
                return method.CreateDelegate<Func<CharacterId, bool>>();
        }

        return null;
    }

    /// <inheritdoc/>
    public void Hash(ref StateHasher hasher)
    {
        // Not the bout ids: they come from the clock.
        hasher.Add(_bouts.Count);
        foreach (var bout in _bouts)
        {
            HashFighter(ref hasher, bout.A);
            HashFighter(ref hasher, bout.B);
            if (bout.IsTeam)
            {
                hasher.Add(bout.ExtraA.Length);
                hasher.Add(bout.ExtraB.Length);
                foreach (var fighter in bout.ExtraA) HashFighter(ref hasher, fighter);
                foreach (var fighter in bout.ExtraB) HashFighter(ref hasher, fighter);
            }
            hasher.Add(bout.Started);
            hasher.Add(bout.LastContact);
            hasher.Add(bout.Radius);
            hasher.Add(bout.Centre.X);
            hasher.Add(bout.Centre.Z);
            hasher.Add(bout.Waiting ? 1 : 0);
            hasher.Add(bout.KillingSince);
            hasher.Add(bout.NextBlow);
            hasher.Add(bout.Blows);
        }

        hasher.Add(_care.Count);
        hasher.Add(_sweep.Count);
        hasher.Add(_saved.Count);
    }

    static void HashFighter(ref StateHasher hasher, Fighter fighter)
    {
        hasher.Add(fighter.Id.Slot);
        hasher.Add(fighter.Id.Generation);
        hasher.Add(fighter.Hits);
        hasher.Add((fighter.Inside ? 1 : 0) | (fighter.Out ? 2 : 0) | (fighter.Dead ? 4 : 0) | (fighter.Eliminated ? 8 : 0));
    }
}
