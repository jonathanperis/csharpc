// Process.GetCurrentProcess and GetProcessById/GetProcessesByName from the framework's IL (#102): the properties .NET
// reads from /proc (Linux) and libproc (macOS), compared rather than printed where they depend on the machine.
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

using var current = Process.GetCurrentProcess();
using var byId = Process.GetProcessById(Environment.ProcessId);
Console.WriteLine($"id: {current.Id == Environment.ProcessId}, by id: {byId.Id == current.Id}");
Console.WriteLine($"name: {current.ProcessName == Path.GetFileNameWithoutExtension(Environment.ProcessPath)}, by id: {byId.ProcessName == current.ProcessName}");
Console.WriteLine($"machine: {current.MachineName}, has exited: {current.HasExited}, responding: {current.Responding}");
Console.WriteLine($"start time: {current.StartTime <= DateTime.Now && current.StartTime > DateTime.Now.AddHours(-1)}, same by id: {byId.StartTime == current.StartTime}");
// Each property reads the times again: the user time first, so the later total cannot be behind it.
var userTime = current.UserProcessorTime;
Console.WriteLine($"cpu: {current.TotalProcessorTime >= userTime && userTime >= TimeSpan.Zero}");
Console.WriteLine($"memory: {current.WorkingSet64 > 0}, peak: {current.PeakWorkingSet64 >= current.WorkingSet64 || current.PeakWorkingSet64 == 0}, virtual: {current.VirtualMemorySize64 > 0}");
Console.WriteLine($"threads: {current.Threads.Count > 0}, modules: {current.Modules.Count > 0}, main module: {current.MainModule!.FileName == Environment.ProcessPath}");
Console.WriteLine($"session: {current.SessionId == byId.SessionId}, priority: {current.BasePriority == byId.BasePriority}");
Console.WriteLine($"window: [{current.MainWindowTitle}] {current.MainWindowHandle}");
Console.WriteLine($"to string: {current.ToString() == $"System.Diagnostics.Process ({current.ProcessName})"}");

var byName = Process.GetProcessesByName(current.ProcessName);
Console.WriteLine($"by name has this one: {byName.Any(p => p.Id == current.Id)}");
foreach (var p in byName) p.Dispose();
Console.WriteLine($"by an unknown name: {Process.GetProcessesByName("csharpc-no-such-process-name").Length}");

try { _ = current.ExitCode; }
catch (InvalidOperationException e) { Console.WriteLine("exit code of a running process: " + e.Message); }
try { current.WaitForExit(0); Console.WriteLine("wait 0 on itself: returned"); }
catch (Exception e) { Console.WriteLine("wait 0 on itself: " + e.GetType().Name); }
current.Refresh();
Console.WriteLine($"after refresh: {current.ProcessName == byId.ProcessName}");
