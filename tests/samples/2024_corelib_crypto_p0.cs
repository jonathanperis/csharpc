// Regression test for corelib crypto P0 fixes: X.509 GetNameInfo backward-walk parity,
// EC private parameter import/export, RSA/DSA round-trips, SslStream chunked/empty-buffer
// decrypt (no ciphertext aliasing), PBKDF2/IncrementalHash/HashAlgorithm validation order,
// and AES/CryptoStream/HMAC round-trips.
using System;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;

class Program
{
    static async Task Main()
    {
        TestX509NameInfo();
        TestEcRoundTrip();
        TestRsaAndDsa();
        await TestSslStreamChunkedDecrypt();
        TestValidationOrder();
        TestSymmetricAndHmac();
    }

    static string NameInfo(ECDsa key, string subject)
    {
        var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return cert.GetNameInfo(X509NameType.SimpleName, false);
    }

    static void TestX509NameInfo()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string o = NameInfo(ecdsa, "O=First, O=Second, C=US");
        string ouC = NameInfo(ecdsa, "OU=Alpha, OU=Beta, C=US");
        string ouOnly = NameInfo(ecdsa, "OU=Alpha, OU=Beta");
        string e = NameInfo(ecdsa, "E=a@example.com, E=b@example.com, C=US");
        bool ok = OperatingSystem.IsLinux()
            ? o == "Second" && ouC == "Beta" && ouOnly == "" && e == "b@example.com"
            : OperatingSystem.IsWindows()
                ? o == "First" && ouC == "Alpha" && ouOnly == "Alpha" && e == "a@example.com"
                : o.Length > 0 && ouC.Length > 0 && e.Length > 0;
        Console.WriteLine($"x509-nameinfo: {ok}");
    }

    static void TestEcRoundTrip()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        ECParameters named = ecdsa.ExportParameters(includePrivateParameters: true);
        using var importedNamed = ECDsa.Create();
        importedNamed.ImportParameters(named);
        byte[] data = "ec-p0-payload"u8.ToArray();
        byte[] sig1 = importedNamed.SignData(data, HashAlgorithmName.SHA256);
        bool okNamed = ecdsa.VerifyData(data, sig1, HashAlgorithmName.SHA256);

        bool okExplicit = true;
        if (OperatingSystem.IsLinux())
        {
            ECParameters expl = ecdsa.ExportExplicitParameters(includePrivateParameters: true);
            using var importedExpl = ECDsa.Create();
            importedExpl.ImportParameters(expl);
            byte[] sig2 = importedExpl.SignData(data, HashAlgorithmName.SHA256);
            okExplicit = ecdsa.VerifyData(data, sig2, HashAlgorithmName.SHA256);
        }
        Console.WriteLine($"ec: {okNamed} {okExplicit}");
    }

    static void TestRsaAndDsa()
    {
        using var rsa = RSA.Create(2048);
        byte[] pkcs8 = rsa.ExportPkcs8PrivateKey();
        byte[] spki = rsa.ExportSubjectPublicKeyInfo();
        using var rsaPriv = RSA.Create();
        rsaPriv.ImportPkcs8PrivateKey(pkcs8, out int readPriv);
        using var rsaPub = RSA.Create();
        rsaPub.ImportSubjectPublicKeyInfo(spki, out int readPub);

        byte[] pt = "rsa-p0-secret"u8.ToArray();
        byte[] ctOaep = rsaPub.Encrypt(pt, RSAEncryptionPadding.OaepSHA256);
        byte[] rtOaep = rsaPriv.Decrypt(ctOaep, RSAEncryptionPadding.OaepSHA256);
        byte[] ctPkcs1 = rsaPub.Encrypt(pt, RSAEncryptionPadding.Pkcs1);
        byte[] rtPkcs1 = rsaPriv.Decrypt(ctPkcs1, RSAEncryptionPadding.Pkcs1);
        byte[] sigPss = rsaPriv.SignData(pt, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        bool okPss = rsaPub.VerifyData(pt, sigPss, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        bool okKeys = readPriv == pkcs8.Length && readPub == spki.Length
            && pt.AsSpan().SequenceEqual(rtOaep) && pt.AsSpan().SequenceEqual(rtPkcs1) && okPss;
        Console.WriteLine($"rsa: {okKeys}");

        bool dsaOk = true;
        if (OperatingSystem.IsLinux())
        {
            using var dsa = DSA.Create(1024);
            byte[] msg = "dsa-p0-check"u8.ToArray();
            byte[] sig = dsa.SignData(msg, HashAlgorithmName.SHA256);
            DSAParameters p = dsa.ExportParameters(includePrivateParameters: true);
            using var dsa2 = DSA.Create();
            dsa2.ImportParameters(p);
            dsaOk = dsa2.VerifyData(msg, sig, HashAlgorithmName.SHA256);
        }
        Console.WriteLine($"dsa: {dsaOk}");
    }

    static async Task TestSslStreamChunkedDecrypt()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=localhost", ecdsa, HashAlgorithmName.SHA256);
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var serverCert = X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx, "pw"), "pw");

        // Send > 2 TLS records (> 32 KiB) and read in tiny 17-byte chunks plus a zero-length read.
        byte[] payload = new byte[40000];
        for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i * 37 + 13);

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        Task serverTask = Task.Run(async () =>
        {
            using TcpClient tcp = await listener.AcceptTcpClientAsync();
            using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(serverCert);
            await ssl.WriteAsync(payload);
            await ssl.FlushAsync();
        });

        byte[] received = new byte[payload.Length];
        int total = 0;
        int emptyRead = 0;
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("localhost");
            emptyRead = ssl.Read(Span<byte>.Empty);
            byte[] chunk = new byte[17];
            while (total < received.Length)
            {
                int n = await ssl.ReadAsync(chunk);
                if (n == 0) break;
                chunk.AsSpan(0, n).CopyTo(received.AsSpan(total));
                total += n;
            }
        }
        await serverTask;
        listener.Stop();
        Console.WriteLine($"ssl-chunked: {emptyRead} {total == payload.Length} {payload.AsSpan().SequenceEqual(received)}");
    }

    static string CatchType(Action action)
    {
        try { action(); return "OK"; }
        catch (Exception e) { return e.GetType().Name + ":" + ((e as ArgumentException)?.ParamName ?? ""); }
    }

    static void TestValidationOrder()
    {
        Console.WriteLine($"pbkdf2-empty-null: {CatchType(() => Rfc2898DeriveBytes.Pbkdf2("pw"u8, "s"u8, Span<byte>.Empty, 1, default))}");
        Console.WriteLine($"pbkdf2-empty-empty: {CatchType(() => Rfc2898DeriveBytes.Pbkdf2("pw"u8, "s"u8, Span<byte>.Empty, 1, new HashAlgorithmName("")))}");
        Console.WriteLine($"pbkdf2-empty-bogus: {CatchType(() => Rfc2898DeriveBytes.Pbkdf2("pw"u8, "s"u8, Span<byte>.Empty, 1, new HashAlgorithmName("BOGUS")))}");
        Console.WriteLine($"pbkdf2-char-iter0: {CatchType(() => Rfc2898DeriveBytes.Pbkdf2("pw".AsSpan(), "s"u8, 0, default, 16))}");
        Console.WriteLine($"pbkdf2-char-outneg: {CatchType(() => Rfc2898DeriveBytes.Pbkdf2("pw".AsSpan(), "s"u8, 1, default, -1))}");
        Console.WriteLine($"pbkdf2-char-null: {CatchType(() => Rfc2898DeriveBytes.Pbkdf2("pw".AsSpan(), "s"u8, 1, default, 16))}");
        Console.WriteLine($"inc-null: {CatchType(() => IncrementalHash.CreateHash(default))}");
        Console.WriteLine($"inc-empty: {CatchType(() => IncrementalHash.CreateHash(new HashAlgorithmName("")))}");
        Console.WriteLine($"hash-tb-disp-null: {CatchType(() => { var h = SHA256.Create(); h.Dispose(); h.TransformBlock(null!, 0, 0, null, 0); })}");
        Console.WriteLine($"hash-tb-neg-off: {CatchType(() => { using var h = SHA256.Create(); h.TransformBlock(new byte[4], -1, 1, null, 0); })}");
        Console.WriteLine($"hash-tb-oob-out: {CatchType(() => { using var h = SHA256.Create(); h.TransformBlock(new byte[4], 0, 4, new byte[2], 0); })}");
        Console.WriteLine($"hash-tfb-disp-null: {CatchType(() => { var h = SHA256.Create(); h.Dispose(); h.TransformFinalBlock(null!, 0, 0); })}");
    }

    static void TestSymmetricAndHmac()
    {
        using var aes = Aes.Create();
        aes.GenerateKey();
        aes.GenerateIV();
        byte[] pt = "aes-cryptostream-p0-data-0123456789abcdef"u8.ToArray();
        byte[] ct = aes.EncryptCbc(pt, aes.IV);
        byte[] rt = aes.DecryptCbc(ct, aes.IV);

        using var ms = new MemoryStream();
        using (var cs = new CryptoStream(ms, aes.CreateEncryptor(), CryptoStreamMode.Write))
            cs.Write(pt, 0, pt.Length);
        byte[] csCt = ms.ToArray();
        using var ms2 = new MemoryStream(csCt);
        using var cs2 = new CryptoStream(ms2, aes.CreateDecryptor(), CryptoStreamMode.Read);
        using var outMs = new MemoryStream();
        cs2.CopyTo(outMs);

        byte[] shortDst = new byte[4];
        bool shortOk = !HMACSHA256.TryHashData("k"u8, "m"u8, shortDst, out int written) && written == 0;
        string shortEx = CatchType(() => HMACSHA256.HashData("k"u8, "m"u8, shortDst));

        Console.WriteLine($"sym: {pt.AsSpan().SequenceEqual(rt)} {pt.AsSpan().SequenceEqual(outMs.ToArray())} {shortOk} {shortEx}");
    }
}
