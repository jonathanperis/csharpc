using System.Runtime.InteropServices;

namespace Csharpc.Llvm;

/// <summary>
/// IR inspection and rewriting (llvm-c/Core.h, DebugInfo.h): what the module-level passes in
/// src/Csharpc/Wasm need to walk instructions, follow the CFG and move code between blocks.
/// </summary>
internal static unsafe partial class Native
{
    public const uint FunctionAttributeIndex = uint.MaxValue; // LLVMAttributeFunctionIndex
    public const uint ReturnAttributeIndex = 0;               // LLVMAttributeReturnIndex

    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetFirstBasicBlock(LLVMValueRef fn);
    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetNextBasicBlock(LLVMBasicBlockRef bb);
    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetEntryBasicBlock(LLVMValueRef fn);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetLastInstruction(LLVMBasicBlockRef bb);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetNextInstruction(LLVMValueRef inst);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetPreviousInstruction(LLVMValueRef inst);
    [LibraryImport(Lib)] public static partial LLVMOpcode LLVMGetInstructionOpcode(LLVMValueRef inst);
    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetInstructionParent(LLVMValueRef inst);
    [LibraryImport(Lib)] public static partial int LLVMGetNumOperands(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetOperand(LLVMValueRef value, uint index);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetCalledValue(LLVMValueRef call);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMGetCalledFunctionType(LLVMValueRef call);
    [LibraryImport(Lib)] public static partial uint LLVMGetNumArgOperands(LLVMValueRef call);
    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetNormalDest(LLVMValueRef invoke);
    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetUnwindDest(LLVMValueRef invoke);
    [LibraryImport(Lib)] public static partial void LLVMSetNormalDest(LLVMValueRef invoke, LLVMBasicBlockRef block);
    [LibraryImport(Lib)] public static partial void LLVMSetUnwindDest(LLVMValueRef invoke, LLVMBasicBlockRef block);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildCatchSwitch(LLVMBuilderRef b, LLVMValueRef parentPad, LLVMBasicBlockRef unwindBB, uint numHandlers, string name);
    [LibraryImport(Lib)] public static partial void LLVMAddHandler(LLVMValueRef catchSwitch, LLVMBasicBlockRef dest);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildCatchPad(LLVMBuilderRef b, LLVMValueRef parentPad, LLVMValueRef* args, uint numArgs, string name);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMBuildCatchRet(LLVMBuilderRef b, LLVMValueRef catchPad, LLVMBasicBlockRef bb);
    [LibraryImport(Lib)] public static partial uint LLVMGetInstructionCallConv(LLVMValueRef call);
    [LibraryImport(Lib)] public static partial void LLVMSetInstructionCallConv(LLVMValueRef call, uint cc);
    [LibraryImport(Lib)] public static partial uint LLVMGetCallSiteAttributeCount(LLVMValueRef call, uint index);
    [LibraryImport(Lib)] public static partial void LLVMGetCallSiteAttributes(LLVMValueRef call, uint index, LLVMAttributeRef* attributes);
    [LibraryImport(Lib)] public static partial void LLVMRemoveCallSiteEnumAttribute(LLVMValueRef call, uint index, uint kind);
    [LibraryImport(Lib)] public static partial void LLVMRemoveEnumAttributeAtIndex(LLVMValueRef fn, uint index, uint kind);
    [LibraryImport(Lib)] public static partial LLVMAttributeRef LLVMGetEnumAttributeAtIndex(LLVMValueRef fn, uint index, uint kind);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMAttributeRef LLVMGetStringAttributeAtIndex(LLVMValueRef fn, uint index, string kind, uint length);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void LLVMRemoveStringAttributeAtIndex(LLVMValueRef fn, uint index, string kind, uint length);
    [LibraryImport(Lib)] public static partial void LLVMInstructionEraseFromParent(LLVMValueRef inst);
    [LibraryImport(Lib)] public static partial void LLVMInstructionRemoveFromParent(LLVMValueRef inst);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial void LLVMInsertIntoBuilderWithName(LLVMBuilderRef b, LLVMValueRef inst, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMBasicBlockRef LLVMInsertBasicBlockInContext(LLVMContextRef c, LLVMBasicBlockRef before, string name);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMBasicBlockAsValue(LLVMBasicBlockRef bb);
    [LibraryImport(Lib)] public static partial uint LLVMCountIncoming(LLVMValueRef phi);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetIncomingValue(LLVMValueRef phi, uint index);
    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetIncomingBlock(LLVMValueRef phi, uint index);
    [LibraryImport(Lib)] public static partial uint LLVMGetNumSuccessors(LLVMValueRef terminator);
    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetSuccessor(LLVMValueRef terminator, uint index);
    [LibraryImport(Lib)] public static partial void LLVMSetSuccessor(LLVMValueRef terminator, uint index, LLVMBasicBlockRef block);
    [LibraryImport(Lib)] public static partial nint LLVMGetFirstUse(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial nint LLVMGetNextUse(nint use);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetUser(nint use);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAFunction(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAGlobalVariable(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAUndefValue(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial nint LLVMGetInlineAsmAsmString(LLVMValueRef inlineAsm, out nuint length);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAInlineAsm(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAInstruction(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAArgument(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAAllocaInst(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMGetGEPSourceElementType(LLVMValueRef gep);
    [LibraryImport(Lib)] public static partial ulong LLVMStoreSizeOfType(LLVMTargetDataRef td, LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAGlobalAlias(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMAliasGetAliasee(LLVMValueRef alias);
    [LibraryImport(Lib)] public static partial uint LLVMGetIntrinsicID(LLVMValueRef fn);
    [LibraryImport(Lib)] public static partial int LLVMHasPersonalityFn(LLVMValueRef fn);
    [LibraryImport(Lib)] public static partial uint LLVMCountParams(LLVMValueRef fn);
    [LibraryImport(Lib)] public static partial LLVMTypeRef LLVMGlobalGetValueType(LLVMValueRef global);
    [LibraryImport(Lib)] public static partial uint LLVMCountParamTypes(LLVMTypeRef functionType);
    [LibraryImport(Lib)] public static partial void LLVMGetParamTypes(LLVMTypeRef functionType, [Out] LLVMTypeRef[] dest);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetPoison(LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial int LLVMIsNull(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial void LLVMSetFunctionCallConv(LLVMValueRef fn, uint cc);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMGetNamedGlobal(LLVMModuleRef m, string name);
    [LibraryImport(Lib)] public static partial LLVMModuleRef LLVMGetGlobalParent(LLVMValueRef global);
    [LibraryImport(Lib)] public static partial uint LLVMGetVectorSize(LLVMTypeRef type);
    // Vector operations (SIMD: Vector128<T>, FunctionCodeGen.Simd.cs)
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildExtractElement(LLVMBuilderRef b, LLVMValueRef vector, LLVMValueRef index, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildInsertElement(LLVMBuilderRef b, LLVMValueRef vector, LLVMValueRef element, LLVMValueRef index, string name);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)]
    public static partial LLVMValueRef LLVMBuildShuffleVector(LLVMBuilderRef b, LLVMValueRef v1, LLVMValueRef v2, LLVMValueRef mask, string name);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMConstAllOnes(LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMConstVector([In] LLVMValueRef[] values, uint count);
    [LibraryImport(Lib)] public static partial void LLVMGetStructElementTypes(LLVMTypeRef type, LLVMTypeRef* dest);
    [LibraryImport(Lib)] public static partial LLVMAtomicOrdering LLVMGetOrdering(LLVMValueRef memoryAccess);
    [LibraryImport(Lib)] public static partial int LLVMGetVolatile(LLVMValueRef memoryAccess);
    [LibraryImport(Lib)] public static partial int LLVMIsConstant(LLVMValueRef value);
    // Heap-to-stack (CodeGen/HeapToStack.cs)
    [LibraryImport(Lib)] public static partial LLVMAttributeRef LLVMGetCallSiteEnumAttribute(LLVMValueRef call, uint index, uint kind);
    [LibraryImport(Lib)] public static partial void LLVMSetTailCall(LLVMValueRef call, int isTail);
    [LibraryImport(Lib)] public static partial uint LLVMGetTailCallKind(LLVMValueRef call); // 0 none, 1 tail, 2 musttail, 3 notail
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAConstantInt(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial ulong LLVMConstIntGetZExtValue(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial long LLVMConstIntGetSExtValue(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial void LLVMSetOperand(LLVMValueRef user, uint index, LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMContextRef LLVMGetModuleContext(LLVMModuleRef m);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMBuildMemSet(LLVMBuilderRef b, LLVMValueRef ptr, LLVMValueRef value, LLVMValueRef length, uint align);
    [LibraryImport(Lib)] public static partial LLVMMetadataRef LLVMInstructionGetDebugLoc(LLVMValueRef inst);
    [LibraryImport(Lib)] public static partial void LLVMInstructionSetDebugLoc(LLVMValueRef inst, LLVMMetadataRef loc);
    // Target NaN semantics of folded floating-point operations (CodeGen/NanFolding.cs)
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMConstBitCast(LLVMValueRef constant, LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMConstIntToPtr(LLVMValueRef constant, LLVMTypeRef type);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetAggregateElement(LLVMValueRef constant, uint index);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAConstantFP(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMContextRef LLVMGetTypeContext(LLVMTypeRef type);
    [LibraryImport(Lib, StringMarshalling = StringMarshalling.Utf8)] public static partial LLVMValueRef LLVMBuildFreeze(LLVMBuilderRef b, LLVMValueRef value, string name);
    // Class-init elision (CodeGen/ClassInitElision.cs)
    [LibraryImport(Lib)] public static partial LLVMIntPredicate LLVMGetICmpPredicate(LLVMValueRef inst);
    [LibraryImport(Lib)] public static partial int LLVMIsConditional(LLVMValueRef branch);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetCondition(LLVMValueRef branch);
    [LibraryImport(Lib)] public static partial void LLVMSetCondition(LLVMValueRef branch, LLVMValueRef cond);
    // Range-check loop cloning (CodeGen/RangeCheckCloning.cs)
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMInstructionClone(LLVMValueRef inst);
    [LibraryImport(Lib)] public static partial LLVMBasicBlockRef LLVMGetLastBasicBlock(LLVMValueRef fn);
    [LibraryImport(Lib)] public static partial void LLVMMoveBasicBlockAfter(LLVMBasicBlockRef block, LLVMBasicBlockRef movePos);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsABranchInst(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAPHINode(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAGetElementPtrInst(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsALoadInst(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsABasicBlock(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial nint LLVMPrintValueToString(LLVMValueRef value);
    // Emulated TLS lowering (Driver/EmulatedTlsLowering.cs)
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMIsAConstantExpr(LLVMValueRef value);
    [LibraryImport(Lib)] public static partial LLVMOpcode LLVMGetConstOpcode(LLVMValueRef constantVal);
    [LibraryImport(Lib)] public static partial int LLVMIsInBounds(LLVMValueRef gep);
    // Loop metadata & self-recursion worker splitting (RangeCheckCloning.cs, SelfRecursionOpt.cs)
    [LibraryImport(Lib)] public static partial LLVMMetadataRef LLVMTemporaryMDNode(LLVMContextRef c, LLVMMetadataRef* mds, nuint count);
    [LibraryImport(Lib)] public static partial int LLVMIsFunctionVarArg(LLVMTypeRef functionType);
    [LibraryImport(Lib)] public static partial uint LLVMGetFunctionCallConv(LLVMValueRef fn);
    [LibraryImport(Lib)] public static partial LLVMValueRef LLVMGetArgOperand(LLVMValueRef call, uint index);
    [LibraryImport(Lib)] public static partial ulong LLVMGetEnumAttributeValue(LLVMAttributeRef attribute);
    [LibraryImport(Lib)] public static partial nint LLVMGetStringAttributeValue(LLVMAttributeRef attribute, out uint length);
}
