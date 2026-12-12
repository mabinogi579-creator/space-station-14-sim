using System.Linq;
using Content.Server.Power.Components;
using Content.Server.Power.EntitySystems;

namespace Content.Server._Colony.Work;

/// <summary>
/// APCs whose main breaker has been switched off (sabotage, usually). The room behind them goes dark.
/// Engineering only knows about one once someone's seen it: an engineer walking past it, or the lead spotting
/// it on the power monitor (an APC drawing nothing). Then whoever's free goes and flips it back on.
/// </summary>
public sealed partial class ColonyDutySystem
{
    [Dependency] private ApcSystem _apcs = default!;

    /// <summary>APCs engineering knows are switched off.</summary>
    private readonly HashSet<EntityUid> _apcsOff = new();

    private void ResetApcs() => _apcsOff.Clear();

    private Duty? ApcDuty(EntityUid who, EntityUid station)
    {
        // Seen with their own eyes: an APC near them with the breaker down.
        var here = Transform(who).Coordinates;
        foreach (var apc in _lookup.GetEntitiesInRange<ApcComponent>(here, 7f))
        {
            if (apc.Comp.MainBreakerEnabled || !_apcsOff.Add(apc.Owner))
                continue;

            Think(who, $"apcseen{apc.Owner}", $"{Name(who)} notices the {Name(apc.Owner)} has been switched off");
            Radio(who, $"apcseen{apc.Owner}", $"Someone's switched off the {Name(apc.Owner)}. Flipping it back on.", 60f);
        }

        _apcsOff.RemoveWhere(a => !Exists(a) || !TryComp(a, out ApcComponent? c) || c.MainBreakerEnabled);

        var best = _apcsOff
            .Where(a => !IsClaimedByOther($"apc{a}", who))
            .OrderBy(a => (_transform.GetWorldPosition(a) - _transform.GetWorldPosition(who)).Length())
            .FirstOrDefault();
        if (!best.IsValid())
            return null;

        return new Duty
        {
            Kind = DutyKind.ResetApc,
            Target = best,
            Spot = Transform(best).Coordinates,
            Range = 1.2f,
            Duration = 2f,
            Key = $"apc{best}",
            Note = $"{Name(who)} heads over to turn the {Name(best)} back on",
        };
    }

    private DutyProgress ResetApc(EntityUid who, Duty duty)
    {
        if (!TryComp(duty.Target, out ApcComponent? apc))
            return DutyProgress.Failed;

        if (!apc.MainBreakerEnabled)
            _apcs.ApcToggleBreaker(duty.Target, apc, user: who);

        _apcsOff.Remove(duty.Target);
        Content.Server._Colony.Ai.ColonyAiLog.Action(EntityManager, who, $"{Name(who)} flips the breaker back on at the {Name(duty.Target)}. The lights come back");
        Radio(who, $"apcfixed{duty.Target}", $"{Name(duty.Target)}'s back on.", 30f);
        return DutyProgress.Done;
    }

    /// <summary>The power monitor lists every APC; one drawing nothing because its breaker's off stands out.</summary>
    private void ReadApcs(EntityUid who)
    {
        var off = new List<EntityUid>();
        var query = EntityQueryEnumerator<ApcComponent>();
        while (query.MoveNext(out var uid, out var apc))
        {
            if (!apc.MainBreakerEnabled)
                off.Add(uid);
        }

        var fresh = off.Where(a => _apcsOff.Add(a)).ToList();
        if (fresh.Count == 0)
            return;

        var names = string.Join(", ", fresh.Take(3).Select(a => Name(a)));
        Think(who, $"monitor-apc{names}", $"{Name(who)} sees on the power monitor that {fresh.Count} APC{(fresh.Count == 1 ? " is" : "s are")} offline: {names}");
        Radio(who, $"monitor-apc{names}", fresh.Count == 1
            ? $"Power monitor shows the {names} is offline. Someone get that breaker back on."
            : $"Power monitor shows {fresh.Count} APCs offline: {names}. Get those breakers back on.", 60f);
    }
}
