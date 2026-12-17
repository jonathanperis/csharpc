// A delegate over an instance method of a struct (boxed receiver, generic or not) is described by stack trace
// metadata alone: DiagnosticMethodInfo.Create(delegate) answers without the program ever reading Delegate.Method, and
// without making the receiver's methods reflectable (dotnet/runtime#108688). 1998 is the Delegate.Method side.
#nullable disable
using System;
using System.Diagnostics;

class Program
{
    struct DelStruct
    {
        public void InstanceMethod() { }
        public void InstanceGenericMethod<T>() { }
    }

    struct DelStruct<T>
    {
        public void InstanceMethod() { }
        public void InstanceGenericMethod<U>() { }
    }

    class DelClass
    {
        public void InstanceMethod() { }
    }

    static void Report(string label, Action del)
    {
        var dmi = DiagnosticMethodInfo.Create(del);
        Console.WriteLine($"{label}: {dmi?.Name} target={del.Target?.GetType().Name}");
    }

    static void Main()
    {
        DelStruct s;
        DelStruct<int> si;
        DelStruct<object> so;
        Report("struct method", s.InstanceMethod);
        Report("struct generic method <int>", s.InstanceGenericMethod<int>);
        Report("struct generic method <object>", s.InstanceGenericMethod<object>);
        Report("generic struct method", si.InstanceMethod);
        Report("generic struct generic method <int>", si.InstanceGenericMethod<int>);
        Report("generic struct generic method <object>", so.InstanceGenericMethod<object>);
        Report("class method", new DelClass().InstanceMethod);
        Console.WriteLine("done");
    }
}
