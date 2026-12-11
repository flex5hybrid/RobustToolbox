using System.Text.Json;

namespace Robust.Shared3D;

public sealed record WorldPackage3D(WorldDefinition3D Definition, WorldDependencyManifest3D Manifest)
{
    public static WorldPackage3D Load(
        string worldPath,
        Func<string, byte[]> readResource,
        WorldDependencyManifest3D? expected = null)
    {
        var pending = expected?.IndexExpectedDependencies();
        var dependencies = new Dictionary<string, WorldResourceDigest3D>(StringComparer.Ordinal);
        worldPath = WorldResourceIdentity3D.NormalizeResourcePath(worldPath);
        var worldBytes = Read(worldPath);
        var root = WorldResourceDigest3D.FromBytes(worldPath, worldBytes);
        if (expected is not null)
            VerifyDigest("world", expected.World, root);
        var definition = WorldDefinition3DLoader.Load(worldBytes);

        // Discover the graph from local, verified bytes. Never open a path solely because a peer lists it.
        var sidecars = new HashSet<string>(StringComparer.Ordinal);
        foreach (var obj in definition.Objects)
        {
            if (obj.ModelPath is not {} model || dependencies.ContainsKey(model))
                continue;

            var bytes = ReadDependency(model);
            try
            {
                var json = Path.GetExtension(model).ToLowerInvariant() switch
                {
                    ".gltf" => bytes.AsMemory(),
                    ".glb" => GlbChunks3D.Read(bytes).Json,
                    _ => throw new NotSupportedException("Expected a .gltf or .glb model."),
                };
                using var document = JsonDocument.Parse(json);
                CollectExternalUris(document.RootElement, "buffers", model, sidecars);
                CollectExternalUris(document.RootElement, "images", model, sidecars);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or
                                           InvalidDataException or NotSupportedException or OverflowException)
            {
                throw new InvalidDataException($"Invalid 3D model '{model}': {e.Message}", e);
            }
        }

        foreach (var path in sidecars)
        {
            if (!dependencies.ContainsKey(path))
                ReadDependency(path);
        }

        if (pending is { Count: > 0 })
            throw new InvalidDataException($"Server manifest lists an unreferenced 3D dependency '{pending.Keys.First()}'.");
        var manifest = WorldDependencyManifest3D.Create(root, dependencies.Values);
        if (expected is not null && !string.Equals(expected.ContentSha256, manifest.ContentSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"3D package identity mismatch: server={expected.ContentSha256}, client={manifest.ContentSha256}.");
        return new WorldPackage3D(definition, manifest);

        byte[] ReadDependency(string path)
        {
            if (path == worldPath)
                throw new InvalidDataException($"3D dependency '{path}' refers to the world definition.");
            WorldResourceDigest3D? wanted = null;
            if (pending is not null && !pending.Remove(path, out wanted))
                throw new InvalidDataException($"Server manifest omits 3D dependency '{path}'.");
            var bytes = Read(path);
            var digest = WorldResourceDigest3D.FromBytes(path, bytes);
            if (wanted is not null)
                VerifyDigest("dependency", wanted, digest);
            dependencies.Add(path, digest);
            return bytes;
        }

        byte[] Read(string path)
        {
            try
            {
                return readResource(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new InvalidDataException($"Cannot read 3D resource '{path}' for world '{worldPath}': {e.Message}", e);
            }
        }
    }

    private static void VerifyDigest(string kind, WorldResourceDigest3D expected, WorldResourceDigest3D actual)
    {
        if (expected.Path != actual.Path)
            throw new InvalidDataException($"3D {kind} path mismatch: server='{expected.Path}', client='{actual.Path}'.");
        if (expected.Size != actual.Size || !string.Equals(expected.Sha256, actual.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"3D {kind} hash mismatch for '{actual.Path}': " +
                $"server={expected.Sha256} ({expected.Size} bytes), client={actual.Sha256} ({actual.Size} bytes).");
        }
    }

    private static void CollectExternalUris(JsonElement root, string property, string model, HashSet<string> sidecars)
    {
        if (!root.TryGetProperty(property, out var array))
            return;
        foreach (var element in array.EnumerateArray())
        {
            if (!element.TryGetProperty("uri", out var value))
                continue; // An embedded GLB buffer or a bufferView-backed image belongs to the model's digest.
            var uri = value.GetString() ?? throw new InvalidDataException($"Missing URI in '{property}'.");
            if (!uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                sidecars.Add(WorldResourceIdentity3D.ResolveModelUri(model, uri));
        }
    }
}
