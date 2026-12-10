using System.Numerics;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Carriers;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Movement;

namespace SparringMeitou;

/// <summary>
/// The prisoner bouts other mods start (<see cref="SparringApi"/>). A prisoner is never free without an order: it stays in its cage until its
/// opponent is in place, is ordered to fight the moment it is let out, and goes straight back at the end.
/// </summary>
internal sealed partial class SparSystem
{
    const string AlreadyFighting = "already fighting", BadlyHurt = "too badly hurt", SameTwice = "choose two different characters";

    /// <summary>
    /// The clip of the game's own killing of a captive, how long it takes, and when in it the blow lands (<c>CaptiveSettings</c>).
    /// </summary>
    const string KillingClip = "chop down static";
    const int ClipTicks = 45, BlowTicks = 25;

    /// <summary>
    /// The one still standing has this long to finish a knocked-out opponent, and this many blows; else both live and the bout ends as a knockout.
    /// </summary>
    const int KillingTicks = 60 * TicksPerSecond, MostBlows = 20;

    /// <summary>
    /// How near (world units) the one still standing must be to strike; once there, it may be half as far again.
    /// </summary>
    const float StrikeReach = 25;

    /// <summary>
    /// What holds the striking fighter still: an NPC standing there has no order its AI would respect.
    /// </summary>
    static readonly CarrierId Striker = CarrierId.Of("SparringMeitou", 1);

    // ---------- who may fight ----------

    /// <summary>
    /// The player's own cage a character is locked in; null for anyone else.
    /// </summary>
    static Fixture? PlayersCage(World world, CharacterCold cold) =>
        cold.IsImprisoned && cold.InWhat is { } id && world.Fixtures.Find(id) is { } cage && IsPlayers(world, cage) ? cage : null;

    static bool IsPlayers(World world, Fixture cage)
    {
        int player = world.Player.Faction;
        return player >= 0 && cage.Kind == FixtureKind.Cage && (cage.Owner == player || world.Fixtures.OwnsBuilding(cage.Building, player));
    }

    static string? BoutRefusal(World world, CharacterCold cold, bool safe)
    {
        if (Unfit(cold) is { } unfit) return unfit;
        if (cold.IsImprisoned ? PlayersCage(world, cold) is null : !cold.IsPlayer)
            return cold.IsImprisoned ? "not in one of your cages" : "not your prisoner";
        return safe && TooHurt(cold.Medical!) ? BadlyHurt : null;
    }

    static string? PairRefusal(PrisonerBoutRules rules, bool firstCaged, bool secondCaged)
    {
        if (!firstCaged && !secondCaged) return "neither is a prisoner";
        return firstCaged && secondCaged && rules is { CircleRadius: > 0, CircleCentre: null }
            ? "a circle for two prisoners needs a middle" : null;
    }

    // ---------- start ----------

    void StartPrisoners(World world, PrisonerBoutCommand start)
    {
        if (start.Id == 0 || FindBout(start.Id) is not null || _saved.Any(s => s.Rules is not null && s.Id == start.Id))
        {
            SparringMod.Context?.LogError($"a prisoner bout was asked for with the id {start.Id}, which is 0 or in use: ignored");
            return;
        }

        var rules = start.Rules;
        var fighters = (A: new Fighter { Id = start.A }, B: new Fighter { Id = start.B });
        if (StartRefusal(world, start, out int a, out int b, out var centre) is { } why)
        {
            SparringMod.Context?.Log($"prisoner bout {start.Id} refused: {why}");
            RaiseBout(world, start.Id, rules, End.Refused, why, CharacterId.None, 0, fighters.A, fighters.B);
            return;
        }

        long now = world.Tick;
        var bout = new Bout
        {
            A = fighters.A, B = fighters.B, Id = start.Id, Rules = rules, Waiting = true,
            Started = now, LastContact = now, NextOrder = now, Radius = rules.CircleRadius * SparRules.Metre, Centre = centre,
        };
        Enter(world, bout.A, a);
        Enter(world, bout.B, b);
        _bouts.Add(bout);
        SparringMod.Context?.Log($"prisoner bout {bout.Id}: {Name(world.Characters, start.A)} ({start.A}) and {Name(world.Characters, start.B)} ({start.B}), "
            + $"{(bout.ToTheDeath ? "to the death" : "to a knockout")}, circle {rules.CircleRadius:0.#} m, tick {now}");
    }

    string? StartRefusal(World world, PrisonerBoutCommand start, out int a, out int b, out Vector3 centre)
    {
        var rules = start.Rules;
        var table = world.Characters;
        (a, b, centre) = (-1, -1, default);
        if (rules.Problem() is { } problem) return problem;
        if (rules.ToTheDeath && combat is null) return "this world has no combat";
        if (start.A == start.B) return SameTwice;
        if (!table.TryResolveNext(start.A, out a) || !table.TryResolveNext(start.B, out b)
            || table.Cold(a) is not { } ca || table.Cold(b) is not { } cb)
            return "a fighter is not in the world";
        if (Find(start.A) is not null || Find(start.B) is not null) return AlreadyFighting;   // first: a prisoner in a bout is in no cage

        bool safe = rules is { KeepSafe: true, ToTheDeath: false };
        if (BoutRefusal(world, ca, safe) is { } whyA) return $"{ca.Name}: {whyA}";
        if (BoutRefusal(world, cb, safe) is { } whyB) return $"{cb.Name}: {whyB}";
        if (InArena(start.A) || InArena(start.B)) return "in an arena bout";
        if (PairRefusal(rules, ca.IsImprisoned, cb.IsImprisoned) is { } pair) return pair;

        centre = rules.CircleCentre ?? table.Next[ca.IsImprisoned ? b : a].Position;
        if (rules.CircleRadius <= 0)
            return NoWayOut(world, ca) ?? NoWayOut(world, cb);
        if (!world.Walkability.TryStand(centre.X, centre.Z, centre.Y, out float ground)) return "nobody can stand in the middle of the circle (or its height is not the floor's)";
        centre.Y = ground;
        return null;
    }

    static string? NoWayOut(World world, CharacterCold cold) =>
        PlayersCage(world, cold) is { } cage && FixtureRegistry.ExitSpot(cage) is null ? $"{cold.Name}: the cage has no way out, so give the bout a circle" : null;

    /// <summary>
    /// Notes a fighter for a bout; a prisoner is not touched until its cage opens.
    /// </summary>
    static void Enter(World world, Fighter fighter, int slot)
    {
        var cold = world.Characters.Cold(slot)!;
        fighter.Lasting = world.LastingIds.GetOrGive(fighter.Id);
        if (cold.IsImprisoned) fighter.Cell = CellOf(cold);
        else Prepare(world, cold, fighter);
    }

    static Cell CellOf(CharacterCold cold) => new(cold.InWhat!, cold.SentenceStart, cold.SentenceLength, cold.Kidnapped);

    // ---------- before the cages open ----------

    /// <summary>
    /// The cages are shut while a player's character walks to the circle.
    /// </summary>
    void WatchLocked(World world, Bout bout, int a, CharacterCold ca, int b, CharacterCold cb)
    {
        if ((Unready(world, bout, bout.A, ca) ?? Unready(world, bout, bout.B, cb)) is { } why) { Finish(world, bout, End.Refused, why); return; }
        if (bout.Attacked) { Finish(world, bout, End.Attacked); return; }

        // At most one of the two is free: the other one is a prisoner.
        var (walker, slot, cold) = bout.A.Cell is null ? (bout.A, a, ca) : (bout.B, b, cb);
        if (walker.Cell is not null || bout.Radius <= 0) { OpenCages(world, bout, a, ca, b, cb); return; }

        long now = world.Tick;
        var at = world.Characters.Next[slot].Position;
        float distance = SparRules.Flat(at.X, at.Z, bout.Centre.X, bout.Centre.Z);
        if (distance <= bout.Radius && MathF.Abs(at.Y - bout.Centre.Y) <= SameFloor) { OpenCages(world, bout, a, ca, b, cb); return; }

        if (walker.Walk is not null && OtherOrder(cold, walker, bout.Other(walker).Id)) { Finish(world, bout, End.Ordered); return; }
        Closer(bout, distance, now);
        if (now - bout.LastContact > NoContactTicks) { Finish(world, bout, End.NoContact); return; }
        if (now < bout.NextOrder || walker.Walk is not null && cold.OrderQueue.Front is not null) return;

        bout.NextOrder = now + ReorderTicks;
        var place = Corner(world, bout, new Vector2(at.X - bout.Centre.X, at.Z - bout.Centre.Z), cold);
        if (!GiveWalk(world, walker, cold, place)) Finish(world, bout, End.Refused, $"{cold.Name} cannot get to the circle");
    }

    static bool GiveWalk(World world, Fighter fighter, CharacterCold cold, Vector3 place)
    {
        if (!Give(world, fighter, TaskType.MoveCusOrdered, null, place)) return false;

        fighter.Walk = cold.OrderQueue.Front;
        return true;
    }

    string? Unready(World world, Bout bout, Fighter fighter, CharacterCold cold)
    {
        if (BoutRefusal(world, cold, SafeOf(bout)) is { } why) return $"{cold.Name}: {why}";
        return fighter.Cell?.Cage == (cold.IsImprisoned ? cold.InWhat : null)
            ? null : $"{cold.Name}: {(fighter.Cell is null ? "imprisoned" : "no longer in the same cage")}";
    }

    /// <summary>
    /// Lets the prisoners out and starts the fight. In a circle a prisoner is put straight in, across from its opponent; else it comes out at the
    /// front of its cage.
    /// </summary>
    void OpenCages(World world, Bout bout, int a, CharacterCold ca, int b, CharacterCold cb)
    {
        long now = world.Tick;
        var table = world.Characters;
        bout.Waiting = false;
        bout.Started = bout.LastContact = now;
        bout.NextOrder = now + PrisonerReorderTicks;
        bout.Nearest = float.MaxValue;

        var atA = table.Next[a].Position;
        var atB = table.Next[b].Position;
        var middle = bout.Centre;
        var towardsA = bout.B.Cell is null ? new Vector2(middle.X - atB.X, middle.Z - atB.Z) : Vector2.UnitX;
        var towardsB = bout.A.Cell is null ? new Vector2(middle.X - atA.X, middle.Z - atA.Z) : -Vector2.UnitX;
        if (!LetOut(world, bout, bout.A, a, ca, towardsA) || !LetOut(world, bout, bout.B, b, cb, towardsB))
        {
            Finish(world, bout, End.Refused, "a cage would not open");
            return;
        }

        Order(world, bout, bout.A);
        Order(world, bout, bout.B);
    }

    static bool LetOut(World world, Bout bout, Fighter fighter, int slot, CharacterCold cold, Vector2 towards)
    {
        if (fighter.Cell is null) return true;

        fighter.Cell = CellOf(cold);
        if (!world.Fixtures.Release(world, fighter.Id)) return false;

        fighter.Out = true;
        cold.OrderQueue.Clear();   // what it was told before it was locked up, or in its cage
        Prepare(world, cold, fighter);
        if (bout.Radius <= 0) return true;

        var place = Corner(world, bout, towards, cold);
        var facing = new Vector2(bout.Centre.X - place.X, bout.Centre.Z - place.Z);
        world.Characters.Place(slot, place, facing.LengthSquared() > 1e-4f ? MathF.Atan2(facing.X, facing.Y) : 0);
        TaskStart.Step(world.Characters, slot, CharacterTask.Idle);
        return true;
    }

    // ---------- to the death ----------

    /// <summary>
    /// One or both are knocked out in a fight to the death. The one still standing walks over and strikes (<see cref="Strike"/>); while both are down,
    /// whoever gets up first does. If the one knocked out wakes before that, the fight goes on.
    /// </summary>
    void WatchKilling(World world, Bout bout, int a, CharacterCold ca, int b, CharacterCold cb)
    {
        long now = world.Tick;
        if (bout.KillingSince < 0) bout.KillingSince = now;
        if (now - bout.KillingSince > KillingTicks || bout.Blows >= MostBlows) { Finish(world, bout, End.KnockedOut); return; }

        bool aDown = ca.Medical!.Unconscious, bDown = cb.Medical!.Unconscious;
        if (aDown && bDown) { DropKiller(world, bout); return; }

        var (killer, slot, cold, down) = aDown ? (bout.B, b, cb, a) : (bout.A, a, ca, b);
        if (!ReferenceEquals(bout.Killer, killer))
        {
            DropKiller(world, bout);
            bout.Killer = killer;
            bout.NextOrder = now;
        }

        if (OtherOrder(cold, killer, bout.Other(killer).Id)) { Finish(world, bout, End.Ordered); return; }
        if (CharacterFacts.GettingUp(cold, now)) return;

        var table = world.Characters;
        var at = table.Next[slot].Position;
        var body = table.Next[down].Position;
        float reach = bout.Striking ? StrikeReach * 1.5f : StrikeReach;
        if (SparRules.Flat(at.X, at.Z, body.X, body.Z) <= reach && MathF.Abs(at.Y - body.Y) <= SameFloor)
        {
            if (!bout.Striking) BeginStriking(world, bout, killer, slot, cold);
            return;
        }

        if (bout.Striking) DropHold(bout, cold);
        if (now < bout.NextOrder || killer.Walk is not null && cold.OrderQueue.Front is not null) return;

        bout.NextOrder = now + PrisonerReorderTicks;
        GiveWalk(world, killer, cold, body);
    }

    static void BeginStriking(World world, Bout bout, Fighter killer, int slot, CharacterCold cold)
    {
        killer.Walk = null;
        cold.OrderQueue.Clear();
        TaskStart.End(world, slot, TaskEnd.Stopped);
        TaskStart.Stand(world.Characters, slot);
        cold.ModHold ??= new CharacterHold(Striker);
        bout.Striking = true;
        bout.NextBlow = world.Tick + BlowTicks;
    }

    /// <summary>
    /// The killing clip and, once in each, its blow: the game's own killing of a captive (<see cref="Meitou.Simulation.Combat.CombatSystem.Execute"/>),
    /// which no block or dodge stops. The game decides whether it kills; <see cref="HitLanding"/> makes each one harder. Serial (the second step).
    /// </summary>
    void Strike(World world, Bout bout)
    {
        var table = world.Characters;
        if (combat is null || bout.Killer is not { } killer
            || !table.TryResolveNext(killer.Id, out int slot) || table.Cold(slot) is not { Medical.Incapacitated: false } cold
            || !table.TryResolveNext(bout.Other(killer).Id, out int down)
            || table.Cold(down) is not { Medical: { Dead: false, Unconscious: true } } body || !body.CarriedBy.IsNone)
            return;

        var to = table.Next[down].Position - table.Next[slot].Position;
        if (to.X * to.X + to.Z * to.Z > 1e-4f) table.Next[slot].Yaw = MathF.Atan2(to.X, to.Z);
        cold.ModClip = new ModClip(KillingClip, world.Tick);
        if (world.Tick < bout.NextBlow) return;

        bout.NextBlow = world.Tick + ClipTicks;
        bout.Blows++;
        combat.Execute(world, slot, down, bout.Blows);
    }

    /// <summary>
    /// Both are on their feet again before anyone was killed.
    /// </summary>
    static void BackToFighting(World world, Bout bout)
    {
        StopKilling(world, bout);
        bout.LastContact = bout.NextOrder = world.Tick;
        bout.Nearest = float.MaxValue;
    }

    static void StopKilling(World world, Bout bout)
    {
        DropKiller(world, bout);
        bout.KillingSince = -1;
        bout.Blows = 0;
    }

    static void DropKiller(World world, Bout bout)
    {
        if (bout.Killer is not { } killer) return;

        if (world.Characters.TryResolveNext(killer.Id, out int slot) && world.Characters.Cold(slot) is { } cold) DropHold(bout, cold);
        killer.Walk = null;
        bout.Striking = false;
        bout.Killer = null;
    }

    static void DropHold(Bout bout, CharacterCold cold)
    {
        bout.Striking = false;
        if (cold.ModHold?.By == Striker) cold.ModHold = null;
        if (cold.ModClip is { Name: KillingClip }) cold.ModClip = null;
    }

    // ---------- the end ----------

    void EndBout(World world, Bout bout, PrisonerBoutRules rules, End why, string? refusal, (string A, string B) names,
        (SparRules.Shape A, SparRules.Shape B) shapes)
    {
        var table = world.Characters;
        float seconds = bout.Locked || why == End.Refused ? 0 : (world.Tick - bout.Started) / (float)TicksPerSecond;
        var fates = (A: FateOf(table, bout.A, shapes.A), B: FateOf(table, bout.B, shapes.B));
        int won = why is End.KnockedOut or End.Died or End.TooHurt && fates.A != BoutFate.Unknown && fates.B != BoutFate.Unknown
            ? SparRules.Winner(shapes.A, shapes.B) : 0;

        PutBack(world, bout, bout.A);
        PutBack(world, bout, bout.B);

        if (rules.Announce ?? _options.Announce)
        {
            var (winner, loser) = won == 2 ? (names.B, names.A) : (names.A, names.B);
            var (first, last) = won == 2 ? (bout.B, bout.A) : (bout.A, bout.B);
            string? line = why switch
            {
                End.Died when won != 0 && last.Dead && last.Killer == first.Id => $"{winner} killed {loser} in their bout.",
                End.Died when won != 0 => $"{loser} died in the bout against {winner}.",
                End.Died when shapes.A == shapes.B => $"{names.A} and {names.B} both died in their bout.",
                End.KnockedOut when won == 0 => $"{names.A} and {names.B} knocked each other out in their bout.",
                End.KnockedOut when rules.ToTheDeath => $"{winner} won the bout, but could not kill {loser}.",
                End.KnockedOut => $"{winner} won the bout against {loser}.",
                End.TooHurt when won != 0 => $"{winner} won the bout: {loser} was too badly hurt to go on.",
                End.TooHurt => $"The bout between {names.A} and {names.B} was stopped: both are badly hurt.",
                End.TimeUp => $"Time is up: nobody won the bout between {names.A} and {names.B}.",
                End.Attacked => $"The bout between {names.A} and {names.B} was broken off: someone else attacked.",
                End.NoContact => $"{names.A} and {names.B} could not reach each other, so the bout ended.",
                End.Refused => $"The bout between {names.A} and {names.B} could not start ({refusal}).",
                _ => null,
            };
            if (line is not null) world.Post(line);
        }

        Publish();
        PublishApiView(world);
        var winnerId = won switch { 1 => bout.A.Id, 2 => bout.B.Id, _ => CharacterId.None };
        RaiseBout(world, bout.Id, rules, why, refusal, winnerId, seconds, bout.A, bout.B, fates);
    }

    void RaiseBout(World world, long id, PrisonerBoutRules rules, End why, string? refusal, CharacterId winner, float seconds,
        Fighter a, Fighter b, (BoutFate A, BoutFate B)? fates = null)
    {
        var table = world.Characters;
        fates ??= (FateOf(table, a, ShapeOf(table, a)), FateOf(table, b, ShapeOf(table, b)));
        SparringApi.RaiseEnded(new PrisonerBoutResult(id, rules, (SparEndReason)why, refusal, winner, seconds,
            ResultOf(table, a, fates.Value.A), ResultOf(table, b, fates.Value.B)));
    }

    static BoutFate FateOf(CharacterTable table, Fighter fighter, SparRules.Shape shape) => shape switch
    {
        SparRules.Shape.Dead => BoutFate.Dead,
        _ when !table.TryResolveNext(fighter.Id, out _) => BoutFate.Unknown,
        SparRules.Shape.Out => BoutFate.KnockedOut,
        _ => BoutFate.Standing,
    };

    static BoutFighterResult ResultOf(CharacterTable table, Fighter fighter, BoutFate fate)
    {
        bool caged = table.TryResolveNext(fighter.Id, out int slot) && table.Cold(slot) is { IsImprisoned: true };

        // A bout refused at its start noted nobody: one in a cage then is in it still.
        bool prisoner = fighter.Cell is not null || caged && fighter.Lasting.IsNone;
        return new BoutFighterResult(fighter.Id, prisoner, fate, caged, fate == BoutFate.Dead ? fighter.Killer : CharacterId.None,
            fighter.Hits, fighter.Damage);
    }

    /// <summary>
    /// Locks a living prisoner up again in its own cage, with the sentence it had (locking up starts a new one). The player is always told when that
    /// cannot be done, as it is then free.
    /// </summary>
    static void PutBack(World world, Bout bout, Fighter fighter)
    {
        if (!fighter.Out || fighter.Cell is not { } cell || bout.Rules is not { ReturnPrisoners: true }) return;

        var table = world.Characters;
        if (!table.TryResolveNext(fighter.Id, out int slot) || table.Cold(slot) is not { IsImprisoned: false, Medical.Dead: false } cold) return;

        if (world.Fixtures.Find(cell.Cage) is { } cage && IsPlayers(world, cage) && world.Fixtures.Imprison(world, fighter.Id, cage))
        {
            cold.SentenceStart = cell.SentenceStart;
            cold.SentenceLength = cell.SentenceLength;
            cold.Kidnapped = cell.Kidnapped;
            return;
        }

        SparringMod.Context?.Log($"prisoner bout {bout.Id}: {cold.Name} could not be put back in {cell.Cage}");
        if (cold.CarriedBy.IsNone) world.Post($"{cold.Name} could not be put back in the cage and is loose.");
    }
}
