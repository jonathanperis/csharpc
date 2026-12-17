// Delegate.CreateDelegate over MethodInfo or (Type/object, string): .NET's argument checks, then
// MethodInfo.CreateDelegate, which binds the delegate type's Invoke signature to the method (the same
// relaxed binding) and reports a mismatch as the ArgumentException .NET throws.
#nullable disable
using System;
using System.Reflection;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Delegate")]
    internal static class DelegateStaticMembers
    {
        public static Delegate CreateDelegate(Type type, MethodInfo method) => CreateDelegate(type, null, method, true, true);
        public static Delegate CreateDelegate(Type type, MethodInfo method, bool throwOnBindFailure) => CreateDelegate(type, null, method, throwOnBindFailure, true);
        public static Delegate CreateDelegate(Type type, object firstArgument, MethodInfo method) => CreateDelegate(type, firstArgument, method, true, false);
        public static Delegate CreateDelegate(Type type, object firstArgument, MethodInfo method, bool throwOnBindFailure) => CreateDelegate(type, firstArgument, method, throwOnBindFailure, false);

        public static Delegate CreateDelegate(Type type, Type target, string method) => CreateDelegate(type, target, method, false, true);
        public static Delegate CreateDelegate(Type type, Type target, string method, bool ignoreCase) => CreateDelegate(type, target, method, ignoreCase, true);
        public static Delegate CreateDelegate(Type type, Type target, string method, bool ignoreCase, bool throwOnBindFailure) =>
            CreateDelegateByName(type, target, null, method, ignoreCase, throwOnBindFailure, isStatic: true);

        public static Delegate CreateDelegate(Type type, object target, string method) => CreateDelegate(type, target, method, false, true);
        public static Delegate CreateDelegate(Type type, object target, string method, bool ignoreCase) => CreateDelegate(type, target, method, ignoreCase, true);
        public static Delegate CreateDelegate(Type type, object target, string method, bool ignoreCase, bool throwOnBindFailure) =>
            CreateDelegateByName(type, null, target, method, ignoreCase, throwOnBindFailure, isStatic: false);

        private static Delegate CreateDelegate(Type type, object firstArgument, MethodInfo method, bool throwOnBindFailure, bool noTarget)
        {
            ArgumentNullException.ThrowIfNull(type);
            ArgumentNullException.ThrowIfNull(method);
            ValidateDelegateType(type);
            try { return noTarget ? method.CreateDelegate(type) : method.CreateDelegate(type, firstArgument); }
            catch (ArgumentException) when (!throwOnBindFailure) { return null; }
        }

        private static Delegate CreateDelegateByName(Type type, Type targetType, object firstArgument, string method, bool ignoreCase, bool throwOnBindFailure, bool isStatic)
        {
            ArgumentNullException.ThrowIfNull(type);
            if (isStatic) ArgumentNullException.ThrowIfNull(targetType);
            else ArgumentNullException.ThrowIfNull(firstArgument);
            ArgumentNullException.ThrowIfNull(method);
            ValidateDelegateType(type);

            Type owner = isStatic ? targetType : firstArgument.GetType();
            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
            StringComparison cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            Delegate matched = null;
            for (Type cur = owner; cur != null; cur = cur.BaseType)
            {
                foreach (MethodInfo candidate in cur.GetMethods(flags | BindingFlags.DeclaredOnly))
                {
                    if (!string.Equals(candidate.Name, method, cmp)) continue;
                    Delegate created;
                    try { created = isStatic ? candidate.CreateDelegate(type) : candidate.CreateDelegate(type, firstArgument); }
                    catch (ArgumentException) { continue; }
                    if (matched != null) throw new AmbiguousMatchException();
                    matched = created;
                }
                if (matched != null) return matched;
                if (isStatic) break;
            }
            if (!throwOnBindFailure) return null;
            throw new ArgumentException("Cannot bind to the target method because its signature is not compatible with that of the delegate type.");
        }

        private static void ValidateDelegateType(Type type)
        {
            if (!typeof(Delegate).IsAssignableFrom(type) || type == typeof(Delegate) || type == typeof(MulticastDelegate))
                throw new ArgumentException("Type must derive from Delegate.", "type");
        }
    }
}
