using System.Linq;
using Content.Shared._Colony.Mood;
using Content.Shared._Colony.Traits;
using Content.Shared.Nutrition;
using Content.Shared.Nutrition.Components;
using Content.Shared.Nutrition.EntitySystems;
using Content.Shared.Nutrition.Prototypes;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Colony.Mood;

/// <summary>
/// Turns needs into thoughts, and thoughts into a single mood number.
/// </summary>
public sealed class MoodSystem : EntitySystem
{
    [Dependency] private SatiationSystem _satiation = default!;
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IngestionSystem _ingestion = default!;

    private static readonly ProtoId<SatiationTypePrototype> Rest = "Rest";
    private static readonly ProtoId<ThoughtPrototype> AteMeal = "ThoughtAteMeal";
    private static readonly ProtoId<ThoughtPrototype> AteFineMeal = "ThoughtAteFineMeal";
    private static readonly ProtoId<ThoughtPrototype> AteSnack = "ThoughtAteSnack";
    private static readonly ProtoId<ThoughtPrototype> AteRaw = "ThoughtAteRaw";
    private static readonly ProtoId<ThoughtPrototype> HadDrink = "ThoughtHadDrink";
    private static readonly TimeSpan UpdateInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    // The last thing we logged for each character, so we only log when something changes.
    private readonly Dictionary<EntityUid, string> _lastLogged = new();

    private TimeSpan _nextUpdate;
    private TimeSpan _nextHeartbeat;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<ColonyMoodComponent, IngestingEvent>(OnIngesting);
        Log.Info("MoodSystem initialized");
    }

    public override void Update(float frameTime)
    {
        if (_timing.CurTime < _nextUpdate)
            return;

        _nextUpdate = _timing.CurTime + UpdateInterval;

        var heartbeat = _timing.CurTime >= _nextHeartbeat;
        if (heartbeat)
            _nextHeartbeat = _timing.CurTime + HeartbeatInterval;

        var colonists = 0;

        var query = EntityQueryEnumerator<ColonyMoodComponent, SatiationComponent>();
        while (query.MoveNext(out var uid, out var mood, out var satiations))
        {
            colonists++;
            var entity = new Entity<SatiationComponent>(uid, satiations);

            var oldMood = mood.Mood;
            RefreshNeedThoughts(entity, mood);
            ExpireEventThoughts(mood);
            mood.Mood = CalculateMood(uid, mood);
            UpdateDisplay(uid, mood, oldMood);

            LogIfChanged(uid, entity, mood);
        }

        if (heartbeat)
        {
            var tables = 0;
            foreach (var _ in ProtoMan.EnumeratePrototypes<NeedThoughtsPrototype>())
            {
                tables++;
            }

            Log.Info($"MoodSystem heartbeat: {colonists} characters with mood, {tables} need-thought tables loaded");
        }
    }

    /// <summary>
    /// Runs every time a character takes a bite or a sip. Solid food gives the "ate a meal" thought; drinks do not.
    /// Eating again before it expires just restarts the timer, so thoughts never stack up.
    /// </summary>
    private void OnIngesting(Entity<ColonyMoodComponent> entity, ref IngestingEvent args)
    {
        var type = _ingestion.GetEdibleType(new Entity<EdibleComponent?>(args.Food, null));
        if (type == IngestionSystem.Drink)
        {
            // A proper drink (the bar's job) cheers people up.
            if (args.Split.Contents.Any(r => IsAlcohol(r.Reagent.Prototype)))
            {
                AddThought(entity.AsNullable(), HadDrink);
            }

            return;
        }

        if (type != IngestionSystem.Food)
            return;

        // What they ate matters: the chef's cooking, a snack from a machine, or something raw.
        var quality = FoodQuality(args.Food);
        AddThought(entity.AsNullable(), quality switch
        {
            Food.Fine => AteFineMeal,
            Food.Snack => AteSnack,
            Food.Raw => AteRaw,
            _ => AteMeal,
        });
    }

    private enum Food { Plain, Fine, Snack, Raw }

    /// <summary>Beer, wine, spirits and cocktails all inherit from BaseAlcohol.</summary>
    private bool IsAlcohol(string reagentId)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<string>();
        queue.Enqueue(reagentId);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!seen.Add(id))
                continue;
            if (id is "BaseAlcohol" or "Ethanol")
                return true;
            if (ProtoMan.TryIndex<Content.Shared.Chemistry.Reagent.ReagentPrototype>(id, out var r) && r.Parents != null)
            {
                foreach (var parent in r.Parents)
                    queue.Enqueue(parent);
            }
        }

        return false;
    }

    // Prototype parents that mark cooked dishes, junk food, and things that shouldn't be eaten as they are.
    private static readonly HashSet<string> FineParents = new()
    {
        "FoodMealBase", "FoodBurgerBase", "FoodBreakfastBase", "FoodNoodlesBase", "FoodBowlBase", "FoodTacoBase",
        "FoodBreadBase", "FoodBreadSliceBase", "FoodCakeBase", "FoodCakeBaseNoSecretStash", "FoodCakeSliceBase",
        "FoodPieBase", "FoodPieSliceBase", "FoodPizzaBase", "FoodPizzaSliceBase", "FoodMeatCookedBase",
        "FoodMeatCutletCookedBase", "FoodBakedBase", "FoodBagelBase", "FoodDonutBase", "FoodDonutFruitBase",
    };

    private static readonly HashSet<string> SnackParents = new() { "FoodSnackBase", "FoodDonkpocketBase", "FoodFrozenBase" };

    private static readonly HashSet<string> RawParents = new()
    {
        "FoodMeatRawBase", "FoodMeatCutletBase", "FoodDoughBase", "FoodDoughSliceBase", "FoodDoughRopeBase",
        "FoodBakingBase", "FoodBakingMixableBase",
    };

    private Food FoodQuality(EntityUid food)
    {
        if (MetaData(food).EntityPrototype is not { } proto)
            return Food.Plain;

        // Walk up the prototype's parents; the nearest one we recognise decides it.
        var queue = new Queue<string>();
        queue.Enqueue(proto.ID);
        var seen = new HashSet<string>();
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            if (!seen.Add(id))
                continue;
            if (RawParents.Contains(id))
                return Food.Raw;
            if (SnackParents.Contains(id))
                return Food.Snack;
            if (FineParents.Contains(id))
                return Food.Fine;

            if (ProtoMan.TryIndex<EntityPrototype>(id, out var p) && p.Parents != null)
            {
                foreach (var parent in p.Parents)
                    queue.Enqueue(parent);
            }
        }

        return Food.Plain;
    }

    /// <summary>
    /// Adds a timed thought caused by an event. Adding the same thought again restarts its timer.
    /// </summary>
    public void AddThought(Entity<ColonyMoodComponent?> entity, ProtoId<ThoughtPrototype> thought)
    {
        if (!Resolve(entity, ref entity.Comp))
            return;

        if (!ProtoMan.Resolve(thought, out var proto))
            return;

        entity.Comp.EventThoughts[thought] = _timing.CurTime + proto.Duration;
    }

    private void RefreshNeedThoughts(Entity<SatiationComponent> entity, ColonyMoodComponent mood)
    {
        mood.NeedThoughts.Clear();

        foreach (var table in ProtoMan.EnumeratePrototypes<NeedThoughtsPrototype>())
        {
            if (_satiation.TryGetValueByThreshold(entity, table.Need, table.Thoughts, out var thought, out _, out _))
                mood.NeedThoughts.Add(thought);
        }
    }

    private void ExpireEventThoughts(ColonyMoodComponent mood)
    {
        if (mood.EventThoughts.Count == 0)
            return;

        var expired = new List<ProtoId<ThoughtPrototype>>();
        foreach (var (id, expiry) in mood.EventThoughts)
        {
            if (_timing.CurTime >= expiry)
                expired.Add(id);
        }

        foreach (var id in expired)
        {
            mood.EventThoughts.Remove(id);
        }
    }

    /// <summary>
    /// Builds the list that clients show in the mood window, and sends it only when something changed.
    /// </summary>
    private void UpdateDisplay(EntityUid uid, ColonyMoodComponent mood, float oldMood)
    {
        var display = new List<MoodThoughtEntry>();

        foreach (var (name, offset) in TraitOffsets(uid))
            display.Add(new MoodThoughtEntry(name, offset, TimeSpan.Zero));

        foreach (var id in mood.NeedThoughts.Concat(mood.SituationThoughts))
        {
            if (ProtoMan.Resolve(id, out var thought))
                display.Add(new MoodThoughtEntry(thought.Label, Effect(uid, thought), TimeSpan.Zero));
        }

        foreach (var (id, expiry) in mood.EventThoughts)
        {
            if (ProtoMan.Resolve(id, out var thought))
                display.Add(new MoodThoughtEntry(thought.Label, Effect(uid, thought), expiry));
        }

        var same = display.Count == mood.Display.Count && Math.Abs(oldMood - mood.Mood) < 0.001f;
        for (var i = 0; same && i < display.Count; i++)
        {
            same = display[i].Equals(mood.Display[i]);
        }

        if (same)
            return;

        mood.Display = display;
        Dirty(uid, mood);
    }

    /// <summary>How much a thought moves this colonist's mood, after their traits (a Gourmand enjoys meals more).</summary>
    public float Effect(EntityUid uid, ThoughtPrototype thought)
    {
        var effect = thought.MoodEffect;
        if (!TryComp(uid, out ColonyTraitsComponent? traits))
            return effect;

        foreach (var id in traits.Traits)
        {
            if (ProtoMan.TryIndex(id, out var trait) && trait.Thoughts.TryGetValue(thought.ID, out var mult))
                effect *= mult;
        }

        return effect;
    }

    /// <summary>Traits that always lift or weigh on their mood (Optimist, Pessimist).</summary>
    private IEnumerable<(string Name, float Offset)> TraitOffsets(EntityUid uid)
    {
        if (!TryComp(uid, out ColonyTraitsComponent? traits))
            yield break;

        foreach (var id in traits.Traits)
        {
            if (ProtoMan.TryIndex(id, out var trait) && trait.MoodOffset != 0f)
                yield return (trait.Name, trait.MoodOffset);
        }
    }

    private float CalculateMood(EntityUid uid, ColonyMoodComponent mood)
    {
        var total = mood.BaseMood;
        foreach (var (_, offset) in TraitOffsets(uid))
            total += offset;

        foreach (var id in mood.NeedThoughts.Concat(mood.SituationThoughts))
        {
            if (ProtoMan.Resolve(id, out var thought))
                total += Effect(uid, thought);
        }

        foreach (var id in mood.EventThoughts.Keys)
        {
            if (ProtoMan.Resolve(id, out var thought))
                total += Effect(uid, thought);
        }

        return Math.Clamp(total, 0f, 100f);
    }

    /// <summary>
    /// Prints one line whenever a character's mood or thoughts change. Needs drain constantly, so their
    /// raw values are shown in the line but are not what triggers it.
    /// </summary>
    private void LogIfChanged(EntityUid uid, Entity<SatiationComponent> entity, ColonyMoodComponent mood)
    {
        var labels = new List<string>();

        foreach (var id in mood.NeedThoughts)
        {
            if (ProtoMan.Resolve(id, out var thought))
                labels.Add($"{thought.Label} ({Effect(uid, thought):+0;-0})");
        }

        foreach (var id in mood.EventThoughts.Keys)
        {
            if (ProtoMan.Resolve(id, out var thought))
                labels.Add($"{thought.Label} ({Effect(uid, thought):+0;-0})");
        }

        var list = labels.Count == 0 ? "none" : string.Join(", ", labels);
        var signature = $"{mood.Mood:F0}|{list}";

        if (_lastLogged.TryGetValue(uid, out var last) && last == signature)
            return;

        _lastLogged[uid] = signature;

        var hunger = _satiation.GetValueOrNull(entity, SatiationSystem.Hunger);
        var rest = _satiation.GetValueOrNull(entity, Rest);
        var hungerText = hunger is { } h ? h.ToString("F0") : "none";
        var restText = rest is { } r ? r.ToString("F0") : "none";

        Log.Info($"Mood of {ToPrettyString(uid)}: {mood.Mood:F0} | thoughts: {list} | hunger {hungerText}, rest {restText}");
    }
}
