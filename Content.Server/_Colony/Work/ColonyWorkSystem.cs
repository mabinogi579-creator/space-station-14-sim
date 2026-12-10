using System.Linq;
using Content.Shared._Colony.Mood;
using Content.Shared.Roles;
using Content.Shared.Spawners.Components;
using Content.Shared.Station.Systems;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Server._Colony.Work;

/// <summary>
/// Where a colonist belongs while on shift: the spots in their job's department, and the machines and desks
/// near them that they stand at while "working".
/// </summary>
[RegisterComponent]
public sealed partial class ColonyWorkComponent : Component
{
    [DataField]
    public ProtoId<JobPrototype>? Job;

    /// <summary>The department's display name, for the Colony Log ("Engineering").</summary>
    [DataField]
    public string Department = string.Empty;

    /// <summary>Spots on the floor of their department (the map's job spawn points).</summary>
    [DataField]
    public List<EntityUid> Posts = new();

    /// <summary>Things near their posts to stand at: consoles, desks, machines.</summary>
    [DataField]
    public List<EntityUid> Stations = new();

    /// <summary>The last thing they worked at, so they move around instead of picking it twice in a row.</summary>
    public EntityUid LastTarget;

    /// <summary>When they last finished a stint of work, to tell "back to work" from "moving to the next desk".</summary>
    public TimeSpan LastWorked;
}

public sealed class ColonyWorkSystem : EntitySystem
{
    [Dependency] private EntityLookupSystem _lookup = default!;
    [Dependency] private StationSystem _station = default!;

    /// <summary>How far from a post a desk or machine can be and still count as part of the job.</summary>
    private const float StationRange = 7f;
    private const int MaxStations = 12;

    private static readonly string[] WorkWords =
    {
        "Computer", "Console", "Lathe", "Table", "Workbench", "Microwave", "Oven", "Grill", "Fryer", "Reagent",
        "ChemMaster", "ChemDispenser", "Dispenser", "Hydroponics", "SeedExtractor", "Biogenerator", "Smes",
        "Substation", "Scanner", "Cryo", "Cloning", "Morgue", "Bookshelf", "Easel", "Fax", "Mopbucket",
        "JanitorialTrolley", "Crate", "Anomaly", "Artifact", "Analyzer", "Generator", "Emitter",
    };

    /// <summary>Finds a colonist's department posts and desks. Call once, after they spawn.</summary>
    public void AssignPost(EntityUid colonist, ProtoId<JobPrototype> job, EntityUid station)
    {
        var comp = EnsureComp<ColonyWorkComponent>(colonist);
        comp.Job = job;
        comp.Posts.Clear();
        comp.Stations.Clear();

        var department = ProtoMan.EnumeratePrototypes<DepartmentPrototype>()
            .Where(d => d.Roles.Contains(job))
            .OrderByDescending(d => d.Primary)
            .FirstOrDefault();

        comp.Department = department != null
            ? Loc.GetString(department.Name)
            : ProtoMan.TryIndex(job, out var jobProto) ? jobProto.LocalizedName : job.ToString();

        // For the colonist menu on the client.
        var info = EnsureComp<ColonistInfoComponent>(colonist);
        info.Job = ProtoMan.TryIndex(job, out var jp) ? jp.LocalizedName : job.ToString();
        info.Department = comp.Department;
        info.DepartmentOrder = DepartmentOrder(department?.ID);
        Dirty(colonist, info);

        // Their own job's spots first; if the map has none, borrow the rest of the department's.
        comp.Posts.AddRange(FindSpawnPoints(station, j => j == job));
        if (comp.Posts.Count == 0 && department != null)
            comp.Posts.AddRange(FindSpawnPoints(station, j => department.Roles.Contains(j)));

        if (comp.Posts.Count == 0)
        {
            Log.Warning($"{ToPrettyString(colonist)} ({job}) has no department spots on this map, they will just wander.");
            return;
        }

        var found = new Dictionary<EntityUid, float>();
        var nearby = new HashSet<Entity<TransformComponent>>();
        foreach (var post in comp.Posts)
        {
            var postCoords = Transform(post).Coordinates;
            nearby.Clear();
            _lookup.GetEntitiesInRange(postCoords, StationRange, nearby);

            foreach (var e in nearby)
            {
                if (!e.Comp.Anchored || found.ContainsKey(e.Owner))
                    continue;

                var id = MetaData(e.Owner).EntityPrototype?.ID ?? string.Empty;
                if (!WorkWords.Any(w => id.Contains(w, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (!postCoords.TryDistance(EntityManager, e.Comp.Coordinates, out var dist))
                    continue;

                found[e.Owner] = dist;
            }
        }

        comp.Stations.AddRange(found.OrderBy(kv => kv.Value).Take(MaxStations).Select(kv => kv.Key));
        Log.Info($"{ToPrettyString(colonist)} works in {comp.Department}: {comp.Posts.Count} spots, {comp.Stations.Count} things to work at");
    }

    private static int DepartmentOrder(string? id) => id switch
    {
        "Command" => 0,
        "Security" => 1,
        "Engineering" => 2,
        "Medical" => 3,
        "Science" => 4,
        "Cargo" => 5,
        "Civilian" => 6,
        _ => 7,
    };

    private IEnumerable<EntityUid> FindSpawnPoints(EntityUid station, Func<ProtoId<JobPrototype>, bool> match)
    {
        var query = EntityQueryEnumerator<SpawnPointComponent>();
        while (query.MoveNext(out var uid, out var spawn))
        {
            if (spawn.SpawnType != SpawnPointType.Job || spawn.Job is not { } job || !match(job))
                continue;

            if (_station.GetOwningStation(uid) != station)
                continue;

            yield return uid;
        }
    }
}
