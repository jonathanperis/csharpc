// Attribute.GetCustomAttribute(s)/IsDefined and CustomAttributeExtensions over members and parameters
// (dotnet/runtime Attribute.CoreCLR.cs, CustomAttributeExtensions.cs): argument checks, the single-
// attribute AmbiguousMatchException, results typed as the requested attribute type's array. Inherited
// attributes of overriding methods' parameters are not supported yet (NotSupportedException).
#nullable disable
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;

namespace CsharpcCoreLib
{
    [ShadowMembers("System.Attribute")]
    internal static class AttributeLookup
    {
        private static void Check(object element, Type attributeType)
        {
            ArgumentNullException.ThrowIfNull(element, "element");
            ArgumentNullException.ThrowIfNull(attributeType, "attributeType");
            if (attributeType != typeof(Attribute) && !attributeType.IsSubclassOf(typeof(Attribute)))
                throw new ArgumentException("Type passed in must be derived from System.Attribute or System.Attribute itself.");
        }

        private static Attribute Single(Attribute[] attributes, Type attributeType)
        {
            if (attributes.Length == 0) return null;
            if (attributes.Length == 1) return attributes[0];
            throw new AmbiguousMatchException("Multiple custom attributes of the same type '" + attributeType + "' found.");
        }

        public static Attribute[] GetCustomAttributes(MemberInfo element, Type attributeType) => GetCustomAttributes(element, attributeType, true);

        public static Attribute[] GetCustomAttributes(MemberInfo element, Type attributeType, bool inherit)
        {
            Check(element, attributeType);
            // csharpc's Type objects are runtime Type handles (csrt_Type_MT), not MemberInfo instances:
            // `is MemberInfo` is false and MemberInfo virtuals on them throw. Route through Type's own
            // GetCustomAttributes (BclValueTypes.Reflection), which the attributes tutorial needs after
            // GetTypeInfo() (an identity that still types the value as TypeInfo/MemberInfo at the call).
            if (element is Type type)
                return CoreIntrinsics.ReinterpretAs<Attribute[]>(type.GetCustomAttributes(attributeType, inherit));
            if (inherit && element is PropertyInfo property)
                return GetPropertyAttributesInherited(property, attributeType);
            return CoreIntrinsics.ReinterpretAs<Attribute[]>(element.GetCustomAttributes(attributeType, inherit));
        }

        public static Attribute[] GetCustomAttributes(MemberInfo element) => GetCustomAttributes(element, typeof(Attribute), true);
        public static Attribute[] GetCustomAttributes(MemberInfo element, bool inherit) => GetCustomAttributes(element, typeof(Attribute), inherit);

        public static Attribute GetCustomAttribute(MemberInfo element, Type attributeType) => GetCustomAttribute(element, attributeType, true);
        public static Attribute GetCustomAttribute(MemberInfo element, Type attributeType, bool inherit) =>
            Single(GetCustomAttributes(element, attributeType, inherit), attributeType);

        public static bool IsDefined(MemberInfo element, Type attributeType) => IsDefined(element, attributeType, true);
        public static bool IsDefined(MemberInfo element, Type attributeType, bool inherit)
        {
            Check(element, attributeType);
            if (element is Type type) return type.IsDefined(attributeType, inherit);
            if (inherit && element is PropertyInfo property)
                return GetPropertyAttributesInherited(property, attributeType).Length > 0;
            return element.IsDefined(attributeType, inherit);
        }

        private static Attribute[] GetPropertyAttributesInherited(PropertyInfo property, Type attributeType)
        {
            object[] own = property.GetCustomAttributes(attributeType, false);
            PropertyInfo parent = GetParentProperty(property);
            if (parent == null) return CoreIntrinsics.ReinterpretAs<Attribute[]>(own);

            var list = new List<Attribute>(own.Length + 4);
            var seen = new HashSet<Type>();
            for (int i = 0; i < own.Length; i++)
            {
                var attr = (Attribute)own[i];
                list.Add(attr);
                seen.Add(attr.GetType());
            }
            for (PropertyInfo cur = parent; cur != null; cur = GetParentProperty(cur))
            {
                object[] inherited = cur.GetCustomAttributes(attributeType, false);
                for (int i = 0; i < inherited.Length; i++)
                {
                    var attr = (Attribute)inherited[i];
                    Type attrType = attr.GetType();
                    var usage = GetAttributeUsage(attrType);
                    if (!usage.Inherited) continue;
                    if (!usage.AllowMultiple && seen.Contains(attrType)) continue;
                    list.Add(attr);
                    seen.Add(attrType);
                }
            }
            if (list.Count == 0 && attributeType == typeof(Attribute)) return Array.Empty<Attribute>();
            Array typed = Array.CreateInstance(attributeType, list.Count);
            for (int i = 0; i < list.Count; i++) typed.SetValue(list[i], i);
            return CoreIntrinsics.ReinterpretAs<Attribute[]>(typed);
        }

        private static readonly AttributeUsageAttribute s_defaultUsage = new AttributeUsageAttribute(AttributeTargets.All);
        private static readonly object s_usageLock = new object();
        private static Dictionary<Type, AttributeUsageAttribute> s_usageCache;

        private static AttributeUsageAttribute GetAttributeUsage(Type attributeType)
        {
            var cache = Volatile.Read(ref s_usageCache);
            if (cache != null && cache.TryGetValue(attributeType, out var cached)) return cached;
            object[] usages = attributeType.GetCustomAttributes(typeof(AttributeUsageAttribute), true);
            AttributeUsageAttribute usage = usages.Length > 0 ? (AttributeUsageAttribute)usages[0] : s_defaultUsage;
            lock (s_usageLock)
            {
                if (s_usageCache != null && s_usageCache.TryGetValue(attributeType, out var existing)) return existing;
                var grown = s_usageCache == null ? new Dictionary<Type, AttributeUsageAttribute>() : new Dictionary<Type, AttributeUsageAttribute>(s_usageCache);
                grown[attributeType] = usage;
                Volatile.Write(ref s_usageCache, grown);
            }
            return usage;
        }

        private static PropertyInfo GetParentProperty(PropertyInfo property)
        {
            MethodInfo accessor = property.GetGetMethod(true) ?? property.GetSetMethod(true);
            if (accessor == null || !accessor.IsVirtual || (accessor.Attributes & MethodAttributes.NewSlot) != 0)
                return null;
            ParameterInfo[] idx = property.GetIndexParameters();
            Type[] idxTypes = idx.Length == 0 ? Type.EmptyTypes : new Type[idx.Length];
            for (int i = 0; i < idx.Length; i++) idxTypes[i] = idx[i].ParameterType;
            MethodInfo ownGet = property.GetGetMethod(true);
            MethodInfo ownSet = property.GetSetMethod(true);
            for (Type baseType = property.DeclaringType?.BaseType; baseType != null && baseType != typeof(object); baseType = baseType.BaseType)
            {
                // Query Public and NonPublic separately: a base type may have only Public metadata kept, so combining both flags
                // would throw NotSupportedException and skip a matching public virtual property (e.g. overridden protected set).
                PropertyInfo match = FindParentProperty(baseType, property, idxTypes, ownGet, ownSet, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Public)
                    ?? FindParentProperty(baseType, property, idxTypes, ownGet, ownSet, BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.NonPublic);
                if (match != null) return match;
            }
            return null;
        }

        private static PropertyInfo FindParentProperty(Type baseType, PropertyInfo property, Type[] idxTypes, MethodInfo ownGet, MethodInfo ownSet, BindingFlags flags)
        {
            PropertyInfo[] candidates;
            try { candidates = baseType.GetProperties(flags); }
            catch (NotSupportedException) { return null; }
            for (int i = 0; i < candidates.Length; i++)
            {
                PropertyInfo cand = candidates[i];
                if (cand.Name != property.Name || cand.PropertyType != property.PropertyType) continue;
                ParameterInfo[] cIdx = cand.GetIndexParameters();
                if (cIdx.Length != idxTypes.Length) continue;
                bool sameIdx = true;
                for (int j = 0; j < idxTypes.Length; j++)
                    if (cIdx[j].ParameterType != idxTypes[j]) { sameIdx = false; break; }
                if (!sameIdx) continue;
                MethodInfo cGet = cand.GetGetMethod(true);
                MethodInfo cSet = cand.GetSetMethod(true);
                bool matchGet = ownGet != null && cGet != null && cGet.IsVirtual && !cGet.IsPrivate && cGet.IsPublic == ownGet.IsPublic;
                bool matchSet = ownSet != null && cSet != null && cSet.IsVirtual && !cSet.IsPrivate && cSet.IsPublic == ownSet.IsPublic;
                if (matchGet || matchSet) return cand;
            }
            return null;
        }

        public static Attribute[] GetCustomAttributes(ParameterInfo element, Type attributeType) => GetCustomAttributes(element, attributeType, true);

        public static Attribute[] GetCustomAttributes(ParameterInfo element, Type attributeType, bool inherit)
        {
            Check(element, attributeType);
            if (element.Member == null) throw new ArgumentException("The ParameterInfo object is not valid.", "element");
            if (inherit && element.Member is MethodInfo method && method.IsVirtual && (method.Attributes & MethodAttributes.NewSlot) == 0)
                throw new NotSupportedException("Inherited custom attributes of an overriding method's parameters are not supported by csharpc yet.");
            return CoreIntrinsics.ReinterpretAs<Attribute[]>(element.GetCustomAttributes(attributeType, inherit));
        }

        public static Attribute[] GetCustomAttributes(ParameterInfo element) => GetCustomAttributes(element, typeof(Attribute), true);
        public static Attribute[] GetCustomAttributes(ParameterInfo element, bool inherit) => GetCustomAttributes(element, typeof(Attribute), inherit);

        public static Attribute GetCustomAttribute(ParameterInfo element, Type attributeType) => GetCustomAttribute(element, attributeType, true);
        public static Attribute GetCustomAttribute(ParameterInfo element, Type attributeType, bool inherit) =>
            Single(GetCustomAttributes(element, attributeType, inherit), attributeType);

        public static bool IsDefined(ParameterInfo element, Type attributeType) => IsDefined(element, attributeType, true);
        public static bool IsDefined(ParameterInfo element, Type attributeType, bool inherit)
        {
            Check(element, attributeType);
            if (element.Member == null) throw new ArgumentException("The ParameterInfo object is not valid.", "element");
            if (inherit && element.Member is MethodInfo method && method.IsVirtual && (method.Attributes & MethodAttributes.NewSlot) == 0)
                throw new NotSupportedException("Inherited custom attributes of an overriding method's parameters are not supported by csharpc yet.");
            return element.IsDefined(attributeType, inherit);
        }
    }

    [ShadowMembers("System.Reflection.CustomAttributeExtensions")]
    internal static class CustomAttributeExtensionsMembers
    {
        public static Attribute GetCustomAttribute(MemberInfo element, Type attributeType) => Attribute.GetCustomAttribute(element, attributeType);
        public static Attribute GetCustomAttribute(MemberInfo element, Type attributeType, bool inherit) => Attribute.GetCustomAttribute(element, attributeType, inherit);
        public static T GetCustomAttribute<T>(MemberInfo element) where T : Attribute => (T)Attribute.GetCustomAttribute(element, typeof(T));
        public static T GetCustomAttribute<T>(MemberInfo element, bool inherit) where T : Attribute => (T)Attribute.GetCustomAttribute(element, typeof(T), inherit);
        public static IEnumerable<Attribute> GetCustomAttributes(MemberInfo element) => Attribute.GetCustomAttributes(element);
        public static IEnumerable<Attribute> GetCustomAttributes(MemberInfo element, bool inherit) => Attribute.GetCustomAttributes(element, inherit);
        public static IEnumerable<Attribute> GetCustomAttributes(MemberInfo element, Type attributeType) => Attribute.GetCustomAttributes(element, attributeType);
        public static IEnumerable<Attribute> GetCustomAttributes(MemberInfo element, Type attributeType, bool inherit) => Attribute.GetCustomAttributes(element, attributeType, inherit);
        public static IEnumerable<T> GetCustomAttributes<T>(MemberInfo element) where T : Attribute => (IEnumerable<T>)Attribute.GetCustomAttributes(element, typeof(T));
        public static IEnumerable<T> GetCustomAttributes<T>(MemberInfo element, bool inherit) where T : Attribute => (IEnumerable<T>)Attribute.GetCustomAttributes(element, typeof(T), inherit);
        public static bool IsDefined(MemberInfo element, Type attributeType) => Attribute.IsDefined(element, attributeType);
        public static bool IsDefined(MemberInfo element, Type attributeType, bool inherit) => Attribute.IsDefined(element, attributeType, inherit);

        public static Attribute GetCustomAttribute(ParameterInfo element, Type attributeType) => Attribute.GetCustomAttribute(element, attributeType);
        public static Attribute GetCustomAttribute(ParameterInfo element, Type attributeType, bool inherit) => Attribute.GetCustomAttribute(element, attributeType, inherit);
        public static T GetCustomAttribute<T>(ParameterInfo element) where T : Attribute => (T)Attribute.GetCustomAttribute(element, typeof(T));
        public static T GetCustomAttribute<T>(ParameterInfo element, bool inherit) where T : Attribute => (T)Attribute.GetCustomAttribute(element, typeof(T), inherit);
        public static IEnumerable<Attribute> GetCustomAttributes(ParameterInfo element) => Attribute.GetCustomAttributes(element);
        public static IEnumerable<Attribute> GetCustomAttributes(ParameterInfo element, bool inherit) => Attribute.GetCustomAttributes(element, inherit);
        public static IEnumerable<Attribute> GetCustomAttributes(ParameterInfo element, Type attributeType) => Attribute.GetCustomAttributes(element, attributeType);
        public static IEnumerable<Attribute> GetCustomAttributes(ParameterInfo element, Type attributeType, bool inherit) => Attribute.GetCustomAttributes(element, attributeType, inherit);
        public static IEnumerable<T> GetCustomAttributes<T>(ParameterInfo element) where T : Attribute => (IEnumerable<T>)Attribute.GetCustomAttributes(element, typeof(T));
        public static IEnumerable<T> GetCustomAttributes<T>(ParameterInfo element, bool inherit) where T : Attribute => (IEnumerable<T>)Attribute.GetCustomAttributes(element, typeof(T), inherit);
        public static bool IsDefined(ParameterInfo element, Type attributeType) => Attribute.IsDefined(element, attributeType);
        public static bool IsDefined(ParameterInfo element, Type attributeType, bool inherit) => Attribute.IsDefined(element, attributeType, inherit);
    }
}
