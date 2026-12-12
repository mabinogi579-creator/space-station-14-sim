using Robust.Shared.Prototypes;

namespace Content.Shared._Colony.Traits;

/// <summary>
/// A personality trait. Multipliers stack by multiplying: 1 changes nothing, 1.2 is 20% more, 0.8 is 20% less.
/// Add new ones in Resources/Prototypes/_Colony/Traits/traits.yml.
/// </summary>
[Prototype]
public sealed partial class ColonyTraitPrototype : IPrototype
{
    [IdDataField]
    public string ID { get; private set; } = default!;

    [DataField(required: true)]
    public string Name = string.Empty;

    [DataField]
    public string Description = string.Empty;

    /// <summary>How fast they walk.</summary>
    [DataField]
    public float WalkSpeed = 1f;

    /// <summary>How fast they run.</summary>
    [DataField]
    public float RunSpeed = 1f;

    /// <summary>How long they will wait in a line before giving up.</summary>
    [DataField]
    public float Patience = 1f;

    /// <summary>How long they take to use a machine. Smaller is quicker.</summary>
    [DataField]
    public float UseTime = 1f;

    /// <summary>Traits that cannot be had together with this one.</summary>
    /// <summary>Permanent mood change (Optimist +8, Pessimist -8). Shown as a line in the mood window.</summary>
    [DataField]
    public float MoodOffset;

    /// <summary>
    /// Moves the mental break thresholds. Positive breaks sooner (Volatile), negative holds on longer (Iron-willed).
    /// </summary>
    [DataField]
    public float BreakThreshold;

    /// <summary>How long work takes: below 1 is faster (Industrious), above 1 slower (Lazy).</summary>
    [DataField]
    public float WorkTime = 1f;

    /// <summary>How strongly particular thoughts hit them: Gourmand enjoys meals twice as much, and so on.</summary>
    [DataField]
    public Dictionary<ProtoId<Content.Shared._Colony.Mood.ThoughtPrototype>, float> Thoughts = new();

    /// <summary>Which kinds of mental break they lean towards (Sulk, Hide, Insult, Daze, Cry). 1 = normal, 0 = never.</summary>
    [DataField]
    public Dictionary<string, float> Breaks = new();

    [DataField]
    public List<ProtoId<ColonyTraitPrototype>> Conflicts = new();
}
