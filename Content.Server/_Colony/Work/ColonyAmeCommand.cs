using System.Linq;
using Content.Server.Administration;
using Content.Server.Ame.Components;
using Content.Shared.Administration;
using Content.Shared.Ame.Components;
using Robust.Server.GameObjects;
using Robust.Shared.Console;

namespace Content.Server._Colony.Work;

/// <summary>
/// For testing the antimatter engine without waiting for the engineers:
///   colonyame            report what every AME controller and core is doing (what the controller screen
///                        shows, and what each core piece is being drawn as)
///   colonyame build      set it up instantly exactly as the engineers' plan says, fuel it and start it
///   colonyame jam        wedge the controller into a corner of the block, unfuelled, to test how they recover
/// </summary>
[AdminCommand(AdminFlags.Debug)]
public sealed class ColonyAmeCommand : IConsoleCommand
{
    [Dependency] private readonly IEntityManager _ent = default!;

    public string Command => "colonyame";
    public string Description => "Reports the antimatter engine's state, or builds it instantly per the engineers' plan.";
    public string Help => "colonyame [build|jam]";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var duties = _ent.System<ColonyDutySystem>();
        if (args.Length > 0 && args[0] == "build")
        {
            shell.WriteLine(duties.DebugBuildAme());
            return;
        }

        if (args.Length > 0 && args[0] == "jam")
        {
            shell.WriteLine(duties.DebugJamAme());
            return;
        }

        shell.WriteLine(duties.DebugAmeReport());
        var appearance = _ent.System<AppearanceSystem>();
        var query = _ent.EntityQueryEnumerator<AmeShieldComponent>();
        while (query.MoveNext(out var uid, out var shield))
        {
            if (!shield.IsCore)
                continue;

            appearance.TryGetData<bool>(uid, AmeShieldVisuals.Core, out var coreVisible);
            appearance.TryGetData<AmeCoreState>(uid, AmeShieldVisuals.CoreState, out var state);
            var light = _ent.TryGetComponent<Robust.Server.GameObjects.PointLightComponent>(uid, out var pl)
                ? $"light {(pl.Enabled ? "on" : "off")} radius {pl.Radius}"
                : "no light";
            shell.WriteLine($"core {_ent.ToPrettyString(uid)}: drawn as core {coreVisible}, glow {state}, {light}");
        }
    }
}
