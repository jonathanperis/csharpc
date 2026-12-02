// Process.Start from the framework's IL (#102): redirected standard input, output and error with the asynchronous
// OutputDataReceived/ErrorDataReceived events, the Exited event, exit codes (128 + the signal for a killed child),
// Kill, the child's environment, a command line in ProcessStartInfo.Arguments split as .NET splits it on Unix,
// the working directory and a program that does not exist. It runs sh, so it is a Unix program (tests/platform-skips.txt).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

static ProcessStartInfo Shell(string script)
{
    var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true, RedirectStandardError = true };
    info.ArgumentList.Add("-c");
    info.ArgumentList.Add(script);
    return info;
}

// Standard input to a filter, the events for both outputs, the Exited event.
var filter = Shell("while read line; do echo \"out:$line\"; echo \"err:$line\" 1>&2; done; exit 7");
filter.RedirectStandardInput = true;
using (var process = new Process { StartInfo = filter, EnableRaisingEvents = true })
{
    var output = new List<string>();
    var error = new List<string>();
    var exited = false;
    process.OutputDataReceived += (_, e) => { lock (output) output.Add(e.Data ?? "<end>"); };
    process.ErrorDataReceived += (_, e) => { lock (error) error.Add(e.Data ?? "<end>"); };
    process.Exited += (_, _) => exited = true;
    Console.WriteLine($"started: {process.Start()}");
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    for (int i = 0; i < 3; i++) process.StandardInput.WriteLine("line " + i);
    process.StandardInput.Close();
    process.WaitForExit();
    Console.WriteLine($"exit {process.ExitCode}, has exited {process.HasExited}, exited event {exited}");
    Console.WriteLine("output: " + string.Join(" | ", output));
    Console.WriteLine("error: " + string.Join(" | ", error));
    try { process.StandardOutput.ReadToEnd(); }
    catch (InvalidOperationException e) { Console.WriteLine("sync read after async: " + e.Message); }
}

// Exit codes, a killed child.
foreach (var script in new[] { "exit 0", "exit 42", "kill -TERM $$", "exit 255" })
{
    using var process = Process.Start(Shell(script))!;
    process.WaitForExit();
    Console.WriteLine($"{script}: {process.ExitCode}");
}

using (var sleeper = Process.Start(new ProcessStartInfo("/bin/sleep", "30"))!)
{
    Console.WriteLine($"sleeping, has exited: {sleeper.HasExited}, wait 50 ms: {sleeper.WaitForExit(50)}");
    sleeper.Kill();
    sleeper.WaitForExit();
    Console.WriteLine($"killed: {sleeper.ExitCode}");
    sleeper.Kill(); // an exited process: nothing to do
    try { _ = sleeper.ProcessName; }
    catch (InvalidOperationException e) { Console.WriteLine("name after exit: " + e.Message.Replace(sleeper.Id.ToString(), "<pid>")); }
}

// The environment: set, changed, removed.
Environment.SetEnvironmentVariable("CSHARPC_PARENT_ONLY", "parent");
var env = Shell("echo \"[$CSHARPC_ADDED] [$CSHARPC_PARENT_ONLY] [${CSHARPC_REMOVED-unset}]\"");
env.Environment["CSHARPC_ADDED"] = "a=b c";
env.Environment.Remove("CSHARPC_PARENT_ONLY");
env.EnvironmentVariables["CSHARPC_REMOVED"] = null;
using (var process = Process.Start(env)!)
{
    Console.WriteLine("environment: " + process.StandardOutput.ReadToEnd().Trim());
    process.WaitForExit();
}

// A command line: quotes group words, backslashes escape quotes, as on .NET's Unix ParseArgumentsIntoList.
var line = new ProcessStartInfo("/bin/sh", "-c \"for a in \\\"$@\\\"; do echo \\\"[$a]\\\"; done\" sh one \"two words\" 'single' \"with \\\"quote\\\"\" back\\\\slash") { RedirectStandardOutput = true };
using (var process = Process.Start(line)!)
{
    Console.WriteLine("arguments: " + process.StandardOutput.ReadToEnd().Replace('\n', ' ').Trim());
    process.WaitForExit();
}

// The working directory, and one that does not exist.
var pwd = Shell("pwd");
pwd.WorkingDirectory = "/";
using (var process = Process.Start(pwd)!)
{
    Console.WriteLine("working directory: " + process.StandardOutput.ReadToEnd().Trim());
    process.WaitForExit();
}
pwd.WorkingDirectory = "/csharpc-no-such-directory";
try { Process.Start(pwd); }
catch (Win32Exception e) { Console.WriteLine($"bad directory: {e.NativeErrorCode} {e.Message}"); }

// A program that does not exist, on PATH and by path.
foreach (var name in new[] { "csharpc-no-such-program", "/csharpc/no/such/program" })
{
    try { Process.Start(new ProcessStartInfo(name) { WorkingDirectory = "/" }); }
    catch (Win32Exception e) { Console.WriteLine($"{name}: {e.NativeErrorCode} {e.Message}"); }
}

// Output larger than a pipe's buffer, read synchronously while the child writes.
using (var process = Process.Start(Shell("i=0; while [ $i -lt 20000 ]; do echo line$i; i=$((i+1)); done"))!)
{
    var lines = process.StandardOutput.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
    process.WaitForExit();
    Console.WriteLine($"large: {lines.Length} lines, last {lines[^1]}");
}
