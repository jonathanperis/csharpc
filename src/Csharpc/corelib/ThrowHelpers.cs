// The .NET 8+ argument-validation throw helpers (ArgumentNullException.ThrowIfNull,
// ArgumentException.ThrowIfNullOrEmpty, ArgumentOutOfRangeException.ThrowIf*, ObjectDisposedException.ThrowIf).
// paramName is filled in by the user's compiler from [CallerArgumentExpression], so the messages
// name the caller's argument expression exactly like .NET.
#nullable disable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.ArgumentNullException")]
    internal static class ArgumentNullExceptionExtras
    {
        /// <summary>CoreLib's internal ArgumentNullException.Throw(string), called by the framework's own IL (issue #191 part B).</summary>
        public static void Throw(string paramName) =>
            throw CoreIntrinsics.LibraryFrames(new ArgumentNullException(paramName), "System.ArgumentNullException.Throw(String paramName)");

        public static void ThrowIfNull(object argument, string paramName)
        {
            if (argument == null)
                throw CoreIntrinsics.LibraryFrames(new ArgumentNullException(paramName),
                    "System.ArgumentNullException.Throw(String paramName)\nSystem.ArgumentNullException.ThrowIfNull(Object argument, String paramName)");
        }

        public static unsafe void ThrowIfNull(void* argument, string paramName)
        {
            if (argument == null) throw new ArgumentNullException(paramName);
        }
    }

    [ShadowMembers("System.ArgumentException")]
    internal static class ArgumentExceptionExtras
    {
        public static void ThrowIfNullOrEmpty(string argument, string paramName)
        {
            if (argument == null) throw new ArgumentNullException(paramName);
            if (argument.Length == 0)
                throw CoreIntrinsics.LibraryFrames(new ArgumentException(
                        CoreIntrinsics.UseSystemResourceKeys() ? "Argument_EmptyString" : "The value cannot be an empty string.", paramName),
                    "System.ArgumentException.ThrowNullOrEmptyException(String argument, String paramName)\nSystem.ArgumentException.ThrowIfNullOrEmpty(String argument, String paramName)");
        }

        public static void ThrowIfNullOrWhiteSpace(string argument, string paramName)
        {
            if (argument == null) throw new ArgumentNullException(paramName);
            if (string.IsNullOrWhiteSpace(argument))
                throw new ArgumentException(CoreIntrinsics.UseSystemResourceKeys()
                    ? "Argument_EmptyOrWhiteSpaceString"
                    : "The value cannot be an empty string or composed entirely of whitespace.", paramName);
        }
    }

    [ShadowMembers("System.ArgumentOutOfRangeException")]
    internal static class ArgumentOutOfRangeExceptionExtras
    {
        // .NET formats the values with string.Format, which prints null as "null" (passed explicitly).
        private static string Text<T>(T value) => value == null ? "null" : value.ToString();

        private static void Throw<T>(T value, string paramName, string message)
        {
            // ActualValue (and the "Actual value was X." line of Message) is only present for non-null values.
            if (value == null) throw new ArgumentOutOfRangeException(paramName, message);
            throw new ArgumentOutOfRangeException(paramName, value, message);
        }

        private static void ThrowCompare<T>(T value, T other, string paramName, string key, string verb)
        {
            Throw(value, paramName, CoreIntrinsics.UseSystemResourceKeys()
                ? key + ", " + paramName + ", " + Text(value) + ", " + Text(other)
                : paramName + " ('" + Text(value) + "') " + verb + " '" + Text(other) + "'.");
        }

        public static void ThrowIfZero<T>(T value, string paramName) where T : INumberBase<T>
        {
            if (T.IsZero(value)) Throw(value, paramName, CoreIntrinsics.UseSystemResourceKeys()
                ? "ArgumentOutOfRange_Generic_MustBeNonZero, " + paramName + ", " + Text(value)
                : paramName + " ('" + Text(value) + "') must be a non-zero value.");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void ThrowIfNegative<T>(T value, string paramName) where T : INumberBase<T>
        {
            if (T.IsNegative(value)) ThrowNegative(value, paramName);
        }

        // The throw out of line (.NET's ThrowNegative), so the test inlines into hot callers such as Random.Next.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowNegative<T>(T value, string paramName)
        {
            // A negative value is never null: Throw's ActualValue case.
            string msg = CoreIntrinsics.UseSystemResourceKeys()
                ? "ArgumentOutOfRange_Generic_MustBeNonNegative, " + paramName + ", " + Text(value)
                : paramName + " ('" + Text(value) + "') must be a non-negative value.";
            throw CoreIntrinsics.LibraryFrames(new ArgumentOutOfRangeException(paramName, value, msg),
                "System.ArgumentOutOfRangeException.ThrowNegative[T](T value, String paramName)\nSystem.ArgumentOutOfRangeException.ThrowIfNegative[T](T value, String paramName)");
        }

        public static void ThrowIfNegativeOrZero<T>(T value, string paramName) where T : INumberBase<T>
        {
            if (T.IsNegative(value) || T.IsZero(value))
                Throw(value, paramName, CoreIntrinsics.UseSystemResourceKeys()
                    ? "ArgumentOutOfRange_Generic_MustBeNonNegativeNonZero, " + paramName + ", " + Text(value)
                    : paramName + " ('" + Text(value) + "') must be a non-negative and non-zero value.");
        }

        public static void ThrowIfEqual<T>(T value, T other, string paramName)
        {
            if (EqualityComparer<T>.Default.Equals(value, other))
                ThrowCompare(value, other, paramName, "ArgumentOutOfRange_Generic_MustBeNotEqual", "must not be equal to");
        }

        public static void ThrowIfNotEqual<T>(T value, T other, string paramName)
        {
            if (!EqualityComparer<T>.Default.Equals(value, other))
                ThrowCompare(value, other, paramName, "ArgumentOutOfRange_Generic_MustBeEqual", "must be equal to");
        }

        public static void ThrowIfGreaterThan<T>(T value, T other, string paramName) where T : IComparable<T>
        {
            if (value.CompareTo(other) > 0)
                ThrowCompare(value, other, paramName, "ArgumentOutOfRange_Generic_MustBeLessOrEqual", "must be less than or equal to");
        }

        public static void ThrowIfGreaterThanOrEqual<T>(T value, T other, string paramName) where T : IComparable<T>
        {
            if (value.CompareTo(other) >= 0)
                ThrowCompare(value, other, paramName, "ArgumentOutOfRange_Generic_MustBeLess", "must be less than");
        }

        public static void ThrowIfLessThan<T>(T value, T other, string paramName) where T : IComparable<T>
        {
            if (value.CompareTo(other) < 0)
                ThrowCompare(value, other, paramName, "ArgumentOutOfRange_Generic_MustBeGreaterOrEqual", "must be greater than or equal to");
        }

        public static void ThrowIfLessThanOrEqual<T>(T value, T other, string paramName) where T : IComparable<T>
        {
            if (value.CompareTo(other) <= 0)
                ThrowCompare(value, other, paramName, "ArgumentOutOfRange_Generic_MustBeGreater", "must be greater than");
        }
    }

    /// <summary>
    /// The body of a user `extern` method that is neither a P/Invoke nor an [UnsafeAccessor]: .NET compiles
    /// such a program (warning CS0626) and throws when the method is called.
    /// </summary>
    internal static class BodylessExtern
    {
        // The HRESULT text as .NET prints it: on its own line on Unix, after the message on Windows.
        public static void Throw() =>
#if CSHARPC_TARGET_WINDOWS
            throw new BadImageFormatException("An attempt was made to load a program with an incorrect format. (0x8007000B)");
#else
            throw new BadImageFormatException("An attempt was made to load a program with an incorrect format.\n (0x8007000B)");
#endif
    }

    /// <summary>
    /// double/float.ConvertToIntegerNative (FunctionCodeGen.NativeConversions.cs): of NaN or of a value outside a primitive integer type's
    /// range, where csharpc has no instruction whose result .NET's matches, an explicit error instead of a guessed result; for a
    /// non-primitive integer type, CoreLib's own path.
    /// </summary>
    internal static class NativeIntegerConversionChecks
    {
        public static TInteger SaturatingDouble<TInteger>(double value) where TInteger : System.Numerics.IBinaryInteger<TInteger> =>
            TInteger.CreateSaturating(value);
        public static TInteger SaturatingSingle<TInteger>(float value) where TInteger : System.Numerics.IBinaryInteger<TInteger> =>
            TInteger.CreateSaturating(value);
        public static void ThrowDouble() =>
            throw new NotSupportedException("double.ConvertToIntegerNative of NaN or of a value outside the integer type's range is not supported by csharpc yet (the result is the platform instruction's).");
        public static void ThrowSingle() =>
            throw new NotSupportedException("float.ConvertToIntegerNative of NaN or of a value outside the integer type's range is not supported by csharpc yet (the result is the platform instruction's).");
    }

    [ShadowMembers("System.ObjectDisposedException")]
    internal static class ObjectDisposedExceptionExtras
    {
        public static void ThrowIf(bool condition, object instance)
        {
            if (condition) throw new ObjectDisposedException(instance == null ? null : instance.GetType().FullName);
        }

        public static void ThrowIf(bool condition, Type type)
        {
            if (condition) throw new ObjectDisposedException(type == null ? null : type.FullName);
        }
    }
}
