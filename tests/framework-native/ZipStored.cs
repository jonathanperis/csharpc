// A zip archive with stored (not deflated) entries: System.IO.Compression compiled from IL, with the CRC-32s computed by the
// native shim (CompressionNative_Crc32). tests/framework-native.sh links it from a directory (--framework-native-path).
using System;
using System.IO;
using System.IO.Compression;
using System.Text;

var ms = new MemoryStream();
var when = new DateTimeOffset(2024, 5, 6, 7, 8, 10, TimeSpan.Zero);
using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
{
    foreach (var (name, text) in new[] { ("a.txt", "hello"), ("dir/b.txt", "stored, not deflated") })
    {
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        entry.LastWriteTime = when;
        using var s = entry.Open();
        s.Write(Encoding.UTF8.GetBytes(text));
    }
}
Console.WriteLine(Convert.ToHexString(ms.ToArray()));
ms.Position = 0;
using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
{
    foreach (var entry in zip.Entries)
    {
        using var reader = new StreamReader(entry.Open());
        Console.WriteLine(entry.FullName + " " + entry.Crc32.ToString("x8") + " " + entry.Length + " " + reader.ReadToEnd());
    }
}
