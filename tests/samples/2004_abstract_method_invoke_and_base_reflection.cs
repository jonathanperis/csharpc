// Reflection Invoke on abstract methods of an abstract base class and generic intermediate base class.
using System;
using System.Reflection;

abstract class Root
{
    public abstract string Eval(int x);
}

abstract class GenMid<T> : Root
{
    public override string Eval(int x) => $"mid:{typeof(T).Name}:{x}";
}

class Leaf<T> : GenMid<T>
{
    public override string Eval(int x) => $"leaf:{typeof(T).Name}:{x}";
}

class Item { }

class Program
{
    static void Main()
    {
        Type leafType = typeof(Leaf<>).MakeGenericType(typeof(Item));
        Type midType = typeof(GenMid<>).MakeGenericType(typeof(Item));
        var obj = (Root)Activator.CreateInstance(leafType)!;

        MethodInfo mRoot = typeof(Root).GetTypeInfo().GetDeclaredMethod("Eval")!;
        MethodInfo mMid = midType.GetTypeInfo().GetDeclaredMethod("Eval")!;
        MethodInfo mLeaf = leafType.GetTypeInfo().GetDeclaredMethod("Eval")!;

        Console.WriteLine(obj.Eval(1));
        Console.WriteLine(mRoot.Invoke(obj, new object[] { 2 }));
        Console.WriteLine(mMid.Invoke(obj, new object[] { 3 }));
        Console.WriteLine(mLeaf.Invoke(obj, new object[] { 4 }));
    }
}
