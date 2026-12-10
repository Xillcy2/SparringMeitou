Sparring for Meitou 0.4.0
=========================

Train your squad against each other. Select one of your characters, right-click another
squadmate and choose Spar. The two fight one on one, for real, and both earn combat
experience. Nobody else joins in.

Needs the newest Meitou. Built against Meitou 0.27.1-nightly.20261209.2.

Team sparring
- For a quick 2v1 or larger uneven match, select one side, right-click its opponent and choose
  Spar 2v1 (the number follows your selection).
- For 2v2 or any other lineup, select the first team, right-click an unselected squadmate and
  choose Set Team A. Select the second team, right-click a Team A fighter and choose Start Spar.
  The start option shows the matchup. Each team can have up to eight squadmates.
- A knocked-out fighter sits out the rest of the match, even if they wake up. The first team
  to lose all its fighters loses the match. If both teams go down together, it is a draw.
- For a team spar, the circle is centred on the first fighter in Team B's selection.

Rules of a spar
- Blows do half damage (setting).
- In a one-on-one spar, the first knockout decides the winner. The winner is announced.
- With "Keep sparring safe" on (the default) nobody dies or loses a limb: blows are held back,
  the spar stops before a serious injury, and anyone bleeding to death is healed, also while
  lying knocked out afterwards.
- If anyone else attacks a fighter, the spar breaks off so they can defend themselves.
- Give a fighter any other order, or right-click a fighter and choose Stop Sparring, to end it.
- Stances, Hold, Jobs and Follow are put back afterwards.

Settings (Esc > Settings > Mods > SparringMeitou)
- Damage while sparring (%): how much of a normal blow lands. 50 by default.
- Experience from sparring (%): how much of the usual combat and toughness experience a spar
  gives. 100 by default; lower it to keep training slow. 0 gives none.
- Sparring circle (metres): keeps both fighters this close to where the squadmate you
  right-clicked was standing, so a spar stays inside a dojo or a ring. 0 (the default) means no
  circle. It applies from the next spar.
- Keep sparring safe, and Announce the result: as above.

The sparring circle
- Fighters are not moved there first: each one is held once it steps inside.
- Steps that would carry a fighter out are stopped at the edge, along the walls as the game's
  own steps are, and never onto another floor or down a gap in this one.
- A fighter knocked more than 3 m out of the circle is let be; it is held again once the fight
  brings it back inside.
- There is no ring drawn on the ground.
- Known: the game itself sometimes lets a fighter sink through a gap in a floor beside
  furniture, with or without this mod. In a circle the fighters stay near the furniture, so you
  may see it more often. They come back up when they step out of the gap.

What's new in 0.3.0
- The experience slider and the sparring circle.
- Prisoner bouts for other mods (below).
- Fix: a stumble after a blow, or getting up after a knockdown, no longer ends a spar as if you
  had given an order.
- Spars saved with 0.2.0 are not carried over. If you saved in the middle of a spar with 0.2.0,
  the two may go on fighting for real (full damage, no safety) after that save is loaded: give
  them another order to stop them, and turn their Block, Passive, Hold, Ranged and Jobs back on
  if they were.

Based on the idea of the RE_Kenshi plugin "Sparring" (Steam Workshop 3776308916). This is a
separate implementation for Meitou and contains none of its code; that plugin is not needed.


For mod makers: the API
-----------------------
SparringMeitou.SparringApi. Version 2 added prisoner bouts; check
SparringApi.Version >= 2 before using them. Members are only ever added. Every method can be
called from any thread. The two events run on the simulation thread: a handler must not touch
the interface or change the world itself (queue a command instead), and must not throw.

Spars (version 1)
  CanSpar(a, b, out reason), IsSparring(id), OpponentOf(id), IsSparHit(attacker, victim), the
  SparEnded event (SparResult: both fighters, the winner or None, why it ended, each one's hits
  and damage), and the commands SparCommand(A, B) and StopSparCommand(Who). SparEnded continues
  to report one-on-one results. IsSparring and IsSparHit also recognise team matches.

Prisoner bouts (version 2)
  StartPrisonerBout(a, b, rules, out reason) starts a fight between two characters and returns
  its id, or 0 with a reason. Each fighter is one of the player's characters or a prisoner in
  one of the player's cages, and at least one is a prisoner. The bout starts at the next tick,
  where everything is checked again.

  PrisonerBoutRules (every one has a default; new PrisonerBoutRules() is a safe bout to a
  knockout with the prisoners put back):
    ToTheDeath        true: a knockout does not end it; the one still standing goes over and
                      finishes the other with the game's execution move. If nobody has died
                      after 60 seconds or 20 blows it ends as a knockout. A death is never
                      made up.
    KeepSafe          as the player's setting, for this bout (ignored with ToTheDeath).
    DamagePercent, ExperiencePercent, Announce
                      null: the player's settings.
    CircleRadius      metres, 2 to 30; 0: no circle, and a prisoner walks out of its cage.
                      With a circle a prisoner is put straight into it, and a player character
                      walks there first while the cage stays shut.
    CircleCentre      the middle; null: where the player character stands (two prisoners
                      with a circle need one). Its height picks the floor, so take it from
                      something standing there, such as a character.
    TimeLimitSeconds  0: no limit.
    ReturnPrisoners   true (default): living prisoners go back into their own cages with the
                      sentence they had. false: they are left free (the player is told).
    Tag               any text up to 200 characters; it comes back in the result.

  PrisonerBoutEnded is raised exactly once for every bout that was accepted, whatever ended it.
  PrisonerBoutResult has the id, your rules (with the tag), why it ended (KnockedOut, Died,
  TooHurt, Stopped, Ordered, Attacked, TimeLimit, Refused and so on), the winner or None, how
  many seconds they fought, and for each fighter: Who, WasPrisoner, Fate (Standing, KnockedOut,
  Dead, or Unknown when the character was no longer in the world), Lived, InCage, Killer, Hits
  and Damage. Unknown is never reported as a death.

  Also: CanStartPrisonerBout, StopPrisonerBout(id), IsPrisonerBoutRunning(id),
  PrisonerBoutOpponentOf(id), and PrisonerBoutCommand / StopPrisonerBoutCommand for a mod's own
  tick system (use NewBoutId() for the id). A bout running when the game is saved goes on after
  that save is loaded, with the same id; character ids change after a load, so match bouts by id
  or tag. Loading a different save drops the earlier game's bouts without a result. The player
  can end a bout with Stop Bout on either fighter's right-click menu.

  A bout follows the game's usual rules for a fight: what factions or a town's guards think of
  it is the game's. On open ground, with someone of the prisoners' faction watching, a fight
  between a player character and a prisoner changed relations by about 0.1 and gave no bounty;
  two prisoners fighting changed nothing. Towns were not tested.

Using it from your mod
  In your meitou.json:
    "dependencies": [ { "id": "SparringMeitou", "version": ">=0.3.0 <1.0.0" } ]
  and in your .csproj reference SparringMeitou.dll without copying it:
    <Reference Include="SparringMeitou" HintPath="...\SparringMeitou.dll" Private="false" />

    using SparringMeitou;

    // in Initialize: hear how your bouts end
    SparringApi.PrisonerBoutEnded += r =>
    {
        if (r.Rules.Tag != "my-arena") return;           // someone else's bout
        bool prisonerLived = r.B.Lived;                   // B is the second character you gave
        // runs on the simulation thread: queue whatever happens next as a command
    };

    // later, for example from a menu row
    long id = SparringApi.StartPrisonerBout(myFighter, prisoner,
        new PrisonerBoutRules { ToTheDeath = true, CircleRadius = 5, Tag = "my-arena" }, out string? why);
    if (id == 0) { /* show why */ }

  As an optional dependency, add "optional": true, and only name Sparring's types in a separate
  method marked [MethodImpl(MethodImplOptions.NoInlining)] that you call after
  ModContext.HasDependency("SparringMeitou") returns true.

  Without a dependency, the class can still be found by reflection:
    var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "SparringMeitou");
    var api = assembly?.GetType("SparringMeitou.SparringApi");


License
-------
The Meitou implementation source is licensed under GNU GPL version 3.0; see LICENSE. The
corresponding C# source is included in SparringMeitou-source.zip. The original RE_Kenshi plugin
is a separate work, its source is not included, and its license was not supplied with the
downloaded DLL. This license notice does not assert a license for that plugin.
