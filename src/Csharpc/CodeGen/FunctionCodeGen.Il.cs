using System.Reflection.Metadata;
using Csharpc.Frontend.Il;
using Csharpc.Llvm;
using Microsoft.CodeAnalysis;

namespace Csharpc.CodeGen;

/// <summary>Kinds of values on the IL evaluation stack (ECMA-335 III.1.1), as csharpc represents them.</summary>
internal enum IlKind
{
    Int32,      // i32 (bool, char, small integers and int32 widened, as the CLI does)
    Int64,      // i64
    NativeInt,  // pointer-sized integer
    Float,      // float or double (the CLI's F; the LLVM type keeps the precision)
    Ref,        // object reference (ptr)
    ByRef,      // managed pointer (ptr); Type is the pointee
    Pointer,    // unmanaged pointer (ptr); Type is the pointee (or null)
    Value,      // a value type instance (T.Value of its type)
    MethodPtr,  // ldftn/ldvirtftn result, consumed by a delegate constructor
    Token,      // ldtoken result, consumed by GetTypeFromHandle / InitializeArray / CreateSpan
}

/// <summary>Rare compile-time metadata carried by an <see cref="IlEntry"/>, kept out-of-line so plain stack entries allocate nothing.</summary>
internal sealed record IlEntryExtras
{
    public ISymbol? Symbol { get; init; }         // MethodPtr: the method; Token: the type/field
    /// <summary>Canonical generic type carried solely for typeof(C&lt;T&gt;).TypeHandle -> RuntimeHelpers.RunClassConstructor in shared IL.</summary>
    public INamedTypeSymbol? CanonClassInitType { get; init; }
    public ITypeSymbol? ConstrainedTo { get; init; } // constrained. T + ldftn when not resolved directly
    public IlEntry? Target { get; init; }         // ldvirtftn: the receiver
    /// <summary>The local a System.Type value was loaded from: the `typeof`s stored into it count for reflection (FunctionCodeGen.TypeofLocals.cs).</summary>
    public int? FromLocal { get; init; }
    /// <summary>The class a Ref entry's object is exactly: a `newobj` result, or a local only ever stored one (FunctionCodeGen.ExactTypes.cs).</summary>
    public ITypeSymbol? ExactClass { get; init; }
    /// <summary>The length of an array this entry holds since `newarr` with a constant length (and `dup`s of it).</summary>
    public int? FreshLength { get; init; }
    /// <summary>
    /// A 64-bit `mul` by a constant (Index × Factor), kept through width-preserving conversions: C#
    /// compilers scale pointer offsets this way, and `p + i * sizeof(T)` becomes a typed GEP.
    /// </summary>
    public (IlEntry Index, long Factor)? Scaled { get; init; }
    /// <summary>A `box` of a value type: the value before boxing (Enum.HasFlag on two boxed enums).</summary>
    public IlEntry? Unboxed { get; init; }
    /// <summary>csc's `dynamic` call site (or its Target delegate), which csharpc binds at compile time (FunctionCodeGen.IlDynamic.cs).</summary>
    public IlDynamicMarker? Dynamic { get; init; }
    public ModuleCodeGen.TypeValueExpr[]? TypeSources { get; init; }
    public ModuleCodeGen.MethodValueExpr[]? MethodSources { get; init; }
    public int? ArraySlotId { get; init; }
    public int? MethodFromLocal { get; init; }
    /// <summary>Elements stored into a freshly allocated fixed-length <c>Type[]</c> (MakeGenericType/MakeGenericMethod dataflow).</summary>
    public IlTypeArray? TypeArray { get; init; }
    /// <summary>MethodInfo candidates resolved from <c>Type.GetMethod</c> on known receiver types.</summary>
    public IReadOnlyList<IMethodSymbol>? MethodCandidates { get; init; }
    /// <summary>Merged typeof candidates flowing across IL control-flow joins (<c>cond ? typeof(A) : typeof(B)</c>).</summary>
    public IReadOnlyList<ITypeSymbol>? CandidateTypes { get; init; }
    /// <summary>The field a keyed collection of System.Type values was loaded from (ModuleCodeGen.KeyedTypeFlow.cs).</summary>
    public IFieldSymbol? TypeCollectionField { get; init; }
    /// <summary>Original unsigned integer entry behind <c>conv.r.un</c>, so a following <c>conv.r4</c> performs a single rounding.</summary>
    public IlEntry? UnsignedSource { get; init; }
}

/// <summary>One evaluation-stack entry. Types are the generic definition's (substituted with S()).</summary>
internal record struct IlEntry(IlKind Kind, LLVMValueRef Value, ITypeSymbol? Type)
{
    private const byte FlagIsThis = 1;
    private const byte FlagIsDefaultComparer = 2;
    private const byte FlagNonNull = 4;

    private byte _flags;
    private IlEntryExtras? _extras;

    /// <summary>
    /// The value of an `ldc.*`/`ldstr` entry (int, long, float, double or string): kept inline on the struct
    /// so integer/string constants never allocate <see cref="IlEntryExtras"/>.
    /// </summary>
    public object? Constant { get; init; }

    public bool IsThis
    {
        readonly get => (_flags & FlagIsThis) != 0;
        init => _flags = value ? (byte)(_flags | FlagIsThis) : (byte)(_flags & ~FlagIsThis);
    }
    /// <summary>The result of EqualityComparer&lt;T&gt;.Default / Comparer&lt;T&gt;.Default: a call on it lowers inline (FunctionCodeGen.DefaultComparers.cs).</summary>
    public bool IsDefaultComparer
    {
        readonly get => (_flags & FlagIsDefaultComparer) != 0;
        init => _flags = value ? (byte)(_flags | FlagIsDefaultComparer) : (byte)(_flags & ~FlagIsDefaultComparer);
    }
    public bool NonNull
    {
        readonly get => (_flags & FlagNonNull) != 0;
        init => _flags = value ? (byte)(_flags | FlagNonNull) : (byte)(_flags & ~FlagNonNull);
    }

    public ISymbol? Symbol
    {
        readonly get => _extras?.Symbol;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { Symbol = value } : _extras with { Symbol = value }; }
    }
    public INamedTypeSymbol? CanonClassInitType
    {
        readonly get => _extras?.CanonClassInitType;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { CanonClassInitType = value } : _extras with { CanonClassInitType = value }; }
    }
    public ITypeSymbol? ConstrainedTo
    {
        readonly get => _extras?.ConstrainedTo;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { ConstrainedTo = value } : _extras with { ConstrainedTo = value }; }
    }
    public IlEntry? Target
    {
        readonly get => _extras?.Target;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { Target = value } : _extras with { Target = value }; }
    }
    public int? FromLocal
    {
        readonly get => _extras?.FromLocal;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { FromLocal = value } : _extras with { FromLocal = value }; }
    }
    public ITypeSymbol? ExactClass
    {
        readonly get => _extras?.ExactClass;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { ExactClass = value } : _extras with { ExactClass = value }; }
    }
    public int? FreshLength
    {
        readonly get => _extras?.FreshLength;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { FreshLength = value } : _extras with { FreshLength = value }; }
    }
    public (IlEntry Index, long Factor)? Scaled
    {
        readonly get => _extras?.Scaled;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { Scaled = value } : _extras with { Scaled = value }; }
    }
    public IlEntry? Unboxed
    {
        readonly get => _extras?.Unboxed;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { Unboxed = value } : _extras with { Unboxed = value }; }
    }
    public IlDynamicMarker? Dynamic
    {
        readonly get => _extras?.Dynamic;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { Dynamic = value } : _extras with { Dynamic = value }; }
    }
    public ModuleCodeGen.TypeValueExpr[]? TypeSources
    {
        readonly get => _extras?.TypeSources;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { TypeSources = value } : _extras with { TypeSources = value }; }
    }
    public ModuleCodeGen.MethodValueExpr[]? MethodSources
    {
        readonly get => _extras?.MethodSources;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { MethodSources = value } : _extras with { MethodSources = value }; }
    }
    public int? ArraySlotId
    {
        readonly get => _extras?.ArraySlotId;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { ArraySlotId = value } : _extras with { ArraySlotId = value }; }
    }
    public int? MethodFromLocal
    {
        readonly get => _extras?.MethodFromLocal;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { MethodFromLocal = value } : _extras with { MethodFromLocal = value }; }
    }
    public IlTypeArray? TypeArray
    {
        readonly get => _extras?.TypeArray;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { TypeArray = value } : _extras with { TypeArray = value }; }
    }
    public IReadOnlyList<IMethodSymbol>? MethodCandidates
    {
        readonly get => _extras?.MethodCandidates;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { MethodCandidates = value } : _extras with { MethodCandidates = value }; }
    }
    public IReadOnlyList<ITypeSymbol>? CandidateTypes
    {
        readonly get => _extras?.CandidateTypes;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { CandidateTypes = value } : _extras with { CandidateTypes = value }; }
    }
    public IFieldSymbol? TypeCollectionField
    {
        readonly get => _extras?.TypeCollectionField;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { TypeCollectionField = value } : _extras with { TypeCollectionField = value }; }
    }
    public IlEntry? UnsignedSource
    {
        readonly get => _extras?.UnsignedSource;
        init { if (value is not null || _extras is not null) _extras = _extras is null ? new() { UnsignedSource = value } : _extras with { UnsignedSource = value }; }
    }
}

/// <summary>
/// The IL front-end's method lowering (docs/adr/0010-il-frontend.md): basic blocks from branch targets
/// and exception-region boundaries, an evaluation stack simulated at compile time, and stack values
/// that cross block boundaries spilled into per-block allocas (mem2reg turns them into phis).
/// Exception regions reuse the source path's model (ADR 0005): a landing pad per protected range,
/// a dispatch chain over its handlers, finally blocks entered through continuation selectors.
/// </summary>
public sealed partial class FunctionCodeGen
{
    private static readonly string[] s_locNames = [.. Enumerable.Range(0, 64).Select(i => $"loc{i}")];
    private static readonly List<(IlKind Kind, ITypeSymbol? Type, LLVMTypeRef LlvmType, LLVMValueRef Slot)> s_emptyEntry = [];

    private IlState? _il;

    internal sealed class IlBlock(int start, int end, int first, int last)
    {
        public int Start { get; } = start;
        public int End { get; } = end;
        public int First { get; } = first;   // instruction indices
        public int Last { get; } = last;
        public LLVMBasicBlockRef Llvm { get; set; }
        public List<(IlKind Kind, ITypeSymbol? Type, LLVMTypeRef LlvmType, LLVMValueRef Slot)>? Entry { get; set; }
        /// <summary>Prior stores into each entry slot before this block is emitted, so widening a slot rewrites earlier predecessors.</summary>
        public List<List<(LLVMValueRef Store, IlEntry Value)>>? EntryStores { get; set; }
        /// <summary>Entry values that carry compile-time facts across the branch (dynamic call sites, `typeof` operands of them).</summary>
        public IlEntry?[]? Carried { get; set; }
        public List<ModuleCodeGen.TypeValueExpr>?[]? EntryTypeSources { get; set; }
        public List<ModuleCodeGen.MethodValueExpr>?[]? EntryMethodSources { get; set; }
        public int?[]? EntryArraySlotIds { get; set; }
        public bool Emitted { get; set; }
        /// <summary>True when reachable from any backward branch: stack constants are not carried into this block.</summary>
        public bool NoConstantCarry { get; set; }
        public IlTry? Try { get; set; }
        public IlClause? Handler { get; set; }
    }

    internal sealed class IlTry(int start, int end)
    {
        public int Start { get; } = start;
        public int End { get; } = end;
        public List<IlClause> Clauses { get; } = [];
        public IlTry? Outer { get; set; }
        public LLVMBasicBlockRef Pad { get; set; }
        public LLVMBasicBlockRef Dispatch { get; set; }
        public LLVMValueRef Slot { get; set; }
        public bool Contains(int offset) => offset >= Start && offset < End;
    }

    internal sealed class IlClause(ExceptionRegion region, IlTry owner)
    {
        public ExceptionRegion Region { get; } = region;
        public IlTry Try { get; } = owner;
        public ExceptionRegionKind Kind => Region.Kind;
        public ITypeSymbol? CatchType { get; set; }
        public int HandlerStart => Region.HandlerOffset;
        public int HandlerEnd => Region.HandlerOffset + Region.HandlerLength;
        public LLVMValueRef Slot { get; set; }
        public LLVMValueRef Selector { get; set; }
        public List<LLVMBasicBlockRef> Continuations { get; } = [];
        public bool InFilter(int offset) => Kind == ExceptionRegionKind.Filter && offset >= Region.FilterOffset && offset < HandlerStart;
        public bool InHandler(int offset) => offset >= HandlerStart && offset < HandlerEnd
            || (Kind == ExceptionRegionKind.Filter && offset >= Region.FilterOffset && offset < HandlerStart);
    }

    internal sealed class IlState
    {
        public IlMethodBody Body { get; private set; } = null!;
        public SyntaxNode Syntax { get; private set; } = null!;
        public SyntaxNode BaseSyntax { get; private set; } = null!;
        public List<IlBlock> Blocks { get; } = [];
        public Dictionary<int, IlBlock> BlockAt { get; } = [];
        public List<IlTry>? Trys { get; set; }
        public Dictionary<int, List<IlTry>>? TrysByStart { get; set; }
        /// <summary>The block being lowered (stack traces: which finally an exception would leave).</summary>
        public IlBlock? CurrentBlock { get; set; }
        public List<IlClause>? Clauses { get; set; }
        public LLVMValueRef[] Locals { get; set; } = [];
        /// <summary>Blocks whose terminal conditional branch was folded by <see cref="IlReachableBlocks"/> (block start → only taken target).</summary>
        public Dictionary<int, int>? FoldedBranches { get; set; }
        /// <summary>Why a local has no slot: its type can't be laid out (reported only if an instruction uses it).</summary>
        public CompileError?[] LocalErrors { get; set; } = [];
        public List<(LLVMBasicBlockRef Block, IlClause Clause)>? FinallyEnds { get; set; }
        public Stack<IlEntry> EvalStack { get; } = new(8);
        public List<IlEntry> TransferValues { get; } = new(8);
        public IlInstruction Current { get; set; }
        // Prefixes apply to the next instruction.
        public ITypeSymbol? Constrained { get; set; }
        public bool Volatile { get; set; }
        public byte? Unaligned { get; set; }
        public bool Readonly { get; set; } // `readonly. ldelema`: no array covariance check
        public bool Tail { get; set; }
        public bool WarnedTail { get; set; }

        public void Reset(IlMethodBody body, SyntaxNode syntax, SyntaxNode baseSyntax)
        {
            Body = body;
            Syntax = syntax;
            BaseSyntax = baseSyntax;
            Blocks.Clear();
            BlockAt.Clear();
            Trys?.Clear();
            TrysByStart?.Clear();
            CurrentBlock = null;
            Clauses?.Clear();
            Locals = [];
            FoldedBranches?.Clear();
            LocalErrors = [];
            FinallyEnds?.Clear();
            EvalStack.Clear();
            TransferValues.Clear();
            Current = default;
            Constrained = null;
            Volatile = false;
            Unaligned = null;
            Readonly = false;
            Tail = false;
            WarnedTail = false;
        }

        public void Clear()
        {
            Body = null!;
            Syntax = null!;
            BaseSyntax = null!;
            Blocks.Clear();
            BlockAt.Clear();
            Trys?.Clear();
            TrysByStart?.Clear();
            CurrentBlock = null;
            Clauses?.Clear();
            Locals = [];
            FoldedBranches?.Clear();
            LocalErrors = [];
            FinallyEnds?.Clear();
            EvalStack.Clear();
            TransferValues.Clear();
            Current = default;
            Constrained = null;
        }
    }

    private IlMethodBody IlBody => _il!.Body;
    private IlAssembly IlAssembly => _il!.Body.Assembly;

    /// <summary>Lowers a method from its IL body (the IL front-end's counterpart of <see cref="Emit"/>).</summary>
    public void EmitIl(IlMethodBody body)
    {
        var (syntax, baseSyntax) = _m.IlSyntax(body.Assembly);
        var il = _il = _m.RentIlState(body, syntax, baseSyntax);
        try
        {
            try
            {
                BuildIlBlocks(il);
                BuildIlRegions(il);
            }
            catch (IlException e) { throw IlError(e.Message); }

        // Locals: zero-initialized (also without `localsinit`: the conservative GC scans them).
        if (body.Locals.Length > 0)
        {
            il.Locals = new LLVMValueRef[body.Locals.Length];
            il.LocalErrors = new CompileError?[body.Locals.Length];
        }
        for (var i = 0; i < body.Locals.Length; i++)
        {
            var local = body.Locals[i];
            // A local of a type csharpc can't lay out (Vector<T> in a SIMD path a folded feature switch
            // skips) is an error only where an instruction uses it.
            LLVMTypeRef storage;
            try { storage = local.IsByRef ? L.Ptr : T.Storage(S(local.Type)); }
            catch (CompileError e)
            {
                il.LocalErrors[i] = e;
                continue;
            }
            il.Locals[i] = _allocas.Alloca(storage, L.DiscardValueNames ? "" : (uint)i < (uint)s_locNames.Length ? s_locNames[i] : $"loc{i}");
            _allocas.Store(LlvmContext.Null(storage), il.Locals[i]);
            // -g: the PDB's names for the locals.
            if (_dbg?.Il is { } lines && !local.IsByRef && lines.LocalNames.TryGetValue(i, out var localName))
                _dbg.Owner.DeclareVariable(_dbg, il.Locals[i], localName, S(local.Type), null, 0, _entry);
        }

        if (IsRuntimeAsync(body.Assembly, body.Method)) BeginCoroutine(CoroutineKind.Async);
        foreach (var block in il.Blocks) block.Llvm = NewBlock(L.DiscardValueNames ? "" : $"IL_{block.Start:X4}");
        il.Blocks[0].Entry = s_emptyEntry;
        _b.Br(il.Blocks[0].Llvm);
        if (il.Blocks.Count == 1 && body.Instructions[^1].Targets is null && il.Trys is not { Count: > 0 })
        {
            EmitIlBlock(il.Blocks[0]);
        }
        else
        {
            var reachable = IlReachableBlocks(il);
            // Landing pads and dispatch chains for reachable try regions up front: a filter's "rejected" edge
            // and the handlers' entry values must exist whatever the order of the regions in the body.
            if (il.Trys is { } ilTrys)
                foreach (var t in ilTrys)
                    if (reachable.Any(o => o >= t.Start && o < t.End))
                        IlLandingPad(t);
            foreach (var block in il.Blocks)
            {
                // A filter's code is a function of its own (FunctionCodeGen.Filters.cs).
                if (reachable.Contains(block.Start) && !IlInFilter(block)) EmitIlBlock(block);
                else
                {
                    // Only behind a folded feature switch (or dead code): nothing it calls is compiled.
                    block.Emitted = true;
                    _b.PositionAtEnd(block.Llvm);
                    _b.Unreachable();
                }
            }
        }

        // End of each finally: resume wherever the code that entered it continues.
        (_b.UnwindDest, _b.UnwindHook) = (default, null);
        if (il.FinallyEnds is { } finallyEnds)
        foreach (var (end, clause) in finallyEnds)
        {
            _b.PositionAtEnd(end);
            switch (clause.Continuations.Count)
            {
                case 0: _b.Unreachable(); break;
                case 1: _b.Br(clause.Continuations[0]); break;
                default:
                    var selector = _b.Load(L.I32, clause.Selector, "finally.next");
                    _b.Switch(selector, clause.Continuations[0], [.. clause.Continuations.Skip(1).Select((c, i) => (L.ConstInt(L.I32, i + 1), c))]);
                    break;
            }
        }
        IlFinishEhTrys(body);
        Finish();
        }
        finally
        {
            _il = null;
            _m.ReturnIlState(il);
        }
    }

    // ======================================================================================
    // Blocks and regions
    // ======================================================================================

    private static void BuildIlBlocks(IlState il)
    {
        var instructions = il.Body.Instructions;
        if (instructions.IsEmpty) throw new IlException("empty method body");
        var end = instructions[^1].Next;
        // Fast path for single-block methods (no branches, no exception regions, no mid-body block terminators).
        if (il.Body.Regions.IsEmpty)
        {
            var singleBlock = true;
            var lastIdx = instructions.Length - 1;
            for (var i = 0; i < instructions.Length; i++)
            {
                var ins = instructions[i];
                if (ins.Targets is not null || (i < lastIdx && IlDecoder.EndsBlock(ins.OpCode)))
                {
                    singleBlock = false;
                    break;
                }
            }
            if (singleBlock)
            {
                var only = new IlBlock(0, end, 0, lastIdx);
                il.Blocks.Add(only);
                il.BlockAt[0] = only;
                return;
            }
        }
        static bool HasInstructionAt(System.Collections.Immutable.ImmutableArray<IlInstruction> ins, int offset)
        {
            int lo = 0, hi = ins.Length - 1;
            while (lo <= hi)
            {
                var mid = lo + ((hi - lo) >> 1);
                var off = ins[mid].Offset;
                if (off == offset) return true;
                if (off < offset) lo = mid + 1;
                else hi = mid - 1;
            }
            return false;
        }
        var leaders = new List<int> { 0 };
        void Leader(int offset)
        {
            if (offset == end) return;
            if (!HasInstructionAt(instructions, offset)) throw new IlException($"branch or region boundary IL_{offset:X4} is not an instruction start");
            leaders.Add(offset);
        }
        for (var i = 0; i < instructions.Length; i++)
        {
            var instruction = instructions[i];
            if (instruction.Targets is { } targets)
            {
                foreach (var t in targets) Leader(t);
                Leader(instruction.Next);
            }
            else if (IlDecoder.EndsBlock(instruction.OpCode)) Leader(instruction.Next);
        }
        foreach (var r in il.Body.Regions)
        {
            Leader(r.TryOffset); Leader(r.TryOffset + r.TryLength);
            Leader(r.HandlerOffset); Leader(r.HandlerOffset + r.HandlerLength);
            if (r.Kind == ExceptionRegionKind.Filter) Leader(r.FilterOffset);
        }
        leaders.Sort();
        var uniqueCount = 1;
        for (var i = 1; i < leaders.Count; i++)
            if (leaders[i] != leaders[uniqueCount - 1]) leaders[uniqueCount++] = leaders[i];
        var index = 0;
        for (var b = 0; b < uniqueCount; b++)
        {
            var blockEnd = b + 1 < uniqueCount ? leaders[b + 1] : end;
            var first = index;
            while (index < instructions.Length && instructions[index].Offset < blockEnd) index++;
            var block = new IlBlock(leaders[b], blockEnd, first, index - 1);
            il.Blocks.Add(block);
            il.BlockAt[block.Start] = block;
        }
    }

    private void BuildIlRegions(IlState il)
    {
        if (il.Body.Regions.IsEmpty) return;
        var trys = il.Trys = [];
        var trysByStart = il.TrysByStart = [];
        var clauses = il.Clauses = [];
        var tryByRange = new Dictionary<(int Start, int End), IlTry>();
        foreach (var region in il.Body.Regions)
        {
            var end = region.TryOffset + region.TryLength;
            var key = (region.TryOffset, end);
            if (!tryByRange.TryGetValue(key, out var owner))
            {
                owner = new IlTry(region.TryOffset, end);
                tryByRange[key] = owner;
                trys.Add(owner);
                if (!trysByStart.TryGetValue(owner.Start, out var bucket))
                    trysByStart[owner.Start] = bucket = [];
                bucket.Add(owner);
            }
            var clause = new IlClause(region, owner);
            if (region.Kind == ExceptionRegionKind.Catch)
                clause.CatchType = IlAssembly.ResolveType(region.CatchType, IlBody.Context).Type;
            owner.Clauses.Add(clause);
            clauses.Add(clause);
        }
        // Sort outermost-first per start offset so EmitIlBlock pushes EH frames in outer-to-inner order.
        il.Trys.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        foreach (var bucket in il.TrysByStart.Values)
            if (bucket.Count > 1)
                bucket.Sort(static (a, b) => b.End.CompareTo(a.End));
        var tryStack = new Stack<IlTry>();
        var trysNested = true;
        foreach (var t in il.Trys)
        {
            while (tryStack.Count > 0 && tryStack.Peek().End <= t.Start) tryStack.Pop();
            if (tryStack.Count > 0)
            {
                if (tryStack.Peek().End >= t.End) t.Outer = tryStack.Peek();
                else trysNested = false;
            }
            tryStack.Push(t);
        }
        if (!trysNested)
        {
            foreach (var t in il.Trys)
                t.Outer = il.Trys.Where(o => o != t && o.Start <= t.Start && o.End >= t.End && (o.End - o.Start) > (t.End - t.Start))
                    .MinBy(o => o.End - o.Start);
        }
        // A filter is lowered into a function of its own, without exception regions of its own.
        List<(int Start, int End)>? filterRanges = null;
        foreach (var c in il.Clauses)
            if (c.Kind == ExceptionRegionKind.Filter)
                (filterRanges ??= []).Add((c.Region.FilterOffset, c.HandlerStart));
        if (filterRanges is not null)
        {
            foreach (var t in il.Trys)
                foreach (var (fStart, fEnd) in filterRanges)
                    if (t.Start >= fStart && t.Start < fEnd)
                        throw new IlException($"try block at IL_{t.Start:X4} inside an exception filter");
        }
        // Sweep sorted try intervals across sorted blocks (falling back to MinBy only if intervals overlap).
        tryStack.Clear();
        var ti = 0;
        foreach (var block in il.Blocks)
        {
            if (trysNested)
            {
                while (ti < il.Trys.Count && il.Trys[ti].Start <= block.Start)
                {
                    var next = il.Trys[ti++];
                    while (tryStack.Count > 0 && tryStack.Peek().End <= next.Start) tryStack.Pop();
                    tryStack.Push(next);
                }
                while (tryStack.Count > 0 && tryStack.Peek().End <= block.Start) tryStack.Pop();
                block.Try = tryStack.Count > 0 ? tryStack.Peek() : null;
            }
            else
            {
                block.Try = il.Trys.Where(t => t.Contains(block.Start)).MinBy(t => t.End - t.Start);
            }
        }
        // Same interval sweep for handlers (including filter bodies as separate intervals).
        var handlerSpans = new List<(int Start, int End, IlClause Clause)>(il.Clauses.Count + (filterRanges?.Count ?? 0));
        foreach (var c in il.Clauses)
        {
            handlerSpans.Add((c.HandlerStart, c.HandlerEnd, c));
            if (c.Kind == ExceptionRegionKind.Filter)
                handlerSpans.Add((c.Region.FilterOffset, c.HandlerStart, c));
        }
        handlerSpans.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        var handlerStack = new Stack<(int Start, int End, IlClause Clause)>();
        var handlersNested = true;
        foreach (var h in handlerSpans)
        {
            while (handlerStack.Count > 0 && handlerStack.Peek().End <= h.Start) handlerStack.Pop();
            if (handlerStack.Count > 0 && handlerStack.Peek().End < h.End) { handlersNested = false; break; }
            handlerStack.Push(h);
        }
        handlerStack.Clear();
        var hi = 0;
        foreach (var block in il.Blocks)
        {
            if (handlersNested)
            {
                while (hi < handlerSpans.Count && handlerSpans[hi].Start <= block.Start)
                {
                    var next = handlerSpans[hi++];
                    while (handlerStack.Count > 0 && handlerStack.Peek().End <= next.Start) handlerStack.Pop();
                    handlerStack.Push(next);
                }
                while (handlerStack.Count > 0 && handlerStack.Peek().End <= block.Start) handlerStack.Pop();
                block.Handler = handlerStack.Count > 0 ? handlerStack.Peek().Clause : null;
            }
            else
            {
                // The innermost handler (or filter) whose code contains the block: nested ranges are shorter.
                block.Handler = il.Clauses.Where(c => c.InHandler(block.Start))
                    .MinBy(c => block.Start >= c.HandlerStart ? c.HandlerEnd - c.HandlerStart : c.HandlerStart - c.Region.FilterOffset);
            }
        }
        // Handler entries receive the exception object on the stack.
        foreach (var clause in il.Clauses)
        {
            var exceptionType = clause.CatchType ?? _m.Compilation.GetSpecialType(SpecialType.System_Object);
            if (clause.Kind is ExceptionRegionKind.Catch or ExceptionRegionKind.Filter)
                il.BlockAt[clause.HandlerStart].Entry = [(IlKind.Ref, exceptionType, L.Ptr, _allocas.Alloca(L.Ptr, "handler.exn"))];
            if (clause.Kind == ExceptionRegionKind.Filter)
                il.BlockAt[clause.Region.FilterOffset].Entry = [(IlKind.Ref, exceptionType, L.Ptr, _allocas.Alloca(L.Ptr, "filter.exn"))];
            if (clause.Kind is ExceptionRegionKind.Finally or ExceptionRegionKind.Fault)
            {
                il.BlockAt[clause.HandlerStart].Entry = [];
                clause.Selector = _allocas.Alloca(L.I32, "finally.sel");
            }
            clause.Slot = _allocas.Alloca(L.Ptr, "exn");
        }
        foreach (var t in il.Trys) t.Slot = _allocas.Alloca(L.Ptr, "try.exn");
    }

    // ======================================================================================
    // Block lowering and the stack across blocks
    // ======================================================================================

    /// <summary>The opcode after the instruction being lowered (null at the end of the body).</summary>
    private ILOpCode? IlNextOpCode()
    {
        var instructions = IlBody.Instructions;
        var index = _ilIndex + 1;
        return index < instructions.Length ? instructions[index].OpCode : null;
    }

    private int _ilIndex;

    private void EmitIlBlock(IlBlock block)
    {
        var il = _il!;
        block.Emitted = true;
        il.CurrentBlock = block;
        _b.PositionAtEnd(block.Llvm);
        // Inside a filter (a function of its own), an exception means "this handler doesn't match" (ECMA-335 II.19).
        _b.UnwindDest = _filterTry is not null ? FilterCatchAllPad()
            : block.Try is { } protectedBy ? IlLandingPad(protectedBy)
            : _coro is not null ? CoroutinePad() : default; // runtime-async: an escaping exception faults the task
        _b.MayThrow = _m.MayThrowDelegate;
        EnableTraceHook();
        // Entering a try whose record the first pass reads (outermost first; csrt_eh_enter ignores a
        // record that is linked in already: a branch back to the try's first instruction).
        if (il.TrysByStart is not null && il.TrysByStart.TryGetValue(block.Start, out var startingTrys))
            foreach (var t in startingTrys)
            {
                if (!IlNeedsEhFrame(t)) continue;
                var entered = NewBlock("eh.entered");
                _b.Br(EhPushTo(IlEhTryOf(t), entered));
                _b.PositionAtEnd(entered);
            }
        // ECMA-335 III.1.7.5: a block reached by neither fall-through nor an earlier branch starts empty.
        block.Entry ??= s_emptyEntry;
        var stack = il.EvalStack;
        stack.Clear();
        for (var e = 0; e < block.Entry.Count; e++)
        {
            var (kind, type, llvmType, slot) = block.Entry[e];
            var loaded = block.Carried?[e] is { } carried ? IlCarriedEntry(carried, _b.Load(llvmType, slot)) : new IlEntry(kind, _b.Load(llvmType, slot), type);
            if (block.EntryTypeSources?[e] is { Count: > 0 } ts) loaded = loaded with { TypeSources = [.. ts] };
            if (block.EntryMethodSources?[e] is { Count: > 0 } ms) loaded = loaded with { MethodSources = [.. ms] };
            if (block.EntryArraySlotIds?[e] is { } arrId) loaded = loaded with { ArraySlotId = arrId };
            stack.Push(loaded);
        }

        var terminated = false;
        for (var i = block.First; i <= block.Last; i++)
        {
            var instruction = IlBody.Instructions[i];
            il.Current = instruction;
            _ilIndex = i;
            if (_dbg?.Il is not null) _dbg.SetIlLocation(_b, instruction.Offset);
            try { terminated = EmitIlInstruction(instruction, stack, block); }
            catch (IlException e) { throw IlError(e.Message); }
            catch (CompileError e) when (!e.Message.Contains(" [in '", StringComparison.Ordinal)) { throw IlError(e.Message, e.Id, e.Location, e.IsTypeLoad); }
        }
        if (!terminated)
        {
            if (!il.BlockAt.TryGetValue(block.End, out var next)) throw IlError("control falls off the end of the method body");
            IlTransfer(next, stack);
            _b.Br(next.Llvm);
        }
    }

    /// <summary>A diagnostic naming the method, IL offset and opcode (never a silent guess).</summary>
    private CompileError IlError(string message, string id = "CSLLVM0001", Location? location = null, bool isTypeLoad = false)
    {
        var il = _il!;
        var prefix = id == "CSLLVM0001" && !message.StartsWith("not supported by csharpc yet", StringComparison.Ordinal) ? "not supported by csharpc yet: " : "";
        return new CompileError(id, $"{prefix}{message} [in '{IlBody.Method.OriginalDefinition}' ({IlAssembly.Name}.dll) {IlDescribe(il.Current)}]",
            location ?? il.Syntax.GetLocation())
        {
            IsTypeLoad = isTypeLoad,
        };
    }

    /// <summary>The instruction with its token operand resolved to a name, for diagnostics.</summary>
    private string IlDescribe(IlInstruction instruction)
    {
        if (instruction.Token == 0 || instruction.OpCode == ILOpCode.Ldstr) return instruction.ToString();
        try
        {
            var kind = System.Reflection.Metadata.Ecma335.MetadataTokens.EntityHandle(instruction.Token).Kind;
            ISymbol symbol = kind is HandleKind.TypeDefinition or HandleKind.TypeReference or HandleKind.TypeSpecification
                ? IlAssembly.ResolveType(instruction.Token, IlBody.Context)
                : IlAssembly.ResolveMember(instruction.Token, IlBody.Context);
            return $"IL_{instruction.Offset:X4}: {IlInstruction.Name(instruction.OpCode)} {symbol.ToDisplayString()}";
        }
        catch (Exception e) when (e is IlException or BadImageFormatException or InvalidOperationException) { return instruction.ToString(); }
    }

    /// <summary>
    /// A block reached with object references of different static types in one stack slot (csc's
    /// `list ?? (IEnumerable&lt;T&gt;)[]`: a List&lt;T&gt; on one path, Array.Empty&lt;T&gt;()'s T[] on the
    /// other) types that slot as what both are (ECMA-335 III.1.8.1.3's merge), not as the first path's:
    /// an interface call on it may then reach an array, whose interface maps must include it.
    /// </summary>
    private void IlMergeEntryTypes(IlBlock target, List<IlEntry> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var (kind, type, llvmType, slot) = target.Entry![i];
            var other = values[i].Type;
            if (kind != IlKind.Ref || values[i].Kind != IlKind.Ref || other is null)
                continue;
            if (type is null)
            {
                target.Entry[i] = (kind, other, llvmType, slot);
                continue;
            }
            if (SymbolEqualityComparer.Default.Equals(type, other) || !type.IsReferenceType || !other.IsReferenceType)
                continue;
            ITypeSymbol merged = _m.Compilation.ClassifyCommonConversion(other, type) is { IsImplicit: true, IsReference: true } or { IsIdentity: true } ? type
                : _m.Compilation.ClassifyCommonConversion(type, other) is { IsImplicit: true, IsReference: true } ? other
                : _m.Compilation.GetSpecialType(SpecialType.System_Object);
            // The array reaches the slot as the interface (an implicit conversion, as for a store).
            if (merged is INamedTypeSymbol { TypeKind: TypeKind.Interface } itf && (S(type) is IArrayTypeSymbol { Rank: 1 } || S(other) is IArrayTypeSymbol { Rank: 1 }))
                _m.RequestArrayInterface(S(itf) as INamedTypeSymbol ?? itf);
            target.Entry[i] = (kind, merged, llvmType, slot);
        }
    }

    /// <summary>
    /// Widens a merge slot before <paramref name="target"/> is emitted when a later predecessor brings a wider
    /// CLI stack type (f32 + f64 -> f64; int32 + native int -> native int; int32/native int + pointer -> ptr).
    /// Earlier predecessor stores are rewritten into the wider alloca so no value is silently narrowed or truncated.
    /// </summary>
    private void IlWidenEntrySlots(IlBlock target, List<IlEntry> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            var (kind, type, llvmType, slot) = target.Entry![i];
            var v = values[i];
            var valueType = Native.LLVMTypeOf(v.Value);
            (IlKind Kind, ITypeSymbol? Type, LLVMTypeRef LlvmType)? widened = null;
            if (kind == IlKind.Float && v.Kind == IlKind.Float && llvmType.Kind == LLVMTypeKind.Float && valueType.Kind == LLVMTypeKind.Double)
                widened = (IlKind.Float, Special(SpecialType.System_Double), L.F64);
            else if (kind == IlKind.Int32 && v.Kind == IlKind.NativeInt)
                widened = (IlKind.NativeInt, Special(SpecialType.System_IntPtr), T.NativeInt);
            else if (kind is IlKind.Int32 or IlKind.NativeInt && v.Kind is IlKind.Pointer or IlKind.ByRef)
                widened = (v.Kind, v.Type, L.Ptr);
            if (widened is not { } w) continue;
            if (w.LlvmType.Handle == llvmType.Handle)
            {
                target.Entry[i] = (w.Kind, w.Type, llvmType, slot);
                continue;
            }
            var newSlot = _allocas.Alloca(w.LlvmType, "stack");
            var savedBlock = _b.InsertBlock;
            var stores = target.EntryStores?[i];
            if (stores is not null)
            {
                for (var s = 0; s < stores.Count; s++)
                {
                    var (oldStore, oldEntry) = stores[s];
                    _b.PositionBefore(oldStore);
                    var converted = IlConvertForSlot(oldEntry.Value, w.Kind, w.LlvmType, target.Start, oldEntry.Kind);
                    var newStore = _b.Store(converted, newSlot);
                    Native.LLVMInstructionEraseFromParent(oldStore);
                    stores[s] = (newStore, oldEntry);
                }
            }
            Native.LLVMInstructionEraseFromParent(slot);
            _b.PositionAtEnd(savedBlock);
            target.Entry[i] = (w.Kind, w.Type, w.LlvmType, newSlot);
        }
    }

    private LLVMValueRef IlConvertForSlot(LLVMValueRef value, IlKind slotKind, LLVMTypeRef slotLlvmType, int targetOffset, IlKind valueKind)
    {
        var valueType = Native.LLVMTypeOf(value);
        if (valueType.Handle == slotLlvmType.Handle) return value;
        if (slotKind == IlKind.Float && valueType.IsFloatingPoint && slotLlvmType.Kind == LLVMTypeKind.Double)
            return _b.Cast(LLVMOpcode.FPExt, value, slotLlvmType);
        if (slotLlvmType.IsInteger && valueType.IsInteger && slotLlvmType.IntWidth > valueType.IntWidth)
            return _b.Cast(LLVMOpcode.SExt, value, slotLlvmType);
        if (slotLlvmType.IsPointer && valueType.IsInteger)
        {
            if (valueType.IntWidth < T.NativeInt.IntWidth) value = _b.Cast(LLVMOpcode.ZExt, value, T.NativeInt);
            return _b.Cast(LLVMOpcode.IntToPtr, value, slotLlvmType);
        }
        if (slotLlvmType.IsInteger && valueType.IsPointer && slotLlvmType.IntWidth >= T.NativeInt.IntWidth)
            return _b.Cast(LLVMOpcode.PtrToInt, value, slotLlvmType);
        throw new IlException($"inconsistent stack at IL_{targetOffset:X4}: {valueKind} vs {slotKind}");
    }

    /// <summary>Hands the current stack to a successor block: its entry slots receive the values.</summary>
    private void IlTransfer(IlBlock target, Stack<IlEntry> stack)
    {
        if (stack.Count == 0)
        {
            if (target.Entry is null) target.Entry = s_emptyEntry;
            else if (target.Entry.Count != 0)
                throw new IlException($"stack depth 0 at a branch to IL_{target.Start:X4}, which expects {target.Entry.Count}");
            return;
        }
        // A plain `ldftn` (`&M`) crossing a branch becomes its code pointer: csc pushes the function pointer
        // argument first and the cached-delegate check (ldsfld; dup; brtrue) comes after it. (A pointer that
        // feeds a delegate constructor never crosses one.)
        var values = _il!.TransferValues;
        values.Clear();
        foreach (var v in stack)
            values.Add(v is { Kind: IlKind.MethodPtr, Target: null, Symbol: IMethodSymbol pointed }
                ? new IlEntry(IlKind.Pointer, FunctionPointerTo(v.ConstrainedTo is not null ? Substitution.Apply(pointed) : S(pointed), IlAt(), v.ConstrainedTo), _m.Compilation.CreatePointerTypeSymbol(_m.Compilation.GetSpecialType(SpecialType.System_Void)))
                : v);
        values.Reverse(); // bottom first
        if (target.Entry is null)
        {
            if (target.Emitted && values.Count > 0)
                throw new IlException($"backward branch to IL_{target.Start:X4} with a non-empty stack");
            var entry = new List<(IlKind Kind, ITypeSymbol? Type, LLVMTypeRef LlvmType, LLVMValueRef Slot)>(values.Count);
            var stores = new List<List<(LLVMValueRef Store, IlEntry Value)>>(values.Count);
            for (var i = 0; i < values.Count; i++)
            {
                var v = values[i];
                if (v.Kind is IlKind.MethodPtr or IlKind.Token) throw new IlException($"{v.Kind} value live across a branch");
                // A loop/backward-branch target's Float slot uses f64 upfront so a later back-edge with f64 never narrows to f32.
                var useF64 = v.Kind == IlKind.Float && target.NoConstantCarry;
                var type = useF64 ? L.F64 : Native.LLVMTypeOf(v.Value);
                var entryType = useF64 ? Special(SpecialType.System_Double) : v.Type;
                entry.Add((v.Kind, entryType, type, _allocas.Alloca(type, "stack")));
                stores.Add(new List<(LLVMValueRef, IlEntry)>(2));
            }
            target.Entry = entry;
            target.EntryStores = stores;
            target.Carried = target.NoConstantCarry ? IlCarryDynamicOnly(values) : IlCarry(values);
            RecordIlTransferFlow(target, values);
        }
        else
        {
            IlCheckCarried(target, values);
            if (!target.Emitted && target.Entry.Count == values.Count)
            {
                IlMergeEntryTypes(target, values);
                IlWidenEntrySlots(target, values);
                RecordIlTransferFlow(target, values);
            }
        }
        if (target.Entry.Count != values.Count)
            throw new IlException($"stack depth {values.Count} at a branch to IL_{target.Start:X4}, which expects {target.Entry.Count}");
        for (var i = 0; i < values.Count; i++)
        {
            var (kind, _, llvmType, slot) = target.Entry[i];
            var value = IlConvertForSlot(values[i].Value, kind, llvmType, target.Start, values[i].Kind);
            var store = _b.Store(value, slot);
            if (!target.Emitted && target.EntryStores is not null) target.EntryStores[i].Add((store, values[i]));
        }
    }

    private IlBlock IlTarget(int offset) =>
        _il!.BlockAt.TryGetValue(offset, out var block) ? block : throw new IlException($"branch target IL_{offset:X4} is not a block start");

    // ======================================================================================
    // Exception handling
    // ======================================================================================

    private LLVMBasicBlockRef IlLandingPad(IlTry t)
    {
        if (!t.Pad.IsNull) return t.Pad;
        EnsurePersonality();
        // Catch clauses of this try and every enclosing one, innermost first, so the search phase
        // finds a handler in this frame; a filter's clause is its csrt_EhClause.
        List<LLVMValueRef> clauses = [];
        for (var x = t; x is not null; x = x.Outer)
            foreach (var c in x.Clauses)
                if (c.Kind == ExceptionRegionKind.Filter || IsIlSharedCatch(c)) clauses.Add(IlEhTryOf(x).ClauseOf(c)); // the personality runs it
                else if (c.Kind == ExceptionRegionKind.Catch && IsCatchAllType(S(c.CatchType!)))
                    clauses.Add(LlvmContext.Null(L.Ptr));
                else if (c.Kind == ExceptionRegionKind.Catch)
                    clauses.Add(IlCatchTypeInfo(c.CatchType!));
        // A coroutine body catches everything at its outermost level (the exception goes into the task).
        if (_coro is not null) clauses.Add(CoroutineCatchClause);
        var (savedBlock, savedUnwind, savedHook) = (_b.InsertBlock, _b.UnwindDest, _b.UnwindHook);
        (_b.UnwindDest, _b.UnwindHook) = (default, null);
        LLVMValueRef lp;
        if (Traced)
        {
            // Calls reach this through per-site pads (FunctionCodeGen.StackTraces.cs), which record the frame.
            var target = NewSitePadTarget(clauses, cleanup: true, "il.lpad.record");
            t.Pad = target.Body;
            lp = target.Pad;
        }
        else
        {
            t.Pad = NewBlock("il.lpad");
            _b.PositionAtEnd(t.Pad);
            lp = _b.LandingPad(LandingPadType, _m.Runtime("csrt_personality", L.I32).Fn, clauses, cleanup: true);
        }
        var exception = CallRuntime("csrt_begin_catch", L.Ptr, [L.Ptr], _b.ExtractValue(lp, 0));
        _b.Store(exception, t.Slot);
        _b.Br(IlDispatch(t));
        _b.PositionAtEnd(savedBlock);
        (_b.UnwindDest, _b.UnwindHook) = (savedUnwind, savedHook);
        return t.Pad;
    }

    private LLVMValueRef IlCatchTypeInfo(ITypeSymbol type) => S(type) switch
    {
        INamedTypeSymbol { TypeKind: TypeKind.Class } named when _m.IsUserType(named) || _m.IsLibraryException(named) => _m.MarkRuntimeHandle(_m.GetLayout(named).MethodTable),
        var other => throw new IlException($"catching '{other}'"),
    };

    /// <summary>Tests the handlers of <paramref name="t"/> in order, then propagates outward.</summary>
    private LLVMBasicBlockRef IlDispatch(IlTry t)
    {
        if (!t.Dispatch.IsNull) return t.Dispatch;
        var (savedBlock, savedUnwind, savedHook) = (_b.InsertBlock, _b.UnwindDest, _b.UnwindHook);
        (_b.UnwindDest, _b.UnwindHook) = (default, null);
        t.Dispatch = NewBlock("il.dispatch");
        _b.PositionAtEnd(t.Dispatch);
        var eh = IlNeedsEhFrame(t) ? IlEhTryOf(t) : null;
        if (eh is not null) EhPop(eh); // the exception leaves the try
        foreach (var clause in t.Clauses)
        {
            var next = NewBlock("il.catch.next");
            var exception = _b.Load(L.Ptr, t.Slot);
            switch (clause.Kind)
            {
                case ExceptionRegionKind.Catch:
                {
                    var enter = NewBlock("il.catch");
                    if (IsCatchAllType(S(clause.CatchType!))) _b.Br(enter);
                    else if (IsIlSharedCatch(clause))
                    {
                        var chosen = CallRuntime("csrt_eh_selected", L.I32, [L.Ptr, L.Ptr, L.Ptr], exception, eh!.Record, eh.ClauseOf(clause));
                        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, chosen, L.ConstInt(L.I32, 0)), enter, next);
                    }
                    else
                    {
                        var matched = CallRuntime("csrt_isinst_class", L.Ptr, [L.Ptr, L.Ptr], exception, IlCatchTypeInfo(clause.CatchType!));
                        _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, matched, LlvmContext.Null(L.Ptr)), enter, next);
                    }
                    _b.PositionAtEnd(enter);
                    _b.Store(exception, clause.Slot);
                    var handler = _il!.BlockAt[clause.HandlerStart];
                    _b.Store(exception, handler.Entry![0].Slot);
                    _b.Br(handler.Llvm);
                    break;
                }
                case ExceptionRegionKind.Filter:
                {
                    // The filter ran in the first pass: enter the handler it chose.
                    var enter = NewBlock("il.filter.chosen");
                    var chosen = CallRuntime("csrt_eh_selected", L.I32, [L.Ptr, L.Ptr, L.Ptr], exception, eh!.Record, eh.ClauseOf(clause));
                    _b.CondBr(_b.ICmp(LLVMIntPredicate.NE, chosen, L.ConstInt(L.I32, 0)), enter, next);
                    _b.PositionAtEnd(enter);
                    _b.Store(exception, clause.Slot);
                    var handler = _il!.BlockAt[clause.HandlerStart];
                    _b.Store(exception, handler.Entry![0].Slot);
                    _b.Br(handler.Llvm);
                    break;
                }
                default: // finally / fault: run it, then keep looking outward
                    IlEnterFinally(clause, next, normal: false);
                    break;
            }
            _b.PositionAtEnd(next);
        }
        var escaping = _b.Load(L.Ptr, t.Slot);
        if (t.Outer is { } outer)
        {
            _b.Store(escaping, outer.Slot);
            _b.Br(IlDispatch(outer));
        }
        else if (_coro is not null) IlCoroutineEscape(escaping);
        else
        {
            CallRuntime("csrt_propagate", L.Void, [L.Ptr], escaping); // unwinds into our caller
            _b.Unreachable();
        }
        _b.PositionAtEnd(savedBlock);
        (_b.UnwindDest, _b.UnwindHook) = (savedUnwind, savedHook);
        return t.Dispatch;
    }

    private void IlEnterFinally(IlClause clause, LLVMBasicBlockRef continuation, bool normal = true)
    {
        if (clause.Kind == ExceptionRegionKind.Finally) NoteFinallyEntry(clause, normal);
        var index = clause.Continuations.Count;
        clause.Continuations.Add(continuation);
        _b.Store(L.ConstInt(L.I32, index), clause.Selector);
        _b.Br(_il!.BlockAt[clause.HandlerStart].Llvm);
    }

    /// <summary>`leave`: run the finally blocks of every try being exited (innermost first), then branch.</summary>
    private void IlLeave(int from, int target)
    {
        var destination = IlTarget(target);
        IlTransfer(destination, new Stack<IlEntry>());
        var dest = destination.Llvm;
        var exited = _il!.Trys is { } ilTrys ? ilTrys.Where(t => t.Contains(from) && !t.Contains(target)).OrderByDescending(t => t.End - t.Start).ToList() : [];
        foreach (var t in exited) // outermost first: each finally continues to the next outer one
        {
            foreach (var clause in Enumerable.Reverse(t.Clauses).Where(c => c.Kind == ExceptionRegionKind.Finally))
            {
                var current = _b.InsertBlock;
                var trampoline = NewBlock("to.finally");
                _b.PositionAtEnd(trampoline);
                IlEnterFinally(clause, dest);
                _b.PositionAtEnd(current);
                dest = trampoline;
            }
            if (IlNeedsEhFrame(t)) dest = EhPopTo(IlEhTryOf(t), dest); // the try's record goes as it is left
        }
        _b.Br(dest);
    }

    private IlClause IlHandlerOf(IlBlock block) =>
        block.Handler ?? throw new IlException($"{IlInstruction.Name(_il!.Current.OpCode)} outside an exception handler");
}
