using System.Numerics;
using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Locks;

namespace SparringMeitou;

/// <summary>
/// The sparring circle: a fighter that has stepped in is held inside it. It is pulled back to the edge after each thing that can carry it out: the
/// tick's steps (in <see cref="Move"/>, before the animations look at how far it really went, so it does not run on the spot) and the steps its
/// attack, dodge and stumble animations take (in <see cref="Act"/>). Only its place on the ground changes: its fight, its order and its path stay.
/// </summary>
internal sealed partial class SparSystem
{
    /// <summary>
    /// How far apart in height (world units) two places on one floor may be.
    /// </summary>
    const float SameFloor = 15;

    /// <summary>
    /// How far down (world units), besides a 45-degree slope, a pull may take a fighter, and how far from level a prisoner is put when there is a
    /// choice. Furniture cuts holes in a building's floor, and the game takes the ground under it (9 to 11 down in The Hub's bar) as a place to stand.
    /// </summary>
    const float Level = 4;

    /// <summary>
    /// A fighter held in a circle.
    /// </summary>
    readonly record struct Ring(CharacterId Who, Vector3 Centre, float Radius);

    volatile Ring[] _rings = [];

    /// <inheritdoc/>
    public void Move(World world, Partition partition) => HoldIn(world, partition);

    /// <inheritdoc/>
    public void Act(World world, Partition partition, EffectBuffer effects) => HoldIn(world, partition);

    void HoldIn(World world, Partition partition)
    {
        foreach (var ring in _rings)
            if (ring.Who.Slot >= partition.Start && ring.Who.Slot < partition.End) HoldIn(world, ring);
    }

    /// <summary>
    /// Pulls one fighter back to the edge. A pull goes along the walls as the game's own steps do and ends only on ground one can stand on; where that
    /// cannot be, the fighter stays where it was before this tick.
    /// </summary>
    static void HoldIn(World world, in Ring ring)
    {
        var table = world.Characters;
        int slot = ring.Who.Slot;
        ref var next = ref table.Next[slot];
        if (!next.Alive || next.Generation != ring.Who.Generation || table.Cold(slot) is not { } cold || !OnItsFeet(cold)) return;

        var at = next.Position;
        var centre = ring.Centre;
        if (!SparRules.PullIn(at.X, at.Z, centre.X, centre.Z, ring.Radius, out float x, out float z)) return;

        if (PullTo(world.Walkability, at, centre, new Vector2(x, z), CombatSteering.Radius(cold)) is { } to)
        {
            next.Position = to;
            return;
        }

        ref readonly var before = ref table.Previous[slot];
        if (before.Alive && before.Generation == next.Generation
            && SparRules.Flat(before.Position.X, before.Position.Z, centre.X, centre.Z) < SparRules.Flat(at.X, at.Z, centre.X, centre.Z))
            next.Position = before.Position;
    }

    /// <summary>
    /// Where a pull from <paramref name="at"/> to the edge ends; null when it would bring the fighter no nearer, or end where nobody can stand, on
    /// another floor or down a hole in this one.
    /// </summary>
    internal static Vector3? PullTo(IWalkability walk, Vector3 at, Vector3 centre, Vector2 edge, float body)
    {
        var step = walk.Slide(at, new Vector2(edge.X - at.X, edge.Y - at.Z), body);
        float x = at.X + step.X, z = at.Z + step.Y;
        if (SparRules.Flat(x, z, centre.X, centre.Z) >= SparRules.Flat(at.X, at.Z, centre.X, centre.Z)) return null;
        if (!walk.TryStand(x, z, at.Y, out float y) || MathF.Abs(y - at.Y) > SameFloor || at.Y - y > Level + step.Length()) return null;
        return new Vector3(x, y, z);
    }

    /// <summary>
    /// Standing and free to move by itself: not down, carried, thrown as a ragdoll, or in a cage or bed.
    /// </summary>
    static bool OnItsFeet(CharacterCold cold) => !CharacterFacts.Down(cold) && cold.InSomething == HeldState.None && cold.ModHold is null;

    /// <summary>
    /// Whether the fighter is in the circle now, from where this tick left it.
    /// </summary>
    static void WatchCircle(Bout bout, Fighter fighter, CharacterCold cold, Vector3 at)
    {
        if (bout.Radius > 0)
            fighter.Inside = OnItsFeet(cold) && SparRules.InCircle(at.X, at.Z, bout.Centre.X, bout.Centre.Z, bout.Radius, fighter.Inside);
    }

    /// <summary>
    /// A place in the circle to put or send a fighter, on the side <paramref name="towards"/> points to: the first of eight directions, from that one
    /// on, with nothing between it and the middle and ground to stand on, level with the middle if any is; else the middle.
    /// </summary>
    static Vector3 Corner(World world, Bout bout, Vector2 towards, CharacterCold cold) =>
        Corner(world.Walkability, bout.Centre, bout.Radius, towards, CombatSteering.Radius(cold));

    internal static Vector3 Corner(IWalkability walk, Vector3 centre, float radius, Vector2 towards, float body)
    {
        float reach = radius * 0.6f;
        var first = towards.LengthSquared() > 1e-4f ? Vector2.Normalize(towards) : Vector2.UnitX;
        for (int k = 0; k < 16; k++)
        {
            // Straight, then 45 degrees to one side, to the other, 90 and so on: first only level ground, then any on this floor.
            float turn = (k % 8 + 1) / 2 * (k % 2 == 0 ? -1 : 1) * (MathF.PI / 4);
            var way = Vector2.Transform(first, Matrix3x2.CreateRotation(turn)) * reach;
            var made = walk.Slide(centre, way, body);
            if ((made - way).Length() > 1) continue;
            if (walk.TryStand(centre.X + way.X, centre.Z + way.Y, centre.Y, out float y) && MathF.Abs(y - centre.Y) <= (k < 8 ? Level : SameFloor))
                return new Vector3(centre.X + way.X, y, centre.Z + way.Y);
        }

        return centre;
    }
}
