using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace OpenVulScan;

/// <summary>
/// Applies a C# conversion to a folded constant, so that a constant always has the CLR type of the
/// expression that produced it (ovs-0td: comparing a raw <c>int 5</c> with <c>5L</c>, or dividing a raw
/// <c>int 1</c> where C# divides <c>1.0</c>, inverted V3022's message).
/// </summary>
internal static class ConstantConversion
{
    /// <summary>
    /// The value of <paramref name="conversion"/> applied to <paramref name="operand"/>: Roslyn's folded
    /// constant if it has one; the operand for identity conversions and for wrapping a value into its
    /// <see cref="Nullable{T}"/>; the converted value for implicit numeric conversions; otherwise Top
    /// (explicit, boxing, reference and user-defined conversions are not modelled).
    /// </summary>
    public static ConstantLatticeValue Apply(IConversionOperation conversion, ConstantLatticeValue operand)
    {
        // nint/nuint are 64-bit on 64-bit hosts; their constants are not folded at all.
        if (IsNativeInteger(conversion.Type))
        {
            return ConstantLatticeValue.Top;
        }

        if (conversion.ConstantValue is { HasValue: true, Value: { } folded })
        {
            return ConstantLatticeValue.Const(folded);
        }

        if (operand.Kind != LatticeElementKind.Const)
        {
            return operand;
        }

        if (PreservesValue(conversion))
        {
            return operand;
        }

        // `long? x = 5`: an implicit nullable conversion converts the value to the underlying type.
        var common = conversion.Conversion;
        var target = common.IsNullable && UnderlyingOfNullable(conversion.Type) is { } underlying
            ? underlying
            : conversion.Type;
        return common.IsImplicit && (common.IsNumeric || common.IsNullable)
            && TryConvertNumeric(operand.Value!, target, out var converted)
            ? ConstantLatticeValue.Const(converted)
            : ConstantLatticeValue.Top;
    }

    /// <summary>True for <c>nint</c>, <c>nuint</c> and their nullable forms.</summary>
    public static bool IsNativeInteger(ITypeSymbol? type)
    {
        type = UnderlyingOfNullable(type) ?? type;
        return type?.SpecialType is SpecialType.System_IntPtr or SpecialType.System_UIntPtr;
    }

    /// <summary>
    /// True for conversions that do not change the value: identity, and wrapping a value of type
    /// <c>T</c> into <c>T?</c> (constants of nullable variables are stored as their underlying value).
    /// </summary>
    public static bool PreservesValue(IConversionOperation conversion)
    {
        var common = conversion.Conversion;
        if (common.IsIdentity)
        {
            return true;
        }

        return common.IsNullable
            && common.IsImplicit
            && SymbolEqualityComparer.Default.Equals(UnderlyingOfNullable(conversion.Type), conversion.Operand.Type);
    }

    /// <summary>
    /// Converts a numeric or char constant to the numeric type <paramref name="target"/> (checked: a value
    /// out of range fails). False for other values and types.
    /// </summary>
    public static bool TryConvertNumeric(object value, ITypeSymbol? target, out object converted)
    {
        converted = null!;
        if (value is bool or string)
        {
            return false;
        }

        var clrType = target?.SpecialType switch
        {
            SpecialType.System_Char => typeof(char),
            SpecialType.System_SByte => typeof(sbyte),
            SpecialType.System_Byte => typeof(byte),
            SpecialType.System_Int16 => typeof(short),
            SpecialType.System_UInt16 => typeof(ushort),
            SpecialType.System_Int32 => typeof(int),
            SpecialType.System_UInt32 => typeof(uint),
            SpecialType.System_Int64 => typeof(long),
            SpecialType.System_UInt64 => typeof(ulong),
            SpecialType.System_Single => typeof(float),
            SpecialType.System_Double => typeof(double),
            SpecialType.System_Decimal => typeof(decimal),
            _ => null,
        };

        if (clrType is null)
        {
            return false;
        }

        // Convert cannot turn a char into a floating-point or decimal value; C# goes through its code.
        if (value is char c)
        {
            value = (int)c;
        }

        try
        {
            converted = Convert.ChangeType(value, clrType, CultureInfo.InvariantCulture);
            return true;
        }
        catch (Exception ex) when (ex is InvalidCastException or OverflowException or FormatException)
        {
            return false;
        }
    }

    private static ITypeSymbol? UnderlyingOfNullable(ITypeSymbol? type)
        => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? nullable.TypeArguments[0]
            : null;
}
