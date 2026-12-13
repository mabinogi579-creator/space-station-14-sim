using System.Linq;
using Content.Server.Ame.Components;
using Content.Server.Chat.Systems;
using Content.Server._Colony.Ai;
using Content.Shared.Ame.Components;
using Content.Shared.Chat;
using Content.Shared.Movement.Pulling.Components;
using Robust.Shared.Map.Components;

namespace Content.Server._Colony.Work;

/// <summary>
/// The engineering lead (the Chief Engineer, or the most senior engineer if there isn't one). When the engine
/// isn't running and work has stalled, or a task keeps failing, they come and look, work out what's wrong, and
/// sort it out: they give named engineers orders (out loud nearby, over the engineering radio otherwise),
/// hand failing tasks to someone else, and clear jams (like shielding built around a controller that was
/// still being moved, which gets welded off and rebuilt once the controller is in place).
/// </summary>
public sealed partial class ColonyDutySystem
{
    [Dependency] private ChatSystem _chat = default!;

    /// <summary>When the AME last moved forward (any AME task done).</summary>
    private TimeSpan _lastAmeProgress;

    /// <summary>How many times each task has failed in a row.</summary>
    private readonly Dictionary<string, int> _failures = new();

    /// <summary>Shielding the lead wants welded off for now (it's in the way).</summary>
    private readonly HashSet<EntityUid> _toClear = new();

    /// <summary>Who the lead is sending to inspect, and when they may next be sent.</summary>
    private EntityUid _inspector;
    private TimeSpan _nextInspection;

    /// <summary>How long without progress before the lead comes to look.</summary>
    private static readonly TimeSpan StallTime = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Tasks that really move the engine forward. Fetching things or grabbing the controller don't count: someone
    /// grabbing a stuck controller over and over isn't progress.
    /// </summary>
    private static readonly DutyKind[] ProgressKinds =
    {
        DutyKind.LayFlatpack, DutyKind.ConvertFlatpack, DutyKind.WeldShield, DutyKind.FuelAme, DutyKind.EjectEmptyJar,
        DutyKind.StartAme, DutyKind.AdjustAme, DutyKind.HaulAmeController,
    };

    private void ResetLead()
    {
        _failures.Clear();
        _toClear.Clear();
        _inspector = default;
        _nextInspection = TimeSpan.Zero;
        _lastAmeProgress = TimeSpan.Zero;
        _nextMonitorCheck = TimeSpan.Zero;
        _lastBatteryLevel = -1f;
    }

    private void NoteOutcome(EntityUid who, Duty duty, bool ok)
    {
        if (ok)
        {
            // Getting hold of the controller isn't the same as getting it into place: those failures keep counting
            // until it's actually bolted down.
            if (duty.Key != "amectl" || duty.Kind == DutyKind.HaulAmeController)
                _failures.Remove(duty.Key);

            if (ProgressKinds.Contains(duty.Kind))
                _lastAmeProgress = _timing.CurTime;
            return;
        }

        var count = _failures.GetValueOrDefault(duty.Key) + 1;
        _failures[duty.Key] = count;
        if (count == 3 && AmeRelated(duty.Kind))
            Report(who, duty);
    }

    private static bool AmeRelated(DutyKind kind) => kind is not (DutyKind.AlignSolars or DutyKind.StowTools
        or DutyKind.InspectAme or DutyKind.ReadPowerMonitor or DutyKind.CheckAme);

    // ------------------------------------------------------------------ deciding to step in

    /// <summary>
    /// The lead doesn't magically know the engine is in trouble. They find out two ways: reading the station's
    /// power monitor on their rounds (see MonitorDuty), or an engineer radioing in that they're stuck (see Report).
    /// </summary>
    private void Supervise(TimeSpan now)
    {
        if (_lastAmeProgress == TimeSpan.Zero)
            _lastAmeProgress = now;
    }

    /// <summary>
    /// An engineer who keeps failing at something calls it in on the engineering radio, and the lead comes to look.
    /// </summary>
    private void Report(EntityUid who, Duty duty)
    {
        var lead = Lead();
        if (lead == null || _timing.CurTime < _nextInspection)
            return;

        var what = duty.Kind switch
        {
            DutyKind.GrabAmeController or DutyKind.HaulAmeController or DutyKind.UnboltAmeController =>
                "I can't get the AME controller onto the wire, it's stuck",
            DutyKind.LayFlatpack or DutyKind.FetchItem => "I can't get a flatpack where it needs to go",
            DutyKind.ConvertFlatpack => "I can't get to one of the AME flatpacks to unpack it",
            DutyKind.WeldShield => "I can't get that shielding off",
            DutyKind.FuelAme or DutyKind.EjectEmptyJar => "I can't get the fuel sorted on the AME",
            _ => $"I'm stuck on the {duty.Kind}",
        };

        if (lead.Value != who)
        {
            Radio(who, $"report-{duty.Key}", $"{LeadCall(lead.Value)}, {what}.", 60f);
            Radio(lead.Value, "report-ack", "Copy, I'm coming to take a look.", 30f, delay: 3f);
        }
        else
        {
            Think(who, $"report{duty.Key}", $"{Name(who)} can't get it to work and decides to look over the whole setup");
        }

        _inspector = lead.Value;
        _nextInspection = _timing.CurTime + TimeSpan.FromSeconds(75);
        Log.Info($"{ToPrettyString(who)} reports a problem ({duty.Kind}); {ToPrettyString(lead.Value)} will inspect");
    }

    /// <summary>The Chief Engineer if there is one, otherwise the engineer who's been here longest.</summary>
    private EntityUid? Lead()
    {
        EntityUid? best = null;
        var bestRank = int.MaxValue;
        var query = EntityQueryEnumerator<ColonyWorkComponent>();
        while (query.MoveNext(out var uid, out var work))
        {
            if (work.Job is not { } job || !EngineeringJobs.Contains(job))
                continue;

            // Someone falling apart isn't in a state to lead: the next most senior steps up.
            var rank = (job == "ChiefEngineer" ? 0 : 1) + (HasComp<Content.Server._Colony.Mood.ColonyBreakdownComponent>(uid) ? 10 : 0);
            if (rank < bestRank || rank == bestRank && best != null && uid.Id < best.Value.Id)
            {
                bestRank = rank;
                best = uid;
            }
        }

        return best;
    }

    private Duty? InspectionDuty(EntityUid who, EntityUid station)
    {
        if (who != _inspector)
            return MonitorDuty(who, station);

        var controller = FindOnStation<AmeControllerComponent>(station);
        if (controller == null)
        {
            _inspector = default;
            return null;
        }

        var title = TryComp(who, out ColonyWorkComponent? work) && work.Job == "ChiefEngineer" ? "the Chief Engineer" : "the senior engineer";
        return new Duty
        {
            Kind = DutyKind.InspectAme,
            Target = controller.Value,
            Spot = Transform(controller.Value).Coordinates,
            Range = 2.5f,
            Duration = 3f,
            Key = "inspect",
            Note = $"{Name(who)}, {title}, heads down to the AME room to see what's going on",
        };
    }

    // ------------------------------------------------------------------ rounds: the power monitor

    private TimeSpan _nextMonitorCheck;
    private float _lastBatteryLevel = -1f;

    /// <summary>How often the lead reads the power monitor.</summary>
    private static readonly TimeSpan MonitorEvery = TimeSpan.FromMinutes(3);

    /// <summary>Every few minutes the lead goes to a power monitoring console and reads it.</summary>
    private Duty? MonitorDuty(EntityUid who, EntityUid station)
    {
        if (who != Lead())
            return null;

        var now = _timing.CurTime;
        if (_nextMonitorCheck == TimeSpan.Zero)
            _nextMonitorCheck = now + TimeSpan.FromSeconds(90); // settle in first

        if (now < _nextMonitorCheck || IsClaimedByOther("monitor", who))
            return null;

        var here = _transform.GetWorldPosition(who);
        EntityUid? best = null;
        var bestDist = float.MaxValue;
        var query = EntityQueryEnumerator<Content.Shared.Power.PowerMonitoringConsoleComponent, TransformComponent>();
        while (query.MoveNext(out var uid, out _, out var xform))
        {
            if (_station.GetOwningStation(uid, xform) != station)
                continue;

            var dist = (_transform.GetWorldPosition(xform) - here).Length();
            if (dist < bestDist)
            {
                bestDist = dist;
                best = uid;
            }
        }

        if (best == null)
            return null;

        _nextMonitorCheck = now + MonitorEvery;
        Claim("monitor", who, 120);
        return new Duty
        {
            Kind = DutyKind.ReadPowerMonitor, Target = best.Value, Spot = Transform(best.Value).Coordinates,
            Range = 1.4f, Duration = 4f, Key = "monitor",
        };
    }

    /// <summary>
    /// Reads the power monitor like a player would: what the antimatter engine is putting out, and whether the
    /// station's batteries (SMES) are filling up or running down. If the engine isn't supplying anything, they go
    /// and see why.
    /// </summary>
    private void ReadMonitor(EntityUid who)
    {
        var name = Name(who);
        var ameText = "no antimatter engine on the network";
        var amePowered = false;
        var ameSupply = 0f;
        var controllers = EntityQueryEnumerator<AmeControllerComponent>();
        if (controllers.MoveNext(out var ctl, out _))
        {
            var supply = TryComp(ctl, out Content.Server.Power.Components.PowerSupplierComponent? sup) ? sup.MaxSupply : 0f;
            amePowered = supply > 0;
            ameSupply = supply;
            ameText = amePowered ? $"the antimatter engine is putting out {supply / 1000f:0} kW" : "the antimatter engine isn't supplying anything";
        }

        // The station's big batteries.
        float total = 0, count = 0;
        var batteries = EntityQueryEnumerator<Content.Shared.Power.Components.BatteryComponent, MetaDataComponent>();
        var batterySys = EntityManager.System<Content.Shared.Power.EntitySystems.SharedBatterySystem>();
        while (batteries.MoveNext(out var uid, out var battery, out var meta))
        {
            if (meta.EntityPrototype?.ID.Contains("SMES", StringComparison.OrdinalIgnoreCase) != true)
                continue;

            total += batterySys.GetChargeLevel((uid, battery));
            count++;
        }

        var level = count > 0 ? total / count : -1f;
        var trend = level < 0 ? "" :
            _lastBatteryLevel < 0 ? $", the batteries are at {level * 100:0}%" :
            level > _lastBatteryLevel + 0.005f ? $", the batteries are charging ({level * 100:0}%)" :
            level < _lastBatteryLevel - 0.005f ? $", the batteries are running down ({level * 100:0}%)" :
            $", the batteries are holding at {level * 100:0}%";
        _lastBatteryLevel = level;

        ReadApcs(who);
        ReadSolars(who);
        ReadDemand(who, level);

        if (amePowered)
        {
            Think(who, "monitor-ok", $"{name} checks the power monitor: {ameText}{trend}");
            SawAmeRunning(who, ameSupply, "the power monitor");
            if (trend.Contains("running down"))
                Radio(who, "monitor-drain", $"Power monitor shows the batteries running down{trend[trend.IndexOf('(')..].Insert(0, " ")}. Something's drawing more than we make.", 600f);
            return;
        }

        Think(who, "monitor-bad", $"{name} checks the power monitor: {ameText}{trend}. Time to go and see why");
        if (_ameEverRan)
            RaiseAlarm(who, "monitor", "the power monitor shows nothing coming from the AME", "I'm heading down to check on it.");
        else
        {
            Radio(who, "monitor-build", "Power monitor shows the AME isn't up yet. How's it coming along down there?", 300f);
            var builder = _active.FirstOrDefault(a => a.Key != who && AmeRelated(a.Value.Duty.Kind)).Key;
            if (builder.IsValid())
                Radio(builder, "monitor-build-reply", $"Working on it, {LeadCall(who)}. Should have it running soon.", 300f, delay: 4f);
        }
        _inspector = who;
        _nextInspection = _timing.CurTime + TimeSpan.FromSeconds(75);
    }

    // ------------------------------------------------------------------ looking and sorting it out

    /// <summary>The lead looks the engine over, says what's wrong, and gives orders to fix it.</summary>
    private void Inspect(EntityUid lead, EntityUid ctl)
    {
        _inspector = default;
        var name = Name(lead);
        if (!TryComp(ctl, out AmeControllerComponent? ame) || AmeLayoutFor(ctl) is not { } layout)
        {
            Think(lead, "lead-noplan", $"{name} looks the AME room over but can't work out where the engine should go");
            return;
        }

        var xform = Transform(ctl);
        if (xform.GridUid is not { } grid || !TryComp(grid, out MapGridComponent? gridComp))
            return;

        var findings = new List<string>();
        var ctlTile = _map.TileIndicesFor(grid, gridComp, xform.Coordinates);
        var inPlace = xform.Anchored && ctlTile == layout.ControllerTile;

        // 1. Is the controller where it belongs?
        if (!inPlace)
        {
            var boxedIn = new List<EntityUid>();
            var query = EntityQueryEnumerator<AmeShieldComponent, TransformComponent>();
            while (query.MoveNext(out var uid, out _, out var sx))
            {
                if (sx.GridUid != grid || !sx.Anchored)
                    continue;

                var t = _map.TileIndicesFor(grid, gridComp, sx.Coordinates);
                var nearController = Math.Abs(t.X - ctlTile.X) <= 1 && Math.Abs(t.Y - ctlTile.Y) <= 1;
                var nextToTarget = (t - layout.ControllerTile).Length <= 1;
                if (nearController || nextToTarget)
                    boxedIn.Add(uid);
            }

            if (!xform.Anchored && !_pulling.IsPulled(ctl) && boxedIn.Count > 0)
            {
                // Shielding went up while the controller was still on its way: take it down, move the controller, rebuild.
                foreach (var shield in boxedIn)
                    _toClear.Add(shield);

                var welder = Assign("weld", lead, null);
                findings.Add("the controller got stuck behind shielding that went up too early");
                Order(lead, welder, $"{Name(welder)}, weld off the shielding around the AME controller so we can get it onto the wire. We'll put it back after.");
            }
            else if (xform.Anchored)
            {
                var who = Assign("amectl", lead, null);
                findings.Add("the controller is bolted down in the wrong spot");
                Order(lead, who, $"{Name(who)}, unbolt the AME controller and wrench it down on the high-voltage wire next to the shielding.");
            }
            else if (!_pulling.IsPulled(ctl))
            {
                var who = Assign("amectl", lead, null);
                findings.Add("nobody has moved the controller onto the wire");
                Order(lead, who, $"{Name(who)}, pull the AME controller onto the high-voltage wire and wrench it down.");
            }
        }

        // 2. The shielding.
        var missingTiles = layout.Square.Where(t => !HasShield(grid, t)).ToList();
        var missing = missingTiles.Count;
        var boxed = missingTiles.Where(t => OpenSides(grid, gridComp, t, layout, missingTiles) == 0).ToList();
        if (boxed.Count > 0)
        {
            Vector2i[] dirs = { new(0, 1), new(0, -1), new(1, 0), new(-1, 0) };
            foreach (var gap in boxed)
            {
                var way = dirs.Select(d => gap + d).Where(n => layout.Square.Contains(n) && HasShield(grid, n)).FirstOrDefault();
                if (ShieldAt(grid, gridComp, way) is { } shield)
                    _toClear.Add(shield);
            }

            var welder = Assign("weld", lead, null);
            findings.Add($"{boxed.Count} gap{(boxed.Count == 1 ? " in the shielding is" : "s in the shielding are")} walled in where nobody can reach");
            Order(lead, welder, $"{Name(welder)}, weld off a piece of shielding next to that gap so we can get a flatpack in there, then put it back.");
        }
        else if (missing > 0 && inPlace)
        {
            var unlaid = layout.Square.Count(t => !HasShield(grid, t) && FlatpackOn(grid, gridComp, t) == null);
            var who = Assign(unlaid > 0 ? "lay" : "convert", lead, null);
            findings.Add(unlaid > 0 ? $"{unlaid} flatpack{(unlaid == 1 ? " is" : "s are")} still to be laid out" : $"{missing} flatpack{(missing == 1 ? "" : "s")} still need the multitool");
            Order(lead, who, unlaid > 0
                ? $"{Name(who)}, get the rest of the AME flatpacks laid out."
                : $"{Name(who)}, grab your multitool and finish the shielding.");
        }

        // 3. Running properly?
        if (inPlace && missing == 0)
        {
            var (cores, supply, _) = AmeReading(ctl, ame);
            if (cores == 0)
            {
                findings.Add("the controller doesn't see a core, so the layout needs rethinking");
                _ameLayouts.Remove(ctl);
            }
            else if (ame.FuelSlot.Item == null)
            {
                var who = Assign("ame", lead, null);
                findings.Add("there's no fuel in it");
                Order(lead, who, $"{Name(who)}, load a fuel jar into the AME.");
            }
            else if (!ame.Injecting || ame.InjectionAmount != cores * 2)
            {
                var who = Assign("ame", lead, null);
                findings.Add(ame.Injecting ? $"the injection is at {ame.InjectionAmount}, it should be {cores * 2}" : "it isn't switched on");
                Order(lead, who, $"{Name(who)}, set the AME's injection to {cores * 2} and switch it on.");
            }
            else if (supply <= 0)
            {
                findings.Add("it's running but not making power, which needs a closer look");
            }
        }

        // 4. Anyone stuck on something: forget the failed attempts, so the jobs are up for grabs again.
        var stuck = _failures.Where(f => f.Value >= 3).Select(f => f.Key).ToList();
        foreach (var key in stuck)
        {
            _failures.Remove(key);
            foreach (var avoid in _avoid.Keys.Where(k => k.Item2 == key).ToList())
                _avoid.Remove(avoid);
            _claims.Remove(key);
        }

        if (stuck.Count > 0)
            findings.Add($"{stuck.Count} task{(stuck.Count == 1 ? " has" : "s have")} been failing, so they hand those to someone fresh");

        _lastAmeProgress = _timing.CurTime;
        if (findings.Count == 0)
        {
            Think(lead, "lead-fine", $"{name} looks the AME over: everything seems to be in hand");
            Radio(lead, "inspect-fine", "Had a look at the AME, it all looks in hand.", 120f);
            return;
        }

        Think(lead, $"lead-{string.Join("|", findings)}", $"{name} inspects the AME: {string.Join("; ", findings)}");
        Radio(lead, "inspect-summary", $"Had a look at the AME: {string.Join("; ", findings)}.", 60f);
    }

    /// <summary>
    /// Picks an engineer for a task: someone not busy, nearest the engine, not the lead if anyone else is free.
    /// They get the task reserved, and anything they'd given up on is forgotten.
    /// </summary>
    private EntityUid Assign(string key, EntityUid lead, EntityUid? preferred)
    {
        var who = preferred ?? PickEngineer(lead);
        foreach (var avoid in _avoid.Keys.Where(k => k.Item1 == who).ToList())
            _avoid.Remove(avoid);

        // Task families: claim the general key, so others leave it to them.
        if (key is "amectl" or "ame")
            Claim(key, who, 120);

        return who;
    }

    private EntityUid PickEngineer(EntityUid lead)
    {
        var here = _transform.GetWorldPosition(lead);
        EntityUid? best = null;
        var bestScore = float.MaxValue;
        var query = EntityQueryEnumerator<ColonyWorkComponent>();
        while (query.MoveNext(out var uid, out var work))
        {
            if (work.Job is not { } job || !EngineeringJobs.Contains(job))
                continue;

            var score = (_transform.GetWorldPosition(uid) - here).Length();
            if (_active.ContainsKey(uid))
                score += 50f; // busy
            if (uid == lead)
                score += 30f; // the lead does it themselves only if nobody else can
            if (HasComp<Content.Server._Colony.Mood.ColonyBreakdownComponent>(uid))
                score += 500f; // having a mental break

            if (score < bestScore)
            {
                bestScore = score;
                best = uid;
            }
        }

        return best ?? lead;
    }

    /// <summary>
    /// The lead says an order: out loud if the engineer is close, over the engineering radio otherwise.
    /// If the lead is giving the order to themselves, they just get on with it.
    /// </summary>
    private void Order(EntityUid lead, EntityUid to, string text)
    {
        if (to == lead)
        {
            Think(lead, $"self-{text}", $"{Name(lead)} decides to handle it personally");
            return;
        }

        var near = (_transform.GetWorldPosition(to) - _transform.GetWorldPosition(lead)).Length() < 8f;
        var message = near ? text : $":e {text}";
        _chat.TrySendInGameICMessage(lead, message, InGameICChatType.Speak, false, ignoreActionBlocker: true);
        AcknowledgeOrder(lead, to);
        Log.Info($"{ToPrettyString(lead)} orders {ToPrettyString(to)}: {text}");
    }
}
