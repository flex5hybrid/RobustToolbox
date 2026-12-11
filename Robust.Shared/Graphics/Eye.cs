#nullable enable

using System.Numerics;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.ViewVariables;

namespace Robust.Shared.Graphics
{
    /// <inheritdoc />
    [Virtual]
    public class Eye : IEye
    {
        private Vector2 _scale = Vector2.One / 2f;
        private Angle _rotation = Angle.Zero;
        private MapCoordinates _coords;

        public EntityUid? PhysicsPlane { get; set; }
        public PhysicsPlaneFrame PlaneFrame { get; set; } = PhysicsPlaneFrame.Identity;
        public Vector2 PlanePosition => PlaneFrame.ProjectPoint(Position.Position);

        /// <inheritdoc />
        [ViewVariables]
        public bool DrawFov { get; set; } = true;

        /// <inheritdoc />
        [ViewVariables]
        public bool DrawLight { get; set; } = true;

        /// <inheritdoc />
        [ViewVariables(VVAccess.ReadWrite)]
        public virtual MapCoordinates Position
        {
            get => _coords;
            set => _coords = value;
        }

        /// <summary>
        /// Eye offset, relative to the map, and not affected by <see cref="Rotation"/>
        /// </summary>
        [ViewVariables(VVAccess.ReadWrite)]
        public Vector2 Offset { get; set; }

        /// <inheritdoc />
        [ViewVariables(VVAccess.ReadWrite)]
        public Angle Rotation
        {
            get => _rotation;
            set => _rotation = value;
        }

        /// <inheritdoc />
        [ViewVariables(VVAccess.ReadWrite)]
        public Vector2 Zoom
        {
            get => new(1 / _scale.X, 1 / _scale.Y);
            set => _scale = new Vector2(1 / value.X, 1 / value.Y);
        }

        /// <inheritdoc />
        [ViewVariables(VVAccess.ReadWrite)]
        public Vector2 Scale
        {
            get => _scale;
            set => _scale = value;
        }

        /// <inheritdoc />
        public void GetViewMatrix(out Matrix3x2 viewMatrix, Vector2 renderScale)
        {
            var center = PlanePosition;
            viewMatrix = Matrix3Helpers.CreateInverseTransform(
                center.X + Offset.X,
                center.Y + Offset.Y,
                (float)-Rotation.Theta,
                1 / (_scale.X * renderScale.X),
                1 / (_scale.Y * renderScale.Y));
        }

        public void GetViewMatrixNoOffset(out Matrix3x2 viewMatrix, Vector2 renderScale)
        {
            var center = PlanePosition;
            viewMatrix = Matrix3Helpers.CreateInverseTransform(
                center.X,
                center.Y,
                (float)-Rotation.Theta,
                1 / (_scale.X * renderScale.X),
                1 / (_scale.Y * renderScale.Y));
        }

        /// <inheritdoc />
        public void GetViewMatrixInv(out Matrix3x2 viewMatrixInv, Vector2 renderScale)
        {
            var center = PlanePosition;
            viewMatrixInv = Matrix3Helpers.CreateTransform(
                center.X + Offset.X,
                center.Y + Offset.Y,
                (float)-Rotation.Theta,
                1 / (_scale.X * renderScale.X),
                1 / (_scale.Y * renderScale.Y));
        }
    }
}
