using System;
using Robust.Shared.Serialization.Manager.Definition;
using Robust.Shared.Serialization.TypeSerializers.Interfaces;

namespace Robust.Shared.Serialization.Manager;

// RuCM Simulation Enhanced (sim.direct_copy_delegates): the copy delegates of SerializationManager.Copying.cs built from
// ordinary generic methods instead of compiled expression trees. An expression tree costs several milliseconds of JIT
// per type, on whichever thread first copies the type; generic code is compiled once for all reference types.
// Every method below does exactly what the expression tree for the same case does.
public sealed partial class SerializationManager
{
    private static CopyToGenericDelegate<T> BuildDirect<T>(Type actualType, SerializationManager manager)
    {
        object[] args;
        Type copierType;
        var sameType = typeof(T) == actualType;

        if (manager._regularSerializerProvider.TryGetTypeSerializer(typeof(ITypeCopier<>), actualType, out var copier))
        {
            copierType = sameType
                ? typeof(SerializerCopy<>).MakeGenericType(actualType)
                : typeof(SerializerBaseCopy<,>).MakeGenericType(typeof(T), actualType);
            args = [manager, copier!];
        }
        else if (actualType.IsAssignableTo(typeof(ISerializationGenerated<>).MakeGenericType(actualType)))
        {
            copierType = sameType
                ? typeof(GeneratedCopy<>).MakeGenericType(actualType)
                : typeof(GeneratedBaseCopy<,>).MakeGenericType(typeof(T), actualType);
            args = [manager, manager.GetDefinition(actualType)!];
        }
        else
        {
            copierType = sameType
                ? typeof(AssignCopy<>).MakeGenericType(actualType)
                : typeof(AssignBaseCopy<,>).MakeGenericType(typeof(T), actualType);
            args = [];
        }

        return ((DirectCopy<T>) Activator.CreateInstance(copierType, args)!).Copy;
    }

    private abstract class DirectCopy<T>
    {
        public abstract bool Copy(T source, ref T target, SerializationHookContext hookCtx, ISerializationContext? context);
    }

    private sealed class SerializerCopy<T>(SerializationManager manager, ITypeCopier<T> copier) : DirectCopy<T>
    {
        public override bool Copy(T source, ref T target, SerializationHookContext hookCtx, ISerializationContext? context)
        {
            manager.CopyTo<T>(copier, source, ref target, hookCtx, context, false);
            return true;
        }
    }

    private sealed class SerializerBaseCopy<TBase, T>(SerializationManager manager, ITypeCopier<T> copier) : DirectCopy<TBase>
    {
        public override bool Copy(TBase source, ref TBase target, SerializationHookContext hookCtx, ISerializationContext? context)
        {
            var value = (T) (object) target!;
            manager.CopyTo<T>(copier, (T) (object) source!, ref value, hookCtx, context, false);
            target = (TBase) (object) value!;
            return true;
        }
    }

    private sealed class GeneratedCopy<T>(SerializationManager manager, DataDefinition<T>? definition) : DirectCopy<T>
        where T : ISerializationGenerated<T>
    {
        public override bool Copy(T source, ref T target, SerializationHookContext hookCtx, ISerializationContext? context)
        {
            return manager.CopyToInternal<T>(source, ref target, definition, manager, hookCtx, context);
        }
    }

    private sealed class GeneratedBaseCopy<TBase, T>(SerializationManager manager, DataDefinition<T>? definition) : DirectCopy<TBase>
        where T : ISerializationGenerated<T>
    {
        public override bool Copy(TBase source, ref TBase target, SerializationHookContext hookCtx, ISerializationContext? context)
        {
            var value = (T) (object) target!;
            var result = manager.CopyToInternal<T>((T) (object) source!, ref value, definition, manager, hookCtx, context);
            target = (TBase) (object) value;
            return result;
        }
    }

    private sealed class AssignCopy<T> : DirectCopy<T>
    {
        public override bool Copy(T source, ref T target, SerializationHookContext hookCtx, ISerializationContext? context)
        {
            target = source;
            return true;
        }
    }

    private sealed class AssignBaseCopy<TBase, T> : DirectCopy<TBase>
    {
        public override bool Copy(TBase source, ref TBase target, SerializationHookContext hookCtx, ISerializationContext? context)
        {
            _ = (T) (object) target!;
            target = (TBase) (object) (T) (object) source!;
            return true;
        }
    }
}
