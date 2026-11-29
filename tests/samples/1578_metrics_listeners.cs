// System.Diagnostics.Metrics' listeners (#455): a MeterListener enabling every published instrument, the program's and the runtime's own
// System.Runtime meter (whose dotnet.assembly.count gauge reads AppDomain.GetAssemblies), and an EventListener on the System.Diagnostics.Metrics
// event source, which aggregates the program's meter through InstrumentState<TAggregator> made with MakeGenericType (an instantiation over the
// aggregators' base class, which NativeAOT serves from shared code). Values that depend on the machine or on timing are not printed.
#:property EventSourceSupport=true
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;

var meter = new Meter("Demo.Meter", "1.0");
var counter = meter.CreateCounter<int>("requests", "req", "number of requests");
var histogram = meter.CreateHistogram<double>("latency", "ms");
meter.CreateObservableGauge("gauge", () => 7);

var assemblies = AppDomain.CurrentDomain.GetAssemblies();
Console.WriteLine($"GetAssemblies: CoreLib {assemblies.Contains(typeof(object).Assembly)}, program {assemblies.Contains(typeof(Program).Assembly)}, distinct {assemblies.Distinct().Count() == assemblies.Length}");

var seen = new List<string>();
long sum = 0, observed = 0;
using (var meterListener = new MeterListener())
{
    meterListener.InstrumentPublished = (instrument, l) =>
    {
        seen.Add($"published {instrument.Meter.Name}/{instrument.Name} {instrument.GetType().Name} unit={instrument.Unit}");
        l.EnableMeasurementEvents(instrument);
    };
    meterListener.SetMeasurementEventCallback<int>((instrument, value, tags, state) =>
    {
        if (instrument.Meter.Name == "Demo.Meter") Interlocked.Add(ref sum, value);
    });
    meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => Interlocked.Increment(ref observed));
    meterListener.SetMeasurementEventCallback<double>((instrument, value, tags, state) =>
    {
        if (instrument.Meter.Name == "Demo.Meter") seen.Add($"{instrument.Name} {value}");
    });
    meterListener.Start();
    counter.Add(3);
    counter.Add(4, new KeyValuePair<string, object?>("k", "v"));
    histogram.Record(1.5);
    meterListener.RecordObservableInstruments(); // System.Runtime's gauges included
}
foreach (var line in seen) Console.WriteLine(line);
Console.WriteLine($"sum {sum}, System.Runtime long measurements observed: {observed > 0}");

using var listener = new MetricsListener();
// The aggregation thread publishes every RefreshInterval second; wait (bounded) until the counter's rate and the gauge have been published.
for (int i = 0; i < 600 && !listener.Has("CounterRateValuePublished", "GaugeValuePublished"); i++)
{
    counter.Add(1);
    Thread.Sleep(50);
}
foreach (var name in listener.Names()) Console.WriteLine("event " + name);

sealed class MetricsListener : EventListener
{
    private readonly SortedSet<string> _names = new();
    public bool Has(params string[] names) { lock (_names) return names.All(_names.Contains); }
    public List<string> Names() { lock (_names) return _names.ToList(); }
    protected override void OnEventSourceCreated(EventSource source)
    {
        if (source.Name == "System.Diagnostics.Metrics")
            EnableEvents(source, EventLevel.Informational, (EventKeywords)0x3,
                new Dictionary<string, string?> { ["SessionId"] = "s1", ["Metrics"] = "Demo.Meter", ["RefreshInterval"] = "1" });
    }
    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        if (e.EventSource.Name != "System.Diagnostics.Metrics" || e.EventName is "Message" or "MultipleSessionsConfiguredIncorrectlyError") return;
        string detail = e.EventName switch
        {
            "Error" => " " + string.Join(" | ", e.Payload!),
            "CounterRateValuePublished" or "GaugeValuePublished" or "BeginInstrumentReporting" => " " + e.Payload![1] + "/" + e.Payload[2],
            _ => "",
        };
        lock (_names) _names.Add(e.EventName + detail);
    }
}
