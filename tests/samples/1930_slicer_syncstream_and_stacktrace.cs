using System;
using System.IO;
using System.Text;

// Regression for #870:
// 1. Stream.Synchronized(...).BeginRead/BeginWrite calls Stream.HasOverriddenBeginEndRead/Write,
//    which must not leak CoreCLR's MethodTable/MethodTableAuxiliaryData.
// 2. Hosted char.ConvertToUtf32_ThrowInvalidArgs preserves [StackTraceHidden].
class Program
{
    private sealed class CustomBeginEndStream : MemoryStream
    {
        public int CustomReads;
        public int CustomWrites;

        public override IAsyncResult BeginRead(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state)
        {
            CustomReads++;
            return base.BeginRead(buffer, offset, count, callback, state);
        }

        public override IAsyncResult BeginWrite(byte[] buffer, int offset, int count, AsyncCallback? callback, object? state)
        {
            CustomWrites++;
            return base.BeginWrite(buffer, offset, count, callback, state);
        }
    }

    static void Main()
    {
        // Default MemoryStream wrapped in Stream.Synchronized
        using (var ms = new MemoryStream())
        using (var sync = Stream.Synchronized(ms))
        {
            byte[] payload = Encoding.UTF8.GetBytes("hello-sync-stream");
            IAsyncResult wr = sync.BeginWrite(payload, 0, payload.Length, null, null);
            sync.EndWrite(wr);
            sync.Position = 0;

            byte[] buf = new byte[payload.Length];
            IAsyncResult rd = sync.BeginRead(buf, 0, buf.Length, null, null);
            int n = sync.EndRead(rd);
            Console.WriteLine($"default: n={n} text={Encoding.UTF8.GetString(buf, 0, n)}");
        }

        // Derived stream overriding BeginRead/BeginWrite wrapped in Stream.Synchronized
        using (var custom = new CustomBeginEndStream())
        using (var sync = Stream.Synchronized(custom))
        {
            byte[] payload = Encoding.UTF8.GetBytes("custom-override");
            IAsyncResult wr = sync.BeginWrite(payload, 0, payload.Length, null, null);
            sync.EndWrite(wr);
            sync.Position = 0;

            byte[] buf = new byte[payload.Length];
            IAsyncResult rd = sync.BeginRead(buf, 0, buf.Length, null, null);
            int n = sync.EndRead(rd);
            Console.WriteLine($"custom: n={n} text={Encoding.UTF8.GetString(buf, 0, n)} writes={custom.CustomWrites} reads={custom.CustomReads}");
        }

        // Hosted Char.ConvertToUtf32_ThrowInvalidArgs carries [StackTraceHidden]
        try
        {
            _ = char.ConvertToUtf32('a', 'b');
        }
        catch (ArgumentOutOfRangeException ex)
        {
            bool hidden = !(ex.StackTrace ?? "").Contains("ConvertToUtf32_ThrowInvalidArgs", StringComparison.Ordinal);
            Console.WriteLine($"char_throw_hidden: {hidden}");
        }
    }
}
