using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime.Runtime;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Class;
using Il2CppInterop.Runtime.Runtime.VersionSpecific.Type;
using Microsoft.Extensions.Logging;
using ArgumentException = System.ArgumentException;
using Convert = System.Convert;
using Enum = System.Enum;
using IntPtr = System.IntPtr;
using RuntimeType = Il2CppSystem.RuntimeType;
using Type = System.Type;

namespace Il2CppInterop.Runtime.Injection;

public static unsafe class EnumInjector
{
    // fieldInfo : defaultValueBlob
    private static readonly ConcurrentDictionary<IntPtr, IntPtr> s_DefaultValueOverrides = new();

    private static readonly ConcurrentDictionary<IntPtr, int> s_RelocatedFieldOffsets = new();
    private static readonly object s_RegistrationLock = new();

    internal static Il2CppFieldInfo* ResolveRelocatedField(Il2CppFieldInfo* field)
    {
        if (!s_RelocatedFieldOffsets.TryGetValue((IntPtr)field, out var offset))
            return field;

        return UnityVersionHandler.Wrap(UnityVersionHandler.Wrap(field).Parent).Fields + offset;
    }

    private static readonly IntPtr value__Cached = Marshal.StringToCoTaskMemUTF8("value__");

    internal static bool GetDefaultValueOverride(Il2CppFieldInfo* fieldInfo, out IntPtr defaultValueBlob)
    {
        return s_DefaultValueOverrides.TryGetValue((IntPtr)fieldInfo, out defaultValueBlob);
    }

    public static void InjectEnumValues<TEnum>(Dictionary<string, object> valuesToAdd) where TEnum : Enum
    {
        InjectEnumValues(typeof(TEnum), valuesToAdd);
    }

    public static void InjectEnumValues(Type type, Dictionary<string, object> valuesToAdd)
    {
        if (type == null)
            throw new ArgumentException("Type argument cannot be null");
        if (!type.IsEnum)
            throw new ArgumentException("Type argument needs to be an enum");

        ArgumentNullException.ThrowIfNull(valuesToAdd);
        if (valuesToAdd.Count == 0)
            return;

        lock (s_RegistrationLock)
        {
            var enumPtr = Il2CppClassPointerStore.GetNativeClassPointer(type);
            if (enumPtr == IntPtr.Zero)
                throw new ArgumentException("Type needs to be an Il2Cpp enum", nameof(type));

            InjectorHelpers.Setup();
            InjectorHelpers.ClassInit((Il2CppClass*)enumPtr);
            var enumClass = UnityVersionHandler.Wrap((Il2CppClass*)enumPtr);
            AppendValues(enumClass, valuesToAdd);

            var runtimeEnumType = Il2CppType.TypeFromPointer(enumPtr).TryCast<RuntimeType>();
            if (runtimeEnumType != null)
                runtimeEnumType.GenericCache = null;
        }
    }

    private static void AppendValues(INativeClassStruct enumClass, Dictionary<string, object> values)
    {
        var oldCount = enumClass.FieldCount;
        var newCount = checked((ushort)(oldCount + values.Count));
        var fieldSize = UnityVersionHandler.FieldInfoSize();
        var oldFields = enumClass.Fields;
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < oldCount; i++)
            names.Add(Marshal.PtrToStringUTF8(UnityVersionHandler.Wrap(oldFields + i * fieldSize).Name)!);

        var elementType = UnityVersionHandler.Wrap(enumClass.ElementClass).ByValArg.Type;
        var constants = new List<(string Name, byte[] Blob)>(values.Count);
        foreach (var (name, value) in values)
        {
            if (string.IsNullOrEmpty(name) || name.IndexOf('\0') >= 0 || !names.Add(name))
                throw new ArgumentException($"Invalid or duplicate enum member name '{name}'", nameof(values));

            constants.Add((name, EncodeConstant(elementType, value, UnityVersionHandler.IsMetadataV29OrHigher)));
        }

        var newFields = AllocateFields(newCount);
        var oldSize = oldCount * fieldSize;
        if (oldSize != 0)
            Buffer.MemoryCopy(oldFields, newFields, newCount * fieldSize, oldSize);

        for (var i = 0; i < oldCount; i++)
        {
            var offset = i * fieldSize;
            if (GetDefaultValueOverride(oldFields + offset, out var blob))
                s_DefaultValueOverrides[(IntPtr)(newFields + offset)] = blob;
            else
                s_RelocatedFieldOffsets[(IntPtr)(oldFields + offset)] = offset;
        }

        var constantType = CreateConstantType(enumClass);
        for (var i = 0; i < constants.Count; i++)
        {
            var (name, blob) = constants[i];
            var field = UnityVersionHandler.Wrap(newFields + (oldCount + i) * fieldSize);
            field.Name = Marshal.StringToCoTaskMemUTF8(name);
            field.Type = constantType.TypePointer;
            field.Parent = enumClass.ClassPointer;
            WriteBlob(field.FieldInfoPointer, blob);
        }

        // Cached reflection objects can still refer to the old field array.
        enumClass.Fields = newFields;
        enumClass.FieldCount = newCount;
    }

    private static int GetEnumElementSize(Il2CppTypeEnum type)
    {
        return type switch
        {
            Il2CppTypeEnum.IL2CPP_TYPE_I1 => sizeof(sbyte),
            Il2CppTypeEnum.IL2CPP_TYPE_U1 => sizeof(byte),

            Il2CppTypeEnum.IL2CPP_TYPE_CHAR => sizeof(char),

            Il2CppTypeEnum.IL2CPP_TYPE_I2 => sizeof(short),
            Il2CppTypeEnum.IL2CPP_TYPE_U2 => sizeof(ushort),

            Il2CppTypeEnum.IL2CPP_TYPE_I4 => sizeof(int),
            Il2CppTypeEnum.IL2CPP_TYPE_U4 => sizeof(uint),

            Il2CppTypeEnum.IL2CPP_TYPE_I8 => sizeof(long),
            Il2CppTypeEnum.IL2CPP_TYPE_U8 => sizeof(ulong),

            _ => throw new ArgumentException($"The type provided {type} is invalid")
        };
    }

    private static void WriteConstant(Il2CppFieldInfo* field, Il2CppTypeEnum type, object value)
    {
        WriteBlob(field, EncodeConstant(type, value, UnityVersionHandler.IsMetadataV29OrHigher));
    }

    private static void WriteBlob(Il2CppFieldInfo* field, byte[] data)
    {
        var blob = Marshal.AllocHGlobal(data.Length);
        Marshal.Copy(data, 0, blob, data.Length);
        s_DefaultValueOverrides[(IntPtr)field] = blob;
    }

    internal static byte[] EncodeConstant(Il2CppTypeEnum type, object value, bool compressed)
    {
        System.ArgumentNullException.ThrowIfNull(value);
        switch (type)
        {
            case Il2CppTypeEnum.IL2CPP_TYPE_I1:
                return new[] { unchecked((byte)Convert.ToSByte(value)) };
            case Il2CppTypeEnum.IL2CPP_TYPE_U1:
                return new[] { Convert.ToByte(value) };
            case Il2CppTypeEnum.IL2CPP_TYPE_CHAR:
            case Il2CppTypeEnum.IL2CPP_TYPE_U2:
                return System.BitConverter.GetBytes(Convert.ToUInt16(value));
            case Il2CppTypeEnum.IL2CPP_TYPE_I2:
                return System.BitConverter.GetBytes(Convert.ToInt16(value));
            case Il2CppTypeEnum.IL2CPP_TYPE_I4:
                var signed = Convert.ToInt32(value);
                return compressed
                    ? EncodeCompressedUInt32(unchecked((uint)((signed << 1) ^ (signed >> 31))))
                    : System.BitConverter.GetBytes(signed);
            case Il2CppTypeEnum.IL2CPP_TYPE_U4:
                var unsigned = Convert.ToUInt32(value);
                return compressed ? EncodeCompressedUInt32(unsigned) : System.BitConverter.GetBytes(unsigned);
            case Il2CppTypeEnum.IL2CPP_TYPE_I8:
                return System.BitConverter.GetBytes(Convert.ToInt64(value));
            case Il2CppTypeEnum.IL2CPP_TYPE_U8:
                return System.BitConverter.GetBytes(Convert.ToUInt64(value));
            default:
                throw new ArgumentException($"Unsupported enum underlying type {type}", nameof(type));
        }
    }

    private static byte[] EncodeCompressedUInt32(uint value)
    {
        if (value < 0x80)
            return new[] { (byte)value };
        if (value < 0x4000)
            return new[] { (byte)(0x80 | (value >> 8)), (byte)value };
        if (value < 0x20000000)
            return new[] { (byte)(0xc0 | (value >> 24)), (byte)(value >> 16), (byte)(value >> 8), (byte)value };
        if (value >= uint.MaxValue - 1)
            return new[] { (byte)value };

        var blob = new byte[5];
        blob[0] = 0xf0;
        BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(1), value);
        return blob;
    }

    private static INativeTypeStruct CreateConstantType(INativeClassStruct enumClass)
    {
        var type = UnityVersionHandler.NewType();
        type.Data = enumClass.ByValArg.Data;
        type.Attrs = (ushort)(FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal |
                              FieldAttributes.HasDefault);
        type.Type = Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE;
        type.ValueType = true;
        return type;
    }

    private static Il2CppFieldInfo* AllocateFields(int count)
    {
        var size = checked(count * UnityVersionHandler.FieldInfoSize());
        var fields = (Il2CppFieldInfo*)Marshal.AllocHGlobal(size);
        new System.Span<byte>(fields, size).Clear();
        return fields;
    }

    public static void RegisterEnumInIl2Cpp<TEnum>(bool logSuccess = true) where TEnum : Enum
    {
        RegisterEnumInIl2Cpp(typeof(TEnum), logSuccess);
    }

    public static void RegisterEnumInIl2Cpp(Type type, bool logSuccess = true)
    {
        if (type == null)
            throw new ArgumentException("Type argument cannot be null");

        if (!type.IsEnum)
            throw new ArgumentException("Type argument needs to be an enum");

        lock (s_RegistrationLock)
            RegisterEnum(type, logSuccess);
    }

    private static void RegisterEnum(Type type, bool logSuccess)
    {
        var enumPtr = Il2CppClassPointerStore.GetNativeClassPointer(type);
        if (enumPtr != IntPtr.Zero)
            return;

        InjectorHelpers.Setup();

        var baseEnum =
            UnityVersionHandler.Wrap((Il2CppClass*)Il2CppClassPointerStore<Il2CppSystem.Enum>.NativeClassPtr);

        InjectorHelpers.ClassInit(baseEnum.ClassPointer);

        var il2cppEnum = UnityVersionHandler.NewClass(baseEnum.VTableCount);
        var elementClass =
            UnityVersionHandler.Wrap(
                (Il2CppClass*)Il2CppClassPointerStore.GetNativeClassPointer(Enum.GetUnderlyingType(type)));

        il2cppEnum.Image = InjectorHelpers.InjectedImage.ImagePointer;
        il2cppEnum.Class = il2cppEnum.ClassPointer;
        il2cppEnum.CastClass = il2cppEnum.ElementClass = elementClass.ClassPointer;
        il2cppEnum.Parent = baseEnum.ClassPointer;
        il2cppEnum.ActualSize = il2cppEnum.InstanceSize =
            (uint)(baseEnum.InstanceSize + GetEnumElementSize(elementClass.ByValArg.Type));
        il2cppEnum.NativeSize = -1;

        il2cppEnum.ValueType = true;
        il2cppEnum.EnumType = true;
        il2cppEnum.Initialized = true;
        il2cppEnum.InitializedAndNoError = true;
        il2cppEnum.SizeInited = true;
        il2cppEnum.IsVtableInitialized = true;

        il2cppEnum.Name = Marshal.StringToCoTaskMemUTF8(type.Name);
        il2cppEnum.Namespace = Marshal.StringToCoTaskMemUTF8(type.Namespace ?? string.Empty);

        var token = InjectorHelpers.CreateClassToken(il2cppEnum.Pointer);
        il2cppEnum.ThisArg.Data = il2cppEnum.ByValArg.Data = (IntPtr)token;

        // Has to be IL2CPP_TYPE_VALUETYPE because IL2CPP_TYPE_ENUM isn't used
        il2cppEnum.ThisArg.Type = il2cppEnum.ByValArg.Type = Il2CppTypeEnum.IL2CPP_TYPE_VALUETYPE;
        il2cppEnum.ThisArg.ValueType = il2cppEnum.ByValArg.ValueType = true;
        il2cppEnum.ThisArg.ByRef = true;
        il2cppEnum.Flags = (Il2CppClassAttributes)type.Attributes;

        il2cppEnum.VTableCount = baseEnum.VTableCount;
        var vtable = (VirtualInvokeData*)il2cppEnum.VTable;
        var baseVTable = (VirtualInvokeData*)baseEnum.VTable;
        for (var i = 0; i < baseEnum.VTableCount; i++)
            vtable[i] = baseVTable[i];

        if (il2cppEnum.HasCombinedInterfaceData)
        {
            il2cppEnum.InterfaceCount = baseEnum.InterfaceCount;
            il2cppEnum.InterfaceOffsetsCount = baseEnum.InterfaceOffsetsCount;
            var size = System.Math.Max((int)baseEnum.InterfaceCount, 1) * sizeof(Il2CppRuntimeInterfaceData);
            il2cppEnum.Interfaces = (Il2CppRuntimeInterfaceData*)Marshal.AllocHGlobal(size);
            new System.Span<byte>(il2cppEnum.Interfaces, size).Clear();
            for (var i = 0; i < baseEnum.InterfaceCount; i++)
            {
                il2cppEnum.Interfaces[i] = baseEnum.Interfaces[i];
                il2cppEnum.Interfaces[i].depth++;
            }
        }
        else
        {
            il2cppEnum.InterfaceCount = baseEnum.InterfaceCount;
            il2cppEnum.ImplementedInterfaces = baseEnum.ImplementedInterfaces;
            il2cppEnum.InterfaceOffsetsCount = baseEnum.InterfaceOffsetsCount;
            il2cppEnum.InterfaceOffsets = baseEnum.InterfaceOffsets;
        }

        var constants = type.GetFields(BindingFlags.Public | BindingFlags.Static);
        il2cppEnum.FieldCount = checked((ushort)(constants.Length + 1)); // value__

        var il2cppFields = AllocateFields(il2cppEnum.FieldCount);
        var valueField = UnityVersionHandler.Wrap(il2cppFields);
        valueField.Name = value__Cached;
        valueField.Parent = il2cppEnum.ClassPointer;
        valueField.Offset = (int)baseEnum.InstanceSize;

        var enumValueType = UnityVersionHandler.NewType();
        enumValueType.Data = elementClass.ByValArg.Data;
        enumValueType.Attrs = (ushort)(FieldAttributes.Public | FieldAttributes.SpecialName |
                                        FieldAttributes.RTSpecialName);
        enumValueType.Type = elementClass.ByValArg.Type;
        enumValueType.ValueType = elementClass.ByValArg.ValueType;
        valueField.Type = enumValueType.TypePointer;

        var enumConstType = CreateConstantType(il2cppEnum);

        for (var i = 1; i < il2cppEnum.FieldCount; i++)
        {
            var constant = constants[i - 1];
            var il2cppField = UnityVersionHandler.Wrap(il2cppFields + i * UnityVersionHandler.FieldInfoSize());
            il2cppField.Name = Marshal.StringToCoTaskMemUTF8(constant.Name);
            il2cppField.Type = enumConstType.TypePointer;
            il2cppField.Parent = il2cppEnum.ClassPointer;
            il2cppField.Offset = 0;

            WriteConstant(il2cppField.FieldInfoPointer, elementClass.ByValArg.Type, constant.GetRawConstantValue()!);
        }

        il2cppEnum.Fields = il2cppFields;

        il2cppEnum.TypeHierarchyDepth = (byte)(1 + baseEnum.TypeHierarchyDepth);
        il2cppEnum.TypeHierarchy = (Il2CppClass**)Marshal.AllocHGlobal(il2cppEnum.TypeHierarchyDepth * sizeof(void*));
        for (var i = 0; i < baseEnum.TypeHierarchyDepth; i++)
            il2cppEnum.TypeHierarchy[i] = baseEnum.TypeHierarchy[i];
        il2cppEnum.TypeHierarchy[il2cppEnum.TypeHierarchyDepth - 1] = il2cppEnum.ClassPointer;

        RuntimeSpecificsStore.SetClassInfo(il2cppEnum.Pointer, true);
        Il2CppClassPointerStore.SetNativeClassPointer(type, il2cppEnum.Pointer);

        InjectorHelpers.AddTypeToLookup(type, il2cppEnum.Pointer);

        if (logSuccess)
            Logger.Instance.LogInformation("Registered managed enum {Type} in il2cpp domain", type);
    }
}
