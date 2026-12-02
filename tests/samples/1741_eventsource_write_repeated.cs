// EventSource.Write<T> repeated (#454): the event's handle is defined once and kept, so the second and later writes of a name
// deliver the same payload as the first, also for different events interleaved, an event name reused with another payload
// type, and from two sources. PropertyInfo.GetValue reads through the property's getter, which is one MethodInfo each time.
#:property EventSourceSupport=true
#pragma warning disable IL2026
#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics.Tracing;
using System.Reflection;

[EventData] class Req { public string Url { get; set; } = "u"; public int Status { get; set; } = 200; }

[EventSource(Name = "Repeat-A")] sealed class SourceA : EventSource { public static readonly SourceA Log = new(); }
[EventSource(Name = "Repeat-B")] sealed class SourceB : EventSource { public static readonly SourceB Log = new(); }

sealed class Listener : EventListener
{
    public readonly List<string> Lines = new();
    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name.StartsWith("Repeat-")) EnableEvents(source, EventLevel.Verbose, EventKeywords.All);
    }
    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        var parts = new List<string>();
        if (e.Payload != null)
            for (int i = 0; i < e.Payload.Count; i++) parts.Add(e.PayloadNames[i] + "=" + Format(e.Payload[i]));
        Lines.Add(e.EventSource.Name + "/" + e.EventName + " " + e.Level + " [" + string.Join(", ", parts) + "]");
    }
    static string Format(object o) => o switch
    {
        null => "null",
        double d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
        IDictionary<string, object> nested => "{" + string.Join(", ", Pairs(nested)) + "}",
        _ => o.ToString(),
    };
    static IEnumerable<string> Pairs(IDictionary<string, object> d) { foreach (var kv in d) yield return kv.Key + "=" + Format(kv.Value); }
}

class Program
{
    public int Width { get; set; } = 4;
    public string Name { get; private set; } = "w";

    static void Main()
    {
        using var listener = new Listener();
        for (int i = 0; i < 3; i++)
        {
            SourceA.Log.Write("Shape", new { Width = i, Name = "n" + i, Area = i * 2.5 });
            SourceA.Log.Write("Req", new Req { Url = "/" + i, Status = 200 + i });
            SourceB.Log.Write("Shape", new { Width = -i, Name = (string)null, Area = 0.5 });
            SourceA.Log.Write("Level", new EventSourceOptions { Level = EventLevel.Warning }, new { N = i });
        }
        SourceA.Log.Write("Shape", new { Other = 1L });  // the same name with another payload type
        SourceA.Log.Write("Shape", new { Other = 2L });
        foreach (var line in listener.Lines) Console.WriteLine(line);

        PropertyInfo width = typeof(Program).GetProperty("Width");
        PropertyInfo name = typeof(Program).GetProperty("Name");
        var p = new Program();
        Console.WriteLine(width.GetValue(p) + " " + name.GetValue(p));
        width.SetValue(p, 9);
        Console.WriteLine(width.GetValue(p) + " " + p.Width);
        Console.WriteLine(width.GetGetMethod() == width.GetGetMethod());
        Console.WriteLine(width.GetGetMethod() == typeof(Program).GetMethod("get_Width"));
        Console.WriteLine(name.GetSetMethod() == null);
        Console.WriteLine(name.GetSetMethod(true) == name.GetSetMethod(true));
        Console.WriteLine(name.CanWrite + " " + name.CanRead);
        try { width.GetValue(null); }
        catch (TargetException e) { Console.WriteLine("TargetException: " + e.Message); }
    }
}
