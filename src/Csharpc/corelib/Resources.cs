// ResourceManager and AppContext over data compiled into the program (ModuleCodeGen.Resources.cs).
//
// Library exception messages come from string resources embedded in their assemblies (SR.* in the
// framework, Properties.Resources in packages); csharpc reads every IL assembly's .resources at compile
// time, so `new ResourceManager(typeof(X)).GetString(key)` returns what .NET returns for the neutral
// culture (csharpc is invariant-culture; satellite assemblies are not used).
//
// AppContext starts with runtimeconfig.json's configProperties — the RuntimeHostConfigurationOption
// items of the project, or a file-based app's defaults for single files — as strings, like the host
// passes them. Host-supplied properties (APP_CONTEXT_BASE_DIRECTORY, TRUSTED_PLATFORM_ASSEMBLIES, ...)
// don't exist in a native executable and read as null.
#nullable disable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Resources;
using System.Threading;

namespace CsharpcCoreLib
{
    internal static class CompiledBlob
    {
        /// <summary>Decodes [length high][length low][chars] fields.</summary>
        public static List<string> Fields(string blob)
        {
            var fields = new List<string>();
            var i = 0;
            while (i < blob.Length)
            {
                var length = (blob[i] << 16) | blob[i + 1];
                fields.Add(blob.Substring(i + 2, length));
                i += 2 + length;
            }
            return fields;
        }
    }

    internal static class ResourceTable
    {
        private sealed class RefStringComparer : IEqualityComparer<string>
        {
            public static readonly RefStringComparer Instance = new RefStringComparer();
            public bool Equals(string x, string y) => ReferenceEquals(x, y);
            public int GetHashCode(string obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
        }

        private sealed class TableData
        {
            public readonly Dictionary<string, Dictionary<string, string>> Sets;
            public readonly HashSet<string> NonStringMarkers;

            public TableData(Dictionary<string, Dictionary<string, string>> sets, HashSet<string> nonStringMarkers)
            {
                Sets = sets;
                NonStringMarkers = nonStringMarkers;
            }
        }

        private static TableData s_data;

        /// <summary>True when <paramref name="value"/> is an encoded non-string resource entry produced by the compiler, not a literal string.</summary>
        public static bool IsNonStringMarker(string value)
        {
            var data = Volatile.Read(ref s_data);
            return data != null && data.NonStringMarkers != null && data.NonStringMarkers.Contains(value);
        }

        /// <summary>The string resources of `baseName` (e.g. "FxResources.System.Collections.Immutable.SR"), or null.</summary>
        public static Dictionary<string, string> Find(string baseName)
        {
            var data = Volatile.Read(ref s_data);
            if (data == null)
            {
                var sets = new Dictionary<string, Dictionary<string, string>>();
                HashSet<string> markers = null;
                var fields = CompiledBlob.Fields(CoreIntrinsics.ResourceStrings());
                for (var i = 0; i + 2 < fields.Count; i += 3)
                {
                    if (!sets.TryGetValue(fields[i], out var set)) sets[fields[i]] = set = new Dictionary<string, string>();
                    string val = fields[i + 2];
                    if (val.StartsWith(ResourceManagerImpl.EscapedStringPrefix, StringComparison.Ordinal))
                        val = val.Substring(ResourceManagerImpl.EscapedStringPrefix.Length);
                    else if (val.StartsWith(ResourceManagerImpl.NonStringPrefix, StringComparison.Ordinal))
                        (markers ??= new HashSet<string>(RefStringComparer.Instance)).Add(val);
                    set[fields[i + 1]] = val;
                }
                var created = new TableData(sets, markers);
                data = Interlocked.CompareExchange(ref s_data, created, null) ?? created;
            }
            return data.Sets.TryGetValue(baseName, out var found) ? found : null;
        }
    }

    [Shadows("System.Resources.ResourceManager")]
    public class ResourceManagerImpl
    {
        private readonly string _baseName;
        // The sets created so far, by culture name: csharpc is invariant-culture, so only the neutral set ("") exists.
        private readonly Dictionary<string, ResourceSetImpl> _sets = new Dictionary<string, ResourceSetImpl>();

        // ResourceManager's public constants and the protected fields a subclass reads (#104), as .NET's.
        public static readonly int MagicNumber = unchecked((int)0xBEEFCACE);
        public static readonly int HeaderVersionNumber = 1;
        protected Assembly MainAssembly;

        public ResourceManagerImpl(Type resourceSource)
        {
            if (resourceSource == null) throw new ArgumentNullException("resourceSource");
            _baseName = resourceSource.FullName;
            MainAssembly = resourceSource.Assembly;
        }

        public ResourceManagerImpl(string baseName, Assembly assembly)
        {
            if (baseName == null) throw new ArgumentNullException("baseName");
            if (assembly == null) throw new ArgumentNullException("assembly");
            _baseName = baseName;
            MainAssembly = assembly;
        }

        public virtual string BaseName => _baseName;

        public virtual bool IgnoreCase { get; set; }

        public virtual Type ResourceSetType => typeof(RuntimeResourceSetImpl);

        /// <summary>
        /// The set of the neutral resources, created (and kept: closing it closes it for the manager too) on first use. A
        /// culture's own resources are satellite assemblies, which csharpc doesn't use, so any culture falls back to it.
        /// </summary>
        private ResourceSetImpl NeutralSet()
        {
            lock (_sets)
            {
                if (_sets.TryGetValue("", out ResourceSetImpl known)) return known;
                Dictionary<string, string> strings = ResourceTable.Find(_baseName)
                    ?? throw new NotSupportedException("csharpc: no embedded resources named '" + _baseName + ".resources' in the assemblies compiled from IL; this resource lookup is not supported by csharpc yet.");
                return _sets[""] = new RuntimeResourceSetImpl(this, _baseName, strings);
            }
        }

        // ResourceManager.InternalGetResourceSet: the cached set of the culture or, with tryParents, of its first parent that has one;
        // createIfNotExists loads it, which only the invariant culture can (no satellite assemblies). A set found through the
        // fallback is remembered under the cultures asked for, as .NET's does.
        public virtual ResourceSet GetResourceSet(CultureInfo culture, bool createIfNotExists, bool tryParents)
        {
            if (culture == null) throw new ArgumentNullException("culture");
            lock (_sets)
            {
                var asked = new List<string>();
                for (CultureInfo c = culture; ; c = c.Parent)
                {
                    if (_sets.TryGetValue(c.Name, out ResourceSetImpl cached))
                    {
                        foreach (string name in asked) _sets[name] = cached;
                        return (ResourceSet)(object)cached;
                    }
                    asked.Add(c.Name);
                    if (c.Name.Length == 0 || !tryParents) break;
                }
                if (!createIfNotExists || (culture.Name.Length != 0 && !tryParents)) return null;
                ResourceSetImpl neutral = NeutralSet();
                foreach (string name in asked) _sets[name] = neutral;
                return (ResourceSet)(object)neutral;
            }
        }

        public virtual string GetString(string name) => GetString(name, null);

        public virtual string GetString(string name, CultureInfo culture)
        {
            if (name == null) throw new ArgumentNullException("name");
            return NeutralSet().GetString(name, IgnoreCase);
        }

        public virtual object GetObject(string name) => GetObject(name, null);

        public virtual object GetObject(string name, CultureInfo culture)
        {
            if (name == null) throw new ArgumentNullException("name");
            object value = NeutralSet().GetObject(name, IgnoreCase);
            // The stream of a Stream entry is handed out through a wrapper, so each caller has a position of its own.
            return value is UnmanagedMemoryStream stream ? new UnmanagedMemoryStreamWrapperImpl(stream) : value;
        }

        public UnmanagedMemoryStream GetStream(string name) => GetStream(name, null);

        public virtual UnmanagedMemoryStream GetStream(string name, CultureInfo culture)
        {
            if (name == null) throw new ArgumentNullException("name");
            object value = NeutralSet().GetObject(name, IgnoreCase);
            if (value == null) return null;
            if (value is UnmanagedMemoryStream stream) return stream;
            throw new InvalidOperationException("Resource '" + name + "' was not a Stream - call GetObject instead.");
        }

        public virtual void ReleaseAllResources()
        {
            lock (_sets)
            {
                foreach (ResourceSetImpl set in _sets.Values) set.Dispose();
                _sets.Clear();
            }
        }

        internal static bool IsNonString(string value) =>
            value != null && value.StartsWith(NonStringPrefix, StringComparison.Ordinal) && ResourceTable.IsNonStringMarker(value);

        /// <summary>A primitive, byte array or stream stored by type code (ResourceReader's), not a preserialized user type.</summary>
        internal static bool IsTypeCoded(string value) => StorageFormat(value) == null;

        /// <summary>The ResourceTypeCode name of a type-coded value ("Int32", "ByteArray", "Stream", "Null"...).</summary>
        internal static string TypeCodeName(string value)
        {
            switch (NonStringTypeName(value))
            {
                case "null": return "Null";
                case "System.Byte[]": return "ByteArray";
                case "System.IO.Stream": return "Stream";
                default: return NonStringTypeName(value).Substring("System.".Length);
            }
        }

        /// <summary>How .NET names the type in "Resource was of type '...' instead of String": the type code of a stored primitive, the type's name of a preserialized value.</summary>
        internal static string NonStringTypeDescription(string value) => IsTypeCoded(value) ? TypeCodeName(value) : NonStringTypeName(value);

        /// <summary>The object a stored non-string value stands for (ResourceReader / DeserializingResourceReader).</summary>
        internal static object ObjectOf(string baseName, string name, string value)
        {
            int end = value.IndexOf('\u0001', NonStringPrefix.Length);
            if (end < 0) return value;
            string type = NonStringTypeName(value);
            string text = value.Substring(end + 1);
            string stored = StorageFormat(value);
            if (stored == null)
            {
                try { return Create(name, type, text); }
                catch (FormatException) { }
                catch (OverflowException) { }
            }
            // (a constant: without such a resource, TypeDescriptor and the converters are not linked)
            else if (stored == ConverterString && CoreIntrinsics.HasConverterResources())
            {
                // A value DeserializingResourceReader creates with TypeDescriptor.GetConverter(type).ConvertFromInvariantString(text).
                // A converter's own exceptions (bad text) propagate, as they do from .NET; a null result is a NullReferenceException there.
                object created = ConvertPrimitive(type, text);
                if (created != null) return created;
                // The other types: the front end generated the conversions of the program's own resources
                // (ProgramHooks.ResourceObject, Frontend/ResourceConverters.cs).
                object[] converted = CoreIntrinsics.ResourceObjectHook(type, text);
                if (converted != null) return converted[0] ?? throw new NullReferenceException();
            }
            // Format 2: the converter's byte array (a WinForms .resx's images and icons), DeserializingResourceReader's
            // TypeDescriptor.GetConverter(type).ConvertFrom(bytes); a byte[] itself gets TypeDescriptor's ArrayConverter (#300).
            else if (stored == ConverterBytes && CoreIntrinsics.HasConverterResources())
            {
                byte[] data = Convert.FromBase64String(text);
                if (type == "System.Byte[]") return TypeDescriptor.GetConverter(typeof(byte[])).ConvertFrom(data) ?? throw new NullReferenceException();
                object[] converted = CoreIntrinsics.ResourceObjectFromBytesHook(type, data);
                if (converted != null) return converted[0] ?? throw new NullReferenceException();
            }
            // Format 4: a read-only stream of the bytes for the type's (Stream) constructor (a ResXFileRef), as Activator.CreateInstance(type, stream).
            else if (stored == ActivatorStream && CoreIntrinsics.HasConverterResources())
            {
                object[] created = CoreIntrinsics.ResourceObjectFromStreamHook(type, new System.IO.MemoryStream(Convert.FromBase64String(text), false));
                if (created != null) return created[0];
            }
            throw new NotSupportedException("csharpc: the resource '" + name + "' of '" + baseName + "' is a " + type
                + (stored != null && stored != ConverterString ? " stored " + StoredHow(stored) : "")
                + ", which ResourceManager.GetObject does not create yet (only strings, numbers, bools, chars, byte arrays, streams, and the types the project's .resx files name whose TypeConverter or (Stream) constructor csharpc can call).");
        }

        // A preserialized value that is the type converter's string ("\u0002" + this after the type name).
        private const string ConverterString = "3";
        private const string ConverterBytes = "2", ActivatorStream = "4";

        private static string StoredHow(string format)
        {
            switch (format)
            {
                case "1": return "as BinaryFormatter data";
                case "2": return "as the byte array of its TypeConverter";
                case "4": return "as a stream for its constructor";
                default: return "in an unknown format";
            }
        }

        /// <summary>The primitives' converters (TypeDescriptor.GetConverter: trimming, hex prefixes, culture-free), or null for any other type.</summary>
        private static object ConvertPrimitive(string type, string text)
        {
            switch (type)
            {
                case "System.Boolean": return TypeDescriptor.GetConverter(typeof(bool)).ConvertFromInvariantString(text);
                case "System.Char": return TypeDescriptor.GetConverter(typeof(char)).ConvertFromInvariantString(text);
                case "System.Byte": return TypeDescriptor.GetConverter(typeof(byte)).ConvertFromInvariantString(text);
                case "System.SByte": return TypeDescriptor.GetConverter(typeof(sbyte)).ConvertFromInvariantString(text);
                case "System.Int16": return TypeDescriptor.GetConverter(typeof(short)).ConvertFromInvariantString(text);
                case "System.UInt16": return TypeDescriptor.GetConverter(typeof(ushort)).ConvertFromInvariantString(text);
                case "System.Int32": return TypeDescriptor.GetConverter(typeof(int)).ConvertFromInvariantString(text);
                case "System.UInt32": return TypeDescriptor.GetConverter(typeof(uint)).ConvertFromInvariantString(text);
                case "System.Int64": return TypeDescriptor.GetConverter(typeof(long)).ConvertFromInvariantString(text);
                case "System.UInt64": return TypeDescriptor.GetConverter(typeof(ulong)).ConvertFromInvariantString(text);
                case "System.Single": return TypeDescriptor.GetConverter(typeof(float)).ConvertFromInvariantString(text);
                case "System.Double": return TypeDescriptor.GetConverter(typeof(double)).ConvertFromInvariantString(text);
                case "System.Decimal": return TypeDescriptor.GetConverter(typeof(decimal)).ConvertFromInvariantString(text);
                case "System.String": return text;
                case "System.TimeSpan": return TypeDescriptor.GetConverter(typeof(TimeSpan)).ConvertFromInvariantString(text);
                case "System.Guid": return TypeDescriptor.GetConverter(typeof(Guid)).ConvertFromInvariantString(text);
                case "System.Version": return TypeDescriptor.GetConverter(typeof(Version)).ConvertFromInvariantString(text);
            }
            return null;
        }

        private static object Create(string name, string type, string text)
        {
            var invariant = CultureInfo.InvariantCulture;
            switch (type)
            {
                case "null": return null;
                case "System.Boolean": return text == "True";
                case "System.Char": return (char)ushort.Parse(text, invariant);
                case "System.Byte": return byte.Parse(text, invariant);
                case "System.SByte": return sbyte.Parse(text, invariant);
                case "System.Int16": return short.Parse(text, invariant);
                case "System.UInt16": return ushort.Parse(text, invariant);
                case "System.Int32": return int.Parse(text, invariant);
                case "System.UInt32": return uint.Parse(text, invariant);
                case "System.Int64": return long.Parse(text, invariant);
                case "System.UInt64": return ulong.Parse(text, invariant);
                case "System.Single": return float.Parse(text, invariant);
                case "System.Double": return double.Parse(text, invariant);
                case "System.Decimal": return decimal.Parse(text, invariant);
                case "System.Byte[]": return Convert.FromBase64String(text);
                case "System.IO.Stream": return ResourceStreams.Open(text);
                case "System.DateTime": return DateTime.FromBinary(long.Parse(text, invariant));
                case "System.TimeSpan": return new TimeSpan(long.Parse(text, invariant));
            }
            throw new FormatException();
        }

        // "\uFFFF\u0001" + the type's full name + "\u0001" + the value (IlAssembly.StringResources writes it).
        internal const string NonStringPrefix = "\uFFFF\u0001";
        internal const string EscapedStringPrefix = "\uFFFF\u0000";

        private static string NonStringTypeName(string value)
        {
            int end = value.IndexOf('\u0001', NonStringPrefix.Length);
            if (end < 0) return "";
            int marker = value.IndexOf('\u0002', NonStringPrefix.Length, end - NonStringPrefix.Length);
            return value.Substring(NonStringPrefix.Length, (marker < 0 ? end : marker) - NonStringPrefix.Length);
        }

        // The SerializationFormat of a preserialized value ("\u0002<format>" after the type name), or null for a primitive stored by type code.
        private static string StorageFormat(string value)
        {
            int end = value.IndexOf('\u0001', NonStringPrefix.Length);
            if (end < 0) return null;
            int marker = value.IndexOf('\u0002', NonStringPrefix.Length, end - NonStringPrefix.Length);
            return marker < 0 ? null : value.Substring(marker + 1, end - marker - 1);
        }
    }

    [ShadowMembers("System.AppContext")]
    internal static unsafe class AppContextImpl
    {
        private static Dictionary<string, object> s_data;
        private static Dictionary<string, bool> s_switches;

        // Set once the program changes AppContext (SetSwitch/SetData): from then on, the library's own
        // switch lookups (TryGetConfigSwitch) go through the dictionaries. Reaching them only through this
        // pointer keeps them, and bool.TryParse, out of programs that never change AppContext.
        private static delegate*<string, out bool, bool> s_modifiedLookup;

        private static Dictionary<string, object> Data
        {
            get
            {
                var data = s_data;
                if (data != null) return data;
                data = new Dictionary<string, object>();
                var fields = CompiledBlob.Fields(CoreIntrinsics.RuntimeConfig());
                for (var i = 0; i + 1 < fields.Count; i += 2) data[fields[i]] = fields[i + 1];
                return Interlocked.CompareExchange(ref s_data, data, null) ?? data;
            }
        }

        private static Dictionary<string, bool> Switches
        {
            get
            {
                var switches = s_switches;
                if (switches != null) return switches;
                switches = new Dictionary<string, bool>();
                return Interlocked.CompareExchange(ref s_switches, switches, null) ?? switches;
            }
        }

        private static string s_baseDirectory;

        /// <summary>
        /// NativeAOT's answer: the directory of the executable, with a trailing separator (the JIT's is the
        /// directory of the app's .dll, which is the same directory for an apphost).
        /// </summary>
        public static string BaseDirectory
        {
            get
            {
                if (s_baseDirectory != null) return s_baseDirectory;
                string exe = Environment.ProcessPath;
                string dir = exe == null ? null : System.IO.Path.GetDirectoryName(exe);
                return s_baseDirectory = dir == null ? "" : dir.EndsWith(System.IO.Path.DirectorySeparatorChar) ? dir : dir + System.IO.Path.DirectorySeparatorChar;
            }
        }

        public static object GetData(string name)
        {
            if (name == null) throw new ArgumentNullException("name");
            var data = Data;
            lock (data) return data.TryGetValue(name, out var value) ? value : null;
        }

        public static void SetData(string name, object data)
        {
            if (name == null) throw new ArgumentNullException("name");
            if (data is string text && bool.TryParse(text, out var on)) RejectResourceKeys(name, on);  // TryGetSwitch reads it
            var store = Data;
            lock (store) store[name] = data;
            s_modifiedLookup = &TryGetSwitch;
        }

        private static Dictionary<string, string> s_initialConfig;

        internal static string GetInitialConfigValue(string key)
        {
            var map = Volatile.Read(ref s_initialConfig);
            if (map == null)
            {
                string blob = CoreIntrinsics.RuntimeConfig();
                if (blob.Length == 0) return null;
                map = new Dictionary<string, string>();
                int i = 0;
                while (i < blob.Length)
                {
                    int keyLength = (blob[i] << 16) | blob[i + 1];
                    int keyStart = i + 2;
                    i = keyStart + keyLength;
                    int valueLength = (blob[i] << 16) | blob[i + 1];
                    // the last value of a key wins, as in the Data dictionary
                    map[blob.Substring(keyStart, keyLength)] = blob.Substring(i + 2, valueLength);
                    i += 2 + valueLength;
                }
                map = Interlocked.CompareExchange(ref s_initialConfig, map, null) ?? map;
            }
            return map.TryGetValue(key, out string value) ? value : null;
        }

        /// <summary>
        /// AppContext.TryGetSwitch for switches the library reads itself (GlobalizationMode). Until the program
        /// calls SetSwitch or SetData, the switches are the compiled runtimeconfig's configProperties, whose
        /// boolean values are exactly "true" / "false" (ProjectLoader normalizes them with bool.TryParse).
        /// </summary>
        internal static bool TryGetConfigSwitch(string switchName, out bool isEnabled)
        {
            var modified = s_modifiedLookup;
            if (modified != null) return modified(switchName, out isEnabled);
            string value = GetInitialConfigValue(switchName);
            isEnabled = value == "true";
            return value == "true" || value == "false";
        }

        public static bool TryGetSwitch(string switchName, out bool isEnabled)
        {
            ThrowIfNullOrEmpty(switchName, "switchName");
            var switches = Switches;
            lock (switches)
                if (switches.TryGetValue(switchName, out isEnabled)) return true;
            if (GetData(switchName) is string value && bool.TryParse(value, out isEnabled)) return true;
            isEnabled = false;
            return false;
        }

        public static void SetSwitch(string switchName, bool isEnabled)
        {
            ThrowIfNullOrEmpty(switchName, "switchName");
            RejectResourceKeys(switchName, isEnabled);
            var switches = Switches;
            lock (switches) switches[switchName] = isEnabled;
            s_modifiedLookup = &TryGetSwitch;
        }

        /// <summary>
        /// .NET's libraries read System.Resources.UseSystemResourceKeys when they first format a message, so a
        /// program can turn it on at run time; their messages are then resource keys. csharpc's corelib writes the
        /// full messages (and the compiler refuses the setting in runtimeconfig), so turning it on fails explicitly
        /// instead of every later message differing from .NET's.
        /// </summary>
        private static void RejectResourceKeys(string switchName, bool isEnabled)
        {
            if (isEnabled && !CoreIntrinsics.UseSystemResourceKeys() && switchName == "System.Resources.UseSystemResourceKeys")
                throw new PlatformNotSupportedException("System.Resources.UseSystemResourceKeys cannot be enabled dynamically when the binary was built with UseSystemResourceKeys=false.");
        }

        private static void ThrowIfNullOrEmpty(string value, string paramName)
        {
            if (value == null) throw new ArgumentNullException(paramName);
            if (value.Length == 0) throw new ArgumentException(CoreIntrinsics.UseSystemResourceKeys() ? "Argument_EmptyString" : "The value cannot be an empty string.", paramName);
        }

        /// <summary>
        /// AppContext.LogSwitchValues(RuntimeEventSource), which System.Runtime calls when a listener enables it (#455): an AppContextSwitch
        /// event per switch the program set, then per configuration value that parses as a bool and is not also a set switch, as AppContext.AnyOS.cs
        /// does. The event source comes in as an object (the slice's type has no name here; corelib/UpstreamTracing.cs).
        /// </summary>
        internal static void LogSwitchValues(object ev)
        {
            var switches = s_switches;
            if (switches != null)
                lock (switches)
                    foreach (KeyValuePair<string, bool> kvp in switches) UpstreamTracing.LogAppContextSwitch(ev, kvp.Key, kvp.Value ? 1 : 0);
            var data = Data;
            lock (data)
            {
                if (switches != null)
                    lock (switches) LogDataStore(ev, data, switches);
                else LogDataStore(ev, data, null);
            }

            static void LogDataStore(object ev, Dictionary<string, object> data, Dictionary<string, bool> switches)
            {
                foreach (KeyValuePair<string, object> kvp in data)
                    if (kvp.Value is string s && bool.TryParse(s, out bool isEnabled) && switches?.ContainsKey(kvp.Key) != true)
                        UpstreamTracing.LogAppContextSwitch(ev, kvp.Key, isEnabled ? 1 : 0);
            }
        }
    }
}
