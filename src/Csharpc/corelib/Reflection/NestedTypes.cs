// Type.GetNestedType(s) over the nested types csharpc keeps for reflection (ModuleCodeGen.NestedTypes.cs): those of a type whose
// nested types reach a [DynamicallyAccessedMembers(PublicNestedTypes | NonPublicNestedTypes)] location, as NativeAOT keeps them.
// RuntimeType's filter: visibility only (nested types are neither static nor instance members, and are never inherited), the
// name exact or ignoring case. A type whose nested types were not kept is an explicit NotSupportedException.
#nullable disable
using System;
using System.Reflection;

namespace CsharpcCoreLib
{
    internal static unsafe class NestedTypeReflection
    {
        private const BindingFlags DefaultLookup = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public;

        public static Type GetNestedTypeName(Type type, string name) => GetNestedTypeNameFlags(type, name, DefaultLookup);

        public static Type GetNestedTypeNameFlags(Type type, string name, BindingFlags flags)
        {
            ArgumentNullException.ThrowIfNull(name);
            StringComparison cmp = (flags & BindingFlags.IgnoreCase) != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            void** pub = (flags & BindingFlags.Public) != 0 ? GetTable(type, 0) : null;
            void** nonPub = (flags & BindingFlags.NonPublic) != 0 ? GetTable(type, 1) : null;
            Type found = null;
            ScanForName(type, pub, name, cmp, ref found);
            ScanForName(type, nonPub, name, cmp, ref found);
            return found;
        }

        public static Type[] GetNestedTypesAll(Type type) => GetNestedTypesFlags(type, DefaultLookup);

        public static Type[] GetNestedTypesFlags(Type type, BindingFlags flags)
        {
            void** pub = (flags & BindingFlags.Public) != 0 ? GetTable(type, 0) : null;
            void** nonPub = (flags & BindingFlags.NonPublic) != 0 ? GetTable(type, 1) : null;
            int total = Count(pub) + Count(nonPub);
            if (total == 0) return Array.Empty<Type>();
            var result = new Type[total];
            int at = 0;
            Fill(pub, result, ref at);
            Fill(nonPub, result, ref at);
            return result;
        }

        private static void** GetTable(Type type, int which)
        {
            void** table = CoreIntrinsics.NestedTypeTable(type, which);
            if (table == null)
            {
                if (CoreIntrinsics.TrimmedReflection()) return null;
                throw new NotSupportedException("Type.GetNestedType(s) of '" + type + "' is not supported by csharpc yet: its nested types are kept for reflection only when they reach a [DynamicallyAccessedMembers(PublicNestedTypes)] location.");
            }
            return table;
        }

        private static void ScanForName(Type type, void** table, string name, StringComparison cmp, ref Type found)
        {
            if (table == null) return;
            for (; *table != null; table++)
            {
                Type nested = CoreIntrinsics.csrt_type_from_mt(*table);
                if (!string.Equals(nested.Name, name, cmp)) continue;
                if (found != null) throw new AmbiguousMatchException("Ambiguous match found for '" + type + " " + name + "'.");
                found = nested;
            }
        }

        private static int Count(void** table)
        {
            if (table == null) return 0;
            int n = 0;
            for (; *table != null; table++) n++;
            return n;
        }

        private static void Fill(void** table, Type[] result, ref int at)
        {
            if (table == null) return;
            for (; *table != null; table++) result[at++] = CoreIntrinsics.csrt_type_from_mt(*table);
        }
    }
}
