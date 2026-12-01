// System.Diagnostics.Process from the framework's IL (#102): start a child with arguments and redirected output, wait, read the exit code.
using System.Diagnostics;

var info = new ProcessStartInfo("/bin/sh") { RedirectStandardOutput = true };
info.ArgumentList.Add("-c");
info.ArgumentList.Add("echo child; exit 3");
using var process = Process.Start(info)!;
Console.Write(process.StandardOutput.ReadToEnd());
process.WaitForExit();
Console.WriteLine($"exit {process.ExitCode}");
