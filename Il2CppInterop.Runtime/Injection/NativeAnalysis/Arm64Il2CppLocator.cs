using System;
using System.Collections.Generic;
using System.Linq;
using Disarm;
using Disarm.InternalDisassembly;

namespace Il2CppInterop.Runtime.Injection.NativeAnalysis;

/// <summary>
/// Locates the internal IL2CPP functions that the injection hooks patch, on ARM64 builds of libil2cpp.
/// </summary>
internal sealed class Arm64Il2CppLocator
{
    /// <summary>
    /// Smallest function we're willing to hook: the common ARM64 absolute detours are 12-16 bytes
    /// (<c>adrp/add/br</c> or <c>ldr x17, #8; br x17; .quad target</c>).
    /// </summary>
    public const int MinimumHookableSize = 16;

    private readonly ElfImage _image;
    private readonly EhFrameFunctionTable? _functions;
    private readonly Func<string, ulong> _getExport;
    private readonly Action<string>? _trace;
    private readonly Dictionary<ulong, Arm64Function> _cache = new();

    public Arm64Il2CppLocator(ElfImage image, Func<string, ulong> getExport, Action<string>? trace = null, bool useUnwindTable = true)
    {
        _image = image;
        _getExport = getExport;
        _trace = trace;
        _functions = useUnwindTable ? EhFrameFunctionTable.TryCreate(image) : null;
        if (_functions == null)
            Trace("No usable .eh_frame_hdr found; falling back to heuristic function bounds (hook safety checks are weaker)");
        else
            Trace($"Function table: {_functions.Count} functions from .eh_frame_hdr");
    }

    public EhFrameFunctionTable? FunctionTable => _functions;

    private void Trace(string message) => _trace?.Invoke(message);

    private static string Hex(ulong value) => "0x" + value.ToString("X");

    private ulong Export(string name)
    {
        var address = _getExport(name);
        if (address == 0)
            throw new InvalidOperationException($"Export {name} not found");
        return address;
    }

    /// <summary>Decodes and analyses the function starting at <paramref name="address"/>.</summary>
    public Arm64Function Analyze(ulong address)
    {
        if (_cache.TryGetValue(address, out var cached))
            return cached;

        ulong? size = null;
        if (_functions != null && _functions.TryFindFunction(address, out var start, out var length))
        {
            // Analyse from the requested address to the end of the containing function. Normally they're the same.
            size = start + length - address;
        }

        var function = Arm64Function.Analyze(_image, address, size);
        _cache[address] = function;
        return function;
    }

    /// <summary>
    /// Follows functions that do nothing but pass their first <paramref name="argumentCount"/> arguments on to another
    /// function, e.g. <c>Class::FromName</c> (<c>b Image::ClassFromName</c>) or the <c>MetadataCache::X</c> to
    /// <c>GlobalMetadata::X</c> forwarders, and returns the function that actually does the work.
    /// </summary>
    public ulong FollowForwarders(ulong address, int argumentCount)
    {
        for (var depth = 0; depth < 8; depth++)
        {
            if (!IsForwarder(Analyze(address), argumentCount, out var next))
                return address;
            Trace($"  {Hex(address)} forwards to {Hex(next)}");
            address = next;
        }

        return address;
    }

    private static bool IsForwarder(Arm64Function function, int argumentCount, out ulong target)
    {
        target = 0;
        if (function.Exits.Count != 1)
            return false;
        var exit = function.Exits[0];
        if (exit.Kind != Arm64ExitKind.TailCall || !exit.ForwardsArguments(argumentCount))
            return false;

        // Only register moves are allowed before the branch: no memory access, no computation.
        for (var i = 0; i < exit.InstructionIndex; i++)
        {
            var mnemonic = function.Instructions[i].Mnemonic;
            if (mnemonic is not (Arm64Mnemonic.MOV or Arm64Mnemonic.MOVZ or Arm64Mnemonic.NOP or Arm64Mnemonic.BTI or Arm64Mnemonic.HINT))
                return false;
        }

        target = exit.Target;
        return true;
    }

    /// <summary>
    /// Checks that a detour can be written at <paramref name="address"/> without overwriting another function, and
    /// without any branch inside the function landing in the middle of the patched bytes.
    /// </summary>
    public bool IsSafeToHook(ulong address, out string reason)
    {
        if (!_image.IsExecutable(address))
        {
            reason = $"{Hex(address)} is not in an executable segment";
            return false;
        }

        if (_functions != null)
        {
            if (!_functions.TryFindFunction(address, out var start, out var size))
            {
                reason = $"no unwind entry covers {Hex(address)}";
                return false;
            }

            if (start != address)
            {
                reason = $"{Hex(address)} is inside the function at {Hex(start)}, not at its start";
                return false;
            }

            if (size < MinimumHookableSize)
            {
                reason = $"the function at {Hex(address)} is only {size} bytes long; a detour would overwrite the next function";
                return false;
            }
        }

        var function = Analyze(address);
        if (function.Size < MinimumHookableSize)
        {
            reason = $"the function at {Hex(address)} appears to be only {function.Size} bytes long";
            return false;
        }

        for (var i = 0; i < function.Instructions.Count; i++)
        {
            var ins = function.Instructions[i];
            if (ins.Mnemonic != Arm64Mnemonic.BL && Arm64Function.TryGetDirectBranchTarget(ins, out var target) &&
                target > address && target < address + MinimumHookableSize)
            {
                reason = $"the instruction at {Hex(ins.Address)} branches into the first {MinimumHookableSize} bytes of the function";
                return false;
            }
        }

        reason = string.Empty;
        return true;
    }

    private ulong Finish(string name, ulong address)
    {
        if (!IsSafeToHook(address, out var reason))
            throw new InvalidOperationException($"{name} resolved to {Hex(address)}, but it can't be hooked safely: {reason}");
        Trace($"{name} = {Hex(address)}");
        return address;
    }

    //
    // Class::FromIl2CppType(const Il2CppType* type, bool throwOnError)
    //
    // il2cpp_class_from_il2cpp_type(type) { return Class::FromIl2CppType(type /*, throwOnError = true */); }
    //

    public ulong FindClassFromIl2CppType()
    {
        const string name = "Class::FromIl2CppType";
        var target = FindCalleeFromExport("il2cpp_class_from_il2cpp_type", 2,
            exit => exit.Registers[0].IsArgument(0) && exit.Registers[1].IsConstant(1));

        // il2cpp_class_from_type is the same wrapper; if both are present they must agree.
        if (TryGetExport("il2cpp_class_from_type", out _))
        {
            try
            {
                var other = FindCalleeFromExport("il2cpp_class_from_type", 2,
                    exit => exit.Registers[0].IsArgument(0) && exit.Registers[1].IsConstant(1));
                if (other != target)
                    Trace($"Warning: il2cpp_class_from_type leads to {Hex(other)} instead of {Hex(target)}");
            }
            catch (Exception e)
            {
                Trace($"Cross-check through il2cpp_class_from_type failed: {e.Message}");
            }
        }

        return Finish(name, target);
    }

    //
    // Class::FromName(image, namespaze, name) { return Image::ClassFromName(image, namespaze, name); }
    //
    // Class::FromName is a one-instruction thunk (sometimes literally "b #+4" into Image::ClassFromName), so the
    // function that can actually be hooked is Image::ClassFromName. Every internal caller of Class::FromName ends
    // up there as well.
    //

    public ulong FindClassFromName()
    {
        const string name = "Class::FromName";
        var target = FindCalleeFromExport("il2cpp_class_from_name", 3, exit => exit.ForwardsArguments(3));
        return Finish(name, target);
    }

    private bool TryGetExport(string name, out ulong address)
    {
        address = _getExport(name);
        return address != 0;
    }

    /// <summary>
    /// Finds the single call or tail call in an exported wrapper that satisfies <paramref name="predicate"/>, then
    /// follows thunks that preserve the first <paramref name="argumentCount"/> arguments.
    /// </summary>
    private ulong FindCalleeFromExport(string export, int argumentCount, Func<Arm64Exit, bool> predicate)
    {
        var exportAddress = Export(export);
        var function = Analyze(exportAddress);
        var candidates = function.Exits
            .Where(e => e.Kind is Arm64ExitKind.Call or Arm64ExitKind.TailCall && predicate(e))
            .Select(e => e.Target)
            .Distinct()
            .ToList();

        Trace($"{export} @ {Hex(exportAddress)}: {string.Join(", ", function.Exits)}");

        if (candidates.Count != 1)
            throw new InvalidOperationException(
                $"Expected exactly one matching call in {export} at {Hex(exportAddress)}, found {candidates.Count}");

        return FollowForwarders(candidates[0], argumentCount);
    }

    //
    // MetadataCache::GetTypeInfoFromTypeDefinitionIndex(TypeDefinitionIndex index)   (GlobalMetadata:: in 2020.2+)
    //
    //   il2cpp_image_get_class(image, i) -> Image::GetType(image, i)
    //     <= 2020.1: -> MetadataCache::GetTypeInfoFromTypeDefinitionIndex(image->typeStart + i)
    //     >= 2020.2: -> MetadataCache::GetTypeInfoFromHandle(MetadataCache::GetAssemblyTypeHandle(image, i))
    //                -> GlobalMetadata::GetTypeInfoFromHandle(handle)
    //                -> GlobalMetadata::GetTypeInfoFromTypeDefinitionIndex(GetIndexForTypeDefinitionInternal(handle))
    //
    // Each step ends in a tail call, so we walk the tail calls until we reach a function with the fingerprint of
    // GetTypeInfoFromTypeDefinitionIndex: "if (index == -1) return NULL; ... s_TypeInfoDefinitionTable[index]",
    // i.e. a "cmn w0, #1" on the incoming index and an 8-byte scaled load indexed by it from a table pointer that
    // is itself loaded from a global.
    //

    public ulong FindGetTypeInfoFromTypeDefinitionIndex()
    {
        const string name = "MetadataCache::GetTypeInfoFromTypeDefinitionIndex";

        // Route 1: il2cpp_image_get_class -> Image::GetType -> [GetTypeInfoFromHandle ->] target
        var viaImageGetClass = WalkTailCallsTo(Export("il2cpp_image_get_class"), MatchesTypeInfoFromIndexFingerprint, "il2cpp_image_get_class");

        // Route 2: Image::ClassFromName ends in "return MetadataCache::GetTypeInfoFromHandle(iter->second)"
        // (GetTypeInfoFromTypeDefinitionIndex(index) before 2020.2).
        ulong viaClassFromName = 0;
        try
        {
            var classFromName = FindCalleeFromExport("il2cpp_class_from_name", 3, exit => exit.ForwardsArguments(3));
            viaClassFromName = WalkTailCallsTo(classFromName, MatchesTypeInfoFromIndexFingerprint, "Image::ClassFromName");
        }
        catch (Exception e)
        {
            Trace($"  Route through Image::ClassFromName failed: {e.Message}");
        }

        if (viaImageGetClass != 0 && viaClassFromName != 0 && viaImageGetClass != viaClassFromName)
            throw new InvalidOperationException(
                $"{name}: il2cpp_image_get_class leads to {Hex(viaImageGetClass)} but Image::ClassFromName leads to {Hex(viaClassFromName)}");

        var result = viaImageGetClass != 0 ? viaImageGetClass : viaClassFromName;
        if (result != 0)
            return Finish(name, result);

        Trace("Neither call chain led to GetTypeInfoFromTypeDefinitionIndex; scanning all functions");
        return Finish(name, ScanForGetTypeInfoFromTypeDefinitionIndex());
    }

    /// <summary>Fallback for <see cref="FindGetTypeInfoFromTypeDefinitionIndex"/>: fingerprint scan over every function.</summary>
    public ulong ScanForGetTypeInfoFromTypeDefinitionIndex() =>
        // GetTypeInfoFromTypeIndex(index, throwOnError) has the same shape over a different table, but reads x1.
        ScanForUniqueFunction(f => MatchesTypeInfoFromIndexFingerprint(f) && !ReadsArgument(f, 1), 48,
            "MetadataCache::GetTypeInfoFromTypeDefinitionIndex");

    /// <summary>
    /// Breadth-first walk along the calls a function's result comes from (tail calls, and calls whose return value
    /// reaches a <c>ret</c> unchanged) starting at <paramref name="start"/>, following argument-preserving thunks, until
    /// a function matching <paramref name="fingerprint"/> is found. Other calls aren't followed: their results are only
    /// inputs, and following them would wander into unrelated functions with a similar shape.
    /// </summary>
    private ulong WalkTailCallsTo(ulong start, Func<Arm64Function, bool> fingerprint, string description)
    {
        var queue = new Queue<(ulong Address, int Depth)>();
        var visited = new HashSet<ulong>();
        queue.Enqueue((start, 0));
        while (queue.Count > 0)
        {
            var (address, depth) = queue.Dequeue();
            if (!visited.Add(address) || depth > 6)
                continue;

            var function = Analyze(address);
            if (fingerprint(function))
            {
                Trace($"  {description}: {Hex(address)} matches after {depth} step(s)");
                return address;
            }

            foreach (var exit in function.Exits)
            {
                if (exit.Kind is Arm64ExitKind.TailCall or Arm64ExitKind.ConditionalTailCall)
                    queue.Enqueue((FollowForwarders(exit.Target, 1), depth + 1));

                // "return Callee(...)" that wasn't turned into a tail call (e.g. because a destructor runs first):
                // the call's result reaches a ret unchanged in x0.
                if (exit.Kind == Arm64ExitKind.Call && function.CallResultReachesReturn(exit.InstructionIndex))
                    queue.Enqueue((FollowForwarders(exit.Target, 1), depth + 1));
            }
        }

        Trace($"  {description}: no tail call chain from {Hex(start)} matched");
        return 0;
    }

    /// <summary>True if any instruction uses the incoming value of argument register <paramref name="index"/>.</summary>
    private static bool ReadsArgument(Arm64Function function, int index)
    {
        for (var i = 0; i < function.Instructions.Count; i++)
        {
            if (function.StateBefore(i) == null)
                continue;
            var ins = function.Instructions[i];
            if ((ins.Op1Kind == Arm64OperandKind.Register && function.ValueOf(i, ins.Op1Reg).IsArgument(index)) ||
                (ins.Op2Kind == Arm64OperandKind.Register && function.ValueOf(i, ins.Op2Reg).IsArgument(index)) ||
                (ins.Op3Kind == Arm64OperandKind.Register && function.ValueOf(i, ins.Op3Reg).IsArgument(index)) ||
                (ins.MemAddendReg != Arm64Register.INVALID && function.ValueOf(i, ins.MemAddendReg).IsArgument(index)))
                return true;
            // Stores and compare/test instructions read their first operand
            if (ins.Op0Kind == Arm64OperandKind.Register && (ins.Mnemonic is Arm64Mnemonic.STR or Arm64Mnemonic.STP or Arm64Mnemonic.STUR or
                    Arm64Mnemonic.CBZ or Arm64Mnemonic.CBNZ or Arm64Mnemonic.TBZ or Arm64Mnemonic.TBNZ or Arm64Mnemonic.CCMP or Arm64Mnemonic.CCMN) &&
                function.ValueOf(i, ins.Op0Reg).IsArgument(index))
                return true;
        }

        return false;
    }

    private bool MatchesTypeInfoFromIndexFingerprint(Arm64Function function) =>
        MatchesTypeInfoFromIndexFingerprint(function, out _);

    private static bool MatchesTypeInfoFromIndexFingerprint(Arm64Function function, out ulong tableGlobal)
    {
        tableGlobal = 0;
        var comparesWithMinusOne = false;
        for (var i = 0; i < function.Instructions.Count; i++)
        {
            var ins = function.Instructions[i];
            if (function.StateBefore(i) == null)
                continue;

            // cmn w0, #1  (decoded as adds wzr, w0, #1)  /  cmp w0, #-1 can't be encoded on ARM64
            if (ins.Mnemonic is Arm64Mnemonic.ADDS or Arm64Mnemonic.CMN && ins.Op2Kind == Arm64OperandKind.Immediate &&
                ins.Op2Imm == 1 && function.ValueOf(i, ins.Op1Reg).IsArgument(0))
            {
                comparesWithMinusOne = true;
                continue;
            }

            // ldr xN, [table, w0, sxtw #3]  where table = *global
            if (comparesWithMinusOne && ins.Mnemonic == Arm64Mnemonic.LDR && ins.MemAddendReg != Arm64Register.INVALID &&
                ins.MemExtendOrShiftAmount == 3 && function.ValueOf(i, ins.MemAddendReg).IsArgument(0))
            {
                var table = function.ValueOf(i, ins.MemBase);
                if (table.Kind == SymbolicValueKind.Load && table.Base?.Kind == SymbolicValueKind.GlobalAddress)
                {
                    tableGlobal = (ulong)(table.Base.Value + table.Value);
                    return true;
                }
            }
        }

        return false;
    }

    //
    // Class::GetFieldDefaultValue(const FieldInfo* field, const Il2CppType** type)
    //
    //   il2cpp_field_static_get_value(field, value) -> Field::StaticGetValue(field, value)
    //     -> Field::StaticGetValueInternal(field, value, ...)
    //          if (field->type->attrs & FIELD_ATTRIBUTE_LITERAL)  { GetDefaultFieldValue(field, value); return; }
    //     -> Field::GetDefaultFieldValue(field, value)
    //          data = Class::GetFieldDefaultValue(field, &type);
    //
    // In 2020.2+ Class::GetFieldDefaultValue is "return MetadataCache::GetFieldDefaultValue(field, type)", which in
    // turn is "return GlobalMetadata::GetFieldDefaultValue(field, type)": two thunks with the same signature. We
    // hook the innermost one, which every caller funnels into.
    //
    // We look for the LITERAL test semantically (a test of bit 6 of the byte at field->type + 8, the low byte of
    // Il2CppType::attrs), take the literal path, and pick the first call that passes the field in x0 and a stack
    // address in x1 (the "&type" out parameter), stepping into GetDefaultFieldValue if it wasn't inlined.
    //

    private const int FieldInfoTypeOffset = 8; // FieldInfo { const char* name; const Il2CppType* type; ... }
    private const int Il2CppTypeAttrsOffset = 8; // Il2CppType { void* data; uint16_t attrs; ... }
    private const int FieldAttributeLiteralBit = 6; // FIELD_ATTRIBUTE_LITERAL = 0x0040

    public ulong FindClassGetFieldDefaultValue()
    {
        const string name = "Class::GetFieldDefaultValue";
        var queue = new Queue<(ulong Address, int Depth)>();
        var visited = new HashSet<ulong>();
        queue.Enqueue((FollowForwarders(Export("il2cpp_field_static_get_value"), 2), 0));

        while (queue.Count > 0)
        {
            var (address, depth) = queue.Dequeue();
            if (!visited.Add(address) || depth > 4)
                continue;

            var function = Analyze(address);
            if (TryFindLiteralPath(function, out var literalPath))
            {
                Trace($"  {Hex(address)} tests FIELD_ATTRIBUTE_LITERAL; literal path at {Hex(literalPath)}");
                var getter = FindDefaultValueGetterOnPath(function, literalPath);
                if (getter != 0)
                {
                    var target = FollowForwarders(getter, 2);
                    if (!WritesThroughSecondArgument(Analyze(target)))
                        Trace($"Warning: {Hex(target)} doesn't visibly store through its Il2CppType** parameter");
                    return Finish(name, target);
                }
            }

            // Keep walking callees that still receive the field as their first argument.
            foreach (var exit in function.Exits)
            {
                if (exit.IsDirectTransfer && exit.Registers[0].IsArgument(0))
                    queue.Enqueue((FollowForwarders(exit.Target, 2), depth + 1));
            }
        }

        throw new InvalidOperationException($"Couldn't find {name} through il2cpp_field_static_get_value");
    }

    private static bool IsFieldAttrsLowByte(SymbolicValue value) =>
        value.IsLoadFrom(type => type.IsLoadFrom(field => field.IsArgument(0), FieldInfoTypeOffset), Il2CppTypeAttrsOffset);

    /// <summary>Finds "if (field->type->attrs &amp; FIELD_ATTRIBUTE_LITERAL)" and returns the address the literal case continues at.</summary>
    private static bool TryFindLiteralPath(Arm64Function function, out ulong literalPath)
    {
        literalPath = 0;
        for (var i = 0; i < function.Instructions.Count; i++)
        {
            var ins = function.Instructions[i];
            if (function.StateBefore(i) == null)
                continue;

            if (ins.Mnemonic is Arm64Mnemonic.TBNZ or Arm64Mnemonic.TBZ && ins.Op1Imm == FieldAttributeLiteralBit &&
                IsFieldAttrsLowByte(function.ValueOf(i, ins.Op0Reg)))
            {
                var taken = (ulong)((long)ins.Address + ins.Op2Imm);
                literalPath = ins.Mnemonic == Arm64Mnemonic.TBNZ ? taken : ins.Address + 4;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Walks the literal path and returns the target of the first call that looks like
    /// <c>Class::GetFieldDefaultValue(field, &amp;type)</c>, looking one level into
    /// <c>Field::GetDefaultFieldValue(field, value)</c> if that wasn't inlined.
    /// </summary>
    private ulong FindDefaultValueGetterOnPath(Arm64Function function, ulong start)
    {
        // The literal path may itself be a (conditional) tail call straight into Field::GetDefaultFieldValue.
        if (!function.Contains(start))
            return FindGetterIn(FollowForwarders(start, 2));

        var index = function.IndexOf(start);
        for (var steps = 0; index >= 0 && index < function.Instructions.Count && steps < 128; steps++)
        {
            var ins = function.Instructions[index];
            var exit = function.Exits.FirstOrDefault(e => e.InstructionIndex == index);
            if (exit.Registers != null && exit.IsDirectTransfer && exit.Registers[0].IsArgument(0))
            {
                if (exit.Registers[1].IsStackAddress)
                    return exit.Target; // GetDefaultFieldValue was inlined
                if (exit.Registers[1].IsArgument(1))
                    return FindGetterIn(FollowForwarders(exit.Target, 2)); // Field::GetDefaultFieldValue(field, value)
            }

            if (exit.Registers != null && exit.Kind is Arm64ExitKind.TailCall or Arm64ExitKind.Return or Arm64ExitKind.IndirectJump)
                break;

            if (ins.Mnemonic == Arm64Mnemonic.B && ins.MnemonicConditionCode == Arm64ConditionCode.NONE &&
                Arm64Function.TryGetDirectBranchTarget(ins, out var target) && function.Contains(target))
                index = function.IndexOf(target);
            else
                index++;
        }

        return 0;
    }

    private ulong FindGetterIn(ulong getDefaultFieldValue)
    {
        var function = Analyze(getDefaultFieldValue);
        var call = function.Exits.FirstOrDefault(e =>
            e.IsDirectTransfer && e.Registers[0].IsArgument(0) && e.Registers[1].IsStackAddress);
        if (call.Registers == null)
        {
            Trace($"  No (field, &type) call in {Hex(getDefaultFieldValue)}: {string.Join(", ", function.Exits)}");
            return 0;
        }

        Trace($"  Field::GetDefaultFieldValue = {Hex(getDefaultFieldValue)}, calls {Hex(call.Target)}");
        return call.Target;
    }

    private static bool WritesThroughSecondArgument(Arm64Function function)
    {
        for (var i = 0; i < function.Instructions.Count; i++)
        {
            var ins = function.Instructions[i];
            if (function.StateBefore(i) == null || ins.Mnemonic is not (Arm64Mnemonic.STR or Arm64Mnemonic.STUR))
                continue;
            if (ins.MemAddendReg == Arm64Register.INVALID && ins.MemOffset == 0 && function.ValueOf(i, ins.MemBase).IsArgument(1))
                return true;
        }

        return false;
    }

    //
    // Class::Init(Il2CppClass* klass)
    //
    //   if (!klass->initialized) { FastAutoLock lock(&g_MetadataLock); InitLocked(klass, lock); }
    //
    // il2cpp_array_new_specific(klass, n) -> Array::NewSpecific(klass, n), whose first statement is Class::Init(klass).
    // The fingerprint doesn't depend on where the "initialized" bit lives (it moves between versions): a bit test on a
    // field of klass, and a call that passes klass plus a stack address (the lock) to InitLocked.
    // If that route doesn't produce a match, other exports that initialise their class argument vote on a candidate.
    //

    private static readonly string[] s_ClassInitVoters =
    [
        "il2cpp_array_new_specific", "il2cpp_runtime_class_init", "il2cpp_object_new", "il2cpp_class_get_methods",
        "il2cpp_class_get_fields", "il2cpp_class_get_method_from_name", "il2cpp_class_get_field_from_name",
        "il2cpp_class_get_nested_types", "il2cpp_class_get_properties", "il2cpp_value_box", "il2cpp_class_has_references",
    ];

    public ulong FindClassInit()
    {
        const string name = "Class::Init";

        // Route: Array::NewSpecific's first call with klass in x0
        try
        {
            var newSpecific = FindCalleeFromExport("il2cpp_array_new_specific", 2, exit => exit.ForwardsArguments(2));
            var first = Analyze(newSpecific).Exits.FirstOrDefault(e => e.Kind == Arm64ExitKind.Call && e.Registers[0].IsArgument(0));
            if (first.Target != 0)
            {
                var candidate = FollowForwarders(first.Target, 1);
                if (MatchesClassInitFingerprint(Analyze(candidate)))
                    return Finish(name, candidate);
                Trace($"  Array::NewSpecific's first call {Hex(candidate)} doesn't look like Class::Init");
            }
        }
        catch (Exception e)
        {
            Trace($"  Route through il2cpp_array_new_specific failed: {e.Message}");
        }

        // Fallback: callees (two levels deep) of exports that initialise their class argument, by vote
        var votes = new Dictionary<ulong, int>();
        foreach (var export in s_ClassInitVoters)
        {
            if (!TryGetExport(export, out var exportAddress))
                continue;
            var seen = new HashSet<ulong>();
            foreach (var callee in ClassArgumentCallees(exportAddress, depth: 2))
            {
                if (seen.Add(callee) && MatchesClassInitFingerprint(Analyze(callee)))
                    votes[callee] = votes.GetValueOrDefault(callee) + 1;
            }
        }

        Trace($"  Class::Init votes: {string.Join(", ", votes.Select(v => $"{Hex(v.Key)}={v.Value}"))}");
        var ranked = votes.OrderByDescending(v => v.Value).ToList();
        // Class::SetupFields has the same shape ("if (!flag) { lock; ...Locked(klass, lock); }"), so only accept a clear
        // majority: initialising a class with the wrong function would be worse than failing.
        if (ranked.Count == 0 || (ranked.Count > 1 && ranked[0].Value < ranked[1].Value * 2))
            throw new InvalidOperationException($"Couldn't find {name}: {ranked.Count} candidate(s) without a clear winner");
        return Finish(name, ranked[0].Key);
    }

    /// <summary>Direct callees that receive the caller's first argument in x0, following them up to <paramref name="depth"/> levels.</summary>
    private IEnumerable<ulong> ClassArgumentCallees(ulong start, int depth)
    {
        var frontier = new List<ulong> { start };
        for (var level = 0; level < depth; level++)
        {
            var next = new List<ulong>();
            foreach (var address in frontier)
            {
                foreach (var exit in Analyze(address).Exits)
                {
                    if (!exit.IsDirectTransfer || !exit.Registers[0].IsArgument(0))
                        continue;
                    var callee = FollowForwarders(exit.Target, 1);
                    next.Add(callee);
                    yield return callee;
                }
            }

            frontier = next;
        }
    }

    private static bool MatchesClassInitFingerprint(Arm64Function function)
    {
        if (function.Size > 0x400)
            return false; // Class::Init is small; InitLocked and friends are not

        var testsFlagOfArgument = false;
        for (var i = 0; i < function.Instructions.Count; i++)
        {
            var ins = function.Instructions[i];
            if (function.StateBefore(i) == null || ins.Mnemonic is not (Arm64Mnemonic.TBZ or Arm64Mnemonic.TBNZ))
                continue;
            var tested = function.ValueOf(i, ins.Op0Reg);
            if (tested.Kind == SymbolicValueKind.Load && tested.Base != null &&
                (tested.Base.IsArgument(0) || (tested.Base.Kind == SymbolicValueKind.Offset && tested.Base.Base?.IsArgument(0) == true)))
            {
                testsFlagOfArgument = true;
                break;
            }
        }

        return testsFlagOfArgument && function.Exits.Any(e =>
            e.IsDirectTransfer && e.Registers[0].IsArgument(0) && e.Registers[1].IsStackAddress);
    }

    // Fallback: fingerprint scan over every function in the unwind table
    private ulong ScanForUniqueFunction(Func<Arm64Function, bool> fingerprint, int maxInstructions, string name)
    {
        if (_functions == null)
            throw new InvalidOperationException($"Couldn't find {name}, and there is no function table to scan");

        var matches = new List<ulong>();
        for (var i = 0; i < _functions.Count; i++)
        {
            var start = _functions.GetStart(i);
            if (!_functions.TryFindFunction(start, out _, out var size) || size < MinimumHookableSize || !_image.IsExecutable(start))
                continue;

            // Cheap pre-filter: the fingerprint needs a "cmn w0, #1" (adds wzr, w0, #1 = 0x3100041F) near the start.
            var prefix = _image.Read(start, (int)Math.Min(size, (ulong)maxInstructions * 4));
            if (!ContainsWord(prefix, 0x3100041F))
                continue;

            var function = Arm64Function.Analyze(_image, start, Math.Min(size, (ulong)maxInstructions * 4));
            if (fingerprint(function))
                matches.Add(start);
        }

        Trace($"  Scan found {matches.Count} match(es): {string.Join(", ", matches.Select(Hex))}");
        if (matches.Count != 1)
            throw new InvalidOperationException($"Couldn't find {name}: the fingerprint scan found {matches.Count} candidates");
        return matches[0];
    }

    private static bool ContainsWord(ReadOnlySpan<byte> bytes, uint word)
    {
        for (var i = 0; i + 4 <= bytes.Length; i += 4)
            if (BitConverter.ToUInt32(bytes.Slice(i, 4)) == word)
                return true;
        return false;
    }
}
