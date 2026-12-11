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

        var common = conversion.Conversion;
        return common.IsNumeric && common.IsImplicit && TryConvertNumeric(operand.Value!, conversion.Type, out var converted)
            ? ConstantLatticeValue.Const(converted)
            : ConstantLatticeValue.Top;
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
            && conversion.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            && SymbolEqualityComparer.Default.Equals(nullable.TypeArguments[0], conversion.Operand.Type);
    }

    private static bool TryConvertNumeric(object value, ITypeSymbol? target, out object converted)
    {
        var clrType = target?.SpecialType switch
        {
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

        converted = null!;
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
}
