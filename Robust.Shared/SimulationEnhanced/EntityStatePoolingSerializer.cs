using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using NetSerializer;
using Robust.Shared.GameObjects;

namespace Robust.Shared.SimulationEnhanced;

/// <summary>
/// RuCM Simulation Enhanced (N2): NetSerializer type serializer for <see cref="EntityState"/> and
/// <c>ComponentChange[]</c> whose readers take the object or array from <see cref="EntityStatePool"/>.
/// </summary>
/// <remarks>
/// <para>
/// Wire format and type set are the library's by construction. <see cref="GetSubtypes"/> and the writers are the
/// library's own <c>GenericSerializer</c> and <c>ArraySerializer</c>, called as they are. The readers emit the same
/// IL as those two serializers (same field order, same per-field readers, same collection length validation); the
/// only difference is the instruction that creates the object (<c>GetUninitializedObject</c>) or the array
/// (<c>newarr</c>), which becomes a call into the pool. With <see cref="SimOptions.EntityStatePooling"/> off, the pool
/// allocates exactly as those instructions do.
/// </para>
/// <para>
/// The library internals are reached through reflection while the reader is generated (once per type). The test
/// <c>EntityStatePoolingSerializerTest</c> checks the type hash, the bytes and the decoded values against a serializer
/// without this class, so an update of SpaceWizards.NetSerializer that changes those internals fails there.
/// </para>
/// </remarks>
internal sealed class EntityStatePoolingSerializer : IDynamicTypeSerializer
{
    private static readonly Assembly Lib = typeof(Serializer).Assembly;

    private static readonly IDynamicTypeSerializer Generic = CreateLibrarySerializer("NetSerializer.GenericSerializer");
    private static readonly IDynamicTypeSerializer Array = CreateLibrarySerializer("NetSerializer.ArraySerializer");

    private static readonly Type HelpersType = LibType("NetSerializer.Helpers");
    private static readonly Type TypeDataType = LibType("NetSerializer.TypeData");

    private static readonly MethodInfo GetIndirectDataMethod = Method(typeof(Serializer), "GetIndirectData",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo GetDirectReaderMethod = Method(typeof(Serializer), "GetDirectReader",
        BindingFlags.Instance | BindingFlags.NonPublic);
    private static readonly MethodInfo GetCheckedReaderMethod = Method(HelpersType, "GetCheckedReader",
        BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo ElementsNeverEmptyMethod = Method(HelpersType, "ElementsNeverEmpty",
        BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo ValidateCollectionLengthMethod = Method(HelpersType, "ValidateCollectionLength",
        BindingFlags.Static | BindingFlags.Public);
    private static readonly MethodInfo GetFieldInfosMethod = Method(HelpersType, "GetFieldInfos",
        BindingFlags.Static | BindingFlags.Public);

    private static readonly FieldInfo ReaderMethodInfoField = TypeDataType.GetField("ReaderMethodInfo")
        ?? throw Missing("TypeData.ReaderMethodInfo");
    private static readonly PropertyInfo ReaderNeedsInstanceProperty = TypeDataType.GetProperty("ReaderNeedsInstance")
        ?? throw Missing("TypeData.ReaderNeedsInstance");

    private static readonly MethodInfo RentStateMethod = typeof(EntityStatePool).GetMethod(nameof(EntityStatePool.RentState))!;
    private static readonly MethodInfo RentChangesMethod = typeof(EntityStatePool).GetMethod(nameof(EntityStatePool.RentChanges))!;

    public bool Handles(Type type)
    {
        return type == typeof(EntityState) || type == typeof(ComponentChange[]);
    }

    public IEnumerable<Type> GetSubtypes(Type type)
    {
        return Library(type).GetSubtypes(type);
    }

    public void GenerateWriterMethod(Serializer serializer, Type type, ILGenerator il)
    {
        Library(type).GenerateWriterMethod(serializer, type, il);
    }

    public void GenerateReaderMethod(Serializer serializer, Type type, ILGenerator il)
    {
        if (type == typeof(EntityState))
            GenerateEntityStateReader(serializer, il);
        else
            GenerateChangesReader(serializer, il);
    }

    private static IDynamicTypeSerializer Library(Type type)
    {
        return type == typeof(EntityState) ? Generic : Array;
    }

    /// <summary>
    /// <c>GenericSerializer.GenerateReaderMethod</c> for a sealed class without serialization callbacks, with the
    /// object from <see cref="EntityStatePool.RentState"/>.
    /// </summary>
    private static void GenerateEntityStateReader(Serializer serializer, ILGenerator il)
    {
        var type = typeof(EntityState);
        if (HasCallbacks(type))
            throw new NotSupportedException($"{type} has serialization callbacks; the pooled reader does not emit them.");

        // arg0: Serializer, arg1: stream, arg2: out value
        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Call, RentStateMethod);
        il.Emit(OpCodes.Stind_Ref);

        foreach (var field in (IEnumerable<FieldInfo>) GetFieldInfosMethod.Invoke(null, [type])!)
        {
            var data = GetIndirectDataMethod.Invoke(serializer, [field.FieldType])!;

            if ((bool) ReaderNeedsInstanceProperty.GetValue(data)!)
                il.Emit(OpCodes.Ldarg_0);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldind_Ref);
            il.Emit(OpCodes.Ldflda, field);
            il.Emit(OpCodes.Call, (MethodInfo) GetCheckedReaderMethod.Invoke(null, [field.FieldType, data])!);
        }

        il.Emit(OpCodes.Ret);
    }

    /// <summary>
    /// <c>ArraySerializer.GenerateReaderMethod</c> for <c>ComponentChange[]</c>, with the array from
    /// <see cref="EntityStatePool.RentChanges"/>.
    /// </summary>
    private static void GenerateChangesReader(Serializer serializer, ILGenerator il)
    {
        var type = typeof(ComponentChange[]);
        var elemType = typeof(ComponentChange);

        var lenLocal = il.DeclareLocal(typeof(uint));

        // read array len
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloca_S, lenLocal);
        il.Emit(OpCodes.Call, (MethodInfo) GetDirectReaderMethod.Invoke(serializer, [typeof(uint)])!);

        var notNullLabel = il.DefineLabel();

        // if len == 0, return null
        il.Emit(OpCodes.Ldloc_S, lenLocal);
        il.Emit(OpCodes.Brtrue_S, notNullLabel);

        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldnull);
        il.Emit(OpCodes.Stind_Ref);
        il.Emit(OpCodes.Ret);

        il.MarkLabel(notNullLabel);

        var arrLocal = il.DeclareLocal(type);

        // validate the declared length (len - 1) before allocating
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc_S, lenLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit((bool) ElementsNeverEmptyMethod.Invoke(null, [serializer, elemType])! ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Sizeof, elemType);
        il.Emit(OpCodes.Call, ValidateCollectionLengthMethod);

        // array of len - 1, from the pool instead of newarr
        il.Emit(OpCodes.Ldloc_S, lenLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Call, RentChangesMethod);
        il.Emit(OpCodes.Stloc_S, arrLocal);

        var idxLocal = il.DeclareLocal(typeof(int));
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Stloc_S, idxLocal);

        var loopBodyLabel = il.DefineLabel();
        var loopCheckLabel = il.DefineLabel();

        il.Emit(OpCodes.Br_S, loopCheckLabel);

        il.MarkLabel(loopBodyLabel);

        var data = GetIndirectDataMethod.Invoke(serializer, [elemType])!;

        if ((bool) ReaderNeedsInstanceProperty.GetValue(data)!)
            il.Emit(OpCodes.Ldarg_0);

        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Ldloc_S, arrLocal);
        il.Emit(OpCodes.Ldloc_S, idxLocal);
        il.Emit(OpCodes.Ldelema, elemType);
        il.Emit(OpCodes.Call, (MethodInfo) GetCheckedReaderMethod.Invoke(null, [elemType, data])!);

        il.Emit(OpCodes.Ldloc_S, idxLocal);
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Add);
        il.Emit(OpCodes.Stloc_S, idxLocal);

        il.MarkLabel(loopCheckLabel);

        il.Emit(OpCodes.Ldloc_S, idxLocal);
        il.Emit(OpCodes.Ldloc_S, arrLocal);
        il.Emit(OpCodes.Ldlen);
        il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Blt_S, loopBodyLabel);

        il.Emit(OpCodes.Ldarg_2);
        il.Emit(OpCodes.Ldloc_S, arrLocal);
        il.Emit(OpCodes.Stind_Ref);

        il.Emit(OpCodes.Ret);
    }

    private static bool HasCallbacks(Type type)
    {
        var attributes = new[]
        {
            typeof(System.Runtime.Serialization.OnDeserializingAttribute),
            typeof(System.Runtime.Serialization.OnDeserializedAttribute),
            typeof(System.Runtime.Serialization.OnSerializingAttribute),
            typeof(System.Runtime.Serialization.OnSerializedAttribute),
        };

        for (var t = type; t != null; t = t.BaseType)
        {
            var methods = t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
            if (methods.Any(m => attributes.Any(a => m.IsDefined(a, false))))
                return true;
        }

        return typeof(System.Runtime.Serialization.IDeserializationCallback).IsAssignableFrom(type);
    }

    private static IDynamicTypeSerializer CreateLibrarySerializer(string name)
    {
        return (IDynamicTypeSerializer) Activator.CreateInstance(LibType(name), nonPublic: true)!;
    }

    private static Type LibType(string name) => Lib.GetType(name) ?? throw Missing(name);

    private static MethodInfo Method(Type type, string name, BindingFlags flags)
    {
        return type.GetMethod(name, flags) ?? throw Missing($"{type.Name}.{name}");
    }

    private static Exception Missing(string what)
    {
        return new MissingMemberException(
            $"SpaceWizards.NetSerializer no longer has {what}; the pooled readers of {nameof(EntityStatePoolingSerializer)} must be re-derived from the library.");
    }
}
