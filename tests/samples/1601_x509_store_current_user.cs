// X509Store without depending on what the machine's stores hold: the current user's personal store opened, a certificate made at
// run time (with its RSA-2048 private key, through a PKCS#12 export as a store needs a persisted key) added, found by thumbprint,
// subject name and validity, read back with its key, removed, and gone again; the machine's root store opened read-only; a store
// opened by a name of its own. On Linux the current user's stores are directories under ~/.dotnet/corefx, on Windows the CryptoAPI
// system stores, on macOS the user's keychain (docs/adr/0022-tls.md): real .NET's behaviour on each is what is recorded there.
// Keys and thumbprints are random, so only facts that do not depend on them are printed. The certificate's name is unique to the run and it
// is removed again in a finally, whatever fails, so the store is left as it was found.
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

string unique = Guid.NewGuid().ToString("N");
using RSA key = RSA.Create(2048);
var req = new CertificateRequest($"CN=csharpc 1601 store test {unique}, O=csharpc", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
using X509Certificate2 ephemeral = req.CreateSelfSigned(new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2045, 1, 1, 0, 0, 0, TimeSpan.Zero));
using X509Certificate2 cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx, "pw"), "pw",
    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
string thumb = cert.Thumbprint;
Console.WriteLine($"made: key={cert.HasPrivateKey} thumbprint length={thumb.Length}");

void Try(string label, Action action)
{
    try { action(); }
    catch (Exception e) { Console.WriteLine($"{label}: {e.GetType().Name}: {e.Message}"); }
}

try
{
    using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
    {
        Console.WriteLine($"store {store.Name} {store.Location} open={store.IsOpen}");
        store.Open(OpenFlags.ReadWrite);
        Console.WriteLine($"opened: open={store.IsOpen} handle={store.StoreHandle != IntPtr.Zero}");
        int Found() => store.Certificates.Find(X509FindType.FindByThumbprint, thumb, false).Count;
        Console.WriteLine($"before add: {Found()}");
        Try("add", () =>
        {
            store.Add(cert);
            store.Add(cert); // a second add of the same certificate is not a second entry
            Console.WriteLine($"after add: {Found()}");
            X509Certificate2Collection bySubject = store.Certificates.Find(X509FindType.FindBySubjectName, unique, false);
            Console.WriteLine($"by subject: {bySubject.Count} same={bySubject.Count == 1 && bySubject[0].Thumbprint == thumb}");
            Console.WriteLine($"valid only (self-signed, untrusted): {store.Certificates.Find(X509FindType.FindByThumbprint, thumb, true).Count}");
            Console.WriteLine($"by time: {store.Certificates.Find(X509FindType.FindByTimeValid, new DateTime(2030, 1, 1), false).Find(X509FindType.FindByThumbprint, thumb, false).Count}");
            X509Certificate2 back = store.Certificates.Find(X509FindType.FindByThumbprint, thumb, false)[0];
            using RSA? rsa = back.GetRSAPrivateKey();
            byte[] data = [1, 2, 3];
            byte[]? sig = rsa?.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            Console.WriteLine($"read back: key={back.HasPrivateKey} signs={sig is not null && cert.GetRSAPublicKey()!.VerifyData(data, sig, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)}");
            foreach (X509Certificate2 c in store.Certificates) c.Dispose();
        });
        Try("remove", () =>
        {
            store.Remove(cert);
            Console.WriteLine($"after remove: {Found()}");
            store.Remove(cert); // removing what isn't there is not an error
            Console.WriteLine($"after second remove: {Found()}");
        });
        store.Close();
        Console.WriteLine($"closed: open={store.IsOpen}");
    }
}
finally
{
    // Whatever happened above, leave the user's store without this run's certificate.
    using var cleanup = new X509Store(StoreName.My, StoreLocation.CurrentUser);
    try { cleanup.Open(OpenFlags.ReadWrite); cleanup.Remove(cert); } catch (CryptographicException) { }
}

using (var store = new X509Store(StoreName.My, StoreLocation.CurrentUser))
{
    Try("closed store add", () => store.Add(cert));
    store.Open(OpenFlags.ReadOnly);
    Try("read-only add", () => store.Add(cert));
    Console.WriteLine($"read-only: {store.Certificates.Find(X509FindType.FindByThumbprint, thumb, false).Count}");
}

using (var root = new X509Store(StoreName.Root, StoreLocation.LocalMachine))
{
    root.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
    X509Certificate2Collection all = root.Certificates;
    Console.WriteLine($"machine root: {root.Name} has certificates={all.Count > 0}");
    foreach (X509Certificate2 c in all) c.Dispose();
}

using (var named = new X509Store("csharpc-" + unique, StoreLocation.CurrentUser))
{
    Console.WriteLine($"named store: {named.Name == "csharpc-" + unique} {named.Location}");
    Try("named open existing only", () => named.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly));
}
Try("machine personal read-write", () =>
{
    using var machine = new X509Store(StoreName.My, StoreLocation.LocalMachine);
    machine.Open(OpenFlags.ReadWrite);
    Console.WriteLine($"machine personal: open={machine.IsOpen}");
});
