using System.Security.Cryptography;
using System.Text;

namespace Robust.Shared3D;

public sealed record WorldResourceDigest3D(string Path, long Size, string Sha256)
{
    internal static WorldResourceDigest3D FromBytes(string path, byte[] bytes) =>
        new(path, bytes.LongLength, Convert.ToHexString(SHA256.HashData(bytes)));
}

public sealed record WorldDependencyManifest3D(
    int Version,
    WorldResourceDigest3D World,
    WorldResourceDigest3D[] Dependencies,
    string ContentSha256)
{
    public const int CurrentVersion = 1;

    internal static WorldDependencyManifest3D Create(
        WorldResourceDigest3D world,
        IEnumerable<WorldResourceDigest3D> dependencies)
    {
        var sorted = dependencies.OrderBy(static entry => entry.Path, StringComparer.Ordinal).ToArray();

        // Manifest v1 uses BinaryWriter's little-endian integers and length-prefixed UTF-8 paths.
        // The root is first, then the ordinal-sorted dependency list. Hashes are raw SHA-256 bytes.
        using var canonical = new MemoryStream();
        using var writer = new BinaryWriter(canonical, Encoding.UTF8, leaveOpen: true);
        writer.Write(CurrentVersion);
        WriteDigest(world);
        writer.Write(sorted.Length);
        foreach (var entry in sorted)
            WriteDigest(entry);
        writer.Flush();
        var identity = SHA256.HashData(canonical.GetBuffer().AsSpan(0, checked((int) canonical.Length)));
        return new WorldDependencyManifest3D(CurrentVersion, world, sorted, Convert.ToHexString(identity));

        void WriteDigest(WorldResourceDigest3D entry)
        {
            writer.Write(entry.Path);
            writer.Write(entry.Size);
            writer.Write(Convert.FromHexString(entry.Sha256));
        }
    }

    internal Dictionary<string, WorldResourceDigest3D> IndexExpectedDependencies()
    {
        if (Version != CurrentVersion)
            throw new InvalidDataException($"Unsupported 3D dependency manifest version {Version}, expected {CurrentVersion}.");
        if (World is null || Dependencies is null || string.IsNullOrEmpty(ContentSha256))
            throw new InvalidDataException("Incomplete 3D dependency manifest.");

        var index = new Dictionary<string, WorldResourceDigest3D>(Dependencies.Length, StringComparer.Ordinal);
        string? previous = null;
        foreach (var entry in Dependencies)
        {
            if (entry is null || string.IsNullOrEmpty(entry.Path) || entry.Path == World.Path ||
                string.CompareOrdinal(previous, entry.Path) >= 0)
                throw new InvalidDataException($"Invalid or unordered 3D manifest dependency '{entry?.Path}'.");
            index.Add(entry.Path, entry);
            previous = entry.Path;
        }
        return index;
    }
}
