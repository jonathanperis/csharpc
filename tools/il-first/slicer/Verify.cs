using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Mono.Cecil;

/// <summary>
/// Metadata-invariant checks on an emitted slice assembly (used by tests/slicer.sh):
/// 1. Every HasFieldMarshal flag on fields, parameters, and return types has a FieldMarshal descriptor (ECMA-335 II.22.17).
/// 2. Zero CoreCLR MethodTable / MethodTableAuxiliaryData types or references leak into the slice.
/// 3. Zero non-vararg MemberRef tokens target a same-module TypeDef (ECMA-335 II.22.25).
/// 4. CustomAttribute System.Type arguments (DynamicDependency, *StateMachine, etc.) targeting slice types carry the emitted slice name.
/// 5. Deterministic COFF header timestamp (0), plus full-slice spot checks when --full-slice is passed.
/// </summary>
static class Verify
{
    public static int Run(string[] args)
    {
        string path = null;
        bool fullSlice = false;
        foreach (var a in args)
        {
            if (a == "--full-slice") fullSlice = true;
            else path ??= a;
        }
        if (string.IsNullOrEmpty(path))
        {
            Console.Error.WriteLine("usage: Slicer verify <slice.dll> [--full-slice]");
            return 2;
        }

        var errors = new List<string>();
        int fieldMarshalRows = 0;

        using (var fs = File.OpenRead(path))
        using (var pe = new PEReader(fs))
        {
            if (pe.PEHeaders.CoffHeader.TimeDateStamp != 0)
                errors.Add($"non-deterministic COFF TimeDateStamp: 0x{pe.PEHeaders.CoffHeader.TimeDateStamp:X8} (expected 0)");

            var mr = pe.GetMetadataReader();

            // 1. FieldMarshal integrity (fields + parameters + return parameters).
            foreach (var h in mr.FieldDefinitions)
            {
                var fd = mr.GetFieldDefinition(h);
                var blob = fd.GetMarshallingDescriptor();
                if (!blob.IsNil) fieldMarshalRows++;
                if ((fd.Attributes & System.Reflection.FieldAttributes.HasFieldMarshal) != 0 && blob.IsNil)
                    errors.Add($"missing FieldMarshal row for field {mr.GetString(fd.Name)}");
            }
            foreach (var h in mr.MethodDefinitions)
            {
                var md = mr.GetMethodDefinition(h);
                var dt = mr.GetTypeDefinition(md.GetDeclaringType());
                var mname = $"{mr.GetString(dt.Namespace)}.{mr.GetString(dt.Name)}::{mr.GetString(md.Name)}";
                foreach (var ph in md.GetParameters())
                {
                    var p = mr.GetParameter(ph);
                    var blob = p.GetMarshallingDescriptor();
                    if (!blob.IsNil) fieldMarshalRows++;
                    if ((p.Attributes & System.Reflection.ParameterAttributes.HasFieldMarshal) != 0 && blob.IsNil)
                        errors.Add($"missing FieldMarshal row for param #{p.SequenceNumber} ({mr.GetString(p.Name)}) of {mname}");
                }
            }

            // 2. No CoreCLR MethodTable / MethodTableAuxiliaryData types or references.
            foreach (var h in mr.TypeDefinitions)
            {
                var td = mr.GetTypeDefinition(h);
                var name = mr.GetString(td.Name);
                var ns = mr.GetString(td.Namespace);
                if (name.StartsWith("MethodTable", StringComparison.Ordinal) && ns.EndsWith("Runtime.CompilerServices", StringComparison.Ordinal))
                    errors.Add($"leaked CoreCLR type definition: {ns}.{name}");
            }
            foreach (var h in mr.TypeReferences)
            {
                var tr = mr.GetTypeReference(h);
                var name = mr.GetString(tr.Name);
                var ns = mr.GetString(tr.Namespace);
                if (name.StartsWith("MethodTable", StringComparison.Ordinal) && ns.EndsWith("Runtime.CompilerServices", StringComparison.Ordinal))
                    errors.Add($"leaked CoreCLR type reference: {ns}.{name}");
            }

            // 3. No invalid same-module MemberRef rows (non-vararg MemberRef whose parent is a local TypeDef).
            foreach (var h in mr.MemberReferences)
            {
                var mref = mr.GetMemberReference(h);
                if (mref.Parent.Kind != HandleKind.TypeDefinition) continue;
                var sig = mr.GetBlobReader(mref.Signature);
                var header = sig.ReadByte();
                bool isField = (header & 0x0F) == 0x06;
                bool isVarArg = !isField && (header & 0x0F) == 0x05;
                if (isVarArg) continue;
                var td = mr.GetTypeDefinition((TypeDefinitionHandle)mref.Parent);
                errors.Add($"invalid same-module MemberRef: {mr.GetString(td.Namespace)}.{mr.GetString(td.Name)}::{mr.GetString(mref.Name)}");
            }
        }

        // 4. CustomAttribute System.Type rewriting & full-slice spot checks via Cecil.
        using var mod = Mono.Cecil.ModuleDefinition.ReadModule(path);
        var localTypes = new HashSet<string>(StringComparer.Ordinal);
        var localPublicTypes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in mod.GetTypes())
        {
            var full = t.FullName.Replace('/', '+');
            localTypes.Add(full);
            if (t.IsPublic || t.IsNestedPublic) localPublicTypes.Add(full);
        }

        const string upstreamPrefix = "CsharpcCoreLib.Upstream.";
        static string NormalizeIfaceName(Mono.Cecil.TypeReference tr)
        {
            if (tr is GenericInstanceType git)
                return $"{NormalizeIfaceName(git.ElementType)}<{string.Join(",", git.GenericArguments.Select(NormalizeIfaceName))}>";
            if (tr is Mono.Cecil.TypeSpecification spec) return tr.GetType().Name + "(" + NormalizeIfaceName(spec.ElementType) + ")";
            var name = tr.FullName.Replace('/', '+');
            return name.StartsWith(upstreamPrefix, StringComparison.Ordinal) ? name[upstreamPrefix.Length..] : name;
        }
        bool MentionsLocalPublicType(Mono.Cecil.TypeReference tr) => tr switch
        {
            null or Mono.Cecil.GenericParameter => false,
            GenericInstanceType git => MentionsLocalPublicType(git.ElementType) || git.GenericArguments.Any(MentionsLocalPublicType),
            FunctionPointerType fp => MentionsLocalPublicType(fp.ReturnType) || fp.Parameters.Any(p => MentionsLocalPublicType(p.ParameterType)),
            RequiredModifierType rm => MentionsLocalPublicType(rm.ModifierType) || MentionsLocalPublicType(rm.ElementType),
            OptionalModifierType om => MentionsLocalPublicType(om.ModifierType) || MentionsLocalPublicType(om.ElementType),
            Mono.Cecil.TypeSpecification spec => MentionsLocalPublicType(spec.ElementType),
            _ => tr.Scope == mod && localPublicTypes.Contains(tr.FullName.Replace('/', '+')),
        };

        bool sawDynamicDependencyCounterPayload = false;
        bool sawHostedStackTraceHidden = false;
        int checkedTypeAttrs = 0;

        void CheckTypeRef(Mono.Cecil.TypeReference tr, string where, string attrName)
        {
            if (tr is null || tr is Mono.Cecil.GenericParameter) return;
            if (tr is GenericInstanceType git)
            {
                CheckTypeRef(git.ElementType, where, attrName);
                foreach (var ga in git.GenericArguments) CheckTypeRef(ga, where, attrName);
                return;
            }
            if (tr is Mono.Cecil.TypeSpecification spec) { CheckTypeRef(spec.ElementType, where, attrName); return; }
            checkedTypeAttrs++;
            var name = tr.FullName.Replace('/', '+');
            if (tr.Scope == mod)
            {
                if (!localTypes.Contains(name))
                    errors.Add($"un-rewritten/missing same-module CA typeof({name}) on {where} [{attrName}]");
                if (attrName == "DynamicDependencyAttribute" && name == "CsharpcCoreLib.Upstream.System.Diagnostics.Tracing.CounterPayload")
                    sawDynamicDependencyCounterPayload = true;
            }
        }

        void CheckTypeArg(CustomAttributeArgument arg, string where, string attrName)
        {
            if (arg.Value is CustomAttributeArgument nested) { CheckTypeArg(nested, where, attrName); return; }
            if (arg.Value is CustomAttributeArgument[] arr) { foreach (var item in arr) CheckTypeArg(item, where, attrName); return; }
            if (arg.Value is Mono.Cecil.TypeReference tr) CheckTypeRef(tr, where, attrName);
        }

        void CheckProvider(Mono.Cecil.ICustomAttributeProvider prov, string where)
        {
            foreach (var ca in prov.CustomAttributes)
            {
                var attrName = ca.AttributeType.Name;
                if (ca.AttributeType.FullName == "System.Diagnostics.StackTraceHiddenAttribute"
                    && where.EndsWith("CharInterfaceMembers::ConvertToUtf32_ThrowInvalidArgs", StringComparison.Ordinal))
                    sawHostedStackTraceHidden = true;
                foreach (var a in ca.ConstructorArguments) CheckTypeArg(a, where, attrName);
                foreach (var f in ca.Fields) CheckTypeArg(f.Argument, where, attrName);
                foreach (var p in ca.Properties) CheckTypeArg(p.Argument, where, attrName);
            }
        }

        foreach (var t in mod.GetTypes())
        {
            var seenIfaces = new HashSet<string>(StringComparer.Ordinal);
            foreach (var iface in t.Interfaces)
            {
                var norm = NormalizeIfaceName(iface.InterfaceType);
                if (!seenIfaces.Add(norm))
                    errors.Add($"duplicate normalized interface '{norm}' on {t.FullName}");
            }
            CheckProvider(t, t.FullName);
            foreach (var f in t.Fields) CheckProvider(f, $"{t.FullName}::{f.Name}");
            foreach (var p in t.Properties) CheckProvider(p, $"{t.FullName}::{p.Name}");
            foreach (var m in t.Methods)
            {
                foreach (var ov in m.Overrides)
                {
                    if (ov.DeclaringType.GetElementType().Scope == mod) continue;
                    if (MentionsLocalPublicType(ov.DeclaringType) || MentionsLocalPublicType(ov.ReturnType) || ov.Parameters.Any(p => MentionsLocalPublicType(p.ParameterType)))
                        errors.Add($"external override '{ov.FullName}' on {t.FullName}::{m.Name} references a local public slice type");
                }
                CheckProvider(m, $"{t.FullName}::{m.Name}");
                CheckProvider(m.MethodReturnType, $"{t.FullName}::{m.Name}(return)");
                foreach (var prm in m.Parameters) CheckProvider(prm, $"{t.FullName}::{m.Name}({prm.Name})");
                foreach (var gp in m.GenericParameters) CheckProvider(gp, $"{t.FullName}::{m.Name}<{gp.Name}>");
            }
        }

        if (fullSlice)
        {
            if (fieldMarshalRows == 0) errors.Add("expected FieldMarshal rows in full slice, found 0");
            if (!sawDynamicDependencyCounterPayload) errors.Add("missing rewritten [DynamicDependency(..., typeof(CsharpcCoreLib.Upstream.System.Diagnostics.Tracing.CounterPayload))]");
            if (!sawHostedStackTraceHidden) errors.Add("missing [StackTraceHidden] on hosted CharInterfaceMembers::ConvertToUtf32_ThrowInvalidArgs");
        }

        if (errors.Count > 0)
        {
            foreach (var e in errors) Console.Error.WriteLine("verify FAIL: " + e);
            return 1;
        }
        Console.WriteLine($"verify OK: {path} ({fieldMarshalRows} FieldMarshal rows, {checkedTypeAttrs} CA typeof args checked, 0 MethodTable leaks, 0 invalid same-module MemberRefs)");
        return 0;
    }
}
