using Content.Server._Colony.Ai;
using Content.Shared._Colony.Traits;
using Content.Shared.Movement.Components;
using Content.Shared.Movement.Systems;
using Content.Shared.Nutrition.Components;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Nutrition.Prototypes;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;

namespace Content.Server._Colony.Traits;

/// <summary>
/// Applies colonist traits: movement speed changes the game's own speed, and the AI asks this
/// system how patient or quick a colonist is.
/// </summary>
public sealed class ColonyTraitSystem : EntitySystem
{
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private MovementSpeedModifierSystem _speed = default!;
    [Dependency] private SatiationSystem _satiation = default!;

    private static readonly ProtoId<SatiationTypePrototype> Energy = "Rest";
    private const float TiredBelow = 30f;
    private const float ExhaustedBelow = 10f;
    private const float TiredSpeed = 0.9f;
    private const float ExhaustedSpeed = 0.8f;

    // 0 = fine, 1 = tired, 2 = exhausted. Speed is only refreshed when this changes.
    private readonly Dictionary<EntityUid, int> _tiredLevel = new();
    private float _nextTiredCheck;

    // Tired colonists yawn or sigh now and then (every 1-2 minutes) as a gentle reminder.
    private readonly Dictionary<EntityUid, float> _nextTiredNoise = new();
    private static readonly string[] TiredNoises = { "*yawns*", "*sighs*", "*stretches*", "*rubs their eyes*" };

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<ColonyTraitsComponent, RefreshMovementSpeedModifiersEvent>(OnRefreshSpeed);
        Log.Info("ColonyTraitSystem initialized");
    }

    private void OnRefreshSpeed(EntityUid uid, ColonyTraitsComponent comp, RefreshMovementSpeedModifiersEvent args)
    {
        var walk = 1f;
        var run = 1f;
        foreach (var id in comp.Traits)
        {
            if (!ProtoMan.TryIndex(id, out var trait))
                continue;

            walk *= trait.WalkSpeed;
            run *= trait.RunSpeed;
        }

        var tired = TiredSpeedMultiplier(uid);
        args.ModifySpeed(walk * tired, run * tired);
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        _nextTiredCheck -= frameTime;
        if (_nextTiredCheck > 0f)
            return;

        _nextTiredCheck = 2f;
        var query = EntityQueryEnumerator<ColonyTraitsComponent, SatiationComponent>();
        while (query.MoveNext(out var uid, out _, out var sat))
        {
            var level = TiredLevel((uid, sat));
            TiredNoise(uid, level);

            if (_tiredLevel.TryGetValue(uid, out var old) && old == level)
                continue;

            _tiredLevel[uid] = level;
            _speed.RefreshMovementSpeedModifiers(uid);
        }
    }

    private void TiredNoise(EntityUid uid, int level)
    {
        if (level == 0)
        {
            _nextTiredNoise.Remove(uid);
            return;
        }

        // First reminder comes a little while after they get tired, not instantly.
        if (!_nextTiredNoise.TryGetValue(uid, out var left))
            left = _random.NextFloat(20f, 60f);

        left -= 2f;
        if (left <= 0f)
        {
            ColonyAiLog.Sound(EntityManager, uid, _random.Pick(TiredNoises));
            left = level == 2 ? _random.NextFloat(45f, 90f) : _random.NextFloat(60f, 120f);
        }

        _nextTiredNoise[uid] = left;
    }

    private int TiredLevel(Entity<SatiationComponent> ent)
    {
        var value = _satiation.GetValueOrNull(ent, Energy);
        if (value is not { } v)
            return 0;

        return v < ExhaustedBelow ? 2 : v < TiredBelow ? 1 : 0;
    }

    private float TiredSpeedMultiplier(EntityUid uid)
    {
        if (!TryComp(uid, out SatiationComponent? sat))
            return 1f;

        return TiredLevel((uid, sat)) switch
        {
            2 => ExhaustedSpeed,
            1 => TiredSpeed,
            _ => 1f,
        };
    }

    /// <summary>Gives a colonist one or two random traits that do not clash.</summary>
    public void Assign(EntityUid uid)
    {
        var comp = EnsureComp<ColonyTraitsComponent>(uid);
        var all = new List<ColonyTraitPrototype>(ProtoMan.EnumeratePrototypes<ColonyTraitPrototype>());
        _random.Shuffle(all);

        var wanted = _random.Prob(0.5f) ? 2 : 1;
        foreach (var trait in all)
        {
            if (comp.Traits.Count >= wanted)
                break;

            Add(uid, trait.ID);
        }
    }

    public bool Add(EntityUid uid, string traitId)
    {
        if (!ProtoMan.TryIndex<ColonyTraitPrototype>(traitId, out var trait))
            return false;

        var comp = EnsureComp<ColonyTraitsComponent>(uid);
        if (comp.Traits.Contains(trait.ID))
            return false;

        // Don't pile on opposites (Brisk and Slowpoke, ...).
        foreach (var have in comp.Traits)
        {
            if (trait.Conflicts.Contains(have) ||
                (ProtoMan.TryIndex(have, out var other) && other.Conflicts.Contains(trait.ID)))
            {
                return false;
            }
        }

        comp.Traits.Add(trait.ID);
        _speed.RefreshMovementSpeedModifiers(uid);
        return true;
    }

    public bool Remove(EntityUid uid, string traitId)
    {
        if (!TryComp(uid, out ColonyTraitsComponent? comp) || !comp.Traits.Remove(traitId))
            return false;

        _speed.RefreshMovementSpeedModifiers(uid);
        return true;
    }

    public string Describe(EntityUid uid)
    {
        if (!TryComp(uid, out ColonyTraitsComponent? comp) || comp.Traits.Count == 0)
            return "no traits";

        return string.Join(", ", comp.Traits);
    }

    /// <summary>1 for an ordinary colonist; more means they wait longer in a line.</summary>
    public float PatienceMultiplier(EntityUid uid) => Product(uid, t => t.Patience);

    /// <summary>1 for an ordinary colonist; more means they take longer at a machine.</summary>
    public float UseTimeMultiplier(EntityUid uid) => Product(uid, t => t.UseTime);

    private float Product(EntityUid uid, Func<ColonyTraitPrototype, float> pick)
    {
        var result = 1f;
        if (!TryComp(uid, out ColonyTraitsComponent? comp))
            return result;

        foreach (var id in comp.Traits)
        {
            if (ProtoMan.TryIndex(id, out var trait))
                result *= pick(trait);
        }

        return result;
    }
}
