using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Robust.Client3D.Assets;
using Robust.Shared3D;

namespace Robust.Client3D.Graphics;

public sealed class WorldSceneRenderer3D : IDisposable
{
    private readonly Dictionary<string, GpuMesh3D[]> _meshes = new(StringComparer.Ordinal);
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

                var parts = LoadMesh(worldObject.ModelPath, readResource);
                var uploaded = new GpuMesh3D[parts.Length];
                _meshes.Add(worldObject.ModelPath, uploaded);
                for (var i = 0; i < parts.Length; i++)
                    uploaded[i] = new GpuMesh3D(parts[i].Mesh, parts[i].Material);
                Console.WriteLine($"Loaded world mesh {worldObject.ModelPath}: primitives={parts.Length}");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public GpuMesh3D GetMesh(string modelPath)
        => GetPrimitives(modelPath)[0];

    public ReadOnlySpan<GpuMesh3D> GetPrimitives(string modelPath)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(WorldSceneRenderer3D));

        if (_meshes.TryGetValue(modelPath, out var cached))
            return cached;
        var normalized = WorldResourceIdentity3D.NormalizeResourcePath(modelPath);
        return _meshes.TryGetValue(normalized, out var mesh)
            ? mesh
            : throw new KeyNotFoundException($"World mesh '{normalized}' was not loaded.");
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        foreach (var parts in _meshes.Values)
        {
            foreach (var mesh in parts)
                mesh?.Dispose();
        }
        _meshes.Clear();
        _disposed = true;
    }

    internal static (MeshData3D Mesh, MaterialData3D Material)[] LoadMesh(string normalized, Func<string, byte[]> readResource)
    {
        var bytes = readResource(normalized);
        var extension = Path.GetExtension(normalized);

        byte[] ResolveExternalResource(string uri) =>
            readResource(WorldResourceIdentity3D.ResolveModelUri(normalized, uri));

        var chunks = extension.ToLowerInvariant() switch
        {
            ".glb" => GlbChunks3D.Read(bytes),
            ".gltf" => new GlbChunks3D(bytes, null),
            _ => throw new NotSupportedException($"Unsupported 3D model extension '{extension}' for resource '{normalized}'.")
        };
        using var document = JsonDocument.Parse(chunks.Json);
        return GltfStaticMeshLoader3D.LoadPrimitives(document.RootElement, chunks.Binary, ResolveExternalResource);
    }
}
