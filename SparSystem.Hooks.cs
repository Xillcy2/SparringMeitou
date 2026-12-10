using Meitou.Simulation;
using Meitou.Simulation.Bodies;
using Meitou.Simulation.Combat;

namespace SparringMeitou;

/// <summary>
/// What the game asks and tells during a fight, and what the rest of the program may read. <see cref="Gain"/> and <see cref="Allows"/> run on any
/// thread, so they read only what <see cref="Publish"/> made in the last serial step; the others run serially.
/// </summary>
internal sealed partial class SparSystem
{
    /// <summary>
    /// A fighter in a fight under way: its opponent, the share of its experience it keeps, whether it is a prisoner bout, and whether it is the
    /// prisoner of it.
    /// </summary>
    readonly record struct Live(CharacterId Opponent, float Experience, bool Bout, bool Prisoner, Bout? Teams, bool Eliminated);

    static readonly Dictionary<CharacterId, Live> NoneLive = [];

    volatile Dictionary<CharacterId, Live> _live = NoneLive;

    // ---------- the blows ----------

    /// <summary>
    /// A blow about to land: between the two fighters it is softened; a stray one does not reach a bystander, and the player's side does not shoot or
    /// clip a prisoner in its bout. A finishing blow is made harder each time.
    /// </summary>
    public void HitLanding(World world, ref PendingHit hit)
    {
        if (_bouts.Count == 0) return;

        var bout = Find(hit.Attacker);
        if (hit.Source == CombatHitSource.Execution)
        {
            if (bout is { Striking: true } && bout.Killer?.Id == hit.Attacker && bout.Of(hit.Victim) is not null)
                hit.Packet = Scaled(hit.Packet, SparRules.FinishingScale(bout.Blows));
            return;
        }

        if (bout is null or { Locked: true })
        {
            if (Find(hit.Victim) is { Locked: false } theirs && theirs.Of(hit.Victim) is { Out: true } && OnPlayersSide(world, hit.Attacker)
                && (!hit.Intended || hit.Source == CombatHitSource.Projectile))
                hit.Cancelled = true;
            return;
        }

        var table = world.Characters;
        if (bout.Of(hit.Victim) is null)
        {
            if (hit.Intended) return;
            if (bout.Rules is not null || table.TryResolveNext(hit.Attacker, out int a) && table.TryResolveNext(hit.Victim, out int v)
                && table.Cold(a)?.Faction == table.Cold(v)?.Faction)
                hit.Cancelled = true;
            return;
        }

        if (bout.IsTeam && (!bout.Opposes(hit.Attacker, hit.Victim)
            || bout.Of(hit.Attacker) is { Eliminated: true } || bout.Of(hit.Victim) is { Eliminated: true }))
        {
            hit.Cancelled = true;
            return;
        }

        bool safe = SafeOf(bout);
        float room = float.MaxValue;
        if (safe && table.TryResolveNext(hit.Victim, out int victim) && table.Cold(victim)?.Medical is { } medical)
            foreach (var part in medical.Parts)
                if (CanBeHit(part)) room = MathF.Min(room, SparRules.Room(part.Flesh, part.Stun, part.Rig, part.MaxHp));

        float scale = SparRules.Scale(hit.Packet.Sum, DamageOf(bout), safe, room);
        if (scale < 1) hit.Packet = Scaled(hit.Packet, scale);
    }

    static DamagePacket Scaled(DamagePacket packet, float scale) =>
        packet with { Cut = packet.Cut * scale, Blunt = packet.Blunt * scale, Pierce = packet.Pierce * scale, Stun = packet.Stun * scale };

    static bool OnPlayersSide(World world, CharacterId who)
    {
        var table = world.Characters;
        return who.Slot >= 0 && who.Slot < table.HighWater && table.Cold(who.Slot) is { } cold && cold.Faction == world.Player.Faction;
    }

    /// <summary>
    /// A blow that landed: counted; from anyone else, it ends the fight so that the fighter can defend itself.
    /// </summary>
    public void HitResolved(World world, in CombatHit hit)
    {
        var attacker = hit.Attacker;
        for (int i = _care.Count - 1; i >= 0; i--)
            if (_care[i] is var care && care.Who == hit.Victim && care.Opponent != hit.Attacker
                && (care.OtherOpponents is null || !Array.Exists(care.OtherOpponents, enemy => enemy == attacker)))
                _care.RemoveAt(i);

        if (_bouts.Count == 0 || Find(hit.Victim) is not { } bout) return;
        if (bout.Of(hit.Attacker) is not { } striker || !bout.Opposes(hit.Attacker, hit.Victim))
        {
            bout.Attacked = true;
            return;
        }

        striker.Hits++;
        striker.Damage += hit.Damage.Cut + hit.Damage.Pierce + hit.Damage.Blunt + hit.Damage.ExtraStun;
        bout.LastContact = world.Tick;
    }

    /// <summary>
    /// A fighter died: who killed it is known only now.
    /// </summary>
    public void Died(World world, in CharacterDeath death)
    {
        if (Find(death.Victim)?.Of(death.Victim) is not { } fighter) return;

        fighter.Dead = true;
        fighter.Killer = death.Killer;
    }

    // ---------- asked on any thread ----------

    /// <summary>
    /// The experience of a fight under way: what its blows train and the toughness of a knockout, for both fighters. Walking there and everything
    /// else is not the spar's.
    /// </summary>
    public float Gain(World world, in ExperienceGain gain) =>
        gain.Source is ExperienceSource.Combat or ExperienceSource.Injury && _live.TryGetValue(gain.Character, out var fighter) && !fighter.Eliminated
            ? gain.Amount * fighter.Experience
            : gain.Amount;

    /// <summary>
    /// In a prisoner bout the two choose nobody else to fight, and nobody on the player's side chooses the prisoner. An attack the player orders is
    /// always allowed (its first blow ends the bout), and so is a real enemy's. Spars need none of this: squadmates do not attack each other.
    /// </summary>
    public bool Allows(World world, in EngageAsk ask)
    {
        var live = _live;
        if (live.Count == 0 || ask.Picked) return true;
        if (live.TryGetValue(ask.Attacker, out var fighter))
        {
            if (fighter.Bout) return fighter.Opponent == ask.Target;
            if (fighter.Teams is { } teams)
                return !fighter.Eliminated && live.TryGetValue(ask.Target, out var opponent) && !opponent.Eliminated
                    && teams.Opposes(ask.Attacker, ask.Target);
        }
        return !(live.TryGetValue(ask.Target, out var target) && target.Prisoner && OnPlayersSide(world, ask.Attacker));
    }

    // ---------- what is published ----------

    /// <summary>
    /// Makes what the other threads read. Serial steps only.
    /// </summary>
    void Publish()
    {
        if (_bouts.Count == 0)
        {
            if (_live.Count > 0) _live = NoneLive;
            if (_rings.Length > 0) _rings = [];
            if (Fighters.Count > 0) Fighters = new Dictionary<CharacterId, CharacterId>();
            _status = "Sparring: nobody is sparring";
            return;
        }

        var live = new Dictionary<CharacterId, Live>();
        var fighters = new Dictionary<CharacterId, CharacterId>();
        var rings = new List<Ring>();
        foreach (var bout in _bouts)
        {
            foreach (var fighter in bout.Members)
            {
                var opponent = (bout.OnA(fighter) ? bout.B : bout.A).Id;
                if (bout.Rules is null) fighters[fighter.Id] = opponent;
                if (bout.Locked) continue;

                live[fighter.Id] = new Live(opponent, ExperienceOf(bout) / 100f, bout.Rules is not null, fighter.Out, bout.IsTeam ? bout : null, fighter.Eliminated);

                // The one finishing a fight to the death may have to step out to a body that rolled over the edge.
                if (!fighter.Eliminated && fighter.Inside && bout.KillingSince < 0) rings.Add(new Ring(fighter.Id, bout.Centre, bout.Radius));
            }
        }

        _live = live;
        _rings = [.. rings];
        Fighters = fighters;
        _status = $"Sparring: {_bouts.Count(b => b.Rules is null)} spar(s) and {_bouts.Count(b => b.Rules is not null)} prisoner bout(s) running";
    }

    void PublishApiView(World world)
    {
        var candidates = new Dictionary<CharacterId, Candidate>();
        var table = world.Characters;
        for (int slot = 0; slot < table.HighWater; slot++)
        {
            if (!table.Next[slot].Alive || table.Cold(slot) is not { } cold || !cold.IsPlayer && PlayersCage(world, cold) is null) continue;

            var id = table.IdOf(slot);
            string? arena = InArena(id) ? "in an arena bout" : null;
            candidates[id] = new Candidate(Refusal(cold) ?? arena, BoutRefusal(world, cold, false) ?? arena,
                cold.Medical is { } medical && TooHurt(medical), cold.IsImprisoned);
        }

        var opponents = new Dictionary<CharacterId, CharacterId>();
        var running = new HashSet<long>();
        foreach (var bout in _bouts)
        {
            if (bout.Rules is null) continue;
            running.Add(bout.Id);
            opponents[bout.A.Id] = bout.B.Id;
            opponents[bout.B.Id] = bout.A.Id;
        }

        var teamOpponents = new Dictionary<CharacterId, CharacterId[]>();
        foreach (var bout in _bouts)
        {
            if (!bout.IsTeam) continue;
            var a = new[] { bout.A.Id }.Concat(bout.ExtraA.Select(f => f.Id)).ToArray();
            var b = new[] { bout.B.Id }.Concat(bout.ExtraB.Select(f => f.Id)).ToArray();
            foreach (var id in a) teamOpponents.Add(id, b);
            foreach (var id in b) teamOpponents.Add(id, a);
        }

        ApiView = new SparApiView(true, Fighters, candidates, opponents, running) { TeamOpponents = teamOpponents };
    }

    /// <summary>
    /// Whether a character can fight, as of the last tick: why it cannot spar, why it cannot be in a prisoner bout (too hurt left out, as that
    /// depends on the bout's rules), whether it is too hurt for a safe one, and whether it is in a cage.
    /// </summary>
    internal sealed record Candidate(string? Spar, string? Bout, bool Hurt, bool Caged);

    internal sealed record SparApiView(bool Ready, IReadOnlyDictionary<CharacterId, CharacterId> Opponents,
        IReadOnlyDictionary<CharacterId, Candidate> Candidates, IReadOnlyDictionary<CharacterId, CharacterId> BoutOpponents,
        IReadOnlySet<long> Running)
    {
        internal IReadOnlyDictionary<CharacterId, CharacterId[]> TeamOpponents { get; init; } =
            new Dictionary<CharacterId, CharacterId[]>();

        internal bool IsSparHit(CharacterId attacker, CharacterId victim) =>
            TeamOpponents.TryGetValue(attacker, out var enemies) ? Array.IndexOf(enemies, victim) >= 0
                : Opponents.TryGetValue(attacker, out var opponent) && opponent == victim;

        internal static readonly SparApiView Empty = new(false, new Dictionary<CharacterId, CharacterId>(), new Dictionary<CharacterId, Candidate>(),
            new Dictionary<CharacterId, CharacterId>(), new HashSet<long>());
    }

    internal static bool CanSpar(CharacterId a, CharacterId b, out string? reason)
    {
        var view = Current?.ApiView ?? SparApiView.Empty;
        reason = Pair(view, a, b, out var first, out var second) ?? first!.Spar ?? second!.Spar;
        return reason is null;
    }

    internal static bool CanStartPrisonerBout(CharacterId a, CharacterId b, PrisonerBoutRules rules, out string? reason)
    {
        var view = Current?.ApiView ?? SparApiView.Empty;
        bool Busy(CharacterId who) => view.Opponents.ContainsKey(who) || view.BoutOpponents.ContainsKey(who);

        string? pair = Pair(view, a, b, out var first, out var second);
        reason = rules.Problem() ?? (a != b && (Busy(a) || Busy(b)) ? AlreadyFighting : null) ?? pair ?? first!.Bout ?? second!.Bout
            ?? PairRefusal(rules, first.Caged, second!.Caged)
            ?? (rules is { KeepSafe: true, ToTheDeath: false } && (first.Hurt || second.Hurt) ? BadlyHurt : null);
        return reason is null;
    }

    static string? Pair(SparApiView view, CharacterId a, CharacterId b, out Candidate? first, out Candidate? second)
    {
        (first, second) = (null, null);
        if (!view.Ready) return "world is not ready";
        if (a.IsNone || b.IsNone || a == b) return SameTwice;
        if (!view.Candidates.TryGetValue(a, out first)) return "first character is unavailable";
        return view.Candidates.TryGetValue(b, out second) ? null : "second character is unavailable";
    }

    /// <summary>
    /// The F10 row.
    /// </summary>
    internal string Status() => $"{_status}; {SparOptions.Current.Describe()}";
}
