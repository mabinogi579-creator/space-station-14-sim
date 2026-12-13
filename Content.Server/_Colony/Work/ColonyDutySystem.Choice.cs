using System.Linq;
using Content.Server.Ame.Components;
using Content.Server.Power.Components;
using Content.Server._Colony.Mood;
using Content.Shared._Colony.Mood;
using Content.Shared._Colony.Traits;

namespace Content.Server._Colony.Work;

/// <summary>
/// How an engineer decides what to do next. Not a fixed order of jobs: every piece of work they could do right now
/// is weighed, and they pick one.
///
/// What a job is worth comes from what it does for the station's goal, given what engineering knows: how short of
/// power they are, how close the batteries are to empty, whether the engine is down, whether a room is dark.
/// Against that goes the effort (how far away it is, a spacewalk) and the risk, both of which depend on who they
/// are: a lazy engineer weighs the walk heavily, an industrious one barely notices; a neurotic one would rather not
/// go outside; someone miserable can't be bothered with anything big. On top of that, a bit of chance, so two
/// engineers in the same spot don't always make the same call, and a pull towards finishing what they started.
///
/// So the P.A.C.M.A.N.s, say, aren't "step 3": they're emergency kit that's worth almost nothing until the batteries
/// are nearly flat with nothing else coming, at which point somebody will think of them.
/// </summary>
public sealed partial class ColonyDutySystem
{
    /// <summary>Claims made while weighing one option (so the options not taken can be undone).</summary>
    private List<(string Key, (EntityUid Who, TimeSpan Until)? Prev)>? _claimJournal;

    /// <summary>What each engineer chose last, and when: they lean towards carrying on with it.</summary>
    private readonly Dictionary<EntityUid, (string Option, TimeSpan At)> _lastChoice = new();

    /// <summary>How much chance there is in a choice (bigger = more varied, less optimal).</summary>
    private const float ChoiceNoise = 8f;

    private Duty? ChooseDuty(EntityUid who, EntityUid station)
    {
        var lead = Lead() == who;
        var options = new List<(string Option, Duty Duty, float Value, List<(string, (EntityUid, TimeSpan)?)> Claims)>();

        void Consider(string option, Func<Duty?> find, Func<Duty, float> worth)
        {
            var journal = new List<(string, (EntityUid, TimeSpan)?)>();
            _claimJournal = journal;
            Duty? duty;
            try
            {
                duty = find();
            }
            finally
            {
                _claimJournal = null;
            }

            if (duty == null)
            {
                Undo(journal);
                return;
            }

            options.Add((option, duty, worth(duty), journal));
        }

        var deficit = Deficit();
        var emergency = Emergency();
        var ameRunning = AmeRunning();

        // The lead's rounds: their eyes on the station. A lazy lead lets them slip.
        Consider("inspect", () => InspectionDuty(who, station), _ => 90f * Diligence(who));

        // A dark room: people are stuck in it now.
        Consider("apc", () => ApcDuty(who, station), _ => 70f);

        // Pointing the solars at the sun: quick, and free power.
        Consider("solar-align", () => SolarDuty(who, station), _ => 35f + 30f * deficit);

        // The engine: the station's main power while it's down; routine upkeep once it's running.
        Consider("ame", () => AmeDuty(who, station), _ => ameRunning ? 45f : 60f + 70f * deficit + 40f * emergency);

        // Wiring the solar arrays: a lot of free power for the rest of the shift, but it's a spacewalk.
        Consider("solar-wire", () => SolarWiringDuty(who, station), d =>
            30f + 35f * deficit + 20f * emergency - (d.Kind is DutyKind.SuitUp or DutyKind.LayCable ? 12f * RiskAversion(who) : 0f));

        // Portable generators: emergency kit. Worth little until the batteries are nearly gone, then a lot.
        // Shutting them down once they're not needed is a small, sensible chore.
        Consider("generator", () => GeneratorDuty(who, station), d =>
            d.Kind == DutyKind.StopGenerator ? 25f : 15f + 110f * emergency * emergency);

        // Putting the space gear away, and tidying tools.
        Consider("suit-down", () => SuitDownDuty(who, station), _ => 20f);
        Consider("stow", () => StowDuty(who), _ => 4f);

        if (options.Count == 0)
            return null;

        // Effort, momentum and chance.
        var effort = Effort(who);
        var here = _transform.GetWorldPosition(who);
        var now = _timing.CurTime;
        var last = _lastChoice.TryGetValue(who, out var l) && now - l.At < TimeSpan.FromSeconds(90) ? l.Option : null;

        var best = -1;
        var bestScore = float.MinValue;
        for (var i = 0; i < options.Count; i++)
        {
            var (option, duty, value, _) = options[i];
            var dist = duty.Spot.IsValid(EntityManager)
                ? (_transform.ToMapCoordinates(duty.Spot).Position - here).Length()
                : 0f;

            var score = value - dist * 0.4f * effort;
            if (option == last)
                score += 12f;
            if (lead && option != "inspect")
                score -= 5f; // the lead leaves the legwork to the team where they can

            score += ChoiceNoise * Gumbel();
            if (score > bestScore)
            {
                bestScore = score;
                best = i;
            }
        }

        // Undo what the options not taken claimed.
        for (var i = options.Count - 1; i >= 0; i--)
        {
            if (i != best)
                Undo(options[i].Claims);
        }

        var chosen = options[best];
        if (chosen.Option != last)
        {
            Log.Debug($"{ToPrettyString(who)} weighs {options.Count} options: " +
                      string.Join(", ", options.Select(o => $"{o.Option} {o.Value:0}")) + $"; picks {chosen.Option}");
        }

        _lastChoice[who] = (chosen.Option, now);
        return chosen.Duty;
    }

    private void Undo(List<(string Key, (EntityUid Who, TimeSpan Until)? Prev)> journal)
    {
        for (var i = journal.Count - 1; i >= 0; i--)
        {
            var (key, prev) = journal[i];
            if (prev is { } p)
                _claims[key] = p;
            else
                _claims.Remove(key);
        }
    }

    private float Gumbel()
    {
        var u = Math.Clamp(_random.NextFloat(), 1e-6f, 1f - 1e-6f);
        return -MathF.Log(-MathF.Log(u));
    }

    private bool AmeRunning()
    {
        var query = EntityQueryEnumerator<AmeControllerComponent, PowerSupplierComponent>();
        while (query.MoveNext(out _, out var ame, out var sup))
        {
            if (ame.Injecting && sup.MaxSupply > 0)
                return true;
        }

        return false;
    }

    // ------------------------------------------------------------------ who they are

    private bool HasTrait(EntityUid who, string trait) =>
        TryComp(who, out ColonyTraitsComponent? traits) && traits.Traits.Any(t => t.Id == trait);

    /// <summary>How much the walk and the work put them off (1 = normal).</summary>
    private float Effort(EntityUid who)
    {
        var effort = 1f;
        if (HasTrait(who, "Lazy"))
            effort *= 2f;
        if (HasTrait(who, "Industrious"))
            effort *= 0.5f;
        if (TryComp(who, out ColonyMoodComponent? mood) && mood.Mood < 30f)
            effort *= 1.5f; // miserable: everything feels like too much
        if (HasComp<ColonyInspiredComponent>(who))
            effort *= 0.4f;
        return effort;
    }

    /// <summary>How much danger (spacewalks, live engines) puts them off (1 = normal).</summary>
    private float RiskAversion(EntityUid who)
    {
        var risk = 1f;
        if (HasTrait(who, "Neurotic"))
            risk *= 2f;
        if (HasTrait(who, "Sensitive"))
            risk *= 1.4f;
        if (HasTrait(who, "Volatile"))
            risk *= 0.5f;
        if (HasTrait(who, "IronWilled"))
            risk *= 0.5f;
        return risk;
    }

    /// <summary>How seriously they take routine checks (1 = normal).</summary>
    private float Diligence(EntityUid who)
    {
        var d = 1f;
        if (HasTrait(who, "Lazy"))
            d *= 0.6f;
        if (HasTrait(who, "Industrious") || HasTrait(who, "Neurotic"))
            d *= 1.2f;
        return d;
    }
}
