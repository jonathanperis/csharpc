using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

// Lazy struct method tables (RTA + lazy interface slots) and shared canonical ValueType equality/hash.

// 1. Type.IsAssignableFrom and Type.GetInterfaces on an UNBOXED struct (interface map must preserve assignability and TypeInfo without boxing).
Console.WriteLine($"assign.unboxed={typeof(IUnused).IsAssignableFrom(typeof(UnboxedStruct))},{typeof(IDisposable).IsAssignableFrom(typeof(UnboxedStruct))},{typeof(UnboxedStruct).GetInterfaces().Length}");

// 2. Boxed struct with partially dispatched interfaces (only IUsed.Run is dispatched, IUnused.Never is pruned).
object boxedUsed = new BoxedStruct(42);
Console.WriteLine($"iface.used={((IUsed)boxedUsed).Run()}");
Console.WriteLine($"iface.assign={boxedUsed is IUnused},{boxedUsed is IUsed}");

// 3. Shared canonical ValueType.Equals & ValueType.GetHashCode on generic structs over reference types.
var a1 = new GenericPair<TagA, string>(new TagA("x"), "hello", 7);
var a2 = new GenericPair<TagA, string>(new TagA("x"), new string("hello".ToCharArray()), 7);
var a3 = new GenericPair<TagA, string>(new TagA("y"), "hello", 7);
var b1 = new GenericPair<TagB, string>(new TagB("x"), "hello", 7);

object ba1 = a1, ba2 = a2, ba3 = a3, bb1 = b1;
Console.WriteLine($"canon.eq={ba1.Equals(ba2)},{ba1.Equals(ba3)},{ba1.Equals(bb1)},{ba1.Equals(null)}");
Console.WriteLine($"canon.hash={ba1.GetHashCode() == ba2.GetHashCode()}");
Console.WriteLine($"canon.unboxed={EqualityComparer<GenericPair<TagA, string>>.Default.Equals(a1, a2)},{EqualityComparer<GenericPair<TagA, string>>.Default.Equals(a1, a3)}");

// 4. Null reference fields and base.Equals/base.GetHashCode inside canonical generic structs.
var n1 = new GenericPair<TagA?, string?>(null, null, 3);
var n2 = new GenericPair<TagA?, string?>(null, null, 3);
var n3 = new GenericPair<TagA?, string?>(new TagA("z"), null, 3);
Console.WriteLine($"canon.null={((object)n1).Equals((object)n2)},{((object)n1).Equals((object)n3)},{((object)n1).GetHashCode() == ((object)n2).GetHashCode()}");

var be1 = new BaseEqStruct<TagA>(new TagA("m"), 5);
var be2 = new BaseEqStruct<TagA>(new TagA("m"), 5);
var be3 = new BaseEqStruct<TagB>(new TagB("m"), 5);
Console.WriteLine($"base.eq={be1.Equals(be2)},{be1.Equals(be3)},{be1.Equals(null)},{be1.GetHashCode() == be2.GetHashCode()}");

// 5. RuntimeHelpers.GetUninitializedObject & Activator.CreateInstance on structs.
var u = RuntimeHelpers.GetUninitializedObject(typeof(UninitializedStruct));
Console.WriteLine($"uninit={u.GetType().Name},{((IUsed)u).Run()}");
var act = Activator.CreateInstance(typeof(ActivatedStruct))!;
Console.WriteLine($"activ={act.GetType().Name},{((IUsed)act).Run()}");

// 6. Array.GetValue boxing a struct array element.
Array arr = new ArrayElementStruct[] { new(11), new(22) };
var elem = arr.GetValue(1)!;
Console.WriteLine($"arr.get={elem.GetType().Name},{((IUsed)elem).Run()},{elem.Equals(new ArrayElementStruct(22))}");

interface IUsed { int Run(); }
interface IUnused { int Never(); }

struct UnboxedStruct : IUnused
{
    public int X;
    public int Never() => X + 1;
}

struct BoxedStruct(int x) : IUsed, IUnused
{
    public int X = x;
    public int Run() => X * 2;
    public int Never() => X + 99;
}

struct UninitializedStruct : IUsed
{
    public int V;
    public int Run() => V + 5;
}

struct ActivatedStruct : IUsed
{
    public int V;
    public int Run() => V + 9;
}

struct ArrayElementStruct(int v) : IUsed
{
    public int V = v;
    public int Run() => V + 100;
}

struct GenericPair<T1, T2>(T1 first, T2 second, int code)
{
    public T1 First = first;
    public T2 Second = second;
    public int Code = code;
}

struct BaseEqStruct<T>(T value, int tag) where T : class
{
    public T Value = value;
    public int Tag = tag;
    public override bool Equals(object? obj) => base.Equals(obj);
    public override int GetHashCode() => base.GetHashCode();
}

sealed class TagA(string name)
{
    public string Name { get; } = name;
    public override bool Equals(object? obj) => obj is TagA other && Name == other.Name;
    public override int GetHashCode() => Name.GetHashCode();
}

sealed class TagB(string name)
{
    public string Name { get; } = name;
    public override bool Equals(object? obj) => obj is TagB other && Name == other.Name;
    public override int GetHashCode() => Name.GetHashCode();
}
