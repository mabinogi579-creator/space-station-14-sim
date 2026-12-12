using System.Linq;
using Content.Server.Atmos.EntitySystems;
using Content.Server._Colony.Ai;
using Content.Shared.Damage.Components;
using Content.Shared.Examine;
using Content.Shared.Fluids.Components;
using Content.Shared.Humanoid;
using Content.Shared.Light.Components;
using Content.Shared.Mobs.Components;
using Content.Shared.Mobs.Systems;
using Content.Shared.Tag;
using Content.Shared._Colony.Mood;
using Robust.Shared.Prototypes;
using Robust.Shared.Timing;

namespace Content.Server._Colony.Mood;

/// <summary>
/// How colonists feel about where they are, which is where every department's work shows up in mood:
/// <list type="bullet">
/// <item>Engineering: rooms whose lights are out (no power, or an APC switched off) are miserable.</item>
/// <item>Janitor: puddles and rubbish lying about.</item>
/// <item>Atmospherics: cold, sweltering, or thin air.</item>
/// <item>Medical: being hurt; security and medical: a body left lying around.</item>
/// </list>
/// Everything is read off the real station: light fixtures, puddles, the tile's gas mix, damage, line of sight.
/// These thoughts last exactly as long as the situation does.
/// </summary>
public sealed class ColonyEnvironmentSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private AtmosphereSystem _atmos = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private ExamineSystemShared _examine = default!;
    [Dependency] private TagSystem _tags = default!;
    [Dependency] private MoodSystem _mood = default!;
    [Dependency] private Content.Shared.Damage.Systems.DamageableSystem _damage = default!;

    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);
    private TimeSpan _nextCheck;

    private static readonly ProtoId<ThoughtPrototype> Dark = "ThoughtInTheDark";
    private static readonly ProtoId<ThoughtPrototype> Filthy = "ThoughtFilthy";
    private static readonly ProtoId<ThoughtPrototype> Freezing = "ThoughtFreezing";
    private static readonly ProtoId<ThoughtPrototype> Sweltering = "ThoughtSweltering";
    private static readonly ProtoId<ThoughtPrototype> ThinAir = "ThoughtThinAir";
    private static readonly ProtoId<ThoughtPrototype> Hurt = "ThoughtHurt";
    private static readonly ProtoId<ThoughtPrototype> BadlyHurt = "ThoughtBadlyHurt";
    private static readonly ProtoId<ThoughtPrototype> BodyNearby = "ThoughtBodyNearby";
    private static readonly ProtoId<ThoughtPrototype> SawCorpse = "ThoughtSawCorpse";
    private static readonly ProtoId<TagPrototype> Trash = "Trash";

    /// <summary>What a colonist says (to the Colony Log) the first time a situation hits them.</summary>
    private static readonly Dictionary<string, string> Notices = new()
    {
        ["ThoughtInTheDark"] = "grumbles about the lights being out",
        ["ThoughtFilthy"] = "wrinkles their nose at the mess",
        ["ThoughtFreezing"] = "shivers. It's freezing in here",
        ["ThoughtSweltering"] = "wipes their brow. It's sweltering",
        ["ThoughtThinAir"] = "struggles for breath. The air's thin",
    };

    /// <summary>Bodies each colonist has already seen, so the shock of seeing one only hits once.</summary>
    private readonly Dictionary<EntityUid, HashSet<EntityUid>> _seenBodies = new();

    /// <summary>When each colonist last remarked on each situation, so walking in and out of a dark room isn't spam.</summary>
    private readonly Dictionary<(EntityUid, string), TimeSpan> _remarked = new();

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<Content.Shared.GameTicking.RoundRestartCleanupEvent>(_ =>
        {
            _seenBodies.Clear();
            _remarked.Clear();
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var now = _timing.CurTime;
        if (now < _nextCheck)
            return;

        _nextCheck = now + CheckEvery;

        var query = EntityQueryEnumerator<ColonyMoodComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out var mood, out var xform))
        {
            if (_mobState.IsDead(uid) || xform.GridUid == null)
            {
                mood.SituationThoughts.Clear();
                continue;
            }

            var now2 = new HashSet<ProtoId<ThoughtPrototype>>();
            var coords = xform.Coordinates;

            if (InTheDark(coords))
                now2.Add(Dark);

            if (IsFilthy(coords))
                now2.Add(Filthy);

            Air(uid, now2);
            Injuries(uid, now2);
            Bodies(uid, coords, now2);

            // Log the ones that are new, so you can see why their mood dropped.
            foreach (var thought in now2)
            {
                if (mood.SituationThoughts.Contains(thought) || !Notices.TryGetValue(thought, out var notice))
                    continue;

                if (_remarked.TryGetValue((uid, thought.Id), out var last) && now - last < TimeSpan.FromMinutes(3))
                    continue;

                _remarked[(uid, thought.Id)] = now;
                ColonyAiLog.Action(EntityManager, uid, $"{Name(uid)} {notice}");
            }

            mood.SituationThoughts = now2;
        }
    }

    /// <summary>There are light fixtures around, and not one of them is lit.</summary>
    private bool InTheDark(Robust.Shared.Map.EntityCoordinates coords)
    {
        var any = false;
        foreach (var light in _lookup.GetEntitiesInRange<PoweredLightComponent>(coords, 5f))
        {
            any = true;
            if (light.Comp.CurrentLit)
                return false;
        }

        return any;
    }

    /// <summary>Three or more puddles or bits of rubbish within a few steps.</summary>
    private bool IsFilthy(Robust.Shared.Map.EntityCoordinates coords)
    {
        var mess = _lookup.GetEntitiesInRange<PuddleComponent>(coords, 3f).Count;
        if (mess >= 3)
            return true;

        foreach (var ent in _lookup.GetEntitiesInRange(coords, 3f, LookupFlags.Dynamic | LookupFlags.Sundries))
        {
            if (_tags.HasTag(ent, Trash) && ++mess >= 3)
                return true;
        }

        return false;
    }

    /// <summary>Temperature and pressure of the air they're standing in.</summary>
    private void Air(EntityUid uid, HashSet<ProtoId<ThoughtPrototype>> now)
    {
        var mix = _atmos.GetContainingMixture(uid, excite: false);
        if (mix == null)
            return;

        if (mix.Pressure < 80f)
            now.Add(ThinAir);

        if (mix.Temperature < 283.15f) // under 10 C
            now.Add(Freezing);
        else if (mix.Temperature > 313.15f) // over 40 C
            now.Add(Sweltering);
    }

    private void Injuries(EntityUid uid, HashSet<ProtoId<ThoughtPrototype>> now)
    {
        if (!TryComp(uid, out DamageableComponent? damage))
            return;

        var total = _damage.GetTotalDamage((uid, damage)).Float();
        if (total >= 50f)
            now.Add(BadlyHurt);
        else if (total >= 15f)
            now.Add(Hurt);
    }

    /// <summary>A dead person in sight: a shock the first time, and unsettling for as long as it's left there.</summary>
    private void Bodies(EntityUid uid, Robust.Shared.Map.EntityCoordinates coords, HashSet<ProtoId<ThoughtPrototype>> now)
    {
        foreach (var body in _lookup.GetEntitiesInRange<HumanoidProfileComponent>(coords, 7f))
        {
            if (body.Owner == uid || !_mobState.IsDead(body.Owner) || !_examine.InRangeUnOccluded(uid, body.Owner, 7f))
                continue;

            now.Add(BodyNearby);

            if (!_seenBodies.TryGetValue(uid, out var seen))
                _seenBodies[uid] = seen = new HashSet<EntityUid>();
            if (seen.Add(body.Owner))
            {
                _mood.AddThought(uid, SawCorpse);
                ColonyAiLog.Action(EntityManager, uid, $"{Name(uid)} finds {Name(body.Owner)}'s body");
            }
        }
    }
}
