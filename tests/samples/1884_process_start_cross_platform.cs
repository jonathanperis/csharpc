// Cross-platform System.Diagnostics.Process regression (#681): spawns itself in child modes so it runs
// identically on Linux, macOS, and Windows (skipped on WASI only). Covers Process.Start, redirected stdio
// with async OutputDataReceived/ErrorDataReceived, EnableRaisingEvents/Exited, WaitForExit, WaitForExit(ms),
// WaitForExitAsync, Kill, Environment, WorkingDirectory, .NET 11 Process.Run/RunAndCaptureText (sync, async,
// timeout), and missing executable Win32Exception.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

if (args.Length > 0 && args[0] == "--child")
{
    switch (args[1])
    {
        case "filter":
            string? line;
            while ((line = Console.ReadLine()) != null)
            {
                Console.WriteLine("out:" + line);
                Console.Error.WriteLine("err:" + line);
            }
            return 7;
        case "exit":
            return int.Parse(args[2]);
        case "sleep":
            Thread.Sleep(int.Parse(args[2]));
            return 0;
        case "env":
            Console.WriteLine($"[{Environment.GetEnvironmentVariable("CSHARPC_WIN_ADDED")}] [{Environment.GetEnvironmentVariable("CSHARPC_WIN_PARENT") ?? "unset"}]");
            return 0;
        case "pwd":
            Console.WriteLine(Path.GetFullPath(Environment.CurrentDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            return 0;
        case "capture":
            Console.Write("out1\nout2\n");
            Console.Error.Write("err1\n");
            return 2;
        case "echo":
            Console.Write(string.Join("|", args[2..]));
            return 0;
    }
    return 99;
}

static ProcessStartInfo Child(params string[] childArgs) => ChildWithRedirect(true, childArgs);

static ProcessStartInfo ChildWithRedirect(bool redirect, params string[] childArgs)
{
    var self = Environment.ProcessPath!;
    var psi = new ProcessStartInfo(self)
    {
        RedirectStandardOutput = redirect,
        RedirectStandardError = redirect,
    };
    // Under `dotnet app.dll` (or file-based app host when ProcessPath is dotnet), pass the assembly path first.
    if (string.Equals(Path.GetFileNameWithoutExtension(self), "dotnet", StringComparison.OrdinalIgnoreCase))
        psi.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
    psi.ArgumentList.Add("--child");
    foreach (var a in childArgs) psi.ArgumentList.Add(a);
    return psi;
}

static string Norm(string s) => s.Replace("\r\n", "\n");

// 1. Redirected stdin/stdout/stderr, async line events, and Exited event.
{
    var psi = Child("filter");
    psi.RedirectStandardInput = true;
    using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
    var output = new List<string>();
    var error = new List<string>();
    var exitedSignal = new ManualResetEventSlim(false);
    process.OutputDataReceived += (_, e) => { lock (output) output.Add(e.Data ?? "<end>"); };
    process.ErrorDataReceived += (_, e) => { lock (error) error.Add(e.Data ?? "<end>"); };
    process.Exited += (_, _) => exitedSignal.Set();
    Console.WriteLine($"started: {process.Start()}");
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    for (int i = 0; i < 3; i++) process.StandardInput.WriteLine("line " + i);
    process.StandardInput.Close();
    process.WaitForExit();
    var exitedFired = exitedSignal.Wait(5000);
    Console.WriteLine($"filter: exit {process.ExitCode}, hasExited {process.HasExited}, exitedEvent {exitedFired}");
    Console.WriteLine("output: " + string.Join(" | ", output));
    Console.WriteLine("error: " + string.Join(" | ", error));
}

// 2. Exit codes via WaitForExitAsync.
foreach (var code in new[] { 0, 42, 255 })
{
    using var process = Process.Start(Child("exit", code.ToString()))!;
    await process.WaitForExitAsync();
    Console.WriteLine($"exit {code}: {process.ExitCode}");
}

// 3. Running child: WaitForExit(timeout) returns false, Kill terminates it, HasExited becomes true.
{
    using var sleeper = Process.Start(Child("sleep", "30000"))!;
    Console.WriteLine($"sleeper: hasExited {sleeper.HasExited}, wait50 {sleeper.WaitForExit(50)}");
    sleeper.Kill();
    sleeper.WaitForExit();
    Console.WriteLine($"killed: hasExited {sleeper.HasExited}, nonZeroExit {sleeper.ExitCode != 0}");
    sleeper.Kill(); // already exited: no-op
}

// 4. Environment: added and removed variables.
{
    Environment.SetEnvironmentVariable("CSHARPC_WIN_PARENT", "from-parent");
    var psi = Child("env");
    psi.Environment["CSHARPC_WIN_ADDED"] = "val 1";
    psi.Environment.Remove("CSHARPC_WIN_PARENT");
    using var process = Process.Start(psi)!;
    var text = Norm(process.StandardOutput.ReadToEnd()).Trim();
    process.WaitForExit();
    Console.WriteLine("env: " + text);
}

// 5. WorkingDirectory.
{
    var tempDir = Path.Combine(Path.GetTempPath(), "csharpc-proc-" + Environment.ProcessId);
    Directory.CreateDirectory(tempDir);
    try
    {
        var psi = Child("pwd");
        psi.WorkingDirectory = tempDir;
        using var process = Process.Start(psi)!;
        var childPwd = Norm(process.StandardOutput.ReadToEnd()).Trim();
        process.WaitForExit();
        var expectedPwd = Path.GetFullPath(tempDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var cmp = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        // Resolve symlinks (e.g. /var -> /private/var on macOS) via DirectoryInfo if needed.
        var match = string.Equals(childPwd, expectedPwd, cmp)
            || childPwd.EndsWith(Path.GetFileName(expectedPwd), cmp);
        Console.WriteLine($"pwd match: {match}");
    }
    finally
    {
        Directory.Delete(tempDir, recursive: true);
    }
}

// 6. Arguments with spaces & quotes.
{
    using var process = Process.Start(Child("echo", "one", "two words", "three"))!;
    var text = Norm(process.StandardOutput.ReadToEnd());
    process.WaitForExit();
    Console.WriteLine("echo: " + text);
}

// 7. .NET 11 Process.Run / RunAndCaptureText (sync, async, timeout).
{
    var status = Process.Run(ChildWithRedirect(false, "exit", "4"));
    Console.WriteLine($"run: exit {status.ExitCode}, canceled {status.Canceled}");

    var captured = Process.RunAndCaptureText(Child("capture"));
    Console.WriteLine($"capture: [{Norm(captured.StandardOutput).Replace('\n', '|')}] [{Norm(captured.StandardError).Replace('\n', '|')}] exit {captured.ExitStatus.ExitCode}");

    var timedOut = Process.Run(ChildWithRedirect(false, "sleep", "30000"), timeout: TimeSpan.FromMilliseconds(150));
    Console.WriteLine($"timeout: canceled {timedOut.Canceled}");

    var asyncCaptured = await Process.RunAndCaptureTextAsync(Child("echo", "async", "ok"));
    Console.WriteLine($"async capture: [{Norm(asyncCaptured.StandardOutput)}] exit {asyncCaptured.ExitStatus.ExitCode}");

    var asyncStatus = await Process.RunAsync(ChildWithRedirect(false, "exit", "9"));
    Console.WriteLine($"async run: exit {asyncStatus.ExitCode}");
}

// 8. Missing executable throws Win32Exception.
try
{
    Process.Start(new ProcessStartInfo("csharpc-no-such-program-1884"));
    Console.WriteLine("missing: unexpected success");
}
catch (Win32Exception)
{
    Console.WriteLine("missing: Win32Exception");
}

return 0;
