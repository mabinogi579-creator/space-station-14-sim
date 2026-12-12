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
using Content.Server.Atmos.EntitySystems;
using Content.Server.NPC.Components;
using Content.Shared.Buckle;
using Content.Shared.CombatMode;
using Content.Shared.Mobs.Systems;
using Content.Shared.VendingMachines.Components;
using Robust.Shared.Map.Components;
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
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private AtmosphereSystem _atmos = default!;
    [Dependency] private SharedMapSystem _map = default!;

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
                        { "BreakAction", "insult" },
                    });
                }

                // Nobody about: stomp around instead.
                return await Wander(owner, coords, 4f, 12f, flags, cancelToken);
            }

            case BreakKind.Berserk:
            {
                // Whoever's nearest and still standing.
                var here = _transform.GetWorldPosition(owner);
                var people = _lookup.GetEntitiesInRange<ColonyMoodComponent>(coords, 20f)
                    .Where(p => p.Owner != owner && !_mobState.IsIncapacitated(p.Owner))
                    .OrderBy(p => (_transform.GetWorldPosition(p.Owner) - here).Length())
                    .Take(3);

                foreach (var person in people)
                {
                    var spot = _ent.GetComponent<TransformComponent>(person.Owner).Coordinates;
                    var path = await _pathfinding.GetPath(owner, coords, spot, 1f, cancelToken, flags);
                    if (path.Result != PathResult.Path)
                        continue;

                    return (true, new Dictionary<string, object>
                    {
                        { "TargetCoordinates", spot },
                        { "TargetPathfind", path },
                        { "BreakRange", 1f },
                        { "BreakTarget", person.Owner },
                        { "BreakAction", "attack" },
                    });
                }

                return await Wander(owner, coords, 4f, 12f, flags, cancelToken, safe: false);
            }

            case BreakKind.Sabotage:
            {
                // Something to wreck: an APC to switch off, the AME to overload, or a machine to smash.
                var here = _transform.GetWorldPosition(owner);
                var targets = new List<(EntityUid Uid, string Action, float Score)>();
                foreach (var apc in _lookup.GetEntitiesInRange<Content.Server.Power.Components.ApcComponent>(coords, 25f))
                {
                    if (apc.Comp.MainBreakerEnabled && !brk.Sabotaged.Contains(apc.Owner))
                        targets.Add((apc.Owner, "apc", 0f));
                }

                var ames = _ent.EntityQueryEnumerator<Content.Server.Ame.Components.AmeControllerComponent>();
                while (ames.MoveNext(out var ame, out var ameComp))
                {
                    if (!brk.Sabotaged.Contains(ame) && ameComp.FuelSlot.HasItem)
                        targets.Add((ame, "ame", -15f)); // the big one, worth the walk
                }

                foreach (var vend in _lookup.GetEntitiesInRange<VendingMachineComponent>(coords, 15f))
                {
                    if (!brk.Sabotaged.Contains(vend.Owner))
                        targets.Add((vend.Owner, "smash", 5f));
                }

                foreach (var comp in _lookup.GetEntitiesInRange<Content.Server.Construction.Components.ComputerComponent>(coords, 15f))
                {
                    if (!brk.Sabotaged.Contains(comp.Owner))
                        targets.Add((comp.Owner, "smash", 5f));
                }

                var ranked = targets
                    .Select(t => (t.Uid, t.Action, Score: t.Score + (_transform.GetWorldPosition(t.Uid) - here).Length() + _random.NextFloat(0f, 10f)))
                    .OrderBy(t => t.Score)
                    .Take(4);

                foreach (var (target, action, _) in ranked)
                {
                    var spot = _ent.GetComponent<TransformComponent>(target).Coordinates;
                    var path = await _pathfinding.GetPath(owner, coords, spot, 1.2f, cancelToken, flags);
                    if (path.Result != PathResult.Path)
                        continue;

                    return (true, new Dictionary<string, object>
                    {
                        { "TargetCoordinates", spot },
                        { "TargetPathfind", path },
                        { "BreakRange", 1.2f },
                        { "BreakTarget", target },
                        { "BreakAction", action },
                    });
                }

                return await Wander(owner, coords, 4f, 12f, flags, cancelToken, safe: false);
            }

            case BreakKind.Panic:
                // Runs blindly: far, through any door they can open, and doesn't check what's on the other side.
                return await Wander(owner, coords, 10f, 25f, flags, cancelToken, safe: false);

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
                    var spot = coords.Offset(offset);
                    if (Safe(spot))
                        candidates.Add((spot, nearest));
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
        float max, PathFlags flags, CancellationToken cancelToken, bool safe = true)
    {
        for (var i = 0; i < 8; i++)
        {
            var spot = coords.Offset(_random.NextAngle().ToVec() * _random.NextFloat(min, max));
            // Someone in their right mind (even an upset one) won't wander out into space.
            if (safe && !Safe(spot))
                continue;

            var path = await _pathfinding.GetPath(owner, coords, spot, 1f, cancelToken, flags);
            if (path.Result == PathResult.Path)
                return (true, Effects(spot, path, 1f));
        }

        return (true, Here(coords));
    }

    /// <summary>A spot on the station with breathable pressure: not space, not a vented room.</summary>
    private bool Safe(EntityCoordinates spot)
    {
        var mapPos = _transform.ToMapCoordinates(spot);
        if (!_map.TryFindGridAt(mapPos, out var gridUid, out var grid))
            return false;

        var tile = _map.WorldToTile(gridUid, grid, mapPos.Position);
        if (_map.GetTileRef(gridUid, grid, tile).Tile.IsEmpty)
            return false;

        var mix = _atmos.GetTileMixture(gridUid, null, tile);
        return mix != null && mix.Pressure > 60f;
    }

    private static Dictionary<string, object> Effects(EntityCoordinates spot, PathResultEvent path, float range) => new()
    {
        { "TargetCoordinates", spot },
        { "TargetPathfind", path },
        { "BreakRange", range },
        { "BreakTarget", EntityUid.Invalid },
        { "BreakAction", "" },
    };

    private static Dictionary<string, object> Here(EntityCoordinates coords) => new()
    {
        { "TargetCoordinates", coords },
        { "BreakRange", 1000f },
        { "BreakTarget", EntityUid.Invalid },
        { "BreakAction", "" },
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
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private SharedCombatModeSystem _combatMode = default!;

    private sealed class State
    {
        public float Elapsed;
        public float Duration;
        public float NextAct;
        public long Last;
        public EntityUid Fighting;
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

            var action = blackboard.TryGetValue<string>("BreakAction", out var a, _ent) ? a : "";
            if (blackboard.TryGetValue<EntityUid>("BreakTarget", out var target, _ent) && target.IsValid() && _ent.EntityExists(target))
            {
                var dist = (_transform.GetWorldPosition(target) - _transform.GetWorldPosition(owner)).Length();
                switch (action)
                {
                    case "insult" when dist < 3f:
                        breaks.InsultSomeone(owner, brk, target);
                        break;
                    case "attack" when dist < 3f:
                        breaks.BeginAttack(owner, brk, target);
                        StartFight(owner, s, target, 20f);
                        break;
                    case "apc" or "ame" when dist < 2.5f:
                        breaks.Sabotage(owner, brk, target, action);
                        s.Duration = 3f;
                        break;
                    case "smash" when dist < 2.5f:
                        breaks.Sabotage(owner, brk, target, action);
                        StartFight(owner, s, target, 15f);
                        break;
                }
            }
        }

        s.Last = now;
        s.Elapsed += frameTime;

        // Fighting someone (or something): stop when they're down, it's gone, or it's out of reach.
        if (s.Fighting.IsValid())
        {
            if (!_ent.EntityExists(s.Fighting) || _mobState.IsIncapacitated(s.Fighting) ||
                _ent.TryGetComponent(owner, out NPCMeleeCombatComponent? melee) && melee.Status is not (CombatStatus.Normal or CombatStatus.TargetOutOfRange) ||
                (_transform.GetWorldPosition(s.Fighting) - _transform.GetWorldPosition(owner)).Length() > 3f)
            {
                s.Elapsed = s.Duration;
            }
        }
        else if (brk.Kind is not (BreakKind.Insult or BreakKind.Berserk or BreakKind.Sabotage) && s.Elapsed >= s.NextAct)
        {
            breaks.Act(owner, brk);
            s.NextAct = s.Elapsed + _random.NextFloat(15f, 30f);
        }

        if (s.Elapsed < s.Duration)
            return HTNOperatorStatus.Continuing;

        StopFight(owner);
        States.Remove(owner);
        return HTNOperatorStatus.Finished;
    }

    private void StartFight(EntityUid owner, State s, EntityUid target, float seconds)
    {
        s.Fighting = target;
        s.Duration = seconds;
        var melee = _ent.EnsureComponent<NPCMeleeCombatComponent>(owner);
        melee.Target = target;
        melee.MissChance = 0.25f;
    }

    private void StopFight(EntityUid owner)
    {
        if (!_ent.RemoveComponent<NPCMeleeCombatComponent>(owner))
            return;

        _combatMode.SetInCombatMode(owner, false);
    }

    public override void TaskShutdown(NPCBlackboard blackboard, HTNOperatorStatus status)
    {
        base.TaskShutdown(blackboard, status);
        StopFight(blackboard.GetValue<EntityUid>(NPCBlackboard.Owner));
    }

    public override void PlanShutdown(NPCBlackboard blackboard)
    {
        base.PlanShutdown(blackboard);
        StopFight(blackboard.GetValue<EntityUid>(NPCBlackboard.Owner));
    }
}
