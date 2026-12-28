// CoreLib security & bounds contracts: EqualityComparer<T>.Create null checks and
// NotSupportedException on null getHashCode, ResourceReader corrupt header and offset
// validation, and Dictionary<string, int> randomized hash fallback check.
using System;
using System.Collections.Generic;
using System.IO;
using System.Resources;

// 1. EqualityComparer<T>.Create(null, ...) throws ArgumentNullException; null getHashCode throws NotSupportedException.
try
{
    _ = EqualityComparer<int>.Create(null!, x => x);
    Console.WriteLine("FAIL: Create(null) did not throw");
}
catch (ArgumentNullException e)
{
    Console.WriteLine($"Create(null): {e.ParamName}");
}

var noHash = EqualityComparer<int>.Create((a, b) => a == b, null);
Console.WriteLine($"noHash Equals(2,2): {noHash.Equals(2, 2)}");
try
{
    _ = noHash.GetHashCode(2);
    Console.WriteLine("FAIL: GetHashCode(null hash) did not throw");
}
catch (NotSupportedException)
{
    Console.WriteLine("noHash GetHashCode threw NotSupportedException");
}

// 2. Corrupt .resources header with inflated typeCount must throw BadImageFormatException without OOM.
{
    using var ms = new MemoryStream();
    using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
    {
        bw.Write(unchecked((int)0xBEEFCACE)); // magic
        bw.Write(2); // manager version (>= 2 skips header bytes instead of reading two type strings)
        bw.Write(0); // skip
        bw.Write(2); // version
        bw.Write(0); // resources
        bw.Write(100_000_000); // bogus typeCount
    }
    ms.Position = 0;
    try
    {
        using var rr = new ResourceReader(ms);
        Console.WriteLine("FAIL: corrupt typeCount accepted");
    }
    catch (BadImageFormatException)
    {
        Console.WriteLine("corrupt typeCount rejected");
    }
}

// 3. Corrupt .resources header with inflated resource count must throw BadImageFormatException without OOM.
{
    using var ms = new MemoryStream();
    using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
    {
        bw.Write(unchecked((int)0xBEEFCACE));
        bw.Write(2); // manager version
        bw.Write(0); // skip
        bw.Write(2); // version
        bw.Write(100_000_000); // bogus resources
        bw.Write(0); // typeCount
    }
    ms.Position = 0;
    try
    {
        using var rr = new ResourceReader(ms);
        Console.WriteLine("FAIL: corrupt resources accepted");
    }
    catch (BadImageFormatException)
    {
        Console.WriteLine("corrupt resources rejected");
    }
}

// 4. Corrupt .resources data offset inside Enumerator.Value must throw FormatException.
{
    using var ms = new MemoryStream();
    using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
    {
        bw.Write(unchecked((int)0xBEEFCACE));
        bw.Write(2); // manager version
        bw.Write(0); // skip
        bw.Write(2); // version
        bw.Write(1); // resources
        bw.Write(0); // typeCount
        while ((ms.Position & 7) != 0) bw.Write((byte)'P');
        bw.Write(0); // hash
        bw.Write(0); // name pos
        long dataOffsetPos = ms.Position;
        bw.Write(0); // dataSectionOffset placeholder
        long nameSection = ms.Position;
        byte[] nameBytes = System.Text.Encoding.Unicode.GetBytes("k");
        bw.Write((byte)nameBytes.Length);
        bw.Write(nameBytes);
        bw.Write(999999); // bogus dataOffset past EOF
        long endPos = ms.Position;
        ms.Position = dataOffsetPos;
        bw.Write((int)endPos);
    }
    ms.Position = 0;
    using var rr = new ResourceReader(ms);
    var e = rr.GetEnumerator();
    e.MoveNext();
    try
    {
        _ = e.Value;
        Console.WriteLine("FAIL: corrupt dataOffset accepted");
    }
    catch (FormatException)
    {
        Console.WriteLine("corrupt dataOffset rejected");
    }
}

// 5. Large string Dictionary/HashSet exercise RandomizedStringEqualityComparer fallback without errors.
var dict = new Dictionary<string, int>(StringComparer.Ordinal);
var dictIc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
var set = new HashSet<string>(StringComparer.Ordinal);
for (int i = 0; i < 200; i++)
{
    string key = $"key_{i}";
    dict[key] = i;
    dictIc[key] = i;
    set.Add(key);
}
Console.WriteLine($"dict ok: {dict.Count == 200 && dict["key_199"] == 199 && dictIc["KEY_199"] == 199 && set.Count == 200 && set.Contains("key_0")}");
