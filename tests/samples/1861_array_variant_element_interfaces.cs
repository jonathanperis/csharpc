// Arrays of classes, interfaces and delegates tested against the generic array interfaces over variant interfaces and delegates:
// a Derived[] is an IReadOnlyList<IProducer<Base>> when Derived implements IProducer<Derived>, a Func<string>[] an IList<Func<object>>,
// an Action<object>[] an IEnumerable<Action<string>>. csharpc decides these per (array, interface) pair while it builds the arrays'
// interface maps, and rules out the pairs whose element has no supertype of the target's generic definition without classifying the
// conversion: both outcomes are checked here.
using System;
using System.Collections.Generic;

object[] arrays =
{
    new Derived[1],
    new Base[1],
    new Unrelated[1],
    new IProducer<Derived>[1],
    new IConsumer<Base>[1],
    new Func<string>[1],
    new Func<object>[1],
    new Action<object>[1],
    new Action[1],
    new string[1],
    new List<string>[1],
    new Wrapper<Derived>[1],
};
foreach (var a in arrays)
{
    Console.WriteLine($"{a.GetType().Name}: " + string.Join(" ", new[]
    {
        a is IReadOnlyList<IProducer<Base>>,
        a is IReadOnlyList<IProducer<Derived>>,
        a is IList<IProducer<Unrelated>>,
        a is IEnumerable<IConsumer<Derived>>,
        a is IList<Func<object>>,
        a is IList<Func<string>>,
        a is IEnumerable<Action<string>>,
        a is IEnumerable<Action>,
        a is IReadOnlyCollection<IEnumerable<char>>,
        a is IReadOnlyCollection<IEnumerable<object>>,
        a is IList<IComparable<string>>,
        a is IList<IEquatable<string>>,
        a is IEnumerable<IProducer<object>>,
    }.Select(b => b ? "1" : "0")));
}

interface IProducer<out T> { T Produce(); }
interface IConsumer<in T> { void Consume(T value); }
class Base { }
class Derived : Base, IProducer<Derived>, IConsumer<Base>
{
    public Derived Produce() => this;
    public void Consume(Base value) { }
}
class Unrelated { }
class Wrapper<T> : IProducer<T> where T : new()
{
    public T Produce() => new();
}

static class Extensions
{
    public static IEnumerable<TResult> Select<T, TResult>(this T[] items, Func<T, TResult> f)
    {
        foreach (var item in items) yield return f(item);
    }
}
