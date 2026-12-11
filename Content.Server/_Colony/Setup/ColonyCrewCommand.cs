using Content.Server.Administration;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server._Colony.Setup;

/// <summary>Spawns the scenario's crew without anyone connecting. For testing on a server with no players.</summary>
[AdminCommand(AdminFlags.Debug)]
public sealed class ColonyCrewCommand : IConsoleCommand
{
    [Dependency] private readonly IEntityManager _ent = default!;

    public string Command => "colonycrew";
    public string Description => "Spawns the colony crew now, even with no players connected.";
    public string Help => "colonycrew";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        shell.WriteLine(_ent.System<ColonySetupSystem>().DebugSpawnCrew());
    }
}
