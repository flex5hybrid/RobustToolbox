using System;
using System.Collections.Generic;
using System.IO;
using Robust.Client3D.Assets;
using Robust.Shared3D;

namespace Robust.Client3D.Graphics;

public sealed class WorldSceneRenderer3D : IDisposable
{
    private readonly Dictionary<string, GpuMesh3D> _meshes = new(StringComparer.Ordinal);
    private bool _disposed;

    public WorldSceneRenderer3D(WorldDefinition3D definition)
        : this(definition, path => File.ReadAllBytes(WorldResourceIdentity3D.ResolveUnderRoot(AppContext.BaseDirectory, path)))
    {
    }

    internal WorldSceneRenderer3D(WorldDefinition3D definition, Func<string, byte[]> readResource)
    {
        ArgumentNullException.ThrowIfNull(definition);

        try
        {
            foreach (var worldObject in definition.Objects)
            {
                if (worldObject.ModelPath is null || _meshes.ContainsKey(worldObject.ModelPath))
                    continue;

                var asset = LoadMesh(worldObject.ModelPath, readResource);
                var gpuMesh = new GpuMesh3D(asset.Mesh, asset.Material);
                _meshes.Add(worldObject.ModelPath, gpuMesh);
                Console.WriteLine(
                    $"Loaded world mesh {worldObject.ModelPath}: vertices={asset.Mesh.Vertices.Length}; " +
                    $"triangles={asset.Mesh.Indices.Length / 3}; texture={(gpuMesh.HasBaseColorTexture ? "yes" : "no")}");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public GpuMesh3D GetMesh(string modelPath)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WorldSceneRenderer3D));

        var normalized = WorldResourceIdentity3D.NormalizeResourcePath(modelPath);
        return _meshes.TryGetValue(normalized, out var mesh)
            ? mesh
            : throw new KeyNotFoundException($"World mesh '{normalized}' was not loaded.");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        foreach (var mesh in _meshes.Values)
            mesh.Dispose();
        _meshes.Clear();
        _disposed = true;
    }

    private static LoadedMeshAsset3D LoadMesh(string normalized, Func<string, byte[]> readResource)
    {
        var bytes = readResource(normalized);
        var extension = Path.GetExtension(normalized);

        byte[] ResolveExternalResource(string uri) =>
            readResource(WorldResourceIdentity3D.ResolveModelUri(normalized, uri));

        if (extension.Equals(".gltf", StringComparison.OrdinalIgnoreCase))
        {
            return new LoadedMeshAsset3D(
                GltfStaticMeshLoader3D.Load(bytes, ResolveExternalResource),
                GltfMaterialLoader3D.Load(bytes, ResolveExternalResource));
        }

        if (extension.Equals(".glb", StringComparison.OrdinalIgnoreCase))
        {
            return new LoadedMeshAsset3D(
                GlbStaticMeshLoader3D.Load(bytes, ResolveExternalResource),
                MaterialData3D.Default);
        }

        throw new NotSupportedException(
            $"Unsupported 3D model extension '{extension}' for resource '{normalized}'.");
    }

    private readonly record struct LoadedMeshAsset3D(
        MeshData3D Mesh,
        MaterialData3D Material);
}
