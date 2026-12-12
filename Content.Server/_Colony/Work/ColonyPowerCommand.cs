using System.Linq;
using Content.Server.Administration;
using Content.Server.Ame.Components;
using Content.Server.Power.Components;
using Content.Server.Solar.Components;
using Content.Server.Solar.EntitySystems;
using Content.Shared.Administration;
using Content.Shared.Power.Components;
using Robust.Shared.Console;

namespace Content.Server._Colony.Work;

/// <summary>
/// colonypower: where the station's power comes from and where it goes. Generation by source (AME, solars,
/// anything else running), what the machines and lights want, and whether the big batteries are filling or draining.
/// </summary>
[AdminCommand(AdminFlags.Debug)]
public sealed class ColonyPowerCommand : IConsoleCommand
{
    [Dependency] private IEntityManager _ent = default!;

    public string Command => "colonypower";
    public string Description => "Station power report: generation by source, demand, and battery charge.";
    public string Help => "colonypower";

    public void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        var meta = _ent.GetEntityQuery<MetaDataComponent>();

        // Generation.
        float ame = 0, solarNow = 0, other = 0;
        var otherBy = new Dictionary<string, float>();
        var suppliers = _ent.EntityQueryEnumerator<PowerSupplierComponent>();
        while (suppliers.MoveNext(out var uid, out var sup))
        {
            if (_ent.HasComponent<AmeControllerComponent>(uid))
                ame += sup.CurrentSupply;
            else if (_ent.HasComponent<SolarPanelComponent>(uid))
                solarNow += sup.CurrentSupply;
            else if (sup.CurrentSupply > 0)
            {
                other += sup.CurrentSupply;
                var name = meta.GetComponent(uid).EntityPrototype?.ID ?? "?";
                otherBy[name] = otherBy.GetValueOrDefault(name) + sup.CurrentSupply;
            }
        }

        var solar = _ent.System<PowerSolarSystem>();
        int panels = 0, lit = 0;
        float coverage = 0;
        var panelQuery = _ent.EntityQueryEnumerator<SolarPanelComponent>();
        while (panelQuery.MoveNext(out _, out var panel))
        {
            panels++;
            coverage += panel.Coverage;
            if (panel.Coverage > 0.05f)
                lit++;
        }

        var aim = Math.Abs((solar.TargetPanelRotation - solar.TowardsSun).Reduced().Degrees);
        shell.WriteLine("=== Generation ===");
        shell.WriteLine($"AME:    {ame / 1000:0.0} kW");
        shell.WriteLine($"Solars: {solarNow / 1000:0.0} kW now, {solar.TotalPanelPower / 1000:0.0} kW possible; {panels} panels, {lit} catching sun, average coverage {(panels > 0 ? coverage / panels : 0):P0}; aimed {aim:0}° off the sun");
        shell.WriteLine($"Other:  {other / 1000:0.0} kW {string.Join(", ", otherBy.Select(kv => $"{kv.Key} {kv.Value / 1000:0.0}"))}");

        // Demand: every machine and light that wants power, powered or not.
        float want = 0, got = 0;
        int receivers = 0, unpowered = 0;
        var loads = _ent.EntityQueryEnumerator<ApcPowerReceiverComponent>();
        while (loads.MoveNext(out _, out var rec))
        {
            if (rec.NeedsPower == false)
                continue;
            receivers++;
            want += rec.Load;
            got += rec.PowerReceived;
            if (!rec.Powered)
                unpowered++;
        }

        float bigWant = 0;
        var consumers = _ent.EntityQueryEnumerator<PowerConsumerComponent>();
        while (consumers.MoveNext(out _, out var con))
            bigWant += con.DrawRate;

        shell.WriteLine("=== Demand ===");
        shell.WriteLine($"Machines and lights: {want / 1000:0.0} kW wanted, {got / 1000:0.0} kW getting it ({receivers} devices, {unpowered} unpowered)");
        shell.WriteLine($"Direct high/medium-voltage loads: {bigWant / 1000:0.0} kW");

        // Storage.
        shell.WriteLine("=== Batteries (SMES) ===");
        var batteries = _ent.EntityQueryEnumerator<PowerNetworkBatteryComponent, BatteryComponent>();
        var batterySys = _ent.System<Content.Shared.Power.EntitySystems.SharedBatterySystem>();
        float inTotal = 0, outTotal = 0;
        while (batteries.MoveNext(out var uid, out var net, out var bat))
        {
            var id = meta.GetComponent(uid).EntityPrototype?.ID ?? "?";
            if (!id.Contains("SMES", StringComparison.OrdinalIgnoreCase))
                continue;

            inTotal += net.CurrentReceiving;
            outTotal += net.CurrentSupply;
            shell.WriteLine($"{id} {uid}: {batterySys.GetChargeLevel((uid, bat)):P0}, charging {net.CurrentReceiving / 1000:0.0} kW, supplying {net.CurrentSupply / 1000:0.0} kW");
        }

        shell.WriteLine($"SMES total: in {inTotal / 1000:0.0} kW, out {outTotal / 1000:0.0} kW ({(inTotal >= outTotal ? "charging" : "DRAINING")})");

        if (args.Length > 0 && args[0] == "nets")
            Nets(shell);

    }

    /// <summary>Which high-voltage network each generator and SMES sits on, to find parts not wired to the grid.</summary>
    private void Nets(IConsoleShell shell)
    {
        var xforms = _ent.System<SharedTransformSystem>();
        string Net(EntityUid uid, string node) =>
            _ent.TryGetComponent(uid, out Content.Shared.NodeContainer.NodeContainerComponent? nc) && nc.Nodes.TryGetValue(node, out var n)
                ? (n.NodeGroup as Content.Server.NodeContainer.NodeGroups.BaseNodeGroup)?.NetId.ToString() ?? "none"
                : "-";

        shell.WriteLine("=== HV networks ===");
        var ames = _ent.EntityQueryEnumerator<AmeControllerComponent>();
        while (ames.MoveNext(out var uid, out _))
            shell.WriteLine($"AME controller at {xforms.GetWorldPosition(uid)}: net {Net(uid, "input")}/{Net(uid, "output")}");

        var panelNets = new Dictionary<string, (int Count, System.Numerics.Vector2 Sum)>();
        var panels = _ent.EntityQueryEnumerator<SolarPanelComponent>();
        while (panels.MoveNext(out var uid, out _))
        {
            var net = Net(uid, "output");
            var cur = panelNets.GetValueOrDefault(net);
            panelNets[net] = (cur.Count + 1, cur.Sum + xforms.GetWorldPosition(uid));
        }

        foreach (var (net, (count, sum)) in panelNets)
            shell.WriteLine($"Solar panels on net {net}: {count}, around {sum / count}");

        var smes = _ent.EntityQueryEnumerator<PowerNetworkBatteryComponent, MetaDataComponent>();
        while (smes.MoveNext(out var uid, out _, out var meta))
        {
            if (meta.EntityPrototype?.ID.Contains("SMES") != true && meta.EntityPrototype?.ID.Contains("Substation") != true)
                continue;
            shell.WriteLine($"{meta.EntityPrototype!.ID} at {xforms.GetWorldPosition(uid)}: in net {Net(uid, "input")}, out net {Net(uid, "output")}");
        }
    }
}
