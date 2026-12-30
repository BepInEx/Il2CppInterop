using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Disarm;
using Disarm.InternalDisassembly;

namespace Il2CppInterop.Runtime.Injection.NativeAnalysis;

internal enum Arm64ExitKind : byte
{
    /// <summary><c>bl target</c></summary>
    Call,

    /// <summary><c>blr xN</c></summary>
    IndirectCall,

    /// <summary>An unconditional <c>b</c> to an address outside of the function.</summary>
    TailCall,

    /// <summary>A conditional branch (<c>b.cond</c>/<c>cbz</c>/<c>cbnz</c>/<c>tbz</c>/<c>tbnz</c>) to an address outside of the function.</summary>
    ConditionalTailCall,

    /// <summary><c>br xN</c> (jump tables or indirect tail calls).</summary>
    IndirectJump,

    /// <summary><c>ret</c></summary>
    Return,
}

/// <summary>A place where control leaves a function, together with the symbolic argument registers at that point.</summary>
internal readonly struct Arm64Exit(Arm64ExitKind kind, ulong site, ulong target, int instructionIndex, SymbolicValue[] registers)
{
    public Arm64ExitKind Kind { get; } = kind;
    public ulong Site { get; } = site;

    /// <summary>The branch target for direct calls and tail calls, 0 otherwise.</summary>
    public ulong Target { get; } = target;

    public int InstructionIndex { get; } = instructionIndex;

    /// <summary>Values of x0..x30 and sp (index 31) right before the exit instruction executes.</summary>
    public SymbolicValue[] Registers { get; } = registers;

    public bool IsDirectTransfer => Kind is Arm64ExitKind.Call or Arm64ExitKind.TailCall or Arm64ExitKind.ConditionalTailCall;

    /// <summary>True if x0..x(count-1) at this exit are exactly the function's own first <paramref name="count"/> arguments.</summary>
    public bool ForwardsArguments(int count)
    {
        for (var i = 0; i < count; i++)
            if (!Registers[i].IsArgument(i))
                return false;
        return true;
    }

    public override string ToString() =>
        $"{Kind} @0x{Site:X} -> 0x{Target:X} (x0={Registers[0]}, x1={Registers[1]}, x2={Registers[2]})";
}

/// <summary>
/// A decoded ARM64 function plus the result of a small forward dataflow analysis over its control flow graph: for
/// every reachable instruction, a symbolic value for every general purpose register, and a list of every call and
/// tail call with the argument registers at that site.
/// </summary>
/// <remarks>
/// The analysis is deliberately simple (values merge to <see cref="SymbolicValue.Unknown"/> as soon as two paths
/// disagree, stack memory isn't modelled), which is enough to decide things like "this call passes the caller's
/// arguments through unchanged" or "this branch tests bit 6 of field-&gt;type-&gt;attrs".
/// </remarks>
internal sealed class Arm64Function
{
    /// <summary>Upper bound on the number of instructions analysed; larger functions are analysed up to this point.</summary>
    public const int MaxInstructions = 8192;

    private const int RegisterCount = 32; // x0..x30 + sp
    private const int SP = 31;

    private static readonly bool[] s_IsLoad;
    private static readonly bool[] s_IsStore;

    static Arm64Function()
    {
        var names = Enum.GetNames<Arm64Mnemonic>();
        var values = Enum.GetValues<Arm64Mnemonic>();
        var max = 0;
        foreach (var v in values) max = Math.Max(max, (int)v);
        s_IsLoad = new bool[max + 1];
        s_IsStore = new bool[max + 1];
        for (var i = 0; i < names.Length; i++)
        {
            var name = names[i];
            var index = (int)values[i];
            s_IsLoad[index] = name.StartsWith("LD", StringComparison.Ordinal);
            s_IsStore[index] = name.StartsWith("ST", StringComparison.Ordinal);
        }
    }

    private readonly SymbolicValue[]?[] _stateIn;

    private Arm64Function(ulong start, ulong size, bool sizeIsExact, List<Arm64Instruction> instructions, uint[] raw)
    {
        Start = start;
        Size = size;
        SizeIsExact = sizeIsExact;
        Instructions = instructions;
        RawInstructions = raw;
        _stateIn = new SymbolicValue[instructions.Count][];
        Exits = new List<Arm64Exit>();
    }

    public ulong Start { get; }

    /// <summary>Size of the function in bytes.</summary>
    public ulong Size { get; }

    /// <summary>True if <see cref="Size"/> comes from unwind information rather than a heuristic.</summary>
    public bool SizeIsExact { get; }

    public ulong End => Start + Size;

    public IReadOnlyList<Arm64Instruction> Instructions { get; }

    public uint[] RawInstructions { get; }

    /// <summary>Calls, tail calls and returns, in instruction order.</summary>
    public List<Arm64Exit> Exits { get; }

    public bool Contains(ulong address) => address >= Start && address < End;

    /// <summary>Returns the index of the instruction at <paramref name="address"/>, or -1 if it isn't part of the analysed range.</summary>
    public int IndexOf(ulong address)
    {
        if (address < Start || (address - Start) % 4 != 0)
            return -1;
        var index = (long)((address - Start) / 4);
        return index < Instructions.Count ? (int)index : -1;
    }

    /// <summary>Register state before the instruction at <paramref name="index"/> executes, or null if it is unreachable.</summary>
    public SymbolicValue[]? StateBefore(int index) => _stateIn[index];

    /// <summary>Symbolic value of a register operand right before the instruction at <paramref name="index"/>.</summary>
    public SymbolicValue ValueOf(int index, Arm64Register register)
    {
        var state = _stateIn[index];
        if (state == null)
            return SymbolicValue.Unknown;
        var gpr = GprIndex(register);
        if (gpr < 0)
            return SymbolicValue.Unknown;
        // Outside of the SP-context encodings, register 31 is the zero register.
        if (gpr == SP && !UsesSpForRegister31(RawInstructions[index]))
            return SymbolicValue.Zero;
        return state[gpr];
    }

    /// <summary>
    /// True if the return value of the call at instruction <paramref name="callIndex"/> can reach a <c>ret</c>
    /// unchanged in x0 along the straight-line path after it (following unconditional local branches). Unlike the
    /// merged register state, this is path specific, so "return found ? Lookup(x) : NULL" still counts.
    /// </summary>
    public bool CallResultReachesReturn(int callIndex)
    {
        var index = callIndex + 1;
        for (var steps = 0; steps < 64 && index >= 0 && index < Instructions.Count; steps++)
        {
            var ins = Instructions[index];
            if (ins.Mnemonic is Arm64Mnemonic.RET or Arm64Mnemonic.RETAA or Arm64Mnemonic.RETAB)
                return true;
            if (ins.Mnemonic is Arm64Mnemonic.BL or Arm64Mnemonic.BLR or Arm64Mnemonic.BR || WritesX0(ins))
                return false;
            if (ins.Mnemonic == Arm64Mnemonic.B && ins.MnemonicConditionCode == Arm64ConditionCode.NONE)
            {
                if (!TryGetBranchTarget(ins, out var target) || !Contains(target))
                    return false;
                index = IndexOf(target);
                continue;
            }

            index++; // conditional branches: stay on the fall-through path
        }

        return false;
    }

    private static bool WritesX0(in Arm64Instruction ins)
    {
        var mnemonic = (int)ins.Mnemonic;
        if (s_IsStore[mnemonic] || IsConditionalBranch(ins) || ins.Mnemonic is Arm64Mnemonic.CMP or Arm64Mnemonic.CMN or
                Arm64Mnemonic.TST or Arm64Mnemonic.CCMP or Arm64Mnemonic.CCMN or Arm64Mnemonic.NOP or Arm64Mnemonic.HINT or Arm64Mnemonic.BTI)
            return false;
        if (ins.Op0Kind == Arm64OperandKind.Register && ins.Op0Reg is Arm64Register.X0 or Arm64Register.W0)
            return true;
        // Loads of a register pair
        return s_IsLoad[mnemonic] && ins.Op1Kind == Arm64OperandKind.Register && ins.Op1Reg is Arm64Register.X0 or Arm64Register.W0;
    }

    /// <summary>
    /// Decodes and analyses the function that starts at <paramref name="start"/>. When <paramref name="size"/> is
    /// null (no unwind information), the end of the function is guessed as the first terminator that isn't skipped
    /// over by a forward local branch.
    /// </summary>
    public static Arm64Function Analyze(ElfImage image, ulong start, ulong? size)
    {
        var exact = size.HasValue;
        var byteCount = (int)Math.Min(size ?? (ulong)MaxInstructions * 4, (ulong)MaxInstructions * 4);
        var bytes = image.Read(start, byteCount);
        bytes = bytes[..(bytes.Length & ~3)];
        if (bytes.IsEmpty)
            throw new ArgumentException($"Address 0x{start:X} is not mapped by the image");

        var raw = MemoryMarshal.Cast<byte, uint>(bytes).ToArray();
        // IgnoreErrors keeps the output 1:1 with the input words: undecodable words come back as INVALID.
        var instructions = new List<Arm64Instruction>(raw.Length);
        instructions.AddRange(Disassembler.Disassemble(bytes.ToArray(), start, Disassembler.Options.IgnoreErrors));

        if (!exact)
        {
            var end = GuessEnd(instructions, start);
            instructions.RemoveRange(end, instructions.Count - end);
            Array.Resize(ref raw, end);
        }

        var function = new Arm64Function(start, exact ? size!.Value : (ulong)instructions.Count * 4, exact, instructions, raw);
        function.Run();
        return function;
    }

    private static int GuessEnd(List<Arm64Instruction> instructions, ulong start)
    {
        ulong furthestLocalTarget = 0;
        for (var i = 0; i < instructions.Count; i++)
        {
            var ins = instructions[i];

            // An unconditional transfer that isn't jumped over by an earlier forward branch ends the function. This is
            // checked before looking at its own target, so that "b #+4" thunks end right there.
            var terminator = ins.Mnemonic is Arm64Mnemonic.RET or Arm64Mnemonic.BR ||
                             (ins.Mnemonic == Arm64Mnemonic.B && ins.MnemonicConditionCode == Arm64ConditionCode.NONE);
            if (terminator && ins.Address >= furthestLocalTarget)
                return i + 1;

            if (ins.Mnemonic != Arm64Mnemonic.BL && TryGetBranchTarget(ins, out var target) && target > ins.Address &&
                target - start < (ulong)instructions.Count * 4 && target - ins.Address <= 0x1000)
            {
                // Only trust nearby forward targets; far ones are almost certainly tail calls.
                furthestLocalTarget = Math.Max(furthestLocalTarget, target);
            }
        }

        return instructions.Count;
    }

    private static bool TryGetBranchTarget(in Arm64Instruction ins, out ulong target)
    {
        target = 0;
        switch (ins.Mnemonic)
        {
            case Arm64Mnemonic.B:
            case Arm64Mnemonic.BL:
                if (ins.Op0Kind != Arm64OperandKind.ImmediatePcRelative) return false;
                target = ins.Op0PcRelImm;
                return true;
            case Arm64Mnemonic.CBZ:
            case Arm64Mnemonic.CBNZ:
                if (ins.Op1Kind != Arm64OperandKind.ImmediatePcRelative) return false;
                target = ins.Op1PcRelImm;
                return true;
            case Arm64Mnemonic.TBZ:
            case Arm64Mnemonic.TBNZ:
                if (ins.Op2Kind != Arm64OperandKind.ImmediatePcRelative) return false;
                target = (ulong)((long)ins.Address + ins.Op2Imm);
                return true;
            default:
                return false;
        }
    }

    public static bool IsConditionalBranch(in Arm64Instruction ins) =>
        ins.Mnemonic is Arm64Mnemonic.CBZ or Arm64Mnemonic.CBNZ or Arm64Mnemonic.TBZ or Arm64Mnemonic.TBNZ ||
        (ins.Mnemonic == Arm64Mnemonic.B && ins.MnemonicConditionCode != Arm64ConditionCode.NONE);

    /// <summary>Gets the target of a direct branch instruction (b, b.cond, bl, cbz, cbnz, tbz, tbnz).</summary>
    public static bool TryGetDirectBranchTarget(in Arm64Instruction ins, out ulong target) => TryGetBranchTarget(ins, out target);

    private static int GprIndex(Arm64Register register)
    {
        if (register >= Arm64Register.X0 && register <= Arm64Register.X31)
            return register - Arm64Register.X0;
        if (register >= Arm64Register.W0 && register <= Arm64Register.W31)
            return register - Arm64Register.W0;
        return -1;
    }

    private static bool IsW(Arm64Register register) => register >= Arm64Register.W0 && register <= Arm64Register.W31;

    /// <summary>
    /// Register number 31 means SP for ADD/SUB (immediate or extended register) without flag setting and for the base
    /// register of loads and stores; everywhere else it is the zero register. Disarm prints both as X31/W31, so the
    /// raw encoding decides.
    /// </summary>
    private static bool UsesSpForRegister31(uint raw)
    {
        // ADD/SUB (immediate), S == 0:          sf op 0 100010 ...
        if ((raw & 0x3F800000) == 0x11000000) return true;
        // ADD/SUB (extended register), S == 0:  sf op 0 01011 00 1 ...
        if ((raw & 0x3FE00000) == 0x0B200000) return true;
        return false;
    }

    private void Run()
    {
        var count = Instructions.Count;
        if (count == 0)
            return;

        var exits = new SortedDictionary<int, Arm64Exit>();
        var initial = new SymbolicValue[RegisterCount];
        for (var i = 0; i < RegisterCount; i++)
            initial[i] = i < 8 ? SymbolicValue.Argument(i) : SymbolicValue.Unknown;
        initial[SP] = SymbolicValue.Stack(0);
        _stateIn[0] = initial;

        var worklist = new Stack<int>();
        var queued = new bool[count];
        worklist.Push(0);
        queued[0] = true;
        var work = 0;

        while (worklist.Count > 0 && work++ < count * 16)
        {
            var index = worklist.Pop();
            queued[index] = false;
            var state = (SymbolicValue[])_stateIn[index]!.Clone();
            var ins = Instructions[index];
            var raw = RawInstructions[index];

            var fallsThrough = true;
            var hasLocalTarget = false;
            var localTarget = 0;

            if (ins.Mnemonic == Arm64Mnemonic.BL || ins.Mnemonic == Arm64Mnemonic.BLR ||
                ins.Mnemonic is Arm64Mnemonic.BLRAA or Arm64Mnemonic.BLRAAZ or Arm64Mnemonic.BLRAB or Arm64Mnemonic.BLRABZ)
            {
                var direct = ins.Mnemonic == Arm64Mnemonic.BL && ins.Op0Kind == Arm64OperandKind.ImmediatePcRelative;
                exits[index] = new Arm64Exit(direct ? Arm64ExitKind.Call : Arm64ExitKind.IndirectCall, ins.Address,
                    direct ? ins.Op0PcRelImm : 0, index, (SymbolicValue[])state.Clone());
                for (var r = 0; r <= 18; r++)
                    state[r] = SymbolicValue.Unknown;
                state[30] = SymbolicValue.Unknown;
                state[0] = SymbolicValue.CallResult(ins.Address);
            }
            else if (ins.Mnemonic is Arm64Mnemonic.RET or Arm64Mnemonic.RETAA or Arm64Mnemonic.RETAB)
            {
                exits[index] = new Arm64Exit(Arm64ExitKind.Return, ins.Address, 0, index, (SymbolicValue[])state.Clone());
                fallsThrough = false;
            }
            else if (ins.Mnemonic is Arm64Mnemonic.BR or Arm64Mnemonic.BRAA or Arm64Mnemonic.BRAAZ or Arm64Mnemonic.BRAB or Arm64Mnemonic.BRABZ)
            {
                exits[index] = new Arm64Exit(Arm64ExitKind.IndirectJump, ins.Address, 0, index, (SymbolicValue[])state.Clone());
                fallsThrough = false;
            }
            else if (TryGetBranchTarget(ins, out var target))
            {
                var conditional = IsConditionalBranch(ins);
                fallsThrough = conditional;
                if (Contains(target))
                {
                    var targetIndex = IndexOf(target);
                    if (targetIndex >= 0)
                    {
                        hasLocalTarget = true;
                        localTarget = targetIndex;
                    }
                }
                else
                {
                    exits[index] = new Arm64Exit(conditional ? Arm64ExitKind.ConditionalTailCall : Arm64ExitKind.TailCall,
                        ins.Address, target, index, (SymbolicValue[])state.Clone());
                }
            }
            else
            {
                Step(ins, raw, state);
            }

            if (hasLocalTarget)
                Propagate(localTarget, state, worklist, queued);
            if (fallsThrough && index + 1 < count)
                Propagate(index + 1, state, worklist, queued);
        }

        Exits.AddRange(exits.Values);
    }

    private void Propagate(int target, SymbolicValue[] state, Stack<int> worklist, bool[] queued)
    {
        var existing = _stateIn[target];
        var changed = false;
        if (existing == null)
        {
            _stateIn[target] = (SymbolicValue[])state.Clone();
            changed = true;
        }
        else
        {
            for (var r = 0; r < RegisterCount; r++)
            {
                var joined = SymbolicValue.Join(existing[r], state[r]);
                if (!ReferenceEquals(joined, existing[r]) && !joined.Equals(existing[r]))
                {
                    existing[r] = joined;
                    changed = true;
                }
            }
        }

        if (changed && !queued[target])
        {
            queued[target] = true;
            worklist.Push(target);
        }
    }

    private static SymbolicValue Read(SymbolicValue[] state, Arm64Register register, bool spContext)
    {
        var gpr = GprIndex(register);
        if (gpr < 0) return SymbolicValue.Unknown;
        if (gpr == SP && !spContext) return SymbolicValue.Zero;
        return state[gpr];
    }

    private static void Write(SymbolicValue[] state, Arm64Register register, SymbolicValue value, bool spContext)
    {
        var gpr = GprIndex(register);
        if (gpr < 0) return;
        if (gpr == SP && !spContext) return; // write to the zero register
        if (IsW(register) && value.Kind == SymbolicValueKind.Constant)
            value = SymbolicValue.Constant((uint)value.Value);
        state[gpr] = value;
    }

    private static void Step(in Arm64Instruction ins, uint raw, SymbolicValue[] state)
    {
        var spContext = UsesSpForRegister31(raw);
        var mnemonic = ins.Mnemonic;

        switch (mnemonic)
        {
            case Arm64Mnemonic.INVALID:
            case Arm64Mnemonic.UNIMPLEMENTED:
                // We don't know what this writes: assume everything but sp, so that it can only ever cost a match.
                for (var r = 0; r < SP; r++)
                    state[r] = SymbolicValue.Unknown;
                return;

            case Arm64Mnemonic.NOP:
            case Arm64Mnemonic.HINT:
            case Arm64Mnemonic.BTI:
            case Arm64Mnemonic.PACIASP:
            case Arm64Mnemonic.PACIBSP:
            case Arm64Mnemonic.AUTIASP:
            case Arm64Mnemonic.AUTIBSP:
            case Arm64Mnemonic.PRFM:
            case Arm64Mnemonic.PRFUM:
            case Arm64Mnemonic.CCMP:
            case Arm64Mnemonic.CCMN:
            case Arm64Mnemonic.CMP:
            case Arm64Mnemonic.CMN:
            case Arm64Mnemonic.TST:
                return;

            case Arm64Mnemonic.MOV:
                if (ins.Op1Kind == Arm64OperandKind.Register)
                    Write(state, ins.Op0Reg, Read(state, ins.Op1Reg, spContext), spContext);
                else if (ins.Op1Kind == Arm64OperandKind.Immediate)
                    Write(state, ins.Op0Reg, SymbolicValue.Constant(ins.Op1Imm), spContext);
                else
                    Write(state, ins.Op0Reg, SymbolicValue.Unknown, spContext);
                return;

            case Arm64Mnemonic.MOVZ:
                Write(state, ins.Op0Reg, ins.Op1Kind == Arm64OperandKind.Immediate && ins.Op1ShiftType == Arm64ShiftType.NONE
                    ? SymbolicValue.Constant(ins.Op1Imm)
                    : SymbolicValue.Unknown, false);
                return;

            case Arm64Mnemonic.ORR:
            case Arm64Mnemonic.EOR:
            case Arm64Mnemonic.AND:
                // Older toolchains materialise small constants as "orr w1, wzr, #1"; fold logical immediates on constants.
                if (ins.Op2Kind == Arm64OperandKind.Immediate && ins.Op3Kind == Arm64OperandKind.None &&
                    Read(state, ins.Op1Reg, false) is { Kind: SymbolicValueKind.Constant } source)
                {
                    var value = mnemonic switch
                    {
                        Arm64Mnemonic.ORR => source.Value | ins.Op2Imm,
                        Arm64Mnemonic.EOR => source.Value ^ ins.Op2Imm,
                        _ => source.Value & ins.Op2Imm,
                    };
                    Write(state, ins.Op0Reg, SymbolicValue.Constant(value), false);
                }
                else
                {
                    Write(state, ins.Op0Reg, SymbolicValue.Unknown, false);
                }

                return;

            case Arm64Mnemonic.ADRP:
                Write(state, ins.Op0Reg, SymbolicValue.Global((ins.Address & ~0xFFFUL) + (ulong)ins.Op1Imm), false);
                return;

            case Arm64Mnemonic.ADR:
                Write(state, ins.Op0Reg, ins.Op1Kind == Arm64OperandKind.ImmediatePcRelative
                    ? SymbolicValue.Global(ins.Op1PcRelImm)
                    : SymbolicValue.Unknown, false);
                return;

            case Arm64Mnemonic.ADD:
            case Arm64Mnemonic.SUB:
                if (ins.Op2Kind == Arm64OperandKind.Immediate && ins.Op3Kind == Arm64OperandKind.None)
                {
                    var imm = ins.Op2Imm;
                    if (ins.Op2ShiftType == Arm64ShiftType.LSL) imm <<= 12;
                    if (mnemonic == Arm64Mnemonic.SUB) imm = -imm;
                    Write(state, ins.Op0Reg, Read(state, ins.Op1Reg, spContext).Add(imm), spContext);
                }
                else
                {
                    Write(state, ins.Op0Reg, SymbolicValue.Unknown, spContext);
                }

                return;
        }

        if (ins.MnemonicCategory == Arm64MnemonicCategory.MemoryToOrFromRegister || s_IsLoad[(int)mnemonic] || s_IsStore[(int)mnemonic])
        {
            StepMemory(ins, state);
            return;
        }

        // Generic: anything else that names a general purpose register as its first operand overwrites it.
        // Flag-setting forms (adds/subs/ands with rd == 31) write the zero register and are dropped by Write.
        if (ins.Op0Kind == Arm64OperandKind.Register)
            Write(state, ins.Op0Reg, SymbolicValue.Unknown, spContext);
    }

    private static void StepMemory(in Arm64Instruction ins, SymbolicValue[] state)
    {
        var mnemonic = (int)ins.Mnemonic;
        var isLoad = s_IsLoad[mnemonic];
        var isStore = s_IsStore[mnemonic];

        // Find the memory operand: [base, #imm] or [base, reg, ext #n]
        var memoryOperand = ins.Op1Kind == Arm64OperandKind.Memory ? 1 :
            ins.Op2Kind == Arm64OperandKind.Memory ? 2 :
            ins.Op3Kind == Arm64OperandKind.Memory ? 3 : -1;

        if (memoryOperand < 0)
        {
            // Literal loads: ldr xN, label
            if (isLoad && ins.Op1Kind == Arm64OperandKind.ImmediatePcRelative)
                Write(state, ins.Op0Reg, SymbolicValue.LoadFrom(SymbolicValue.Global(ins.Op1PcRelImm), 0), false);
            else if (isLoad && ins.Op0Kind == Arm64OperandKind.Register)
                Write(state, ins.Op0Reg, SymbolicValue.Unknown, false);
            return;
        }

        var baseValue = Read(state, ins.MemBase, spContext: true);
        var indexed = ins.MemAddendReg != Arm64Register.INVALID;
        var offset = ins.MemIndexMode == Arm64MemoryIndexMode.PostIndex ? 0 : ins.MemOffset;
        var address = indexed ? SymbolicValue.Unknown : baseValue.Add(offset);

        if (isLoad)
        {
            // Destination registers come before the memory operand. Atomic read-modify-write loads (ldadd etc.)
            // have a source register first and a destination second; treating both as overwritten is harmless.
            var size = IsW(ins.Op0Reg) ? 4 : 8;
            for (var op = 0; op < memoryOperand; op++)
            {
                var (kind, reg) = op switch
                {
                    0 => (ins.Op0Kind, ins.Op0Reg),
                    1 => (ins.Op1Kind, ins.Op1Reg),
                    _ => (ins.Op2Kind, ins.Op2Reg),
                };
                if (kind != Arm64OperandKind.Register) continue;
                var value = memoryOperand == 1 || op == 0 || ins.Mnemonic is Arm64Mnemonic.LDP or Arm64Mnemonic.LDPSW or Arm64Mnemonic.LDNP
                    ? SymbolicValue.LoadFrom(address, op * size)
                    : SymbolicValue.Unknown;
                if (memoryOperand > 1 && ins.Mnemonic is not (Arm64Mnemonic.LDP or Arm64Mnemonic.LDPSW or Arm64Mnemonic.LDNP or Arm64Mnemonic.LDAXP or Arm64Mnemonic.LDXP))
                    value = SymbolicValue.Unknown; // atomics: second register is the loaded value, unknown anyway
                Write(state, reg, value, false);
            }
        }
        else if (isStore && memoryOperand > 1 && ins.Mnemonic is Arm64Mnemonic.STXR or Arm64Mnemonic.STLXR or Arm64Mnemonic.STXRB or
                     Arm64Mnemonic.STLXRB or Arm64Mnemonic.STXRH or Arm64Mnemonic.STLXRH or Arm64Mnemonic.STXP or Arm64Mnemonic.STLXP)
        {
            // Exclusive stores write a status register as their first operand
            Write(state, ins.Op0Reg, SymbolicValue.Unknown, false);
        }

        // Writeback
        if (!indexed && ins.MemIndexMode is Arm64MemoryIndexMode.PreIndex or Arm64MemoryIndexMode.PostIndex)
            Write(state, ins.MemBase, baseValue.Add(ins.MemOffset), spContext: true);
    }
}
