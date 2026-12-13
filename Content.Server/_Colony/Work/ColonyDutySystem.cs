using System.Linq;
using Content.Server.Ame.EntitySystems;
using Content.Server.NPC.HTN;
using Content.Server.Solar.Components;
using Content.Server.Solar.EntitySystems;
using Content.Server.Storage.EntitySystems;
using Content.Server._Colony.Ai;
using Content.Shared.Construction.EntitySystems;
using Content.Shared.Containers.ItemSlots;
using Content.Shared.Doors.Components;
using Content.Shared.Hands.Components;
using Content.Shared.Hands.EntitySystems;
using Content.Shared.Interaction;
using Content.Shared.Inventory;
using Content.Shared.Item.ItemToggle;
using Content.Shared.Lock;
using Content.Shared.Maps;
using Content.Shared.Mobs.Components;
using Content.Shared.Movement.Pulling.Systems;
using Content.Shared.Physics;
using Content.Shared.Roles;
using Content.Shared.Station.Systems;
using Content.Shared.Storage.Components;
using Content.Shared.Tools.Components;
using Content.Shared.Tools.Systems;
using Robust.Shared.Containers;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Colony.Work;

public enum DutyKind
{
    AlignSolars,
    OpenCrate,
    FetchItem,
    StowTools,
    LayFlatpack,
    ConvertFlatpack,
    WeldShield,
    FuelAme,
    EjectEmptyJar,
    StartAme,
    AdjustAme,
    CheckAme,
    UnboltAmeController,
    InspectAme,
    ReadPowerMonitor,
    GrabAmeController,
    HaulAmeController,
    ResetApc,
    LayCable,
    SuitUp,
    SuitDown,
    UnboltMachine,
    GrabMachine,
    HaulMachine,
    SwitchGeneratorOutput,
    FuelGenerator,
    StartGenerator,
    StopGenerator,
}

/// <summary>How a duty is going, once the colonist has arrived and started on it.</summary>
public enum DutyProgress
{
    Done,
    Working,
    Failed,
}

/// <summary>One concrete job task: where to go, how long it takes, and what to do there.</summary>
public sealed class Duty
{
    public DutyKind Kind;
    public EntityUid Target;
    public EntityCoordinates Spot;

    /// <summary>Time spent lining up / thinking before acting, in seconds.</summary>
    public float Duration;

    /// <summary>A tile the duty is about (where a part goes, where the controller goes).</summary>
    public Vector2i Tile;

    /// <summary>The tile they stand on while doing it.</summary>
    public Vector2i StandTile;

    /// <summary>How close to Spot they need to get. Small for "stand exactly here", larger for "reach this".</summary>
    public float Range = 1.5f;

    /// <summary>What this duty reserves, so nobody else does the same thing.</summary>
    public string Key = string.Empty;

    /// <summary>What they noticed that made them do this, said in the Colony Log when they set off.</summary>
    public string? Note;

    /// <summary>For duties with several stages (line it up, then wrench it).</summary>
    public int Step;

    /// <summary>The item being worked on (the flatpack being unpacked).</summary>
    public EntityUid Item;
}

/// <summary>
/// Real job work for colonists. Engineers keep the station powered: they align the solar panels and set up the
/// antimatter engine (AME) the way a player would, with their own tools and the game's own interactions, and
/// they diagnose what's wrong from what they can see (see ColonyDutySystem.Ame.cs).
/// </summary>
public sealed partial class ColonyDutySystem : EntitySystem
{
    [Dependency] private AmeControllerSystem _ame = default!;
    [Dependency] private AnchorableSystem _anchorable = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private EntityStorageSystem _crates = default!;
    [Dependency] private HTNSystem _htn = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private InventorySystem _inventory = default!;
    [Dependency] private ItemSlotsSystem _slots = default!;
    [Dependency] private ItemToggleSystem _toggle = default!;
    [Dependency] private LockSystem _lock = default!;
    [Dependency] private PowerSolarSystem _solar = default!;
    [Dependency] private PullingSystem _pulling = default!;
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private SharedHandsSystem _hands = default!;
    [Dependency] private SharedInteractionSystem _interaction = default!;
    [Dependency] private SharedMapSystem _map = default!;
    [Dependency] private SharedToolSystem _tool = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private StationSystem _station = default!;
    [Dependency] private StorageSystem _bags = default!;
    [Dependency] private TurfSystem _turf = default!;

    private static readonly HashSet<ProtoId<JobPrototype>> EngineeringJobs = new()
    {
        "StationEngineer", "ChiefEngineer", "TechnicalAssistant",
    };

    /// <summary>
    /// How far they can reach to grab something. A bit more than arm's length, so parts left on the crates are
    /// still reachable once the shielding is built in front of them.
    /// </summary>
    private const float ReachRange = 2.3f;

    /// <summary>Who is busy with what, so two engineers don't do the same thing.</summary>
    private readonly Dictionary<string, (EntityUid Who, TimeSpan Until)> _claims = new();

    /// <summary>Duties being carried out right now, to give up on ones that take far too long.</summary>
    private readonly Dictionary<EntityUid, (Duty Duty, TimeSpan Started)> _active = new();

    /// <summary>Things a colonist recently gave up on, so they try something else for a bit.</summary>
    private readonly Dictionary<(EntityUid, string), TimeSpan> _avoid = new();

    /// <summary>What each colonist last said they noticed, so the log doesn't repeat itself.</summary>
    private readonly Dictionary<(EntityUid, string), TimeSpan> _thoughts = new();

    private float _nextWatchdog;

    /// <summary>On top of the duty's own time, how long walking there may take before they give up.</summary>
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(60);

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<Content.Shared.GameTicking.RoundRestartCleanupEvent>(_ =>
        {
            _claims.Clear();
            _active.Clear();
            _avoid.Clear();
            _thoughts.Clear();
            ResetAme();
            ResetLead();
            ResetComms();
            ResetApcs();
            ResetSolar();
            ResetGenerators();
        });
    }

    // ------------------------------------------------------------------ keeping track

    /// <summary>Called when the colonist actually sets off to do a duty (not just while planning).</summary>
    public void BeginDuty(EntityUid who, Duty duty)
    {
        // Starting the same thing over again (the walk there failed) keeps the original start time, so the
        // watchdog still notices when they are going round in circles.
        var started = _timing.CurTime;
        if (_active.TryGetValue(who, out var old) && old.Duty.Key == duty.Key && old.Duty.Kind == duty.Kind)
        {
            started = old.Started;
        }
        else
        {
            Log.Info($"{ToPrettyString(who)} starts {duty.Kind}");
            if (duty.Note != null)
                Think(who, duty.Kind + duty.Key, duty.Note);
            AnnounceStart(who, duty);
        }

        _active[who] = (duty, started);
    }

    /// <summary>They can't get there from here: free it up and try something else for a while.</summary>
    public void Unreachable(EntityUid who, Duty duty)
    {
        if (duty.Kind == DutyKind.HaulMachine)
            _badHaulTiles.Add(duty.Tile);
        ReleaseFor(duty);
        Avoid(who, duty);
        NoteOutcome(who, duty, false); // counts as a failure, so the lead notices if it keeps happening
    }

    public void EndDuty(EntityUid who, Duty duty, bool ok)
    {
        _active.Remove(who);
        ReleaseFor(duty);
        if (!ok)
            Avoid(who, duty);
        if (!ok && duty.Kind == DutyKind.HaulMachine)
            _badHaulTiles.Add(duty.Tile);

        NoteOutcome(who, duty, ok);
        AnnounceEnd(who, duty, ok);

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
        FlushRadio(now);
        WatchAme(now);
        Supervise(now);

        foreach (var (who, (duty, started)) in _active.ToList())
        {
            // The lead may have to walk the length of the station to get there: give them longer.
            var limit = duty.Kind == DutyKind.InspectAme ? TimeSpan.FromSeconds(180) : GiveUpAfter;
            if (now - started < limit + TimeSpan.FromSeconds(duty.Duration))
                continue;

            _active.Remove(who);
            ReleaseFor(duty);
            Avoid(who, duty);

            if (TryComp(who, out HTNComponent? htn) && htn.Plan != null)
            {
                _htn.ShutdownTask(htn.Plan.CurrentOperator, htn.Blackboard, HTNOperatorStatus.Failed);
                _htn.ShutdownPlan(htn);
            }

            NoteOutcome(who, duty, false);
            AnnounceEnd(who, duty, false);
            Log.Info($"{ToPrettyString(who)} gave up on {duty.Kind} after {(int) (now - started).TotalSeconds}s");
        }
    }

    private void ReleaseFor(Duty duty)
    {
        Release(duty.Key);
        if (duty.Kind is DutyKind.ConvertFlatpack or DutyKind.WeldShield or DutyKind.HaulAmeController)
            Release($"stand{duty.StandTile}");
    }

    private void Avoid(EntityUid who, Duty duty) => _avoid[(who, duty.Key)] = _timing.CurTime + TimeSpan.FromSeconds(30);

    private bool Avoiding(EntityUid who, string key) => _avoid.TryGetValue((who, key), out var until) && until > _timing.CurTime;

    /// <summary>
    /// Says what a colonist noticed or figured out, in the Colony Log. The same thought isn't repeated for a few
    /// minutes.
    /// </summary>
    private void Think(EntityUid who, string key, string text)
    {
        var now = _timing.CurTime;
        if (_thoughts.TryGetValue((who, key), out var last) && now - last < TimeSpan.FromMinutes(3))
            return;

        _thoughts[(who, key)] = now;
        ColonyAiLog.Action(EntityManager, who, text);
        Log.Info($"{ToPrettyString(who)} thinks: {text}");
    }

    // ------------------------------------------------------------------ finding work

    public Duty? FindDuty(EntityUid who)
    {
        if (!TryComp(who, out ColonyWorkComponent? work) || work.Job is not { } job || !EngineeringJobs.Contains(job) ||
            HasComp<Content.Server._Colony.Mood.ColonyBreakdownComponent>(who))
            return null;

        var station = _station.GetOwningStation(work.Posts.FirstOrDefault());
        if (station == null)
            return null;

        return InspectionDuty(who, station.Value) ?? ApcDuty(who, station.Value) ?? SolarDuty(who, station.Value) ??
               AmeDuty(who, station.Value) ?? GeneratorDuty(who, station.Value) ?? SolarWiringDuty(who, station.Value) ??
               SuitDownDuty(who, station.Value) ??
               StowDuty(who);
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
        return new Duty
        {
            Kind = DutyKind.AlignSolars,
            Target = best.Value,
            Spot = Transform(best.Value).Coordinates,
            Duration = 6f,
            Key = "solars",
            Note = $"{Name(who)} checks the solar panels: they aren't following the sun",
        };
    }

    private bool SolarsTracking()
    {
        var velocityOff = Math.Abs((_solar.TargetPanelVelocity - _solar.SunAngularVelocity).Degrees) > 0.0001;
        var angleOff = Math.Abs(Angle.ShortestDistance(_solar.TargetPanelRotation, _solar.TowardsSun).Degrees) > 5;
        return !velocityOff && !angleOff;
    }

    /// <summary>Nothing left to do with the tools in their hands: put them back on the belt.</summary>
    private Duty? StowDuty(EntityUid who)
    {
        if (!_hands.EnumerateHeld(who).Any(h => HasComp<ToolComponent>(h)))
            return null;

        return new Duty
        {
            Kind = DutyKind.StowTools,
            Target = who,
            Spot = Transform(who).Coordinates,
            Range = 50f,
            Duration = 1f,
            Key = $"stow{who}",
        };
    }

    // ------------------------------------------------------------------ doing work

    /// <summary>
    /// Starts a duty once the colonist has arrived and lined up. Quick things are done straight away (Done);
    /// things that take time in the game itself, like using a tool, report Working until Poll says otherwise.
    /// </summary>
    public DutyProgress Start(EntityUid who, Duty duty)
    {
        var name = ColonyAiLog.NameOf(EntityManager, who);
        switch (duty.Kind)
        {
            case DutyKind.ResetApc:
                return ResetApc(who, duty);

            case DutyKind.LayCable:
                return LayCable(who, duty);

            case DutyKind.SuitUp:
                return SuitUp(who, duty);

            case DutyKind.SuitDown:
                return SuitDown(who, duty);

            case DutyKind.UnboltMachine or DutyKind.GrabMachine or DutyKind.HaulMachine or DutyKind.SwitchGeneratorOutput
                or DutyKind.FuelGenerator or DutyKind.StartGenerator or DutyKind.StopGenerator:
                return StartGeneratorDuty(who, duty);

            case DutyKind.AlignSolars:
                // Same as setting the console to track the sun.
                _solar.TargetPanelRotation = _solar.TowardsSun;
                _solar.TargetPanelVelocity = _solar.SunAngularVelocity;
                ColonyAiLog.Action(EntityManager, who, $"{name} sets the solar panels to track the sun");
                return DutyProgress.Done;

            case DutyKind.OpenCrate:
                if (!Exists(duty.Target))
                    return DutyProgress.Failed;

                if (TryComp(duty.Target, out LockComponent? lockComp) && lockComp.Locked)
                    _lock.TryUnlock(duty.Target, who, lockComp, skipDoAfter: true);

                if (!_crates.TryOpenStorage(who, duty.Target))
                {
                    Think(who, $"locked{duty.Target}", $"{name} can't get the {ColonyAiLog.NameOf(EntityManager, duty.Target)} open");
                    return DutyProgress.Failed;
                }

                ColonyAiLog.Action(EntityManager, who, $"{name} opens the {ColonyAiLog.NameOf(EntityManager, duty.Target)}");
                return DutyProgress.Done;

            case DutyKind.FetchItem:
                if (!Exists(duty.Target) || _container.IsEntityInContainer(duty.Target))
                {
                    Log.Info($"{ToPrettyString(who)} found {duty.Target} already taken");
                    return DutyProgress.Failed;
                }

                if (!PickUp(who, duty.Target))
                {
                    Log.Info($"{ToPrettyString(who)} could not pick up {ToPrettyString(duty.Target)}");
                    return DutyProgress.Failed;
                }

                ColonyAiLog.Action(EntityManager, who, $"{name} picks up the {ColonyAiLog.NameOf(EntityManager, duty.Target)}");
                return DutyProgress.Done;

            case DutyKind.StowTools:
                StowTools(who);
                return DutyProgress.Done;

            case DutyKind.InspectAme:
                Inspect(who, duty.Target);
                return DutyProgress.Done;

            case DutyKind.ReadPowerMonitor:
                ReadMonitor(who);
                return DutyProgress.Done;
        }

        return StartAmeDuty(who, duty, name);
    }

    /// <summary>Checks on a duty that's in progress.</summary>
    public DutyProgress Poll(EntityUid who, Duty duty)
    {
        if (duty.Kind is DutyKind.UnboltMachine or DutyKind.HaulMachine or DutyKind.StartGenerator)
            return PollGeneratorDuty(who, duty);

        return PollAmeDuty(who, duty, ColonyAiLog.NameOf(EntityManager, who));
    }

    // ------------------------------------------------------------------ hands and tools

    private bool PickUp(EntityUid who, EntityUid item)
    {
        if (_hands.TryPickupAnyHand(who, item, checkActionBlocker: false))
            return true;

        // Hands full: put down anything that isn't a tool, and try again.
        foreach (var held in _hands.EnumerateHeld(who).ToList())
        {
            if (!HasComp<ToolComponent>(held))
                _hands.TryDrop(who, held);
        }

        return _hands.TryPickupAnyHand(who, item, checkActionBlocker: false);
    }

    /// <summary>Finds a tool with this quality on them: in hand, on the belt, in pockets or bags.</summary>
    private EntityUid? FindTool(EntityUid who, string quality)
    {
        foreach (var held in _hands.EnumerateHeld(who))
        {
            if (_tool.HasQuality(held, quality))
                return held;
        }

        return SearchCarried(who, quality, 3);
    }

    private EntityUid? SearchCarried(EntityUid owner, string quality, int depth)
    {
        if (depth <= 0 || !TryComp(owner, out ContainerManagerComponent? containers))
            return null;

        foreach (var container in containers.Containers.Values)
        {
            foreach (var ent in container.ContainedEntities)
            {
                if (_tool.HasQuality(ent, quality))
                    return ent;

                if (SearchCarried(ent, quality, depth - 1) is { } deeper)
                    return deeper;
            }
        }

        return null;
    }

    /// <summary>Takes the tool out (of the belt, say) into their active hand, ready to use.</summary>
    private bool ReadyTool(EntityUid who, EntityUid tool)
    {
        if (!TryComp(who, out HandsComponent? hands))
            return false;

        // Already holding it: make that the active hand. (The game says "no" if it already is; that's fine.)
        if (_hands.IsHolding((who, hands), tool, out var inHand))
        {
            _hands.TrySetActiveHand((who, hands), inHand);
            return hands.ActiveHandId == inHand;
        }

        if (!_hands.ActiveHandIsEmpty((who, hands)))
        {
            if (!_hands.TryGetEmptyHand((who, hands), out var empty))
            {
                // Make room, a step at a time: other tools back on the belt; let go of anything being pulled;
                // then put down whatever is in the way.
                StowTools(who);
                if (!_hands.TryGetEmptyHand((who, hands), out empty) && _pulling.GetPulling(who) is { } pulled &&
                    TryComp(pulled, out Content.Shared.Movement.Pulling.Components.PullableComponent? pullable))
                {
                    _pulling.TryStopPull(pulled, pullable, who);
                }

                if (!_hands.TryGetEmptyHand((who, hands), out empty))
                {
                    foreach (var held in _hands.EnumerateHeld((who, hands)).ToList())
                    {
                        if (held == tool || HasComp<Content.Shared.Inventory.VirtualItem.VirtualItemComponent>(held))
                            continue;

                        if (_hands.TryDrop((who, hands), held, checkActionBlocker: false))
                            break;
                    }
                }

                if (!_hands.TryGetEmptyHand((who, hands), out empty))
                {
                    var holding = string.Join(", ", _hands.EnumerateHeld((who, hands)).Select(h => ToPrettyString(h).ToString()));
                    Log.Info($"{ToPrettyString(who)} can't free a hand for {ToPrettyString(tool)}; holding: {holding}");
                    return false;
                }
            }

            _hands.TrySetActiveHand((who, hands), empty);
        }

        if (_hands.TryPickup(who, tool, hands.ActiveHandId, checkActionBlocker: false, handsComp: hands))
            return true;

        Log.Info($"{ToPrettyString(who)} could not take {ToPrettyString(tool)} into their hand");
        return false;
    }

    /// <summary>Puts any tools in their hands back on their belt (or in their bag).</summary>
    private void StowTools(EntityUid who)
    {
        foreach (var held in _hands.EnumerateHeld(who).ToList())
        {
            if (!HasComp<ToolComponent>(held))
                continue;

            _toggle.TryDeactivate(held, who, showPopup: false);
            if (_inventory.TryGetSlotEntity(who, "belt", out var belt) && _bags.Insert(belt.Value, held, out _, user: who, playSound: false))
                continue;

            if (_inventory.TryGetSlotEntity(who, "back", out var bag))
                _bags.Insert(bag.Value, held, out _, user: who, playSound: false);
        }
    }

    // ------------------------------------------------------------------ the world

    /// <summary>Is anyone else even partly standing on this tile?</summary>
    private bool MobInTheWay(EntityCoordinates tileCentre, EntityUid except, out EntityUid who)
    {
        who = default;
        var mobs = new HashSet<Entity<MobStateComponent>>();
        _lookup.GetEntitiesInRange(tileCentre, 1.3f, mobs);
        var centre = _transform.ToMapCoordinates(tileCentre).Position;
        foreach (var mob in mobs)
        {
            if (mob.Owner == except)
                continue;

            var off = _transform.GetWorldPosition(mob.Owner) - centre;
            if (Math.Abs(off.X) < 0.75f && Math.Abs(off.Y) < 0.75f)
            {
                who = mob.Owner;
                return true;
            }
        }

        return false;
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

    private string ProtoOf(EntityUid uid) => MetaData(uid).EntityPrototype?.ID ?? string.Empty;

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
