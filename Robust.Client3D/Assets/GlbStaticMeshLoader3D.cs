using System;
using System.Text.Json;
using Robust.Shared3D;

namespace Robust.Client3D.Assets;

public static class GlbStaticMeshLoader3D
{
    public static MeshData3D Load(
        ReadOnlySpan<byte> glb,
        Func<string, byte[]>? externalBufferResolver = null)
    {
        return Load(glb.ToArray(), externalBufferResolver);
    }

    public static MeshData3D Load(byte[] data, Func<string, byte[]>? externalBufferResolver = null)
    {
        var chunks = GlbChunks3D.Read(data);
        using var document = JsonDocument.Parse(chunks.Json);
        return GltfStaticMeshLoader3D.Load(document.RootElement, chunks.Binary, externalBufferResolver);
    }
}
