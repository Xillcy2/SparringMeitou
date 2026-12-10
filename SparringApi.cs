using System.Numerics;
using Meitou.Simulation;

namespace SparringMeitou;

/// <summary>
/// Why a spar or a prisoner bout ended. Members are append-only across API versions. The last two are only for prisoner bouts.
/// </summary>
public enum SparEndReason : byte
{
    KnockedOut, Died, TooHurt, Carried, Attacked, Ordered, Stopped, NoContact, Gone, Replaced,

    /// <summary>The bout's time limit passed (API 2).</summary>
    TimeUp,

    /// <summary>The bout never started: <see cref="PrisonerBoutResult.Refusal"/> says why (API 2).</summary>
    Refused,
}

/// <summary>Immutable totals for a completed spar. Hits and damage are counted per attacker.</summary>
public sealed record SparResult(CharacterId A, CharacterId B, CharacterId Winner, SparEndReason Reason,
    int AHits, float ADamage, int BHits, float BDamage);

/// <summary>
/// The rules of a prisoner bout (API 2). Every one has a default, so <c>new PrisonerBoutRules()</c> is a safe bout to a knockout with both
/// prisoners put back afterwards.
/// </summary>
public sealed record PrisonerBoutRules
{
    /// <summary>
    /// The bout goes on until one of them is dead: a knockout does not end it, the one still standing goes over and kills the other. Turns
    /// <see cref="KeepSafe"/> off. False: it ends at the first knockout.
    /// </summary>
    public bool ToTheDeath { get; init; }

    /// <summary>
    /// Nobody dies or loses a limb: blows are held back, the bout stops before a serious injury (the other one wins), and one who is bleeding to
    /// death after a knockout is healed. Off: a bout to a knockout can still kill by accident. It does not follow the player's setting.
    /// </summary>
    public bool KeepSafe { get; init; } = true;

    /// <summary>How much of a normal blow lands, 10 to 100; null: the player's setting.</summary>
    public int? DamagePercent { get; init; }

    /// <summary>How much of the usual combat and toughness experience the two get, 0 to 100; null: the player's setting.</summary>
    public int? ExperiencePercent { get; init; }

    /// <summary>
    /// How far from the middle of the circle the fighters may go, in metres (2 to 30). 0: no circle, and a prisoner walks out of its cage to fight.
    /// With a circle a prisoner is put straight into it, and a player character walks there first; its opponent stays locked up until then.
    /// </summary>
    public float CircleRadius { get; init; }

    /// <summary>
    /// The middle of the circle (world position). Null: where the player character stands. Two prisoners with a circle need one. Its height picks
    /// the floor, so it must be that floor's (within about a metre): take it from something standing there, such as a character. The bout is
    /// refused when nobody can stand there.
    /// </summary>
    public Vector3? CircleCentre { get; init; }

    /// <summary>
    /// The longest the fight may take, in seconds of game time at normal speed, from when the cages open; 0: no limit. It does not cut short a
    /// killing already begun.
    /// </summary>
    public int TimeLimitSeconds { get; init; }

    /// <summary>The living prisoners go straight back into their own cages, with the sentence they had. False: they are left where they are, free.</summary>
    public bool ReturnPrisoners { get; init; } = true;

    /// <summary>Show the player a message with the result; null: the player's setting.</summary>
    public bool? Announce { get; init; }

    /// <summary>Anything you like (at most 200 characters): it comes back in the result, also after a save and load.</summary>
    public string Tag { get; init; } = "";

    /// <summary>The longest <see cref="Tag"/>.</summary>
    public const int LongestTag = 200;

    /// <summary>What is wrong with these rules; null when nothing is.</summary>
    public string? Problem()
    {
        if (DamagePercent is < 10 or > 100) return "the damage must be 10 to 100 percent";
        if (ExperiencePercent is < 0 or > 100) return "the experience must be 0 to 100 percent";
        if (!float.IsFinite(CircleRadius) || CircleRadius != 0 && CircleRadius is < SparRules.SmallestCircle or > SparRules.LargestCircle)
            return "the circle must be 0 (none) or 2 to 30 metres";
        if (CircleCentre is { } c && !(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z))) return "the middle of the circle is not a place";
        if (CircleCentre is not null && CircleRadius == 0) return "a middle without a circle: give the circle a size";
        if (TimeLimitSeconds < 0) return "the time limit cannot be negative";
        if (Tag is null || Tag.Length > LongestTag) return "the tag is too long";
        return null;
    }
}

/// <summary>How a fighter was when its bout ended (API 2). Members are append-only.</summary>
public enum BoutFate : byte
{
    /// <summary>Not known: the character was no longer in the world. Not a death.</summary>
    Unknown,

    /// <summary>Alive and awake.</summary>
    Standing,

    /// <summary>Alive, knocked out.</summary>
    KnockedOut,

    /// <summary>Dead.</summary>
    Dead,
}

/// <summary>
/// One fighter of a finished prisoner bout (API 2).
/// </summary>
/// <param name="Who">The character; None for one that was not found again after a save was loaded (its fate is then Unknown).</param>
/// <param name="WasPrisoner">It was in a cage when the bout was asked for.</param>
/// <param name="Fate">How it was when the bout ended.</param>
/// <param name="InCage">It is in a cage now: put back, or never let out.</param>
/// <param name="Killer">Who killed it; None when it is not dead, or nobody did (it bled to death).</param>
/// <param name="Hits">The blows it landed on its opponent, the finishing ones too.</param>
/// <param name="Damage">The damage those blows did.</param>
public sealed record BoutFighterResult(CharacterId Who, bool WasPrisoner, BoutFate Fate, bool InCage, CharacterId Killer, int Hits, float Damage)
{
    /// <summary>It was alive when the bout ended. False for <see cref="BoutFate.Unknown"/> too: check <see cref="Fate"/> to tell them apart.</summary>
    public bool Lived => Fate is BoutFate.Standing or BoutFate.KnockedOut;
}

/// <summary>
/// The end of a prisoner bout (API 2).
/// </summary>
/// <param name="Id">The id <see cref="SparringApi.StartPrisonerBout"/> gave.</param>
/// <param name="Rules">The rules it was fought by, with your <see cref="PrisonerBoutRules.Tag"/>.</param>
/// <param name="Reason">Why it ended.</param>
/// <param name="Refusal">Why it never started, for <see cref="SparEndReason.Refused"/>; else null.</param>
/// <param name="Winner">
/// Who won: only for KnockedOut, Died and TooHurt, and only when the other one is worse off (None when both are out, or both dead).
/// </param>
/// <param name="Seconds">How long they fought, in seconds of game time at normal speed, from when the cages opened.</param>
/// <param name="A">The first fighter.</param>
/// <param name="B">The second fighter.</param>
public sealed record PrisonerBoutResult(long Id, PrisonerBoutRules Rules, SparEndReason Reason, string? Refusal, CharacterId Winner,
    float Seconds, BoutFighterResult A, BoutFighterResult B);

/// <summary>
/// Start a prisoner bout (API 2), for a mod's own tick system: <c>world.Defer(new PrisonerBoutCommand(SparringApi.NewBoutId(), a, b, rules)
/// { Tick = world.Tick + 1 })</c>. Everywhere else use <see cref="SparringApi.StartPrisonerBout"/>. An id already in use is ignored.
/// </summary>
public sealed record PrisonerBoutCommand(long Id, CharacterId A, CharacterId B, PrisonerBoutRules Rules) : SimCommand;

/// <summary>
/// End a prisoner bout early (API 2): the prisoners go back by its rules and the result says Stopped.
/// </summary>
public sealed record StopPrisonerBoutCommand(long Id) : SimCommand;

/// <summary>
/// API for other Meitou mods. Either declare this mod as a dependency and use the types directly, or find the class by reflection (see README.txt).
/// Every method may be called from any thread and reads what the simulation published at its last tick. Both events are raised on the simulation
/// thread, in a serial step: a handler must not touch the interface and must not change the world directly (defer a command instead).
/// </summary>
public static class SparringApi
{
    /// <summary>API contract version. Members are only added and existing meanings are not changed. 2 added the prisoner bouts.</summary>
    public const int Version = 2;

    /// <summary>Raised on the simulation thread after a one-on-one spar ends. Subscribers must not throw or access UI-only state.</summary>
    public static event Action<SparResult>? SparEnded;

    /// <summary>
    /// Raised on the simulation thread once for every prisoner bout that was accepted, whatever ended it (API 2). A bout running when the game is
    /// saved goes on after that save is loaded, with the same id. Loading another save drops the bouts of the game before it without a result.
    /// </summary>
    public static event Action<PrisonerBoutResult>? PrisonerBoutEnded;

    /// <summary>Whether both current character ids can spar. The reason is null on success, otherwise a short refusal reason.</summary>
    public static bool CanSpar(CharacterId a, CharacterId b, out string? reason) => SparSystem.CanSpar(a, b, out reason);

    /// <summary>Whether this exact character id is currently in a spar (not a prisoner bout).</summary>
    public static bool IsSparring(CharacterId who) => !who.IsNone && View.Opponents.ContainsKey(who);

    /// <summary>An opposing fighter’s exact character id, or CharacterId.None when not sparring.</summary>
    public static CharacterId OpponentOf(CharacterId who) => View.Opponents.TryGetValue(who, out var other) ? other : CharacterId.None;

    /// <summary>
    /// True for a hit between opposing fighters in the same spar. Use this to exclude spar damage from friendly-fire records. False in a prisoner bout.
    /// </summary>
    public static bool IsSparHit(CharacterId attacker, CharacterId victim) =>
        !attacker.IsNone && !victim.IsNone && View.IsSparHit(attacker, victim);

    /// <summary>
    /// Whether a prisoner bout between these two could start by these rules (API 2): each is one of the player's characters or a prisoner in one
    /// of the player's cages, at least one is a prisoner, and neither is down, carried, an animal or fighting already. The place of the circle is
    /// checked only when the bout starts.
    /// </summary>
    public static bool CanStartPrisonerBout(CharacterId a, CharacterId b, PrisonerBoutRules? rules, out string? reason) =>
        SparSystem.CanStartPrisonerBout(a, b, rules ?? new PrisonerBoutRules(), out reason);

    /// <summary>
    /// Asks for a prisoner bout (API 2); null rules: the defaults. Returns its id, or 0 with the reason when it cannot start. It starts at the next
    /// tick, where everything is checked again: if it cannot start after all, the result says <see cref="SparEndReason.Refused"/> and why.
    /// </summary>
    public static long StartPrisonerBout(CharacterId a, CharacterId b, PrisonerBoutRules? rules, out string? reason)
    {
        rules ??= new PrisonerBoutRules();
        if (!SparSystem.CanStartPrisonerBout(a, b, rules, out reason)) return 0;
        if (SparringMod.Context is not { } context) { reason = "Sparring is not running"; return 0; }

        long id = NewBoutId();
        context.Enqueue(new PrisonerBoutCommand(id, a, b, rules) { Tick = context.Tick + 1 });
        return id;
    }

    /// <summary>Ends a prisoner bout early (API 2); nothing for an id that is not running.</summary>
    public static void StopPrisonerBout(long id)
    {
        if (SparringMod.Context is { } context) context.Enqueue(new StopPrisonerBoutCommand(id) { Tick = context.Tick + 1 });
    }

    /// <summary>A new bout id for <see cref="PrisonerBoutCommand"/> (API 2): never 0 and never given before, in other sessions either.</summary>
    public static long NewBoutId() => Interlocked.Increment(ref s_lastId);

    /// <summary>Whether this prisoner bout has started (or waits for its player character to reach the circle) and not ended (API 2).</summary>
    public static bool IsPrisonerBoutRunning(long id) => View.Running.Contains(id);

    /// <summary>The character this one is in a prisoner bout with, or CharacterId.None (API 2).</summary>
    public static CharacterId PrisonerBoutOpponentOf(CharacterId who) =>
        View.BoutOpponents.TryGetValue(who, out var other) ? other : CharacterId.None;

    // The clock keeps ids of different sessions apart. They name a bout to the mod that asked for it; nothing in the simulation depends on them.
    static long s_lastId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000;

    internal static void RaiseEnded(SparResult result)
    {
        foreach (var handler in SparEnded?.GetInvocationList() ?? [])
        {
            try { ((Action<SparResult>)handler)(result); }
            catch (Exception e) { SparringMod.Context?.LogError($"SparEnded subscriber failed ({e.GetType().Name}: {e.Message})"); }
        }
    }

    internal static void RaiseEnded(PrisonerBoutResult result)
    {
        foreach (var handler in PrisonerBoutEnded?.GetInvocationList() ?? [])
        {
            try { ((Action<PrisonerBoutResult>)handler)(result); }
            catch (Exception e) { SparringMod.Context?.LogError($"PrisonerBoutEnded subscriber failed ({e.GetType().Name}: {e.Message})"); }
        }
    }

    static SparSystem.SparApiView View => SparSystem.Current?.ApiView ?? SparSystem.SparApiView.Empty;
}
