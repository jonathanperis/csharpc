// .NET 11's Process.Run and Process.RunAndCaptureText from the framework's IL: the exit status, captured text and a
// timeout. It runs sh, so it is a Unix program (tests/platform-skips.txt).
using System;
using System.Diagnostics;

var status = Process.Run("/bin/sh", ["-c", "exit 4"]);
Console.WriteLine($"run: exit {status.ExitCode}, canceled {status.Canceled}, signal {status.Signal?.ToString() ?? "none"}");

var killed = Process.Run("/bin/sh", ["-c", "kill -KILL $$"]);
Console.WriteLine($"killed: exit {killed.ExitCode}, signal {killed.Signal?.ToString() ?? "none"}");

var text = Process.RunAndCaptureText("/bin/sh", ["-c", "echo out; echo err 1>&2; echo more; exit 2"]);
Console.WriteLine($"captured: [{text.StandardOutput.Replace('\n', '|')}] [{text.StandardError.Replace('\n', '|')}] exit {text.ExitStatus.ExitCode}");

var timedOut = Process.Run("/bin/sleep", ["30"], timeout: TimeSpan.FromMilliseconds(100));
Console.WriteLine($"timeout: canceled {timedOut.Canceled}, signal {timedOut.Signal?.ToString() ?? "none"}");

var asyncText = await Process.RunAndCaptureTextAsync("/bin/sh", ["-c", "printf 'a\\nb'"]);
Console.WriteLine($"async captured: [{asyncText.StandardOutput.Replace('\n', '|')}] exit {asyncText.ExitStatus.ExitCode}");
var asyncStatus = await Process.RunAsync("/bin/sh", ["-c", "exit 9"], silent: true);
Console.WriteLine($"async run: exit {asyncStatus.ExitCode}");
