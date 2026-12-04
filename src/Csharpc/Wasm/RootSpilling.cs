using System.Collections;
using Csharpc.Llvm;
using static Csharpc.Llvm.Native;

namespace Csharpc.Wasm;

/// <summary>
/// GC roots on wasm32 (docs/adr/0011-wasm32.md). csrt's collector is conservative: it finds references
/// by scanning memory. On native targets every live value is in memory or in a register spilled by
/// setjmp; in WebAssembly, values held in locals and on the operand stack live inside the engine,
/// where a scan of linear memory can't see them. So after optimization this pass gives every value
/// that may hold a reference and is live across a call that may collect a slot in its function's
/// linear-memory stack frame, and stores the value there (volatile) right where it is defined. A slot
/// always holds the latest value of its SSA value, and keeps it until the function returns, so every
/// object a frame can still reach (directly, or through an interior pointer derived from it) is in
/// memory whenever a collection runs. The collector scans the stack from its own frame up to
/// __stack_high, plus the data segment (gc.c).
///
/// "May collect": calls that can reach csrt_gc_collect_now (or make an indirect call). "May hold a
/// reference": pointers, aggregates and vectors containing pointers, and integers made from pointers
/// (ptrtoint).
/// </summary>
public static class RootSpilling
{
    private const string Collector = "csrt_gc_collect_now";

    public static void Run(LlvmModule module, LlvmContext llvm)
    {
        var m = module.Ref;
        var collector = LLVMGetNamedFunction(m, Collector);
        if (collector.IsNull || LLVMIsDeclaration(collector) != 0) return; // no GC in this program
        var mayCollect = new Ir.CallGraph(m).Reaching([collector.Handle]);
        bool CallMayCollect(LLVMValueRef call)
        {
            if (Ir.IsInlineAsmCall(call)) return false;
            var callee = Ir.DirectCallee(call);
            return callee.IsNull || mayCollect.Contains(callee.Handle);
        }
        using var b = new IrBuilder(llvm);
        foreach (var fn in Ir.DefinedFunctions(m))
            if (mayCollect.Contains(fn.Handle)) // functions that can't collect have no safepoints
                SpillFunction(fn, llvm, b, CallMayCollect);
    }

    private static void SpillFunction(LLVMValueRef fn, LlvmContext llvm, IrBuilder b, Func<LLVMValueRef, bool> mayCollect)
    {
        var blocks = Ir.Blocks(fn);
        // Candidate values: arguments and instructions that may hold a reference.
        Dictionary<nint, int> index = [];
        List<LLVMValueRef> values = [];
        void Consider(LLVMValueRef v)
        {
            if (MayHoldReference(v)) { index[v.Handle] = values.Count; values.Add(v); }
        }
        for (var i = 0u; i < LLVMCountParams(fn); i++) Consider(LLVMGetParam(fn, i));
        // Positions of the instructions in their blocks, and each block's safepoints (ascending).
        var blockIndex = new Dictionary<nint, int>(blocks.Count);
        for (var i = 0; i < blocks.Count; i++) blockIndex[blocks[i].Handle] = i;
        var safepoints = new List<int>?[blocks.Count];
        List<(int Block, int Position)> definition = [];
        for (var i = 0; i < values.Count; i++) definition.Add((0, -1)); // arguments
        for (var i = 0; i < blocks.Count; i++)
        {
            var position = 0;
            for (var inst = LLVMGetFirstInstruction(blocks[i]); !inst.IsNull; inst = LLVMGetNextInstruction(inst), position++)
            {
                var before = values.Count;
                Consider(inst);
                if (values.Count > before) definition.Add((i, position));
                if (Ir.Opcode(inst) == LLVMOpcode.Call && mayCollect(inst)) (safepoints[i] ??= []).Add(position);
            }
        }
        var n = values.Count;
        if (n == 0 || Array.TrueForAll(safepoints, s => s is null)) return;

        bool SafepointBetween(int block, int after, int before) // strictly between the two positions
        {
            if (safepoints[block] is not { } list) return false;
            var k = list.BinarySearch(after + 1);
            if (k < 0) k = ~k;
            return k < list.Count && list[k] < before;
        }

        // The uses of every value; a phi's operand is used at the end of its incoming block (position int.MaxValue).
        var uses = new List<(int Block, int Position)>?[n];
        var predecessors = new List<int>[blocks.Count];
        for (var i = 0; i < blocks.Count; i++) predecessors[i] = [];
        for (var i = 0; i < blocks.Count; i++)
        {
            foreach (var s in Ir.Successors(blocks[i])) predecessors[blockIndex[s.Handle]].Add(i);
            var position = 0;
            for (var inst = LLVMGetFirstInstruction(blocks[i]); !inst.IsNull; inst = LLVMGetNextInstruction(inst), position++)
            {
                if (Ir.Opcode(inst) == LLVMOpcode.PHI)
                {
                    for (var k = 0u; k < LLVMCountIncoming(inst); k++)
                        if (index.TryGetValue(LLVMGetIncomingValue(inst, k).Handle, out var v)
                            && blockIndex.TryGetValue(LLVMGetIncomingBlock(inst, k).Handle, out var from))
                            (uses[v] ??= []).Add((from, int.MaxValue));
                }
                else
                    foreach (var operand in Ir.Operands(inst))
                        if (index.TryGetValue(operand.Handle, out var v)) (uses[v] ??= []).Add((i, position));
            }
        }

        // Values live across a call that may collect. Each value's live range is walked from its uses back to its definition, up
        // to the first safepoint in it. Nothing is kept per block and value: bit sets of every value per block took gigabytes on
        // the large functions of reflection-based serializers (#590).
        var spill = new BitArray(n);
        var visited = new int[blocks.Count]; // the last value (+ 1) that was live into the block
        var work = new Stack<int>();
        bool IsLiveAcrossSafepoint(int v)
        {
            if (uses[v] is not { } list) return false;
            var (defBlock, defPosition) = definition[v];
            work.Clear();
            bool Reaches(int block, int position) // live in the block up to the position: true at a safepoint
            {
                if (block == defBlock && position > defPosition) return SafepointBetween(block, defPosition, position);
                if (SafepointBetween(block, -1, position)) return true;
                if (visited[block] != v + 1)
                {
                    visited[block] = v + 1;
                    foreach (var p in predecessors[block]) work.Push(p);
                }
                return false;
            }
            foreach (var (block, position) in list)
                if (Reaches(block, position)) return true;
            while (work.TryPop(out var block))
                if (Reaches(block, int.MaxValue)) return true;
            return false;
        }
        for (var v = 0; v < n; v++) spill[v] = IsLiveAcrossSafepoint(v);

        // One slot per spilled value, in the entry block; a volatile store where the value is defined.
        var entry = LLVMGetEntryBasicBlock(fn);
        var firstInEntry = LLVMGetFirstInstruction(entry);
        for (var v = 0; v < n; v++)
        {
            if (!spill[v]) continue;
            var value = values[v];
            var type = LLVMTypeOf(value);
            b.PositionBefore(firstInEntry);
            var slot = b.Alloca(type, "gcroot");
            if (!LLVMIsAArgument(value).IsNull)
                b.PositionBefore(firstInEntry);
            else if (Ir.Opcode(value) == LLVMOpcode.PHI)
                b.PositionBefore(FirstNonPhi(LLVMGetInstructionParent(value)));
            else
                b.PositionBefore(LLVMGetNextInstruction(value));
            var store = b.Store(value, slot);
            LLVMSetVolatile(store, 1);
        }
    }

    private static LLVMValueRef FirstNonPhi(LLVMBasicBlockRef bb)
    {
        var inst = LLVMGetFirstInstruction(bb);
        while (Ir.Opcode(inst) == LLVMOpcode.PHI) inst = LLVMGetNextInstruction(inst);
        return inst;
    }

    private static bool MayHoldReference(LLVMValueRef value)
    {
        if (!LLVMIsAAllocaInst(value).IsNull) return false; // the stack frame itself
        if (!LLVMIsAInstruction(value).IsNull && Ir.Opcode(value) == LLVMOpcode.PtrToInt) return true;
        return TypeMayHoldReference(LLVMTypeOf(value));
    }

    private static unsafe bool TypeMayHoldReference(LLVMTypeRef type)
    {
        switch (type.Kind)
        {
            case LLVMTypeKind.Pointer: return true;
            case LLVMTypeKind.Vector: return TypeMayHoldReference(LLVMGetElementType(type));
            case LLVMTypeKind.Array: return TypeMayHoldReference(LLVMGetElementType(type));
            case LLVMTypeKind.Struct:
                var count = LLVMCountStructElementTypes(type);
                var elements = new LLVMTypeRef[count];
                fixed (LLVMTypeRef* p = elements) LLVMGetStructElementTypes(type, p);
                return elements.Any(TypeMayHoldReference);
            default: return false;
        }
    }
}
