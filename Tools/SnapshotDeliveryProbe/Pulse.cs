using System;
using Robust.Shared.GameObjects;
using Robust.Shared.Serialization;

namespace Content.SnapshotProbe;

[Serializable, NetSerializable]
public sealed class ProbePulse : EntityEventArgs;
