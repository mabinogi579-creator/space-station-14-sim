using Content.Server.Administration;
using Content.Shared.Administration;
using Robust.Shared.Console;

namespace Content.Server._Colony.Work;

/// <summary>
/// colonysolar        report each solar array and the next tile engineering would lay cable on
/// colonysolar wire   tell engineering the solars need wiring now (normally the lead spots it on the power monitor)
/// </summary>
[AdminCommand(AdminFlags.Debug)]
public sealed class ColonySolarCommand : IConsoleCommand
{
    [Dependency] private IEntityManager _ent = default!;

    public string Command => "colonysolar";
    public string Description => "Solar array wiring report; 'colonysolar wire' sends engineering out to wire them.";
    public string Help => "colonysolar [wire]";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        shell.WriteLine(_ent.System<ColonyDutySystem>().DebugSolarReport(args.Length > 0 && args[0] == "wire"));
    }
}
