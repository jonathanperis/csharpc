// Process start/wait throughput (#102): start a shell that exits with a code and wait for it, then a child whose redirected
// output is read to the end (what csharpc's own Process could also run, so both can be compared). Prints a checksum.
using System.Diagnostics;

const int Starts = 400;
long checksum = 0;
for (int i = 0; i < Starts; i++)
{
    using var process = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", "exit " + (i % 7)]))!;
    process.WaitForExit();
    checksum += process.ExitCode;
}
for (int i = 0; i < Starts; i++)
{
    using var process = Process.Start(new ProcessStartInfo("/bin/echo", ["line", i.ToString()]) { RedirectStandardOutput = true })!;
    checksum += process.StandardOutput.ReadToEnd().Length;
    process.WaitForExit();
}
Console.WriteLine($"checksum {checksum}");
