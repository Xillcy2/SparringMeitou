using System.Numerics;
using System.Text;
using Meitou.Simulation;
using Meitou.Simulation.Movement;
using Meitou.Simulation.Player;

namespace SparringMeitou;

/// <summary>
/// Bouts in a save, by the lasting ids of their fighters: a <see cref="CharacterId"/> is new for every world. The player's characters have theirs back
/// when a save has loaded, an NPC only when its squad is made, so a bout is looked for again for a while after a load.
/// </summary>
internal sealed partial class SparSystem
{
    /// <summary>
    /// 3 adds two team rosters and elimination state. Format 2 loads as single-fighter sides.
    /// </summary>
    const byte SaveFormat = 3;

    const int RestoreTicks = 30 * TicksPerSecond;

    /// <summary>
    /// More of anything than this in a save is not a save of ours.
    /// </summary>
    const int MostSaved = 1000;

    internal sealed record SavedFighter(ulong Id, ushort Cleared, Vector3? Hold, ulong Follow, bool Guard, int Hits, float Damage, bool Inside,
        bool Out, Cell? Cell, bool Eliminated = false);

    /// <summary>
    /// <paramref name="Fought"/>: ticks since the fight started.
    /// </summary>
    internal sealed record SavedBout(SavedFighter A, SavedFighter B, float Radius, Vector3 Centre, bool Waiting, long Fought, long Id,
        PrisonerBoutRules? Rules)
    {
        internal SavedFighter[] ExtraA { get; init; } = [];
        internal SavedFighter[] ExtraB { get; init; } = [];
    }

    internal sealed record SavedCare(ulong Id, bool Rule);

    /// <summary>
    /// What a save held and is not found yet; also written into the next save.
    /// </summary>
    List<SavedBout> _saved = [];
    List<SavedCare> _savedCare = [];

    /// <summary>
    /// The tick after which what is still missing is given up (-1: not set yet).
    /// </summary>
    long _restoreUntil = -1;

    long _tick;

    /// <summary>
    /// The world is ready: the bouts a save held go on.
    /// </summary>
    public void Ready(World world, bool fromSave)
    {
        _tick = world.Tick;
        Current = this;
        RestoreSaved(world);
        Publish();
    }

    void RestoreSaved(World world)
    {
        _tick = world.Tick;
        if (_saved.Count == 0 && _savedCare.Count == 0) return;
        if (_restoreUntil < 0) _restoreUntil = world.Tick + RestoreTicks;

        bool giveUp = world.Tick > _restoreUntil;
        var ids = world.LastingIds;
        foreach (var saved in _saved.ToArray())
        {
            var a = ids.Find(new LastingId(saved.A.Id));
            var b = ids.Find(new LastingId(saved.B.Id));
            bool found = !a.IsNone && !b.IsNone
                && saved.ExtraA.All(f => !ids.Find(new LastingId(f.Id)).IsNone)
                && saved.ExtraB.All(f => !ids.Find(new LastingId(f.Id)).IsNone);
            if (!found && !giveUp) continue;

            _saved.Remove(saved);
            var bout = Restored(world, saved, a, b);
            if (found)
            {
                _bouts.Add(bout);
                SparringMod.Context?.Log($"{(bout.Rules is null ? "spar" : $"prisoner bout {bout.Id}")} goes on after the load");
            }
            else
            {
                // One of them is gone: the other is let go, or goes back to its cage.
                Finish(world, bout, End.Gone);
            }
        }

        foreach (var saved in _savedCare.ToArray())
        {
            var who = ids.Find(new LastingId(saved.Id));
            if (who.IsNone && !giveUp) continue;

            _savedCare.Remove(saved);
            if (!who.IsNone) _care.Add(new Care(who, new LastingId(saved.Id), CharacterId.None, world.Tick + CareTicks, saved.Rule));
        }
    }

    static Bout Restored(World world, SavedBout saved, CharacterId a, CharacterId b) => new()
    {
        A = Restored(world, saved.A, a), B = Restored(world, saved.B, b),
        ExtraA = saved.ExtraA.Select(f => Restored(world, f, world.LastingIds.Find(new LastingId(f.Id)))).ToArray(),
        ExtraB = saved.ExtraB.Select(f => Restored(world, f, world.LastingIds.Find(new LastingId(f.Id)))).ToArray(),
        Started = world.Tick - saved.Fought, OrderedAt = world.Tick, LastContact = world.Tick,
        NextOrder = world.Tick + (saved.Rules is null ? ReorderTicks : PrisonerReorderTicks),
        Radius = saved.Radius, Centre = saved.Centre, Waiting = saved.Waiting, Id = saved.Id, Rules = saved.Rules,
    };

    static Fighter Restored(World world, SavedFighter saved, CharacterId id) => new()
    {
        Id = id, Lasting = new LastingId(saved.Id), Cleared = (CharacterOrders)saved.Cleared, Hold = saved.Hold,
        FollowLasting = new LastingId(saved.Follow), Follow = world.LastingIds.Find(new LastingId(saved.Follow)), Guard = saved.Guard,
        Hits = saved.Hits, Damage = saved.Damage, Inside = saved.Inside, Out = saved.Out, Cell = saved.Cell, Eliminated = saved.Eliminated,
    };

    // ---------- writing ----------

    /// <inheritdoc/>
    public void Write(Stream stream)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(SaveFormat);

        var bouts = _saved.Concat(_bouts.Select(Saved)).ToList();
        w.Write(bouts.Count);
        foreach (var bout in bouts)
        {
            WriteBout(w, bout);
            WriteTeam(w, bout.A, bout.ExtraA);
            WriteTeam(w, bout.B, bout.ExtraB);
        }

        var care = _savedCare.Concat(_care.Select(c => new SavedCare(c.Lasting.Value, c.Rule))).ToList();
        w.Write(care.Count);
        foreach (var one in care)
        {
            w.Write(one.Id);
            w.Write(one.Rule);
        }
    }

    SavedBout Saved(Bout bout) => new(Saved(bout.A), Saved(bout.B), bout.Radius, bout.Centre, bout.Waiting,
        Math.Max(0, _tick - bout.Started), bout.Id, bout.Rules)
    {
        ExtraA = bout.ExtraA.Select(Saved).ToArray(),
        ExtraB = bout.ExtraB.Select(Saved).ToArray(),
    };

    static SavedFighter Saved(Fighter f) => new(f.Lasting.Value, (ushort)f.Cleared, f.Hold, f.Follow.IsNone ? 0 : f.FollowLasting.Value, f.Guard,
        f.Hits, f.Damage, f.Inside, f.Out, f.Cell, f.Eliminated);

    static void WriteTeam(BinaryWriter w, SavedFighter captain, SavedFighter[] extra)
    {
        w.Write(captain.Eliminated);
        w.Write((byte)extra.Length);
        foreach (var fighter in extra)
        {
            WriteFighter(w, fighter);
            w.Write(fighter.Eliminated);
        }
    }

    static (SavedFighter Captain, SavedFighter[] Extra) ReadTeam(BinaryReader r, SavedFighter captain)
    {
        captain = captain with { Eliminated = r.ReadBoolean() };
        int count = r.ReadByte();
        if (count >= MaxTeamSize) throw new InvalidDataException($"Too many sparring teammates: {count}");
        if (count == 0) return (captain, []);
        var extra = new SavedFighter[count];
        for (int i = 0; i < count; i++) extra[i] = ReadFighter(r) with { Eliminated = r.ReadBoolean() };
        return (captain, extra);
    }

    static void WriteBout(BinaryWriter w, SavedBout bout)
    {
        WriteFighter(w, bout.A);
        WriteFighter(w, bout.B);
        w.Write(bout.Radius);
        WritePlace(w, bout.Centre);
        w.Write(bout.Waiting);
        w.Write(bout.Fought);
        w.Write(bout.Id);
        w.Write(bout.Rules is not null);
        if (bout.Rules is not { } rules) return;

        w.Write(rules.ToTheDeath);
        w.Write(rules.KeepSafe);
        w.Write(rules.DamagePercent ?? -1);
        w.Write(rules.ExperiencePercent ?? -1);
        w.Write(rules.CircleRadius);
        w.Write(rules.CircleCentre.HasValue);
        WritePlace(w, rules.CircleCentre.GetValueOrDefault());
        w.Write(rules.TimeLimitSeconds);
        w.Write(rules.ReturnPrisoners);
        w.Write((sbyte)(rules.Announce switch { null => -1, true => 1, _ => 0 }));
        w.Write(rules.Tag);
    }

    static void WriteFighter(BinaryWriter w, SavedFighter f)
    {
        w.Write(f.Id);
        w.Write(f.Cleared);
        w.Write(f.Hold.HasValue);
        WritePlace(w, f.Hold.GetValueOrDefault());
        w.Write(f.Follow);
        w.Write(f.Guard);
        w.Write(f.Hits);
        w.Write(f.Damage);
        w.Write(f.Inside);
        w.Write(f.Out);
        w.Write(f.Cell is not null);
        if (f.Cell is not { } cell) return;

        w.Write(cell.Cage);
        w.Write(cell.SentenceStart);
        w.Write(cell.SentenceLength);
        w.Write(cell.Kidnapped);
    }

    static void WritePlace(BinaryWriter w, Vector3 at)
    {
        w.Write(at.X);
        w.Write(at.Y);
        w.Write(at.Z);
    }

    // ---------- reading ----------

    /// <inheritdoc/>
    public void Read(Stream stream)
    {
        _saved = [];
        _savedCare = [];
        _restoreUntil = -1;
        try
        {
            using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
            byte format = r.ReadByte();
            if (format is not (2 or SaveFormat))
            {
                SparringMod.Context?.Log($"this save's spars are from another version of Sparring (format {format}, not {SaveFormat}): dropped");
                return;
            }

            var bouts = new List<SavedBout>();
            for (int n = Count(r); n > 0; n--)
            {
                var bout = ReadBout(r);
                if (format == SaveFormat)
                {
                    var a = ReadTeam(r, bout.A);
                    var b = ReadTeam(r, bout.B);
                    bout = bout with { A = a.Captain, B = b.Captain, ExtraA = a.Extra, ExtraB = b.Extra };
                    var members = new[] { bout.A, bout.B }.Concat(bout.ExtraA).Concat(bout.ExtraB).ToArray();
                    if (members.Length > 2 && (bout.Rules is not null || members.Any(f => f.Id == 0 || f.Cell is not null)
                        || members.Select(f => f.Id).Distinct().Count() != members.Length))
                        throw new InvalidDataException("Invalid team spar roster");
                }
                bouts.Add(bout);
            }
            var care = new List<SavedCare>();
            for (int n = Count(r); n > 0; n--) care.Add(new SavedCare(r.ReadUInt64(), r.ReadBoolean()));
            _saved = bouts;
            _savedCare = care;
        }
        catch (Exception e)
        {
            SparringMod.Context?.LogError($"save data unreadable ({e.GetType().Name}: {e.Message}): saved spars are dropped");
        }
    }

    static int Count(BinaryReader r)
    {
        int n = r.ReadInt32();
        return n is >= 0 and <= MostSaved ? n : throw new InvalidDataException($"{n} entries");
    }

    static SavedBout ReadBout(BinaryReader r)
    {
        var bout = new SavedBout(ReadFighter(r), ReadFighter(r), r.ReadSingle(), ReadPlace(r), r.ReadBoolean(), r.ReadInt64(), r.ReadInt64(), null);
        if (!r.ReadBoolean()) return bout;

        var rules = new PrisonerBoutRules
        {
            ToTheDeath = r.ReadBoolean(),
            KeepSafe = r.ReadBoolean(),
            DamagePercent = OrNone(r.ReadInt32()),
            ExperiencePercent = OrNone(r.ReadInt32()),
            CircleRadius = r.ReadSingle(),
            CircleCentre = OptionalPlace(r),
            TimeLimitSeconds = r.ReadInt32(),
            ReturnPrisoners = r.ReadBoolean(),
            Announce = r.ReadSByte() switch { < 0 => null, 0 => false, _ => true },
            Tag = r.ReadString(),
        };
        return rules.Problem() is { } problem ? throw new InvalidDataException(problem) : bout with { Rules = rules };
    }

    static int? OrNone(int value) => value < 0 ? null : value;

    static SavedFighter ReadFighter(BinaryReader r)
    {
        var fighter = new SavedFighter(r.ReadUInt64(), r.ReadUInt16(), OptionalPlace(r), r.ReadUInt64(), r.ReadBoolean(), r.ReadInt32(),
            r.ReadSingle(), r.ReadBoolean(), r.ReadBoolean(), null);
        return r.ReadBoolean() ? fighter with { Cell = new Cell(r.ReadString(), r.ReadDouble(), r.ReadSingle(), r.ReadBoolean()) } : fighter;
    }

    static Vector3? OptionalPlace(BinaryReader r)
    {
        bool has = r.ReadBoolean();
        var at = ReadPlace(r);
        return has ? at : null;
    }

    static Vector3 ReadPlace(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());

    /// <summary>
    /// For the check program's save round trip.
    /// </summary>
    internal static SparSystem ForTest(List<SavedBout> bouts, List<SavedCare> care) => new() { _saved = bouts, _savedCare = care };

    internal IReadOnlyList<SavedBout> SavedBouts => _saved;

    internal IReadOnlyList<SavedCare> SavedCares => _savedCare;
}
