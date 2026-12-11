using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;

namespace Robust.Shared.Physics.Components;

/// <summary>
/// Defines a separate Box2D plane for this entity and its descendants. Its world origin and orientation
/// embed the plane in 3D space. Entities without a plane ancestor belong to their map's default plane.
/// </summary>
[RegisterComponent, NetworkedComponent]
public sealed partial class PhysicsPlaneComponent : Component;

internal readonly record struct PhysicsPlaneChangedEvent(EntityUid Plane, bool Active);

