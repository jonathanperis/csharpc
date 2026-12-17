// System.Runtime.InteropServices.TypeMapping (ModuleCodeGen.TypeMapping.cs): the external (string -> Type) and proxy
// (Type -> Type) maps of a type map group, read from the table the compiler emitted for it. As NativeAOT's
// TypeMapLazyDictionary, the maps answer lookups only: enumerating them (Keys, Values, Count, ContainsKey,
// GetEnumerator) is NotSupportedException, which keeps the entries the compiler trimmed out of reach.
// The table: { long status, ptr[] pairs }. status >= 0 is the number of (key, value) pairs; a key is a string object
// (external) or a method table (proxy), a value a method table. status < 0 is an invalid map: pairs[0] is the message
// of the exception its creation throws (-1 BadImageFormatException, -2 FileNotFoundException), as ILCompiler's stub does.
#nullable disable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;

namespace CsharpcCoreLib
{
    internal static unsafe class TypeMapRuntime
    {
        public static IReadOnlyDictionary<string, Type> External(void* table)
        {
            long count = Validate(table);
            void** pairs = (void**)((long*)table + 1);
            var map = new Dictionary<string, Type>((int)count, StringComparer.Ordinal);
            for (long i = 0; i < count; i++)
                map[(string)CoreIntrinsics.PointerToObject((IntPtr)pairs[2 * i])] = CoreIntrinsics.csrt_type_from_mt(pairs[2 * i + 1]);
            return new ExternalTypeMap(map);
        }

        public static IReadOnlyDictionary<Type, Type> Proxy(void* table)
        {
            long count = Validate(table);
            void** pairs = (void**)((long*)table + 1);
            var map = new Dictionary<Type, Type>((int)count);
            for (long i = 0; i < count; i++)
                map[CoreIntrinsics.csrt_type_from_mt(pairs[2 * i])] = CoreIntrinsics.csrt_type_from_mt(pairs[2 * i + 1]);
            return new ProxyTypeMap(map);
        }

        private static long Validate(void* table)
        {
            long status = *(long*)table;
            if (status >= 0) return status;
            string message = (string)CoreIntrinsics.PointerToObject((IntPtr)((void**)((long*)table + 1))[0]);
            if (status == -2) throw new FileNotFoundException(message);
            throw new BadImageFormatException(message);
        }

        private abstract class TypeMapBase<TKey> : IReadOnlyDictionary<TKey, Type>
        {
            protected readonly Dictionary<TKey, Type> _map;

            protected TypeMapBase(Dictionary<TKey, Type> map) => _map = map;

            public Type this[TKey key]
            {
                get
                {
                    if (!TryGetValue(key, out Type value))
                        throw new KeyNotFoundException("The given key '" + key + "' was not present in the dictionary.");
                    return value;
                }
            }

            public abstract bool TryGetValue(TKey key, out Type value);

            public IEnumerable<TKey> Keys => throw new NotSupportedException();
            public IEnumerable<Type> Values => throw new NotSupportedException();
            public int Count => throw new NotSupportedException();
            public bool ContainsKey(TKey key) => throw new NotSupportedException();
            public IEnumerator<KeyValuePair<TKey, Type>> GetEnumerator() => throw new NotSupportedException();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private sealed class ExternalTypeMap : TypeMapBase<string>
        {
            public ExternalTypeMap(Dictionary<string, Type> map) : base(map) { }

            // A null key fails as NativeAOT's name hash of it does.
            public override bool TryGetValue(string key, out Type value)
            {
                if (key is null) throw new NullReferenceException();
                return _map.TryGetValue(key, out value);
            }
        }

        private sealed class ProxyTypeMap : TypeMapBase<Type>
        {
            public ProxyTypeMap(Dictionary<Type, Type> map) : base(map) { }

            public override bool TryGetValue(Type key, out Type value)
            {
                if (key is null) throw new NullReferenceException();
                return _map.TryGetValue(key, out value);
            }
        }
    }
}
