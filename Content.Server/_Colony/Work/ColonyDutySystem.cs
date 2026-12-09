using System.Linq;
using Content.Server.Ame.Components;
using Content.Server.Ame.EntitySystems;
using Content.Server.NPC.HTN;
using Content.Server.Solar.Components;
using Content.Server.Solar.EntitySystems;
using Content.Server.Storage.EntitySystems;
using Content.Server._Colony.Ai;
using Content.Shared.Ame.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Lock;
using Content.Shared.Maps;
using Content.Shared.Mobs.Components;
using Content.Shared.Physics;
using Content.Shared.Roles;
using Content.Shared.Station.Systems;
using Content.Shared.Storage.Components;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Colony.Work;

public enum DutyKind
{
    AlignSolars,
    OpenAmeCrate,
    FetchAmePart,
    PlaceAmePart,
    FetchAmeFuel,
    FuelAme,
    EjectEmptyJar,
    StartAme,
}

/// <summary>One concrete job task: where to go, how long it takes, and what happens when it's done.</summary>
public sealed class Duty
{
    public DutyKind Kind;
    public EntityUid Target;
    public EntityCoordinates Spot;
    public float Duration;

    /// <summary>For placing AME parts: the tile the part goes on.</summary>
    public Vector2i Tile;

    /// <summary>For placing AME parts: the tile they stand on while doing it.</summary>
    public Vector2i StandTile;

    /// <summary>How close to Spot they need to get. Small for "stand exactly here", larger for "reach this".</summary>
    public float Range = 1.5f;
}

/// <summary>
/// Real job work for colonists. For now: engineers keep the station powered by aligning the solar panels
/// and building, fuelling and starting the antimatter engine (AME). Each step uses the game's own systems,
/// so the engine really produces power (and really runs out of fuel).
/// </summary>
public sealed class ColonyDutySystem : EntitySystem
{
    [Dependency] private AmeControllerSystem _ame = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private HTNSystem _htn = default!;
    [Dependency] private EntityStorageSystem _storage = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private ItemSlotsSystem _slots = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private PowerSolarSystem _solar = default!;
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private StationSystem _station = default!;
    [Dependency] private TurfSystem _turf = default!;

    private static readonly HashSet<ProtoId<JobPrototype>> EngineeringJobs = new()
    {
        "StationEngineer", "ChiefEngineer", "TechnicalAssistant",
    };

    private static readonly EntProtoId AmeShielding = "AmeShielding";
    private const string AmePartProto = "AmePartFlatpack";
    private const string AmeJarProto = "AmeJar";

    /// <summary>Who is busy with what, so two engineers don't do the same thing.</summary>
    private readonly Dictionary<string, (EntityUid Who, TimeSpan Until)> _claims = new();

    /// <summary>Duties being carried out right now, to give up on ones that take far too long.</summary>
    private readonly Dictionary<EntityUid, (Duty Duty, TimeSpan Started)> _active = new();

    /// <summary>Things a colonist recently gave up on, so they try something else for a bit.</summary>
    private readonly Dictionary<(EntityUid, string), TimeSpan> _avoid = new();

    private float _nextWatchdog;

    /// <summary>On top of the duty's own time, how long walking there may take before they give up.</summary>
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(45);

    /// <summary>The 3x3 area chosen for each AME's shielding.</summary>
    private readonly Dictionary<EntityUid, List<Vector2i>> _ameSquares = new();

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<Content.Shared.GameTicking.RoundRestartCleanupEvent>(_ =>
        {
            _claims.Clear();
            _ameSquares.Clear();
            _active.Clear();
            _avoid.Clear();
        });
    }

    // ------------------------------------------------------------------ keeping track

    /// <summary>Called when the colonist actually sets off to do a duty (not just while planning).</summary>
    public void BeginDuty(EntityUid who, Duty duty)
    {
        _active[who] = (duty, _timing.CurTime);
        Log.Info($"{ToPrettyString(who)} starts {duty.Kind}");
    }

    public void EndDuty(EntityUid who, Duty duty, bool ok)
    {
        _active.Remove(who);
        if (!ok)
        {
            ReleaseFor(duty);
            Avoid(who, duty);
        }

        Log.Info($"{ToPrettyString(who)} {(ok ? "finished" : "failed")} {duty.Kind}");
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        _nextWatchdog -= frameTime;
        if (_nextWatchdog > 0f)
            return;

        _nextWatchdog = 2f;
        var now = _timing.CurTime;
        foreach (var (who, (duty, started)) in _active.ToList())
        {
            if (now - started < GiveUpAfter + TimeSpan.FromSeconds(duty.Duration))
                continue;

            _active.Remove(who);
            ReleaseFor(duty);
            Avoid(who, duty);

            if (TryComp(who, out HTNComponent? htn) && htn.Plan != null)
            {
                _htn.ShutdownTask(htn.Plan.CurrentOperator, htn.Blackboard, HTNOperatorStatus.Failed);
                _htn.ShutdownPlan(htn);
            }

            Log.Info($"{ToPrettyString(who)} gave up on {duty.Kind} after {(int) (now - started).TotalSeconds}s");
        }
    }

    private static string KeyFor(Duty duty) => duty.Kind switch
    {
        DutyKind.AlignSolars => "solars",
        DutyKind.OpenAmeCrate => $"crate{duty.Target}",
        DutyKind.FetchAmePart or DutyKind.FetchAmeFuel => $"item{duty.Target}",
        DutyKind.PlaceAmePart => $"tile{duty.Target}{duty.Tile}",
        _ => "ame",
    };

    private void ReleaseFor(Duty duty)
    {
        Release(KeyFor(duty));
        if (duty.Kind == DutyKind.PlaceAmePart)
            Release($"stand{duty.Target}{duty.StandTile}");
    }

    private void Avoid(EntityUid who, Duty duty) => _avoid[(who, KeyFor(duty))] = _timing.CurTime + TimeSpan.FromSeconds(30);

    private bool Avoiding(EntityUid who, string key) => _avoid.TryGetValue((who, key), out var until) && until > _timing.CurTime;

    // ------------------------------------------------------------------ finding work

    public Duty? FindDuty(EntityUid who)
    {
        if (!TryComp(who, out ColonyWorkComponent? work) || work.Job is not { } job || !EngineeringJobs.Contains(job))
            return null;

        var station = _station.GetOwningStation(work.Posts.FirstOrDefault());
        if (station == null)
            return null;

        return SolarDuty(who, station.Value) ?? AmeDuty(who, station.Value);
    }

    private Duty? SolarDuty(EntityUid who, EntityUid station)
    {
        if (SolarsTracking() || IsClaimedByOther("solars", who))
            return null;

        var here = _transform.GetWorldPosition(who);
        EntityUid? best = null;
        var bestDist = float.MaxValue;
        var query = EntityQueryEnumerator<SolarControlConsoleComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (_station.GetOwningStation(uid, xform) != station)
                continue;

            var dist = (_transform.GetWorldPosition(xform) - here).Length();
            if (dist < bestDist)
            {
                bestDist = dist;
                best = uid;
            }
        }

        if (best == null)
            return null;

        Claim("solars", who, 120);
        return new Duty { Kind = DutyKind.AlignSolars, Target = best.Value, Spot = Transform(best.Value).Coordinates, Duration = 6f };
    }

    private bool SolarsTracking()
    {
        var velocityOff = Math.Abs((_solar.TargetPanelVelocity - _solar.SunAngularVelocity).Degrees) > 0.0001;
        var angleOff = Math.Abs(Angle.ShortestDistance(_solar.TargetPanelRotation, _solar.TowardsSun).Degrees) > 5;
        return !velocityOff && !angleOff;
    }

    private Duty? AmeDuty(EntityUid who, EntityUid station)
    {
        var controller = FindOnStation<AmeControllerComponent>(station);
        if (controller == null || !TryComp(controller.Value, out AmeControllerComponent? ame))
            return null;

        var square = AmeSquare(controller.Value);
        if (square == null)
            return null;

        var grid = Transform(controller.Value).GridUid!.Value;
        var missing = square.Where(t => !HasShield(grid, t)).ToList();
        var held = _hands.EnumerateHeld(who).ToList();
        var heldPart = held.FirstOrDefault(h => ProtoOf(h) == AmePartProto);
        var heldJar = held.FirstOrDefault(h => ProtoOf(h) == AmeJarProto && JarFuel(h) > 0);

        // 1. Build the shielding, one part at a time.
        if (missing.Count > 0)
        {
            if (heldPart.IsValid())
                return PlacePartDuty(who, grid, square, missing);

            var part = NearestLoose(station, who, e => ProtoOf(e) == AmePartProto && !IsClaimedByOther($"item{e}", who));
            if (part != null)
            {
                Claim($"item{part}", who, 60);
                return new Duty { Kind = DutyKind.FetchAmePart, Target = part.Value, Spot = Transform(part.Value).Coordinates, Duration = 1.5f };
            }

            var crate = NearestCrateWith(station, who, AmePartProto);
            if (crate != null && !IsClaimedByOther($"crate{crate}", who))
            {
                Claim($"crate{crate}", who, 60);
                return new Duty { Kind = DutyKind.OpenAmeCrate, Target = crate.Value, Spot = Transform(crate.Value).Coordinates, Duration = 3f };
            }

            return null;
        }

        var ctlSpot = Transform(controller.Value).Coordinates;
        if (IsClaimedByOther("ame", who))
            return null;

        // 2. Swap out an empty jar.
        if (ame.FuelSlot.Item is { } loaded && JarFuel(loaded) <= 0)
        {
            Claim("ame", who, 60);
            return new Duty { Kind = DutyKind.EjectEmptyJar, Target = controller.Value, Spot = ctlSpot, Duration = 2f };
        }

        // 3. Load fuel.
        if (ame.FuelSlot.Item == null)
        {
            if (heldJar.IsValid())
            {
                Claim("ame", who, 60);
                return new Duty { Kind = DutyKind.FuelAme, Target = controller.Value, Spot = ctlSpot, Duration = 3f };
            }

            var jar = NearestLoose(station, who, e => ProtoOf(e) == AmeJarProto && JarFuel(e) > 0 && !IsClaimedByOther($"item{e}", who));
            if (jar != null)
            {
                Claim($"item{jar}", who, 60);
                return new Duty { Kind = DutyKind.FetchAmeFuel, Target = jar.Value, Spot = Transform(jar.Value).Coordinates, Duration = 1.5f };
            }

            return null;
        }

        // 4. Fuelled but off: start it at a safe injection rate.
        if (!ame.Injecting)
        {
            Claim("ame", who, 60);
            return new Duty { Kind = DutyKind.StartAme, Target = controller.Value, Spot = ctlSpot, Duration = 3f };
        }

        return null;
    }

    private Duty? PlacePartDuty(EntityUid who, EntityUid grid, List<Vector2i> square, List<Vector2i> missing)
    {
        var gridComp = Comp<MapGridComponent>(grid);
        var center = square[4];

        // Centre first (while there is still room to stand next to it), then the rest.
        var order = missing.OrderBy(t => t == center ? 0 : 1);
        foreach (var tile in order)
        {
            if (IsClaimedByOther($"tile{grid}{tile}", who))
                continue;

            var stand = StandingSpot(who, grid, gridComp, tile, square);
            if (stand == null)
                continue;

            Claim($"tile{grid}{tile}", who, 60);
            Claim($"stand{grid}{stand.Value}", who, 60);
            return new Duty
            {
                Kind = DutyKind.PlaceAmePart,
                Target = grid,
                Tile = tile,
                StandTile = stand.Value,
                Spot = _map.GridTileToLocal(grid, gridComp, stand.Value),
                Range = 0.6f,
                Duration = 5f,
            };
        }

        return null;
    }

    /// <summary>
    /// Where to stand while building a piece: never inside the 3x3 itself (they'd end up standing on the next
    /// tile to build, or get walled in), up to two tiles away from the piece.
    /// </summary>
    private Vector2i? StandingSpot(EntityUid who, EntityUid grid, MapGridComponent gridComp, Vector2i tile, List<Vector2i> square)
    {
        var options = new List<Vector2i>();
        for (var dx = -2; dx <= 2; dx++)
        for (var dy = -2; dy <= 2; dy++)
        {
            var n = tile + new Vector2i(dx, dy);
            if (dx * dx + dy * dy > 5 || square.Contains(n))
                continue;

            if (!IsFloor(grid, gridComp, n) || IsBlocked(grid, gridComp, n) || IsClaimedByOther($"stand{grid}{n}", who))
                continue;

            // Not a dead end: there must be a way out other than through the shielding.
            if (!HasExit(grid, gridComp, n, square))
                continue;

            options.Add(n);
        }

        return options.Count == 0 ? null : options.OrderBy(n => (n - tile).LengthSquared).First();
    }

    private bool HasExit(EntityUid grid, MapGridComponent gridComp, Vector2i tile, List<Vector2i> square)
    {
        Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };
        return dirs.Count(d =>
        {
            var n = tile + d;
            return !square.Contains(n) && IsFloor(grid, gridComp, n) && !IsBlocked(grid, gridComp, n);
        }) >= 1;
    }

    // ------------------------------------------------------------------ doing work

    /// <summary>Carries out a duty once the colonist has arrived and spent the time on it.</summary>
    public bool Perform(EntityUid who, Duty duty)
    {
        var name = ColonyAiLog.NameOf(EntityManager, who);
        switch (duty.Kind)
        {
            case DutyKind.AlignSolars:
                _solar.TargetPanelRotation = _solar.TowardsSun;
                _solar.TargetPanelVelocity = _solar.SunAngularVelocity;
                ColonyAiLog.Action(EntityManager, who, $"{name} sets the solar panels to track the sun");
                Release("solars");
                return true;

            case DutyKind.OpenAmeCrate:
                if (!Exists(duty.Target))
                    return false;

                if (TryComp(duty.Target, out LockComponent? lockComp) && lockComp.Locked)
                    _lock.TryUnlock(duty.Target, who, lockComp, skipDoAfter: true);

                if (!_storage.TryOpenStorage(who, duty.Target))
                    _storage.OpenStorage(duty.Target, who);

                ColonyAiLog.Action(EntityManager, who, $"{name} cracks open the {ColonyAiLog.NameOf(EntityManager, duty.Target)}");
                Release($"crate{duty.Target}");
                return true;

            case DutyKind.FetchAmePart:
            case DutyKind.FetchAmeFuel:
                Release($"item{duty.Target}");
                if (!Exists(duty.Target) || _container.IsEntityInContainer(duty.Target))
                {
                    Log.Info($"{ToPrettyString(who)} found {duty.Target} already taken");
                    return false;
                }

                if (!PickUp(who, duty.Target))
                {
                    Log.Info($"{ToPrettyString(who)} could not pick up {ToPrettyString(duty.Target)}");
                    return false;
                }

                ColonyAiLog.Action(EntityManager, who, duty.Kind == DutyKind.FetchAmePart
                    ? $"{name} picks up an AME part"
                    : $"{name} grabs a jar of antimatter fuel");
                return true;

            case DutyKind.PlaceAmePart:
                return PlacePart(who, duty, name);

            case DutyKind.FuelAme:
            {
                Release("ame");
                if (!TryComp(duty.Target, out AmeControllerComponent? ame))
                    return false;

                var jar = _hands.EnumerateHeld(who).FirstOrDefault(h => ProtoOf(h) == AmeJarProto && JarFuel(h) > 0);
                if (!jar.IsValid() || !_slots.TryInsert(duty.Target, ame.FuelSlot, jar, who))
                    return false;

                ColonyAiLog.Action(EntityManager, who, $"{name} loads a fuel jar into the antimatter engine");
                return true;
            }

            case DutyKind.EjectEmptyJar:
            {
                Release("ame");
                if (!TryComp(duty.Target, out AmeControllerComponent? ame))
                    return false;

                if (!_slots.TryEject(duty.Target, ame.FuelSlot, who, out var empty))
                    return false;

                _hands.TryDrop(who, empty.Value);
                ColonyAiLog.Action(EntityManager, who, $"{name} pulls the empty fuel jar out of the antimatter engine");
                return true;
            }

            case DutyKind.StartAme:
            {
                Release("ame");
                if (!TryComp(duty.Target, out AmeControllerComponent? ame) || ame.FuelSlot.Item == null)
                    return false;

                // 2 per core is the most the engine takes without becoming unstable. One 3x3 block is one core.
                _ame.SetInjectionAmount(duty.Target, 2, who, ame);
                _ame.SetInjecting(duty.Target, true, who, ame);
                ColonyAiLog.Action(EntityManager, who, $"{name} fires up the antimatter engine. Power is flowing");
                return true;
            }
        }

        return false;
    }

    private bool PlacePart(EntityUid who, Duty duty, string name)
    {
        var claimKey = $"tile{duty.Target}{duty.Tile}";
        Release(claimKey);

        var part = _hands.EnumerateHeld(who).FirstOrDefault(h => ProtoOf(h) == AmePartProto);
        if (!part.IsValid() || !TryComp(duty.Target, out MapGridComponent? gridComp))
        {
            Log.Info($"{ToPrettyString(who)} could not build: not holding an AME part");
            return false;
        }

        Release($"stand{duty.Target}{duty.StandTile}");
        if (HasShield(duty.Target, duty.Tile) || IsBlocked(duty.Target, gridComp, duty.Tile))
        {
            Log.Info($"{ToPrettyString(who)} could not build at {duty.Tile}: already built or blocked");
            return false;
        }

        // Nobody even partly on it, or they'd be stuck inside the shielding.
        var coords = _map.GridTileToLocal(duty.Target, gridComp, duty.Tile);
        var mobs = new HashSet<Entity<MobStateComponent>>();
        _lookup.GetEntitiesInRange(coords, 0.85f, mobs);
        if (mobs.Count > 0)
        {
            Log.Info($"{ToPrettyString(who)} could not build at {duty.Tile}: {ToPrettyString(mobs.First().Owner)} is in the way");
            return false;
        }

        Del(part);
        Spawn(AmeShielding, coords);

        var built = AmeSquareFor(duty.Target, duty.Tile)?.Count(t => HasShield(duty.Target, t)) ?? 0;
        ColonyAiLog.Action(EntityManager, who, built >= 9
            ? $"{name} fits the last piece. The antimatter engine's core is complete"
            : $"{name} assembles a piece of the antimatter engine ({built}/9)");
        return true;
    }

    private bool PickUp(EntityUid who, EntityUid item)
    {
        if (_hands.TryPickupAnyHand(who, item, checkActionBlocker: false))
            return true;

        // Hands full (a snack, say): put things down and try again.
        foreach (var held in _hands.EnumerateHeld(who).ToList())
            _hands.TryDrop(who, held);

        return _hands.TryPickupAnyHand(who, item, checkActionBlocker: false);
    }

    // ------------------------------------------------------------------ AME layout

    /// <summary>
    /// Picks the 3x3 area for the shielding: clear floor, touching the controller on one side.
    /// </summary>
    private List<Vector2i>? AmeSquare(EntityUid controller)
    {
        if (_ameSquares.TryGetValue(controller, out var cached))
            return cached;

        var xform = Transform(controller);
        if (xform.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? gridComp))
            return null;

        var ctl = _map.TileIndicesFor(grid, gridComp, xform.Coordinates);
        Vector2i[] dirs = { new(0, -1), new(0, 1), new(1, 0), new(-1, 0) };
        foreach (var d in dirs)
        {
            var touch = ctl + d;
            // Try squares that have the touching tile in the middle of an edge first, then on a corner.
            var offsets = new List<Vector2i>();
            for (var ox = -2; ox <= 0; ox++)
            for (var oy = -2; oy <= 0; oy++)
                offsets.Add(new Vector2i(ox, oy));

            foreach (var o in offsets.OrderBy(o => Math.Abs(o.X + 1) + Math.Abs(o.Y + 1)))
            {
                var corner = touch + o;
                var tiles = new List<Vector2i>();
                for (var x = 0; x < 3; x++)
                for (var y = 0; y < 3; y++)
                    tiles.Add(corner + new Vector2i(x, y));

                if (tiles.Contains(ctl))
                    continue;

                if (tiles.All(t => HasShield(grid, t) || (IsFloor(grid, gridComp, t) && !IsBlocked(grid, gridComp, t))))
                {
                    // Index 4 is the centre: sort by row then column so it lands there.
                    tiles = tiles.OrderBy(t => t.Y).ThenBy(t => t.X).ToList();
                    _ameSquares[controller] = tiles;
                    Log.Info($"AME shielding will go at {tiles[0]} to {tiles[8]} next to {ToPrettyString(controller)}");
                    return tiles;
                }
            }
        }

        Log.Warning($"No clear 3x3 space for AME shielding next to {ToPrettyString(controller)}");
        _ameSquares[controller] = null!;
        return null;
    }

    private List<Vector2i>? AmeSquareFor(EntityUid grid, Vector2i tile)
    {
        return _ameSquares.Values.FirstOrDefault(s => s != null && s.Contains(tile));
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

    private bool IsFloor(EntityUid grid, MapGridComponent gridComp, Vector2i tile)
    {
        return _map.TryGetTileRef(grid, gridComp, tile, out var tileRef) && !tileRef.Tile.IsEmpty && !_turf.IsSpace(tileRef);
    }

    private bool IsBlocked(EntityUid grid, MapGridComponent gridComp, Vector2i tile)
    {
        return _turf.IsTileBlocked(grid, tile,
            CollisionGroup.Impassable | CollisionGroup.MidImpassable | CollisionGroup.HighImpassable | CollisionGroup.LowImpassable,
            gridComp);
    }

    // ------------------------------------------------------------------ helpers

    private string ProtoOf(EntityUid uid) => MetaData(uid).EntityPrototype?.ID ?? string.Empty;

    private int JarFuel(EntityUid jar) => TryComp(jar, out AmeFuelContainerComponent? fuel) ? fuel.FuelAmount : 0;

    private EntityUid? FindOnStation<T>(EntityUid station) where T : IComponent
    {
        var query = EntityQueryEnumerator<T, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (_station.GetOwningStation(uid, xform) == station)
                return uid;
        }

        return null;
    }

    /// <summary>The nearest matching item lying around (not in a crate, a bag or someone's hand).</summary>
    private EntityUid? NearestLoose(EntityUid station, EntityUid who, Func<EntityUid, bool> match)
    {
        var here = _transform.GetWorldPosition(who);
        EntityUid? best = null;
        var bestDist = float.MaxValue;
        var query = EntityQueryEnumerator<MetaDataComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (!match(uid) || _container.IsEntityInContainer(uid) || _station.GetOwningStation(uid, xform) != station)
                continue;

            var dist = (_transform.GetWorldPosition(xform) - here).Length();
            if (dist < bestDist)
            {
                bestDist = dist;
                best = uid;
            }
        }

        return best;
    }

    private EntityUid? NearestCrateWith(EntityUid station, EntityUid who, string proto)
    {
        var here = _transform.GetWorldPosition(who);
        EntityUid? best = null;
        var bestDist = float.MaxValue;
        var query = EntityQueryEnumerator<EntityStorageComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var storage, out var xform))
        {
            if (storage.Open || storage.Contents.ContainedEntities.All(e => ProtoOf(e) != proto))
                continue;

            if (_station.GetOwningStation(uid, xform) != station)
                continue;

            var dist = (_transform.GetWorldPosition(xform) - here).Length();
            if (dist < bestDist)
            {
                bestDist = dist;
                best = uid;
            }
        }

        return best;
    }

    private bool IsClaimedByOther(string key, EntityUid who)
    {
        if (Avoiding(who, key))
            return true;

        return _claims.TryGetValue(key, out var c) && c.Who != who && c.Until > _timing.CurTime && Exists(c.Who);
    }

    private void Claim(string key, EntityUid who, float seconds)
    {
        _claims[key] = (who, _timing.CurTime + TimeSpan.FromSeconds(seconds));
    }

    public void Release(string key) => _claims.Remove(key);
}
