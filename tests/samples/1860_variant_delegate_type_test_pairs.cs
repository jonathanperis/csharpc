// Variant delegate type tests (`d is Func<Animal>` on a Func<Dog>) over pairs a cheap check rules out without classifying the
// conversion: value types and tuples that differ, classes outside the base-class relation the parameter's variance needs; and
// the identities that check must leave alone: tuple element names, nint and IntPtr, dynamic and object (also inside List<>).
using System;
using System.Collections.Generic;

class Animal { }
class Dog : Animal { }
class Puppy : Dog { }
class Cat : Animal { }
class Box<T> { }
class BigBox<T> : Box<T> { }
interface IThing { }
class Thing : IThing { }

static class Program
{
    static void Check(string label, object d) => Console.WriteLine($"{label}: " +
        $"{d is Func<Animal>} {d is Func<Dog>} {d is Func<object>} {d is Action<Dog>} {d is Action<Puppy>} {d is Action<Animal>} " +
        $"{d is Func<IThing>} {d is Func<int>} {d is Func<long>} {d is Func<(int, string)>} {d is Func<nint>} {d is Func<IntPtr>} " +
        $"{d is Func<Box<Dog>>} {d is Func<Box<Animal>>} {d is Func<IEnumerable<Animal>>} {d is Func<object[]>} {d is Func<Animal[]>} " +
        $"{d is Converter<Dog, Animal>} {d is Converter<Puppy, object>} {d is Func<dynamic>} {d is Func<List<dynamic>>} {d is Func<List<object>>}");

    static void Main()
    {
        Check("Func<Dog>", new Func<Dog>(() => new Dog()));
        Check("Func<Puppy>", new Func<Puppy>(() => new Puppy()));
        Check("Func<Cat>", new Func<Cat>(() => new Cat()));
        Check("Action<Animal>", new Action<Animal>(_ => { }));
        Check("Action<object>", new Action<object>(_ => { }));
        Check("Func<Thing>", new Func<Thing>(() => new Thing()));
        Check("Func<int>", new Func<int>(() => 1));
        Check("Func<(int a, string b)>", new Func<(int a, string b)>(() => (1, "x")));
        Check("Func<IntPtr>", new Func<IntPtr>(() => 0));
        Check("Func<BigBox<Dog>>", new Func<BigBox<Dog>>(() => new BigBox<Dog>()));
        Check("Func<List<Dog>>", new Func<List<Dog>>(() => new List<Dog>()));
        Check("Func<Dog[]>", new Func<Dog[]>(() => new Dog[0]));
        Check("Func<string[]>", new Func<string[]>(() => new string[0]));
        Check("Converter<Animal, Dog>", new Converter<Animal, Dog>(a => new Dog()));
        Check("Func<object>", new Func<object>(() => new object()));
        Check("Func<List<object>>", new Func<List<object>>(() => new List<object>()));
        Check("Func<List<dynamic>>", new Func<List<dynamic>>(() => new List<dynamic>()));
    }
}
