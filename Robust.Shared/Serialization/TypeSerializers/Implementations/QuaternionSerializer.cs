using System.Globalization;
using System.Numerics;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Serialization.Manager;
using Robust.Shared.Serialization.Manager.Attributes;
using Robust.Shared.Serialization.Markdown;
using Robust.Shared.Serialization.Markdown.Validation;
using Robust.Shared.Serialization.Markdown.Value;
using Robust.Shared.Serialization.TypeSerializers.Interfaces;
using Robust.Shared.Utility;

namespace Robust.Shared.Serialization.TypeSerializers.Implementations
{
    [TypeSerializer]
    public sealed class QuaternionSerializer : ITypeSerializer<Quaternion, ValueDataNode>, ITypeCopyCreator<Quaternion>
    {
        public Quaternion Read(ISerializationManager serializationManager, ValueDataNode node,
            IDependencyCollection dependencies,
            SerializationHookContext hookCtx,
            ISerializationContext? context = null,
            ISerializationManager.InstantiationDelegate<Quaternion>? instanceProvider = null)
        {
            if (!TryRead(node.Value, out var value))
                throw new InvalidMappingException($"Invalid quaternion '{node.Value}'");
            return value;
        }

        private static bool TryRead(string text, out Quaternion value)
        {
            value = default;
            if (!VectorSerializerUtility.TryParseArgs(text, 4, out var args))
                return false;
            for (var i = 0; i < 4; i++)
            {
                if (!float.TryParse(args[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var f) ||
                    !float.IsFinite(f))
                    return false;
                value[i] = f;
            }

            return float.IsFinite(value.LengthSquared()) && value.LengthSquared() > 0;
        }

        public ValidationNode Validate(ISerializationManager serializationManager, ValueDataNode node,
            IDependencyCollection dependencies, ISerializationContext? context = null)
        {
            return TryRead(node.Value, out _) ? new ValidatedValueNode(node) :
                new ErrorNode(node, "Expected four finite quaternion components and a nonzero norm.");
        }

        public DataNode Write(ISerializationManager serializationManager, Quaternion value,
            IDependencyCollection dependencies, bool alwaysWrite = false, ISerializationContext? context = null)
        {
            return new ValueDataNode(System.FormattableString.Invariant($"{value.X:R},{value.Y:R},{value.Z:R},{value.W:R}"));
        }

        public Quaternion CreateCopy(ISerializationManager serializationManager, Quaternion source,
            IDependencyCollection dependencies, SerializationHookContext hookCtx, ISerializationContext? context = null)
        {
            return source;
        }
    }
}
