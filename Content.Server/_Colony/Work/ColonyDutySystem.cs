using System.Linq;
using System.Numerics;
using Content.Server.Ame;
using Content.Server.Ame.Components;
using Content.Server.Power.Components;
using Content.Shared.NodeContainer;
using Content.Server.Ame.EntitySystems;
using Content.Server.NPC.HTN;
using Content.Server.Solar.Components;
using Content.Server.Solar.EntitySystems;
using Content.Server.Storage.EntitySystems;
using Content.Server._Colony.Ai;
using Content.Shared.Ame.Components;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Doors.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Lock;
using Content.Shared.Maps;
using Content.Shared.Movement.Pulling.Components;
using Content.Shared.Movement.Pulling.Systems;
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
    CheckAme,
    GrabAmeController,
    HaulAmeController,
}

/// <summary>Where an AME's shielding goes: the 3x3 block, plus a line of extra pieces linking it to the controller.</summary>
public sealed class AmeLayout
{
    /// <summary>Row by row, so index 4 is the centre.</summary>
    public List<Vector2i> Square = new();

    /// <summary>From the block's side to the controller's side.</summary>
    public List<Vector2i> Link = new();

    /// <summary>
    /// Where the controller has to be bolted down: on the station's high-voltage cable, touching the block.
    /// Null when it stays where it is.
    /// </summary>
    public Vector2i? ControllerTile;

    public IEnumerable<Vector2i> All => Square.Concat(Link);

    public bool Contains(Vector2i tile) => Square.Contains(tile) || Link.Contains(tile) || ControllerTile == tile;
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
    [Dependency] private PullingSystem _pulling = default!;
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

    /// <summary>
    /// How far they can reach to grab something. A bit more than arm's length, so parts left on the crates are
    /// still reachable once the shielding is built in front of them.
    /// </summary>
    private const float ReachRange = 2.3f;
    private const string AmePartProto = "AmePartFlatpack";
    private const string AmeJarProto = "AmeJar";

    /// <summary>Who is busy with what, so two engineers don't do the same thing.</summary>
    private readonly Dictionary<string, (EntityUid Who, TimeSpan Until)> _claims = new();

    /// <summary>Duties being carried out right now, to give up on ones that take far too long.</summary>
    private readonly Dictionary<EntityUid, (Duty Duty, TimeSpan Started)> _active = new();

    /// <summary>Things a colonist recently gave up on, so they try something else for a bit.</summary>
    private readonly Dictionary<(EntityUid, string), TimeSpan> _avoid = new();

    private float _nextWatchdog;

    /// <summary>When each colonist last had a reason to be pulling the AME controller.</summary>
    private readonly Dictionary<EntityUid, TimeSpan> _lastHaul = new();

    /// <summary>When each AME was last checked on by an engineer.</summary>
    private readonly Dictionary<EntityUid, TimeSpan> _lastAmeCheck = new();

    /// <summary>How often an engineer goes to look at a running AME.</summary>
    private static readonly TimeSpan AmeCheckEvery = TimeSpan.FromMinutes(4);

    /// <summary>On top of the duty's own time, how long walking there may take before they give up.</summary>
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(45);

    /// <summary>The layout chosen for each AME's shielding.</summary>
    private readonly Dictionary<EntityUid, AmeLayout?> _ameLayouts = new();

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<Content.Shared.GameTicking.RoundRestartCleanupEvent>(_ =>
        {
            _claims.Clear();
            _ameLayouts.Clear();
            _active.Clear();
            _avoid.Clear();
            _lastAmeCheck.Clear();
        });
    }

    // ------------------------------------------------------------------ keeping track

    /// <summary>Called when the colonist actually sets off to do a duty (not just while planning).</summary>
    public void BeginDuty(EntityUid who, Duty duty)
    {
        // Starting the same thing over again (the walk there failed) keeps the original start time, so the
        // watchdog still notices when they are going round in circles.
        var started = _timing.CurTime;
        if (_active.TryGetValue(who, out var old) && KeyFor(old.Duty) == KeyFor(duty))
            started = old.Started;
        else
            Log.Info($"{ToPrettyString(who)} starts {duty.Kind}");

        _active[who] = (duty, started);
    }

    /// <summary>They can't get there from here: free it up and try something else for a while.</summary>
    public void Unreachable(EntityUid who, Duty duty)
    {
        ReleaseFor(duty);
        Avoid(who, duty);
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

        // Someone hauling the AME controller who got distracted (hungry, tired) lets go of it, rather than
        // dragging it off to the kitchen.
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

        var layout = AmeLayoutFor(controller.Value);
        if (layout == null)
            return null;

        var ctlXform = Transform(controller.Value);
        var grid = ctlXform.GridUid!.Value;

        // 0. The controller comes loose on most maps: wheel it onto the power cable next to where the block goes,
        // and bolt it down.
        if (layout.ControllerTile is { } ctlTarget && !ControllerInPlace(controller.Value, ctlXform, grid, ctlTarget))
        {
            var gridComp = Comp<MapGridComponent>(grid);
            if (_pulling.GetPulling(who) == controller.Value)
            {
                Claim("ame", who, 90);
                return new Duty
                {
                    Kind = DutyKind.HaulAmeController,
                    Target = controller.Value,
                    Tile = ctlTarget,
                    Spot = _map.GridTileToLocal(grid, gridComp, ctlTarget),
                    Range = 1.3f,
                    Duration = 3f,
                };
            }

            if (!IsClaimedByOther("ame", who) && !_pulling.IsPulled(controller.Value))
            {
                Claim("ame", who, 90);
                return new Duty
                {
                    Kind = DutyKind.GrabAmeController,
                    Target = controller.Value,
                    Tile = ctlTarget,
                    Spot = ctlXform.Coordinates,
                    Range = 1.3f,
                    Duration = 2f,
                };
            }
        }

        // The block first; the link to the controller only once the block is done, because the link runs past the
        // crates and would cut them off while parts are still being taken out.
        var missing = layout.Square.Where(t => !HasShield(grid, t)).ToList();
        if (missing.Count == 0)
            missing = layout.Link.Where(t => !HasShield(grid, t)).ToList();
        var held = _hands.EnumerateHeld(who).ToList();
        var heldPart = held.FirstOrDefault(h => ProtoOf(h) == AmePartProto);
        var heldJar = held.FirstOrDefault(h => ProtoOf(h) == AmeJarProto && JarFuel(h) > 0);

        // 1. Build the shielding, one part at a time.
        if (missing.Count > 0)
        {
            if (heldPart.IsValid())
                return PlacePartDuty(who, grid, layout, missing);

            var part = NearestLoose(station, who, e => ProtoOf(e) == AmePartProto && !IsClaimedByOther($"item{e}", who));
            if (part != null)
            {
                Claim($"item{part}", who, 60);
                return new Duty { Kind = DutyKind.FetchAmePart, Target = part.Value, Spot = Transform(part.Value).Coordinates, Range = ReachRange, Duration = 1.5f };
            }

            var crate = NearestCrateWith(station, who, AmePartProto);
            if (crate != null && !IsClaimedByOther($"crate{crate}", who))
            {
                Claim($"crate{crate}", who, 60);
                return new Duty { Kind = DutyKind.OpenAmeCrate, Target = crate.Value, Spot = Transform(crate.Value).Coordinates, Duration = 3f };
            }

            return null;
        }

        if (layout.ControllerTile is { } mustBe && !ControllerInPlace(controller.Value, ctlXform, grid, mustBe))
            return null;

        var ctlSpot = Transform(controller.Value).Coordinates;
        const float ctlRange = ReachRange; // the shielding may be in the way, so they reach over it
        if (IsClaimedByOther("ame", who))
            return null;

        // 2. Swap out an empty jar.
        if (ame.FuelSlot.Item is { } loaded && JarFuel(loaded) <= 0)
        {
            Claim("ame", who, 60);
            return new Duty { Kind = DutyKind.EjectEmptyJar, Target = controller.Value, Spot = ctlSpot, Range = ctlRange, Duration = 2f };
        }

        // 3. Load fuel.
        if (ame.FuelSlot.Item == null)
        {
            if (heldJar.IsValid())
            {
                Claim("ame", who, 60);
                return new Duty { Kind = DutyKind.FuelAme, Target = controller.Value, Spot = ctlSpot, Range = ctlRange, Duration = 3f };
            }

            var jar = NearestLoose(station, who, e => ProtoOf(e) == AmeJarProto && JarFuel(e) > 0 && !IsClaimedByOther($"item{e}", who));
            if (jar != null)
            {
                Claim($"item{jar}", who, 60);
                return new Duty { Kind = DutyKind.FetchAmeFuel, Target = jar.Value, Spot = Transform(jar.Value).Coordinates, Range = ReachRange, Duration = 1.5f };
            }

            return null;
        }

        // 4. Fuelled but off: start it at a safe injection rate.
        if (!ame.Injecting)
        {
            Claim("ame", who, 60);
            return new Duty { Kind = DutyKind.StartAme, Target = controller.Value, Spot = ctlSpot, Range = ctlRange, Duration = 3f };
        }

        // 5. Running: look in on it every few minutes.
        if (!_lastAmeCheck.TryGetValue(controller.Value, out var last) || _timing.CurTime - last > AmeCheckEvery)
        {
            Claim("ame", who, 60);
            _lastAmeCheck[controller.Value] = _timing.CurTime;
            return new Duty { Kind = DutyKind.CheckAme, Target = controller.Value, Spot = ctlSpot, Range = ctlRange, Duration = 4f };
        }

        return null;
    }

    private Duty? PlacePartDuty(EntityUid who, EntityUid grid, AmeLayout layout, List<Vector2i> missing)
    {
        var gridComp = Comp<MapGridComponent>(grid);
        var center = layout.Square[4];

        // Centre first, then the rest of the block, then the link from the block towards the controller.
        var order = missing.OrderBy(t => t == center ? -1 : layout.Link.IndexOf(t));
        foreach (var tile in order)
        {
            if (IsClaimedByOther($"tile{grid}{tile}", who))
                continue;

            var stand = StandingSpot(who, grid, gridComp, tile, layout);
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
                Range = 0.3f,
                Duration = 5f,
            };
        }

        return null;
    }

    /// <summary>
    /// Where to stand while building a piece: two tiles away (so their own body is clear of it), never on any
    /// part of the layout, and never in a dead end.
    /// </summary>
    private Vector2i? StandingSpot(EntityUid who, EntityUid grid, MapGridComponent gridComp, Vector2i tile, AmeLayout layout)
    {
        var options = new List<Vector2i>();
        for (var dx = -2; dx <= 2; dx++)
        for (var dy = -2; dy <= 2; dy++)
        {
            var d2 = dx * dx + dy * dy;
            var n = tile + new Vector2i(dx, dy);
            if (d2 < 4 || d2 > 5 || layout.Contains(n))
                continue;

            if (!IsFloor(grid, gridComp, n) || IsBlocked(grid, gridComp, n) || IsDoor(grid, gridComp, n) ||
                IsClaimedByOther($"stand{grid}{n}", who))
            {
                continue;
            }

            if (!HasExit(grid, gridComp, n, layout))
                continue;

            options.Add(n);
        }

        return options.Count == 0 ? null : options.OrderBy(n => (n - tile).LengthSquared).First();
    }

    private bool HasExit(EntityUid grid, MapGridComponent gridComp, Vector2i tile, AmeLayout layout)
    {
        Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };
        return dirs.Any(d =>
        {
            var n = tile + d;
            return !layout.Contains(n) && IsFloor(grid, gridComp, n) && !IsBlocked(grid, gridComp, n);
        });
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
                ColonyAiLog.Action(EntityManager, who, $"{name} fires up the antimatter engine");
                Log.Info($"AME started: {AmeStatus(duty.Target, ame)}");

                // Come back and check it's actually working in a minute.
                _lastAmeCheck[duty.Target] = _timing.CurTime - AmeCheckEvery + TimeSpan.FromSeconds(60);
                return true;
            }

            case DutyKind.GrabAmeController:
            {
                Release("ame");
                if (!Exists(duty.Target))
                    return false;

                var xform = Transform(duty.Target);
                if (xform.Anchored)
                    _transform.Unanchor(duty.Target, xform);

                if (!_pulling.TryStartPull(who, duty.Target))
                {
                    Log.Info($"{ToPrettyString(who)} could not start pulling {ToPrettyString(duty.Target)}");
                    return false;
                }

                _lastHaul[who] = _timing.CurTime;
                ColonyAiLog.Action(EntityManager, who, $"{name} starts wheeling the antimatter engine's controller into place");
                return true;
            }

            case DutyKind.HaulAmeController:
            {
                Release("ame");
                if (!Exists(duty.Target) || !TryComp(duty.Target, out PullableComponent? pullable) ||
                    Transform(duty.Target).GridUid is not { } g || !TryComp(g, out MapGridComponent? gc))
                {
                    return false;
                }

                var spot = _map.GridTileToLocal(g, gc, duty.Tile);
                if (MobInTheWay(spot, out var blocker))
                {
                    Log.Info($"{ToPrettyString(who)} could not bolt the AME controller down: {ToPrettyString(blocker)} is in the way");
                    return false;
                }

                _pulling.TryStopPull(duty.Target, pullable, who);
                if (!_transform.AnchorEntity((duty.Target, null, null), spot))
                {
                    Log.Info($"{ToPrettyString(who)} could not anchor the AME controller at {duty.Tile}");
                    return false;
                }

                ColonyAiLog.Action(EntityManager, who, $"{name} bolts the antimatter engine's controller to the floor, right on the power cable");
                return true;
            }

            case DutyKind.CheckAme:
            {
                Release("ame");
                if (!TryComp(duty.Target, out AmeControllerComponent? ame))
                    return false;

                var status = AmeStatus(duty.Target, ame);
                Log.Info($"{ToPrettyString(who)} checked the AME: {status}");
                var (cores, supply, fuel) = AmeReading(duty.Target, ame);
                ColonyAiLog.Action(EntityManager, who, cores > 0 && supply > 0
                    ? $"{name} checks the antimatter engine: {cores} core{(cores == 1 ? "" : "s")}, making {supply / 1000f:0} kW, fuel {fuel}"
                    : $"{name} checks the antimatter engine and frowns. It isn't making any power");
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
        if (MobInTheWay(coords, out var inTheWay))
        {
            Log.Info($"{ToPrettyString(who)} could not build at {duty.Tile}: {ToPrettyString(inTheWay)} is in the way");
            return false;
        }

        Del(part);
        Spawn(AmeShielding, coords);

        var layout = _ameLayouts.Values.FirstOrDefault(l => l != null && l.Contains(duty.Tile));
        var total = layout?.All.Count() ?? 9;
        var built = layout?.All.Count(t => HasShield(duty.Target, t)) ?? 0;
        ColonyAiLog.Action(EntityManager, who, built >= total
            ? $"{name} fits the last piece. The antimatter engine is fully assembled"
            : $"{name} assembles a piece of the antimatter engine ({built}/{total})");
        return true;
    }

    /// <summary>Is anyone even partly standing on this tile?</summary>
    private bool MobInTheWay(EntityCoordinates tileCentre, out EntityUid who)
    {
        who = default;
        var mobs = new HashSet<Entity<MobStateComponent>>();
        _lookup.GetEntitiesInRange(tileCentre, 1.3f, mobs);
        var centre = _transform.ToMapCoordinates(tileCentre).Position;
        foreach (var mob in mobs)
        {
            var off = _transform.GetWorldPosition(mob.Owner) - centre;
            if (Math.Abs(off.X) < 0.85f && Math.Abs(off.Y) < 0.85f)
            {
                who = mob.Owner;
                return true;
            }
        }

        return false;
    }

    private bool ControllerInPlace(EntityUid controller, TransformComponent xform, EntityUid grid, Vector2i tile)
    {
        return xform.Anchored && xform.GridUid == grid &&
               _map.TileIndicesFor(grid, Comp<MapGridComponent>(grid), xform.Coordinates) == tile;
    }

    private bool HasHvCable(EntityUid grid, MapGridComponent gridComp, Vector2i tile)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(grid, gridComp, tile);
        while (anchored.MoveNext(out var ent))
        {
            if (ProtoOf(ent.Value) == "CableHV")
                return true;
        }

        return false;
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

    /// <summary>Cores, power output (W) and fuel left, as the controller sees them.</summary>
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
        var groupInfo = "no AME node group";
        if (TryComp(controller, out NodeContainerComponent? nodes) && nodes.Nodes.TryGetValue("ame", out var node) &&
            node.NodeGroup is AmeNodeGroup group)
        {
            groupInfo = $"group of {group.Nodes.Count} parts, master {(group.MasterController == controller ? "this controller" : ToPrettyString(group.MasterController))}";
        }

        var shields = EntityQuery<AmeShieldComponent>().Count();
        var coreShields = EntityQuery<AmeShieldComponent>().Count(s => s.IsCore);
        return $"injecting {ame.Injecting} at {ame.InjectionAmount}, cores {cores}, supply {supply:0} W, fuel {fuel}, " +
               $"{groupInfo}, shielding pieces in the world {shields} (cores {coreShields})";
    }

    // ------------------------------------------------------------------ AME layout

    /// <summary>
    /// Plans the shielding: a 3x3 block somewhere in the controller's room, plus a line of extra pieces back to the
    /// controller. Rules: the room's doors stay clear, everything left over stays one connected walkable area, and
    /// there must be enough parts. Prefers a block near the middle of the room, then a short link.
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

        var parts = CountParts(xform.GridUid.Value);
        var centroid = new Vector2(room.Average(t => (float) t.X), room.Average(t => (float) t.Y));

        AmeLayout? best = null;
        var bestScore = float.MaxValue;

        // Preferred: the controller sits on the station's high-voltage cable (where its power goes out), with the
        // block right against it. Either where it already is, if it's bolted down on the cable, or a cable tile in
        // the room that it gets wheeled to.
        var controllerSpots = room.Where(t => !doorFront.Contains(t) && HasHvCable(grid, gridComp, t)).ToList();
        if (xform.Anchored && HasHvCable(grid, gridComp, ctl))
            controllerSpots.Add(ctl);

        var here = new Vector2(ctl.X, ctl.Y);
        foreach (var spot in controllerSpots)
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

                    if (square.Contains(spot) || !square.All(t => room.Contains(t) && !doorFront.Contains(t)) || parts < 9)
                        continue;

                    var layout = new AmeLayout { Square = square, ControllerTile = spot };
                    if (!LeavesRoomConnected(room, doorFront, layout))
                        continue;

                    var middle = new Vector2(square[4].X, square[4].Y);
                    var score = (middle - centroid).Length() * 2f + (new Vector2(spot.X, spot.Y) - here).Length() * 0.3f;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        best = layout;
                    }
                }
            }
        }

        if (best != null)
        {
            _ameLayouts[controller] = best;
            Log.Info($"AME plan: controller bolted at {best.ControllerTile} on the power cable, block centred on {best.Square[4]}, next to {ToPrettyString(controller)}");
            return best;
        }

        // Fallback (no cable tile in the room): leave the controller where it is and link the block to it.
        foreach (var origin in room)
        {
            var square = new List<Vector2i>();
            for (var y = 0; y < 3; y++)
            for (var x = 0; x < 3; x++)
                square.Add(origin + new Vector2i(x, y));

            if (!square.All(t => room.Contains(t) && !doorFront.Contains(t)))
                continue;

            var link = LinkPath(ctl, square, room, doorFront);
            if (link == null || 9 + link.Count > parts)
                continue;

            var layout = new AmeLayout { Square = square, Link = link };
            if (!LeavesRoomConnected(room, doorFront, layout))
                continue;

            var middle = new Vector2(square[4].X, square[4].Y);
            var score = link.Count + (middle - centroid).Length() * 2f;
            if (score < bestScore)
            {
                bestScore = score;
                best = layout;
            }
        }

        _ameLayouts[controller] = best;
        if (best == null)
            Log.Warning($"No room to build AME shielding near {ToPrettyString(controller)} ({room.Count} tiles, {parts} parts)");
        else
            Log.Info($"AME shielding: block centred on {best.Square[4]}, {best.Link.Count} linking pieces, next to {ToPrettyString(controller)}");

        return best;
    }

    /// <summary>Shortest line of free tiles from beside the controller to beside the block.</summary>
    private static List<Vector2i>? LinkPath(Vector2i ctl, List<Vector2i> square, HashSet<Vector2i> room, HashSet<Vector2i> doorFront)
    {
        Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };

        // Already touching: no link needed.
        if (dirs.Any(d => square.Contains(ctl + d)))
            return new List<Vector2i>();

        var prev = new Dictionary<Vector2i, Vector2i>();
        var queue = new Queue<Vector2i>();
        foreach (var d in dirs)
        {
            var t = ctl + d;
            if (room.Contains(t) && !square.Contains(t) && !doorFront.Contains(t))
            {
                prev[t] = t;
                queue.Enqueue(t);
            }
        }

        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            if (dirs.Any(d => square.Contains(t + d)))
            {
                // Walk back, then order it from the block's side to the controller's side.
                var path = new List<Vector2i> { t };
                while (prev[t] != t)
                {
                    t = prev[t];
                    path.Add(t);
                }

                return path;
            }

            foreach (var d in dirs)
            {
                var n = t + d;
                if (!room.Contains(n) || square.Contains(n) || doorFront.Contains(n) || prev.ContainsKey(n))
                    continue;

                prev[n] = t;
                queue.Enqueue(n);
            }
        }

        return null;
    }

    /// <summary>After building, can you still walk between every remaining part of the room, including its doors?</summary>
    private static bool LeavesRoomConnected(HashSet<Vector2i> room, HashSet<Vector2i> doorFront, AmeLayout layout)
    {
        Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };
        var left = room.Where(t => !layout.Contains(t)).ToHashSet();
        if (left.Count == 0)
            return false;

        var start = doorFront.FirstOrDefault(left.Contains);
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

    private bool Walkable(EntityUid grid, MapGridComponent gridComp, Vector2i tile)
    {
        return IsFloor(grid, gridComp, tile) && !IsBlocked(grid, gridComp, tile) && !IsDoor(grid, gridComp, tile);
    }

    private bool IsDoor(EntityUid grid, MapGridComponent gridComp, Vector2i tile)
    {
        var anchored = _map.GetAnchoredEntitiesEnumerator(grid, gridComp, tile);
        while (anchored.MoveNext(out var ent))
        {
            if (HasComp<DoorComponent>(ent))
                return true;
        }

        return false;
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
