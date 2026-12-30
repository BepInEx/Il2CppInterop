using System.Diagnostics;
using System.Reflection;
using Cpp2IL.Core.Api;
using Cpp2IL.Core.Model.Contexts;
using Il2CppInterop.Generator.Operands;

namespace Il2CppInterop.Generator;

public class EnumProcessingLayer : Cpp2IlProcessingLayer
{
    public override string Name => "Enum Processor";
    public override string Id => "enum_processor";
    public override void Process(ApplicationAnalysisContext appContext, Action<int, int>? progressCallback = null)
    {
        var il2CppSystemObject = appContext.Il2CppMscorlib.GetTypeByFullNameOrThrow("Il2CppSystem.Object");
        var il2CppSystemValueType = appContext.Il2CppMscorlib.GetTypeByFullNameOrThrow("Il2CppSystem.ValueType");
        var equalityOperators = appContext.Mscorlib.GetTypeByFullNameOrThrow("System.Numerics.IEqualityOperators`3");
        var bitwiseOperators = appContext.Mscorlib.GetTypeByFullNameOrThrow("System.Numerics.IBitwiseOperators`3");

        foreach (var assembly in appContext.Assemblies)
        {
            if (assembly.IsReferenceAssembly || assembly.IsInjected)
                continue;

            foreach (var type in assembly.Types)
            {
                if (!type.HasEnumBaseType)
                    continue;

                // Sequential layout is required to ensure that this struct has the same memory layout as a C# enum.
                type.OverrideAttributes = (type.Attributes & ~TypeAttributes.LayoutMask) | TypeAttributes.SequentialLayout;

                var valueField = type.Fields.First(f => f.Name == "value__");

                valueField.OverrideAttributes = FieldAttributes.Private;

                Debug.Assert(valueField.FieldType == valueField.DefaultFieldType, "Field type should not be overriden.");

                var il2CppType = valueField.FieldType;
                var monoType = appContext.Mscorlib.GetTypeByFullNameOrThrow($"System.{il2CppType.Name}");

                Debug.Assert(monoType != il2CppType);

                type.EnumIl2CppUnderlyingType = il2CppType;
                type.EnumMonoUnderlyingType = monoType;

                // Enums nested in generic types are generic too
                var instantiatedType = type.SelfInstantiateIfGeneric();
                var instantiatedValueField = valueField.MaybeMakeConcreteGeneric(type.GenericParameters);
                var primitiveField = il2CppType.Fields.Single(f => !f.IsStatic);

                TypeAnalysisContext[] equalityArguments = [instantiatedType, instantiatedType, appContext.SystemTypes.SystemBooleanType];
                TypeAnalysisContext[] bitwiseArguments = [instantiatedType, instantiatedType, instantiatedType];
                type.InterfaceContexts.Add(equalityOperators.MakeGenericInstanceType(equalityArguments));
                type.InterfaceContexts.Add(bitwiseOperators.MakeGenericInstanceType(bitwiseArguments));

                // Constructor
                var constructor = new InjectedMethodAnalysisContext(
                    type,
                    ".ctor",
                    appContext.SystemTypes.SystemVoidType,
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                    [il2CppType],
                    ["value"])
                {
                    IsInjected = true,
                };
                {
                    type.Methods.Add(constructor);

                    var methodBody = new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Ldarg_1),
                            new Instruction(CilOpCodes.Stfld, instantiatedValueField),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    };

                    constructor.PutExtraData(methodBody);
                }

                #region Conversions
                // Conversion: enum -> il2cpp
                var conversionEnumIl2Cpp = new InjectedMethodAnalysisContext(
                    type,
                    "op_Explicit",
                    il2CppType,
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Static | MethodAttributes.SpecialName,
                    [instantiatedType],
                    ["value"])
                {
                    IsInjected = true,
                };
                {
                    type.Methods.Add(conversionEnumIl2Cpp);
                    var methodBody = new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarga, conversionEnumIl2Cpp.Parameters[0]),
                            new Instruction(CilOpCodes.Ldfld, instantiatedValueField),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    };
                    conversionEnumIl2Cpp.PutExtraData(methodBody);
                }

                // Conversion: il2cpp -> enum
                var conversionIl2CppEnum = new InjectedMethodAnalysisContext(
                    type,
                    "op_Explicit",
                    instantiatedType,
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Static | MethodAttributes.SpecialName,
                    [il2CppType],
                    ["value"])
                {
                    IsInjected = true,
                };
                {
                    type.Methods.Add(conversionIl2CppEnum);
                    var methodBody = new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Newobj, constructor.MaybeMakeConcreteGeneric(type.GenericParameters, [])),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    };
                    conversionIl2CppEnum.PutExtraData(methodBody);
                }

                // Conversion: enum -> mono
                var conversionEnumMono = new InjectedMethodAnalysisContext(
                    type,
                    "op_Explicit",
                    monoType,
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Static | MethodAttributes.SpecialName,
                    [instantiatedType],
                    ["value"])
                {
                    IsInjected = true,
                };
                {
                    type.Methods.Add(conversionEnumMono);
                    var methodBody = new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Call, conversionEnumIl2Cpp.MaybeMakeConcreteGeneric(type.GenericParameters, [])),
                            new Instruction(CilOpCodes.Call, il2CppType.GetImplicitConversionTo(monoType)),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    };
                    conversionEnumMono.PutExtraData(methodBody);
                }

                // Conversion: mono -> enum
                var conversionMonoEnum = new InjectedMethodAnalysisContext(
                    type,
                    "op_Explicit",
                    instantiatedType,
                    MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.Static | MethodAttributes.SpecialName,
                    [monoType],
                    ["value"])
                {
                    IsInjected = true,
                };
                {
                    type.Methods.Add(conversionMonoEnum);
                    var methodBody = new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Call, il2CppType.GetImplicitConversionFrom(monoType)),
                            new Instruction(CilOpCodes.Call, conversionIl2CppEnum.MaybeMakeConcreteGeneric(type.GenericParameters, [])),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    };
                    conversionMonoEnum.PutExtraData(methodBody);
                }
                #endregion

                #region Equality Operators
                // ==
                {
                    var method = new InjectedMethodAnalysisContext(
                        type,
                        "op_Equality",
                        appContext.SystemTypes.SystemBooleanType,
                        MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                        [instantiatedType, instantiatedType])
                    {
                        IsInjected = true,
                    };

                    type.Methods.Add(method);
                    method.Overrides.Add(equalityOperators.GetMethodByName("op_Equality").MakeConcreteGeneric(equalityArguments, []));

                    method.PutExtraData(new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Ldfld, instantiatedValueField),
                            new Instruction(CilOpCodes.Ldfld, primitiveField),
                            new Instruction(CilOpCodes.Ldarg_1),
                            new Instruction(CilOpCodes.Ldfld, instantiatedValueField),
                            new Instruction(CilOpCodes.Ldfld, primitiveField),
                            new Instruction(CilOpCodes.Ceq),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    });
                }

                // !=
                {
                    var method = new InjectedMethodAnalysisContext(
                        type,
                        "op_Inequality",
                        appContext.SystemTypes.SystemBooleanType,
                        MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                        [instantiatedType, instantiatedType])
                    {
                        IsInjected = true,
                    };

                    type.Methods.Add(method);
                    method.Overrides.Add(equalityOperators.GetMethodByName("op_Inequality").MakeConcreteGeneric(equalityArguments, []));

                    method.PutExtraData(new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Ldfld, instantiatedValueField),
                            new Instruction(CilOpCodes.Ldfld, primitiveField),
                            new Instruction(CilOpCodes.Ldarg_1),
                            new Instruction(CilOpCodes.Ldfld, instantiatedValueField),
                            new Instruction(CilOpCodes.Ldfld, primitiveField),
                            new Instruction(CilOpCodes.Ceq),
                            new Instruction(CilOpCodes.Ldc_I4_0),
                            new Instruction(CilOpCodes.Ceq),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    });
                }
                #endregion

                #region Bitwise Operators
                var enumToMono = conversionEnumMono.MaybeMakeConcreteGeneric(type.GenericParameters, []);
                var monoToEnum = conversionMonoEnum.MaybeMakeConcreteGeneric(type.GenericParameters, []);

                // &
                {
                    var method = new InjectedMethodAnalysisContext(
                        type,
                        "op_BitwiseAnd",
                        instantiatedType,
                        MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                        [instantiatedType, instantiatedType])
                    {
                        IsInjected = true,
                    };

                    type.Methods.Add(method);
                    method.Overrides.Add(bitwiseOperators.GetMethodByName("op_BitwiseAnd").MakeConcreteGeneric(bitwiseArguments, []));

                    method.PutExtraData(new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Call, enumToMono),
                            new Instruction(CilOpCodes.Ldarg_1),
                            new Instruction(CilOpCodes.Call, enumToMono),
                            new Instruction(CilOpCodes.And),
                            new Instruction(CilOpCodes.Call, monoToEnum),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    });
                }

                // |
                {
                    var method = new InjectedMethodAnalysisContext(
                        type,
                        "op_BitwiseOr",
                        instantiatedType,
                        MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                        [instantiatedType, instantiatedType])
                    {
                        IsInjected = true,
                    };

                    type.Methods.Add(method);
                    method.Overrides.Add(bitwiseOperators.GetMethodByName("op_BitwiseOr").MakeConcreteGeneric(bitwiseArguments, []));

                    method.PutExtraData(new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Call, enumToMono),
                            new Instruction(CilOpCodes.Ldarg_1),
                            new Instruction(CilOpCodes.Call, enumToMono),
                            new Instruction(CilOpCodes.Or),
                            new Instruction(CilOpCodes.Call, monoToEnum),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    });
                }

                // ^
                {
                    var method = new InjectedMethodAnalysisContext(
                        type,
                        "op_ExclusiveOr",
                        instantiatedType,
                        MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                        [instantiatedType, instantiatedType])
                    {
                        IsInjected = true,
                    };

                    type.Methods.Add(method);
                    method.Overrides.Add(bitwiseOperators.GetMethodByName("op_ExclusiveOr").MakeConcreteGeneric(bitwiseArguments, []));

                    method.PutExtraData(new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Call, enumToMono),
                            new Instruction(CilOpCodes.Ldarg_1),
                            new Instruction(CilOpCodes.Call, enumToMono),
                            new Instruction(CilOpCodes.Xor),
                            new Instruction(CilOpCodes.Call, monoToEnum),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    });
                }

                // ~
                {
                    var method = new InjectedMethodAnalysisContext(
                        type,
                        "op_OnesComplement",
                        instantiatedType,
                        MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig | MethodAttributes.SpecialName,
                        [instantiatedType])
                    {
                        IsInjected = true,
                    };

                    type.Methods.Add(method);
                    method.Overrides.Add(bitwiseOperators.GetMethodByName("op_OnesComplement").MakeConcreteGeneric(bitwiseArguments, []));

                    method.PutExtraData(new NativeMethodBody()
                    {
                        Instructions = [
                            new Instruction(CilOpCodes.Ldarg_0),
                            new Instruction(CilOpCodes.Call, enumToMono),
                            new Instruction(CilOpCodes.Not),
                            new Instruction(CilOpCodes.Call, monoToEnum),
                            new Instruction(CilOpCodes.Ret)
                        ]
                    });
                }
                #endregion
            }
        }
    }
}
