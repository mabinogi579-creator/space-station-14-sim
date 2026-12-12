using System.Linq;
using Content.Server.Chat.Systems;
using Content.Shared.GameTicking;
using Content.Server._Colony.Ai;
using Content.Server._Colony.Traits;
using Content.Server._Colony.Work;
using Content.Shared._Colony.Mood;
using Content.Shared.Chat;
using Content.Shared.Mobs.Systems;
using Robust.Shared.Player;
using Robust.Shared.Prototypes;
using Robust.Shared.Random;
using Robust.Shared.Timing;

namespace Content.Server._Colony.Mood;

public enum BreakKind
{
    /// <summary>Wanders about muttering, refuses to work.</summary>
    Sulk,
    /// <summary>Goes somewhere away from everyone and stays there.</summary>
    Hide,
    /// <summary>Goes round insulting people, which drags their mood down too.</summary>
    Insult,
    /// <summary>Wanders in a daze, staring at nothing.</summary>
    Daze,
    /// <summary>Sits down where they are and cries.</summary>
    Cry,

    // --- Catastrophic: they hurt people, wreck the station, or put themselves in danger. ---

    /// <summary>Attacks whoever's nearest, with their fists or whatever they're holding, until they go down.</summary>
    Berserk,
    /// <summary>Wrecks things: flips APC breakers off, cranks the AME into overload, smashes machines.</summary>
    Sabotage,
    /// <summary>Panics and runs blindly, through any door, airlocks included. Doesn't care where they end up.</summary>
    Panic,
}

/// <summary>A colonist in the middle of a mental break. While they have this, they don't work or look after their needs.</summary>
[RegisterComponent]
public sealed partial class ColonyBreakdownComponent : Component
{
    [ViewVariables] public BreakKind Kind;
    [ViewVariables] public TimeSpan Ends;
    [ViewVariables] public readonly HashSet<EntityUid> Insulted = new();
    [ViewVariables] public readonly HashSet<EntityUid> Attacked = new();
    [ViewVariables] public readonly HashSet<EntityUid> Sabotaged = new();

    /// <summary>Catastrophic breaks (berserk, sabotage, panic) don't care about danger.</summary>
    public bool Catastrophic => Kind is BreakKind.Berserk or BreakKind.Sabotage or BreakKind.Panic;
}

/// <summary>Struck by inspiration: works much faster for a few minutes.</summary>
[RegisterComponent]
public sealed partial class ColonyInspiredComponent : Component
{
    [ViewVariables] public TimeSpan Ends;
}

/// <summary>
/// What mood actually does, RimWorld style. Unhappy colonists risk mental breaks (the lower their mood, the
/// worse and more likely); very happy ones are sometimes struck by inspiration. Traits move the thresholds and
/// pick which kind of break they have.
/// </summary>
public sealed class ColonyBreakdownSystem : EntitySystem
{
    [Dependency] private IGameTiming _timing = default!;
    [Dependency] private IRobustRandom _random = default!;
    [Dependency] private ColonyTraitSystem _traits = default!;
    [Dependency] private MoodSystem _mood = default!;
    [Dependency] private ChatSystem _chat = default!;
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private GameTicker _ticker = default!;
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private ColonyDutySystem _duties = default!;
    [Dependency] private Content.Server.Power.EntitySystems.ApcSystem _apc = default!;
    [Dependency] private Content.Server.Ame.EntitySystems.AmeControllerSystem _ame = default!;

    // Thresholds, before traits: below these a break of that severity can happen.
    public const float MinorBelow = 25f;
    public const float MajorBelow = 15f;
    public const float ExtremeBelow = 5f;

    // Mean time between breaks while below each threshold (RimWorld's "mean time to happen").
    private static readonly TimeSpan MinorMtb = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan MajorMtb = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ExtremeMtb = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan InspirationMtb = TimeSpan.FromMinutes(8);
    private const float InspiredAbove = 80f;

    private static readonly TimeSpan CheckEvery = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan NoBreaksBefore = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan BreakCooldown = TimeSpan.FromMinutes(6);
    private static readonly TimeSpan InspirationCooldown = TimeSpan.FromMinutes(10);

    private static readonly ProtoId<ThoughtPrototype> Insulted = "ThoughtInsulted";
    private static readonly ProtoId<ThoughtPrototype> SawBreakdown = "ThoughtSawBreakdown";
    private static readonly ProtoId<ThoughtPrototype> Catharsis = "ThoughtCatharsis";
    private static readonly ProtoId<ThoughtPrototype> Inspired = "ThoughtInspired";
    private static readonly ProtoId<ThoughtPrototype> Fumbled = "ThoughtFumbled";
    private static readonly ProtoId<ThoughtPrototype> Attacked = "ThoughtAttacked";
    private static readonly ProtoId<ThoughtPrototype> SawViolence = "ThoughtSawViolence";

    private static readonly string[] Insults =
    {
        "Do your job for once.",
        "You know nobody likes you, right?",
        "What is that smell? Oh. It's you.",
        "Get out of my way.",
        "You're useless, you know that?",
        "Ugh. You again.",
        "Nice work. Said nobody, ever.",
        "I've met airlocks with more personality than you.",
        "Why are you even here?",
    };

    private static readonly string[] Mutters =
    {
        "Why do I even bother...",
        "Nobody appreciates anything I do here.",
        "This whole station is a dump.",
        "I'm not doing a thing until I feel like it.",
        "Stupid job. Stupid station.",
    };

    private static readonly string[] PanicLines = { "Get away from me!", "I have to get out, I have to get out...", "We're all going to die in here!" };
    private static readonly string[] BerserkLines = { "Come here!", "This is YOUR fault!", "Stay down!", "I'll kill you!" };

    private static readonly string[] DazeEmotes = { "stares blankly into space.", "mumbles something nobody can make out.", "looks around like they've forgotten where they are." };
    private static readonly string[] CryEmotes = { "sobs.", "cries quietly.", "buries their face in their hands." };
    private static readonly string[] HideEmotes = { "hugs their knees.", "sighs heavily.", "stares at the wall." };

    private readonly Dictionary<EntityUid, TimeSpan> _nextBreakAllowed = new();
    private readonly Dictionary<EntityUid, TimeSpan> _nextInspirationAllowed = new();
    private TimeSpan _nextCheck;

    public override void Initialize()
    {
        base.Initialize();
        SubscribeLocalEvent<Content.Shared.GameTicking.RoundRestartCleanupEvent>(_ =>
        {
            _nextBreakAllowed.Clear();
            _nextInspirationAllowed.Clear();
        });
    }

    public override void Update(float frameTime)
    {
        base.Update(frameTime);
        var now = _timing.CurTime;
        if (now < _nextCheck)
            return;

        _nextCheck = now + CheckEvery;

        // Breaks and inspirations that have run their course.
        var breaks = EntityQueryEnumerator<ColonyBreakdownComponent>();
        while (breaks.MoveNext(out var uid, out var brk))
        {
            if (now >= brk.Ends)
                EndBreak(uid, brk);
        }

        var inspired = EntityQueryEnumerator<ColonyInspiredComponent>();
        while (inspired.MoveNext(out var uid, out var insp))
        {
            if (now < insp.Ends)
                continue;

            RemCompDeferred<ColonyInspiredComponent>(uid);
            SetStatus(uid, string.Empty);
            ColonyAiLog.Action(EntityManager, uid, $"{Name(uid)}'s burst of inspiration wears off");
        }

        if (_ticker.RoundDuration() < NoBreaksBefore)
            return;

        var query = EntityQueryEnumerator<ColonyMoodComponent, ColonistInfoComponent>();
        while (query.MoveNext(out var uid, out var mood, out var info))
        {
            // The player's own body is theirs to run.
            if (info.IsPlayer || HasComp<ActorComponent>(uid) || _mobState.IsIncapacitated(uid))
                continue;

            if (HasComp<ColonyBreakdownComponent>(uid) || HasComp<ColonyInspiredComponent>(uid))
                continue;

            RollBreak(uid, mood.Mood, now);
            RollInspiration(uid, mood.Mood, now);
        }
    }

    private void RollBreak(EntityUid uid, float mood, TimeSpan now)
    {
        if (_nextBreakAllowed.TryGetValue(uid, out var allowed) && now < allowed)
            return;

        var shift = _traits.BreakThresholdShift(uid);
        TimeSpan mtb;
        int severity;
        if (mood < ExtremeBelow + shift)
            (mtb, severity) = (ExtremeMtb, 2);
        else if (mood < MajorBelow + shift)
            (mtb, severity) = (MajorMtb, 1);
        else if (mood < MinorBelow + shift)
            (mtb, severity) = (MinorMtb, 0);
        else
            return;

        if (!_random.Prob((float) (CheckEvery / mtb)))
            return;

        StartBreak(uid, PickKind(uid, severity));
    }

    private void RollInspiration(EntityUid uid, float mood, TimeSpan now)
    {
        if (mood < InspiredAbove || _nextInspirationAllowed.TryGetValue(uid, out var allowed) && now < allowed)
            return;

        if (_random.Prob((float) (CheckEvery / InspirationMtb)))
            Inspire(uid);
    }

    private BreakKind PickKind(EntityUid uid, int severity)
    {
        // Minor: mild and harmless. Major: hurts feelings, not bodies. Extreme: catastrophic, with the odd
        // complete collapse into tears instead.
        var options = severity switch
        {
            0 => new[] { (BreakKind.Sulk, 1f), (BreakKind.Hide, 1f), (BreakKind.Daze, 1f) },
            1 => new[] { (BreakKind.Insult, 1f), (BreakKind.Cry, 1f), (BreakKind.Hide, 0.5f) },
            _ => new[] { (BreakKind.Berserk, 1f), (BreakKind.Sabotage, 1f), (BreakKind.Panic, 1f), (BreakKind.Cry, 0.4f) },
        };

        var weights = options.Select(o => o.Item2 * _traits.BreakWeight(uid, o.Item1.ToString())).ToArray();
        var total = weights.Sum();
        if (total <= 0f)
            return options[0].Item1;

        var roll = _random.NextFloat(total);
        for (var i = 0; i < options.Length; i++)
        {
            roll -= weights[i];
            if (roll <= 0f)
                return options[i].Item1;
        }

        return options[^1].Item1;
    }

    /// <summary>Starts a mental break (also used by the colonybreak command).</summary>
    public void StartBreak(EntityUid uid, BreakKind kind)
    {
        RemComp<ColonyInspiredComponent>(uid);
        var brk = EnsureComp<ColonyBreakdownComponent>(uid);
        brk.Kind = kind;
        brk.Insulted.Clear();
        brk.Attacked.Clear();
        brk.Sabotaged.Clear();
        var minutes = kind switch
        {
            BreakKind.Berserk => _random.NextFloat(1.5f, 2.5f),
            BreakKind.Sabotage => _random.NextFloat(2.5f, 3.5f),
            BreakKind.Panic => _random.NextFloat(1.5f, 2f),
            BreakKind.Insult => _random.NextFloat(2f, 3f),
            BreakKind.Cry => _random.NextFloat(2.5f, 4f),
            BreakKind.Hide => _random.NextFloat(2.5f, 4f),
            _ => _random.NextFloat(2f, 3f),
        };
        brk.Ends = _timing.CurTime + TimeSpan.FromMinutes(minutes);
        _nextBreakAllowed[uid] = brk.Ends + BreakCooldown;

        var name = Name(uid);
        var (status, log) = kind switch
        {
            BreakKind.Sulk => ("Mental break: sulking", $"{name} has had enough and storms off to sulk (mental break)"),
            BreakKind.Hide => ("Mental break: hiding", $"{name} can't face anyone right now and goes off to hide (mental break)"),
            BreakKind.Insult => ("Mental break: insulting spree", $"{name} snaps and starts lashing out at people (mental break)"),
            BreakKind.Daze => ("Mental break: wandering in a daze", $"{name} goes quiet and starts wandering in a daze (mental break)"),
            BreakKind.Berserk => ("CATASTROPHIC BREAK: berserk", $"{name} snaps completely and goes berserk, attacking anyone in reach (catastrophic break)"),
            BreakKind.Sabotage => ("CATASTROPHIC BREAK: sabotage", $"{name} decides the station can burn and sets out to wreck it (catastrophic break)"),
            BreakKind.Panic => ("CATASTROPHIC BREAK: blind panic", $"{name} panics and runs blindly, not caring where (catastrophic break)"),
            _ => ("Mental break: crying", $"{name} breaks down in tears (mental break)"),
        };
        SetStatus(uid, status);
        ColonyAiLog.Action(EntityManager, uid, log);
        Log.Info($"{ToPrettyString(uid)} mental break: {kind} for {minutes:0.0} min");

        switch (kind)
        {
            case BreakKind.Sulk: Say(uid, "Forget it. I'm done for a bit."); break;
            case BreakKind.Hide: Say(uid, "I need to get away from everyone."); break;
            case BreakKind.Daze: Emote(uid, "goes quiet and glassy-eyed."); break;
            case BreakKind.Cry: Emote(uid, "breaks down in tears."); break;
            case BreakKind.Berserk: Say(uid, "I've had it with ALL of you!!"); break;
            case BreakKind.Sabotage: Say(uid, "Fine. Let's see how this place runs without me."); break;
            case BreakKind.Panic: Say(uid, "I can't breathe in here, I have to get OUT!"); break;
        }

        // Whatever they were doing is dropped; engineers let the team know.
        _duties.OnMentalBreak(uid, kind);

        // Seeing someone fall apart isn't nice.
        foreach (var other in _lookup.GetEntitiesInRange<ColonyMoodComponent>(Transform(uid).Coordinates, 7f))
        {
            if (other.Owner != uid)
                _mood.AddThought(other.AsNullable(), kind == BreakKind.Berserk ? SawViolence : SawBreakdown);
        }
    }

    private void EndBreak(EntityUid uid, ColonyBreakdownComponent brk)
    {
        RemCompDeferred<ColonyBreakdownComponent>(uid);
        SetStatus(uid, string.Empty);
        _mood.AddThought(uid, Catharsis);
        ColonyAiLog.Action(EntityManager, uid, $"{Name(uid)} pulls themselves together");
        Log.Info($"{ToPrettyString(uid)} mental break over ({brk.Kind})");
        _duties.OnBreakOver(uid);
    }

    /// <summary>Struck by inspiration: works fast for a few minutes (also used by the colonyinspire command).</summary>
    public void Inspire(EntityUid uid)
    {
        var insp = EnsureComp<ColonyInspiredComponent>(uid);
        insp.Ends = _timing.CurTime + TimeSpan.FromMinutes(4);
        _nextInspirationAllowed[uid] = insp.Ends + InspirationCooldown;
        _mood.AddThought(uid, Inspired);
        SetStatus(uid, "Inspired: working twice as hard");
        ColonyAiLog.Action(EntityManager, uid, $"{Name(uid)} is struck by inspiration and throws themselves into their work");
        Log.Info($"{ToPrettyString(uid)} is inspired");
    }

    /// <summary>
    /// Unhappy colonists are sloppy: sometimes they fumble a job and have to start it again. Called once per task.
    /// </summary>
    public bool RollFumble(EntityUid uid)
    {
        if (!TryComp(uid, out ColonyMoodComponent? mood) || mood.Mood >= 30f)
            return false;

        var chance = Math.Min(0.4f, (30f - mood.Mood) / 60f);
        if (!_random.Prob(chance))
            return false;

        _mood.AddThought(uid, Fumbled);
        string[] lines = { "fumbles it and has to start over", "drops what they're holding and swears", "loses their place and starts again" };
        ColonyAiLog.Action(EntityManager, uid, $"{Name(uid)} {_random.Pick(lines)}");
        return true;
    }

    // ------------------------------------------------------------------ what they do during a break (called by the AI)

    /// <summary>A bit of sulking, hiding, crying or dazed wandering: something to say or do now and then.</summary>
    public void Act(EntityUid uid, ColonyBreakdownComponent brk)
    {
        switch (brk.Kind)
        {
            case BreakKind.Panic: Say(uid, _random.Pick(PanicLines)); break;
            case BreakKind.Sulk: Say(uid, _random.Pick(Mutters)); break;
            case BreakKind.Daze: Emote(uid, _random.Pick(DazeEmotes)); break;
            case BreakKind.Cry: Emote(uid, _random.Pick(CryEmotes)); break;
            case BreakKind.Hide: Emote(uid, _random.Pick(HideEmotes)); break;
        }
    }

    /// <summary>The insulting spree: says something nasty to them, and it stings.</summary>
    public void InsultSomeone(EntityUid uid, ColonyBreakdownComponent brk, EntityUid victim)
    {
        var first = Name(victim).Split(' ')[0];
        Say(uid, $"{first}. {_random.Pick(Insults)}");
        _mood.AddThought(victim, Insulted);
        brk.Insulted.Add(victim);
        ColonyAiLog.Action(EntityManager, victim, $"{Name(victim)} is hurt by what {Name(uid)} said");

        // Three people is enough to get it out of their system.
        if (brk.Insulted.Count >= 3)
            brk.Ends = _timing.CurTime;
    }

    /// <summary>Berserk: they go for someone. It hurts in more ways than one.</summary>
    public void BeginAttack(EntityUid uid, ColonyBreakdownComponent brk, EntityUid victim)
    {
        Say(uid, $"{Name(victim).Split(' ')[0]}! {_random.Pick(BerserkLines)}");
        if (!brk.Attacked.Add(victim))
            return;

        _mood.AddThought(victim, Attacked);
        ColonyAiLog.Action(EntityManager, victim, $"{Name(uid)} attacks {Name(victim)}!");
        Log.Info($"{ToPrettyString(uid)} (berserk) attacks {ToPrettyString(victim)}");
    }

    /// <summary>
    /// Sabotage, using the real machines: an APC's breaker gets flipped off (the room goes dark), or the AME's
    /// injection gets cranked well past safe (it starts tearing itself apart). Smashing is done by the AI with fists.
    /// </summary>
    public void Sabotage(EntityUid uid, ColonyBreakdownComponent brk, EntityUid target, string action)
    {
        brk.Sabotaged.Add(target);
        var name = Name(uid);
        switch (action)
        {
            case "apc" when TryComp(target, out Content.Server.Power.Components.ApcComponent? apc) && apc.MainBreakerEnabled:
                _apc.ApcToggleBreaker(target, apc, user: uid);
                Emote(uid, "yanks the APC's breaker down.");
                ColonyAiLog.Action(EntityManager, uid, $"{name} flips the breaker off on the {Name(target)}. The lights go out");
                break;
            case "ame" when TryComp(target, out Content.Server.Ame.Components.AmeControllerComponent? ame):
                var amount = Math.Max(ame.InjectionAmount, 2) + 6;
                _ame.SetInjectionAmount(target, amount, uid, ame);
                if (!ame.Injecting)
                    _ame.SetInjecting(target, true, uid, ame);
                Emote(uid, "cranks the AME's injection dial all the way up.");
                ColonyAiLog.Action(EntityManager, uid, $"{name} cranks the AME's injection up to {amount}. It starts to overload");
                break;
            case "smash":
                ColonyAiLog.Action(EntityManager, uid, $"{name} starts smashing up the {Name(target)}");
                break;
        }

        // Done enough damage to get it out of their system.
        if (brk.Sabotaged.Count >= 4)
            brk.Ends = _timing.CurTime;
    }

    private void SetStatus(EntityUid uid, string status)
    {
        if (!TryComp(uid, out ColonistInfoComponent? info) || info.Status == status)
            return;

        info.Status = status;
        Dirty(uid, info);
    }

    private void Say(EntityUid uid, string text) =>
        _chat.TrySendInGameICMessage(uid, text, InGameICChatType.Speak, false, ignoreActionBlocker: true);

    private void Emote(EntityUid uid, string text) =>
        _chat.TrySendInGameICMessage(uid, text, InGameICChatType.Emote, false, ignoreActionBlocker: true);
}
