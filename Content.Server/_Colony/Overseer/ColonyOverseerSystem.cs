using Content.Shared._Colony.Mood;
using Content.Shared._Colony.Overseer;
using Content.Shared.Buckle.Components;
using Content.Shared.Follower;
using Content.Server.Ghost;
using Content.Server.Mind;
using Content.Server.Preferences.Managers;
using Content.Shared.Ghost;
using Content.Shared.Ghost.Components;
using Content.Shared.Mind;
using Content.Shared.Mobs.Systems;
using Content.Shared.Preferences;
using Content.Shared.Station.Systems;
using Content.Shared.Buckle;
using Robust.Shared.Containers;

namespace Content.Server._Colony.Overseer;

/// <summary>
/// Overseer powers (jump to a colonist and follow them), plus a stuck detector that writes to server.log
/// when a colonist has not moved for a while, so we can find out what they are stuck on.
/// </summary>
public sealed class ColonyOverseerSystem : EntitySystem
{
    [Dependency] private FollowerSystem _follower = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private SharedTransformSystem _xform = default!;
    [Dependency] private GhostSystem _ghost = default!;
    [Dependency] private MindSystem _mind = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private StationSpawningSystem _spawning = default!;
    [Dependency] private StationSystem _station = default!;
    [Dependency] private SharedBuckleSystem _buckle = default!;
    [Dependency] private SharedContainerSystem _container = default!;
    [Dependency] private IServerPreferencesManager _prefs = default!;

    private const float CheckEvery = 5f;
    private const float StuckAfter = 25f;

    private float _timer;
    private readonly Dictionary<EntityUid, (System.Numerics.Vector2 Pos, float Since)> _seen = new();
    private readonly Dictionary<EntityUid, float> _reported = new();
    private float _clock;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeNetworkEvent<ColonyFollowRequest>(OnFollow);
        SubscribeNetworkEvent<ColonyDropInRequest>(OnDropIn);
        SubscribeNetworkEvent<ColonyPopOutRequest>(OnPopOut);
    }

    /// <summary>
    /// Ghost to body, right where the ghost is. Reuses the player's body if they popped out of one,
    /// otherwise makes them a new one from their selected character.
    /// </summary>
    private void OnDropIn(ColonyDropInRequest msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (session.AttachedEntity is not { } ghost || !HasComp<GhostComponent>(ghost))
            return;

        if (!_mind.TryGetMind(session.UserId, out var mindEnt))
            return;

        var (mindId, mind) = mindEnt.Value;
        var here = Transform(ghost).Coordinates;

        // Back into the body they left, carried over to where the ghost is.
        if (mind.OwnedEntity is { } body && body != ghost && Exists(body) && !_mobState.IsDead(body))
        {
            _buckle.TryUnbuckle(body, body, popup: false);
            if (_container.TryGetContainingContainer(body, out var holder))
                _container.Remove(body, holder);

            _xform.SetCoordinates(body, here);
            _xform.AttachToGridOrMap(body);
            _mind.UnVisit(mindId, mind);
            Log.Info($"{session.Name} dropped back into {ToPrettyString(body)}");
            return;
        }

        // A fresh body from their selected character (or a random one), dressed as a passenger.
        HumanoidCharacterProfile profile;
        try
        {
            profile = _prefs.GetPreferences(session.UserId).SelectedCharacter;
        }
        catch
        {
            profile = HumanoidCharacterProfile.RandomWithSpecies(HumanoidCharacterProfile.DefaultSpecies);
        }

        var station = _station.GetOwningStation(ghost);
        var mob = _spawning.SpawnPlayerMob(here, "Passenger", profile, station);
        var info = EnsureComp<ColonistInfoComponent>(mob);
        info.Job = "You";
        info.Department = "You";
        info.DepartmentOrder = -1;
        info.IsPlayer = true;
        Dirty(mob, info);

        _mind.TransferTo(mindId, mob, mind: mind);
        Log.Info($"{session.Name} dropped in as {ToPrettyString(mob)}");
    }

    /// <summary>Body to ghost: the body stays where it is, and they can drop back into it later.</summary>
    private void OnPopOut(ColonyPopOutRequest msg, EntitySessionEventArgs args)
    {
        var session = args.SenderSession;
        if (session.AttachedEntity is not { } body || HasComp<GhostComponent>(body))
            return;

        if (!_mind.TryGetMind(session.UserId, out var mindEnt))
            return;

        _ghost.SpawnGhost((mindEnt.Value.Owner, mindEnt.Value.Comp), body, canReturn: true);
        Log.Info($"{session.Name} popped out of {ToPrettyString(body)}");
    }

    private void OnFollow(ColonyFollowRequest msg, EntitySessionEventArgs args)
    {
        if (args.SenderSession.AttachedEntity is not { } overseer || !HasComp<GhostComponent>(overseer))
            return;

        var target = GetEntity(msg.Target);
        if (!Exists(target) || !HasComp<ColonyMoodComponent>(target))
            return;

        // Moving the overseer with the keys stops the following again.
        _follower.StartFollowingEntity(overseer, target);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        _clock += frameTime;
        _timer += frameTime;
        if (_timer < CheckEvery)
            return;

        _timer = 0f;
        var query = EntityQueryEnumerator<ColonyMoodComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            var pos = _xform.GetWorldPosition(xform);
            if (!_seen.TryGetValue(uid, out var last) || (pos - last.Pos).Length() > 0.4f)
            {
                _seen[uid] = (pos, _clock);
                continue;
            }

            // Sitting in a chair eating is fine.
            if (TryComp(uid, out BuckleComponent? buckle) && buckle.Buckled)
                continue;

            if (_clock - last.Since < StuckAfter)
                continue;

            if (_reported.TryGetValue(uid, out var when) && _clock - when < 60f)
                continue;

            _reported[uid] = _clock;
            var near = new List<string>();
            foreach (var other in _lookup.GetEntitiesInRange(xform.Coordinates, 1.3f))
            {
                if (other == uid)
                    continue;

                near.Add(MetaData(other).EntityPrototype?.ID ?? Name(other));
                if (near.Count >= 8)
                    break;
            }

            Log.Info($"{ToPrettyString(uid)} has not moved for {(int) (_clock - last.Since)}s at {pos.X:0.0},{pos.Y:0.0}. Nearby: {string.Join(", ", near)}");
        }
    }
}
