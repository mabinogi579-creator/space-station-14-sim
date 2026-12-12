using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.NPC;
using Content.Server.NPC.HTN;
using Content.Server.NPC.HTN.Preconditions;
using Content.Server.NPC.HTN.PrimitiveTasks;
using Content.Server.NPC.Pathfinding;
using Content.Server._Colony.Mood;
using Content.Shared._Colony.Mood;
using Content.Shared.Buckle;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Random;

namespace Content.Server._Colony.Ai;

/// <summary>True while the colonist is having a mental break.</summary>
public sealed partial class InMentalBreakPrecondition : HTNPrecondition
{
    [Dependency] private IEntityManager _ent = default!;

    public override bool IsMet(NPCBlackboard blackboard)
    {
        var owner = blackboard.GetValue<EntityUid>(NPCBlackboard.Owner);
        return _ent.HasComponent<ColonyBreakdownComponent>(owner);
    }
}

/// <summary>
/// Where to go next during a mental break: a random spot (sulking, dazed), somewhere away from everyone (hiding),
/// the nearest person not yet insulted (insulting spree), or nowhere (crying). Sets "TargetCoordinates",
/// "TargetPathfind", "BreakRange" and "BreakTarget".
/// </summary>
public sealed partial class PickMentalBreakSpotOperator : HTNOperator
{
    [Dependency] private IEntityManager _ent = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private PathfindingSystem _pathfinding = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private SharedTransformSystem _transform = default!;
    [Dependency] private SharedBuckleSystem _buckle = default!;

    public override async Task<(bool Valid, Dictionary<string, object>? Effects)> Plan(NPCBlackboard blackboard,
        CancellationToken cancelToken)
    {
        var owner = blackboard.GetValue<EntityUid>(NPCBlackboard.Owner);
        if (!_ent.TryGetComponent(owner, out ColonyBreakdownComponent? brk) ||
            !blackboard.TryGetValue<EntityCoordinates>(NPCBlackboard.OwnerCoordinates, out var coords, _ent))
        {
            return (false, null);
        }

        _buckle.TryUnbuckle(owner, owner, popup: false);
        var flags = _pathfinding.GetFlags(blackboard);

        switch (brk.Kind)
        {
            case BreakKind.Cry:
                return (true, Here(coords));

            case BreakKind.Insult:
            {
                var here = _transform.GetWorldPosition(owner);
                var people = _lookup.GetEntitiesInRange<ColonyMoodComponent>(coords, 30f)
                    .Where(p => p.Owner != owner && !brk.Insulted.Contains(p.Owner) && !_ent.HasComponent<ColonyBreakdownComponent>(p.Owner))
                    .OrderBy(p => (_transform.GetWorldPosition(p.Owner) - here).Length())
                    .Take(3);

                foreach (var person in people)
                {
                    var spot = _ent.GetComponent<TransformComponent>(person.Owner).Coordinates;
                    var path = await _pathfinding.GetPath(owner, coords, spot, 1.5f, cancelToken, flags);
                    if (path.Result != PathResult.Path)
                        continue;

                    return (true, new Dictionary<string, object>
                    {
                        { "TargetCoordinates", spot },
                        { "TargetPathfind", path },
                        { "BreakRange", 1.5f },
                        { "BreakTarget", person.Owner },
                    });
                }

                // Nobody about: stomp around instead.
                return await Wander(owner, coords, 4f, 12f, flags, cancelToken);
            }

            case BreakKind.Hide:
            {
                // Somewhere well away from other people.
                var others = _lookup.GetEntitiesInRange<ColonyMoodComponent>(coords, 40f)
                    .Where(p => p.Owner != owner)
                    .Select(p => _transform.GetWorldPosition(p.Owner))
                    .ToList();
                var origin = _transform.GetWorldPosition(owner);
                var candidates = new List<(EntityCoordinates Spot, float Score)>();
                for (var i = 0; i < 12; i++)
                {
                    var offset = _random.NextAngle().ToVec() * _random.NextFloat(6f, 20f);
                    var world = origin + offset;
                    var nearest = others.Count == 0 ? 50f : others.Min(o => (o - world).Length());
                    candidates.Add((coords.Offset(offset), nearest));
                }

                foreach (var (spot, _) in candidates.OrderByDescending(c => c.Score).Take(4))
                {
                    var path = await _pathfinding.GetPath(owner, coords, spot, 1f, cancelToken, flags);
                    if (path.Result == PathResult.Path)
                        return (true, Effects(spot, path, 1f));
                }

                return (true, Here(coords));
            }

            default:
                return await Wander(owner, coords, 3f, 10f, flags, cancelToken);
        }
    }

    private async Task<(bool, Dictionary<string, object>?)> Wander(EntityUid owner, EntityCoordinates coords, float min,
        float max, PathFlags flags, CancellationToken cancelToken)
    {
        for (var i = 0; i < 6; i++)
        {
            var spot = coords.Offset(_random.NextAngle().ToVec() * _random.NextFloat(min, max));
            var path = await _pathfinding.GetPath(owner, coords, spot, 1f, cancelToken, flags);
            if (path.Result == PathResult.Path)
                return (true, Effects(spot, path, 1f));
        }

        return (true, Here(coords));
    }

    private static Dictionary<string, object> Effects(EntityCoordinates spot, PathResultEvent path, float range) => new()
    {
        { "TargetCoordinates", spot },
        { "TargetPathfind", path },
        { "BreakRange", range },
        { "BreakTarget", EntityUid.Invalid },
    };

    private static Dictionary<string, object> Here(EntityCoordinates coords) => new()
    {
        { "TargetCoordinates", coords },
        { "BreakRange", 1000f },
        { "BreakTarget", EntityUid.Invalid },
    };
}

/// <summary>
/// Spends a little while in the break: mutters, sobs, stares, or (insulting spree) has a go at whoever they
/// walked up to. Then the next planning round picks the next spot, until the break is over.
/// </summary>
public sealed partial class ColonistMentalBreakOperator : HTNOperator
{
    [Dependency] private IEntityManager _ent = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private SharedTransformSystem _transform = default!;

    private sealed class State
    {
        public float Elapsed;
        public float Duration;
        public float NextAct;
        public long Last;
    }

    private static readonly Dictionary<EntityUid, State> States = new();

    public override async Task<(bool Valid, Dictionary<string, object>? Effects)> Plan(NPCBlackboard blackboard,
        CancellationToken cancelToken)
    {
        return (true, null);
    }

    public override HTNOperatorStatus Update(NPCBlackboard blackboard, float frameTime)
    {
        var owner = blackboard.GetValue<EntityUid>(NPCBlackboard.Owner);
        if (!_ent.TryGetComponent(owner, out ColonyBreakdownComponent? brk))
        {
            States.Remove(owner);
            return HTNOperatorStatus.Finished;
        }

        var breaks = _ent.System<ColonyBreakdownSystem>();
        var now = Environment.TickCount64;
        if (!States.TryGetValue(owner, out var s) || now - s.Last > 2000)
        {
            s = new State
            {
                Duration = brk.Kind switch
                {
                    BreakKind.Insult => 3f,
                    BreakKind.Cry or BreakKind.Hide => _random.NextFloat(30f, 50f),
                    _ => _random.NextFloat(10f, 25f),
                },
                NextAct = _random.NextFloat(2f, 8f),
            };
            States[owner] = s;

            if (brk.Kind == BreakKind.Insult &&
                blackboard.TryGetValue<EntityUid>("BreakTarget", out var victim, _ent) && victim.IsValid() && _ent.EntityExists(victim))
            {
                var dist = (_transform.GetWorldPosition(victim) - _transform.GetWorldPosition(owner)).Length();
                if (dist < 3f)
                    breaks.InsultSomeone(owner, brk, victim);
            }
        }

        s.Last = now;
        s.Elapsed += frameTime;
        if (brk.Kind != BreakKind.Insult && s.Elapsed >= s.NextAct)
        {
            breaks.Act(owner, brk);
            s.NextAct = s.Elapsed + _random.NextFloat(15f, 30f);
        }

        if (s.Elapsed < s.Duration)
            return HTNOperatorStatus.Continuing;

        States.Remove(owner);
        return HTNOperatorStatus.Finished;
    }
}
