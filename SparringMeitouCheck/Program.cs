using System.Numerics;
using System.Reflection;
using Meitou.Modding;
using Meitou.Simulation;
using SparringMeitou;
using SparringMeitouCheck;

int failures = 0;
void Check(string what, bool ok, string detail = "")
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}{(detail.Length > 0 ? ": " + detail : "")}");
    if (!ok) failures++;
}
bool Near(float a, float b) => MathF.Abs(a - b) < 0.0001f;

// ---------- the numbers ----------
Check("half damage by default", Near(SparRules.Scale(40, 50, true, 1000), 0.5f));
Check("full damage at 100%", Near(SparRules.Scale(40, 100, true, 1000), 1f));
Check("safety off never cuts below the setting", Near(SparRules.Scale(400, 50, false, 1), 0.5f));
Check("a blow is cut to the room left", Near(SparRules.Scale(100, 50, true, 10) * 100, 10f));
Check("no room: no damage", SparRules.Scale(100, 50, true, 0) == 0);
Check("a zero blow is harmless", Near(SparRules.Scale(0, 50, true, 0), 0.5f));
Check("room: a healthy part", Near(SparRules.Room(100, 0, 0, 100), 190f));
Check("room: never negative", SparRules.Room(-100, 50, 0, 100) == 0);
Check("rig counts as health", Near(SparRules.Room(0, 0, 20, 100), 110f));
Check("stop line is above the blow limit", SparRules.StopFloor < SparRules.BlowFloor);
Check("not too hurt at -70%", !SparRules.TooHurt(-70, 0, 0, 100));
Check("too hurt at -75%", SparRules.TooHurt(-75, 0, 0, 100));
Check("stun counts towards too hurt", SparRules.TooHurt(-40, 35, 0, 100));
Check("a part with no health is ignored", !SparRules.TooHurt(-5, 0, 0, 0));
Check("not dying at zero blood", !SparRules.Dying(0, 100));
Check("dying at half the capacity below zero", SparRules.Dying(-50, 100));
Check("no capacity: not dying", !SparRules.Dying(-50, 0));

// Every blow, from any state above the stop line, leaves the part short of destroyed.
bool neverDestroyed = true;
foreach (float max in new[] { 40f, 100f, 250f })
    foreach (float health in new[] { 1f, 0.5f, 0f, -0.25f, -0.5f, -0.74f })
        foreach (float blow in new[] { 1f, 20f, 80f, 300f, 2000f })
            foreach (int percent in new[] { 10, 50, 100 })
            {
                float flesh = health * max;
                float landed = blow * SparRules.Scale(blow, percent, true, SparRules.Room(flesh, 0, 0, max));
                if (flesh - landed < -max) neverDestroyed = false;
            }
Check("no blow destroys a part", neverDestroyed);

// ---------- the circle and who won ----------
Check("no circle at 0", SparRules.CircleUnits(0) == 0 && SparRules.CircleUnits(-3) == 0);
Check("a circle is at least 2 m and at most 30 m", Near(SparRules.CircleUnits(1), 20) && Near(SparRules.CircleUnits(8), 80) && Near(SparRules.CircleUnits(99), 300));
Check("inside the circle: no pull", !SparRules.PullIn(10, 0, 0, 0, 20, out _, out _) && !SparRules.PullIn(20, 0, 0, 0, 20, out _, out _));
Check("just outside: pulled to the edge, the same way from the middle", SparRules.PullIn(3 + 15, 4 + 20, 3, 4, 20, out float ex, out float ez) && Near(ex, 15) && Near(ez, 20));
Check("pulled to the edge, it is not pulled again (rounding)", Enumerable.Range(0, 20000).All(i =>
{
    float angle = i * 0.37f, radius = 20 + i % 281, out_ = radius + 0.03f + i % 29, cx = -90000 + i * 9, cz = 70000 - i * 7;
    return SparRules.PullIn(cx + MathF.Cos(angle) * out_, cz + MathF.Sin(angle) * out_, cx, cz, radius, out float px, out float pz)
        && !SparRules.PullIn(px, pz, cx, cz, radius, out _, out _);
}));
Check("thrown out: no pull, and no longer in", !SparRules.PullIn(51, 0, 0, 0, 20, out _, out _) && !SparRules.InCircle(51, 0, 0, 0, 20, true));
Check("one in stays in over the edge, one not in does not count there", SparRules.InCircle(30, 0, 0, 0, 20, true) && !SparRules.InCircle(30, 0, 0, 0, 20, false));
Check("a place that is not a number is no pull", !SparRules.PullIn(float.NaN, 0, 0, 0, 20, out _, out _));

// ---------- the ground a pull or a placing may end on ----------
// A floor at 150 with a hole for x below 0: the ground 10.8 under it shows there, as it does beside furniture in The Hub's bar.
var holed = new OpenGroundWalkability((x, _) => x < 0 ? 139.2f : 150);
var middle = new Vector3(-30, 150, 0);
Check("a pull on a flat floor ends there", SparSystem.PullTo(new OpenGroundWalkability((_, _) => 150), new Vector3(5, 150, 0), middle, new Vector2(-1, 0), 4) is { X: -1, Y: 150 });
Check("a pull never ends down a hole in the floor", SparSystem.PullTo(holed, new Vector3(5, 150, 0), middle, new Vector2(-1, 0), 4) is null
    && SparSystem.PullTo(holed, new Vector3(0.5f, 150, 0), middle, new Vector2(-0.5f, 0), 4) is null);
Check("a pull from a hole back up onto the floor is made", SparSystem.PullTo(holed, new Vector3(-2, 139.2f, 0), new Vector3(30, 150, 0), new Vector2(1, 0), 4) is { X: 1, Y: 150 });
foreach (float slope in new[] { -1f, 1f })
    Check($"a pull {(slope > 0 ? "down" : "up")} a 45-degree slope is made", SparSystem.PullTo(new OpenGroundWalkability((x, _) => 150 + slope * x),
        new Vector3(5, 150 + slope * 5, 0), middle, new Vector2(-4, 0), 4) is { X: -4 });
Check("a pull never ends on another floor", SparSystem.PullTo(new OpenGroundWalkability((x, _) => x < 0 ? 190 : 150), new Vector3(5, 150, 0), middle, new Vector2(-1, 0), 4) is null);
Check("a prisoner is put on the floor, not down a hole, when another side has floor",
    SparSystem.Corner(holed, new Vector3(1, 150, 0), 50, new Vector2(-1, 0), 4) is { Y: 150 } put && put.X >= 0 && SparRules.Flat(put.X, put.Z, 1, 0) > 20);
Check("a prisoner is put on the side asked for where the floor is there",
    SparSystem.Corner(holed, new Vector3(100, 150, 0), 50, new Vector2(-1, 0), 4) is { Y: 150 } asked && Near(asked.X, 70) && Near(asked.Z, 0));
Check("on a steep slope a prisoner is still put to the side", SparRules.Flat(0, 0,
    SparSystem.Corner(new OpenGroundWalkability((x, z) => 150 + x * 0.4f + z * 0.4f), new Vector3(0, 150, 0), 50, new Vector2(-1, -1), 4) is var down ? down.X : 0, down.Z) > 20);

Check("the one worse off loses, two alike have no winner", SparRules.Winner(SparRules.Shape.Fine, SparRules.Shape.Out) == 1
    && SparRules.Winner(SparRules.Shape.Dead, SparRules.Shape.Out) == 2 && SparRules.Winner(SparRules.Shape.Out, SparRules.Shape.Out) == 0);
Check("each finishing blow is harder", SparRules.FinishingScale(1) == 1 && SparRules.FinishingScale(5) == 5);

// ---------- the bout rules ----------
Check("the default rules are fine, safe and not to the death", new PrisonerBoutRules() is { ToTheDeath: false, KeepSafe: true, ReturnPrisoners: true } d && d.Problem() is null);
foreach (var (what, bad) in new (string, PrisonerBoutRules)[]
         {
             ("damage", new() { DamagePercent = 9 }), ("experience", new() { ExperiencePercent = 101 }), ("a tiny circle", new() { CircleRadius = 1 }),
             ("a huge circle", new() { CircleRadius = 31 }), ("a circle that is not a number", new() { CircleRadius = float.NaN }),
             ("a middle that is not a place", new() { CircleRadius = 5, CircleCentre = new Vector3(float.NaN, 0, 0) }),
             ("a middle without a circle", new() { CircleCentre = Vector3.One }), ("time", new() { TimeLimitSeconds = -1 }),
             ("a long tag", new() { Tag = new string('x', 201) }), ("no tag", new() { Tag = null! }),
         })
    Check($"refused rules: {what}", bad.Problem() is not null, bad.Problem() ?? "");
Check("the end reasons the two sides share have the same numbers", Enum.GetNames<SparEndReason>().SequenceEqual(Enum.GetNames<SparSystem.End>()));
long[] ids = [SparringApi.NewBoutId(), SparringApi.NewBoutId()];
Check("bout ids are never 0 and never repeat", ids[0] > 0 && ids[1] > ids[0]);

// ---------- the save ----------
var cell = new SparSystem.Cell("cage 1", 12.5, 77, true);
var full = new PrisonerBoutRules
{
    ToTheDeath = true, KeepSafe = false, DamagePercent = 80, ExperiencePercent = 0, CircleRadius = 6, CircleCentre = new Vector3(4, 5, 6),
    TimeLimitSeconds = 90, ReturnPrisoners = false, Announce = false, Tag = "Arena \u2013 7",
};
var bouts = new List<SparSystem.SavedBout>
{
    new(new SparSystem.SavedFighter(11, 9, new Vector3(1, 2, 3), 12, true, 4, 55.5f, true, false, null),
        new SparSystem.SavedFighter(12, 128, null, 0, false, 0, 0, false, false, null), 40, new Vector3(7, 8, 9), true, 321, 0, null),
    new(new SparSystem.SavedFighter(13, 0, null, 0, false, 1, 2, true, true, cell),
        new SparSystem.SavedFighter(14, 0, null, 0, false, 3, 4, false, true, cell with { Cage = "cage 2", Kidnapped = false }),
        60, new Vector3(4, 5, 6), false, 5, 1234567890123, full),
    new(new SparSystem.SavedFighter(15, 0, null, 0, false, 0, 0, false, false, cell),
        new SparSystem.SavedFighter(16, 0, null, 0, false, 0, 0, false, false, null), 0, default, true, 0, 99, new PrisonerBoutRules()),
};
var care = new List<SparSystem.SavedCare> { new(12, false), new(99, true) };
var a = SparSystem.ForTest(bouts, care);
using var first = new MemoryStream();
a.Write(first);
var b = new SparSystem();
first.Position = 0;
b.Read(first);
using var second = new MemoryStream();
b.Write(second);
Check("save round trip keeps every byte", first.ToArray().SequenceEqual(second.ToArray()), $"{first.Length} bytes");
Check("save round trip keeps every value", b.SavedBouts.SequenceEqual(bouts) && b.SavedCares.SequenceEqual(care));

bool Dropped(byte[] bytes)
{
    var system = SparSystem.ForTest(bouts, care);
    system.Read(new MemoryStream(bytes));
    return system.SavedBouts.Count == 0 && system.SavedCares.Count == 0;
}
Check("version 0.2.0's saved data is dropped", Dropped([1, 1, 0, 0, 0, 11, 0, 0, 0]));
Check("newer saved data is dropped", Dropped([200, 1, 2, 3]));
Check("empty saved data is dropped", Dropped([]));
Check("an impossible count is dropped", Dropped([2, 255, 255, 255, 127]) && Dropped([2, 255, 255, 255, 255]));
byte[] good = first.ToArray();
Check("saved data cut short anywhere is dropped without an error", Enumerable.Range(0, good.Length).All(n => Dropped(good[..n])));
var random = new Random(5);
bool survived = true;
for (int i = 0; i < 2000; i++)
{
    byte[] bad = [.. good];
    for (int k = random.Next(1, 6); k > 0; k--) bad[random.Next(1, bad.Length)] = (byte)random.Next(256);
    try { new SparSystem().Read(new MemoryStream(bad)); }
    catch (Exception) { survived = false; }
}
Check("damaged saved data never throws (2,000 tries)", survived);

// ---------- the settings page, through the game's own builder ----------
try
{
    var group = typeof(IMod).Assembly.GetType("Meitou.Modding.ModSettingsGroup")
        ?? throw new InvalidOperationException("ModSettingsGroup not found");
    var made = Activator.CreateInstance(group, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public, null,
        ["SparringMeitou", "SparringMeitou", new SparringSettings()], null);
    Check("the game accepts the settings page", made is not null);
}
catch (Exception e)
{
    Check("the game accepts the settings page", false, e.GetBaseException().Message);
}

// ---------- whole fights ----------
if (!args.Contains("--numbers"))
    Worlds.Run(Check, args.FirstOrDefault(arg => !arg.StartsWith('-')));

Console.WriteLine(failures == 0 ? "all checks passed" : $"{failures} check(s) failed");
return failures;
