using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Structs;

namespace Il2CppInterop.Runtime.Injection;

/// <summary>
/// Builds blittable .NET structs that mirror the field layout of IL2CPP value types, for use in native signatures.
/// </summary>
/// <remarks>
/// <para>
/// How a struct is passed or returned depends on the types of its fields, not just its size, everywhere except
/// Windows x64. Under AAPCS64 (ARM64), a struct of up to four floats or doubles (an HFA, e.g. Vector2/3/4,
/// Quaternion, Color, Rect) travels in SIMD registers, and anything over 16 bytes is returned through x8. Under the
/// System V x64 ABI, float fields go in XMM registers. A struct made of plain bytes of the same size would be
/// passed in general purpose registers instead and corrupt every such call.
/// </para>
/// <para>
/// The mirror types use explicit layout with each field at its IL2CPP offset and with its primitive type, so the
/// runtime classifies them exactly as the C++ compiler did for the IL2CPP code. On Windows x64, where only the size
/// matters, the result is the same as before.
/// </para>
/// </remarks>
[RequiresDynamicCode("")]
internal static class NativeStructTypes
{
    private static readonly AssemblyBuilder s_Assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Il2CppNativeStructs"), AssemblyBuilderAccess.Run);
    private static readonly ModuleBuilder s_Module = s_Assembly.DefineDynamicModule("Il2CppNativeStructs");
    private static readonly Dictionary<nint, Type?> s_Cache = new();
    private static readonly object s_Lock = new();

    private const int FIELD_ATTRIBUTE_STATIC = 0x0010;

    internal readonly record struct NativeField(int Offset, Type Type);

    /// <summary>
    /// Returns a struct mirroring the instance field layout of the IL2CPP value type <paramref name="klass"/>, or null if
    /// its layout can't be mirrored (in which case callers fall back to an opaque struct of the same size).
    /// </summary>
    public static Type? TryGetMirror(nint klass)
    {
        lock (s_Lock)
        {
            if (s_Cache.TryGetValue(klass, out var cached))
                return cached;

            // Guard against recursive layouts while this one is being built
            s_Cache[klass] = null;
            Type? result = null;
            var size = IL2CPP.il2cpp_class_value_size(klass, out _);
            if (TryReadLayout(klass, size, out var fields))
            {
                var name = $"Il2CppNative_{IL2CPP.il2cpp_class_get_namespace(klass)}_{IL2CPP.il2cpp_class_get_name(klass)}_{klass:X}";
                result = Build(name, size, fields);
            }

            s_Cache[klass] = result;
            return result;
        }
    }

    private static bool TryReadLayout(nint klass, int size, out List<NativeField> fields)
    {
        fields = new List<NativeField>();
        // Instance field offsets of value types are recorded as in the boxed object, i.e. after the object header
        // (Il2CppObject: klass + monitor).
        var headerSize = IntPtr.Size * 2;

        nint iter = 0;
        nint field;
        while ((field = IL2CPP.il2cpp_class_get_fields(klass, ref iter)) != 0)
        {
            if ((IL2CPP.il2cpp_field_get_flags(field) & FIELD_ATTRIBUTE_STATIC) != 0)
                continue;

            var offset = (int)IL2CPP.il2cpp_field_get_offset(field) - headerSize;
            var fieldType = MapType(IL2CPP.il2cpp_field_get_type(field));
            if (fieldType == null || offset < 0 || offset + Marshal.SizeOf(fieldType) > size)
                return false;
            fields.Add(new NativeField(offset, fieldType));
        }

        return fields.Count > 0;
    }

    private static Type? MapType(nint il2CppType)
    {
        if (il2CppType == 0)
            return null;

        switch ((Il2CppTypeEnum)IL2CPP.il2cpp_type_get_type(il2CppType))
        {
            case Il2CppTypeEnum.IL2CPP_TYPE_BOOLEAN:
            case Il2CppTypeEnum.IL2CPP_TYPE_U1:
                return typeof(byte);
            case Il2CppTypeEnum.IL2CPP_TYPE_I1:
                return typeof(sbyte);
            case Il2CppTypeEnum.IL2CPP_TYPE_CHAR:
            case Il2CppTypeEnum.IL2CPP_TYPE_U2:
                return typeof(ushort);
            case Il2CppTypeEnum.IL2CPP_TYPE_I2:
                return typeof(short);
            case Il2CppTypeEnum.IL2CPP_TYPE_I4:
                return typeof(int);
            case Il2CppTypeEnum.IL2CPP_TYPE_U4:
                return typeof(uint);
            case Il2CppTypeEnum.IL2CPP_TYPE_I8:
                return typeof(long);
            case Il2CppTypeEnum.IL2CPP_TYPE_U8:
                return typeof(ulong);
            case Il2CppTypeEnum.IL2CPP_TYPE_R4:
                return typeof(float);
            case Il2CppTypeEnum.IL2CPP_TYPE_R8:
                return typeof(double);
            case Il2CppTypeEnum.IL2CPP_TYPE_I:
            case Il2CppTypeEnum.IL2CPP_TYPE_U:
            case Il2CppTypeEnum.IL2CPP_TYPE_PTR:
            case Il2CppTypeEnum.IL2CPP_TYPE_FNPTR:
            case Il2CppTypeEnum.IL2CPP_TYPE_STRING:
            case Il2CppTypeEnum.IL2CPP_TYPE_CLASS:
            case Il2CppTypeEnum.IL2CPP_TYPE_OBJECT:
            case Il2CppTypeEnum.IL2CPP_TYPE_ARRAY:
            case Il2CppTypeEnum.IL2CPP_TYPE_SZARRAY:
            case Il2CppTypeEnum.IL2CPP_TYPE_BYREF:
                return typeof(nint);
            case Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE:
            case Il2CppTypeEnum.IL2CPP_TYPE_GENERICINST:
                {
                    var fieldClass = IL2CPP.il2cpp_class_from_type(il2CppType);
                    if (fieldClass == 0)
                        return null;
                    if (!IL2CPP.il2cpp_class_is_valuetype(fieldClass))
                        return typeof(nint);
                    if (IL2CPP.il2cpp_class_is_enum(fieldClass))
                        return MapType(IL2CPP.il2cpp_class_enum_basetype(fieldClass));
                    return TryGetMirror(fieldClass);
                }
            default:
                return null;
        }
    }

    /// <summary>Emits an explicit-layout struct of <paramref name="size"/> bytes with the given fields.</summary>
    internal static Type Build(string name, int size, IReadOnlyList<NativeField> fields)
    {
        var type = s_Module.DefineType(name,
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.ExplicitLayout | TypeAttributes.BeforeFieldInit,
            // Natural packing: the struct's alignment (which decides stack placement) then follows its fields, as in C.
            typeof(ValueType), PackingSize.Unspecified, size);

        for (var i = 0; i < fields.Count; i++)
        {
            var field = type.DefineField($"_field{i}_{fields[i].Offset}", fields[i].Type, FieldAttributes.Public);
            field.SetOffset(fields[i].Offset);
        }

        return type.CreateType();
    }
}
