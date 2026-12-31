// FileSystemWatcher: properties, filters, argument checks, and created/renamed/deleted events (inotify
// on Linux) observed through WaitForChanged and event handlers, in a subdirectory too.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

class Program
{
    static void Main()
    {
        string root = Path.Combine(Path.GetTempPath(), "csharpc-fsw-" + Environment.ProcessId);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        try { Run(root); }
        finally { Directory.Delete(root, true); }
    }

    static string Rel(string root, string path) => path.Substring(root.Length + 1).Replace(Path.DirectorySeparatorChar, '/');

    static void Run(string root)
    {
        var idle = new FileSystemWatcher();
        Console.WriteLine($"'{idle.Path}' {idle.Filter} {idle.NotifyFilter} {idle.IncludeSubdirectories} {idle.EnableRaisingEvents} {idle.InternalBufferSize}");
        idle.Filters.Add("*.*");
        idle.Filters.Add("*.txt");
        Console.WriteLine($"{idle.Filter} {string.Join(",", idle.Filters)}");
        idle.InternalBufferSize = 10;
        Console.WriteLine(idle.InternalBufferSize);
        try { idle.NotifyFilter = (NotifyFilters)1024; } catch (ArgumentException e) { Console.WriteLine(e.Message); }
        try { new FileSystemWatcher(Path.Combine(root, "missing")); } catch (ArgumentException e) { Console.WriteLine(e.Message.Replace(root, "ROOT") + " " + e.ParamName); }
        try { new FileSystemWatcher(""); } catch (ArgumentException e) { Console.WriteLine(e.Message + " " + e.ParamName); }
        try { idle.Path = Path.Combine(root, "missing"); } catch (ArgumentException e) { Console.WriteLine(e.Message.Replace(root, "ROOT") + " " + e.ParamName); }
        idle.Dispose();

        using var watcher = new FileSystemWatcher(root) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName };
        var events = new List<string>();
        var gate = new object();
        void Record(string what)
        {
            if (what.StartsWith("created sub ", StringComparison.Ordinal)) return;
            lock (gate)
            {
                if (!events.Contains(what))
                {
                    events.Add(what);
                    Monitor.PulseAll(gate);
                }
            }
        }
        watcher.Created += (s, e) => Record($"created {e.Name} {e.ChangeType} {Rel(root, e.FullPath)} {ReferenceEquals(s, watcher)}");
        watcher.Deleted += (s, e) => Record($"deleted {e.Name}");
        watcher.Renamed += (s, e) => Record($"renamed {e.OldName} -> {e.Name} {Rel(root, e.OldFullPath)}");
        watcher.EnableRaisingEvents = true;

        File.WriteAllText(Path.Combine(root, "a.txt"), "x");
        WaitFor(events, gate, "created a.txt ");
        File.Move(Path.Combine(root, "a.txt"), Path.Combine(root, "b.txt"));
        WaitFor(events, gate, "renamed a.txt -> b.txt ");
        File.WriteAllText(Path.Combine(root, "sub", "c.log"), "y");
        WaitFor(events, gate, $"created sub{Path.DirectorySeparatorChar}c.log ");
        File.Delete(Path.Combine(root, "b.txt"));
        WaitFor(events, gate, "deleted b.txt");
        Directory.CreateDirectory(Path.Combine(root, "newdir"));
        WaitFor(events, gate, "created newdir ");
        Thread.Sleep(200); // the new directory gets its watch
        File.WriteAllText(Path.Combine(root, "newdir", "d.txt"), "z");
        WaitFor(events, gate, $"created newdir{Path.DirectorySeparatorChar}d.txt ");
        lock (gate) foreach (var e in events) Console.WriteLine(e);

        if (OperatingSystem.IsMacOS()) Thread.Sleep(150);
        watcher.Filter = "*.txt";
        var waiter = new Thread(() =>
        {
            Thread.Sleep(100);
            File.WriteAllText(Path.Combine(root, "skip.log"), "1");
            File.WriteAllText(Path.Combine(root, "take.txt"), "2");
        });
        watcher.EnableRaisingEvents = false;
        waiter.Start();
        var result = watcher.WaitForChanged(WatcherChangeTypes.Created, 5000);
        waiter.Join();
        Console.WriteLine($"{result.ChangeType} {result.Name} {result.OldName ?? "null"} {result.TimedOut} {watcher.EnableRaisingEvents}");
        var timedOut = watcher.WaitForChanged(WatcherChangeTypes.Deleted, 50);
        Console.WriteLine($"{(int)timedOut.ChangeType} {timedOut.Name ?? "null"} {timedOut.TimedOut}");
    }

    static void WaitFor(List<string> events, object gate, string prefix)
    {
        long deadline = Environment.TickCount64 + 5000;
        lock (gate)
        {
            while (true)
            {
                for (int i = 0; i < events.Count; i++)
                    if (events[i].StartsWith(prefix, StringComparison.Ordinal))
                        return;
                long rem = deadline - Environment.TickCount64;
                if (rem <= 0)
                {
                    Console.WriteLine("timed out waiting for an event");
                    return;
                }
                Monitor.Wait(gate, (int)rem);
            }
        }
    }
}
