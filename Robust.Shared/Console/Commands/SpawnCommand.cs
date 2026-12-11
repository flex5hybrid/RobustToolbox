using System.Globalization;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Map;
using Robust.Shared.Placement;

namespace Robust.Shared.Console.Commands;

public sealed partial class SpawnCommand : LocalizedCommands
{
    [Dependency] private IEntityManager _entityManager = default!;

    public override string Command => "spawn";
    public override bool RequireServerOrSingleplayer => true;

    public override void Execute(IConsoleShell shell, string argStr, string[] args)
    {
        if (args.Length is < 1 or > 4)
        {
            shell.WriteError("Incorrect number of arguments. " + Help);
            return;
        }

        var pAE = shell.Player?.AttachedEntity ?? EntityUid.Invalid;

        PlacementEntityEvent? placementEv = null;

        if (args.Length == 1 && pAE != EntityUid.Invalid)
        {
            var entityCoordinates = _entityManager.GetComponent<TransformComponent>(pAE).Coordinates;
            var createdEntity = _entityManager.SpawnAttachedTo(args[0], entityCoordinates);
            placementEv = new PlacementEntityEvent(createdEntity, entityCoordinates, PlacementEventAction.Create, shell.Player?.UserId);
        }
        else if (args.Length == 2)
        {
            var uidNet = NetEntity.Parse(args[1]);
            var entityCoordinates = _entityManager.GetComponent<TransformComponent>(_entityManager.GetEntity(uidNet)).Coordinates;
            var createdEntity = _entityManager.SpawnAttachedTo(args[0], entityCoordinates);
            placementEv = new PlacementEntityEvent(createdEntity, entityCoordinates, PlacementEventAction.Create, shell.Player?.UserId);
        }
        else if (pAE != EntityUid.Invalid)
        {
            var transform = _entityManager.GetComponent<TransformComponent>(pAE);
            var z = _entityManager.System<SharedTransformSystem>().GetWorldPosition(transform).Z;
            if (!float.TryParse(args[1], CultureInfo.InvariantCulture, out var x) ||
                !float.TryParse(args[2], CultureInfo.InvariantCulture, out var y) ||
                args.Length == 4 && !float.TryParse(args[3], CultureInfo.InvariantCulture, out z) ||
                !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            {
                shell.WriteError(Help);
                return;
            }
            var coords = new MapCoordinates(x, y, z, transform.MapID);

            var createdEntity = _entityManager.Spawn(args[0], coords);
            placementEv = new PlacementEntityEvent(createdEntity, _entityManager.GetComponent<TransformComponent>(createdEntity).Coordinates, PlacementEventAction.Create, shell.Player?.UserId);
        }

        if (placementEv != null)
            _entityManager.EventBus.RaiseEvent(EventSource.Local, placementEv.Value);
    }
}
