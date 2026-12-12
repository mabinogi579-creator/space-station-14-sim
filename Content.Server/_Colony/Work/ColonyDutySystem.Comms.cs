using System.Linq;
using Content.Server.Ame.Components;
using Content.Shared.Ame.Components;
using Content.Shared.Chat;
using Content.Shared.Mobs.Systems;

namespace Content.Server._Colony.Work;

/// <summary>
/// Engineering keeps each other in the loop over the engineering radio (":e"):
/// <list type="bullet">
/// <item>whoever spots a problem with the engine calls it in and says what they're doing about it;</item>
/// <item>repairs and maintenance (fuel, injection, moving the controller) are announced as they start;</item>
/// <item>orders get a "copy" back, and a "done" or "couldn't do it" when they're finished;</item>
/// <item>when the engine's back up, whoever sees it first says so.</item>
/// </list>
/// Everything they say comes from something they actually saw: the controller's readings, the power monitor,
/// or what a colleague told them.
/// </summary>
public sealed partial class ColonyDutySystem
{
    [Dependency] private MobStateSystem _mobState = default!;
    [Dependency] private Robust.Shared.Random.IRobustRandom _random = default!;

    /// <summary>Someone has seen the engine make power this round, so a fault now is a breakdown, not the first build.</summary>
    private bool _ameEverRan;

    /// <summary>Engineering knows the engine is down and is on it.</summary>
    private bool _ameDown;

    /// <summary>When each line was last said, team-wide, so five engineers don't all call in the same thing.</summary>
    private readonly Dictionary<string, TimeSpan> _radioSaid = new();

    /// <summary>Lines waiting to be said (replies come a moment after what they answer).</summary>
    private readonly List<(TimeSpan At, EntityUid Who, EntityUid? To, string Text)> _radioQueue = new();

    /// <summary>Engineers working on something the lead told them to do, and what it was.</summary>
    private readonly Dictionary<EntityUid, string> _ordered = new();

    private void ResetComms()
    {
        _ameEverRan = false;
        _ameDown = false;
        _radioSaid.Clear();
        _radioQueue.Clear();
        _ordered.Clear();
    }

    /// <summary>
    /// Says something on the engineering radio. If <paramref name="to"/> is close by, it's said out loud to them
    /// instead. The same <paramref name="key"/> isn't repeated by anyone for <paramref name="cooldown"/> seconds.
    /// </summary>
    private void Radio(EntityUid who, string key, string text, float cooldown = 120f, float delay = 0f, EntityUid? to = null)
    {
        var now = _timing.CurTime;
        if (_radioSaid.TryGetValue(key, out var last) && now - last < TimeSpan.FromSeconds(cooldown))
            return;

        _radioSaid[key] = now;
        _radioQueue.Add((now + TimeSpan.FromSeconds(delay), who, to, text));
    }

    private void FlushRadio(TimeSpan now)
    {
        for (var i = _radioQueue.Count - 1; i >= 0; i--)
        {
            var (at, who, to, text) = _radioQueue[i];
            if (at > now)
                continue;

            _radioQueue.RemoveAt(i);
            if (!Exists(who) || _mobState.IsIncapacitated(who))
                continue;

            var near = to is { } t && Exists(t) &&
                       (_transform.GetWorldPosition(t) - _transform.GetWorldPosition(who)).Length() < 8f;
            _chat.TrySendInGameICMessage(who, near ? text : $":e {text}", InGameICChatType.Speak, false, ignoreActionBlocker: true);
            Log.Info($"{ToPrettyString(who)} radios: {text}");
        }
    }

    /// <summary>How an engineer addresses the lead: "Chief" for the CE, otherwise their first name.</summary>
    private string LeadCall(EntityUid lead) =>
        TryComp(lead, out ColonyWorkComponent? w) && w.Job == "ChiefEngineer" ? "Chief" : Name(lead).Split(' ')[0];

    /// <summary>
    /// Someone has found the engine in trouble. The first to notice raises it ("Heads up, ..."); after that, new
    /// findings are passed on as updates. The lead acknowledges the first call.
    /// </summary>
    private void RaiseAlarm(EntityUid who, string key, string problem, string plan)
    {
        if (!_ameDown)
        {
            _ameDown = true;
            Radio(who, $"alarm-{key}", $"Heads up, {problem}. {plan}", 180f);

            if (Lead() is { } lead && lead != who)
                Radio(lead, "alarm-ack", "Copy that. Keep me posted.", 60f, delay: 3f);
            return;
        }

        Radio(who, $"alarm-{key}", $"Update: {problem}. {plan}", 180f);
    }

    /// <summary>The engine is making power again (someone read it off the controller or the monitor).</summary>
    private void SawAmeRunning(EntityUid who, float supply, string where)
    {
        var kw = supply / 1000f;
        if (_ameDown)
        {
            _ameDown = false;
            Radio(who, "ame-backup", $"AME's back up, {where} reads {kw:0} kW. Good work, everyone.", 60f);
        }
        else if (!_ameEverRan)
        {
            Radio(who, "ame-online", $"AME's online, {where} reads {kw:0} kW.", 600f);
        }

        _ameEverRan = true;
    }

    /// <summary>When an engineer sets off on a task: call out repairs and maintenance so everyone knows.</summary>
    private void AnnounceStart(EntityUid who, Duty duty)
    {
        if (duty.Target == default && duty.Kind is not (DutyKind.SuitUp or DutyKind.SuitDown))
            return;

        switch (duty.Kind)
        {
            case DutyKind.WeldShield:
                Radio(who, "weld", _ameEverRan
                    ? "Welding off some AME shielding to get at the problem, it'll go back up after."
                    : "Taking a piece of AME shielding off with the welder, it's in the way.", 90f);
                break;
            case DutyKind.UnboltAmeController:
                if (_ameEverRan)
                    RaiseAlarm(who, "ctl-wrong", "the AME controller's bolted down in the wrong spot", "I'm unbolting it to move it.");
                else
                    Radio(who, "unbolt", "Unbolting the AME controller, it needs to go on the high-voltage wire.", 120f);
                break;
            case DutyKind.HaulAmeController:
                if (_ameEverRan && !_ameDown)
                    RaiseAlarm(who, "ctl-loose", "the AME controller's come loose", "I'm putting it back on the wire.");
                else
                    Radio(who, "haul", "Moving the AME controller onto the wire.", 120f);
                break;
            case DutyKind.EjectEmptyJar:
                if (_ameEverRan)
                    RaiseAlarm(who, "jar-empty", "the AME's fuel jar is empty and it's stopped", "I'm swapping in a fresh one.");
                else
                    Radio(who, "eject", "Pulling the empty jar out of the AME.", 120f);
                break;
            case DutyKind.FetchItem when ProtoOf(duty.Target) == AmeJarProto:
                if (_ameDown)
                    Radio(who, "jar-fetch", "Grabbing a fresh fuel jar for the AME.", 120f);
                else if (_ameEverRan)
                    RaiseAlarm(who, "jar-missing", "there's no fuel jar in the AME", "I'm grabbing one.");
                break;
            case DutyKind.FuelAme:
                Radio(who, "fuel", "Loading a fuel jar into the AME.", 120f);
                break;
            case DutyKind.SuitUp:
                Radio(who, $"suitup-{who}", "Suiting up. Heading out to wire the solars.", 300f);
                break;
            case DutyKind.SuitDown:
                Radio(who, $"suitdown-{who}", "Back inside.", 300f);
                break;
            case DutyKind.StartAme:
                if (_ameDown)
                    Radio(who, "start", "Starting the AME back up.", 120f);
                else if (_ameEverRan)
                    RaiseAlarm(who, "ame-off", "the AME's switched off", "I'm starting it back up.");
                else
                    Radio(who, "start", "AME's built and fuelled, starting it up.", 300f);
                break;
            case DutyKind.AdjustAme:
                if (TryComp(duty.Target, out AmeControllerComponent? ame))
                {
                    var (cores, _, _) = AmeReading(duty.Target, ame);
                    if (ame.InjectionAmount > cores * 2)
                        RaiseAlarm(who, "overload", $"the AME's injecting {ame.InjectionAmount}, that's over the safe {cores * 2} and it'll overheat", "I'm turning it down.");
                    else
                        Radio(who, "adjust", $"AME injection's at {ame.InjectionAmount}, bringing it up to the safe {cores * 2}.", 120f);
                }
                break;
        }
    }

    /// <summary>When a task ends: report back on orders, and say when an important step is done.</summary>
    private void AnnounceEnd(EntityUid who, Duty duty, bool ok)
    {
        if (ok)
        {
            switch (duty.Kind)
            {
                case DutyKind.HaulAmeController:
                    Radio(who, "haul-done", "AME controller's bolted down on the wire.", 60f);
                    break;
                case DutyKind.FuelAme:
                    Radio(who, "fuel-done", "Fuel jar's in.", 60f);
                    break;
                case DutyKind.StartAme when TryComp(duty.Target, out AmeControllerComponent? ame):
                    Radio(who, "start-done", $"AME's injecting at {ame.InjectionAmount}. I'll check the reading in a minute.", 60f);
                    break;
            }
        }

        if (!_ordered.TryGetValue(who, out _) || !AmeRelated(duty.Kind))
            return;

        // An ordered task that went fine: report back once it's actually done (not just after fetching a tool).
        if (ok && duty.Kind is DutyKind.FetchItem or DutyKind.OpenCrate)
            return;

        _ordered.Remove(who);
        if (Lead() is not { } lead || lead == who)
            return;

        Radio(who, $"orderdone-{who}", ok ? $"{LeadCall(lead)}, that's done." : $"{LeadCall(lead)}, I couldn't get that done.", 20f, delay: 1f, to: lead);
    }

    /// <summary>An engineer got an order: they say "copy" and it's tracked until they report back.</summary>
    private void AcknowledgeOrder(EntityUid lead, EntityUid to)
    {
        _ordered[to] = "order";
        string[] replies = { "Copy, on it.", "On it.", "Got it, heading there now.", "Copy that." };
        Radio(to, $"orderack-{to}", replies[_random.Next(replies.Length)], 10f, delay: 2f, to: lead);
    }

    /// <summary>What the engineer sees when they check the engine on their rounds.</summary>
    private void AnnounceCheck(EntityUid who, EntityUid ctl, AmeControllerComponent ame, int cores, float supply)
    {
        if (!ame.Injecting || cores == 0)
        {
            RaiseAlarm(who, "notrunning", "the AME isn't running", "Looking into it.");
            return;
        }

        if (supply <= 0)
            return; // the reading lags a few seconds behind; next check

        SawAmeRunning(who, supply, "the controller");

        if (ame.FuelSlot.Item is { } jar && TryComp(jar, out AmeFuelContainerComponent? fuel) && fuel.FuelAmount * 4 < fuel.FuelCapacity)
        {
            Radio(who, "fuel-low", $"AME fuel's getting low, {fuel.FuelAmount} left in the jar. We'll need a fresh one soon.", 300f);
            return;
        }

        // Routine maintenance update, not too often.
        Radio(who, "ame-routine", $"AME check: running fine, {supply / 1000f:0} kW.", 600f);
    }
}

public sealed partial class ColonyDutySystem
{
    /// <summary>
    /// A colonist has a mental break: whatever task they had is dropped (nobody else waits on it), and an engineer
    /// lets the team know they're out. If it's the lead, the next most senior engineer takes over.
    /// </summary>
    public void OnMentalBreak(EntityUid who, Content.Server._Colony.Mood.BreakKind kind)
    {
        if (_active.Remove(who, out var current))
            ReleaseFor(current.Duty);
        foreach (var claim in _claims.Where(c => c.Value.Who == who).Select(c => c.Key).ToList())
            _claims.Remove(claim);
        _ordered.Remove(who);
        if (_inspector == who)
            _inspector = default;

        if (!TryComp(who, out ColonyWorkComponent? work) || work.Job is not { } job || !EngineeringJobs.Contains(job))
            return;

        if (kind is Content.Server._Colony.Mood.BreakKind.Sulk or Content.Server._Colony.Mood.BreakKind.Hide)
            Radio(who, $"break-{who}", "I can't do this right now. Someone cover for me.", 300f);

        // Someone notices they're gone (they'd hear it on the radio, or see it).
        if (Lead() is { } lead && lead != who)
            Radio(lead, $"break-ack-{who}", $"{Name(who).Split(' ')[0]}'s out of action for a bit. Everyone pick up the slack.", 300f, delay: 4f);
    }

    /// <summary>They're back after a mental break.</summary>
    public void OnBreakOver(EntityUid who)
    {
        if (TryComp(who, out ColonyWorkComponent? work) && work.Job is { } job && EngineeringJobs.Contains(job))
            Radio(who, $"break-over-{who}", "Sorry about that. I'm back.", 300f);
    }
}
