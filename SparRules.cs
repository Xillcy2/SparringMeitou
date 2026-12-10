namespace SparringMeitou;

/// <summary>
/// The numbers of a spar, without any game object, so the check program can test them. A body part's health is <c>flesh - stun + rig</c>; the part is
/// destroyed (a vital one kills, a limb can be cut off) below <c>-max</c>.
/// </summary>
internal static class SparRules
{
    /// <summary>
    /// A blow never takes a part further than this share of the way from zero to destroyed.
    /// </summary>
    internal const float BlowFloor = 0.9f;

    /// <summary>
    /// The spar stops when a part is this far from zero towards destroyed: below the blow limit, so the stop always comes first.
    /// </summary>
    internal const float StopFloor = 0.75f;

    /// <summary>
    /// Blood at or under this share of the character's capacity (below zero) counts as bleeding to death; death comes at minus the whole capacity.
    /// </summary>
    internal const float DyingBlood = -0.5f;

    /// <summary>
    /// World units in a metre.
    /// </summary>
    internal const float Metre = 10;

    /// <summary>
    /// The smallest and largest circle, in metres from its middle. A smaller one leaves two fighters no room to stand apart.
    /// </summary>
    internal const float SmallestCircle = 2, LargestCircle = 30;

    /// <summary>
    /// A fighter further outside the circle than this (world units) was thrown or carried out: it walks back in and is not pulled.
    /// </summary>
    internal const float ThrownOut = 30;

    /// <summary>
    /// A fighter this little (world units, 2 mm) over the edge is on it. One pulled to the edge can end a rounding error outside it; pulling that
    /// one again could bring it no nearer, and it would lose its whole step instead.
    /// </summary>
    internal const float OnTheEdge = 0.02f;

    /// <summary>
    /// How a fighter is when a bout ends, from best to worst.
    /// </summary>
    internal enum Shape : byte { Fine, Hurt, Out, Dead }

    /// <summary>
    /// How much health a blow may take from a part: never negative.
    /// </summary>
    internal static float Room(float flesh, float stun, float rig, float maxHp) => MathF.Max(0, flesh - stun + rig + maxHp * BlowFloor);

    /// <summary>
    /// Whether a part is hurt enough to stop the spar.
    /// </summary>
    internal static bool TooHurt(float flesh, float stun, float rig, float maxHp) => maxHp > 0 && flesh - stun + rig <= -maxHp * StopFloor;

    /// <summary>
    /// Whether this much blood means the character is bleeding to death.
    /// </summary>
    internal static bool Dying(float blood, float capacity) => capacity > 0 && blood <= capacity * DyingBlood;

    /// <summary>
    /// The share of a blow that lands: the damage setting, cut further when the blow as a whole would pass <paramref name="room"/>. The blow's sum is
    /// an upper limit of what it does to the part it strikes: armour and toughness only take away.
    /// </summary>
    internal static float Scale(float blowSum, int damagePercent, bool safe, float room)
    {
        float scale = Math.Clamp(damagePercent, 0, 100) / 100f;
        if (!safe || blowSum <= 0) return scale;
        float landing = blowSum * scale;
        return landing > room ? MathF.Max(0, room / blowSum) : scale;
    }

    /// <summary>
    /// How much harder than a normal blow the finishing blow number <paramref name="blow"/> (from 1) of a fight to the death is: each is harder than
    /// the one before, so that a weak fighter's fists or a heavy armour cannot keep it going.
    /// </summary>
    internal static float FinishingScale(int blow) => Math.Max(1, blow);

    /// <summary>
    /// The circle setting in world units: 0 for none.
    /// </summary>
    internal static float CircleUnits(float metres) => metres > 0 ? Math.Clamp(metres, SmallestCircle, LargestCircle) * Metre : 0;

    /// <summary>
    /// The distance on the ground.
    /// </summary>
    internal static float Flat(float x, float z, float toX, float toZ) => MathF.Sqrt((toX - x) * (toX - x) + (toZ - z) * (toZ - z));

    /// <summary>
    /// Whether a fighter at (x, z) counts as in the circle: one that was in stays in until it is thrown out; one that was not must step inside.
    /// </summary>
    internal static bool InCircle(float x, float z, float centreX, float centreZ, float radius, bool wasIn) =>
        Flat(centreX, centreZ, x, z) <= (wasIn ? radius + ThrownOut : radius);

    /// <summary>
    /// The point on the edge of the circle nearest a fighter that stepped just outside it; false for one inside it, or thrown out.
    /// </summary>
    internal static bool PullIn(float x, float z, float centreX, float centreZ, float radius, out float edgeX, out float edgeZ)
    {
        (edgeX, edgeZ) = (x, z);
        float distance = Flat(centreX, centreZ, x, z);
        if (!(distance > radius + OnTheEdge) || distance > radius + ThrownOut) return false;

        edgeX = centreX + (x - centreX) * (radius / distance);
        edgeZ = centreZ + (z - centreZ) * (radius / distance);
        return true;
    }

    /// <summary>
    /// Who won by how the two are: 1 for the first, 2 for the second, 0 for nobody (both alike).
    /// </summary>
    internal static int Winner(Shape first, Shape second) => first == second ? 0 : first < second ? 1 : 2;
}
