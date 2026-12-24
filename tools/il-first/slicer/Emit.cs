// Emit phase: writes the slice (the types and methods Slice reached) as a standalone assembly. Every reference to a CoreLib
// type that stays outside (a stop type) is re-pointed at the reference-pack assembly that declares it, so the result binds
// like any framework assembly compiled from IL: csharpc resolves those references through the reference pack and its
// shadows. Method bodies are copied instruction by instruction (tokens re-imported); nothing is changed in them.
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Metadata;

sealed class Emitter
{
    readonly Slice _s;
    readonly Cli _cli;
    readonly ModuleDefinition _m;
    readonly Dictionary<TypeDefinition, TypeDefinition> _types = new();
    readonly Dictionary<MethodDefinition, MethodDefinition> _methods = new();
    readonly Dictionary<FieldDefinition, FieldDefinition> _fields = new();
    readonly Dictionary<string, AssemblyNameReference> _asmRefs = new(StringComparer.Ordinal);
    readonly HashSet<MethodDefinition> _externalSigMethods = new();
    int _skippedMembers;
    int _nullCheckedGetterCount;

    static readonly HashSet<string> CopiedAttributes = ["System.Runtime.CompilerServices.IsByRefLikeAttribute", "System.Runtime.CompilerServices.ExtensionAttribute",
        "System.Reflection.DefaultMemberAttribute", "System.Runtime.CompilerServices.IsReadOnlyAttribute", "System.Runtime.CompilerServices.InlineArrayAttribute",
        "System.FlagsAttribute", "System.Diagnostics.StackTraceHiddenAttribute",
        // A callback native code calls through a function pointer (CalendarData.EnumCalendarInfoCallback, which the ICU shim calls per item):
        // the attribute makes the method natively callable.
        "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
        // [ThreadStatic] is the field's semantics: one copy per thread (ThreadLocal<T>'s slot arrays, Random.Shared's t_random); without it the
        // field is shared across threads.
        "System.ThreadStaticAttribute",
        // A state machine's MoveNext frame is named after the method that carries one of these (Ns.Type.Method(), as .NET's StackTrace
        // prints it; CodeGen/StackTraces.cs reads them from the slice's metadata). The typeof argument is serialized as the nested
        // state-machine type's name, which the slice keeps (ConcurrentQueue<T>.Enumerate, #399).
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute", "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
        // A switch's name on its getter (LocalAppContextSwitches.EnableUnsafeUTF7Encoding, which Encoding.GetEncoding(65000) tests): csharpc folds
        // the getter to the runtimeconfig's value when the program sets one (ModuleCodeGen.FeatureSwitchDefinitionValue), as ILCompiler does.
        "System.Diagnostics.CodeAnalysis.FeatureSwitchDefinitionAttribute",
        // Reflection dataflow, which csharpc keeps metadata by as NativeAOT does (ADR 0018): EventSource's annotation on the class keeps every event
        // source's methods and nested Keywords/Tasks/Opcodes for its manifest, Write<T>'s on T the payload's properties, a counter's
        // [DynamicDependency] its payload type's properties (#423). The trimming attributes that only document travel with them.
        "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembersAttribute", "System.Diagnostics.CodeAnalysis.DynamicDependencyAttribute",
        "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute", "System.Diagnostics.CodeAnalysis.FeatureGuardAttribute",
        // What TraceLogging reads by reflection from the payload types it writes (the counters' [EventData] payloads).
        "System.Diagnostics.Tracing.EventDataAttribute", "System.Diagnostics.Tracing.EventFieldAttribute", "System.Diagnostics.Tracing.EventIgnoreAttribute",
        // The manifest of a framework event source (NativeRuntimeEventSource's, by which ProcessEvent decodes the runtime's events, #455): its
        // events' ids, versions, levels, keywords and opcodes, the helper overloads that are not events, the source's name and Guid.
        "System.Diagnostics.Tracing.EventAttribute", "System.Diagnostics.Tracing.NonEventAttribute", "System.Diagnostics.Tracing.EventSourceAttribute",
        // An accessor's body is the runtime's (an extern method): the attributes name its target (EventSourceInitHelper.GetMetricsEventSource reaches
        // System.Diagnostics.DiagnosticSource's MetricsEventSource.GetInstance by name, #455), which csharpc binds at compile time.
        "System.Runtime.CompilerServices.UnsafeAccessorAttribute", "System.Runtime.CompilerServices.UnsafeAccessorTypeAttribute"];

    /// <summary>
    /// Attributes that change what a member means at run time or how csharpc lowers it (thread-local storage, fixed buffers, decoded constants,
    /// native entry points, reflection dataflow, feature switches, state machines). The slicer must copy each one it meets; one it does not copy
    /// fails the build instead of silently changing behaviour (#342: a dropped [ThreadStatic] shared Random.Shared's state across threads).
    /// </summary>
    static readonly HashSet<string> SemanticAttributes = ["System.ThreadStaticAttribute", "System.ContextStaticAttribute",
        "System.Runtime.CompilerServices.FixedBufferAttribute", "System.Runtime.CompilerServices.DecimalConstantAttribute",
        "System.Runtime.CompilerServices.DateTimeConstantAttribute", "System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute",
        "System.Runtime.CompilerServices.ModuleInitializerAttribute", "System.Runtime.CompilerServices.UnsafeAccessorAttribute",
        "System.Runtime.CompilerServices.UnsafeAccessorTypeAttribute", "System.Runtime.CompilerServices.InlineArrayAttribute",
        "System.Runtime.CompilerServices.IsByRefLikeAttribute", "System.Runtime.CompilerServices.AsyncMethodBuilderAttribute",
        "System.Runtime.CompilerServices.AsyncStateMachineAttribute", "System.Runtime.CompilerServices.IteratorStateMachineAttribute",
        "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
        "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembersAttribute", "System.Diagnostics.CodeAnalysis.DynamicDependencyAttribute",
        "System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute", "System.Diagnostics.CodeAnalysis.FeatureSwitchDefinitionAttribute",
        "System.Diagnostics.CodeAnalysis.FeatureGuardAttribute"];

    readonly List<string> _droppedSemantics = [];

    /// <summary>Copies the attributes the slice keeps; a semantic attribute it does not keep is recorded and fails the build (Emit).</summary>
    void CopyAttributes(ICustomAttributeProvider from, ICustomAttributeProvider to, string where)
    {
        foreach (var a in from.CustomAttributes)
        {
            var name = a.AttributeType.FullName;
            if (CopiedAttributes.Contains(name))
            {
                var na = new CustomAttribute(MethodRef(a.Constructor));
                foreach (var arg in a.ConstructorArguments) na.ConstructorArguments.Add(CopyAttributeArgument(arg));
                foreach (var f in a.Fields) na.Fields.Add(new CustomAttributeNamedArgument(f.Name, CopyAttributeArgument(f.Argument)));
                foreach (var p in a.Properties) na.Properties.Add(new CustomAttributeNamedArgument(p.Name, CopyAttributeArgument(p.Argument)));
                to.CustomAttributes.Add(na);
            }
            // [AsyncMethodBuilder] on a method tells a C# compiler which builder to generate the state machine with. On a compiled async
            // method (it carries [AsyncStateMachine]) that choice is already in the IL: the stub and MoveNext call the builder by name, and
            // csharpc reads the attribute only on methods it lowers from source (Coroutines.UsesPoolingBuilder). Stream.ReadAtLeastAsyncCore.
            else if (name == "System.Runtime.CompilerServices.AsyncMethodBuilderAttribute" && from is MethodDefinition { HasBody: true } compiled
                && compiled.CustomAttributes.Any(c => c.AttributeType.FullName == "System.Runtime.CompilerServices.AsyncStateMachineAttribute")) { }
            else if (SemanticAttributes.Contains(name)) _droppedSemantics.Add($"{where}: [{name}]");
        }
    }

    CustomAttributeArgument CopyAttributeArgument(CustomAttributeArgument arg)
    {
        var type = AttributeType(arg.Type);
        var value = arg.Value switch
        {
            TypeReference tr => (object)AttributeType(tr),
            CustomAttributeArgument nested => CopyAttributeArgument(nested),
            CustomAttributeArgument[] arr => arr.Select(CopyAttributeArgument).ToArray(),
            var other => other,
        };
        return new CustomAttributeArgument(type, value);
    }

    TypeReference AttributeType(TypeReference t)
    {
        if (t is null) return null;
        if (t is GenericParameter gp)
            return _hostedTypeArity > 0
                ? Positional(gp.Type == GenericParameterType.Type ? gp.Position : gp.Position + _hostedTypeArity, GenericParameterType.Method)
                : Positional(gp.Position, gp.Type);
        if (t is TypeDefinition d) return _types.TryGetValue(d, out var copied) ? copied : StopType(d);
        if (t is TypeSpecification)
        {
            return t switch
            {
                ArrayType a => MakeArray(AttributeType(a.ElementType), a),
                GenericInstanceType g => MakeGeneric(AttributeType(g.ElementType), g.GenericArguments.Select(AttributeType)),
                ByReferenceType b => new ByReferenceType(AttributeType(b.ElementType)),
                PointerType p => new PointerType(AttributeType(p.ElementType)),
                _ => Type(t),
            };
        }
        if (SafeResolveType(t) is { } resolved)
        {
            if (resolved.Module == _s.Core) return _types.TryGetValue(resolved, out var copied) ? copied : StopType(resolved);
            return ExternalType(resolved);
        }
        if (_s.Core.GetType(t.FullName) is { } coreDef)
            return _types.TryGetValue(coreDef, out var copiedCore) ? copiedCore : StopType(coreDef);
        if (t.DeclaringType is not null)
            return new TypeReference(string.Empty, t.Name, _m, null, t.IsValueType) { DeclaringType = AttributeType(t.DeclaringType) };
        if (_s.RefAssemblyOf.TryGetValue(t.FullName, out var refAsm))
            return new TypeReference(t.Namespace, t.Name, _m, AsmRef(refAsm), t.IsValueType);
        return t.Scope is AssemblyNameReference anr
            ? new TypeReference(t.Namespace, t.Name, _m, AsmRef(anr), t.IsValueType)
            : new TypeReference(t.Namespace, t.Name, _m, CoreRef(), t.IsValueType);
    }

    TypeReference ExternalType(TypeDefinition d)
    {
        if (d.DeclaringType is not null)
            return new TypeReference(string.Empty, d.Name, _m, null, d.IsValueType) { DeclaringType = ExternalType(d.DeclaringType) };
        var scope = _s.RefAssemblyOf.TryGetValue(d.FullName, out var refAsm) ? AsmRef(refAsm) : AsmRef(d.Module.Assembly.Name);
        return new TypeReference(d.Namespace, d.Name, _m, scope, d.IsValueType);
    }

    static ArrayType MakeArray(TypeReference element, ArrayType source)
    {
        var n = new ArrayType(element, source.Rank);
        for (int i = 0; i < source.Rank; i++) n.Dimensions[i] = source.Dimensions[i];
        return n;
    }

    static GenericInstanceType MakeGeneric(TypeReference element, IEnumerable<TypeReference> args)
    {
        var n = new GenericInstanceType(element);
        foreach (var a in args) n.GenericArguments.Add(a);
        return n;
    }

    MarshalInfo CopyMarshalInfo(MarshalInfo mi) => mi switch
    {
        null => null,
        CustomMarshalInfo cm => new CustomMarshalInfo
        {
            Guid = cm.Guid,
            UnmanagedType = cm.UnmanagedType,
            ManagedType = cm.ManagedType is null ? null : AttributeType(cm.ManagedType),
            Cookie = cm.Cookie,
        },
        ArrayMarshalInfo am => new ArrayMarshalInfo
        {
            ElementType = am.ElementType,
            SizeParameterIndex = am.SizeParameterIndex,
            Size = am.Size,
            SizeParameterMultiplier = am.SizeParameterMultiplier,
        },
        SafeArrayMarshalInfo sm => new SafeArrayMarshalInfo { ElementType = sm.ElementType },
        FixedArrayMarshalInfo fm => new FixedArrayMarshalInfo { Size = fm.Size, ElementType = fm.ElementType },
        FixedSysStringMarshalInfo fs => new FixedSysStringMarshalInfo { Size = fs.Size },
        _ => new MarshalInfo(mi.NativeType),
    };

    void CopyReturnMetadata(MethodDefinition from, MethodDefinition to)
    {
        var src = from.MethodReturnType;
        var dst = to.MethodReturnType;
        dst.Attributes = src.HasMarshalInfo ? src.Attributes : src.Attributes & ~ParameterAttributes.HasFieldMarshal;
        if (src.HasConstant) dst.Constant = src.Constant;
        if (src.HasMarshalInfo) dst.MarshalInfo = CopyMarshalInfo(src.MarshalInfo);
    }

    ParameterDefinition CopyParameter(ParameterDefinition p, bool externalTypes = false)
    {
        var attrs = p.HasMarshalInfo ? p.Attributes : p.Attributes & ~ParameterAttributes.HasFieldMarshal;
        var np = new ParameterDefinition(p.Name, attrs, externalTypes ? ExternalSigType(p.ParameterType) : Type(p.ParameterType));
        if (p.HasConstant) np.Constant = p.Constant;
        if (p.HasMarshalInfo) np.MarshalInfo = CopyMarshalInfo(p.MarshalInfo);
        return np;
    }

    sealed class SliceAssemblyResolver : BaseAssemblyResolver
    {
        public SliceAssemblyResolver(string refDir, string coreLibPath)
        {
            foreach (var d in GetSearchDirectories().ToArray()) RemoveSearchDirectory(d);
            if (!string.IsNullOrEmpty(refDir) && Directory.Exists(refDir)) AddSearchDirectory(refDir);
            if (Path.GetDirectoryName(coreLibPath) is { Length: > 0 } coreDir && Directory.Exists(coreDir)) AddSearchDirectory(coreDir);
        }
    }

    public Emitter(Slice s, Cli cli)
    {
        _s = s; _cli = cli;
        var resolver = new SliceAssemblyResolver(cli.RefDir, cli.CoreLib);
        var asm = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition(cli.SliceName, new Version(11, 0, 0, 0)),
            cli.SliceName,
            new ModuleParameters { Kind = ModuleKind.Dll, AssemblyResolver = resolver });
        _m = asm.MainModule;
        // System.Runtime first, so the module's TypeSystem takes it as the core library (primitive types encode as ELEMENT_TYPE_*).
        var sysRuntime = _s.RefAssemblyOf["System.Object"];
        _m.AssemblyReferences.Add(AsmRef(sysRuntime));
    }

    AssemblyNameReference AsmRef(AssemblyNameReference r)
    {
        if (_asmRefs.TryGetValue(r.Name, out var known)) return known;
        var n = new AssemblyNameReference(r.Name, r.Version) { PublicKeyToken = r.PublicKeyToken, Culture = r.Culture };
        if (!_m.AssemblyReferences.Any(x => x.Name == n.Name)) _m.AssemblyReferences.Add(n);
        return _asmRefs[r.Name] = _m.AssemblyReferences.First(x => x.Name == n.Name);
    }

    public void Run()
    {
        var order = _s.Types.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();
        // 1. type shells (outer before nested), 2. member shells (so _fields/_methods are complete before any MemberRef/CA/override lookup),
        // 3. signatures/attributes/overrides, 4. bodies
        foreach (var t in order.Where(t => t.DeclaringType is null || Hoisted(t))) Shell(t);
        foreach (var t in order.Where(t => t.DeclaringType is not null && !Hoisted(t)).OrderBy(t => Depth(t))) Shell(t);
        foreach (var t in order) DeclareShells(t);
        var hosted = DeclareHostedShells();
        ComputeExternalSigMethods();
        foreach (var t in order) DeclareDetails(t);
        DeclareHostedDetails(hosted);
        if (_cli.SrFormat is { } srFormat)
        {
            if (SrFormatIsSimple(out var why)) _cli.Replace["System.SR::Format"] = srFormat;
            else Console.WriteLine("slicer: SR.Format keeps string.Format: " + why);
        }
        foreach (var t in order) Bodies(t);
        foreach (var t in hosted) Bodies(t);
        if (_selfCalling.Count > 0)
            throw new InvalidOperationException("[Intrinsic] members whose IL only calls itself (RyuJIT expands them), which csharpc must lower itself "
                + "(CodeGen/Intrinsics.cs) instead of copying: " + string.Join(", ", _selfCalling.Order(StringComparer.Ordinal)));

        EmbedStrings();
        if (_droppedSemantics.Count > 0)
            throw new InvalidOperationException("the slice would drop attributes that change what these members mean (copy them: CopiedAttributes):"
                + Environment.NewLine + string.Join(Environment.NewLine, _droppedSemantics.Select(d => "  " + d)));
        _m.Assembly.Write(_cli.Out, new WriterParameters { DeterministicMvid = true, Timestamp = 0 });
        var roots = _s.RootTypes.Concat(_s.RootTypes.SelectMany(Nested)).Distinct().Where(_types.ContainsKey);
        File.WriteAllLines(Path.ChangeExtension(_cli.Out, ".map"), roots.OrderBy(t => t.FullName, StringComparer.Ordinal).Select(t => MetadataName(t, false) + "=" + MetadataName(t, true))
            .Concat(_hostClass.OrderBy(kv => kv.Key.FullName, StringComparer.Ordinal).Select(kv => "members:" + MetadataName(kv.Key, false) + "=" + kv.Value.Namespace + "." + kv.Value.Name)));
        Console.WriteLine($"{_cli.Out}: {_types.Count} types, {_methods.Count} methods ({_methods.Values.Count(m => m.HasBody)} with bodies), {_fields.Count} fields; skipped {_skippedMembers} members");
        Console.WriteLine("UPSTREAM_TYPES=" + string.Join(",", _s.RootTypes.Where(t => t.DeclaringType is null).Select(t => t.FullName).Order(StringComparer.Ordinal)));
    }

    /// <summary>
    /// The slice's SR looks its messages up in System.Private.CoreLib.Strings.resources; csharpc registers an IL assembly's embedded
    /// .resources at compile time (and puts every entry into the program), so the slice carries only the entries its SR getters name.
    /// </summary>
    Dictionary<string, string> Strings
    {
        get
        {
            if (_strings is not null) return _strings;
            _strings = new(StringComparer.Ordinal);
            foreach (var r in _s.Core.Resources.OfType<EmbeddedResource>().Where(r => r.Name == "System.Private.CoreLib.Strings.resources"))
            {
                using var reader = new System.Resources.ResourceReader(new MemoryStream(r.GetResourceData()));
                var e = reader.GetEnumerator();
                while (e.MoveNext()) if (e.Key is string k && e.Value is string v) _strings[k] = v;
            }
            return _strings;
        }
    }
    Dictionary<string, string> _strings;

    void EmbedStrings()
    {
        if (Environment.GetEnvironmentVariable("SLICER_EMBED_STRINGS") is null) return; // the SR getters carry their text (see Bodies)
        if (!_s.Types.Any(t => t.FullName == "System.SR")) return;
        var wanted = _s.Methods.Where(m => m.DeclaringType.FullName == "System.SR" && m.Name.StartsWith("get_")).Select(m => m.Name[4..]).ToHashSet(StringComparer.Ordinal);
        foreach (var r in _s.Core.Resources.OfType<EmbeddedResource>().Where(r => r.Name == "System.Private.CoreLib.Strings.resources"))
        {
            using var reader = new System.Resources.ResourceReader(new MemoryStream(r.GetResourceData()));
            var kept = new MemoryStream();
            int total = 0, count = 0;
            using (var writer = new System.Resources.ResourceWriter(kept))
            {
                var e = reader.GetEnumerator();
                while (e.MoveNext())
                {
                    total++;
                    if (e.Key is string key && e.Value is string value && wanted.Contains(key)) { writer.AddResource(key, value); count++; }
                }
                writer.Generate();
            }
            _m.Resources.Add(new EmbeddedResource(r.Name, r.Attributes, kept.ToArray()));
            Console.WriteLine($"resources: {count} of {total} entries of {r.Name} kept for {wanted.Count} SR getters");
        }
    }

    static IEnumerable<TypeDefinition> Nested(TypeDefinition t) => t.NestedTypes.SelectMany(n => new[] { n }.Concat(Nested(n)));

    static int Depth(TypeDefinition t) { int d = 0; for (var x = t.DeclaringType; x is not null; x = x.DeclaringType) d++; return d; }

    /// <summary>
    /// A nested type whose declaring type stays outside the slice (MemoryExtensions.TryWriteInterpolatedStringHandler: MemoryExtensions is
    /// csharpc's own): it becomes a top-level type of the slice named Outer_Name, and the .map names its real nested name.
    /// </summary>
    bool Hoisted(TypeDefinition t) => t.DeclaringType is { } outer && !_s.Types.Contains(outer);

    static string HoistedName(TypeDefinition t) => t.DeclaringType is { } outer ? HoistedName(outer) + "_" + t.Name : t.Name;

    static TypeDefinition Outermost(TypeDefinition t) { while (t.DeclaringType is not null) t = t.DeclaringType; return t; }

    void Shell(TypeDefinition t)
    {
        var hoisted = Hoisted(t);
        var attributes = hoisted ? (t.Attributes & ~TypeAttributes.VisibilityMask) | (t.IsNestedPublic ? TypeAttributes.Public : TypeAttributes.NotPublic) : t.Attributes;
        var n = new TypeDefinition(Prefixed(t), hoisted ? HoistedName(t) : t.Name, attributes);
        if (t.DeclaringType is null || hoisted) _m.Types.Add(n); else _types[t.DeclaringType].NestedTypes.Add(n);
        foreach (var gp in t.GenericParameters) n.GenericParameters.Add(new GenericParameter(gp.Name, n) { Attributes = gp.Attributes });
        if (t.HasLayoutInfo || t.IsExplicitLayout || t.IsSequentialLayout) { n.PackingSize = t.PackingSize; n.ClassSize = t.ClassSize; }
        _types[t] = n;
    }

    /// <summary>Slice types live under CsharpcCoreLib.Upstream.* so they never collide with the reference pack's types of the same
    /// name, and are "corelib" code to the compiler (policies; names in reflection and stack traces through the .map written below).</summary>
    string Prefixed(TypeDefinition t)
    {
        if (Hoisted(t)) return Outermost(t).Namespace.Length == 0 ? _cli.Prefix : _cli.Prefix + "." + Outermost(t).Namespace;
        if (t.DeclaringType is not null || t.Name.StartsWith('<') || t.FullName == "System.Private.CoreLib.Strings") return t.Namespace;
        return t.Namespace.Length == 0 ? _cli.Prefix : _cli.Prefix + "." + t.Namespace;
    }

    string MetadataName(TypeDefinition t, bool prefixed)
    {
        if (prefixed && Hoisted(t)) return Prefixed(t) + "." + HoistedName(t);
        string Plain(TypeDefinition x, bool withPrefix) =>
            x.DeclaringType is null
                ? (withPrefix ? Prefixed(x) : x.Namespace) is { Length: > 0 } ns ? ns + "." + x.Name : x.Name
                : Plain(x.DeclaringType, withPrefix) + "+" + x.Name;
        return Plain(t, prefixed);
    }

    void DeclareShells(TypeDefinition t)
    {
        var n = _types[t];
        bool pid = t.Name == "<PrivateImplementationDetails>";
        foreach (var f in t.Fields)
        {
            if (pid && !_s.UsedFields.Contains(f)) { _skippedMembers++; continue; }
            var attrs = f.HasMarshalInfo ? f.Attributes : f.Attributes & ~FieldAttributes.HasFieldMarshal;
            var nf = new FieldDefinition(f.Name, attrs, Type(f.FieldType));
            if (f.HasConstant) nf.Constant = f.Constant;
            if (f.HasLayoutInfo) nf.Offset = f.Offset;
            if (f.HasMarshalInfo) nf.MarshalInfo = CopyMarshalInfo(f.MarshalInfo);
            if (f.InitialValue is { Length: > 0 } init) nf.InitialValue = init;
            n.Fields.Add(nf);
            _fields[f] = nf;
        }

        foreach (var m in t.Methods)
        {
            if (!_s.Methods.Contains(m)) { _skippedMembers++; continue; }
            var nm = new MethodDefinition(m.Name, m.Attributes, _m.TypeSystem.Void) { ImplAttributes = m.ImplAttributes, SemanticsAttributes = m.SemanticsAttributes,
                CallingConvention = m.CallingConvention, HasThis = m.HasThis, ExplicitThis = m.ExplicitThis };
            foreach (var gp in m.GenericParameters)
                nm.GenericParameters.Add(new GenericParameter(gp.Name, nm) { Attributes = gp.Attributes });
            n.Methods.Add(nm);
            _methods[m] = nm;
        }
    }

    void DeclareDetails(TypeDefinition t)
    {
        var n = _types[t];
        foreach (var (g, i) in t.GenericParameters.Select((g, i) => (g, i)))
        {
            foreach (var c in g.Constraints) n.GenericParameters[i].Constraints.Add(new GenericParameterConstraint(Type(c.ConstraintType)));
            CopyAttributes(g, n.GenericParameters[i], $"{t.FullName}<{g.Name}>");
        }
        if (t.BaseType is not null) n.BaseType = Type(t.BaseType);
        if (Environment.GetEnvironmentVariable("SLICER_NOIFACE") is null)
            foreach (var i in t.Interfaces)
                n.Interfaces.Add(new InterfaceImplementation(IsSlicedType(i.InterfaceType) ? Type(i.InterfaceType) : ExternalSigType(i.InterfaceType)));
        CopyAttributes(t, n, t.FullName);

        foreach (var f in t.Fields.Where(_fields.ContainsKey))
            CopyAttributes(f, _fields[f], $"{t.FullName}::{f.Name}");

        foreach (var m in t.Methods.Where(_methods.ContainsKey))
        {
            var nm = _methods[m];
            var externalTypes = _externalSigMethods.Contains(m);
            nm.ReturnType = externalTypes ? ExternalSigType(m.ReturnType) : Type(m.ReturnType);
            CopyReturnMetadata(m, nm);
            foreach (var p in m.Parameters) nm.Parameters.Add(CopyParameter(p, externalTypes));
            foreach (var (g, i) in m.GenericParameters.Select((g, i) => (g, i)))
            {
                foreach (var c in g.Constraints) nm.GenericParameters[i].Constraints.Add(new GenericParameterConstraint(Type(c.ConstraintType)));
                CopyAttributes(g, nm.GenericParameters[i], $"{t.FullName}::{m.Name}<{g.Name}>");
            }
            if (m.IsPInvokeImpl && m.PInvokeInfo is { } pi)
            {
                var module = _m.ModuleReferences.FirstOrDefault(r => r.Name == pi.Module.Name) ?? AddModuleRef(pi.Module.Name);
                nm.PInvokeInfo = new PInvokeInfo(pi.Attributes, pi.EntryPoint, module);
            }
            CopyAttributes(m, nm, $"{t.FullName}::{m.Name}");
            foreach (var (p, i) in m.Parameters.Select((p, i) => (p, i))) CopyAttributes(p, nm.Parameters[i], $"{t.FullName}::{m.Name}({p.Name})");
            CopyAttributes(m.MethodReturnType, nm.MethodReturnType, $"{t.FullName}::{m.Name}(return)");
        }
        foreach (var m in t.Methods.Where(_methods.ContainsKey))
            if (Environment.GetEnvironmentVariable("SLICER_NOOVR") is null)
                foreach (var o in m.Overrides)
                    _methods[m].Overrides.Add(IsSlicedType(o.DeclaringType) ? MethodRef(o) : ExternalMethodRef(o));

        foreach (var p in t.Properties)
        {
            if (!(p.GetMethod is not null && _methods.ContainsKey(p.GetMethod)) && !(p.SetMethod is not null && _methods.ContainsKey(p.SetMethod))) continue;
            var externalProp = (p.GetMethod is not null && _externalSigMethods.Contains(p.GetMethod))
                || (p.SetMethod is not null && _externalSigMethods.Contains(p.SetMethod));
            var np = new PropertyDefinition(p.Name, p.Attributes, externalProp ? ExternalSigType(p.PropertyType) : Type(p.PropertyType));
            if (p.GetMethod is not null && _methods.TryGetValue(p.GetMethod, out var g)) np.GetMethod = g;
            if (p.SetMethod is not null && _methods.TryGetValue(p.SetMethod, out var s)) np.SetMethod = s;
            CopyAttributes(p, np, $"{t.FullName}::{p.Name}");
            n.Properties.Add(np);
        }
        foreach (var e in t.Events)
        {
            var ne = new EventDefinition(e.Name, e.Attributes, Type(e.EventType));
            if (e.AddMethod is not null && _methods.TryGetValue(e.AddMethod, out var a)) ne.AddMethod = a;
            if (e.RemoveMethod is not null && _methods.TryGetValue(e.RemoveMethod, out var r)) ne.RemoveMethod = r;
            if (e.InvokeMethod is not null && _methods.TryGetValue(e.InvokeMethod, out var iv)) ne.InvokeMethod = iv;
            if (ne.AddMethod is not null || ne.RemoveMethod is not null) n.Events.Add(ne);
        }
    }

    readonly Dictionary<TypeDefinition, TypeDefinition> _hostClass = new();
    readonly Dictionary<TypeDefinition, List<MethodDefinition>> _hostedMethods = new();

    /// <summary>
    /// The primitives' implementations of the slice's static abstract interface members (Slice.Hosted), as static methods of one class per
    /// built-in type. The method is named after the member it implements, "System.IUtfChar`1.CastFrom" (the interface's metadata name
    /// without the slice prefix, '+' for a nested one), and the map file's "members:System.Char=CsharpcCoreLib.Upstream.System.CharInterfaceMembers"
    /// tells the compiler which built-in type the class stands in for (Frontend/UpstreamSlice.cs). Returns the CoreLib types whose bodies to copy.
    /// </summary>
    List<TypeDefinition> DeclareHostedShells()
    {
        var result = new List<TypeDefinition>();
        foreach (var (stop, methods) in _s.Hosted.OrderBy(kv => kv.Key.FullName, StringComparer.Ordinal))
        {
            var sorted = methods.OrderBy(m => m.FullName, StringComparer.Ordinal).ToList();
            _hostedMethods[stop] = sorted;
            // A generic interface's default members (INumberBase<TSelf>.TryParse over UTF-8) are hosted as generic methods of a non-generic
            // class: the interface's type parameters come first, then the member's own (HostedTypeArity).
            var shift = stop.GenericParameters.Count;
            var host = new TypeDefinition(stop.Namespace.Length == 0 ? _cli.Prefix : _cli.Prefix + "." + stop.Namespace, stop.Name.Replace('`', '_') + "InterfaceMembers",
                TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, _m.TypeSystem.Object);
            _m.Types.Add(host);
            _hostClass[stop] = host;
            foreach (var m in sorted)
            {
                // A member of an interface the slice carries (IUtfChar<TChar>.CastFrom): named after that interface's member. Anything else (a
                // `host:` root: `Log2`, or `System.Numerics.INumberBase<System.Int32>.IsNegative` implementing a reference-pack interface) keeps its
                // own metadata name, which is what the compiler looks up.
                var declared = m.Overrides.Select(Slice.SafeResolve).FirstOrDefault(d => d is not null && _types.ContainsKey(d.DeclaringType));
                var hostName = declared is not null ? declared.DeclaringType.FullName.Replace('/', '+') + "." + declared.Name : m.Name;
                var nm = new MethodDefinition(hostName, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, _m.TypeSystem.Void)
                    { ImplAttributes = m.ImplAttributes, CallingConvention = shift > 0 ? MethodCallingConvention.Generic : m.CallingConvention };
                foreach (var gp in stop.GenericParameters) nm.GenericParameters.Add(new GenericParameter(gp.Name, nm) { Attributes = gp.Attributes });
                // Generic members (CreateTruncating<TOther>) keep their type parameters and constraints.
                foreach (var gp in m.GenericParameters)
                    nm.GenericParameters.Add(new GenericParameter(gp.Name, nm) { Attributes = gp.Attributes });
                host.Methods.Add(nm);
                _methods[m] = nm;
            }
            result.Add(stop);
        }
        return result;
    }

    void DeclareHostedDetails(List<TypeDefinition> hosted)
    {
        foreach (var stop in hosted)
        {
            var shift = stop.GenericParameters.Count;
            foreach (var m in _hostedMethods[stop])
            {
                var nm = _methods[m];
                _hostedTypeArity = shift;
                try
                {
                    nm.ReturnType = Type(m.ReturnType);
                    CopyReturnMetadata(m, nm);
                    // An instance member: `this` (a value type's receiver address, a string itself) becomes the first parameter, so the body's
                    // ldarg.0 still reads it and the other arguments keep their numbers (BodiesOf maps the named ones).
                    if (m.HasThis)
                    {
                        var receiver = Type(stop);
                        if (shift > 0)
                        {
                            var inst = new GenericInstanceType(receiver);
                            for (int i = 0; i < shift; i++) inst.GenericArguments.Add(Positional(i, GenericParameterType.Method));
                            receiver = inst;
                        }
                        nm.Parameters.Add(new ParameterDefinition("this", ParameterAttributes.None, stop.IsValueType ? new ByReferenceType(receiver) : receiver));
                    }
                    foreach (var p in m.Parameters) nm.Parameters.Add(CopyParameter(p));
                    foreach (var (g, i) in stop.GenericParameters.Concat(m.GenericParameters).Select((g, i) => (g, i)))
                    {
                        if (i < nm.GenericParameters.Count && nm.GenericParameters[i].Constraints.Count == 0)
                            foreach (var c in g.Constraints) nm.GenericParameters[i].Constraints.Add(new GenericParameterConstraint(Type(c.ConstraintType)));
                        if (i < nm.GenericParameters.Count)
                            CopyAttributes(g, nm.GenericParameters[i], $"{stop.FullName}::{m.Name}<{g.Name}>");
                    }
                    CopyAttributes(m, nm, $"{stop.FullName}::{m.Name}");
                    var paramOffset = m.HasThis ? 1 : 0;
                    foreach (var (p, i) in m.Parameters.Select((p, i) => (p, i)))
                        CopyAttributes(p, nm.Parameters[i + paramOffset], $"{stop.FullName}::{m.Name}({p.Name})");
                    CopyAttributes(m.MethodReturnType, nm.MethodReturnType, $"{stop.FullName}::{m.Name}(return)");
                }
                finally { _hostedTypeArity = 0; }
            }
        }
    }

    /// <summary>
    /// Can every SR.Format call of the slice go to csharpc's `{n}` / `{n:spec}` formatter (UpstreamSupport.Format) and print what
    /// string.Format prints? Yes when each call's format argument is a CoreLib resource text (an SR getter, or a literal) whose items are all
    /// of those two forms, with `{{` / `}}` escapes and no braces inside a spec: the formatter implements exactly that grammar. The proof
    /// is over the IL the slice copies: the instruction that pushes the format argument is found by walking back over the arguments pushed
    /// after it, within straight-line code; anything else (a computed format, a branch in between) keeps string.Format.
    /// </summary>
    bool SrFormatIsSimple(out string why)
    {
        why = "";
        foreach (var m in _methods.Keys.Where(m => m.HasBody && m.DeclaringType.FullName != "System.SR"))
        {
            var targets = new HashSet<Instruction>();
            foreach (var i in m.Body.Instructions)
            {
                if (i.Operand is Instruction t) targets.Add(t);
                if (i.Operand is Instruction[] ts) foreach (var x in ts) targets.Add(x);
            }
            foreach (var h in m.Body.ExceptionHandlers) { targets.Add(h.TryStart); targets.Add(h.HandlerStart); if (h.FilterStart is not null) targets.Add(h.FilterStart); }
            foreach (var call in m.Body.Instructions)
            {
                if (call.OpCode.Code is not (Code.Call or Code.Callvirt) || call.Operand is not MethodReference { Name: "Format" } mr || mr.DeclaringType.FullName != "System.SR") continue;
                var formatIndex = mr.Parameters[0].ParameterType.FullName == "System.String" ? 0 : 1;
                var producer = Producer(call, mr.Parameters.Count - formatIndex - 1, targets);
                string text = producer switch
                {
                    { OpCode.Code: Code.Ldstr, Operand: string literal } => literal,
                    { OpCode.Code: Code.Call, Operand: MethodReference { Name: var getter } g } when g.DeclaringType.FullName == "System.SR" && getter.StartsWith("get_", StringComparison.Ordinal)
                        && Strings.TryGetValue(getter[4..], out var resource) => resource,
                    _ => null,
                };
                if (text is null) { why = $"{m.FullName}: the format argument at {call} is not a resource text"; return false; }
                if (!SimpleCompositeFormat(text)) { why = $"{m.FullName}: \"{text}\" has a format item other than {{n}} / {{n:spec}}"; return false; }
            }
        }
        return true;
    }

    /// <summary>The instruction that pushed the stack slot <paramref name="below"/> slots under the top before <paramref name="at"/>; null when not straight-line.</summary>
    static Instruction Producer(Instruction at, int below, HashSet<Instruction> branchTargets)
    {
        var need = below;
        for (var i = at.Previous; i is not null; i = i.Previous)
        {
            if (i.OpCode.FlowControl is not (FlowControl.Next or FlowControl.Call)) return null;
            var (pop, push) = StackEffect(i);
            if (pop < 0) return null;
            need -= push;
            if (need < 0) return push == 1 && need == -1 ? i : null;
            need += pop;
            if (branchTargets.Contains(i)) return null;
        }
        return null;
    }

    static (int Pop, int Push) StackEffect(Instruction i)
    {
        if (i.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj)
        {
            var mr = (MethodReference)i.Operand;
            var newobj = i.OpCode.Code == Code.Newobj;
            return (mr.Parameters.Count + (mr.HasThis && !newobj ? 1 : 0), newobj || mr.ReturnType.MetadataType != MetadataType.Void ? 1 : 0);
        }
        int Count(StackBehaviour b) => b switch
        {
            StackBehaviour.Pop0 or StackBehaviour.Push0 => 0,
            StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref or StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8
                or StackBehaviour.Pushr4 or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
            StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or StackBehaviour.Popi_popr4
                or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi or StackBehaviour.Push1_push1 => 2,
            StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or StackBehaviour.Popref_popi_popr4
                or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref => 3,
            _ => -1,
        };
        var pop = Count(i.OpCode.StackBehaviourPop);
        var push = Count(i.OpCode.StackBehaviourPush);
        return pop < 0 || push < 0 ? (-1, -1) : (pop, push);
    }

    /// <summary>Literal text with `{{` / `}}` escapes and items `{n}` or `{n:spec}` (n decimal digits, spec without braces): UpstreamSupport.Format's grammar.</summary>
    internal static bool SimpleCompositeFormat(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '}') { if (i + 1 < s.Length && s[i + 1] == '}') { i++; continue; } return false; }
            if (c != '{') continue;
            if (i + 1 < s.Length && s[i + 1] == '{') { i++; continue; }
            var j = i + 1;
            while (j < s.Length && char.IsAsciiDigit(s[j])) j++;
            if (j == i + 1 || j - i - 1 > 6 || j >= s.Length) return false;
            if (s[j] == ':') { j++; while (j < s.Length && s[j] is not ('{' or '}')) j++; }
            if (j >= s.Length || s[j] != '}') return false;
            i = j;
        }
        return true;
    }

    ModuleReference AddModuleRef(string name) { var r = new ModuleReference(name); _m.ModuleReferences.Add(r); return r; }

    // ---------------------------------------------------------------------------------------------------------------
    // Bodies
    // ---------------------------------------------------------------------------------------------------------------

    /// <summary>The copied members whose IL only calls itself (BodiesOf): all of them are reported at once.</summary>
    readonly List<string> _selfCalling = [];

    /// <summary>
    /// Whether the path every call of <paramref name="m"/> takes from its entry reaches a call of <paramref name="m"/> itself: the
    /// straight-line path, following unconditional branches and the branches on RuntimeHelpers.IsKnownConstant (false in a copied body,
    /// see below) and stopping at any other conditional branch, a return or a throw. Such a body can only recurse forever.
    /// </summary>
    static bool CallsItselfUnconditionally(MethodDefinition m, MethodBody body)
    {
        var seen = new HashSet<Instruction>();
        var knownConstantPushed = false;
        for (var i = body.Instructions.FirstOrDefault(); i is not null && seen.Add(i);)
        {
            var folded = knownConstantPushed;
            knownConstantPushed = false;
            switch (i.OpCode.Code)
            {
                case Code.Call or Code.Callvirt when i.Operand is MethodReference callee:
                    if (Slice.SafeResolve(callee) == m) return true;
                    knownConstantPushed = callee.Name == "IsKnownConstant" && callee.DeclaringType.FullName == "System.Runtime.CompilerServices.RuntimeHelpers";
                    i = i.Next;
                    break;
                case Code.Br or Code.Br_S:
                    i = (Instruction)i.Operand;
                    break;
                case Code.Brfalse or Code.Brfalse_S when folded:
                    i = (Instruction)i.Operand;
                    break;
                case Code.Brtrue or Code.Brtrue_S when folded:
                    i = i.Next;
                    break;
                case Code.Nop or Code.Ldarg or Code.Ldarg_S or Code.Ldarg_0 or Code.Ldarg_1 or Code.Ldarg_2 or Code.Ldarg_3 or Code.Ldarga or Code.Ldarga_S:
                    i = i.Next;
                    break;
                default:
                    return false;
            }
        }
        return false;
    }

    void Bodies(TypeDefinition t)
    {
        // A built-in generic type's hosted members (DeclareHosted) read its type parameters as their own leading method ones.
        _hostedTypeArity = _hostClass.ContainsKey(t) ? t.GenericParameters.Count : 0;
        try { BodiesOf(t); } finally { _hostedTypeArity = 0; }
    }

    void BodiesOf(TypeDefinition t)
    {
        foreach (var m in t.Methods.Where(_methods.ContainsKey))
        {
            if (!m.HasBody) continue;
            var nm = _methods[m];
            if (m.DeclaringType.FullName == "System.SR" && m.Name.StartsWith("get_") && m.IsStatic && m.Parameters.Count == 0 && Strings.TryGetValue(m.Name[4..], out var message))
            {
                // SR.Arg_Foo => GetResourceString("Arg_Foo"): branch on UpstreamSupport.GetUsingResourceKeys()
                // so the compiler's constant folding keeps only the resource key or the full text in the binary.
                var key = m.Name[4..];
                var scope = AsmRef(new AssemblyNameReference("CsharpcCoreLib", new Version(1, 0, 0, 0)));
                var getUsingKeys = new MethodReference("GetUsingResourceKeys", _m.TypeSystem.Boolean,
                    new TypeReference("CsharpcCoreLib", "UpstreamSupport", _m, scope, false));
                var literal = nm.Body.GetILProcessor();
                var fullMessage = Instruction.Create(OpCodes.Ldstr, message);
                literal.Emit(OpCodes.Call, getUsingKeys);
                literal.Emit(OpCodes.Brfalse_S, fullMessage);
                literal.Emit(OpCodes.Ldstr, key);
                literal.Emit(OpCodes.Ret);
                literal.Append(fullMessage);
                literal.Emit(OpCodes.Ret);
                continue;
            }
            var replacement = _cli.Replacement(m);
            if (replacement is "const:true" or "const:false")
            {
                var constIl = nm.Body.GetILProcessor();
                constIl.Emit(replacement == "const:true" ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                constIl.Emit(OpCodes.Ret);
                continue;
            }
            if (replacement == "unreachable")
            {
                var uIl = nm.Body.GetILProcessor();
                var ex = new TypeReference("System", "InvalidOperationException", _m, AsmRef(_s.RefAssemblyOf["System.InvalidOperationException"]));
                uIl.Emit(OpCodes.Newobj, new MethodReference(".ctor", _m.TypeSystem.Void, ex) { HasThis = true });
                uIl.Emit(OpCodes.Throw);
                continue;
            }
            if (replacement is { } selfForward && _cli.SelfTarget(_s.Core, selfForward) is { } self)
            {
                // "self:": a call of the slice's own copy of another CoreLib method, with the same arguments.
                var selfIl = nm.Body.GetILProcessor();
                if (nm.HasThis) selfIl.Emit(OpCodes.Ldarg_0);
                foreach (var p in nm.Parameters) selfIl.Emit(OpCodes.Ldarg, p);
                selfIl.Emit(OpCodes.Call, _methods[self]);
                if (selfForward.EndsWith("?nullref", StringComparison.Ordinal)) WrapPropertyGetterNullCheck(selfIl, nm.ReturnType, m.DeclaringType);
                selfIl.Emit(OpCodes.Ret);
                continue;
            }
            if (replacement is { } forward)
            {
                // "Assembly:Ns.Type::Method": forward every argument to csharpc's own implementation of the contract member.
                var colon = forward.IndexOf(':'); var sep = forward.IndexOf("::", StringComparison.Ordinal);
                var typeName = forward[(colon + 1)..sep]; var dot = typeName.LastIndexOf('.');
                var scope = AsmRef(new AssemblyNameReference(forward[..colon], new Version(1, 0, 0, 0)));
                var call = new MethodReference(forward[(sep + 2)..], nm.ReturnType, new TypeReference(typeName[..dot], typeName[(dot + 1)..], _m, scope, false));
                // An instance member forwards `this` as a leading object parameter (the slice's own type has no name csharpc's corelib can use
                // in a signature; Stream.BeginRead -> UpstreamStreamSupport.BeginRead(object, ...)).
                if (nm.HasThis) call.Parameters.Add(new ParameterDefinition(_m.TypeSystem.Object));
                foreach (var p in nm.Parameters) call.Parameters.Add(new ParameterDefinition(p.ParameterType));
                MethodReference target = call;
                if (nm.HasGenericParameters)
                {
                    // A generic method forwards with its own type parameters (ThrowHelper.ThrowKeyNotFoundException<T>(T key)).
                    foreach (var _ in nm.GenericParameters) call.GenericParameters.Add(new GenericParameter(call));
                    var instance = new GenericInstanceMethod(call);
                    foreach (var gp in nm.GenericParameters) instance.GenericArguments.Add(gp);
                    target = instance;
                }
                var il = nm.Body.GetILProcessor();
                if (nm.HasThis) il.Emit(OpCodes.Ldarg_0);
                foreach (var p in nm.Parameters) il.Emit(OpCodes.Ldarg, p);
                il.Emit(OpCodes.Call, target);
                il.Emit(OpCodes.Ret);
                continue;
            }
            var ob = m.Body;
            // A JIT intrinsic whose IL calls itself unconditionally (Math.ReciprocalEstimate, double.MultiplyAddEstimate; Math.SinCos once
            // IsKnownConstant is folded to false: RyuJIT expands them) has no portable body: copied, it recurses forever (a loop once LLVM
            // turns the tail call around). Its implementation is csharpc's.
            if (CallsItselfUnconditionally(m, ob))
            {
                _selfCalling.Add(m.FullName);
                continue;
            }
            var nb = nm.Body;
            nb.InitLocals = ob.InitLocals; nb.MaxStackSize = Math.Max(ob.MaxStackSize, 1);
            var vars = new List<VariableDefinition>();
            foreach (var v in ob.Variables) { var nv = new VariableDefinition(Type(v.VariableType)); nb.Variables.Add(nv); vars.Add(nv); }
            var live = _s.LiveInstructions(ob);
            var targeted = live is null ? null : new HashSet<Instruction>();
            if (targeted is not null)
                foreach (var i in ob.Instructions)
                    if (i.Operand is Instruction target) targeted.Add(target);
                    else if (i.Operand is Instruction[] targets) targeted.UnionWith(targets);
            var map = new Dictionary<Instruction, Instruction>();
            foreach (var i in ob.Instructions) { var ni = Instruction.Create(OpCodes.Nop); if (live is null || live.Contains(i)) ni.OpCode = i.OpCode; map[i] = ni; nb.Instructions.Add(ni); }
            foreach (var i in ob.Instructions)
            {
                if (live is not null && !live.Contains(i)) continue;
                var ni = map[i];
                ni.Operand = i.Operand switch
                {
                    Instruction target => map[target],
                    Instruction[] targets => targets.Select(x => map[x]).ToArray(),
                    VariableDefinition v => vars[v.Index],
                    ParameterDefinition p => p == ob.ThisParameter ? (nm.HasThis ? nb.ThisParameter : nm.Parameters[0]) : nm.Parameters[p.Index + (m.HasThis && !nm.HasThis ? 1 : 0)],
                    MethodReference mr => MethodRef(mr),
                    FieldReference fr => FieldRef(fr),
                    TypeReference tr => Type(tr),
                    CallSite cs => CallSiteOf(cs),
                    var other => other,
                };
            }
            // A folded getter (Cli.Fold) or disabled EventSource.IsEnabled() loads its constant, and an immediately following non-targeted
            // branch becomes an unconditional jump or nop so dead folded branches stay unreachable without referencing skipped members.
            foreach (var i in ob.Instructions)
                if ((live is null || live.Contains(i)) && _cli.FoldedValueAt(i) is { } value)
                {
                    if (_cli.IsDisabledLog(i.Previous))
                    {
                        if (targeted is not null && targeted.Contains(i))
                        {
                            // A branch lands directly on IsEnabled() expecting Log on the stack: pop it instead of nop'ing ldsfld Log.
                            var popped = map[i];
                            popped.OpCode = OpCodes.Pop;
                            popped.Operand = null;
                            nb.GetILProcessor().InsertAfter(popped, Instruction.Create(value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0));
                            continue;
                        }
                        map[i.Previous].OpCode = OpCodes.Nop;
                        map[i.Previous].Operand = null;
                    }
                    if (targeted is not null && i.Next is { } br && !targeted.Contains(br)
                        && br.OpCode.Code is Code.Brtrue or Code.Brtrue_S or Code.Brfalse or Code.Brfalse_S)
                    {
                        map[i].OpCode = OpCodes.Nop;
                        map[i].Operand = null;
                        if (value == (br.OpCode.Code is Code.Brtrue or Code.Brtrue_S))
                            map[br].OpCode = br.OpCode.Code is Code.Brtrue_S or Code.Brfalse_S ? OpCodes.Br_S : OpCodes.Br;
                        else
                        {
                            map[br].OpCode = OpCodes.Nop;
                            map[br].Operand = null;
                        }
                    }
                    else
                    {
                        map[i].OpCode = value ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0;
                        map[i].Operand = null;
                    }
                }
            // RuntimeHelpers.IsKnownConstant(x): a JIT hint ("is x a constant at this call site?") whose IL body is never meant to run and which
            // the reference pack does not declare. False is always a correct answer (the general path follows): the argument is popped.
            foreach (var i in ob.Instructions)
                if ((live is null || live.Contains(i)) && i.OpCode == OpCodes.Call && i.Operand is MethodReference known && known.Name == "IsKnownConstant" && known.Parameters.Count == 1
                    && known.DeclaringType.FullName == "System.Runtime.CompilerServices.RuntimeHelpers")
                {
                    var popped = map[i];
                    popped.OpCode = OpCodes.Pop;
                    popped.Operand = null;
                    nb.GetILProcessor().InsertAfter(popped, Instruction.Create(OpCodes.Ldc_I4_0));
                }
            // A callvirt of an instance member the slice hosts as a static (`this.` host roots) is a call of that static.
            foreach (var ni in nb.Instructions)
                if (ni.OpCode == OpCodes.Callvirt && ni.Operand is MethodDefinition target && !target.HasThis && target.IsStatic) ni.OpCode = OpCodes.Call;
            foreach (var h in ob.ExceptionHandlers)
            {
                var nh = new ExceptionHandler(h.HandlerType)
                {
                    TryStart = map[h.TryStart], TryEnd = h.TryEnd is null ? null : map[h.TryEnd],
                    HandlerStart = map[h.HandlerStart], HandlerEnd = h.HandlerEnd is null ? null : map[h.HandlerEnd],
                    FilterStart = h.FilterStart is null ? null : map[h.FilterStart],
                    CatchType = h.CatchType is null ? null : Type(h.CatchType),
                };
                nb.ExceptionHandlers.Add(nh);
            }
            // An instance member of a built-in reference type hosted as a static (string.Split): a call of it, from csharpc's code or the slice's
            // own (a callvirt rewritten above), must throw NullReferenceException on a null receiver as the callvirt did, before the body runs.
            if (m.HasThis && !nm.HasThis && !m.DeclaringType.IsValueType)
            {
                var il = nb.GetILProcessor();
                var first = nb.Instructions[0];
                var nre = _s.Core.GetType("System.NullReferenceException").Methods.Single(c => c.IsConstructor && !c.IsStatic && c.Parameters.Count == 0);
                il.InsertBefore(first, Instruction.Create(OpCodes.Ldarg_0));
                il.InsertBefore(first, Instruction.Create(OpCodes.Brtrue, first));
                il.InsertBefore(first, Instruction.Create(OpCodes.Newobj, MethodRef(nre)));
                il.InsertBefore(first, Instruction.Create(OpCodes.Throw));
            }
        }
    }

    CallSite CallSiteOf(CallSite cs)
    {
        var n = new CallSite(Type(cs.ReturnType)) { CallingConvention = cs.CallingConvention, HasThis = cs.HasThis, ExplicitThis = cs.ExplicitThis };
        foreach (var p in cs.Parameters) n.Parameters.Add(new ParameterDefinition(Type(p.ParameterType)));
        return n;
    }

    // ---------------------------------------------------------------------------------------------------------------
    // References
    // ---------------------------------------------------------------------------------------------------------------

    bool IsSlicedType(TypeReference t)
    {
        if (t is null) return false;
        var e = t.GetElementType();
        return (e as TypeDefinition ?? SafeResolveType(e)) is { } td && _types.ContainsKey(td);
    }

    bool IsPublicRefType(TypeDefinition d) => _s.RefAssemblyOf.ContainsKey(d.FullName);

    bool MentionsSlicedPublicType(TypeReference t) => t switch
    {
        null or GenericParameter => false,
        GenericInstanceType g => MentionsSlicedPublicType(g.ElementType) || g.GenericArguments.Any(MentionsSlicedPublicType),
        ArrayType a => MentionsSlicedPublicType(a.ElementType),
        ByReferenceType b => MentionsSlicedPublicType(b.ElementType),
        PointerType p => MentionsSlicedPublicType(p.ElementType),
        PinnedType p => MentionsSlicedPublicType(p.ElementType),
        SentinelType s => MentionsSlicedPublicType(s.ElementType),
        RequiredModifierType rm => MentionsSlicedPublicType(rm.ModifierType) || MentionsSlicedPublicType(rm.ElementType),
        OptionalModifierType om => MentionsSlicedPublicType(om.ModifierType) || MentionsSlicedPublicType(om.ElementType),
        FunctionPointerType fp => MentionsSlicedPublicType(fp.ReturnType) || fp.Parameters.Any(p => MentionsSlicedPublicType(p.ParameterType)),
        TypeDefinition d => _types.ContainsKey(d) && IsPublicRefType(d),
        _ => SafeResolveType(t) is { } td && _types.ContainsKey(td) && IsPublicRefType(td),
    };

    bool MethodMentionsSlicedPublicType(MethodDefinition m) =>
        MentionsSlicedPublicType(m.ReturnType) || m.Parameters.Any(p => MentionsSlicedPublicType(p.ParameterType));

    // Methods whose signatures cross into un-sliced reference-pack types (external overrides, overrides of virtuals
    // introduced on external base classes, or public virtuals implementing external interface members) keep
    // reference-pack StopType identities so interface maps, vtables, and overrides match across the boundary
    // instead of splitting into duplicate Upstream entries.
    void ComputeExternalSigMethods()
    {
        static bool SameParamShape(TypeReference a, TypeReference b)
        {
            if (a is GenericParameter || b is GenericParameter) return true;
            if (a.MetadataType != b.MetadataType) return false;
            if (a is ByReferenceType ba && b is ByReferenceType bb) return SameParamShape(ba.ElementType, bb.ElementType);
            if (a is PointerType pa && b is PointerType pb) return SameParamShape(pa.ElementType, pb.ElementType);
            if (a is ArrayType aa && b is ArrayType ab) return aa.Rank == ab.Rank && SameParamShape(aa.ElementType, ab.ElementType);
            if (a is GenericInstanceType ga && b is GenericInstanceType gb)
                return ga.ElementType.FullName == gb.ElementType.FullName && ga.GenericArguments.Count == gb.GenericArguments.Count;
            return a.FullName == b.FullName;
        }
        static bool MatchesShape(MethodDefinition cand, MethodDefinition target)
        {
            if (cand.Name != target.Name || cand.HasThis != target.HasThis
                || cand.GenericParameters.Count != target.GenericParameters.Count
                || cand.Parameters.Count != target.Parameters.Count)
                return false;
            for (var i = 0; i < cand.Parameters.Count; i++)
                if (!SameParamShape(cand.Parameters[i].ParameterType, target.Parameters[i].ParameterType))
                    return false;
            return true;
        }
        bool OverridesExternalVirtual(MethodDefinition m)
        {
            if (!m.IsVirtual || m.IsNewSlot || m.DeclaringType is null) return false;
            for (var b = m.DeclaringType.BaseType; b is not null;)
            {
                var bt = SafeResolveType(b.GetElementType());
                if (bt is null) return false;
                var sliced = _types.ContainsKey(bt);
                foreach (var bm in bt.Methods)
                {
                    if (!bm.IsVirtual || !MatchesShape(bm, m)) continue;
                    if (!sliced) return true;
                    if (bm.IsNewSlot) return false;
                    break;
                }
                b = bt.BaseType;
            }
            return false;
        }
        bool ImplementsExternalInterface(MethodDefinition m)
        {
            if (!m.IsVirtual || !m.IsPublic || m.DeclaringType is null) return false;
            var seen = new HashSet<TypeDefinition>();
            var stack = new Stack<TypeDefinition>();
            for (var cur = m.DeclaringType; cur is not null; cur = cur.BaseType is { } b ? SafeResolveType(b.GetElementType()) : null)
            {
                foreach (var i in cur.Interfaces)
                {
                    if (IsSlicedType(i.InterfaceType)) continue;
                    if (SafeResolveType(i.InterfaceType.GetElementType()) is { } id && seen.Add(id)) stack.Push(id);
                }
            }
            while (stack.TryPop(out var iface))
            {
                if (iface.Methods.Any(im => MatchesShape(im, m))) return true;
                foreach (var bi in iface.Interfaces)
                    if (SafeResolveType(bi.InterfaceType.GetElementType()) is { } bid && seen.Add(bid)) stack.Push(bid);
            }
            return false;
        }
        foreach (var m in _methods.Keys)
        {
            if (!MethodMentionsSlicedPublicType(m)) continue;
            var externalOverride = m.HasOverrides && m.Overrides.Any(o => !IsSlicedType(o.DeclaringType));
            if (externalOverride || OverridesExternalVirtual(m) || ImplementsExternalInterface(m))
                _externalSigMethods.Add(m);
        }
    }

    TypeReference ExternalSigType(TypeReference t)
    {
        switch (t)
        {
            case null: return null;
            case GenericParameter gp when _hostedTypeArity > 0:
                return Positional(gp.Type == GenericParameterType.Type ? gp.Position : gp.Position + _hostedTypeArity, GenericParameterType.Method);
            case GenericParameter gp: return Positional(gp.Position, gp.Type);
            case GenericInstanceType g:
            {
                var n = new GenericInstanceType(ExternalSigType(g.ElementType));
                foreach (var a in g.GenericArguments) n.GenericArguments.Add(ExternalSigType(a));
                return n;
            }
            case ArrayType a:
            {
                var n = new ArrayType(ExternalSigType(a.ElementType), a.Rank);
                for (int i = 0; i < a.Rank; i++) n.Dimensions[i] = a.Dimensions[i];
                return n;
            }
            case ByReferenceType b: return new ByReferenceType(ExternalSigType(b.ElementType));
            case PointerType p: return new PointerType(ExternalSigType(p.ElementType));
            case PinnedType p: return new PinnedType(ExternalSigType(p.ElementType));
            case SentinelType s: return new SentinelType(ExternalSigType(s.ElementType));
            case RequiredModifierType rm: return new RequiredModifierType(ExternalSigType(rm.ModifierType), ExternalSigType(rm.ElementType));
            case OptionalModifierType om: return new OptionalModifierType(ExternalSigType(om.ModifierType), ExternalSigType(om.ElementType));
            case FunctionPointerType fp:
            {
                var n = new FunctionPointerType { ReturnType = ExternalSigType(fp.ReturnType), CallingConvention = fp.CallingConvention, HasThis = fp.HasThis, ExplicitThis = fp.ExplicitThis };
                foreach (var p in fp.Parameters) n.Parameters.Add(new ParameterDefinition(ExternalSigType(p.ParameterType)));
                return n;
            }
            case TypeDefinition d:
                if (_types.TryGetValue(d, out var copied) && !IsPublicRefType(d)) return copied;
                return StopType(d);
            default:
                throw new InvalidOperationException("type reference outside CoreLib: " + t.FullName);
        }
    }

    TypeReference ExternalSignature(TypeReference t)
    {
        var saved = _hostedTypeArity;
        _hostedTypeArity = 0;
        try { return ExternalSigType(t); } finally { _hostedTypeArity = saved; }
    }

    MethodReference ExternalMethodRef(MethodReference mr)
    {
        if (mr is GenericInstanceMethod gim)
        {
            var n = new GenericInstanceMethod(ExternalMethodRef(gim.ElementMethod));
            foreach (var a in gim.GenericArguments) n.GenericArguments.Add(ExternalSigType(a));
            return n;
        }
        var r = new MethodReference(mr.Name, ExternalSignature(mr.ReturnType), ExternalSigType(mr.DeclaringType)) { HasThis = mr.HasThis, ExplicitThis = mr.ExplicitThis, CallingConvention = mr.CallingConvention };
        foreach (var p in mr.Parameters) r.Parameters.Add(new ParameterDefinition(ExternalSignature(p.ParameterType)));
        for (int i = 0; i < mr.GenericParameters.Count; i++) r.GenericParameters.Add(new GenericParameter("M" + i, r));
        return r;
    }

    TypeReference Type(TypeReference t)
    {
        switch (t)
        {
            case null: return null;
            case GenericParameter gp when _hostedTypeArity > 0:
                return Positional(gp.Type == GenericParameterType.Type ? gp.Position : gp.Position + _hostedTypeArity, GenericParameterType.Method);
            case GenericParameter gp: return Positional(gp.Position, gp.Type);
            case GenericInstanceType g:
            {
                var n = new GenericInstanceType(Type(g.ElementType));
                foreach (var a in g.GenericArguments) n.GenericArguments.Add(Type(a));
                return n;
            }
            case ArrayType a:
            {
                var n = new ArrayType(Type(a.ElementType), a.Rank);
                for (int i = 0; i < a.Rank; i++) n.Dimensions[i] = a.Dimensions[i];
                return n;
            }
            case ByReferenceType b: return new ByReferenceType(Type(b.ElementType));
            case PointerType p: return new PointerType(Type(p.ElementType));
            case PinnedType p: return new PinnedType(Type(p.ElementType));
            case SentinelType s: return new SentinelType(Type(s.ElementType));
            case RequiredModifierType rm: return new RequiredModifierType(Type(rm.ModifierType), Type(rm.ElementType));
            case OptionalModifierType om: return new OptionalModifierType(Type(om.ModifierType), Type(om.ElementType));
            case FunctionPointerType fp:
            {
                var n = new FunctionPointerType { ReturnType = Type(fp.ReturnType), CallingConvention = fp.CallingConvention, HasThis = fp.HasThis, ExplicitThis = fp.ExplicitThis };
                foreach (var p in fp.Parameters) n.Parameters.Add(new ParameterDefinition(Type(p.ParameterType)));
                return n;
            }
            case TypeDefinition d:
                if (_types.TryGetValue(d, out var copied)) return copied;
                return StopType(d);
            default:
                throw new InvalidOperationException("type reference outside CoreLib: " + t.FullName);
        }
    }

    TypeReference StopType(TypeDefinition d)
    {
        if (d.Namespace == "System" && d.DeclaringType is null)
        {
            var ts = _m.TypeSystem;
            switch (d.Name)
            {
                case "Void": return ts.Void;
                case "Boolean": return ts.Boolean;
                case "Char": return ts.Char;
                case "SByte": return ts.SByte;
                case "Byte": return ts.Byte;
                case "Int16": return ts.Int16;
                case "UInt16": return ts.UInt16;
                case "Int32": return ts.Int32;
                case "UInt32": return ts.UInt32;
                case "Int64": return ts.Int64;
                case "UInt64": return ts.UInt64;
                case "Single": return ts.Single;
                case "Double": return ts.Double;
                case "String": return ts.String;
                case "Object": return ts.Object;
                case "IntPtr": return ts.IntPtr;
                case "UIntPtr": return ts.UIntPtr;
                case "TypedReference": return ts.TypedReference;
            }
        }
        TypeReference r;
        if (_cli.Redirect.TryGetValue(d.FullName, out var redirect))
        {
            // "Assembly:Ns.Type`1": csharpc's own implementation of an internal contract type.
            var colon = redirect.IndexOf(':'); var full = redirect[(colon + 1)..]; var dot = full.LastIndexOf('.');
            return new TypeReference(full[..dot], full[(dot + 1)..], _m, AsmRef(new AssemblyNameReference(redirect[..colon], new Version(1, 0, 0, 0))), d.IsValueType);
        }
        if (d.DeclaringType is not null)
        {
            // A nested type whose declaring type may be copied (EventSource's delegate cache <>O, or a sliced public nested type
            // such as TimeZoneInfo.TransitionTime crossing an external boundary): keep the reference-pack declaring type when
            // public so Roslyn resolves the exact System.Runtime type, and CoreLib only when internal.
            r = new TypeReference(string.Empty, d.Name, _m, null, d.IsValueType)
            {
                DeclaringType = StopType(d.DeclaringType),
            };
        }
        else
        {
            // Public types of the reference pack: its assembly; a contract-internal type: System.Private.CoreLib, which csharpc's
            // facade does not forward (the reference shows up as an unresolved token only if the method is reached).
            var scope = _s.RefAssemblyOf.TryGetValue(d.FullName, out var refAsm) ? AsmRef(refAsm) : CoreRef();
            r = new TypeReference(d.Namespace, d.Name, _m, scope, d.IsValueType);
        }
        // (generic parameter stand-ins on type references are not needed by signatures)
        return r;
    }

    /// <summary>
    /// "self:...?nullref" (TraceLogging's PropertyValue.GetReferenceTypePropertyGetter, csharpc profile): the getter the replacement returns
    /// (Func&lt;PropertyValue, PropertyValue&gt;, reading through PropertyInfo.GetValue) is wrapped so that a null container is a
    /// NullReferenceException, as the delegate over the property's getter that .NET builds for a reference type throws (GetValue(null) would
    /// be a TargetException). The wrapper is a small class of the slice:
    ///   sealed class NullCheckedPropertyGetter { Func&lt;PV, PV&gt; inner; PV Get(PV c) => c.ReferenceValue == null ? throw new NullReferenceException() : inner(c); }
    /// </summary>
    void WrapPropertyGetterNullCheck(ILProcessor il, TypeReference funcType, TypeDefinition propertyValue)
    {
        var pv = _types[propertyValue];
        var ts = _m.TypeSystem;
        var func = (GenericInstanceType)funcType;
        var wrapperIdx = _nullCheckedGetterCount++;
        var wrapperName = wrapperIdx == 0 ? "NullCheckedPropertyGetter" : $"NullCheckedPropertyGetter_{wrapperIdx}";
        var wrapper = new TypeDefinition(pv.Namespace, wrapperName, TypeAttributes.NotPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit, ts.Object);
        _m.Types.Add(wrapper);
        var inner = new FieldDefinition("inner", FieldAttributes.Private | FieldAttributes.InitOnly, funcType);
        wrapper.Fields.Add(inner);
        var ctor = new MethodDefinition(".ctor", MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName, ts.Void);
        ctor.Parameters.Add(new ParameterDefinition("inner", ParameterAttributes.None, funcType));
        var c = ctor.Body.GetILProcessor();
        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Call, new MethodReference(".ctor", ts.Void, ts.Object) { HasThis = true });
        c.Emit(OpCodes.Ldarg_0);
        c.Emit(OpCodes.Ldarg_1);
        c.Emit(OpCodes.Stfld, inner);
        c.Emit(OpCodes.Ret);
        wrapper.Methods.Add(ctor);
        var get = new MethodDefinition("Get", MethodAttributes.Public | MethodAttributes.HideBySig, pv);
        get.Parameters.Add(new ParameterDefinition("container", ParameterAttributes.None, pv));
        var g = get.Body.GetILProcessor();
        var referenceValue = _methods[propertyValue.Methods.Single(x => x.Name == "get_ReferenceValue")];
        var ok = g.Create(OpCodes.Ldarg_0);
        g.Emit(OpCodes.Ldarga_S, get.Parameters[0]);
        g.Emit(OpCodes.Call, referenceValue);
        g.Emit(OpCodes.Brtrue_S, ok);
        var nre = new TypeReference("System", "NullReferenceException", _m, AsmRef(_s.RefAssemblyOf["System.NullReferenceException"]));
        g.Emit(OpCodes.Newobj, new MethodReference(".ctor", ts.Void, nre) { HasThis = true });
        g.Emit(OpCodes.Throw);
        g.Append(ok);
        g.Emit(OpCodes.Ldfld, inner);
        g.Emit(OpCodes.Ldarg_1);
        var open = func.ElementType;
        while (open.GenericParameters.Count < 2) open.GenericParameters.Add(new GenericParameter(open.GenericParameters.Count == 0 ? "T" : "TResult", open));
        var invoke = new MethodReference("Invoke", open.GenericParameters[1], func) { HasThis = true };
        invoke.Parameters.Add(new ParameterDefinition(open.GenericParameters[0]));
        g.Emit(OpCodes.Callvirt, invoke);
        g.Emit(OpCodes.Ret);
        wrapper.Methods.Add(get);
        // (the replaced method: the getter on the stack becomes new NullCheckedPropertyGetter(getter).Get as a Func<PV, PV>)
        il.Emit(OpCodes.Newobj, ctor);
        il.Emit(OpCodes.Ldftn, get);
        var funcCtor = new MethodReference(".ctor", ts.Void, func) { HasThis = true };
        funcCtor.Parameters.Add(new ParameterDefinition(ts.Object));
        funcCtor.Parameters.Add(new ParameterDefinition(ts.IntPtr));
        il.Emit(OpCodes.Newobj, funcCtor);
    }

    /// <summary>
    /// Non-zero while copying a member hosted from a generic built-in type (DeclareHosted): its <c>!n</c> becomes <c>!!n</c> and its own
    /// <c>!!n</c> becomes <c>!!(n + arity)</c>. Only in its own context (body types, declaring types, generic arguments): the signature of a
    /// member it references names that member's parameters (<see cref="Signature"/>).
    /// </summary>
    int _hostedTypeArity;

    TypeReference Signature(TypeReference t)
    {
        var saved = _hostedTypeArity;
        _hostedTypeArity = 0;
        try { return Type(t); } finally { _hostedTypeArity = saved; }
    }

    // Signatures name generic parameters by kind and position only; the owners here are stand-ins that carry enough parameters.
    TypeReference _typeOwner; MethodReference _methodOwner;

    GenericParameter Positional(int position, GenericParameterType kind)
    {
        IGenericParameterProvider owner = kind == GenericParameterType.Type
            ? _typeOwner ??= new TypeReference("", "<T>", _m, null)
            : _methodOwner ??= new MethodReference("<M>", _m.TypeSystem.Void, new TypeReference("", "<D>", _m, null));
        while (owner.GenericParameters.Count <= position) owner.GenericParameters.Add(new GenericParameter((kind == GenericParameterType.Type ? "T" : "M") + owner.GenericParameters.Count, owner));
        return owner.GenericParameters[position];
    }

    AssemblyNameReference CoreRef() => AsmRef(new AssemblyNameReference("System.Private.CoreLib", new Version(11, 0, 0, 0)));

    MethodReference MethodRef(MethodReference mr)
    {
        if (mr is GenericInstanceMethod gim)
        {
            var n = new GenericInstanceMethod(MethodRef(gim.ElementMethod));
            foreach (var a in gim.GenericArguments) n.GenericArguments.Add(Type(a));
            return n;
        }
        if (mr.DeclaringType is not GenericInstanceType && mr.CallingConvention != MethodCallingConvention.VarArg
            && (mr as MethodDefinition ?? SafeResolve(mr)) is { } md && _methods.TryGetValue(md, out var copied))
            return copied;
        // A static member of a type that stays outside the slice with a replacement (Interop.GetRandomBytes): the call goes to csharpc's own.
        if (!mr.HasThis && !mr.HasGenericParameters && (mr as MethodDefinition ?? SafeResolve(mr)) is { } stopped && _cli.Replacement(stopped) is { } forward
            && !forward.StartsWith("const:", StringComparison.Ordinal) && !forward.StartsWith("self:", StringComparison.Ordinal) && forward != "unreachable")
        {
            var colon = forward.IndexOf(':'); var sep = forward.IndexOf("::", StringComparison.Ordinal);
            var typeName = forward[(colon + 1)..sep]; var dot = typeName.LastIndexOf('.');
            var scope = AsmRef(new AssemblyNameReference(forward[..colon], new Version(1, 0, 0, 0)));
            var call = new MethodReference(forward[(sep + 2)..], Signature(mr.ReturnType), new TypeReference(typeName[..dot], typeName[(dot + 1)..], _m, scope, false));
            // A parameter of a non-public type the slice defines is an object: csharpc's corelib cannot name it (AppContext.LogSwitchValues(RuntimeEventSource)).
            foreach (var p in mr.Parameters)
                call.Parameters.Add(new ParameterDefinition(SafeResolveType(p.ParameterType) is { IsPublic: false, IsNestedPublic: false } own && _s.Types.Contains(own) && !own.IsValueType
                    ? _m.TypeSystem.Object : Signature(p.ParameterType)));
            return call;
        }
        if (!IsSlicedType(mr.DeclaringType)) return ExternalMethodRef(mr);
        if (mr.DeclaringType is GenericInstanceType && (mr as MethodDefinition ?? SafeResolve(mr)) is { } md2 && _externalSigMethods.Contains(md2))
        {
            var er = new MethodReference(mr.Name, ExternalSignature(mr.ReturnType), Type(mr.DeclaringType)) { HasThis = mr.HasThis, ExplicitThis = mr.ExplicitThis, CallingConvention = mr.CallingConvention };
            foreach (var p in mr.Parameters) er.Parameters.Add(new ParameterDefinition(ExternalSignature(p.ParameterType)));
            for (int i = 0; i < mr.GenericParameters.Count; i++) er.GenericParameters.Add(new GenericParameter("M" + i, er));
            return er;
        }
        var r = new MethodReference(mr.Name, Signature(mr.ReturnType), Type(mr.DeclaringType)) { HasThis = mr.HasThis, ExplicitThis = mr.ExplicitThis, CallingConvention = mr.CallingConvention };
        foreach (var p in mr.Parameters) r.Parameters.Add(new ParameterDefinition(Signature(p.ParameterType)));
        for (int i = 0; i < mr.GenericParameters.Count; i++) r.GenericParameters.Add(new GenericParameter("M" + i, r));
        return r;
    }

    static TypeDefinition SafeResolveType(TypeReference r)
    {
        try { return r is TypeSpecification ? null : r.Resolve(); } catch (AssemblyResolutionException) { return null; }
    }

    static MethodDefinition SafeResolve(MethodReference r)
    {
        try { return r.Resolve(); } catch (AssemblyResolutionException) { return null; }
    }

    static FieldDefinition SafeResolveField(FieldReference r)
    {
        try { return r.Resolve(); } catch (AssemblyResolutionException) { return null; }
    }

    FieldReference FieldRef(FieldReference fr)
    {
        if (fr.DeclaringType is not GenericInstanceType && (fr as FieldDefinition ?? SafeResolveField(fr)) is { } fd && _fields.TryGetValue(fd, out var copied))
            return copied;
        if (!IsSlicedType(fr.DeclaringType))
            return new FieldReference(fr.Name, ExternalSignature(fr.FieldType), ExternalSigType(fr.DeclaringType));
        return new FieldReference(fr.Name, Signature(fr.FieldType), Type(fr.DeclaringType));
    }
}
