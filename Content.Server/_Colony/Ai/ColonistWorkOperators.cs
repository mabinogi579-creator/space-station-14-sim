using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.NPC;
using Content.Server.NPC.HTN;
using Content.Server.NPC.HTN.PrimitiveTasks;
using Content.Server.NPC.HTN.Preconditions;
using Content.Server.NPC.Pathfinding;
using Content.Server._Colony.Traits;
using Content.Server._Colony.Work;
using Content.Shared.Nutrition.Components;
using Content.Shared.Nutrition.EntitySystems;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._Colony.Ai;

/// <summary>True when the colonist has somewhere in their department to work.</summary>
public sealed partial class HasWorkPostPrecondition : HTNPrecondition
{
    [Dependency] private IEntityManager _ent = default!;

    public override bool IsMet(NPCBlackboard blackboard)
    {
        var owner = blackboard.GetValue<EntityUid>(NPCBlackboard.Owner);
        return _ent.TryGetComponent(owner, out ColonyWorkComponent? work) && work.Posts.Count > 0;
    }
}

/// <summary>
/// Picks somewhere in the colonist's department to work next: usually a desk, console or machine near
/// their post, sometimes just a spot on the department floor. Sets "TargetCoordinates", "TargetPathfind"
/// and "WorkTarget".
/// </summary>
public sealed partial class PickWorkSpotOperator : HTNOperator
{
    [Dependency] private IEntityManager _ent = default!;
    [Dependency] private PathfindingSystem _pathfinding = default!;
    [Dependency] private IRobustRandom _random = default!;

    public override async Task<(bool Valid, Dictionary<string, object>? Effects)> Plan(NPCBlackboard blackboard,
        CancellationToken cancelToken)
    {
        var owner = blackboard.GetValue<EntityUid>(NPCBlackboard.Owner);
        if (!_ent.TryGetComponent(owner, out ColonyWorkComponent? work) ||
            !blackboard.TryGetValue<EntityCoordinates>(NPCBlackboard.OwnerCoordinates, out var coords, _ent))
        {
            return (false, null);
        }

        var stations = work.Stations
            .Where(s => _ent.EntityExists(s) && s != work.LastTarget && !ColonyAiLog.ClaimedByOther(s, owner, 60_000))
            .ToList();
        var posts = work.Posts.Where(p => _ent.EntityExists(p)).ToList();
        _random.Shuffle(stations);
        _random.Shuffle(posts);

        // Mostly desks and machines, now and then just a spot on the department floor.
        var options = _random.Prob(0.7f) ? stations.Concat(posts) : posts.Concat(stations);

        var tried = 0;
        foreach (var target in options)
        {
            if (tried++ >= 4)
                break;

            var spot = _ent.GetComponent<TransformComponent>(target).Coordinates;
            var path = await _pathfinding.GetPath(owner, coords, spot, 1.5f, cancelToken, _pathfinding.GetFlags(blackboard));
            if (path.Result != PathResult.Path)
                continue;

            if (work.Stations.Contains(target))
                ColonyAiLog.Claim(target, owner);

            return (true, new Dictionary<string, object>
            {
                { "TargetCoordinates", spot },
                { "TargetPathfind", path },
                { "WorkTarget", target },
            });
        }

        ColonyAiLog.Info($"{_ent.ToPrettyString(owner)} could not find a way to {work.Department} from here");
        return (false, null);
    }
}

/// <summary>
/// "Works" at the chosen spot for a while: for now that means standing at the desk or machine. Working tires
/// them out faster than idling. When real job behaviour exists, it plugs in here.
/// </summary>
public sealed partial class ColonistWorkOperator : HTNOperator
{
    [Dependency] private IEntityManager _ent = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IRobustRandom _random = default!;

    /// <summary>Extra energy used per second while working, on top of the normal drain.</summary>
    private const float WorkDrain = 0.03f;

    private sealed class WorkState
    {
        public float Elapsed;
        public float Duration;
        public float Pending;
        public long Last;
    }

    private static readonly Dictionary<EntityUid, WorkState> States = new();

    public override async Task<(bool Valid, Dictionary<string, object>? Effects)> Plan(NPCBlackboard blackboard,
        CancellationToken cancelToken)
    {
        return (true, null);
    }

    public override HTNOperatorStatus Update(NPCBlackboard blackboard, float frameTime)
    {
        var owner = blackboard.GetValue<EntityUid>(NPCBlackboard.Owner);
        if (!_ent.TryGetComponent(owner, out ColonyWorkComponent? work))
            return HTNOperatorStatus.Failed;

        var now = Environment.TickCount64;
        if (!States.TryGetValue(owner, out var s) || now - s.Last > 2000)
        {
            var useTime = _ent.System<ColonyTraitSystem>().WorkTimeMultiplier(owner);
            s = new WorkState { Duration = _random.NextFloat(20f, 60f) * useTime };
            States[owner] = s;
            AnnounceStart(owner, work, blackboard);
        }

        s.Last = now;
        s.Elapsed += frameTime;

        // Drain energy a little faster while on the job.
        s.Pending -= WorkDrain * frameTime;
        if (s.Pending <= -0.5f)
        {
            if (_ent.TryGetComponent(owner, out SatiationComponent? sat))
                _ent.System<SatiationSystem>().ModifyValue(new Entity<SatiationComponent>(owner, sat), ColonyRest.Rest, s.Pending);

            s.Pending = 0f;
        }

        if (s.Elapsed < s.Duration)
            return HTNOperatorStatus.Continuing;

        work.LastWorked = _timing.CurTime;
        States.Remove(owner);
        return HTNOperatorStatus.Finished;
    }

    private void AnnounceStart(EntityUid owner, ColonyWorkComponent work, NPCBlackboard blackboard)
    {
        var who = ColonyAiLog.NameOf(_ent, owner);
        blackboard.TryGetValue<EntityUid>("WorkTarget", out var target, _ent);
        var isStation = target.IsValid() && work.Stations.Contains(target);

        // Coming back after a while away (food, a break, fun): say so.
        if (work.LastWorked == TimeSpan.Zero || _timing.CurTime - work.LastWorked > TimeSpan.FromSeconds(90))
        {
            ColonyAiLog.Action(_ent, owner, work.LastWorked == TimeSpan.Zero
                ? $"{who} starts their shift in {work.Department}"
                : $"{who} heads back to work in {work.Department}");
        }
        else if (isStation && target != work.LastTarget && _random.Prob(0.3f))
        {
            ColonyAiLog.Action(_ent, owner, $"{who} busies themselves at the {ColonyAiLog.NameOf(_ent, target)}");
        }

        if (target.IsValid())
            work.LastTarget = target;
    }
}

/// <summary>
/// Picks a real job task (see ColonyDutySystem), if there is one, and plans the walk there.
/// Sets "TargetCoordinates", "TargetPathfind" and "Duty".
/// </summary>
public sealed partial class PickDutyOperator : HTNOperator
{
    [Dependency] private IEntityManager _ent = default!;
    [Dependency] private PathfindingSystem _pathfinding = default!;

    public override async Task<(bool Valid, Dictionary<string, object>? Effects)> Plan(NPCBlackboard blackboard,
        CancellationToken cancelToken)
    {
        var owner = blackboard.GetValue<EntityUid>(NPCBlackboard.Owner);
        if (!blackboard.TryGetValue<EntityCoordinates>(NPCBlackboard.OwnerCoordinates, out var coords, _ent))
            return (false, null);

        var duty = _ent.System<ColonyDutySystem>().FindDuty(owner);
        if (duty == null)
            return (false, null);

        var path = await _pathfinding.GetPath(owner, coords, duty.Spot, duty.Range, cancelToken, _pathfinding.GetFlags(blackboard));
        if (path.Result != PathResult.Path)
        {
            ColonyAiLog.Info($"{_ent.ToPrettyString(owner)} could not reach the spot for {duty.Kind}");
            _ent.System<ColonyDutySystem>().Unreachable(owner, duty);
            return (false, null);
        }

        return (true, new Dictionary<string, object>
        {
            { "TargetCoordinates", duty.Spot },
            { "TargetPathfind", path },
            { "DutyRange", duty.Range },
            { "Duty", duty },
        });
    }

    public override void Startup(NPCBlackboard blackboard)
    {
        base.Startup(blackboard);
        var owner = blackboard.GetValue<EntityUid>(NPCBlackboard.Owner);
        if (blackboard.TryGetValue<Duty>("Duty", out var duty, _ent))
            _ent.System<ColonyDutySystem>().BeginDuty(owner, duty);
    }
}

/// <summary>
/// Lines up for the duty's time, then starts it. Some duties are instant; others use the game's own timed
/// actions (a wrench, a multitool), and this waits for those to finish, up to a time limit.
/// </summary>
public sealed partial class ColonistDutyOperator : HTNOperator
{
    [Dependency] private IEntityManager _ent = default!;

    /// <summary>How long a started duty may take in the game before it counts as failed.</summary>
    private const float WorkLimit = 25f;

    private sealed class DutyState
    {
        public Duty Duty = default!;
        public float Elapsed;
        public float StartedAt = -1f;
        public float Wait = -1f;
        public bool FumbleRolled;
        public long Last;
    }

    private static readonly Dictionary<EntityUid, DutyState> States = new();

    public override async Task<(bool Valid, Dictionary<string, object>? Effects)> Plan(NPCBlackboard blackboard,
        CancellationToken cancelToken)
    {
        return (true, null);
    }

    public override HTNOperatorStatus Update(NPCBlackboard blackboard, float frameTime)
    {
        var owner = blackboard.GetValue<EntityUid>(NPCBlackboard.Owner);
        if (!blackboard.TryGetValue<Duty>("Duty", out var duty, _ent))
            return HTNOperatorStatus.Failed;

        var now = Environment.TickCount64;
        if (!States.TryGetValue(owner, out var s) || s.Duty != duty || now - s.Last > 2000)
        {
            s = new DutyState { Duty = duty };
            States[owner] = s;
        }

        s.Elapsed += frameTime;
        s.Last = now;

        var duties = _ent.System<ColonyDutySystem>();
        DutyProgress progress;
        if (s.StartedAt < 0f)
        {
            // Their traits, mood and inspiration decide how long the lining-up takes.
            if (s.Wait < 0f)
                s.Wait = duty.Duration * _ent.System<ColonyTraitSystem>().WorkTimeMultiplier(owner);

            if (s.Elapsed < s.Wait)
                return HTNOperatorStatus.Continuing;

            // Miserable people are sloppy: now and then they fumble it and go again.
            if (!s.FumbleRolled)
            {
                s.FumbleRolled = true;
                if (_ent.System<Content.Server._Colony.Mood.ColonyBreakdownSystem>().RollFumble(owner))
                {
                    s.Elapsed = 0f;
                    s.Wait = Math.Max(s.Wait, 2f);
                    return HTNOperatorStatus.Continuing;
                }
            }

            s.StartedAt = s.Elapsed;
            progress = duties.Start(owner, duty);
        }
        else if (s.Elapsed - s.StartedAt > WorkLimit)
        {
            progress = DutyProgress.Failed;
        }
        else
        {
            progress = duties.Poll(owner, duty);
        }

        if (progress == DutyProgress.Working)
            return HTNOperatorStatus.Continuing;

        States.Remove(owner);
        var ok = progress == DutyProgress.Done;
        duties.EndDuty(owner, duty, ok);
        if (_ent.TryGetComponent(owner, out ColonyWorkComponent? work))
            work.LastWorked = IoCManager.Resolve<IGameTiming>().CurTime;

        return ok ? HTNOperatorStatus.Finished : HTNOperatorStatus.Failed;
    }
}
