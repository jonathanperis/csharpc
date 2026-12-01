// System.Numerics matrix and quaternion throughput, behind docs/il-first/System.Numerics.Vectors.md (tools/il-first/measure-aot.sh): a
// particle/transform loop over Vector2/3/4, Quaternion and Matrix4x4 (Transform, matrix and quaternion products, Slerp, Lerp). The corelib
// shadows had no matrices or quaternions, so this one compares csharpc with NativeAOT only. Prints checksums (as bits).
using System;
using System.Numerics;

var points = new Vector3[1024];
var velocities = new Vector3[1024];
for (int i = 0; i < points.Length; i++)
{
    points[i] = new Vector3(i * 0.013f - 6, (i % 17) * 0.29f, (i % 31) * -0.11f + 1);
    velocities[i] = new Vector3((i % 7) * 0.031f, -0.017f, (i % 5) * 0.023f);
}
var world = Matrix4x4.CreateScale(1.01f) * Matrix4x4.CreateTranslation(0.1f, -0.2f, 0.3f);
var spin = Quaternion.Normalize(new Quaternion(0.01f, 0.02f, 0.03f, 1));
var orientation = Quaternion.Identity;
var acc3 = Vector3.Zero;
var acc4 = Vector4.Zero;
var acc2 = Vector2.Zero;
float scalar = 0;
for (int frame = 0; frame < 4000; frame++)
{
    var view = Matrix4x4.CreateFromQuaternion(orientation) * world;
    for (int i = 0; i < points.Length; i++)
    {
        var p = points[i] + velocities[i] * 0.016f;
        var n = Vector3.Normalize(Vector3.Cross(p, velocities[i]) + Vector3.UnitY);
        p = Vector3.Lerp(p, Vector3.Transform(p, view), 0.25f);
        scalar += Vector3.Dot(n, p) * 0.001f + p.Length() * 1e-6f;
        acc3 += Vector3.Transform(n, orientation);
        acc4 = Vector4.Lerp(acc4, Vector4.Transform(new Vector4(p, 1), view), 0.01f);
        var q = new Vector2(p.X, p.Z);
        acc2 += Vector2.Normalize(q + Vector2.One) * Vector2.Distance(q, Vector2.UnitX) * 1e-3f;
        points[i] = Vector3.Clamp(p, new Vector3(-50), new Vector3(50));
    }
    orientation = Quaternion.Slerp(orientation, orientation * spin, 0.5f);
    world = Matrix4x4.Lerp(world, world * Matrix4x4.CreateTranslation(0.001f, 0, 0), 0.5f);
}
static string B(float f) => BitConverter.SingleToInt32Bits(f).ToString("X8");
Console.WriteLine($"{B(scalar)} {B(acc3.X)} {B(acc3.Y)} {B(acc3.Z)} {B(acc4.X)} {B(acc4.W)} {B(acc2.X)} {B(acc2.Y)} {B(orientation.W)} {B(world.M41)}");
