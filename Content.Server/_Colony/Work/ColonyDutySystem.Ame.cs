using System.Linq;
using System.Numerics;
using Content.Server.Ame;
using Content.Server.Ame.Components;
using Content.Server.Movement.Components;
using Content.Server.Power.Components;
using Content.Server._Colony.Ai;
using Content.Shared.Ame.Components;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.NodeContainer;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;

namespace Content.Server._Colony.Work;

/// <summary>Where an AME goes: the controller on a high-voltage wire, and the 3x3 block of shielding against it.</summary>
public sealed class AmeLayout
{
    /// <summary>Row by row, so index 4 is the centre.</summary>
    public List<Vector2i> Square = new();

    /// <summary>Where the controller is bolted down: on the station's HV wire, touching the block.</summary>
    public Vector2i ControllerTile;

    public bool Contains(Vector2i tile) => Square.Contains(tile) || ControllerTile == tile;
}

/// <summary>
/// The antimatter engine, done the way the guidebook says and a player would:
/// 1. the controller goes on top of an HV wire and is wrenched down;
/// 2. AME flatpacks are put down in a 3x3 next to it and turned into shielding with a multitool;
/// 3. a fuel jar goes in, and the injection is set to the safe rate (twice the core count).
/// Engineers work out what's wrong by looking at it (is it bolted down? on a wire? how many cores does the
/// controller report? fuel? injection?), say what they noticed, and fix that.
/// </summary>
public sealed partial class ColonyDutySystem
{
    private const string AmePartProto = "AmePartFlatpack";
    private const string AmeJarProto = "AmeJar";
    private const string HvCableProto = "CableHV";

    // Tool qualities (not literals: the tool system insists on that).
    private static readonly string Anchoring = "Anchoring";
    private static readonly string Pulsing = "Pulsing";
    private static readonly string Welding = "Welding";

    /// <summary>How often an engineer goes to look at a running AME.</summary>
    private static readonly TimeSpan AmeCheckEvery = TimeSpan.FromMinutes(4);

    /// <summary>The plan for each AME controller.</summary>
    private readonly Dictionary<EntityUid, AmeLayout?> _ameLayouts = new();

    /// <summary>When each AME was last checked on.</summary>
    private readonly Dictionary<EntityUid, TimeSpan> _lastAmeCheck = new();

    /// <summary>When each colonist last had a reason to be pulling the AME controller.</summary>
    private readonly Dictionary<EntityUid, TimeSpan> _lastHaul = new();

    private void ResetAme()
    {
        _ameLayouts.Clear();
        _lastAmeCheck.Clear();
        _lastHaul.Clear();
    }

    // ------------------------------------------------------------------ what needs doing

    private Duty? AmeDuty(EntityUid who, EntityUid station)
    {
        var controller = FindOnStation<AmeControllerComponent>(station);
        if (controller == null || !TryComp(controller.Value, out AmeControllerComponent? ame))
            return null;

        var ctl = controller.Value;
        var xform = Transform(ctl);
        if (xform.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? gridComp))
            return null;

        var name = Name(who);
        var layout = AmeLayoutFor(ctl);
        if (layout == null)
        {
            Think(who, "ame-noroom", $"{name} looks over the AME room but can't see anywhere to set the engine up on a high-voltage wire");
            return null;
        }

        var held = _hands.EnumerateHeld(who).ToList();
        var heldPart = held.FirstOrDefault(h => ProtoOf(h) == AmePartProto);
        var heldJar = held.FirstOrDefault(h => ProtoOf(h) == AmeJarProto && JarFuel(h) > 0);
        var ctlTile = _map.TileIndicesFor(grid, gridComp, xform.Coordinates);
        var inPlace = xform.Anchored && ctlTile == layout.ControllerTile;

        if (inPlace)
            _failures.Remove("amectl");

        // 0. A loose controller that won't come free after a couple of tries is wedged in the shielding: take the
        //    pieces around it off (they get rebuilt once it's in place).
        if (!inPlace && !xform.Anchored && !_pulling.IsPulled(ctl) && _failures.GetValueOrDefault("amectl") >= 2)
        {
            var wedged = false;
            var shields = EntityQueryEnumerator<AmeShieldComponent, TransformComponent>();
            while (shields.MoveNext(out var sid, out _, out var sx))
            {
                if (sx.GridUid != grid || !sx.Anchored)
                    continue;

                var t = _map.TileIndicesFor(grid, gridComp, sx.Coordinates);
                if (Math.Abs(t.X - ctlTile.X) <= 1 && Math.Abs(t.Y - ctlTile.Y) <= 1 && _toClear.Add(sid))
                    wedged = true;
            }

            if (wedged)
            {
                Think(who, "ame-wedged", $"{name} realises the AME controller is wedged into the shielding and won't budge. The pieces around it will have to be welded off first");
                if (_ameEverRan)
                    RaiseAlarm(who, "wedged", "the AME controller's wedged in the shielding and won't budge", "I'm welding the pieces around it off.");
                else
                    Radio(who, "wedged", "The AME controller's wedged in the shielding. I'm welding the pieces around it off, we'll rebuild after.", 180f);
            }
        }

        // 1. The controller: bolted down, on the HV wire, where the plan says.
        if (!inPlace && !IsClaimedByOther("amectl", who))
        {
            if (xform.Anchored)
            {
                Claim("amectl", who, 90);
                return new Duty
                {
                    Kind = DutyKind.UnboltAmeController, Target = ctl, Spot = xform.Coordinates, Range = 1.3f, Duration = 1f,
                    Key = "amectl",
                    Note = HasHvCable(grid, gridComp, ctlTile)
                        ? $"{name} examines the AME controller: it's bolted down, but not where the shielding can go around it"
                        : $"{name} examines the AME controller: it's bolted to the floor with no high-voltage wire under it, so its power has nowhere to go",
                };
            }

            if (_pulling.GetPulling(who) == ctl)
            {
                var stand = BesideSpot(who, grid, gridComp, layout.ControllerTile, layout, new HashSet<Vector2i>());
                if (stand != null)
                {
                    Claim("amectl", who, 90);
                    Claim($"stand{stand.Value}", who, 90);
                    return new Duty
                    {
                        Kind = DutyKind.HaulAmeController, Target = ctl, Tile = layout.ControllerTile, StandTile = stand.Value,
                        Spot = _map.GridTileToLocal(grid, gridComp, stand.Value), Range = 0.3f, Duration = 0.5f,
                        Key = "amectl",
                    };
                }
            }
            else if (!_pulling.IsPulled(ctl))
            {
                Claim("amectl", who, 90);
                return new Duty
                {
                    Kind = DutyKind.GrabAmeController, Target = ctl, Spot = xform.Coordinates, Range = 1.3f, Duration = 1f,
                    Key = "amectl",
                    Note = $"{name} examines the AME controller: it isn't anchored to the floor. It needs to be wrenched down on top of a high-voltage wire",
                };
            }
        }

        // 2. The shielding, the guidebook way: lay out all the flatpacks in the 3x3 first, then go round with a
        // multitool turning each into shielding. Shielding in the wrong place gets welded back into a flatpack.
        var shieldDuty = ShieldDuty(who, station, grid, gridComp, layout, heldPart, name, inPlace);
        if (shieldDuty != null)
            return shieldDuty;

        if (layout.Square.Any(t => !HasShield(grid, t)))
            return null;

        if (!inPlace || IsClaimedByOther("ame", who))
            return null;

        // 3. Built and bolted down: what does the controller say?
        var ctlSpot = xform.Coordinates;
        var (cores, supply, _) = AmeReading(ctl, ame);
        if (cores == 0)
        {
            // Everything looks right but the controller reports no cores: rethink the setup.
            Think(who, "ame-nocore", $"{name} reads the AME controller: 0 cores. The shielding isn't connected to it, so they rethink the setup");
            if (_ameEverRan)
                RaiseAlarm(who, "nocore", "the AME controller reads zero cores", "Rechecking the shielding layout.");
            else
                Radio(who, "nocore", "AME controller reads zero cores, the shielding isn't hooked up to it. Rethinking the layout.", 180f);
            Log.Warning($"AME shows no cores although the plan is complete: {AmeStatus(ctl, ame)}");
            _ameLayouts.Remove(ctl);
            return null;
        }

        var safe = cores * 2;

        if (ame.FuelSlot.Item is { } loaded && JarFuel(loaded) <= 0)
        {
            Claim("ame", who, 60);
            return new Duty
            {
                Kind = DutyKind.EjectEmptyJar, Target = ctl, Spot = ctlSpot, Range = 1.4f, Duration = 1.5f, Key = "ame",
                Note = $"{name} reads the AME controller: the fuel jar is empty",
            };
        }

        if (ame.FuelSlot.Item == null)
        {
            if (heldJar.IsValid())
            {
                Claim("ame", who, 60);
                return new Duty { Kind = DutyKind.FuelAme, Target = ctl, Spot = ctlSpot, Range = 1.4f, Duration = 1.5f, Key = "ame" };
            }

            var jar = NearestLoose(station, who, e => ProtoOf(e) == AmeJarProto && JarFuel(e) > 0 && !IsClaimedByOther($"item{e}", who));
            if (jar != null)
            {
                Claim($"item{jar}", who, 60);
                return new Duty
                {
                    Kind = DutyKind.FetchItem, Target = jar.Value, Spot = Transform(jar.Value).Coordinates,
                    Range = ReachRange, Duration = 0.5f, Key = $"item{jar}",
                    Note = $"{name} reads the AME controller: {cores} core{(cores == 1 ? "" : "s")}, but no fuel jar in it",
                };
            }

            // Only worth saying if there really are none (not just that someone else is already fetching one).
            if (NearestLoose(station, who, e => ProtoOf(e) == AmeJarProto && JarFuel(e) > 0) == null)
            {
                Think(who, "ame-nofuel", $"{name} needs antimatter fuel for the engine, but can't find any jars");
                Radio(who, "nofuel", "We're out of AME fuel jars. We'll need cargo to order more.", 300f);
            }
            return null;
        }

        if (!ame.Injecting)
        {
            Claim("ame", who, 60);
            return new Duty
            {
                Kind = DutyKind.StartAme, Target = ctl, Spot = ctlSpot, Range = 1.4f, Duration = 2f, Key = "ame",
                Note = $"{name} reads the AME controller: {cores} core{(cores == 1 ? "" : "s")}, fuelled, not running. Safe injection is {safe}",
            };
        }

        if (ame.InjectionAmount != safe)
        {
            Claim("ame", who, 60);
            return new Duty
            {
                Kind = DutyKind.AdjustAme, Target = ctl, Spot = ctlSpot, Range = 1.4f, Duration = 2f, Key = "ame",
                Note = ame.InjectionAmount > safe
                    ? $"{name} reads the AME controller: injecting {ame.InjectionAmount}, more than the safe {safe}. It'll overheat"
                    : $"{name} reads the AME controller: injecting {ame.InjectionAmount}, it can safely take {safe}",
            };
        }

        // 4. Running: look in on it every few minutes.
        if (!_lastAmeCheck.TryGetValue(ctl, out var last) || _timing.CurTime - last > AmeCheckEvery)
        {
            Claim("ame", who, 60);
            _lastAmeCheck[ctl] = _timing.CurTime;
            return new Duty { Kind = DutyKind.CheckAme, Target = ctl, Spot = ctlSpot, Range = 1.4f, Duration = 3f, Key = "ame" };
        }

        return null;
    }

    private Duty? ShieldDuty(EntityUid who, EntityUid station, EntityUid grid, MapGridComponent gridComp, AmeLayout layout,
        EntityUid heldPart, string name, bool controllerInPlace)
    {
        // a. Shielding somewhere it shouldn't be (an old or wrong setup): weld it back into a flatpack.
        foreach (var (stray, tile) in StrayShields(grid, gridComp, layout))
        {
            var key = $"weld{tile}";
            if (IsClaimedByOther(key, who))
                continue;

            var stand = BesideSpot(who, grid, gridComp, tile, layout, new HashSet<Vector2i>());
            if (stand == null)
                continue;

            Claim(key, who, 60);
            Claim($"stand{stand.Value}", who, 60);
            return new Duty
            {
                Kind = DutyKind.WeldShield, Target = grid, Item = stray, Tile = tile, StandTile = stand.Value,
                Spot = _map.GridTileToLocal(grid, gridComp, stand.Value), Range = 0.15f, Duration = 0.5f, Key = key,
                Note = layout.Square.Contains(tile)
                    ? $"{name} gets a welder to take a piece of the AME shielding off for now, to get at what's behind it"
                    : $"{name} spots AME shielding that doesn't belong to the engine's layout, and gets a welder to take it apart",
            };
        }

        var missing = layout.Square.Where(t => !HasShield(grid, t)).ToList();
        if (missing.Count == 0)
            return null;

        // A gap nobody can get to (shielding all round it): weld off a neighbouring piece to get in. It gets rebuilt
        // after, the same as any other missing piece.
        foreach (var gap in missing.Where(t => OpenSides(grid, gridComp, t, layout, missing) == 0))
        {
            Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };
            var way = dirs.Select(d => gap + d)
                .Where(n => layout.Square.Contains(n) && HasShield(grid, n))
                .OrderByDescending(n => dirs.Count(d => !layout.Contains(n + d) && Walkable(grid, gridComp, n + d)))
                .FirstOrDefault();
            var shield = ShieldAt(grid, gridComp, way);
            if (shield == null || _toClear.Contains(shield.Value))
                continue;

            _toClear.Add(shield.Value);
            Radio(who, "gap", "There's a gap in the AME shielding nobody can reach. Taking a piece off next to it.", 120f);
            Think(who, $"gap{gap}", $"{name} sees the gap in the AME shielding at the {(gap == layout.Square[4] ? "centre" : "edge")} is boxed in, so a piece next to it has to come off first");
        }

        // A spare flatpack in hand that no tile needs: set it down out of the way.
        if (heldPart.IsValid() && missing.All(t => FlatpackOn(grid, gridComp, t) != null))
            _hands.TryDrop(who, heldPart);

        // b. Lay out the flatpacks: stand on each empty tile and put one down.
        var needPack = missing.Where(t => FlatpackOn(grid, gridComp, t) == null).ToList();
        if (needPack.Count > 0)
        {
            if (heldPart.IsValid())
            {
                foreach (var tile in needPack)
                {
                    var key = $"lay{tile}";
                    if (IsClaimedByOther(key, who) || IsClaimedByOther($"stand{tile}", who))
                        continue;

                    Claim(key, who, 60);
                    return new Duty
                    {
                        Kind = DutyKind.LayFlatpack, Target = grid, Tile = tile, StandTile = tile,
                        Spot = _map.GridTileToLocal(grid, gridComp, tile), Range = 0.2f, Duration = 0.3f, Key = key,
                    };
                }

                return null;
            }

            // Fetch one that isn't already laid out, unless enough are already being carried over.
            var carried = _active.Count(a => a.Key != who &&
                (a.Value.Duty.Kind == DutyKind.LayFlatpack ||
                 a.Value.Duty.Kind == DutyKind.FetchItem && Exists(a.Value.Duty.Target) && ProtoOf(a.Value.Duty.Target) == AmePartProto)) +
                _hands.EnumerateHeld(who).Count(h => ProtoOf(h) == AmePartProto);
            if (carried >= needPack.Count)
                return null;

            var part = NearestLoose(station, who, e => ProtoOf(e) == AmePartProto && !IsClaimedByOther($"item{e}", who) &&
                                                       !layout.Square.Contains(TileOf(e)));
            if (part != null)
            {
                Claim($"item{part}", who, 60);
                return new Duty
                {
                    Kind = DutyKind.FetchItem, Target = part.Value, Spot = Transform(part.Value).Coordinates,
                    Range = ReachRange, Duration = 0.5f, Key = $"item{part}",
                };
            }

            var crate = NearestCrateWith(station, who, AmePartProto);
            if (crate != null && !IsClaimedByOther($"crate{crate}", who))
            {
                Claim($"crate{crate}", who, 60);
                return new Duty
                {
                    Kind = DutyKind.OpenCrate, Target = crate.Value, Spot = Transform(crate.Value).Coordinates,
                    Duration = 1.5f, Key = $"crate{crate}",
                    Note = $"{name} goes to lay out the AME shielding and opens up the parts crate",
                };
            }

            // Someone else is already opening the crate or carrying the parts: not actually short.
            if (crate != null || NearestLoose(station, who, e => ProtoOf(e) == AmePartProto && !layout.Square.Contains(TileOf(e))) != null || CarriedByAnyone(AmePartProto))
                return null;

            Think(who, "ame-noparts", $"{name} needs {needPack.Count} more AME flatpack{(needPack.Count == 1 ? "" : "s")} but can't find any");
            Radio(who, "noparts", $"We're {needPack.Count} AME flatpack{(needPack.Count == 1 ? "" : "s")} short, can't finish the shielding.", 300f);
            return null;
        }

        // c. Not before the controller is bolted down in its spot: shielding is solid, and a controller still
        //    being pulled into place gets stuck on it.
        if (!controllerInPlace)
        {
            Think(who, "ame-waitctl", $"{name} holds off on the multitool until the AME controller is bolted down in its spot");
            return null;
        }

        // d. All laid out: multitool them, starting with whichever tile is about to become hardest to reach.
        //    (You have to stand right beside a flatpack to use a tool on it, and shielding blocks the way.)
        var center = layout.Square[4];
        var order = missing
            .Select(t => (Tile: t, Access: OpenSides(grid, gridComp, t, layout, missing)))
            .Where(x => x.Access > 0)
            .OrderBy(x => x.Access)
            .ThenBy(x => x.Tile == center ? 0 : 1);

        foreach (var (tile, _) in order)
        {
            // Several engineers can work at once, as long as nobody picks a tile someone else is standing on.
            var key = $"convert{tile}";
            if (IsClaimedByOther(key, who) || IsClaimedByOther($"stand{tile}", who))
                continue;

            var stand = BesideSpot(who, grid, gridComp, tile, layout, missing.ToHashSet());
            if (stand == null)
                continue;

            Claim(key, who, 60);
            Claim($"stand{stand.Value}", who, 60);
            return new Duty
            {
                Kind = DutyKind.ConvertFlatpack, Target = grid, Tile = tile, StandTile = stand.Value,
                Item = FlatpackOn(grid, gridComp, tile) ?? EntityUid.Invalid,
                Spot = _map.GridTileToLocal(grid, gridComp, stand.Value), Range = 0.15f, Duration = 0.5f, Key = key,
            };
        }

        return null;
    }

    /// <summary>
    /// A tile straight next to this one (not diagonal: tools need the target in reach and not around a corner)
    /// to stand on. Off the plan if possible; otherwise on a tile of the block that isn't shielding yet (never the
    /// target itself, never the controller's spot).
    /// </summary>
    private Vector2i? BesideSpot(EntityUid who, EntityUid grid, MapGridComponent gridComp, Vector2i tile, AmeLayout layout,
        HashSet<Vector2i> unbuilt)
    {
        Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };
        Vector2i? fallback = null;
        foreach (var d in dirs)
        {
            var n = tile + d;
            // Not where someone else stands, and not a tile someone else is about to turn into shielding.
            if (n == layout.ControllerTile || HasShield(grid, n) || !Walkable(grid, gridComp, n) ||
                IsClaimedByOther($"stand{n}", who) || IsClaimedByOther($"convert{n}", who) || IsClaimedByOther($"weld{n}", who))
            {
                continue;
            }

            if (!layout.Contains(n))
                return n;

            if (unbuilt.Contains(n))
                fallback ??= n;
        }

        return fallback;
    }

    /// <summary>How many straight-adjacent tiles you could still stand on to work on this tile.</summary>
    private int OpenSides(EntityUid grid, MapGridComponent gridComp, Vector2i tile, AmeLayout layout, List<Vector2i> unbuilt)
    {
        Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };
        return dirs.Count(d =>
        {
            var n = tile + d;
            return n != layout.ControllerTile && !HasShield(grid, n) && Walkable(grid, gridComp, n) &&
                   (!layout.Contains(n) || unbuilt.Contains(n));
        });
    }

    /// <summary>AME shielding in the controller's room that isn't part of the plan.</summary>
    private IEnumerable<(EntityUid Shield, Vector2i Tile)> StrayShields(EntityUid grid, MapGridComponent gridComp, AmeLayout layout)
    {
        var query = EntityQueryEnumerator<AmeShieldComponent, TransformComponent>();
        var centre = layout.Square[4];
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (xform.GridUid != grid || !xform.Anchored)
                continue;

            var tile = _map.TileIndicesFor(grid, gridComp, xform.Coordinates);
            var markedForClearing = _toClear.Contains(uid);
            if (!markedForClearing && (layout.Square.Contains(tile) || (tile - centre).Length > 10))
                continue;

            yield return (uid, tile);
        }
    }

    private EntityUid? ShieldAt(EntityUid grid, MapGridComponent gridComp, Vector2i tile)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(grid, gridComp, tile);
        while (anchored.MoveNext(out var ent))
        {
            if (HasComp<AmeShieldComponent>(ent))
                return ent;
        }

        return null;
    }

    /// <summary>An AME flatpack lying on this tile, if there is one.</summary>
    private EntityUid? FlatpackOn(EntityUid grid, MapGridComponent gridComp, Vector2i tile)
    {
        var coords = _map.GridTileToLocal(grid, gridComp, tile);
        foreach (var ent in _lookup.GetEntitiesInRange(coords, 0.49f))
        {
            if (ProtoOf(ent) == AmePartProto && !_container.IsEntityInContainer(ent) && TileOf(ent) == tile)
                return ent;
        }

        return null;
    }

    /// <summary>Anyone holding one of these.</summary>
    private bool CarriedByAnyone(string proto)
    {
        var query = EntityQueryEnumerator<Content.Shared.Hands.Components.HandsComponent>();
        while (query.MoveNext(out var uid, out _))
        {
            if (_hands.EnumerateHeld(uid).Any(h => ProtoOf(h) == proto))
                return true;
        }

        return false;
    }

    private Vector2i TileOf(EntityUid uid)
    {
        var xform = Transform(uid);
        if (xform.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? gridComp))
            return new Vector2i(int.MinValue, int.MinValue);

        return _map.TileIndicesFor(grid, gridComp, xform.Coordinates);
    }

    // ------------------------------------------------------------------ doing it

    private DutyProgress StartAmeDuty(EntityUid who, Duty duty, string name)
    {
        switch (duty.Kind)
        {
            case DutyKind.UnboltAmeController:
            {
                if (!Transform(duty.Target).Anchored)
                    return DutyProgress.Done;

                if (!UseTool(who, Anchoring, duty.Target, "a wrench"))
                    return DutyProgress.Failed;

                ColonyAiLog.Action(EntityManager, who, $"{name} starts unbolting the AME controller with a wrench");
                return DutyProgress.Working;
            }

            case DutyKind.GrabAmeController:
                if (!Exists(duty.Target) || Transform(duty.Target).Anchored || !_pulling.TryStartPull(who, duty.Target))
                {
                    Log.Info($"{ToPrettyString(who)} could not start pulling {ToPrettyString(duty.Target)}");
                    return DutyProgress.Failed;
                }

                _lastHaul[who] = _timing.CurTime;
                ColonyAiLog.Action(EntityManager, who, $"{name} grabs the AME controller and starts pulling it over to the high-voltage wire");
                return DutyProgress.Done;

            case DutyKind.HaulAmeController:
            {
                if (_pulling.GetPulling(who) != duty.Target || Transform(duty.Target).GridUid is not { } g || !TryComp(g, out MapGridComponent? gc))
                    return DutyProgress.Failed;

                // Same as a player ctrl-clicking where the pulled thing should go.
                var spot = _map.GridTileToLocal(g, gc, duty.Tile);
                EnsureComp<PullMovingComponent>(duty.Target).MovingTo = spot;
                duty.Step = 0;
                return DutyProgress.Working;
            }

            case DutyKind.LayFlatpack:
            {
                var part = _hands.EnumerateHeld(who).FirstOrDefault(h => ProtoOf(h) == AmePartProto);
                if (!part.IsValid() || !TryComp(duty.Target, out MapGridComponent? gc))
                    return DutyProgress.Failed;

                // Standing on the tile: put it down at their feet.
                if (!_hands.TryDrop(who, part, checkActionBlocker: false) || TileOf(part) != duty.Tile)
                {
                    Log.Info($"{ToPrettyString(who)} put the flatpack down at {TileOf(part)} instead of {duty.Tile}");
                    if (!_container.IsEntityInContainer(part))
                        PickUp(who, part);
                    return DutyProgress.Failed;
                }

                var laid = _ameLayouts.Values.FirstOrDefault(l => l != null && l.Square.Contains(duty.Tile));
                var count = laid?.Square.Count(t => HasShield(duty.Target, t) || FlatpackOn(duty.Target, gc, t) != null) ?? 0;
                ColonyAiLog.Action(EntityManager, who, $"{name} lays out an AME flatpack ({count}/9)");
                return DutyProgress.Done;
            }

            case DutyKind.ConvertFlatpack:
            {
                if (!TryComp(duty.Target, out MapGridComponent? gc) || HasShield(duty.Target, duty.Tile))
                    return DutyProgress.Failed;

                var pack = FlatpackOn(duty.Target, gc, duty.Tile);
                if (pack == null)
                    return DutyProgress.Failed;

                // Nobody (else) standing on it, or they'd end up inside the shielding.
                if (MobInTheWay(_map.GridTileToLocal(duty.Target, gc, duty.Tile), who, out var blocker))
                {
                    Log.Info($"{ToPrettyString(who)} could not unpack at {duty.Tile}: {ToPrettyString(blocker)} is in the way");
                    return DutyProgress.Failed;
                }

                if (!UseTool(who, Pulsing, pack.Value, "a multitool"))
                    return DutyProgress.Failed;

                duty.Item = pack.Value;
                return DutyProgress.Working;
            }

            case DutyKind.WeldShield:
            {
                if (!Exists(duty.Item))
                    return DutyProgress.Done;

                if (FindTool(who, Welding) is not { } welder)
                {
                    Think(who, "nowelder", $"{name} needs a welder to take the shielding apart, but doesn't have one");
                    return DutyProgress.Failed;
                }

                if (!ReadyTool(who, welder))
                    return DutyProgress.Failed;

                // Light it, then weld.
                _toggle.TryActivate(welder, who, showPopup: false);
                if (!_interaction.InteractUsing(who, welder, duty.Item, Transform(duty.Item).Coordinates, checkCanInteract: false))
                {
                    Think(who, "weldfail", $"{name} tries to weld the stray shielding, but the welder won't do it");
                    return DutyProgress.Failed;
                }

                ColonyAiLog.Action(EntityManager, who, $"{name} welds the stray AME shielding back into a flatpack");
                return DutyProgress.Working;
            }

            case DutyKind.FuelAme:
            {
                if (!TryComp(duty.Target, out AmeControllerComponent? ame))
                    return DutyProgress.Failed;

                var jar = _hands.EnumerateHeld(who).FirstOrDefault(h => ProtoOf(h) == AmeJarProto && JarFuel(h) > 0);
                if (!jar.IsValid() || !_slots.TryInsert(duty.Target, ame.FuelSlot, jar, who))
                    return DutyProgress.Failed;

                ColonyAiLog.Action(EntityManager, who, $"{name} loads a fuel jar into the AME controller");
                return DutyProgress.Done;
            }

            case DutyKind.EjectEmptyJar:
            {
                if (!TryComp(duty.Target, out AmeControllerComponent? ame))
                    return DutyProgress.Failed;

                // The slot is locked while it's injecting: stop it first.
                _ame.SetInjecting(duty.Target, false, who, ame);
                if (!_slots.TryEject(duty.Target, ame.FuelSlot, who, out var empty))
                    return DutyProgress.Failed;

                _hands.TryDrop(who, empty.Value);
                ColonyAiLog.Action(EntityManager, who, $"{name} takes the empty fuel jar out of the AME controller");
                return DutyProgress.Done;
            }

            case DutyKind.StartAme:
            case DutyKind.AdjustAme:
            {
                if (!TryComp(duty.Target, out AmeControllerComponent? ame) || ame.FuelSlot.Item == null)
                    return DutyProgress.Failed;

                var (cores, _, _) = AmeReading(duty.Target, ame);
                if (cores == 0)
                    return DutyProgress.Failed;

                // The guidebook's rule: safe injection is twice the core count.
                _ame.SetInjectionAmount(duty.Target, cores * 2, who, ame);
                _ame.SetInjecting(duty.Target, true, who, ame);
                ColonyAiLog.Action(EntityManager, who, duty.Kind == DutyKind.StartAme
                    ? $"{name} sets the injection to {cores * 2} and starts the antimatter engine"
                    : $"{name} sets the AME's injection to the safe {cores * 2}");
                Log.Info($"AME started/adjusted: {AmeStatus(duty.Target, ame)}");

                // Come back and check it's actually making power in a minute.
                _lastAmeCheck[duty.Target] = _timing.CurTime - AmeCheckEvery + TimeSpan.FromSeconds(60);
                return DutyProgress.Done;
            }

            case DutyKind.CheckAme:
            {
                if (!TryComp(duty.Target, out AmeControllerComponent? ame))
                    return DutyProgress.Failed;

                Log.Info($"{ToPrettyString(who)} checked the AME: {AmeStatus(duty.Target, ame)}");
                var (cores, supply, fuel) = AmeReading(duty.Target, ame);
                AnnounceCheck(who, duty.Target, ame, cores, supply);
                if (cores > 0 && ame.Injecting)
                {
                    // The power reading only updates every few seconds, so 0 right after starting is normal.
                    ColonyAiLog.Action(EntityManager, who, supply > 0
                        ? $"{name} checks the antimatter engine: {cores} core{(cores == 1 ? "" : "s")}, making {supply / 1000f:0} kW, fuel {fuel}"
                        : $"{name} checks the antimatter engine: {cores} core{(cores == 1 ? "" : "s")}, injecting, the power reading is still coming up");
                }
                else
                {
                    ColonyAiLog.Action(EntityManager, who, $"{name} checks the antimatter engine and frowns: it isn't running");
                }

                return DutyProgress.Done;
            }
        }

        return DutyProgress.Failed;
    }

    private DutyProgress PollAmeDuty(EntityUid who, Duty duty, string name)
    {
        switch (duty.Kind)
        {
            case DutyKind.UnboltAmeController:
                if (Transform(duty.Target).Anchored)
                    return DutyProgress.Working;

                ColonyAiLog.Action(EntityManager, who, $"{name} unbolts the AME controller");
                return DutyProgress.Done;

            case DutyKind.HaulAmeController:
            {
                var xform = Transform(duty.Target);
                if (xform.GridUid is not { } g || !TryComp(g, out MapGridComponent? gc))
                    return DutyProgress.Failed;

                var target = _map.GridTileToLocal(g, gc, duty.Tile);
                if (duty.Step == 0)
                {
                    // Wait for it to slide into place, then wrench it down.
                    if (_pulling.GetPulling(who) != duty.Target)
                        return DutyProgress.Failed;

                    var off = _transform.ToMapCoordinates(xform.Coordinates).Position - _transform.ToMapCoordinates(target).Position;
                    if (off.Length() > 0.15f)
                        return DutyProgress.Working;

                    if (MobInTheWay(target, who, out var blocker))
                    {
                        Log.Info($"{ToPrettyString(who)} can't anchor the AME controller: {ToPrettyString(blocker)} is in the way");
                        return DutyProgress.Failed;
                    }

                    if (!UseTool(who, Anchoring, duty.Target, "a wrench"))
                        return DutyProgress.Failed;

                    duty.Step = 1;
                    return DutyProgress.Working;
                }

                if (!xform.Anchored)
                    return DutyProgress.Working;

                if (_map.TileIndicesFor(g, gc, xform.Coordinates) != duty.Tile)
                {
                    Think(who, "ame-wrongtile", $"{name} wrenched the AME controller down in the wrong spot");
                    return DutyProgress.Failed;
                }

                ColonyAiLog.Action(EntityManager, who, $"{name} wrenches the AME controller down on top of the high-voltage wire");
                return DutyProgress.Done;
            }

            case DutyKind.ConvertFlatpack:
                if (HasShield(duty.Target, duty.Tile))
                {
                    var layout = _ameLayouts.Values.FirstOrDefault(l => l != null && l.Square.Contains(duty.Tile));
                    var built = layout?.Square.Count(t => HasShield(duty.Target, t)) ?? 0;
                    ColonyAiLog.Action(EntityManager, who, built >= 9
                        ? $"{name} finishes the shielding. The antimatter engine's core is complete"
                        : $"{name} turns a flatpack into AME shielding with a multitool ({built}/9)");
                    return DutyProgress.Done;
                }

                // The flatpack is gone and no shielding appeared: someone took it, or it went wrong.
                return !Exists(duty.Item) ? DutyProgress.Failed : DutyProgress.Working;

            case DutyKind.WeldShield:
                if (Exists(duty.Item))
                    return DutyProgress.Working;

                foreach (var held in _hands.EnumerateHeld(who))
                    _toggle.TryDeactivate(held, who, showPopup: false);
                return DutyProgress.Done;
        }

        return DutyProgress.Failed;
    }

    /// <summary>
    /// Gets a tool with the quality out (belt, pocket...) into their active hand and uses it on the target,
    /// exactly like clicking the target with it. Returns false if they have no such tool or it couldn't be used.
    /// </summary>
    private bool UseTool(EntityUid who, string quality, EntityUid target, string toolName)
    {
        if (FindTool(who, quality) is not { } tool)
        {
            Think(who, $"notool{quality}", $"{Name(who)} needs {toolName} for this, but doesn't have one");
            return false;
        }

        if (!ReadyTool(who, tool))
        {
            Log.Info($"{ToPrettyString(who)} has no free hand for {ToPrettyString(tool)}");
            return false;
        }

        return _interaction.InteractUsing(who, tool, target, Transform(target).Coordinates, checkCanInteract: false);
    }

    // ------------------------------------------------------------------ watching

    /// <summary>
    /// Someone pulling the AME controller who got distracted (hungry, tired) lets go of it, rather than dragging it
    /// off to the kitchen.
    /// </summary>
    private void WatchAme(TimeSpan now)
    {
        var pulled = EntityQueryEnumerator<AmeControllerComponent, PullableComponent>();
        while (pulled.MoveNext(out var ctl, out _, out var pullable))
        {
            if (pullable.Puller is not { } puller || !HasComp<ColonyWorkComponent>(puller))
                continue;

            var hauling = _active.TryGetValue(puller, out var a) &&
                          a.Duty.Kind is DutyKind.GrabAmeController or DutyKind.HaulAmeController;
            if (hauling)
            {
                _lastHaul[puller] = now;
                continue;
            }

            if (_lastHaul.TryGetValue(puller, out var t) && now - t < TimeSpan.FromSeconds(10))
                continue;

            _pulling.TryStopPull(ctl, pullable, puller);
            Log.Info($"{ToPrettyString(puller)} let go of the AME controller");
        }
    }

    /// <summary>Cores, power output (W) and fuel left, as the controller's screen shows them.</summary>
    private (int Cores, float Supply, string Fuel) AmeReading(EntityUid controller, AmeControllerComponent ame)
    {
        var cores = 0;
        if (TryComp(controller, out NodeContainerComponent? nodes) && nodes.Nodes.TryGetValue("ame", out var node) &&
            node.NodeGroup is AmeNodeGroup group)
        {
            cores = group.CoreCount;
        }

        var supply = TryComp(controller, out PowerSupplierComponent? supplier) ? supplier.MaxSupply : 0f;
        var fuel = ame.FuelSlot.Item is { } jar && TryComp(jar, out AmeFuelContainerComponent? f)
            ? $"{f.FuelAmount * 100 / Math.Max(1, f.FuelCapacity)}%"
            : "none";
        return (cores, supply, fuel);
    }

    /// <summary>Everything about the engine's state, for the server log.</summary>
    private string AmeStatus(EntityUid controller, AmeControllerComponent ame)
    {
        var (cores, supply, fuel) = AmeReading(controller, ame);
        var xform = Transform(controller);
        var groupInfo = "no AME node group";
        if (TryComp(controller, out NodeContainerComponent? nodes) && nodes.Nodes.TryGetValue("ame", out var node) &&
            node.NodeGroup is AmeNodeGroup group)
        {
            groupInfo = $"group of {group.Nodes.Count} parts, master {(group.MasterController == controller ? "this controller" : ToPrettyString(group.MasterController))}";
        }

        var onWire = xform.GridUid is { } g && TryComp(g, out MapGridComponent? gc) &&
                     HasHvCable(g, gc, _map.TileIndicesFor(g, gc, xform.Coordinates));
        return $"anchored {xform.Anchored}, on HV wire {onWire}, injecting {ame.Injecting} at {ame.InjectionAmount}, " +
               $"cores {cores}, supply {supply:0} W, fuel {fuel}, {groupInfo}";
    }

    // ------------------------------------------------------------------ testing

    public string DebugAmeReport()
    {
        var lines = new List<string>();
        var query = EntityQueryEnumerator<AmeControllerComponent>();
        while (query.MoveNext(out var uid, out var ame))
            lines.Add($"{ToPrettyString(uid)}: {AmeStatus(uid, ame)}");

        return lines.Count == 0 ? "No AME controllers." : string.Join("\n", lines);
    }

    /// <summary>Sets the AME up instantly as planned, then fuels and starts it. For testing.</summary>
    public string DebugBuildAme()
    {
        var query = EntityQueryEnumerator<AmeControllerComponent>();
        if (!query.MoveNext(out var ctl, out var ame))
            return "No AME controller.";

        var layout = AmeLayoutFor(ctl);
        var xform = Transform(ctl);
        if (layout == null || xform.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? gridComp))
            return "No plan for the AME.";

        if (xform.Anchored)
            _transform.Unanchor(ctl, xform);

        _transform.AnchorEntity((ctl, xform, null), _map.GridTileToLocal(grid, gridComp, layout.ControllerTile));
        foreach (var tile in layout.Square)
        {
            if (!HasShield(grid, tile))
                Spawn("AmeShielding", _map.GridTileToLocal(grid, gridComp, tile));
        }

        var jar = Spawn(AmeJarProto, xform.Coordinates);
        _slots.TryInsert(ctl, ame.FuelSlot, jar, null);
        _ame.SetInjectionAmount(ctl, 2, null, ame);
        _ame.SetInjecting(ctl, true, null, ame);
        return $"Built: controller at {layout.ControllerTile}, block centred on {layout.Square[4]}. {AmeStatus(ctl, ame)}";
    }

    /// <summary>
    /// Recreates a jam for testing: controller loose and wedged into a corner of the block, shielding on the other
    /// tiles, no fuel. The engineers (and their lead) have to sort it out.
    /// </summary>
    public string DebugJamAme()
    {
        var query = EntityQueryEnumerator<AmeControllerComponent>();
        if (!query.MoveNext(out var ctl, out var ame))
            return "No AME controller.";

        var layout = AmeLayoutFor(ctl);
        var xform = Transform(ctl);
        if (layout == null || xform.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? gridComp))
            return "No plan for the AME.";

        // Fuel comes out onto the floor, as it would if someone pulled it.
        _ame.SetInjecting(ctl, false, null, ame);
        _slots.TryEject(ctl, ame.FuelSlot, null, out _);

        if (xform.Anchored)
            _transform.Unanchor(ctl, xform);

        // The corner of the block nearest the controller's spot.
        var corner = layout.Square.Where(t => t != layout.Square[4])
            .OrderBy(t => (t - layout.ControllerTile).LengthSquared).ThenBy(t => t.Y).First();
        _transform.SetCoordinates(ctl, _map.GridTileToLocal(grid, gridComp, corner));

        foreach (var tile in layout.Square)
        {
            if (tile != corner && !HasShield(grid, tile))
                Spawn("AmeShielding", _map.GridTileToLocal(grid, gridComp, tile));
        }

        _lastAmeProgress = _timing.CurTime - TimeSpan.FromSeconds(60);
        return $"Jammed: controller loose at {corner}, shielding on the other 8 tiles, fuel jar popped out onto the floor.";
    }

    // ------------------------------------------------------------------ planning

    /// <summary>
    /// Plans the engine: the controller on an HV wire tile in its room, with the 3x3 of shielding against it.
    /// Rules: doors stay clear, the rest of the room stays one walkable area, and the controller keeps a free
    /// tile next to it so it can be reached. Prefers the block near the middle of the room, and a short haul.
    /// A controller already bolted down on a wire with room around it stays put.
    /// </summary>
    public AmeLayout? AmeLayoutFor(EntityUid controller)
    {
        if (_ameLayouts.TryGetValue(controller, out var cached))
            return cached;

        var xform = Transform(controller);
        if (xform.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? gridComp))
            return null;

        var ctl = _map.TileIndicesFor(grid, gridComp, xform.Coordinates);
        Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };

        // Already built and sound (controller bolted on the wire, a full 3x3 of shielding against it): that's the plan.
        // Never tear down a working engine to match some other idea of where it should go.
        if (xform.Anchored && HasHvCable(grid, gridComp, ctl))
        {
            foreach (var d in dirs)
            {
                var touch = ctl + d;
                for (var ox = 0; ox < 3; ox++)
                for (var oy = 0; oy < 3; oy++)
                {
                    var origin = touch - new Vector2i(ox, oy);
                    var square = new List<Vector2i>();
                    for (var y = 0; y < 3; y++)
                    for (var x = 0; x < 3; x++)
                        square.Add(origin + new Vector2i(x, y));

                    if (square.Contains(ctl) || !square.All(t => HasShield(grid, t)))
                        continue;

                    var existing = new AmeLayout { Square = square, ControllerTile = ctl };
                    _ameLayouts[controller] = existing;
                    Log.Info($"AME plan: keeping the engine that's already built (controller at {ctl}, block centred on {square[4]})");
                    return existing;
                }
            }
        }

        // The room: walkable tiles reachable from the controller without going through a door.
        var room = new HashSet<Vector2i>();
        var doorFront = new HashSet<Vector2i>();
        var queue = new Queue<Vector2i>();
        foreach (var d in dirs)
        {
            var t = ctl + d;
            if (Walkable(grid, gridComp, t))
            {
                room.Add(t);
                queue.Enqueue(t);
            }
        }

        while (queue.Count > 0 && room.Count < 400)
        {
            var t = queue.Dequeue();
            foreach (var d in dirs)
            {
                var n = t + d;
                if (IsDoor(grid, gridComp, n))
                {
                    doorFront.Add(t);
                    continue;
                }

                if ((n - ctl).Length > 12 || room.Contains(n) || !Walkable(grid, gridComp, n))
                    continue;

                room.Add(n);
                queue.Enqueue(n);
            }
        }

        if (room.Count == 0)
            return null;

        var parts = CountParts(grid) + room.Count(t => HasShield(grid, t));
        var centroid = new Vector2(room.Average(t => (float) t.X), room.Average(t => (float) t.Y));
        var here = new Vector2(ctl.X, ctl.Y);

        // Where the controller could go: on the wire, in this room. Including where it is, if it's on a wire.
        var spots = room.Where(t => !doorFront.Contains(t) && HasHvCable(grid, gridComp, t)).ToList();
        var stayable = HasHvCable(grid, gridComp, ctl);
        if (stayable)
            spots.Add(ctl);

        AmeLayout? best = null;
        var bestScore = float.MaxValue;
        foreach (var spot in spots)
        {
            foreach (var d in dirs)
            {
                var touch = spot + d;
                for (var ox = 0; ox < 3; ox++)
                for (var oy = 0; oy < 3; oy++)
                {
                    var origin = touch - new Vector2i(ox, oy);
                    var square = new List<Vector2i>();
                    for (var y = 0; y < 3; y++)
                    for (var x = 0; x < 3; x++)
                        square.Add(origin + new Vector2i(x, y));

                    if (square.Contains(spot) || parts < 9)
                        continue;

                    if (!square.All(t => (room.Contains(t) || HasShield(grid, t)) && !doorFront.Contains(t)))
                        continue;

                    var layout = new AmeLayout { Square = square, ControllerTile = spot };

                    // Leaves a free tile next to the controller, so it can be reached to fuel and set.
                    if (!dirs.Any(dd => room.Contains(spot + dd) && !layout.Contains(spot + dd)))
                        continue;

                    if (!LeavesRoomConnected(room, doorFront, layout))
                        continue;

                    var middle = new Vector2(square[4].X, square[4].Y);
                    var score = (middle - centroid).Length() * 2f + (new Vector2(spot.X, spot.Y) - here).Length() * 0.3f;
                    if (spot == ctl && xform.Anchored)
                        score -= 100f; // already set up there: keep it

                    score -= square.Count(t => HasShield(grid, t)) * 4f; // reuse shielding that's already built

                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = layout;
                    }
                }
            }
        }

        _ameLayouts[controller] = best;
        if (best == null)
            Log.Warning($"No spot for an AME near {ToPrettyString(controller)}: {room.Count} tiles, {spots.Count} on HV wire, {parts} parts");
        else
            Log.Info($"AME plan: controller at {best.ControllerTile} on the HV wire (now at {ctl}, anchored {xform.Anchored}), block centred on {best.Square[4]}");

        return best;
    }

    /// <summary>After building, can you still walk between every remaining part of the room, including its doors?</summary>
    private static bool LeavesRoomConnected(HashSet<Vector2i> room, HashSet<Vector2i> doorFront, AmeLayout layout)
    {
        Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };
        var left = room.Where(t => !layout.Contains(t)).ToHashSet();
        if (left.Count == 0 || doorFront.Any(layout.Contains))
            return false;

        var start = left.FirstOrDefault(doorFront.Contains);
        if (!left.Contains(start))
            start = left.First();

        var seen = new HashSet<Vector2i> { start };
        var queue = new Queue<Vector2i>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            foreach (var d in dirs)
            {
                var n = t + d;
                if (left.Contains(n) && seen.Add(n))
                    queue.Enqueue(n);
            }
        }

        return seen.Count == left.Count;
    }

    private int CountParts(EntityUid grid)
    {
        var count = 0;
        var query = EntityQueryEnumerator<MetaDataComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var meta, out _))
        {
            if (meta.EntityPrototype?.ID == AmePartProto && _transform.GetGrid(uid) == grid)
                count++;
        }

        return count;
    }

    private bool HasShield(EntityUid grid, Vector2i tile)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(grid, Comp<MapGridComponent>(grid), tile);
        while (anchored.MoveNext(out var ent))
        {
            if (HasComp<AmeShieldComponent>(ent))
                return true;
        }

        return false;
    }

    private bool HasHvCable(EntityUid grid, MapGridComponent gridComp, Vector2i tile)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(grid, gridComp, tile);
        while (anchored.MoveNext(out var ent))
        {
            if (ProtoOf(ent.Value) == HvCableProto)
                return true;
        }

        return false;
    }

    private int JarFuel(EntityUid jar) => TryComp(jar, out AmeFuelContainerComponent? fuel) ? fuel.FuelAmount : 0;
}
