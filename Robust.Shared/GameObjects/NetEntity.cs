using System;
using JetBrains.Annotations;
using Robust.Shared.Serialization;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.Utility;

namespace Robust.Shared.GameObjects;

/// <summary>
/// Network identifier for entities; used by client and server to refer to the same entity where their local <see cref="EntityUid"/> may differ.
/// </summary>
[Serializable, NetSerializable, CopyByRef]
public readonly partial struct NetEntity : IEquatable<NetEntity>, IComparable<NetEntity>, ISpanFormattable
{
    public readonly int Id;

    public const int ClientEntity = 2 << 29;

    /*
     * Differed to EntityUid to be more consistent with Arch.
     */

    /// <summary>
    ///     An Invalid entity UID you can compare against.
    /// </summary>
    public static readonly NetEntity Invalid = new(0);

    /// <summary>
    ///     The first entity UID the entityManager should use when the manager is initialized.
    /// </summary>
    public static readonly NetEntity First = new(1);

    /// <summary>
    ///     Creates an instance of this structure, with the given network ID.
    /// </summary>
    public NetEntity(int id)
    {
        Id = id;
    }

    public bool Valid => IsValid();

    /// <summary>
    ///     Creates a network entity UID by parsing a string number.
    /// </summary>
    public static NetEntity Parse(ReadOnlySpan<char> uid)
    {
        if (uid.Length == 0)
            throw new FormatException($"An empty string is not a valid NetEntity");

        // 'c' prefix for client-side entities
        if (uid[0] != 'c')
            return new NetEntity(int.Parse(uid));

        if (uid.Length == 1)
            throw new FormatException($"'c' is not a valid NetEntity");

        var id = int.Parse(uid[1..]);
        return new NetEntity(id | ClientEntity);
    }

    public static bool TryParse(ReadOnlySpan<char> uid, out NetEntity entity)
    {
        entity = Invalid;
        int id;
        if (uid.Length == 0)
            return false;

        // 'c' prefix for client-side entities
        if (uid[0] != 'c')
        {
            if (!int.TryParse(uid, out id))
                return false;

            entity = new NetEntity(id);
            return true;
        }

        if (uid.Length == 1)
            return false;

        if (!int.TryParse(uid[1..], out id))
            return false;

        entity = new NetEntity(id | ClientEntity);
        return true;
    }

    /// <summary>
    ///     Checks if the ID value is valid. Does not check if it identifies
    ///     a valid Entity.
    /// </summary>
    [Pure]
    public bool IsValid()
    {
        return Id > 0;
    }

    /// <inheritdoc />
    public bool Equals(NetEntity other)
    {
        return Id == other.Id;
    }

    /// <inheritdoc />
    public override bool Equals(object? obj)
    {
        if (ReferenceEquals(null, obj)) return false;
        return obj is NetEntity id && Equals(id);
    }

    /// <inheritdoc />
    public override int GetHashCode()
    {
        return Id;
    }

    /// <summary>
    ///     Check for equality by value between two objects.
    /// </summary>
    public static bool operator ==(NetEntity a, NetEntity b)
    {
        return a.Id == b.Id;
    }

    /// <summary>
    ///     Check for inequality by value between two objects.
    /// </summary>
    public static bool operator !=(NetEntity a, NetEntity b)
    {
        return !(a == b);
    }

    /// <summary>
    ///     Explicit conversion of EntityId to int. This should only be used in special
    ///     cases like serialization. Do NOT use this in content.
    /// </summary>
    public static explicit operator int(NetEntity self)
    {
        return self.Id;
    }

    /// <inheritdoc />
    public override string ToString()
    {
        if (IsClientSide())
            return $"c{Id & ~ClientEntity}";

        return Id.ToString();
    }

    public string ToString(string? format, IFormatProvider? formatProvider)
    {
        return ToString();
    }

    public bool TryFormat(
        Span<char> destination,
        out int charsWritten,
        ReadOnlySpan<char> format,
        IFormatProvider? provider)
    {
        if (IsClientSide())
        {
            return FormatHelpers.TryFormatInto(
                destination,
                out charsWritten,
                $"c{Id & ~ClientEntity}");
        }

        return Id.TryFormat(destination, out charsWritten);
    }

    /// <inheritdoc />
    public int CompareTo(NetEntity other)
    {
        return Id.CompareTo(other.Id);
    }

    public bool IsClientSide() => (Id & ClientEntity) == ClientEntity;
}
