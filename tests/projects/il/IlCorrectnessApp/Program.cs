using System;
using IlCorrectness;

int[] nums = [10, 20, 30, 40, 50];
Console.WriteLine($"neg-scaled: {IlCases.NegatedScaledPointer(nums, 3, 2)}");
Console.WriteLine($"not-scaled: {IlCases.BitNotScaledPointer(nums, 4, 3)}");

var (a, b, c) = IlCases.BoxedStructInterfaceMutation();
Console.WriteLine($"boxed-mut: {a},{b},{c}");

Console.WriteLine($"packed-vol: {IlCases.PackedAndVolatile(7)}");
Console.WriteLine($"ptr-checked: {IlCases.PointerOutOfObjectAndChecked(nums)}");

// 1.0000000000000002 cannot be represented in float (rounds to 1.0f).
Console.WriteLine($"merge-fp-d: {IlCases.MergeFloatDouble(true, 1.5f, 1.0000000000000002):R}");
Console.WriteLine($"merge-fp-f: {IlCases.MergeFloatDouble(false, 1.5f, 1.0000000000000002):R}");
Console.WriteLine($"merge-null: {IlCases.MergeNullAndArray(true, nums)},{IlCases.MergeNullAndArray(false, nums)}");

Console.WriteLine($"signedness: {IlCases.SignednessChecks()}");
Console.WriteLine($"es-null: {IlCases.EventSourceNullCheck(null)}");
Console.WriteLine($"es-live: {IlCases.EventSourceNullCheck(DummyEventSource.Log)}");

Console.WriteLine($"cneg: {IlCases.CheckedNeg(3.5)},{IlCases.CheckedNeg(1.5f)},{IlCases.CheckedNeg(9.25m)},{IlCases.CheckedNeg(7)}");
Console.WriteLine($"fp: {IlCases.TestFunctionPointers()}");
Console.WriteLine($"custom-span: {IlCases.TestCustomSpan()}");

// Inherited generic & interface MemberRef resolution across assembly boundary.
var gd = new GenericDerived<string>(11, "hi");
Console.WriteLine($"gen-derived: {gd.Describe(11, "hi")}|{gd.Pick(11)}|{gd.Pick("hi", 2)}|{gd.First}:{gd.Second}");
var cd = new ConcreteDerived(22, "ok");
Console.WriteLine($"concrete-derived: {cd.Describe(22, "ok")}|{cd.Pick(22)}|{cd.Pick("ok", 3)}");
IGenericDerived<string> iface = new DerivedInterfaceImpl();
Console.WriteLine($"iface-derived: {iface.Format(33, "yes")}|{iface.Own("yes")}");
Console.WriteLine($"il-inherited: {IlCases.TestInheritedMemberRefs(gd, cd, iface, "hi")}");
Console.WriteLine($"nan-dbl-a: 0x{IlCases.DoubleIndirectionStoreA():X8}");
Console.WriteLine($"nan-dbl-b: 0x{IlCases.DoubleIndirectionStoreB():X8}");
Console.WriteLine($"conv-r-un-r4: 0x{IlCases.UnsignedLongToFloatBits(0x0100000100000001UL):X8}");
