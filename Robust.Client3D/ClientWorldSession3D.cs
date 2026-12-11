using System;
using System.Collections.Generic;
using System.IO;
using Robust.Client3D.Graphics;
using Robust.Shared3D;

namespace Robust.Client3D;

internal sealed class ClientWorldSession3D
{
    private readonly Dictionary<string, byte[]> _assets;

    public WorldDefinition3D Definition { get; }

    private ClientWorldSession3D(WorldDefinition3D definition, Dictionary<string, byte[]> assets)
    {
        Definition = definition;
        _assets = assets;
    }

    public static ClientWorldSession3D LoadAndVerify(string resourceRoot, WorldDependencyManifest3D expected)
    {
        var assets = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var package = WorldPackage3D.Load(expected.World.Path, path =>
        {
            var bytes = File.ReadAllBytes(WorldResourceIdentity3D.ResolveUnderRoot(resourceRoot, path));
            if (path != expected.World.Path)
                assets.Add(path, bytes);
            return bytes;
        }, expected);
        return new ClientWorldSession3D(package.Definition, assets);
    }

    public WorldSceneRenderer3D CreateRenderer()
    {
        // Upload the exact bytes verified during the handshake. Drop CPU copies after GPU upload.
        var renderer = new WorldSceneRenderer3D(Definition, path => _assets[path]);
        _assets.Clear();
        return renderer;
    }
}
