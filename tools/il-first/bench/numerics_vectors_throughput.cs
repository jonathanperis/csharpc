// System.Numerics Vector2/3/4 throughput, behind docs/il-first/System.Numerics.Vectors.md (tools/il-first/ab.sh, measure-aot.sh): the
// members the corelib shadows had (Dot, Length, Normalize, Cross, Lerp, Clamp, Distance, Reflect, Min/Max, operators), so the IL route,
// the shadows and NativeAOT run the same program. Prints checksums (as bits, so every rounding difference shows).
using System;
using System.Numerics;

var a = new Vector3[4096];
var b = new Vector4[4096];
for (int i = 0; i < a.Length; i++)
{
    a[i] = new Vector3(i * 0.013f - 6, (i % 17) * 0.29f + 0.5f, (i % 31) * -0.11f + 1);
    b[i] = new Vector4((i % 13) * 0.07f, (i % 7) * -0.3f, 0.25f, i * 0.001f + 1);
}
var acc3 = Vector3.Zero;
var acc4 = Vector4.Zero;
var acc2 = Vector2.Zero;
float s = 0;
for (int round = 0; round < 3000; round++)
{
    for (int i = 1; i < a.Length; i++)
    {
        var p = a[i];
        var q = a[i - 1];
        var n = Vector3.Normalize(Vector3.Cross(p, q) + Vector3.UnitY);
        s += Vector3.Dot(n, p) * 1e-3f + Vector3.Distance(p, q) * 1e-6f;
        acc3 = Vector3.Lerp(acc3, Vector3.Reflect(p, n), 0.01f);
        var w = b[i] * 0.5f + b[i - 1];
        acc4 += Vector4.Normalize(Vector4.Max(w, Vector4.Min(b[i], new Vector4(0.5f))));
        s += w.Length() * 1e-6f + Vector4.Dot(w, b[i]) * 1e-6f;
        var v2 = new Vector2(p.X, p.Z);
        acc2 += Vector2.Normalize(v2 + Vector2.One) * Vector2.Distance(v2, Vector2.UnitX) * 1e-3f;
        a[i] = Vector3.Clamp(p + n * 0.001f, new Vector3(-50), new Vector3(50));
    }
}
static string B(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8");
Console.WriteLine($"{B(s)} {B(acc3.X)} {B(acc3.Y)} {B(acc3.Z)} {B(acc4.X)} {B(acc4.W)} {B(acc2.X)} {B(acc2.Y)}");
