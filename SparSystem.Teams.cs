using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Ai;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace SparringMeitou;

internal sealed record TeamSparCommand(CharacterId[] A, CharacterId[] B) : SimCommand;

internal sealed partial class SparSystem
{
    internal const int MaxTeamSize = 8;

    internal static bool ValidTeams(CharacterId[] a, CharacterId[] b) =>
        a.Length is > 0 and <= MaxTeamSize && b.Length is > 0 and <= MaxTeamSize
        && a.Length + b.Length > 2 && a.Concat(b).ToHashSet().Count == a.Length + b.Length
        && !a.Any(id => id.IsNone) && !b.Any(id => id.IsNone);

    void StartTeams(World world, TeamSparCommand command)
    {
        if (!ValidTeams(command.A, command.B)) return;
        var table = world.Characters;
        var a = command.A.Select(id => new Fighter { Id = id }).ToArray();
        var b = command.B.Select(id => new Fighter { Id = id }).ToArray();
        var bout = new Bout
        {
            A = a[0], B = b[0], ExtraA = a[1..], ExtraB = b[1..],
            Started = world.Tick, LastContact = world.Tick, NextOrder = world.Tick + ReorderTicks,
            Radius = _options.Circle,
        };

        // Validate the whole lineup before changing a single fighter.
        foreach (var fighter in bout.Members)
        {
            if (!table.TryResolveNext(fighter.Id, out int slot) || table.Cold(slot) is not { } cold)
            {
                world.Post("The team spar could not start because a fighter is unavailable.");
                return;
            }

            var reason = Refusal(cold) ?? (Find(fighter.Id) is not null ? "already fighting"
                : InArena(fighter.Id) ? "in an arena bout" : null);
            if (reason is null) continue;
            world.Post($"{cold.Name} cannot spar: {reason}.");
            return;
        }

        bout.Centre = table.Next[bout.B.Id.Slot].Position;
        foreach (var fighter in bout.Members) Enter(world, fighter, fighter.Id.Slot);
        _bouts.Add(bout);
        foreach (var fighter in bout.Members) OrderTeamFighter(world, bout, fighter);
        SparringMod.Context?.Log($"team spar started: {a.Length}v{b.Length}, tick {world.Tick}");
    }

    static bool HasOtherTeamOrder(CharacterCold cold, Bout bout, Fighter fighter) =>
        cold.SavedOrders is null && cold.OrderQueue.Front is { } front && front.Owner is not BodyOrders
        && (!bout.Opposes(fighter.Id, front.Target) || !IsOurOrder(front, front.Target));

    static void OrderTeamFighter(World world, Bout bout, Fighter fighter)
    {
        var table = world.Characters;
        var at = table.Next[fighter.Id.Slot].Position;
        Fighter? nearest = null;
        float best = float.PositiveInfinity;
        foreach (var other in bout.Members)
        {
            if (other.Eliminated || !bout.Opposes(fighter, other)) continue;
            float distance = Vector3.DistanceSquared(at, table.Next[other.Id.Slot].Position);
            if (distance >= best) continue;
            best = distance;
            nearest = other;
        }

        if (nearest is null) return;
        Give(world, fighter, Meitou.Data.Gameplay.Ai.TaskType.FocusedMeleeAttack, nearest.Id, default);
        bout.OrderedAt = world.Tick;
    }

    void WatchTeams(World world, Bout bout)
    {
        var table = world.Characters;
        bool standingA = false, standingB = false, hurt = false, carried = false, ordered = false;
        foreach (var fighter in bout.Members)
        {
            if (!table.TryResolveNext(fighter.Id, out int slot) || table.Cold(slot) is not { Medical: { } medical } cold)
            {
                FinishTeams(world, bout, fighter.Dead ? End.Died : End.Gone);
                return;
            }

            if (medical.Dead) { FinishTeams(world, bout, End.Died); return; }
            if (medical.Unconscious)
            {
                if (!fighter.Eliminated)
                {
                    fighter.Eliminated = true;
                    world.Defer(new StopCommand([fighter.Id]) { Tick = world.Tick + 1 });
                    bout.LastContact = world.Tick;
                    bout.Nearest = float.MaxValue;
                }
                if (SafeOf(bout) && Dying(world, slot, cold, medical)) Heal(world, slot, cold, medical);
            }
            if (fighter.Eliminated) continue;

            if (bout.OnA(fighter)) standingA = true;
            else standingB = true;

            carried |= !cold.CarriedBy.IsNone || cold.IsImprisoned;
            hurt |= SafeOf(bout) && TooHurt(medical);
            ordered |= world.Tick > bout.OrderedAt + 1 && HasOtherTeamOrder(cold, bout, fighter);
            WatchCircle(bout, fighter, cold, table.Next[slot].Position);
        }

        if (bout.Attacked) { FinishTeams(world, bout, End.Attacked); return; }
        if (!standingA || !standingB) { FinishTeams(world, bout, End.KnockedOut, standingA == standingB ? null : standingA); return; }
        if (carried) { FinishTeams(world, bout, End.Carried); return; }
        if (hurt) { FinishTeams(world, bout, End.TooHurt); return; }
        if (ordered) { FinishTeams(world, bout, End.Ordered); return; }

        // Progress is measured across opposing teams. Hits also refresh LastContact in the combat observer.
        foreach (var first in bout.Members)
            if (!first.Eliminated && bout.OnA(first))
                foreach (var second in bout.Members)
                    if (!second.Eliminated && !bout.OnA(second))
                        Closer(bout, Vector3.Distance(table.Next[first.Id.Slot].Position, table.Next[second.Id.Slot].Position), world.Tick);

        if (world.Tick - bout.LastContact > NoContactTicks) { FinishTeams(world, bout, End.NoContact); return; }
        if (world.Tick < bout.NextOrder) return;

        bout.NextOrder = world.Tick + ReorderTicks;
        foreach (var fighter in bout.Members)
        {
            if (fighter.Eliminated) continue;
            int slot = fighter.Id.Slot;
            var cold = table.Cold(slot)!;
            var target = cold.OrderQueue.Front?.Target ?? cold.Running?.Target ?? CharacterId.None;
            if (bout.Of(target) is { Eliminated: true } && bout.Opposes(fighter.Id, target))
                OrderTeamFighter(world, bout, fighter);
            else if (!Fighting(table, slot, cold, target))
                OrderTeamFighter(world, bout, fighter);
        }
    }

    void FinishTeams(World world, Bout bout, End reason, bool? teamAWon = null)
    {
        _bouts.Remove(bout);
        foreach (var fighter in bout.Members)
        {
            if (ShapeOf(world.Characters, fighter) == SparRules.Shape.Out)
            {
                var enemies = bout.Members.Where(other => bout.Opposes(fighter, other)).Select(other => other.Id).ToArray();
                _care.Add(new Care(fighter.Id, fighter.Lasting, CharacterId.None, world.Tick + CareTicks, false, enemies));
            }
            Release(world, bout, fighter);
        }

        string line = reason switch
        {
            End.KnockedOut when teamAWon is true => "Team A won the spar.",
            End.KnockedOut when teamAWon is false => "Team B won the spar.",
            End.KnockedOut => "Both teams went down. The spar ended in a draw.",
            End.TooHurt => "The team spar stopped before anyone got badly hurt.",
            End.Attacked => "The team spar ended because someone else attacked.",
            End.NoContact => "The team spar ended because the teams could not reach each other.",
            _ => "The team spar ended.",
        };
        SparringMod.Context?.Log($"team spar ended ({reason})");
        if (_options.Announce) world.Post(line);
    }
}
