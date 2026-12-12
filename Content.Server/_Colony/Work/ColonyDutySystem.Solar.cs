using System.Linq;
using Content.Server.Atmos.Components;
using Content.Server.Atmos.EntitySystems;
using Content.Server.Power.Components;
using Content.Server.Solar.Components;
using Content.Server._Colony.Ai;
using Content.Shared.Atmos.Components;
using Content.Shared.Atmos.EntitySystems;
using Content.Shared.Body.Components;
using Content.Shared.Body.Systems;
using Content.Shared.Clothing.Components;
using Content.Shared.Clothing.EntitySystems;
using Content.Shared.Maps;
using Content.Shared.NodeContainer;
using Content.Shared.NodeContainer.NodeGroups;
using Content.Shared.Power.Components;
using Content.Shared.Power;
using Content.Shared.Stacks;
using Content.Shared.Storage.Components;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server._Colony.Work;

/// <summary>
/// Wiring the solars, the classic first job for SS14 engineers. On Box, each solar array's panel rows are
/// cabled, but the spine that joins them to the array's SMES is missing: the panels can make well over 100 kW
/// between them and none of it reaches the station.
///
/// Once engineering knows (the lead sees on the power monitor that the solars aren't putting anything out),
/// engineers trace the cable from the array's SMES out to the panel rows, and lay HV cable on each missing tile,
/// one tile at a time, exactly like a player with a cable coil. The spine is out on the catwalks in space, so first
/// they suit up: hardsuit or EVA suit, helmet, breath mask, oxygen tank, internals on. When there's no more
/// work outside they come back in and put the gear back where they got it.
/// </summary>
public sealed partial class ColonyDutySystem
{
    [Dependency] private AtmosphereSystem _atmos = default!;
    [Dependency] private ITileDefinitionManager _tileDefs = default!;
    [Dependency] private SharedStackSystem _stacks = default!;
    [Dependency] private SharedInternalsSystem _internals = default!;
    [Dependency] private SharedGasTankSystem _gasTanks = default!;

    /// <summary>Engineering knows the solar arrays aren't connected to the grid.</summary>
    private bool _solarsNeedWiring;

    /// <summary>Where each engineer got their space gear, so it goes back there.</summary>
    private readonly Dictionary<EntityUid, EntityUid> _suitFrom = new();

    /// <summary>Solar arrays on the station: their panels, and the SMES they're meant to feed.</summary>
    private List<(List<EntityUid> Panels, EntityUid Smes, Box2i Bounds)>? _arrays;

    private void ResetSolar()
    {
        _solarsNeedWiring = false;
        _suitFrom.Clear();
        _arrays = null;
    }

    // ------------------------------------------------------------------ finding the work

    private Duty? SolarWiringDuty(EntityUid who, EntityUid station)
    {
        if (!_solarsNeedWiring || Transform(who).GridUid is not { } gridUid || !TryComp(gridUid, out MapGridComponent? grid))
            return null;

        _arrays ??= FindArrays(gridUid, grid);
        var cables = HvCables(gridUid, grid);

        var anyLeft = false;
        for (var i = 0; i < _arrays.Count; i++)
        {
            var next = NextMissingTile(gridUid, grid, _arrays[i], cables);
            if (next == null)
                continue;

            anyLeft = true;
            if (IsClaimedByOther($"solararray{i}", who))
                continue;

            var tile = next.Value;
            var spot = _map.GridTileToLocal(gridUid, grid, tile);

            // 1. Something to lay: an HV cable coil in hand.
            if (HeldCable(who) == null)
            {
                var coil = NearestLoose(station, who, e => HasComp<CablePlacerComponent>(e) && (ProtoOf(e)?.StartsWith("CableHVStack") ?? false));
                if (coil == null)
                {
                    Think(who, "nohvcable", $"{Name(who)} needs HV cable to wire the solars, but can't find any");
                    return null;
                }

                Claim($"solararray{i}", who, 90);
                return new Duty
                {
                    Kind = DutyKind.FetchItem, Target = coil.Value, Spot = Transform(coil.Value).Coordinates,
                    Range = ReachRange, Duration = 0.5f, Key = $"item{coil}",
                    Note = $"{Name(who)} grabs a coil of HV cable to wire the solars",
                };
            }

            // 2. It's out in space: suit up first.
            if (!Breathable(gridUid, tile) && !SuitedUp(who))
            {
                var suitDuty = SuitUpDuty(who, station);
                if (suitDuty != null)
                    Claim($"solararray{i}", who, 90);
                return suitDuty;
            }

            // 3. Lay it.
            Claim($"solararray{i}", who, 90);
            return new Duty
            {
                Kind = DutyKind.LayCable, Target = gridUid, Spot = spot, Tile = tile,
                Range = 0.7f, Duration = 1.5f, Key = $"cable{tile}",
                Note = $"{Name(who)} heads out to run HV cable along the solar array",
            };
        }

        if (!anyLeft)
        {
            _solarsNeedWiring = false;
            Radio(who, "solars-wired", "Solars are all wired in. That should take the load off the batteries.", 600f);
            ColonyAiLog.Action(EntityManager, who, $"{Name(who)} finishes wiring the solar arrays into the grid");
        }

        return null;
    }

    /// <summary>Done with space: come back in and put the gear away.</summary>
    private Duty? SuitDownDuty(EntityUid who, EntityUid station)
    {
        if (!_inventory.TryGetSlotEntity(who, "outerClothing", out var suit) || !HasComp<PressureProtectionComponent>(suit))
            return null;

        // Still outside, or still work to do out there: keep it on.
        if (Transform(who).GridUid is not { } gridUid || !TryComp(gridUid, out MapGridComponent? grid) ||
            !Breathable(gridUid, _map.TileIndicesFor(gridUid, grid, Transform(who).Coordinates)) || _solarsNeedWiring)
        {
            return null;
        }

        var storage = _suitFrom.TryGetValue(who, out var from) && Exists(from) ? from : (EntityUid?) null;
        return new Duty
        {
            Kind = DutyKind.SuitDown,
            Target = storage ?? who,
            Spot = storage != null ? Transform(storage.Value).Coordinates : Transform(who).Coordinates,
            Range = storage != null ? ReachRange : 100f,
            Duration = 4f,
            Key = $"suitdown{who}",
            Note = $"{Name(who)} heads back to put the space gear away",
        };
    }

    private Duty? SuitUpDuty(EntityUid who, EntityUid station)
    {
        // A suit already lying out (an opened suit storage)?
        var suit = NearestLoose(station, who, e => IsSpaceSuit(e) && !IsClaimedByOther($"suit{e}", who));
        if (suit != null && (_transform.GetWorldPosition(suit.Value) - _transform.GetWorldPosition(who)).Length() < 30f)
        {
            Claim($"suit{suit}", who, 60);
            return new Duty
            {
                Kind = DutyKind.SuitUp, Target = suit.Value, Spot = Transform(suit.Value).Coordinates,
                Range = ReachRange, Duration = 6f, Key = $"suit{suit}",
                Note = $"{Name(who)} suits up for a spacewalk",
            };
        }

        // Open a suit storage or hardsuit locker that has one.
        var here = _transform.GetWorldPosition(who);
        EntityUid? best = null;
        var bestDist = float.MaxValue;
        var query = EntityQueryEnumerator<EntityStorageComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var storage, out var xform))
        {
            if (storage.Open || !storage.Contents.ContainedEntities.Any(IsSpaceSuit) || _station.GetOwningStation(uid, xform) != station)
                continue;
            if (IsClaimedByOther($"crate{uid}", who))
                continue;

            var dist = (_transform.GetWorldPosition(xform) - here).Length();
            if (dist < bestDist)
            {
                bestDist = dist;
                best = uid;
            }
        }

        if (best == null)
        {
            Think(who, "nosuit", $"{Name(who)} needs a space suit to work outside, but can't find one");
            return null;
        }

        _suitFrom[who] = best.Value;
        return new Duty
        {
            Kind = DutyKind.OpenCrate, Target = best.Value, Spot = Transform(best.Value).Coordinates,
            Range = ReachRange, Duration = 1f, Key = $"crate{best}",
            Note = $"{Name(who)} goes to get a space suit from the {Name(best.Value)}",
        };
    }

    // ------------------------------------------------------------------ doing it

    private DutyProgress LayCable(EntityUid who, Duty duty)
    {
        if (!TryComp(duty.Target, out MapGridComponent? grid) || HeldCable(who) is not { } coil ||
            !TryComp(coil, out CablePlacerComponent? placer))
        {
            return DutyProgress.Failed;
        }

        // Same rules as clicking the floor with a coil: bare plating or lattice, nothing in the way.
        var tileRef = _map.GetTileRef(duty.Target, grid, duty.Tile);
        var def = (ContentTileDefinition) _tileDefs[tileRef.Tile.TypeId];
        if (!def.IsSubFloor || !def.Sturdy || CableOn(duty.Target, grid, duty.Tile))
            return CableOn(duty.Target, grid, duty.Tile) ? DutyProgress.Done : DutyProgress.Failed;

        if (!_stacks.TryUse(coil, 1))
            return DutyProgress.Failed;

        Spawn(placer.CablePrototypeId, _map.GridTileToLocal(duty.Target, grid, duty.Tile));
        ColonyAiLog.Action(EntityManager, who, $"{Name(who)} lays a length of HV cable out on the solar array");
        return DutyProgress.Done;
    }

    private DutyProgress SuitUp(EntityUid who, Duty duty)
    {
        if (!Exists(duty.Target) || _container.IsEntityInContainer(duty.Target))
            return DutyProgress.Failed;

        var pile = Transform(duty.Target).Coordinates;
        var nearby = _lookup.GetEntitiesInRange(pile, 1.5f).ToList();

        // The suit.
        if (_inventory.TryGetSlotEntity(who, "outerClothing", out var oldOuter))
            _inventory.TryUnequip(who, "outerClothing", force: true);
        if (!_inventory.TryEquip(who, duty.Target, "outerClothing", silent: true, force: true))
            return DutyProgress.Failed;

        // Breath mask and oxygen tank from the same pile (or one they already have on).
        if (!_inventory.TryGetSlotEntity(who, "mask", out var mask) || !HasComp<BreathToolComponent>(mask))
        {
            var newMask = nearby.FirstOrDefault(e => HasComp<BreathToolComponent>(e) && !_container.IsEntityInContainer(e));
            if (newMask.IsValid())
            {
                _inventory.TryUnequip(who, "mask", force: true);
                _inventory.TryEquip(who, newMask, "mask", silent: true, force: true);
            }
        }

        var tank = nearby.FirstOrDefault(e => HasComp<GasTankComponent>(e) && !_container.IsEntityInContainer(e));
        if (tank.IsValid())
            _inventory.TryEquip(who, tank, "suitstorage", silent: true, force: true);

        // Helmet: a hardsuit's own helmet, or a separate EVA helmet from the pile.
        if (!HeadSealed(who))
        {
            if (_inventory.TryGetSlotEntity(who, "head", out var hat) && !HasComp<PressureProtectionComponent>(hat))
                _inventory.TryUnequip(who, "head", force: true);

            if (HasComp<ToggleableClothingComponent>(duty.Target))
                RaiseLocalEvent(duty.Target, new ToggleClothingEvent { Performer = who });
            else
            {
                var helmet = nearby.FirstOrDefault(e => HasComp<PressureProtectionComponent>(e) && e != duty.Target && !_container.IsEntityInContainer(e));
                if (helmet.IsValid())
                    _inventory.TryEquip(who, helmet, "head", silent: true, force: true);
            }
        }

        // Internals on.
        if (_inventory.TryGetSlotEntity(who, "suitstorage", out var worn) && TryComp(worn, out GasTankComponent? gas))
            _gasTanks.ConnectToInternals((worn.Value, gas), who);

        if (oldOuter != null)
            ColonyAiLog.Action(EntityManager, who, $"{Name(who)} takes off their {Name(oldOuter.Value)} and suits up");
        ColonyAiLog.Action(EntityManager, who, SuitedUp(who)
            ? $"{Name(who)} suits up: helmet on, internals running"
            : $"{Name(who)} pulls on the {Name(duty.Target)}, but isn't fully sealed");
        return SuitedUp(who) ? DutyProgress.Done : DutyProgress.Failed;
    }

    private DutyProgress SuitDown(EntityUid who, Duty duty)
    {
        if (TryComp(who, out InternalsComponent? internals) && internals.GasTankEntity != null)
            _internals.DisconnectTank((who, internals));

        var storage = duty.Target != who && TryComp(duty.Target, out EntityStorageComponent? es) ? duty.Target : (EntityUid?) null;
        if (storage != null && !_crates.IsOpen(storage.Value))
            _crates.TryOpenStorage(who, storage.Value);

        // Helmet first (a hardsuit's helmet folds back into the suit), then the rest.
        if (_inventory.TryGetSlotEntity(who, "outerClothing", out var suit) && HasComp<ToggleableClothingComponent>(suit) && HeadSealed(who))
            RaiseLocalEvent(suit.Value, new ToggleClothingEvent { Performer = who });

        foreach (var slot in new[] { "suitstorage", "head", "outerClothing", "mask" })
        {
            if (!_inventory.TryGetSlotEntity(who, slot, out var item))
                continue;
            if (slot == "head" && !HasComp<PressureProtectionComponent>(item))
                continue;
            if (slot == "mask" && !HasComp<BreathToolComponent>(item))
                continue;

            if (!_inventory.TryUnequip(who, slot, out var removed, silent: true, force: true) || removed == null)
                continue;

            if (storage != null)
                _crates.Insert(removed.Value, storage.Value);
        }

        if (storage != null)
            _crates.CloseStorage(storage.Value);

        _suitFrom.Remove(who);
        ColonyAiLog.Action(EntityManager, who, $"{Name(who)} takes off the space gear{(storage != null ? $" and puts it back in the {Name(storage.Value)}" : "")}");
        return DutyProgress.Done;
    }

    // ------------------------------------------------------------------ what's what

    private bool IsSpaceSuit(EntityUid e) =>
        HasComp<PressureProtectionComponent>(e) && TryComp(e, out ClothingComponent? clothing) &&
        (clothing.Slots & Content.Shared.Inventory.SlotFlags.OUTERCLOTHING) != 0;

    private bool HeadSealed(EntityUid who) =>
        _inventory.TryGetSlotEntity(who, "head", out var head) && HasComp<PressureProtectionComponent>(head);

    /// <summary>Suit, helmet and internals: safe to step outside.</summary>
    private bool SuitedUp(EntityUid who) =>
        _inventory.TryGetSlotEntity(who, "outerClothing", out var suit) && HasComp<PressureProtectionComponent>(suit) &&
        HeadSealed(who) && _internals.AreInternalsWorking(who);

    private EntityUid? HeldCable(EntityUid who) =>
        _hands.EnumerateHeld(who).FirstOrDefault(e =>
            TryComp(e, out CablePlacerComponent? p) && p.CablePrototypeId == "CableHV" &&
            TryComp(e, out StackComponent? s) && s.Count > 0) is { } c && c.IsValid() ? c : null;

    private bool Breathable(EntityUid gridUid, Vector2i tile)
    {
        var mix = _atmos.GetTileMixture(gridUid, null, tile);
        return mix != null && mix.Pressure > 60f;
    }

    private bool CableOn(EntityUid gridUid, MapGridComponent grid, Vector2i tile)
    {
        foreach (var e in _map.GetAnchoredEntities((gridUid, grid), tile))
        {
            if (TryComp(e, out CableComponent? cable) && cable.CableType == CableType.HighVoltage)
                return true;
        }

        return false;
    }

    /// <summary>HV cable on each tile, and which network it's part of.</summary>
    private Dictionary<Vector2i, Node> HvCables(EntityUid gridUid, MapGridComponent grid)
    {
        var result = new Dictionary<Vector2i, Node>();
        var query = EntityQueryEnumerator<CableComponent, NodeContainerComponent, TransformComponent>();
        while (query.MoveNext(out _, out var cable, out var nodes, out var xform))
        {
            if (cable.CableType != CableType.HighVoltage || xform.GridUid != gridUid || !nodes.Nodes.TryGetValue("power", out var node))
                continue;

            result[_map.TileIndicesFor(gridUid, grid, xform.Coordinates)] = node;
        }

        return result;
    }

    private static INodeGroup? GroupOf(EntityUid uid, string node, IEntityManager ents) =>
        ents.TryGetComponent(uid, out NodeContainerComponent? nc) && nc.Nodes.TryGetValue(node, out var n) ? n.NodeGroup : null;

    /// <summary>Groups the panels into arrays, and pairs each array with the SMES nearest to it.</summary>
    private List<(List<EntityUid>, EntityUid, Box2i)> FindArrays(EntityUid gridUid, MapGridComponent grid)
    {
        var panels = new Dictionary<Vector2i, EntityUid>();
        var query = EntityQueryEnumerator<SolarPanelComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.GridUid == gridUid)
                panels[_map.TileIndicesFor(gridUid, grid, xform.Coordinates)] = uid;
        }

        var smes = new List<(EntityUid Uid, Vector2i Tile)>();
        var batteries = EntityQueryEnumerator<PowerNetworkBatteryComponent, TransformComponent>();
        while (batteries.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.GridUid == gridUid && ProtoOf(uid) == "SMESBasic")
                smes.Add((uid, _map.TileIndicesFor(gridUid, grid, xform.Coordinates)));
        }

        var arrays = new List<(List<EntityUid>, EntityUid, Box2i)>();
        var seen = new HashSet<Vector2i>();
        foreach (var start in panels.Keys)
        {
            if (!seen.Add(start))
                continue;

            // Panels within a few tiles of each other belong to the same array.
            var members = new List<Vector2i> { start };
            var stack = new Stack<Vector2i>();
            stack.Push(start);
            while (stack.Count > 0)
            {
                var t = stack.Pop();
                foreach (var other in panels.Keys)
                {
                    if ((other - t).Length <= 4 && seen.Add(other))
                    {
                        members.Add(other);
                        stack.Push(other);
                    }
                }
            }

            var centre = new Vector2i((int) members.Average(m => m.X), (int) members.Average(m => m.Y));
            if (smes.Count == 0)
                continue;
            var feed = smes.MinBy(s => (s.Tile - centre).Length);
            var tiles = members.Append(feed.Tile).ToList();
            var bounds = new Box2i(tiles.Min(t => t.X) - 6, tiles.Min(t => t.Y) - 6, tiles.Max(t => t.X) + 6, tiles.Max(t => t.Y) + 6);
            arrays.Add((members.Select(m => panels[m]).ToList(), feed.Uid, bounds));
        }

        Log.Info($"Solar wiring: {arrays.Count} arrays ({string.Join(", ", arrays.Select(a => $"{a.Item1.Count} panels -> {ToPrettyString(a.Item2)}"))})");
        return arrays;
    }

    /// <summary>
    /// Traces from the cable that feeds the array's SMES out towards any panel row that isn't connected yet,
    /// preferring existing cable, and returns the first tile along that route that has no cable on it.
    /// </summary>
    private Vector2i? NextMissingTile(EntityUid gridUid, MapGridComponent grid, (List<EntityUid> Panels, EntityUid Smes, Box2i Bounds) array,
        Dictionary<Vector2i, Node> cables)
    {
        var feed = GroupOf(array.Smes, "input", EntityManager);
        if (feed == null)
            return null;

        var cut = array.Panels.Select(p => GroupOf(p, "output", EntityManager)).Where(g => g != null && g != feed).ToHashSet();
        if (cut.Count == 0)
            return null;

        // 0-1 BFS: stepping onto existing cable is free, a bare tile costs one coil.
        var dist = new Dictionary<Vector2i, int>();
        var prev = new Dictionary<Vector2i, Vector2i>();
        var deque = new LinkedList<Vector2i>();
        foreach (var (tile, node) in cables)
        {
            if (node.NodeGroup == feed && array.Bounds.Contains(tile))
            {
                dist[tile] = 0;
                deque.AddLast(tile);
            }
        }

        Vector2i? goal = null;
        while (deque.Count > 0)
        {
            var t = deque.First!.Value;
            deque.RemoveFirst();
            if (cables.TryGetValue(t, out var here) && here.NodeGroup is { } g && cut.Contains(g))
            {
                goal = t;
                break;
            }

            foreach (var d in new[] { new Vector2i(1, 0), new Vector2i(-1, 0), new Vector2i(0, 1), new Vector2i(0, -1) })
            {
                var n = t + d;
                if (!array.Bounds.Contains(n) || dist.ContainsKey(n))
                    continue;

                var hasCable = cables.ContainsKey(n);
                if (!hasCable && !CanCable(gridUid, grid, n))
                    continue;

                var cost = dist[t] + (hasCable ? 0 : 1);
                dist[n] = cost;
                prev[n] = t;
                if (hasCable)
                    deque.AddFirst(n);
                else
                    deque.AddLast(n);
            }
        }

        if (goal == null)
            return null;

        // Walk back to the start; the missing tile nearest the SMES end is the next to lay.
        Vector2i? next = null;
        var at = goal.Value;
        while (prev.TryGetValue(at, out var p))
        {
            if (!cables.ContainsKey(at))
                next = at;
            at = p;
        }

        return next;
    }

    /// <summary>Bare plating or lattice with nothing airtight on it: somewhere a coil can put cable.</summary>
    private bool CanCable(EntityUid gridUid, MapGridComponent grid, Vector2i tile)
    {
        var tileRef = _map.GetTileRef(gridUid, grid, tile);
        if (tileRef.Tile.IsEmpty)
            return false;

        var def = (ContentTileDefinition) _tileDefs[tileRef.Tile.TypeId];
        if (!def.IsSubFloor || !def.Sturdy)
            return false;

        foreach (var e in _map.GetAnchoredEntities((gridUid, grid), tile))
        {
            if (HasComp<AirtightComponent>(e))
                return false;
        }

        return true;
    }

    /// <summary>The lead's power monitor shows the solars making nothing while they're pointed at the sun.</summary>
    private void ReadSolars(EntityUid who)
    {
        if (_solarsNeedWiring || !SolarsTracking() || _solar.TotalPanelPower < 5000f)
            return;

        float supplied = 0;
        var query = EntityQueryEnumerator<SolarPanelComponent, PowerSupplierComponent>();
        while (query.MoveNext(out _, out _, out var sup))
            supplied += sup.CurrentSupply;

        if (supplied > 1000f)
            return;

        _solarsNeedWiring = true;
        Think(who, "monitor-solar", $"{Name(who)} sees on the power monitor that the solar arrays are putting out nothing, even facing the sun. They were never wired in");
        Radio(who, "monitor-solar", "Power monitor shows the solars aren't feeding the grid. The arrays still need wiring. Suit up and run HV cable out to them.", 600f);
    }
}

public sealed partial class ColonyDutySystem
{
    /// <summary>colonysolar: each array, whether it's connected, and the next tile engineering would cable.</summary>
    public string DebugSolarReport(bool orderWiring)
    {
        if (orderWiring)
            _solarsNeedWiring = true;

        var grid = EntityQueryEnumerator<SolarPanelComponent, TransformComponent>();
        if (!grid.MoveNext(out _, out _, out var anyXform) || anyXform.GridUid is not { } gridUid || !TryComp(gridUid, out MapGridComponent? gridComp))
            return "No solar panels.";

        _arrays ??= FindArrays(gridUid, gridComp);
        var cables = HvCables(gridUid, gridComp);
        var lines = new List<string> { $"Solars need wiring (engineering knows): {_solarsNeedWiring}; tracking the sun: {SolarsTracking()}" };
        for (var i = 0; i < _arrays.Count; i++)
        {
            var (panels, smes, _) = _arrays[i];
            var feed = GroupOf(smes, "input", EntityManager);
            var connected = panels.Count(p => GroupOf(p, "output", EntityManager) == feed);
            var next = NextMissingTile(gridUid, gridComp, _arrays[i], cables);
            var smesTile = _map.TileIndicesFor(gridUid, gridComp, Transform(smes).Coordinates);
            lines.Add($"Array {i}: {panels.Count} panels, {connected} connected to the SMES at {smesTile}; next cable tile: {(next?.ToString() ?? "none")}" +
                      (next is { } n ? $" ({(Breathable(gridUid, n) ? "inside" : "in space")})" : ""));
        }

        return string.Join("\n", lines);
    }
}
