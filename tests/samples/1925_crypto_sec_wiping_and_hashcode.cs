// Regression test for SecureString/Marshal.ZeroFree* wiping, CryptographicOperations.ZeroMemory,
// RandomNumberGenerator.GetHexString/GetBytes, per-process HashCode, and PBKDF2/HMAC wiping.
using System;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;

class Program
{
    static void Main()
    {
        TestSecureStringAndZeroFree();
        TestZeroMemoryAndRng();
        TestHashCode();
        TestPbkdf2AndHmac();
    }

    static void TestSecureStringAndZeroFree()
    {
        // Grow past initial capacity 8, insert, remove, set, copy, and marshal without allocating strings.
        using var s = new SecureString();
        foreach (char c in "0123456789abcdef") s.AppendChar(c);
        s.InsertAt(0, '!');
        s.RemoveAt(1);
        s.SetAt(s.Length - 1, 'Z');

        IntPtr gUni = Marshal.SecureStringToGlobalAllocUnicode(s);
        string fromGUni = Marshal.PtrToStringUni(gUni)!;
        Marshal.ZeroFreeGlobalAllocUnicode(gUni);

        IntPtr cUni = Marshal.SecureStringToCoTaskMemUnicode(s);
        string fromCUni = Marshal.PtrToStringUni(cUni)!;
        Marshal.ZeroFreeCoTaskMemUnicode(cUni);

        IntPtr bstr = Marshal.SecureStringToBSTR(s);
        string fromBstr = Marshal.PtrToStringBSTR(bstr);
        Marshal.ZeroFreeBSTR(bstr);

        IntPtr gAnsi = Marshal.SecureStringToGlobalAllocAnsi(s);
        string fromGAnsi = Marshal.PtrToStringAnsi(gAnsi)!;
        Marshal.ZeroFreeGlobalAllocAnsi(gAnsi);

        IntPtr cAnsi = Marshal.SecureStringToCoTaskMemAnsi(s);
        string fromCAnsi = Marshal.PtrToStringAnsi(cAnsi)!;
        Marshal.ZeroFreeCoTaskMemAnsi(cAnsi);

        Console.WriteLine($"secure: {s.Length} {fromGUni} {fromGUni == fromCUni && fromCUni == fromBstr && fromBstr == fromGAnsi && fromGAnsi == fromCAnsi}");

        // Empty SecureString round-trip across all 5 marshal/ZeroFree pairs.
        using var empty = new SecureString();
        IntPtr e1 = Marshal.SecureStringToGlobalAllocUnicode(empty);
        IntPtr e2 = Marshal.SecureStringToCoTaskMemUnicode(empty);
        IntPtr e3 = Marshal.SecureStringToBSTR(empty);
        IntPtr e4 = Marshal.SecureStringToGlobalAllocAnsi(empty);
        IntPtr e5 = Marshal.SecureStringToCoTaskMemAnsi(empty);
        bool allEmpty = Marshal.PtrToStringUni(e1) == ""
            && Marshal.PtrToStringUni(e2) == ""
            && Marshal.PtrToStringBSTR(e3) == ""
            && Marshal.PtrToStringAnsi(e4) == ""
            && Marshal.PtrToStringAnsi(e5) == "";
        Marshal.ZeroFreeGlobalAllocUnicode(e1);
        Marshal.ZeroFreeCoTaskMemUnicode(e2);
        Marshal.ZeroFreeBSTR(e3);
        Marshal.ZeroFreeGlobalAllocAnsi(e4);
        Marshal.ZeroFreeCoTaskMemAnsi(e5);
        Marshal.ZeroFreeBSTR(IntPtr.Zero);
        Console.WriteLine($"secure-empty: {allEmpty}");

        using var copy = s.Copy();
        copy.Clear();
        copy.MakeReadOnly();
        bool roThrows = false;
        try { copy.AppendChar('x'); } catch (InvalidOperationException) { roThrows = true; }
        Console.WriteLine($"secure-ro: {copy.Length} {copy.IsReadOnly()} {roThrows}");
    }

    static void TestZeroMemoryAndRng()
    {
        byte[] secret = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10 };
        CryptographicOperations.ZeroMemory(secret);
        bool allZero = true;
        foreach (byte b in secret) if (b != 0) allZero = false;
        CryptographicOperations.ZeroMemory(Span<byte>.Empty);
        Console.WriteLine($"zeromem: {allZero}");

        bool negHexThrows = false;
        try { _ = RandomNumberGenerator.GetHexString(-1); }
        catch (ArgumentOutOfRangeException) { negHexThrows = true; }
        string emptyHex = RandomNumberGenerator.GetHexString(0);
        string upperHex = RandomNumberGenerator.GetHexString(16, lowercase: false);
        string lowerHex = RandomNumberGenerator.GetHexString(16, lowercase: true);
        bool validUpper = upperHex.Length == 16 && IsHex(upperHex, false);
        bool validLower = lowerHex.Length == 16 && IsHex(lowerHex, true);
        Console.WriteLine($"rng-hex: {negHexThrows} {emptyHex.Length == 0} {validUpper} {validLower}");

        byte[] sliceBuf = new byte[12];
        for (int i = 0; i < sliceBuf.Length; i++) sliceBuf[i] = 0xAA;
        using (var rng = RandomNumberGenerator.Create())
            rng.GetBytes(sliceBuf, 2, 8);
        bool guardsIntact = sliceBuf[0] == 0xAA && sliceBuf[1] == 0xAA && sliceBuf[10] == 0xAA && sliceBuf[11] == 0xAA;
        Console.WriteLine($"rng-slice: {guardsIntact}");
    }

    static bool IsHex(string s, bool lower)
    {
        foreach (char c in s)
        {
            bool digit = c >= '0' && c <= '9';
            bool alpha = lower ? (c >= 'a' && c <= 'f') : (c >= 'A' && c <= 'F');
            if (!digit && !alpha) return false;
        }
        return true;
    }

    static void TestHashCode()
    {
        int a1 = HashCode.Combine(10, "alpha", 30);
        int a2 = HashCode.Combine(10, "alpha", 30);
        var h1 = new HashCode();
        h1.Add(10); h1.Add("alpha"); h1.Add(30);
        var h2 = new HashCode();
        h2.AddBytes("hello world"u8);
        var h3 = new HashCode();
        h3.AddBytes("hello world"u8);
        Console.WriteLine($"hashcode: {a1 == a2} {a1 == h1.ToHashCode()} {h2.ToHashCode() == h3.ToHashCode()}");
    }

    static void TestPbkdf2AndHmac()
    {
        // RFC 6070 / standard PBKDF2-HMAC-SHA256 vector.
        byte[] salt = Encoding.UTF8.GetBytes("salt");
        byte[] k1 = Rfc2898DeriveBytes.Pbkdf2("password", salt, 2, HashAlgorithmName.SHA256, 16);
        byte[] k2 = Rfc2898DeriveBytes.Pbkdf2("password".AsSpan(), salt, 2, HashAlgorithmName.SHA256, 16);
        byte[] k3 = new byte[16];
        Rfc2898DeriveBytes.Pbkdf2("password".AsSpan(), salt, k3, 2, HashAlgorithmName.SHA256);
        bool match = k1.AsSpan().SequenceEqual(k2) && k1.AsSpan().SequenceEqual(k3);
        Console.WriteLine($"pbkdf2: {match} {Convert.ToHexString(k1)}");

        byte[] mac = HMACSHA256.HashData(Array.Empty<byte>(), "abc"u8);
        Console.WriteLine($"hmac-empty-key: {Convert.ToHexString(mac)}");
    }
}
