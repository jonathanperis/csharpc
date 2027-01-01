// Type.GetType(name, throwOnError: false, ignoreCase: true) folds case like StringComparison.OrdinalIgnoreCase:
// non-ASCII letters (Latin-1, Greek, Cyrillic) match whatever their case, case-sensitive lookups stay exact.
using System;

class Über { }
class Ωmega { }
class Привет { }
class ÀÉÎõü { }

namespace Náme.Spaçe
{
    class Ínner { }
}

static class Program
{
    static void Show(string name, bool ignoreCase)
    {
        Type t = Type.GetType(name, false, ignoreCase);
        Console.WriteLine($"{name} ({ignoreCase}): {(t == null ? "null" : t.FullName)}");
    }

    static void Main()
    {
        Console.WriteLine(typeof(Über).Name + typeof(Ωmega).Name + typeof(Привет).Name + typeof(ÀÉÎõü).Name + typeof(Náme.Spaçe.Ínner).Name);
        Show("Über", false);
        Show("über", false);
        Show("über", true);
        Show("ÜBER", true);
        Show("ωMEGA", true);
        Show("ΩMEGA", true);
        Show("привет", true);
        Show("ПРИВЕТ", true);
        Show("àéîÕÜ", true);
        Show("àéîÕÜ", false);
        Show("NÁME.SPAÇE.ínner", true);
        Show("name.space.inner", true);
        Show("Uber", true);
    }
}
