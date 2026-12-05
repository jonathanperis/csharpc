// [DynamicallyAccessedMembers] on a class or interface: GetType() on a value of the annotated type reaches the members of the derived class.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

new Derived().Print();
Derived derived = new Deepest();
Console.WriteLine(Names(derived.GetType()));
IAnnotated annotated = new Implementer();
Console.WriteLine(string.Join(",", annotated.GetType().GetProperties().Select(p => p.Name).Order()));
Base copy = new Derived { Value = 3 }.Copy();
Console.WriteLine($"{copy.GetType().Name} {((Derived)copy).Value}");

static string Names([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods)] Type type) =>
    string.Join(",", type.GetMethods().Where(m => m.DeclaringType != typeof(object)).Select(m => m.Name).Order());

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicMethods | DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.NonPublicConstructors)]
class Base
{
    public void Print() => Console.WriteLine(string.Join(",", GetType().GetMethods().Where(m => m.DeclaringType != typeof(object)).Select(m => m.Name).Order()));
    public Base Copy() => ((Base)Activator.CreateInstance(GetType(), nonPublic: true)!).From(this);
    protected virtual Base From(Base other) => this;
}

class Derived : Base
{
    public int Value = 1;
    public void Added() { }
    protected override Base From(Base other) { Value = ((Derived)other).Value; return this; }
}

class Deepest : Derived
{
    public void Deeper() { }
}

[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicProperties)]
interface IAnnotated
{
    int First { get; }
}

class Implementer : IAnnotated
{
    public int First => 1;
    public string Second => "2";
}
