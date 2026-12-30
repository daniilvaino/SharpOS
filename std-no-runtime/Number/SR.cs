// Resource strings for the ported CoreLib number-formatting files, with the
// texts of dotnet/runtime's System.Private.CoreLib Strings.resx (MIT). Only
// the keys those files use (release/8.0 texts). Format mirrors CoreLib's SR.Format: a plain
// string.Format, with no resource lookup in between.
//
// Internal to std. Code in System.Formats.Cbor keeps resolving to its own SR
// (the nearer namespace wins).

namespace System
{
    internal static partial class SR
    {
        internal const string Arg_HexBinaryStylesNotSupported = "The number styles AllowHexSpecifier and AllowBinarySpecifier are not supported on floating point data types.";
        internal const string Arg_InvalidHexBinaryStyle = "With the AllowHexSpecifier or AllowBinarySpecifier bit set in the enum bit field, the only other valid bits that can be combined into the enum value must be AllowLeadingWhite and AllowTrailingWhite.";
        internal const string Argument_BadFormatSpecifier = "Format specifier was invalid.";
        internal const string Argument_EmptyString = "The value cannot be an empty string.";
        internal const string Argument_InvalidDigitSubstitution = "The DigitSubstitution property must be of a valid member of the DigitShapes enumeration. Valid entries include Context, NativeNational or None.";
        internal const string Argument_InvalidGroupSize = "Every element in the value array should be between one and nine, except for the last element, which can be zero.";
        internal const string Argument_InvalidNativeDigitCount = "The NativeDigits array must contain exactly ten members.";
        internal const string Argument_InvalidNativeDigitValue = "Each member of the NativeDigits array must be a single text element (one or more UTF-16 code points) with a Unicode Nd (Number, Decimal Digit) property indicating it is a digit.";
        internal const string Argument_InvalidNumberStyles = "An undefined NumberStyles value is being used.";
        internal const string ArgumentOutOfRange_NeedNonNegNum = "Non-negative number required.";
        internal const string ArgumentNull_ArrayValue = "Found a null value within an array.";
        internal const string ArgumentOutOfRange_Range = "Valid values are between {0} and {1}, inclusive.";
        internal const string InvalidOperation_ReadOnly = "Instance is read-only.";
        internal const string Argument_CannotParsePrecision = "Characters following the format symbol must be a number of {0} or less.";
        internal const string Argument_GWithPrecisionNotSupported = "The 'G' format combined with a precision is not supported.";
        internal const string Argument_PrecisionTooLarge = "Precision cannot be larger than {0}.";
        internal const string BufferMaximumSizeExceeded = "Cannot allocate a buffer of size {0}.";
        internal const string BufferWriterAdvancedTooFar = "Cannot advance past the end of the buffer, which has a size of {0}.";
        internal const string Format_InvalidStringWithValue = "The input string '{0}' was not in a correct format.";

        // Decimal.cs, Decimal.DecCalc.cs, the decimal paths of Number.Parsing.cs, Math.cs.
        internal const string Arg_DecBitCtor = "Decimal constructor requires an array or span of four valid decimal bytes.";
        internal const string Arg_MustBeDecimal = "Object must be of type Decimal.";
        internal const string Argument_DestinationTooShort = "Destination is too short.";
        internal const string Argument_InvalidEnumValue = "The value '{0}' is not valid for this usage of the type {1}.";
        internal const string Argument_MinMaxValue = "'{0}' cannot be greater than {1}.";
        internal const string ArgumentOutOfRange_DecimalRound = "Decimal can only round to between 0 and 28 digits of precision.";
        internal const string ArgumentOutOfRange_DecimalScale = "Decimal's scale value must be between 0 and 28, inclusive.";
        internal const string Overflow_Byte = "Value was either too large or too small for an unsigned byte.";
        internal const string Overflow_Char = "Value was either too large or too small for a character.";
        internal const string Overflow_Currency = "Value was either too large or too small for a Currency.";
        internal const string Overflow_Decimal = "Value was either too large or too small for a Decimal.";
        internal const string Overflow_Int16 = "Value was either too large or too small for an Int16.";
        internal const string Overflow_Int32 = "Value was either too large or too small for an Int32.";
        internal const string Overflow_Int64 = "Value was either too large or too small for an Int64.";
        internal const string Overflow_SByte = "Value was either too large or too small for a signed byte.";
        internal const string Overflow_UInt16 = "Value was either too large or too small for a UInt16.";
        internal const string Overflow_UInt32 = "Value was either too large or too small for a UInt32.";
        internal const string Overflow_UInt64 = "Value was either too large or too small for a UInt64.";

        // Int128.cs, UInt128.cs and their parsers in Number.Parsing.Integer.cs.
        internal const string Arg_MustBeInt128 = "Object must be of type Int128.";
        internal const string Arg_MustBeUInt128 = "Object must be of type UInt128.";
        internal const string Overflow_Int128 = "Value was either too large or too small for an Int128.";
        internal const string Overflow_UInt128 = "Value was either too large or too small for a UInt128.";

        internal static string Format(string resourceFormat, params object?[]? args) =>
            args is null || args.Length == 0 ? resourceFormat : string.Format(resourceFormat, args);

        internal static string Format(string resourceFormat, object? p1) => string.Format(resourceFormat, p1);

        internal static string Format(IFormatProvider? provider, string resourceFormat, params object?[]? args) =>
            string.Format(provider, resourceFormat, args ?? new object?[0]);

        internal static string Format(string resourceFormat, object? p1, object? p2) => string.Format(resourceFormat, p1, p2);

        internal static string Format(string resourceFormat, object? p1, object? p2, object? p3) => string.Format(resourceFormat, p1, p2, p3);
    }
}
