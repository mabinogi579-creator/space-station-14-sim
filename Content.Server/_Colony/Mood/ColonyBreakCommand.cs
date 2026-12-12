using Content.Server.Administration;
using Content.Shared.Administration;
using Content.Shared._Colony.Mood;
using Robust.Shared.Console;

namespace Content.Server._Colony.Mood;

/// <summary>
/// Testing mental breaks and inspiration without waiting for someone to get miserable:
///   colonybreak Damon            (a random kind of break for colonists with "Damon" in their name)
///   colonybreak Damon Insult     (a particular kind: Sulk, Hide, Insult, Daze, Cry, Berserk, Sabotage, Panic)
///   colonyinspire Damon
/// </summary>
[AdminCommand(AdminFlags.Debug)]
public sealed class ColonyBreakCommand : IConsoleCommand
{
    [Dependency] private IEntityManager _ent = default!;

    public string Command => "colonybreak";
    public string Description => "Gives matching colonists a mental break (Sulk, Hide, Insult, Daze, Cry, Berserk, Sabotage, Panic).";
    public string Help => "colonybreak <part of name> [kind]";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1)
        {
            shell.WriteError("Usage: " + Help);
            return;
        }

        BreakKind? kind = null;
        if (args.Length > 1)
        {
            if (!Enum.TryParse<BreakKind>(args[1], true, out var k))
            {
                shell.WriteError("Kinds: Sulk, Hide, Insult, Daze, Cry, Berserk, Sabotage, Panic");
                return;
            }

            kind = k;
        }

        var sys = _ent.System<ColonyBreakdownSystem>();
        var kinds = Enum.GetValues<BreakKind>();
        var count = 0;
        var query = _ent.EntityQueryEnumerator<ColonyMoodComponent, MetaDataComponent>();
        while (query.MoveNext(out var uid, out _, out var meta))
        {
            if (!meta.EntityName.Contains(args[0], StringComparison.OrdinalIgnoreCase))
                continue;

            var chosen = kind ?? kinds[Random.Shared.Next(kinds.Length)];
            sys.StartBreak(uid, chosen);
            shell.WriteLine($"{meta.EntityName}: {chosen}");
            count++;
        }

        if (count == 0)
            shell.WriteLine("No matching colonists.");
    }
}

[AdminCommand(AdminFlags.Debug)]
public sealed class ColonyInspireCommand : IConsoleCommand
{
    [Dependency] private IEntityManager _ent = default!;

    public string Command => "colonyinspire";
    public string Description => "Strikes matching colonists with inspiration (they work much faster for 4 minutes).";
    public string Help => "colonyinspire <part of name>";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length < 1)
        {
            shell.WriteError("Usage: " + Help);
            return;
        }

        var sys = _ent.System<ColonyBreakdownSystem>();
        var count = 0;
        var query = _ent.EntityQueryEnumerator<ColonyMoodComponent, MetaDataComponent>();
        while (query.MoveNext(out var uid, out _, out var meta))
        {
            if (!meta.EntityName.Contains(args[0], StringComparison.OrdinalIgnoreCase))
                continue;

            sys.Inspire(uid);
            shell.WriteLine($"{meta.EntityName}: inspired");
            count++;
        }

        if (count == 0)
            shell.WriteLine("No matching colonists.");
    }
}
