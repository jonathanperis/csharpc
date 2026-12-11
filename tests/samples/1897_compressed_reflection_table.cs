using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

[AttributeUsage(AttributeTargets.All, Inherited = true)]
sealed class TagAttr : Attribute
{
    public string Label { get; }
    public TagAttr(string label) => Label = label;
}

[TagAttr("base")]
class BaseModel
{
    public virtual int BaseProp => 7;
}

[TagAttr("derived")]
class RichModel<T> : BaseModel
{
    [TagAttr("field")]
    public int Counter;

    public RichModel() { Counter = 1; }
    public RichModel(int start, string note = "def") { Counter = start + note.Length; }

    [TagAttr("prop")]
    public string Title { get; set; } = "ok";

    public event Action<int>? Changed;

    [TagAttr("method")]
    public int Add([TagAttr("param")] int a, int b = 5)
    {
        Changed?.Invoke(a + b);
        return Counter + a + b;
    }

    public T Echo(T value) => value;
}

struct R0 { } struct R1 { } struct R2 { } struct R3 { }
struct R4 { } struct R5 { } struct R6 { } struct R7 { }
struct R8 { } struct R9 { } struct R10 { } struct R11 { }
struct R12 { } struct R13 { } struct R14 { } struct R15 { }

static class Program
{
    static Type Keep<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>() => typeof(T);

    static void Main()
    {
        // 16 generic instantiations with full member metadata: exceeds the 8 KiB ReflectionTable threshold.
        Type[] models =
        [
            Keep<RichModel<R0>>(), Keep<RichModel<R1>>(), Keep<RichModel<R2>>(), Keep<RichModel<R3>>(),
            Keep<RichModel<R4>>(), Keep<RichModel<R5>>(), Keep<RichModel<R6>>(), Keep<RichModel<R7>>(),
            Keep<RichModel<R8>>(), Keep<RichModel<R9>>(), Keep<RichModel<R10>>(), Keep<RichModel<R11>>(),
            Keep<RichModel<R12>>(), Keep<RichModel<R13>>(), Keep<RichModel<R14>>(), Keep<RichModel<R15>>(),
        ];

        // Concurrent inflation and member lookup across threads.
        var totals = new int[4];
        Parallel.For(0, 4, w =>
        {
            int sum = 0;
            for (int i = w; i < models.Length; i += 4)
            {
                Type t = models[i];
                sum += t.GetConstructors().Length;
                sum += t.GetProperties().Length;
                sum += t.GetFields().Length;
                sum += t.GetEvents().Length;
            }
            totals[w] = sum;
        });
        Console.WriteLine($"models={models.Length} totals={totals.Sum()}");

        Type m = typeof(RichModel<R7>);
        var ctor = m.GetConstructor([typeof(int), typeof(string)])!;
        var inst = ctor.Invoke([10, "hi"])!;
        var prop = m.GetProperty("Title")!;
        prop.SetValue(inst, "updated");
        var field = m.GetField("Counter")!;
        var add = m.GetMethod("Add")!;
        var ps = add.GetParameters();
        var ev = m.GetEvent("Changed")!;
        int fired = 0;
        Action<int> handler = x => fired = x;
        ev.AddEventHandler(inst, handler);
        int sumVal = (int)add.Invoke(inst, [3, 4])!;
        ev.RemoveEventHandler(inst, handler);

        var ownLabels = m.GetCustomAttributes(typeof(TagAttr), false).Cast<TagAttr>().Select(a => a.Label);
        var inhLabels = m.GetCustomAttributes(typeof(TagAttr), true).Cast<TagAttr>().Select(a => a.Label).OrderBy(s => s, StringComparer.Ordinal);
        Console.WriteLine($"title={prop.GetValue(inst)} counter={field.GetValue(inst)} sum={sumVal} fired={fired}");
        Console.WriteLine($"params={string.Join(",", ps.Select(p => $"{p.Name}:{p.HasDefaultValue}:{p.DefaultValue}"))}");
        Console.WriteLine($"own={string.Join(",", ownLabels)} inh={string.Join(",", inhLabels)}");
        Console.WriteLine($"propAttr={((TagAttr)prop.GetCustomAttributes(typeof(TagAttr), false)[0]).Label} fieldAttr={((TagAttr)field.GetCustomAttributes(typeof(TagAttr), false)[0]).Label} paramAttr={((TagAttr)ps[0].GetCustomAttributes(typeof(TagAttr), false)[0]).Label}");
        Console.WriteLine($"getterEq={prop.GetGetMethod() == m.GetMethod("get_Title")}");
    }
}
