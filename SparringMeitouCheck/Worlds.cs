using System.Numerics;
using System.Reflection;
using Meitou.Data.Gameplay.Ai;
using Meitou.Simulation;
using Meitou.Simulation.Combat;
using Meitou.Simulation.Locks;
using Meitou.Simulation.Player;
using SparringMeitou;

namespace SparringMeitouCheck;

/// <summary>
/// Whole spars and prisoner bouts in a real world without a window (<see cref="Bench"/>). Each check that something does not happen has a control
/// in which it does.
/// </summary>
static class Worlds
{
    static readonly SparOptions Defaults = new(50, 100, 0, true, true);
    static readonly PrisonerBoutRules Deadly = new() { ToTheDeath = true, DamagePercent = 100 };
    const int Long = 12000;

    internal static void Run(Action<string, bool, string> check, string? only)
    {
        foreach (var (name, test) in new (string, Action<Action<string, bool, string>>)[]
                 {
                     ("spar", Spar), ("teams", TeamSpars), ("circle", Circle), ("footwork", Footwork), ("experience", Experience), ("body", BodyOrder), ("orders", PlayerOrder),
                     ("walk", WalkIn), ("knockout", Knockout), ("death", Death), ("doubleko", BothDown), ("refusals", Refusals), ("stop", Stopping),
                     ("outside", Outside), ("limits", Limits), ("loose", Loose), ("cagegone", CageGone), ("law", Law), ("save", Saving), ("realsave", RealSave), ("threads", Threads),
                 })
        {
            if (only is not null && only != name) continue;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Console.WriteLine($"-- {name}");
            try { test(check); }
            catch (Exception e) { check($"{name} ran without an error", false, e.ToString()); }
            Console.WriteLine($"   ({watch.Elapsed.TotalSeconds:0.0} s)");
        }
    }

    // ---------- spars ----------

    static void Spar(Action<string, bool, string> check)
    {
        using var bench = new Bench(Defaults);
        var (a, b) = (bench.Player(1000, 1000), bench.Player(1030, 1000));
        bench.Run(5);
        check("the API says the two can spar", SparringApi.CanSpar(a, b, out var why), why ?? "");
        bench.Send(new SparCommand(a, b) { Tick = bench.Next });
        bench.Run(30);
        check("the API sees the spar, and no prisoner bout", SparringApi.IsSparring(a) && SparringApi.OpponentOf(a) == b
            && SparringApi.PrisonerBoutOpponentOf(a).IsNone, "");
        bench.Until(() => bench.SparResults.Count > 0, Long);
        check("a spar without a circle ends in one knockout", bench.SparResults is [{ Reason: SparEndReason.KnockedOut, AHits: > 0, BHits: > 0 }],
            string.Join(" ", bench.SparResults));
        check("both live, one message", bench.Alive(a) && bench.Alive(b) && bench.Messages.Count(m => m.Contains("won the spar")) == 1,
            string.Join(" | ", bench.Messages));
        check("their toggles are back", (bench.Cold(a).Orders & CharacterOrders.Block) == 0 && bench.BoutResults.Count == 0, "");
    }

    static void TeamSpars(Action<string, bool, string> check)
    {
        foreach (var (sizeA, sizeB) in new[] { (2, 1), (2, 2), (3, 3) })
        {
            using var bench = new Bench(Defaults);
            var a = Enumerable.Range(0, sizeA).Select(i => bench.Player(1000, 1000 + i * 40)).ToArray();
            var b = Enumerable.Range(0, sizeB).Select(i => bench.Player(1030, 1000 + i * 40)).ToArray();
            var line = $"{sizeA}v{sizeB}";
            bench.Run(5);
            bench.Send(new TeamSparCommand(a, [a[0], .. b]) { Tick = bench.Next });
            bench.Run(2);
            check($"{line}: an overlapping roster is refused without starting anyone", !a.Concat(b).Any(SparringApi.IsSparring), "");

            bench.Send(new TeamSparCommand(a, b) { Tick = bench.Next });
            bench.Run(10);
            check($"{line}: every fighter is registered", a.Concat(b).All(SparringApi.IsSparring), "");
            check($"{line}: all cross-team hits count and teammates' hits do not",
                a.All(first => b.All(second => SparringApi.IsSparHit(first, second) && SparringApi.IsSparHit(second, first)))
                && a.All(first => a.All(second => !SparringApi.IsSparHit(first, second))), "");

            bench.Send(new DebugKnockOut([a[0]], 60) { Tick = bench.Next });
            bench.Run(40);
            check($"{line}: the first knockout leaves the match running", bench.Cold(a[0]).Medical!.Unconscious
                && a.Concat(b).All(SparringApi.IsSparring) && !bench.Messages.Any(m => m.Contains("won the spar")), "");
            check($"{line}: opponents retarget away from the eliminated fighter",
                b.All(id => bench.Cold(id).OrderQueue.Front?.Target != a[0] && bench.Cold(id).Running?.Target != a[0]), "");

            using var saved = new MemoryStream();
            bench.Spars.Write(saved);
            saved.Position = 0;
            var decoded = new SparSystem();
            decoded.Read(saved);
            check($"{line}: save data records the rosters and which fighters are out",
                decoded.SavedBouts is [{ A.Eliminated: true } bout]
                && bout.ExtraA.Length == sizeA - 1 && bout.ExtraB.Length == sizeB - 1 && bout.ExtraA.All(f => !f.Eliminated) && !bout.B.Eliminated, "");

            if (sizeB == 2)
            {
                Forget(bench);
                saved.Position = 0;
                bench.Spars.Read(saved);
                bench.Spars.Ready(bench.World, true);
                bench.Run(2);
                check("2v2: the match resumes after loading the saved team data",
                    a.Concat(b).All(SparringApi.IsSparring) && bench.Spars.SavedBouts.Count == 0, "");
            }

            bench.Send(new DebugWake([a[0]]) { Tick = bench.Next });
            bench.Run(3);
            bench.Send(new DebugKnockOut(a[1..], 60) { Tick = bench.Next });
            bench.Run(5);
            check($"{line}: the last knockout ends the match even if the first fighter woke up",
                !bench.Cold(a[0]).Medical!.Unconscious && !a.Concat(b).Any(SparringApi.IsSparring)
                && bench.Messages.Count(m => m == "Team B won the spar.") == 1, string.Join(" | ", bench.Messages));
        }

        using var combat = new Bench(Defaults);
        var first = new[] { combat.Player(1000, 1000), combat.Player(1000, 1060) };
        var second = new[] { combat.Player(1030, 1000), combat.Player(1030, 1060) };
        combat.Run(5);
        combat.Send(new TeamSparCommand(first, second) { Tick = combat.Next });
        combat.Run(240);
        using var fought = new MemoryStream();
        combat.Spars.Write(fought);
        fought.Position = 0;
        var snapshot = new SparSystem();
        snapshot.Read(fought);
        check("2v2: both teams land real melee hits",
            snapshot.SavedBouts is [var active] && active.A.Hits + active.ExtraA.Sum(f => f.Hits) > 0
            && active.B.Hits + active.ExtraB.Sum(f => f.Hits) > 0, string.Join(" | ", combat.Messages));
        combat.Send(new DebugKnockOut([.. first, .. second], 60) { Tick = combat.Next });
        combat.Run(5);
        check("2v2: a simultaneous team knockout is a draw",
            combat.Messages.Contains("Both teams went down. The spar ended in a draw."), string.Join(" | ", combat.Messages));
    }

    static void Circle(Action<string, bool, string> check)
    {
        foreach (float metres in (ReadOnlySpan<float>)[2, 4])
        {
            float radius = SparRules.CircleUnits(metres);
            float free = Roam(radius, false, out _, out _);
            float held = Roam(radius, true, out var result, out float after);
            check($"control: the same fight not held leaves a {metres:0} m circle", free > radius + 1, $"furthest {free / 10:0.00} m");
            check($"a {metres:0} m circle holds both to the last tick", held <= radius + 0.05f, $"furthest {held / 10:0.000} m");
            check($"they still fight in a {metres:0} m circle", result is { Reason: SparEndReason.KnockedOut, AHits: > 2, BHits: > 2 }, $"{result}");
            check("after the spar nothing holds them", after > radius + 20, $"walked to {after / 10:0.0} m");
        }
    }

    /// <summary>
    /// The furthest either fighter was from the middle after both were in, and how far one then walks. Not <paramref name="hold"/>: from the moment
    /// both are in, the circle is made too wide to hold anyone (the control).
    /// </summary>
    static float Roam(float radius, bool hold, out SparResult? result, out float after)
    {
        using var bench = new Bench(Defaults with { Circle = radius });
        var (a, b) = (bench.Player(1000, 1000), bench.Player(1120, 1000));
        bench.Run(5);
        var middle = bench.At(b);
        bench.Send(new SparCommand(a, b) { Tick = bench.Next });
        bool aIn = false, bIn = false;
        float furthest = 0;
        bench.Until(() => bench.SparResults.Count > 0, Long, () =>
        {
            if (bench.SparResults.Count > 0) return;
            aIn |= bench.From(a, middle) <= radius;
            bIn |= aIn && bench.From(b, middle) <= radius;
            if (!aIn || !bIn) return;
            if (!hold) Widen(bench);
            foreach (var who in (ReadOnlySpan<CharacterId>)[a, b])
                if (!bench.Cold(who).Medical!.Unconscious) furthest = MathF.Max(furthest, bench.From(who, middle));
        });
        result = bench.SparResults.FirstOrDefault();
        var up = bench.Cold(a).Medical!.Unconscious ? b : a;
        bench.Run(60);
        bench.Send(new MoveOrder([up], middle + new Vector3(200, 0, 0)) { Tick = bench.Next });
        bench.Run(300);
        after = bench.From(up, middle);
        return furthest;
    }

    /// <summary>
    /// How fast a fighter's walking animation plays against how fast it really moved, on the ticks it is held at the edge (world units a second).
    /// </summary>
    static void Footwork(Action<string, bool, string> check)
    {
        float radius = SparRules.CircleUnits(2);
        using var bench = new Bench(Defaults with { Circle = radius });
        var (a, b) = (bench.Player(1000, 1000), bench.Player(1120, 1000));
        bench.Run(5);
        var middle = bench.At(b);
        bench.Send(new SparCommand(a, b) { Tick = bench.Next });
        var last = new Dictionary<CharacterId, Vector3>();
        int held = 0, sliding = 0;
        float worst = 0, sum = 0;
        bench.Until(() => bench.SparResults.Count > 0, Long, () =>
        {
            foreach (var who in (ReadOnlySpan<CharacterId>)[a, b])
            {
                var at = bench.At(who);
                if (last.TryGetValue(who, out var from) && bench.SparResults.Count == 0 && bench.From(who, middle) >= radius - 0.02f
                    && bench.Cold(who) is { Medical.Unconscious: false, Animation: { SpeedCount: > 0 } anim })
                {
                    float plays = MathF.Abs(anim.Speeds[(anim.SpeedCount - 1) % anim.Speeds.Length]);
                    float moved = SparRules.Flat(from.X, from.Z, at.X, at.Z) / bench.World.TickSeconds;
                    float over = MathF.Max(0, plays - moved);
                    held++;
                    sum += over;
                    worst = MathF.Max(worst, over);
                    if (over > 5) sliding++;
                }

                last[who] = at;
            }
        });
        check("held at the edge, they do not walk on the spot", held > 500 && sliding == 0,
            $"{held} ticks at the edge, {sliding} with the steps more than 0.5 m/s too fast (worst {worst / 10:0.00} m/s, mean {sum / Math.Max(1, held) / 10:0.000} m/s)");
    }

    const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    static System.Collections.IList Bouts(Bench bench) => (System.Collections.IList)typeof(SparSystem).GetField("_bouts", Any)!.GetValue(bench.Spars)!;

    static void Widen(Bench bench)
    {
        foreach (var bout in Bouts(bench)) bout.GetType().GetField("Radius", Any)!.SetValue(bout, 100000f);
    }

    static void Experience(Action<string, bool, string> check)
    {
        var (full, fullTough) = Trained(100);
        var (half, _) = Trained(50);
        var (none, noneTough) = Trained(0);
        check("control: at 100% a spar trains", full > 0.01f && fullTough > 0.0001f, $"skills +{full:0.0000}, toughness +{fullTough:0.0000}");
        check("at 50% it trains less", half > 0 && half < full * 0.75f, $"+{half:0.0000} against +{full:0.0000}");
        check("at 0% it trains nothing", none <= 0.00001f && noneTough <= 0.00001f, $"skills +{none:0.000000}, toughness +{noneTough:0.000000}");
    }

    static (float Skills, float Toughness) Trained(int percent)
    {
        using var bench = new Bench(Defaults with { ExperiencePercent = percent });
        var (a, b) = (bench.Player(1000, 1000), bench.Player(1030, 1000));
        bench.Run(5);
        float skills = bench.Skills(a) + bench.Skills(b);
        float tough = bench.Cold(a).Stats!.Toughness + bench.Cold(b).Stats!.Toughness;
        bench.Send(new SparCommand(a, b) { Tick = bench.Next });
        bench.Until(() => bench.SparResults.Count > 0, Long);
        return (bench.Skills(a) + bench.Skills(b) - skills, bench.Cold(a).Stats!.Toughness + bench.Cold(b).Stats!.Toughness - tough);
    }

    /// <summary>
    /// The game gives a body its own orders, which stand in front of the spar's for a while. Both are given as late in a tick as the game gives
    /// them, so Sparring looks at the queue with them in front: a stumble (someone hit outside a fight), and getting up (someone hurt who stands
    /// again), the second by the game's own code.
    /// </summary>
    static void BodyOrder(Action<string, bool, string> check)
    {
        foreach (bool stumble in (ReadOnlySpan<bool>)[true, false])
        {
            using var bench = new Bench(Defaults);
            var (a, b) = (bench.Player(1000, 1000), bench.Player(1300, 1000));
            bench.Run(5);
            bench.Send(new SparCommand(a, b) { Tick = bench.Next });
            bench.Run(15);
            OrderEntry? front = null;
            if (!stumble)
            {
                // As when a hurt fighter stands up again: the get-up takes a moment, and the event is what the game's own pass answers.
                bench.Cold(a).GettingUpUntil = bench.World.Tick + 40;
                typeof(CharacterCold).GetProperty("BodyEvents", Any)!.SetValue(bench.Cold(a), BodyEvents.StoodUp);
            }

            bench.RunWith(world =>
            {
                if (stumble)
                {
                    bench.Cold(a).StaggeredUntil = world.Tick + 40;
                    typeof(BodyOrders).GetMethod("Stumble", Any)!.Invoke(bench.Combat.GetType().GetFields(Any).Select(f => f.GetValue(bench.Combat))
                        .Concat(bench.Combat.GetType().GetProperties(Any).Where(p => p.PropertyType == typeof(BodyOrders)).Select(p => p.GetValue(bench.Combat)))
                        .OfType<BodyOrders>().First(), [world, a.Slot]);
                }

                front = bench.Cold(a).OrderQueue.Front;
            });
            string what = stumble ? "to stumble" : "to get up";
            check($"control: Sparring looks while the game's own order {what} is in front", front is { Owner: BodyOrders }, $"{front?.Row}");
            check("it does not end the spar", bench.SparResults.Count == 0 && SparringApi.IsSparring(a), string.Join(" ", bench.SparResults));
            bench.Until(() => bench.SparResults.Count > 0, Long);
            check("and the spar goes on to a knockout", bench.SparResults is [{ Reason: SparEndReason.KnockedOut }], string.Join(" ", bench.SparResults));
        }
    }

    static void PlayerOrder(Action<string, bool, string> check)
    {
        foreach (float circle in (ReadOnlySpan<float>)[0, 30])
        {
            using var bench = new Bench(Defaults with { Circle = circle });
            var (a, b) = (bench.Player(1000, 1000), bench.Player(1060, 1000));
            bench.Run(5);
            bench.Cold(a).Orders |= CharacterOrders.Block | CharacterOrders.Hold;
            bench.Send(new SparCommand(a, b) { Tick = bench.Next });
            bench.Run(200);
            check("a fighter's Block and Hold are off during the spar", (bench.Cold(a).Orders & (CharacterOrders.Block | CharacterOrders.Hold)) == 0
                && SparringApi.IsSparring(a), "");
            bench.Send(new MoveOrder([a], new Vector3(1000, 150, 1300)) { Tick = bench.Next });
            bench.Run(5);
            check($"the player's own order ends the spar (circle {circle / 10:0} m)", bench.SparResults is [{ Reason: SparEndReason.Ordered }],
                string.Join(" ", bench.SparResults));
            check("Block and Hold are on again", (bench.Cold(a).Orders & (CharacterOrders.Block | CharacterOrders.Hold)) == (CharacterOrders.Block | CharacterOrders.Hold), "");
        }
    }

    // ---------- prisoner bouts ----------

    static long Ask(Bench bench, CharacterId a, CharacterId b, PrisonerBoutRules rules)
    {
        long id = SparringApi.NewBoutId();
        bench.Send(new PrisonerBoutCommand(id, a, b, rules) { Tick = bench.Next });
        return id;
    }

    static (CharacterId Who, Fixture Cage) Prisoner(Bench bench, string name, float x, float z, float skill = 40, bool exit = true)
    {
        var who = bench.Stranger(x, z + 40, skill);
        var cage = exit ? bench.Cage(x, z) : bench.MadeUpCage(name, x, z, exit: false);
        bench.Run(1);
        if (!bench.Lock(who, cage)) throw new InvalidOperationException("the bench could not lock up a prisoner");
        var cold = bench.Cold(who);
        (cold.SentenceStart, cold.SentenceLength, cold.Kidnapped) = (12.5, 77, true);
        return (who, cage);
    }

    static bool Back(Bench bench, CharacterId who, Fixture cage)
    {
        var cold = bench.Cold(who);
        return cold.IsImprisoned && cold.InWhat == cage.Id && cage.Occupant == who && cage.Lock!.Locked
            && cold.SentenceStart == 12.5 && cold.SentenceLength == 77 && cold.Kidnapped && cold.OrderQueue.Count == 0 && cold.ModHold is null;
    }

    static void WalkIn(Action<string, bool, string> check)
    {
        using var bench = new Bench(Defaults);
        var a = bench.Player(1000, 1000);
        var (b, cage) = Prisoner(bench, "cage", 1500, 1000);
        var middle = new Vector3(1300, 150, 1000);
        bench.Run(5);
        var rules = new PrisonerBoutRules { CircleRadius = 4, CircleCentre = middle, Tag = "my tag" };
        check("the API says the bout can start", SparringApi.CanStartPrisonerBout(a, b, rules, out var why), why ?? "");
        long id = Ask(bench, a, b, rules);
        bench.Run(30);
        check("while the player's character walks, the cage stays shut", bench.Cold(b).IsImprisoned && cage.Lock!.Locked
            && SparringApi.IsPrisonerBoutRunning(id) && SparringApi.PrisonerBoutOpponentOf(b) == a && !SparringApi.IsSparring(a), "");
        int opened = bench.Until(() => !bench.Cold(b).IsImprisoned, 3000);
        check("it opens when that character is in the circle", opened > 0 && bench.From(a, middle) <= 40.1f && bench.From(b, middle) <= 40.1f,
            $"after {opened} ticks: {bench.From(a, middle) / 10:0.0} m and {bench.From(b, middle) / 10:0.0} m from the middle, "
            + $"{Vector3.Distance(bench.At(a), bench.At(b)) / 10:0.0} m apart");
        check("they do not start on top of each other", Vector3.Distance(bench.At(a), bench.At(b)) > 15, "");
        float furthest = 0;
        bench.Until(() => bench.BoutResults.Count > 0, Long, () =>
        {
            if (bench.BoutResults.Count > 0) return;
            foreach (var who in (ReadOnlySpan<CharacterId>)[a, b])
                if (!bench.Cold(who).Medical!.Unconscious) furthest = MathF.Max(furthest, bench.From(who, middle));
        });
        var result = bench.BoutResults.SingleOrDefault();
        check("the circle holds the prisoner and the player's character", furthest <= 40.05f, $"furthest {furthest / 10:0.000} m");
        check("one result, with the id and the tag", result is { Reason: SparEndReason.KnockedOut, Rules.Tag: "my tag", Refusal: null, Seconds: > 1 } && result.Id == id,
            $"{result}");
        check("it says who was the prisoner, and that both lived", result is { A: { WasPrisoner: false, Lived: true, InCage: false }, B: { WasPrisoner: true, Lived: true, InCage: true } }, "");
        check("the prisoner is back in its cage with its sentence", Back(bench, b, cage), "");
        check("nothing is running any more", !SparringApi.IsPrisonerBoutRunning(id) && SparringApi.PrisonerBoutOpponentOf(b).IsNone, "");
    }

    static void Knockout(Action<string, bool, string> check)
    {
        foreach (bool circle in (ReadOnlySpan<bool>)[false, true])
        {
            using var bench = new Bench(Defaults);
            bench.Player(1000, 2000);
            var (a, cageA) = Prisoner(bench, "one", 1000, 1000, 60);
            var (b, cageB) = Prisoner(bench, "two", 1100, 1000, 30);
            bench.Run(5);
            string kind = circle ? "in a circle" : "from their cages";
            var rules = circle ? new PrisonerBoutRules { CircleRadius = 5, CircleCentre = new Vector3(1050, 150, 1200) } : new PrisonerBoutRules();
            Ask(bench, a, b, rules);
            bench.Run(3);
            check($"two prisoners {kind}: both are out and ordered at once", !bench.Cold(a).IsImprisoned && !bench.Cold(b).IsImprisoned
                && bench.Cold(a).OrderQueue.Front is { Row: TaskType.FocusedMeleeAttack } && bench.Cold(b).OrderQueue.Front is { Row: TaskType.FocusedMeleeAttack },
                $"{bench.Cold(a).OrderQueue.Front?.Row} {bench.Cold(b).OrderQueue.Front?.Row}");
            int unordered = 0, worst = 0;
            bench.Until(() => bench.BoutResults.Count > 0, Long, () =>
            {
                bool free = bench.BoutResults.Count == 0 && (Unordered(bench, a) || Unordered(bench, b));
                unordered = free ? unordered + 1 : 0;
                worst = Math.Max(worst, unordered);
            });
            check("they are never left without an order for long", worst <= 5, $"longest {worst} ticks");
            check("the better one wins by a knockout and both live", bench.BoutResults is [{ Reason: SparEndReason.KnockedOut, A.Lived: true, B.Lived: true, A.Hits: > 0 } r]
                && r.Winner == a, string.Join(" ", bench.BoutResults));
            check("both are back with their sentences", Back(bench, a, cageA) && Back(bench, b, cageB), "");
            bench.Run(300);
            check("and stay there", bench.Cold(a).IsImprisoned && bench.Cold(b).IsImprisoned, "");
        }
    }

    static bool Unordered(Bench bench, CharacterId who) =>
        bench.Cold(who) is { Medical.Unconscious: false, IsImprisoned: false } cold && cold.OrderQueue.Front is null && !cold.InCombat;

    static void Death(Action<string, bool, string> check)
    {
        // Two prisoners, and then the player's character against a weak and against a strong one.
        foreach (int kind in (ReadOnlySpan<int>)[0, 1, 2])
        {
            using var bench = new Bench(Defaults);
            var mine = bench.Player(1000, 1200, kind == 2 ? 5 : 60);
            var (b, cageB) = Prisoner(bench, "two", 1100, 1000, kind == 2 ? 70 : 20);
            var (a, cageA) = kind == 0 ? Prisoner(bench, "one", 1000, 1000, 60) : (mine, null!);
            bench.Run(5);
            var rules = Deadly with { CircleRadius = 5, CircleCentre = new Vector3(1050, 150, 1200) };
            Ask(bench, a, b, rules);
            bool downFirst = false, clip = false;
            int down = 0;
            bench.Until(() => bench.BoutResults.Count > 0, Long, () =>
            {
                if (bench.BoutResults.Count > 0) return;
                if (bench.Cold(a).Medical!.Unconscious || bench.Cold(b).Medical!.Unconscious) { downFirst = true; down++; }
                clip |= bench.Cold(a).ModClip is not null || bench.Cold(b).ModClip is not null;
            });
            var result = bench.BoutResults.SingleOrDefault();
            string who = kind switch { 0 => "two prisoners", 1 => "my fighter wins", _ => "my fighter loses" };
            var (winner, loser) = kind == 2 ? (result?.B, result?.A) : (result?.A, result?.B);
            check($"to the death ({who}): it ends with one death", result is { Reason: SparEndReason.Died } && winner is { Lived: true, Fate: BoutFate.Standing }
                && loser is { Lived: false, Fate: BoutFate.Dead }, $"{result}");
            check("the result's winner and killer are the one still standing", result is not null && result.Winner == winner!.Who && loser!.Killer == winner.Who, "");
            check("the world agrees", loser is not null && !bench.Alive(loser.Who) && bench.Alive(winner!.Who), "");
            check("the knockout came first, then the killing clip", downFirst && clip, $"{down} ticks from the knockout to the death");
            bench.Run(5);
            check("nothing holds the winner any more", winner is not null && bench.Cold(winner.Who) is { ModHold: null, ModClip: null }, "");
            if (kind == 0) check("the living prisoner is back", Back(bench, a, cageA), "");
            if (kind == 2) check("the prisoner who won is back", Back(bench, b, cageB), "");
            check("a dead prisoner is not put in a cage", kind == 2 || cageB.Occupant.IsNone, "");
            check("one message says who killed whom", bench.Messages.Count(m => m.Contains("killed")) == 1, string.Join(" | ", bench.Messages));
        }
    }

    static void BothDown(Action<string, bool, string> check)
    {
        using var bench = new Bench(Defaults);
        bench.Player(1000, 2000);
        var (a, _) = Prisoner(bench, "one", 1000, 1000);
        var (b, _) = Prisoner(bench, "two", 1100, 1000);
        bench.Run(5);
        Ask(bench, a, b, Deadly with { CircleRadius = 5, CircleCentre = new Vector3(1050, 150, 1200) });
        bench.Run(60);
        bench.Send(new DebugKnockOut([a, b], 60) { Tick = bench.Next });
        bench.Run(90);
        check("both down in a fight to the death: it waits, nobody is hurt", bench.BoutResults.Count == 0 && bench.Cold(a).Medical!.Unconscious
            && bench.Cold(b).Medical!.Unconscious && bench.Alive(a) && bench.Alive(b), string.Join(" ", bench.BoutResults));
        bench.Send(new DebugWake([b]) { Tick = bench.Next });
        bench.Until(() => bench.BoutResults.Count > 0, Long);
        check("the first one up finishes it", bench.BoutResults is [{ Reason: SparEndReason.Died, A.Fate: BoutFate.Dead, B.Lived: true } r] && r.Winner == b,
            string.Join(" ", bench.BoutResults));

        using var again = new Bench(Defaults);
        again.Player(1000, 2000);
        var (c, cageC) = Prisoner(again, "one", 1000, 1000);
        var (d, cageD) = Prisoner(again, "two", 1100, 1000);
        again.Run(5);
        Ask(again, c, d, Deadly with { CircleRadius = 5, CircleCentre = new Vector3(1050, 150, 1200) });
        again.Run(60);
        again.Send(new DebugKnockOut([c, d], 600) { Tick = again.Next });
        again.Run(60);
        // Nobody can finish it: after a minute both live.
        again.Until(() => again.BoutResults.Count > 0, 2400, () =>
        {
            if (again.World.Tick % 300 == 0) again.Send(new DebugKnockOut([c, d], 600) { Tick = again.Next });
        });
        check("with nobody up for a minute it ends as a knockout without a winner, and no death is claimed",
            again.BoutResults is [{ Reason: SparEndReason.KnockedOut, A.Fate: BoutFate.KnockedOut, B.Fate: BoutFate.KnockedOut, Winner.IsNone: true }],
            string.Join(" ", again.BoutResults));
        check("and both go back", Back(again, c, cageC) && Back(again, d, cageD), "");
    }

    static void Refusals(Action<string, bool, string> check)
    {
        using var bench = new Bench(Defaults);
        var (mine, mine2) = (bench.Player(1000, 1200), bench.Player(1050, 1200));
        var free = bench.Stranger(1200, 1200);
        var (a, _) = Prisoner(bench, "one", 1000, 1000);
        var (b, _) = Prisoner(bench, "two", 1100, 1000);
        var (walled, _) = Prisoner(bench, "walled", 1200, 1000, exit: false);
        var theirs = bench.Stranger(1300, 1000);
        bench.Lock(theirs, bench.MadeUpCage("theirs", 1300, 1000, owner: bench.Cold(theirs).Faction));
        bench.Run(5);
        var circle = new PrisonerBoutRules { CircleRadius = 4 };
        var cases = new (string Why, CharacterId A, CharacterId B, PrisonerBoutRules Rules, string Says, string? Api)[]
        {
            ("two of mine", mine, mine2, new(), "neither is a prisoner", "neither is a prisoner"),
            ("someone free", mine, free, new(), "not your prisoner", "second character is unavailable"),
            ("a prisoner of someone else", mine, theirs, new(), "not in one of your cages", "second character is unavailable"),
            ("the same one twice", a, a, new(), "two different", "two different"),
            ("a bad rule", a, b, new() { DamagePercent = 5 }, "damage", "damage"),
            ("a circle for two prisoners without a middle", a, b, circle, "needs a middle", "needs a middle"),
            ("no circle and no way out of the cage", mine, walled, new(), "no way out", null),
        };
        foreach (var c in cases)
        {
            int before = bench.BoutResults.Count;
            bool can = SparringApi.CanStartPrisonerBout(c.A, c.B, c.Rules, out string? reason);
            long id = Ask(bench, c.A, c.B, c.Rules);
            bench.Run(5);
            var made = bench.BoutResults.Skip(before).ToList();
            check($"refused: {c.Why}", made is [{ Reason: SparEndReason.Refused, Seconds: 0 } r] && r.Id == id && r.Refusal!.Contains(c.Says)
                && (c.Api is null ? can : !can && reason!.Contains(c.Api)), $"{made.FirstOrDefault()?.Refusal}; API: {reason ?? "allowed"}");
        }

        check("a refusal changes nothing and tells the player nothing", bench.Cold(a).IsImprisoned && bench.Cold(b).IsImprisoned && bench.Cold(walled).IsImprisoned
            && bench.Messages.Count == 0, string.Join(" | ", bench.Messages));

        int results = bench.BoutResults.Count;
        long one = Ask(bench, a, b, new PrisonerBoutRules());
        bench.Run(5);
        bench.Send(new PrisonerBoutCommand(one, mine, walled, circle) { Tick = bench.Next });
        bench.Send(new PrisonerBoutCommand(0, mine, walled, circle) { Tick = bench.Next });
        bench.Run(5);
        check("an id in use, or 0, is ignored without a result", bench.BoutResults.Count == results && SparringApi.IsPrisonerBoutRunning(one)
            && bench.Cold(walled).IsImprisoned, $"{bench.BoutResults.Count - results} results");
        check("someone in a bout cannot start another, and the API says why", !SparringApi.CanStartPrisonerBout(mine, a, circle, out var busy)
            && busy == "already fighting", busy ?? "");
        Ask(bench, mine, a, circle);
        bench.Run(5);
        check("asked for all the same, it is refused for that and the first goes on", bench.BoutResults.Skip(results).ToList() is [{ Reason: SparEndReason.Refused, Refusal: "already fighting" }]
            && SparringApi.IsPrisonerBoutRunning(one), bench.BoutResults[^1].Refusal ?? "");
    }

    static void Stopping(Action<string, bool, string> check)
    {
        using var bench = new Bench(Defaults);
        var mine = bench.Player(1000, 1200);
        var (a, cageA) = Prisoner(bench, "one", 1000, 1000);
        var (b, cageB) = Prisoner(bench, "two", 1100, 1000);
        bench.Run(5);
        long id = Ask(bench, a, b, new PrisonerBoutRules());
        bench.Run(100);
        bench.Send(new StopPrisonerBoutCommand(id) { Tick = bench.Next });
        bench.Run(5);
        check("Stop ends it at once, with both back and nobody the winner", bench.BoutResults is [{ Reason: SparEndReason.Stopped, Winner.IsNone: true, A.InCage: true, B.InCage: true }]
            && Back(bench, a, cageA) && Back(bench, b, cageB), string.Join(" ", bench.BoutResults));

        bench.BoutResults.Clear();
        Ask(bench, mine, a, new PrisonerBoutRules { CircleRadius = 4, CircleCentre = new Vector3(2500, 150, 1200) });
        bench.Run(60);
        bench.Send(new StopSparCommand(a) { Tick = bench.Next });
        bench.Run(5);
        check("Stop Bout on the prisoner before the cage opens leaves it shut", bench.BoutResults is [{ Reason: SparEndReason.Stopped, Seconds: 0, B.InCage: true }]
            && Back(bench, a, cageA), string.Join(" ", bench.BoutResults));

        bench.BoutResults.Clear();
        Ask(bench, mine, a, new PrisonerBoutRules { CircleRadius = 4, CircleCentre = new Vector3(2500, 150, 1200) });
        bench.Run(60);
        bench.Send(new MoveOrder([mine], new Vector3(1000, 150, 1500)) { Tick = bench.Next });
        bench.Run(5);
        check("sending the player's character elsewhere ends it, the cage still shut", bench.BoutResults is [{ Reason: SparEndReason.Ordered }] && Back(bench, a, cageA),
            string.Join(" ", bench.BoutResults));

        bench.BoutResults.Clear();
        Ask(bench, mine, a, new PrisonerBoutRules { CircleRadius = 4, CircleCentre = new Vector3(2500, 150, 1200) });
        bench.Run(60);
        bench.World.Fixtures.Release(bench.World, a);
        bench.Run(5);
        check("a prisoner let out by someone else before it starts: refused, with the reason", bench.BoutResults is [{ Reason: SparEndReason.Refused, Refusal.Length: > 5, B.InCage: false }],
            string.Join(" ", bench.BoutResults));
    }

    static void Outside(Action<string, bool, string> check)
    {
        using (var plain = new Bench(Defaults))
        {
            var (one, other) = (plain.Player(1000, 1000), plain.Stranger(1060, 1000));
            plain.Run(5);
            plain.Send(new AttackOrder([one], other) { Tick = plain.Next });
            plain.Run(60);
            check("control: with no bout, an attack the player did not pick (the AI's) starts a fight", plain.Cold(one).InCombat, "");
        }

        using var bench = new Bench(Defaults);
        var guard = bench.Player(1050, 1100);
        var (a, cageA) = Prisoner(bench, "one", 1000, 1000);
        var (b, cageB) = Prisoner(bench, "two", 1100, 1000);
        bench.Run(5);
        Ask(bench, a, b, new PrisonerBoutRules { CircleRadius = 5, CircleCentre = new Vector3(1050, 150, 1150) });
        bench.Run(400);
        check("a squadmate standing by leaves the prisoners alone", bench.BoutResults.Count == 0 && bench.Cold(guard) is { InCombat: false },
            string.Join(" ", bench.BoutResults));
        bench.Send(new AttackOrder([guard], a) { Tick = bench.Next });
        bench.Run(60);
        check("in a bout the same attack on a prisoner is refused", bench.BoutResults.Count == 0 && !bench.Cold(guard).InCombat, "");
        bench.Send(new AttackOrder([guard], a) { Tick = bench.Next, Picked = true });
        bench.Until(() => bench.BoutResults.Count > 0, 1500);
        check("an attack the player orders ends it, and both go back", bench.BoutResults is [{ Reason: SparEndReason.Attacked }]
            && (Back(bench, a, cageA) || bench.Cold(a).Medical!.Unconscious) && Back(bench, b, cageB), string.Join(" ", bench.BoutResults));
    }

    static void Limits(Action<string, bool, string> check)
    {
        using var bench = new Bench(Defaults);
        bench.Player(1000, 2000);
        var (a, cageA) = Prisoner(bench, "one", 1000, 1000);
        var (b, cageB) = Prisoner(bench, "two", 1100, 1000);
        bench.Run(5);
        Ask(bench, a, b, new PrisonerBoutRules { TimeLimitSeconds = 5, DamagePercent = 10 });
        bench.Until(() => bench.BoutResults.Count > 0, 400);
        check("the time limit ends it without a winner", bench.BoutResults is [{ Reason: SparEndReason.TimeUp, Winner.IsNone: true, Seconds: > 4.9f and < 5.3f }]
            && Back(bench, a, cageA) && Back(bench, b, cageB), string.Join(" ", bench.BoutResults));

        float Gain(int percent)
        {
            using var other = new Bench(Defaults with { ExperiencePercent = 100 - percent });
            other.Player(1000, 2000);
            var (c, _) = Prisoner(other, "one", 1000, 1000);
            var (d, _) = Prisoner(other, "two", 1100, 1000);
            other.Run(5);
            float before = other.Skills(c) + other.Skills(d);
            Ask(other, c, d, new PrisonerBoutRules { ExperiencePercent = percent });
            other.Run(600);
            return other.Skills(c) + other.Skills(d) - before;
        }

        float with = Gain(100), without = Gain(0);
        check("a bout's own experience rule beats the player's setting, both ways", with > 0.01f && without <= 0.00001f, $"+{with:0.0000} and +{without:0.0000}");
    }

    static void Loose(Action<string, bool, string> check)
    {
        using (var bench = new Bench(Defaults))
        {
            bench.Player(1000, 2000);
            var (a, _) = Prisoner(bench, "one", 1000, 1000);
            var (b, _) = Prisoner(bench, "two", 1100, 1000);
            bench.Run(5);
            long id = Ask(bench, a, b, new PrisonerBoutRules { ReturnPrisoners = false });
            bench.Run(100);
            bench.Send(new StopPrisonerBoutCommand(id) { Tick = bench.Next });
            bench.Run(5);
            check("by its rule, prisoners are left free and no message complains", bench.BoutResults is [{ A.InCage: false, B.InCage: false }]
                && !bench.Cold(a).IsImprisoned && bench.Messages.All(m => !m.Contains("loose")), string.Join(" | ", bench.Messages));
        }

        using (var bench = new Bench(Defaults with { Announce = false }))
        {
            bench.Player(1000, 2000);
            var (a, cageA) = Prisoner(bench, "one", 1000, 1000);
            var (b, cageB) = Prisoner(bench, "two", 1100, 1000);
            var third = bench.Stranger(1200, 1400);
            bench.Run(5);
            long id = Ask(bench, a, b, new PrisonerBoutRules());
            bench.Run(100);
            bool taken = bench.Lock(third, cageA);
            bench.Send(new StopPrisonerBoutCommand(id) { Tick = bench.Next });
            bench.Run(5);
            check("a cage taken meanwhile: that prisoner is reported loose, the other one is back, and the player is told even with messages off",
                taken && bench.BoutResults is [{ A.InCage: false, B.InCage: true }] && !bench.Cold(a).IsImprisoned && Back(bench, b, cageB)
                && bench.Messages.Count(m => m.Contains("is loose")) == 1, string.Join(" | ", bench.Messages));
        }
    }

    static void CageGone(Action<string, bool, string> check)
    {
        using var bench = new Bench(Defaults);
        bench.Player(1000, 2000);
        var (a, cageA) = Prisoner(bench, "one", 1000, 1000);
        var (b, cageB) = Prisoner(bench, "two", 1100, 1000);
        bench.Run(5);
        long id = Ask(bench, a, b, new PrisonerBoutRules());
        bench.Run(100);
        bench.Send(new Meitou.Simulation.Construction.ConfirmDismantle(cageA.Building) { Tick = bench.Next });
        bench.Run(5);
        bool gone = bench.World.Fixtures.Find(cageA.Id) is null;
        check("the bout goes on when a cage is taken down", gone && SparringApi.IsPrisonerBoutRunning(id), $"cage gone {gone}");
        bench.Send(new StopPrisonerBoutCommand(id) { Tick = bench.Next });
        bench.Run(5);
        check("then that prisoner is loose, the player is told, and the other one is back", bench.BoutResults is [{ A.InCage: false, B.InCage: true }]
            && Back(bench, b, cageB) && bench.Messages.Count(m => m.Contains("is loose")) == 1, string.Join(" | ", bench.Messages));
    }

    /// <summary>
    /// What a bout does to crimes and to the two factions' relations. Reported, and compared with the same killing without a bout.
    /// </summary>
    static void Law(Action<string, bool, string> check)
    {
        (float Relation, int Bounty) Cost(bool death, bool prisonersOnly)
        {
            using var bench = new Bench(Defaults);
            var mine = bench.Player(1000, 1200, 60);
            var (a, _) = Prisoner(bench, "one", 1000, 1000, 20);
            var (b, _) = Prisoner(bench, "two", 1100, 1000, 60);
            bench.Stranger(1080, 1230);   // someone of the prisoners' faction who can see it
            bench.Run(5);
            int faction = bench.Cold(a).Faction;
            float before = Bench.Data.Relations.Get(faction, Bench.Data.PlayerFaction);
            var rules = (death ? Deadly : new PrisonerBoutRules()) with { CircleRadius = 5, CircleCentre = new Vector3(1050, 150, 1200) };
            Ask(bench, prisonersOnly ? b : mine, a, rules);
            bench.Until(() => bench.BoutResults.Count > 0, Long);
            bench.Run(300);
            if (bench.BoutResults is not [{ Reason: SparEndReason.Died or SparEndReason.KnockedOut }]) throw new InvalidOperationException(string.Join(" ", bench.BoutResults));
            return (Bench.Data.Relations.Get(faction, Bench.Data.PlayerFaction) - before,
                bench.Cold(mine).Bounties is { } ledger ? ledger.Entries.Sum(e => e.Amount) : 0);
        }

        foreach (bool death in (ReadOnlySpan<bool>)[false, true])
            foreach (bool two in (ReadOnlySpan<bool>)[false, true])
            {
                var (relation, bounty) = Cost(death, two);
                check($"measured: {(two ? "two prisoners" : "my character and a prisoner")}, {(death ? "to the death" : "to a knockout")}", true,
                    $"relation with the prisoner's faction {relation:+0.0;-0.0;0}, bounty on my character {bounty}");
            }
    }

    // ---------- saving ----------

    static void Saving(Action<string, bool, string> check)
    {
        // The mod's saved data in the world it was written in: as after a load whose characters are all there, some of them a moment late.
        using var bench = new Bench(Defaults);
        bench.Player(1000, 2000);
        var (a, cageA) = Prisoner(bench, "one", 1000, 1000, 60);
        var (b, cageB) = Prisoner(bench, "two", 1100, 1000, 30);
        bench.Run(5);
        var rules = new PrisonerBoutRules { CircleRadius = 5, CircleCentre = new Vector3(1050, 150, 1200), Tag = "saved" };
        long id = Ask(bench, a, b, rules);
        bench.Run(200);
        using var stream = new MemoryStream();
        bench.Spars.Write(stream);
        stream.Position = 0;
        bool running = SparringApi.IsPrisonerBoutRunning(id);

        Forget(bench);
        bench.Spars.Read(stream);
        check("control: the bout was running and the load starts without it", running && bench.Spars.SavedBouts.Count == 1, $"{bench.Spars.SavedBouts.Count}");
        using var between = new MemoryStream();
        bench.Spars.Write(between);
        check("a save made before it is found again keeps every byte", between.ToArray().SequenceEqual(stream.ToArray()), $"{between.Length} and {stream.Length} bytes");
        bench.Spars.Ready(bench.World, true);
        bench.Run(3);
        check("after a load it goes on with the same id, and neither prisoner is without an order", SparringApi.IsPrisonerBoutRunning(id)
            && bench.Spars.SavedBouts.Count == 0 && !Unordered(bench, a) && !Unordered(bench, b), "");
        bench.Until(() => bench.BoutResults.Count > 0, Long);
        check("it ends once, with its tag, and both go back with their sentences", bench.BoutResults is [{ Reason: SparEndReason.KnockedOut, Rules.Tag: "saved", A.WasPrisoner: true } r]
            && r.Id == id && Back(bench, a, cageA) && Back(bench, b, cageB), string.Join(" ", bench.BoutResults));

        // One of them never comes back.
        using var lone = new Bench(Defaults);
        lone.Player(1000, 2000);
        var (c, cageC) = Prisoner(lone, "one", 1000, 1000);
        var (d, _) = Prisoner(lone, "two", 1100, 1000);
        lone.Run(5);
        long second = Ask(lone, c, d, new PrisonerBoutRules());
        lone.Run(60);
        using var data = new MemoryStream();
        lone.Spars.Write(data);
        Forget(lone);
        data.Position = 0;
        lone.Spars.Read(data);
        var saved = lone.Spars.SavedBouts[0];
        var changed = SparSystem.ForTest([saved with { B = saved.B with { Id = 987654321 } }], []);
        using var gone = new MemoryStream();
        changed.Write(gone);
        gone.Position = 0;
        lone.Spars.Read(gone);
        lone.Spars.Ready(lone.World, true);
        lone.Run(60);
        check("while one is missing it waits", lone.BoutResults.Count == 0 && lone.Spars.SavedBouts.Count == 1, string.Join(" ", lone.BoutResults));
        lone.Until(() => lone.BoutResults.Count > 0, 1500);
        check("then it ends once as Gone: the missing one is Unknown, not dead and not the loser", lone.BoutResults is
            [{ Reason: SparEndReason.Gone, Winner.IsNone: true, B: { Fate: BoutFate.Unknown, Lived: false }, A.InCage: true } g] && g.Id == second
            && Back(lone, c, cageC), string.Join(" ", lone.BoutResults));
    }

    /// <summary>
    /// A spar and a prisoner bout through the game's own save files: another world, in which every character has a new id.
    /// </summary>
    static void RealSave(Action<string, bool, string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "sparring-check-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(root, "slot");
        try
        {
            byte[] data;
            long id;
            string nameA, nameB, nameC;
            CharacterId[] before;
            string cageId;
            Vector2 wild;
            PrisonerBoutRules rules;
            using (var bench = new Bench(Defaults with { Circle = 40 }, towns: true))
            {
                wild = bench.Wilderness();
                var (x, z) = (wild.X, wild.Y);
                rules = new PrisonerBoutRules { CircleRadius = 5, CircleCentre = new Vector3(x, 150, z - 300), Tag = "through a save" };
                for (int i = 0; i < 5; i++) bench.Stranger(x + 4000 + i * 50, z);   // not saved by the game: everybody below has another id after the load
                var (a, b) = (bench.Player(x, z), bench.Player(x + 100, z));
                var people = bench.WorldSquad(wild, 3);
                check("control: a squad of the world stands nearby", people.Count == 3, $"{people.Count} people at {wild}, platoon {(people.Count > 0 ? bench.PlatoonOf(people[0]) : -1)}");
                var (c, d) = (people[0], people[1]);
                bench.Stats(c, 60);
                bench.Stats(d, 30);
                var (cageC, cageD) = (bench.Cage(x, z - 600), bench.Cage(x + 100, z - 600));
                cageId = cageC.Id;
                bench.RunWith(_ => { bench.Lock(c, cageC); bench.Lock(d, cageD); });
                foreach (var who in (ReadOnlySpan<CharacterId>)[c, d])
                    (bench.Cold(who).SentenceStart, bench.Cold(who).SentenceLength, bench.Cold(who).Kidnapped) = (12.5, 77, true);
                check("the game put each prisoner in a captive squad of its own", bench.Cold(c).IsImprisoned && bench.Cold(d).IsImprisoned
                    && bench.PlatoonOf(c) >= 0 && bench.PlatoonOf(d) >= 0 && bench.PlatoonOf(c) != bench.PlatoonOf(d), $"platoons {bench.PlatoonOf(c)} and {bench.PlatoonOf(d)}");
                bench.Run(5);
                bench.Cold(a).Orders |= CharacterOrders.Block;
                before = [a, b, c];
                (nameA, nameB, nameC) = (bench.Cold(a).Name, bench.Cold(b).Name, bench.Cold(c).Name);
                bench.Send(new SparCommand(a, b) { Tick = bench.Next });
                id = Ask(bench, c, d, rules);
                bench.Run(400);
                data = bench.SaveTo(folder);
                check("control: both fights are running when the save is made", SparringApi.IsSparring(a) && SparringApi.IsPrisonerBoutRunning(id)
                    && !bench.Cold(c).IsImprisoned && (bench.Cold(a).Orders & CharacterOrders.Block) == 0,
                    $"{data.Length} bytes of Sparring's data; {string.Join(" ", bench.BoutResults)}");
            }

            using var loaded = new Bench(Defaults, seed: 99, towns: true);
            loaded.LoadFrom(folder, data);
            loaded.World.TellReady(true);
            loaded.Send(new FocusCommand(new Vector3(wild.X, 150, wild.Y)) { Tick = loaded.Next });
            int found = loaded.Until(() => loaded.Spars.SavedBouts.Count == 0, 1000);
            CharacterId Named(string name) => Enumerable.Range(0, loaded.World.Characters.HighWater).Where(s => loaded.World.Characters.Cold(s)?.Name == name)
                .Select(s => loaded.World.Characters.IdOf(s)).FirstOrDefault(CharacterId.None);
            var (a2, b2, c2) = (Named(nameA), Named(nameB), Named(nameC));
            check("after the load both fights are found again", found >= 0 && found < 900 && loaded.BoutResults.All(r => r.Reason != SparEndReason.Gone)
                && loaded.SparResults.All(r => r.Reason != SparEndReason.Gone), $"after {found} ticks; {loaded.World.Characters.HighWater} characters, "
                + $"{nameA} is {a2}, {nameB} is {b2}, {nameC} is {c2}; results {string.Join(" ", loaded.SparResults)} {string.Join(" ", loaded.BoutResults)}");
            check("control: the load gave all three another id", a2 != before[0] && b2 != before[1] && c2 != before[2] && !a2.IsNone && !b2.IsNone && !c2.IsNone,
                $"{string.Join(" ", before)} became {a2} {b2} {c2}");
            loaded.Until(() => loaded.SparResults.Count > 0 && loaded.BoutResults.Count > 0, Long);
            check("the spar ends once between the same two, and its fighter's Block is on again", loaded.SparResults is [{ Reason: SparEndReason.KnockedOut } r]
                && r.A == a2 && r.B == b2 && (loaded.Cold(a2).Orders & CharacterOrders.Block) != 0, string.Join(" ", loaded.SparResults));
            check("the bout ends once with its id and tag", loaded.BoutResults is [{ Reason: SparEndReason.KnockedOut, Rules.Tag: "through a save" } q] && q.Id == id
                && q.A.Who == c2 && q.A.WasPrisoner, string.Join(" ", loaded.BoutResults));
            var cageAfter = loaded.World.Fixtures.Find(cageId);
            check("the player's cage has the same id after the load", cageAfter is not null, cageId);
            check("its winner is back in the same cage with its sentence", cageAfter is not null && Back(loaded, c2, cageAfter),
                $"in {loaded.Cold(c2).InWhat ?? "nothing"}; {string.Join(" | ", loaded.Messages)}");
        }
        finally
        {
            if (Environment.GetEnvironmentVariable("SPARRING_KEEP_SAVE") is { Length: > 0 }) Console.WriteLine($"   save kept in {folder}");
            else if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// What a load does to this system: the bouts it knew are gone (a load makes a new one).
    /// </summary>
    static void Forget(Bench bench) => Bouts(bench).Clear();

    // ---------- threads ----------

    static void Threads(Action<string, bool, string> check)
    {
        var (one, oneEnd) = Trace(1, 32);
        var (again, _) = Trace(1, 32);
        var (many, manyEnd) = Trace(4, 1);
        int same = one.Zip(again).TakeWhile(p => p.First == p.Second).Count(), parallel = one.Zip(many).TakeWhile(p => p.First == p.Second).Count();
        check("the same run twice gives the same world every tick", same == one.Count, $"{same} of {one.Count} ticks");
        check("one thread and four give the same world every tick", parallel == one.Count, $"{parallel} of {one.Count} ticks; {oneEnd} and {manyEnd}");
    }

    static (List<ulong> Hashes, string End) Trace(int threads, int partition)
    {
        using var bench = new Bench(Defaults with { Circle = 30 }, seed: 7, threads, partition);
        var (a, b) = (bench.Player(1000, 1500), bench.Player(1100, 1500));
        var mine = bench.Player(1000, 1200, 60);
        var (c, _) = Prisoner(bench, "one", 1000, 1000, 20);
        var (d, _) = Prisoner(bench, "two", 1100, 1000);
        var (e, _) = Prisoner(bench, "three", 1200, 1000, 60);
        bench.Run(5);
        bench.Send(new SparCommand(a, b) { Tick = bench.Next });
        Ask(bench, mine, c, Deadly with { CircleRadius = 4 });
        Ask(bench, d, e, new PrisonerBoutRules { CircleRadius = 4, CircleCentre = new Vector3(1400, 150, 1200) });
        var hashes = new List<ulong>();
        bench.Run(1800, () => hashes.Add(bench.World.StateHash()));
        return (hashes, $"{bench.SparResults.Count} spars and {bench.BoutResults.Count} bouts ended");
    }
}
