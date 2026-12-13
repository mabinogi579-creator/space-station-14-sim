using System.Linq;
using Content.Server.Ame.Components;
using Content.Server.Power.Components;
using Content.Server.Power.Generator;
using Content.Server.Movement.Components;
using Content.Server.Solar.Components;
using Content.Server._Colony.Ai;
using Content.Shared.DoAfter;
using Content.Shared.Materials;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.NodeContainer;
using Content.Shared.NodeContainer.NodeGroups;
using Content.Shared.Power;
using Content.Shared.Power.Components;
using Content.Shared.Power.Generator;
using Content.Shared.Stacks;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server._Colony.Work;

/// <summary>
/// Power planning, and the P.A.C.M.A.N. generators.
///
/// The lead reads the power monitor's totals (what the station's generators make against what its machines draw).
/// When the station is drawing more than it makes, engineering brings up the portable generators the station has,
/// biggest first: S.U.P.E.R.P.A.C.M.A.N. (uranium, 50 kW), then P.A.C.M.A.N. (plasma, 30 kW). All real mechanics:
/// pull it onto a free tile of the main high-voltage cable, wrench it down, make sure its output is switched to HV,
/// feed it sheets by hand, set it to full power and tug the start cord until it catches (it doesn't always).
/// When there's power to spare again and the batteries are nearly full, they shut them down to save fuel.
/// Running out of fuel is called in so cargo knows to order more.
/// </summary>
public sealed partial class ColonyDutySystem
{
    [Dependency] private SharedDoAfterSystem _doAfter = default!;
    [Dependency] private PowerSwitchableSystem _switchable = default!;
    [Dependency] private GeneratorSystem _generators = default!;

    /// <summary>Engineering knows the station is drawing more than it makes.</summary>
    private bool _powerShort;

    /// <summary>Engineering knows there's power to spare and the batteries are nearly full.</summary>
    private bool _powerSpare;

    /// <summary>Spots a machine couldn't be dragged onto (no way to stand beside it): try somewhere else.</summary>
    private readonly HashSet<Vector2i> _badHaulTiles = new();

    private void ResetGenerators()
    {
        _badHaulTiles.Clear();
        _powerShort = false;
        _powerSpare = false;
        _known = null;
    }

    // ------------------------------------------------------------------ what the monitor says

    /// <summary>
    /// The power monitor's totals: generation against load, and the batteries. Sets whether engineering needs
    /// more power, or has some to spare.
    /// </summary>
    private void ReadDemand(EntityUid who, float batteryLevel)
    {
        float made = 0, wanted = 0;
        var supplies = EntityQueryEnumerator<PowerSupplierComponent>();
        while (supplies.MoveNext(out _, out var sup))
            made += sup.CurrentSupply;

        var loads = EntityQueryEnumerator<ApcPowerReceiverComponent>();
        while (loads.MoveNext(out _, out var rec))
        {
            if (rec.NeedsPower)
                wanted += rec.Load;
        }

        _known = (made, wanted, batteryLevel, _timing.CurTime);
        _powerShort = made < wanted * 0.97f;
        _powerSpare = made > wanted * 1.1f && batteryLevel > 0.6f;

        Think(who, $"monitor-demand{(int) (made / 5000)}-{(int) (wanted / 5000)}",
            $"{Name(who)} reads the totals on the power monitor: making {made / 1000:0} kW, the station wants {wanted / 1000:0} kW");

        // Nobody's told what to do about it. Everyone hears how bad it is and decides for themselves.
        var emergency = Emergency();
        if (emergency > 0.5f)
            Radio(who, "power-critical", $"Batteries are down to {batteryLevel * 100:0}% and we're only making {made / 1000:0} of {wanted / 1000:0} kW. Whatever you can get running, get it running.", 240f);
        else if (emergency > 0f)
            Radio(who, "power-low", $"Batteries are at {batteryLevel * 100:0}% and still dropping. We need more power on the line.", 400f);
        else if (_powerSpare && AnyGeneratorRunning())
            Radio(who, "power-spare", "We're making more than we need now. No point burning fuel in the portables.", 600f);
    }

    /// <summary>What engineering last learned from the power monitor (or nothing yet).</summary>
    private (float Made, float Wanted, float Battery, TimeSpan At)? _known;

    /// <summary>
    /// How dire the power situation is, as far as engineering knows: 0 while the batteries have plenty or the
    /// station is making enough, rising to 1 as a draining battery heads for empty. Emergency kit is only worth it
    /// when this is high.
    /// </summary>
    private float Emergency()
    {
        if (_known is not { } k || k.Battery < 0 || k.Made >= k.Wanted * 0.97f)
            return 0f;

        return Math.Clamp((0.45f - k.Battery) / 0.35f, 0f, 1f);
    }

    /// <summary>The fraction of the station's demand that isn't being met (1 if nobody's read the monitor yet).</summary>
    private float Deficit()
    {
        if (_known is not { } k || k.Wanted <= 0)
            return 1f;

        return Math.Clamp((k.Wanted - k.Made) / k.Wanted, 0f, 1f);
    }

    private bool AnyGeneratorRunning()
    {
        var query = EntityQueryEnumerator<PortableGeneratorComponent, FuelGeneratorComponent>();
        while (query.MoveNext(out _, out _, out var fuel))
        {
            if (fuel.On)
                return true;
        }

        return false;
    }

    /// <summary>The big portable generators (not the J.R.s, which are for single rooms), biggest first.</summary>
    private IEnumerable<EntityUid> Generators(EntityUid? grid)
    {
        var list = new List<(EntityUid, float)>();
        var query = EntityQueryEnumerator<PortableGeneratorComponent, FuelGeneratorComponent, PowerSwitchableComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var fuel, out _, out var xform))
        {
            if (xform.GridUid == grid && grid != null && HasComp<SolidFuelGeneratorAdapterComponent>(uid))
                list.Add((uid, fuel.MaxTargetPower));
        }

        return list.OrderByDescending(g => g.Item2).Select(g => g.Item1);
    }

    // ------------------------------------------------------------------ the work

    private Duty? GeneratorDuty(EntityUid who, EntityUid station)
    {
        if (Transform(who).GridUid is not { } gridUid || !TryComp(gridUid, out MapGridComponent? grid))
            return null;

        // Shutting down when there's power to spare.
        if (_powerSpare)
        {
            foreach (var gen in Generators(gridUid))
            {
                if (!Comp<FuelGeneratorComponent>(gen).On || IsClaimedByOther($"gen{gen}", who))
                    continue;

                Claim($"gen{gen}", who, 60);
                return new Duty
                {
                    Kind = DutyKind.StopGenerator, Target = gen, Spot = Transform(gen).Coordinates, Range = ReachRange,
                    Duration = 1f, Key = $"gen{gen}",
                    Note = $"{Name(who)} goes to shut down the {Name(gen)} to save fuel",
                };
            }

            return null;
        }

        // Emergency kit: only considered at all once things are getting dire (how much it's worth is weighed later).
        if (Emergency() <= 0f)
            return null;

        foreach (var gen in Generators(gridUid))
        {
            if (IsClaimedByOther($"gen{gen}", who))
                continue;

            var duty = NextGeneratorStep(who, station, gen, gridUid, grid);
            if (duty == null)
                continue;

            Claim($"gen{gen}", who, 90);
            return duty;
        }

        return null;
    }

    /// <summary>What this generator needs next to be running on the main HV line: placed, set to HV, fuelled, started.</summary>
    private Duty? NextGeneratorStep(EntityUid who, EntityUid station, EntityUid gen, EntityUid gridUid, MapGridComponent grid)
    {
        var fuel = Comp<FuelGeneratorComponent>(gen);
        var xform = Transform(gen);
        var name = Name(who);
        var genName = Name(gen);

        if (fuel.On)
        {
            // Running, but they still check it's on the main line now and then; nothing to do otherwise.
            return null;
        }

        var mainNet = MainHvNet();
        var tile = _map.TileIndicesFor(gridUid, grid, xform.Coordinates);
        var onMain = xform.Anchored && HvNetOn(gridUid, grid, tile) is { } net && net == mainNet;

        // 1. Placed on the main HV cable and bolted down.
        if (!onMain)
        {
            if (xform.Anchored)
            {
                return new Duty
                {
                    Kind = DutyKind.UnboltMachine, Target = gen, Spot = xform.Coordinates, Range = ReachRange, Duration = 1f,
                    Key = $"gen{gen}", Note = $"{name} unbolts the {genName} to move it onto the main power line",
                };
            }

            var spot = FreeHvTile(gridUid, grid, mainNet, tile);
            if (spot == null)
            {
                Think(who, $"gen-nospot{gen}", $"{name} can't find a free spot on the main HV line for the {genName}");
                return null;
            }

            if (_pulling.GetPulling(who) != gen)
            {
                if (TryComp(gen, out PullableComponent? pullable) && pullable.Puller != null)
                    return null; // someone else has it

                return new Duty
                {
                    Kind = DutyKind.GrabMachine, Target = gen, Spot = xform.Coordinates, Range = 1.3f, Duration = 0.5f,
                    Key = $"gen{gen}", Note = $"{name} grabs the {genName} to drag it onto the HV line",
                };
            }

            // Stand next to the spot and push it on, then wrench it down.
            var stand = Neighbour(gridUid, grid, spot.Value, gen);
            return new Duty
            {
                Kind = DutyKind.HaulMachine, Target = gen, Tile = spot.Value,
                Spot = _map.GridTileToLocal(gridUid, grid, stand ?? spot.Value), Range = 0.6f, Duration = 0.5f,
                Key = $"gen{gen}", Note = $"{name} drags the {genName} over to the HV cable",
            };
        }

        // 2. Output switched to high voltage (only while it's off).
        if (_switchable.GetVoltage(gen) != SwitchableVoltage.HV)
        {
            return new Duty
            {
                Kind = DutyKind.SwitchGeneratorOutput, Target = gen, Spot = xform.Coordinates, Range = ReachRange, Duration = 1f,
                Key = $"gen{gen}", Note = $"{name} switches the {genName}'s output to high voltage",
            };
        }

        // 3. Fuel: a stack of the right sheets in hand, fed in.
        if (_generators.GetFuel(gen) < 1f || TryComp(gen, out SolidFuelGeneratorAdapterComponent? solid) && _generators.GetFuel(gen) < 5f)
        {
            var material = Comp<SolidFuelGeneratorAdapterComponent>(gen).FuelMaterial;
            var held = _hands.EnumerateHeld(who).FirstOrDefault(h => SheetOf(h, material, inHand: true));
            if (held.IsValid())
            {
                return new Duty
                {
                    Kind = DutyKind.FuelGenerator, Target = gen, Item = held, Spot = xform.Coordinates, Range = ReachRange,
                    Duration = 1.5f, Key = $"gen{gen}", Note = $"{name} feeds {material.ToString().ToLower()} sheets into the {genName}",
                };
            }

            var sheets = NearestLoose(station, who, e => SheetOf(e, material) && !IsClaimedByOther($"item{e}", who));
            if (sheets == null)
            {
                Think(who, $"gen-nofuel{material}", $"{name} needs {material.ToString().ToLower()} sheets for the {genName}, but there are none left");
                Radio(who, $"gen-nofuel{material}", $"We're out of {material.ToString().ToLower()} for the {genName}. Cargo will need to order some.", 600f);
                return null;
            }

            return new Duty
            {
                Kind = DutyKind.FetchItem, Target = sheets.Value, Spot = Transform(sheets.Value).Coordinates, Range = ReachRange,
                Duration = 0.5f, Key = $"item{sheets}", Note = $"{name} grabs {material.ToString().ToLower()} sheets to fuel the {genName}",
            };
        }

        // 4. Full power, and start it.
        return new Duty
        {
            Kind = DutyKind.StartGenerator, Target = gen, Spot = xform.Coordinates, Range = 1.3f, Duration = 1f,
            Key = $"gen{gen}", Note = $"{name} sets the {genName} to full power and pulls the start cord",
        };
    }

    // ------------------------------------------------------------------ doing it

    private DutyProgress StartGeneratorDuty(EntityUid who, Duty duty)
    {
        var name = Name(who);
        var genName = Name(duty.Target);
        switch (duty.Kind)
        {
            case DutyKind.UnboltMachine:
                if (!Transform(duty.Target).Anchored)
                    return DutyProgress.Done;
                return UseTool(who, Anchoring, duty.Target, "a wrench") ? DutyProgress.Working : DutyProgress.Failed;

            case DutyKind.GrabMachine:
                if (Transform(duty.Target).Anchored || !_pulling.TryStartPull(who, duty.Target))
                    return DutyProgress.Failed;
                _lastHaul[who] = _timing.CurTime;
                ColonyAiLog.Action(EntityManager, who, $"{name} grabs the {genName} and starts dragging it");
                return DutyProgress.Done;

            case DutyKind.HaulMachine:
            {
                if (_pulling.GetPulling(who) != duty.Target || Transform(duty.Target).GridUid is not { } g || !TryComp(g, out MapGridComponent? gc))
                    return DutyProgress.Failed;

                _lastHaul[who] = _timing.CurTime;
                EnsureComp<PullMovingComponent>(duty.Target).MovingTo = _map.GridTileToLocal(g, gc, duty.Tile);
                duty.Step = 0;
                return DutyProgress.Working;
            }

            case DutyKind.SwitchGeneratorOutput:
                if (Comp<FuelGeneratorComponent>(duty.Target).On)
                    return DutyProgress.Failed;
                for (var i = 0; i < 3 && _switchable.GetVoltage(duty.Target) != SwitchableVoltage.HV; i++)
                    _switchable.Cycle(duty.Target, who);
                ColonyAiLog.Action(EntityManager, who, $"{name} flips the {genName}'s output switch to HV");
                return _switchable.GetVoltage(duty.Target) == SwitchableVoltage.HV ? DutyProgress.Done : DutyProgress.Failed;

            case DutyKind.FuelGenerator:
                if (!Exists(duty.Item) || !ReadyTool(who, duty.Item))
                    return DutyProgress.Failed;
                _interaction.InteractUsing(who, duty.Item, duty.Target, Transform(duty.Target).Coordinates, checkCanInteract: false);
                ColonyAiLog.Action(EntityManager, who, $"{name} loads fuel into the {genName}");
                return _generators.GetFuel(duty.Target) > 0 ? DutyProgress.Done : DutyProgress.Failed;

            case DutyKind.StartGenerator:
            {
                var fuel = Comp<FuelGeneratorComponent>(duty.Target);
                if (fuel.On)
                    return DutyProgress.Done;

                // The control panel's power setting, then the cord: same as a player using the generator's UI.
                RaiseLocalEvent(duty.Target, new PortableGeneratorSetTargetPowerMessage((int) (fuel.MaxTargetPower / 1000)));
                var comp = Comp<PortableGeneratorComponent>(duty.Target);
                if (!_doAfter.TryStartDoAfter(new DoAfterArgs(EntityManager, who, comp.StartTime, new GeneratorStartedEvent(), duty.Target, duty.Target)
                    {
                        BreakOnDamage = true,
                        BreakOnMove = true,
                        NeedHand = true,
                        BreakOnDropItem = false,
                    }))
                {
                    return DutyProgress.Failed;
                }

                ColonyAiLog.Action(EntityManager, who, $"{name} yanks the {genName}'s start cord");
                return DutyProgress.Working;
            }

            case DutyKind.StopGenerator:
                _generators.SetFuelGeneratorOn(duty.Target, false);
                ColonyAiLog.Action(EntityManager, who, $"{name} shuts the {genName} down");
                return DutyProgress.Done;
        }

        return DutyProgress.Failed;
    }

    private DutyProgress PollGeneratorDuty(EntityUid who, Duty duty)
    {
        switch (duty.Kind)
        {
            case DutyKind.UnboltMachine:
                return Transform(duty.Target).Anchored ? DutyProgress.Working : DutyProgress.Done;

            case DutyKind.HaulMachine:
            {
                var xform = Transform(duty.Target);
                if (xform.GridUid is not { } g || !TryComp(g, out MapGridComponent? gc))
                    return DutyProgress.Failed;

                if (duty.Step == 0)
                {
                    _lastHaul[who] = _timing.CurTime;
                    if (_pulling.GetPulling(who) != duty.Target)
                        return DutyProgress.Failed;

                    var target = _map.GridTileToLocal(g, gc, duty.Tile);
                    var off = _transform.ToMapCoordinates(xform.Coordinates).Position - _transform.ToMapCoordinates(target).Position;
                    if (off.Length() > 0.15f)
                        return DutyProgress.Working;

                    if (!UseTool(who, Anchoring, duty.Target, "a wrench"))
                        return DutyProgress.Failed;

                    duty.Step = 1;
                    return DutyProgress.Working;
                }

                if (!xform.Anchored)
                    return DutyProgress.Working;

                if (_pulling.GetPulling(who) == duty.Target && TryComp(duty.Target, out PullableComponent? pullable))
                    _pulling.TryStopPull(duty.Target, pullable, who);
                ColonyAiLog.Action(EntityManager, who, $"{Name(who)} wrenches the {Name(duty.Target)} down onto the HV cable");
                return DutyProgress.Done;
            }

            case DutyKind.StartGenerator:
                if (Comp<FuelGeneratorComponent>(duty.Target).On)
                {
                    ColonyAiLog.Action(EntityManager, who, $"The {Name(duty.Target)} sputters to life");
                    Radio(who, $"gen-on{duty.Target}", $"{Name(duty.Target)}'s running, {Comp<FuelGeneratorComponent>(duty.Target).TargetPower / 1000:0} kW onto the HV line.", 120f);
                    return DutyProgress.Done;
                }

                // The cord didn't catch: the do-after repeats by itself while they keep at it.
                return DutyProgress.Working;
        }

        return DutyProgress.Failed;
    }

    // ------------------------------------------------------------------ helpers

    private bool SheetOf(EntityUid e, string material, bool inHand = false) =>
        TryComp(e, out PhysicalCompositionComponent? comp) && HasComp<StackComponent>(e) &&
        comp.MaterialComposition.ContainsKey(material) && comp.MaterialComposition.Count == 1 &&
        (inHand || !_container.IsEntityInContainer(e));

    /// <summary>The station's main HV network: the one the big SMES array feeds.</summary>
    private INodeGroup? MainHvNet()
    {
        INodeGroup? best = null;
        var bestCount = -1;
        var counts = new Dictionary<INodeGroup, int>();
        var query = EntityQueryEnumerator<PowerNetworkBatteryComponent, NodeContainerComponent>();
        while (query.MoveNext(out _, out _, out var nodes))
        {
            if (!nodes.Nodes.TryGetValue("output", out var node) || node.NodeGroup is not { } group)
                continue;
            counts[group] = counts.GetValueOrDefault(group) + 1;
            if (counts[group] > bestCount)
            {
                bestCount = counts[group];
                best = group;
            }
        }

        return best;
    }

    private INodeGroup? HvNetOn(EntityUid gridUid, MapGridComponent grid, Vector2i tile)
    {
        foreach (var e in _map.GetAnchoredEntities((gridUid, grid), tile))
        {
            if (TryComp(e, out CableComponent? cable) && cable.CableType == CableType.HighVoltage &&
                TryComp(e, out NodeContainerComponent? nodes) && nodes.Nodes.TryGetValue("power", out var node))
            {
                return node.NodeGroup;
            }
        }

        return null;
    }

    /// <summary>
    /// The nearest tile of main-line HV cable with nothing else on it, inside the station (breathable, not a door
    /// way), with a free tile beside it to stand on.
    /// </summary>
    private Vector2i? FreeHvTile(EntityUid gridUid, MapGridComponent grid, INodeGroup? mainNet, Vector2i near)
    {
        if (mainNet == null)
            return null;

        Vector2i? best = null;
        var bestDist = float.MaxValue;
        foreach (var (tile, node) in HvCables(gridUid, grid))
        {
            if (node.NodeGroup != mainNet)
                continue;

            var dist = (tile - near).Length;
            if (dist >= bestDist || dist > 25 || _badHaulTiles.Contains(tile))
                continue;

            if (!Breathable(gridUid, tile) || Neighbour(gridUid, grid, tile, null) == null)
                continue;

            var clear = true;
            foreach (var e in _map.GetAnchoredEntities((gridUid, grid), tile))
            {
                if (Solid(e) || HasComp<PortableGeneratorComponent>(e))
                {
                    clear = false;
                    break;
                }
            }

            if (!clear)
                continue;

            best = tile;
            bestDist = dist;
        }

        return best;
    }

    /// <summary>Something you'd bump into (walls, machines), not pipes and cables under the floor.</summary>
    private bool Solid(EntityUid e) =>
        TryComp(e, out Robust.Shared.Physics.Components.PhysicsComponent? body) && body.CanCollide && body.Hard;

    /// <summary>An orthogonal neighbour of the tile with nothing anchored on it (somewhere to stand).</summary>
    private Vector2i? Neighbour(EntityUid gridUid, MapGridComponent grid, Vector2i tile, EntityUid? except)
    {
        foreach (var d in new[] { new Vector2i(1, 0), new Vector2i(-1, 0), new Vector2i(0, 1), new Vector2i(0, -1) })
        {
            var n = tile + d;
            if (_map.GetTileRef(gridUid, grid, n).Tile.IsEmpty)
                continue;

            var free = true;
            foreach (var e in _map.GetAnchoredEntities((gridUid, grid), n))
            {
                if (e != except && Solid(e))
                {
                    free = false;
                    break;
                }
            }

            if (free)
                return n;
        }

        return null;
    }
}
