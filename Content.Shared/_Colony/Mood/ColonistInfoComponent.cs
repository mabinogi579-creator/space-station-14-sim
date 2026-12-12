using Robust.Shared.GameStates;

namespace Content.Shared._Colony.Mood;

/// <summary>
/// A colonist's job and department, sent to the client so the colonist menu can group people by department.
/// </summary>
[RegisterComponent, NetworkedComponent, AutoGenerateComponentState]
public sealed partial class ColonistInfoComponent : Component
{
    [DataField, AutoNetworkedField]
    public string Job = string.Empty;

    [DataField, AutoNetworkedField]
    public string Department = string.Empty;

    /// <summary>Lower comes first in the menu (Command at the top).</summary>
    [DataField, AutoNetworkedField]
    public int DepartmentOrder = 99;

    /// <summary>Personality trait names, for the character window.</summary>
    [DataField, AutoNetworkedField]
    public List<string> Traits = new();

    /// <summary>What state they're in right now: "Mental break: sulking", "Inspired", or empty.</summary>
    [DataField, AutoNetworkedField]
    public string Status = string.Empty;

    /// <summary>The player's own body, not a colonist.</summary>
    [DataField, AutoNetworkedField]
    public bool IsPlayer;
}
