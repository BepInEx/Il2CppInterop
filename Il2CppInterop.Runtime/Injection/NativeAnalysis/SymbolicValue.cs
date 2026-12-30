using System;

namespace Il2CppInterop.Runtime.Injection.NativeAnalysis;

internal enum SymbolicValueKind : byte
{
    /// <summary>Nothing is known about the value.</summary>
    Unknown,

    /// <summary>The unmodified value of an incoming argument register (x0..x7). <see cref="SymbolicValue.Value"/> is the argument index.</summary>
    Argument,

    /// <summary>A known integer constant.</summary>
    Constant,

    /// <summary>An address on the stack, relative to the stack pointer at function entry.</summary>
    StackAddress,

    /// <summary>An absolute address formed PC-relatively (adrp/adr/add), i.e. a global variable or constant data.</summary>
    GlobalAddress,

    /// <summary>The result of a memory load from <see cref="SymbolicValue.Base"/> + <see cref="SymbolicValue.Value"/>.</summary>
    Load,

    /// <summary><see cref="SymbolicValue.Base"/> + <see cref="SymbolicValue.Value"/>, for a base that isn't a constant, stack or global address.</summary>
    Offset,

    /// <summary>The return value of the call instruction at address <see cref="SymbolicValue.Value"/>.</summary>
    CallResult,
}

/// <summary>
/// A tiny, immutable symbolic expression describing what a register holds at some point of a function. It is
/// intentionally coarse: it only needs to answer questions such as "is x1 still the caller's second argument at
/// this call?" or "is this value loaded from field+8?", which is enough to tell call sites apart semantically
/// instead of by their position in the function.
/// </summary>
internal sealed class SymbolicValue : IEquatable<SymbolicValue>
{
    private const int MaxDepth = 4;

    public static readonly SymbolicValue Unknown = new(SymbolicValueKind.Unknown, 0, null);
    public static readonly SymbolicValue Zero = new(SymbolicValueKind.Constant, 0, null);

    private static readonly SymbolicValue[] s_Arguments =
    [
        new(SymbolicValueKind.Argument, 0, null), new(SymbolicValueKind.Argument, 1, null),
        new(SymbolicValueKind.Argument, 2, null), new(SymbolicValueKind.Argument, 3, null),
        new(SymbolicValueKind.Argument, 4, null), new(SymbolicValueKind.Argument, 5, null),
        new(SymbolicValueKind.Argument, 6, null), new(SymbolicValueKind.Argument, 7, null),
    ];

    private readonly int _depth;

    private SymbolicValue(SymbolicValueKind kind, long value, SymbolicValue? @base)
    {
        Kind = kind;
        Value = value;
        Base = @base;
        _depth = @base == null ? 0 : @base._depth + 1;
    }

    public SymbolicValueKind Kind { get; }
    public long Value { get; }
    public SymbolicValue? Base { get; }

    public static SymbolicValue Argument(int index) => s_Arguments[index];
    public static SymbolicValue Constant(long value) => value == 0 ? Zero : new(SymbolicValueKind.Constant, value, null);
    public static SymbolicValue Stack(long offset) => new(SymbolicValueKind.StackAddress, offset, null);
    public static SymbolicValue Global(ulong address) => new(SymbolicValueKind.GlobalAddress, (long)address, null);
    public static SymbolicValue CallResult(ulong callSite) => new(SymbolicValueKind.CallResult, (long)callSite, null);

    public static SymbolicValue LoadFrom(SymbolicValue address, long offset)
    {
        if (address.Kind == SymbolicValueKind.Unknown || address._depth >= MaxDepth)
            return Unknown;
        // Fold "(base + k) + offset" into a single displacement
        if (address.Kind == SymbolicValueKind.Offset)
            return new(SymbolicValueKind.Load, address.Value + offset, address.Base);
        return new(SymbolicValueKind.Load, offset, address);
    }

    public SymbolicValue Add(long delta)
    {
        switch (Kind)
        {
            case SymbolicValueKind.Constant: return Constant(Value + delta);
            case SymbolicValueKind.StackAddress: return Stack(Value + delta);
            case SymbolicValueKind.GlobalAddress: return Global((ulong)(Value + delta));
            case SymbolicValueKind.Offset: return delta == 0 ? this : new(SymbolicValueKind.Offset, Value + delta, Base);
            case SymbolicValueKind.Argument:
            case SymbolicValueKind.Load:
            case SymbolicValueKind.CallResult:
                if (delta == 0) return this;
                return _depth >= MaxDepth ? Unknown : new(SymbolicValueKind.Offset, delta, this);
            default: return Unknown;
        }
    }

    public bool IsArgument(int index) => Kind == SymbolicValueKind.Argument && Value == index;
    public bool IsConstant(long value) => Kind == SymbolicValueKind.Constant && Value == value;
    public bool IsStackAddress => Kind == SymbolicValueKind.StackAddress;

    /// <summary>True if this is a load (of any width) from <c>[base + offset]</c> where the base satisfies <paramref name="basePredicate"/>.</summary>
    public bool IsLoadFrom(Func<SymbolicValue, bool> basePredicate, long offset) =>
        Kind == SymbolicValueKind.Load && Value == offset && Base != null && basePredicate(Base);

    public static SymbolicValue Join(SymbolicValue a, SymbolicValue b) => a.Equals(b) ? a : Unknown;

    public bool Equals(SymbolicValue? other)
    {
        if (ReferenceEquals(this, other)) return true;
        if (other is null || Kind != other.Kind || Value != other.Value) return false;
        if (Base is null) return other.Base is null;
        return Base.Equals(other.Base);
    }

    public override bool Equals(object? obj) => obj is SymbolicValue other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Kind, Value, Base);

    public override string ToString() => Kind switch
    {
        SymbolicValueKind.Unknown => "?",
        SymbolicValueKind.Argument => $"arg{Value}",
        SymbolicValueKind.Constant => $"#{Value}",
        SymbolicValueKind.StackAddress => $"sp{(Value < 0 ? "-" : "+")}0x{Math.Abs(Value):X}",
        SymbolicValueKind.GlobalAddress => $"&0x{Value:X}",
        SymbolicValueKind.Load => $"[{Base}+0x{Value:X}]",
        SymbolicValueKind.Offset => $"({Base}+0x{Value:X})",
        SymbolicValueKind.CallResult => $"ret@0x{Value:X}",
        _ => "?",
    };
}
