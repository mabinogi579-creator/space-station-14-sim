using Robust.Shared.Serialization;

namespace Content.Shared._Colony.Overseer;

/// <summary>Sent by the client: "put me in a body right where my ghost is" (reusing my body if I have one).</summary>
[Serializable, NetSerializable]
public sealed class ColonyDropInRequest : EntityEventArgs;

/// <summary>Sent by the client: "leave my body where it is and float out as a ghost".</summary>
[Serializable, NetSerializable]
public sealed class ColonyPopOutRequest : EntityEventArgs;
