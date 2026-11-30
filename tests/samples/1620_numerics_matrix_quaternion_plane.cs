// System.Numerics' Quaternion, Plane, Matrix3x2 and Matrix4x4 and the vector transforms, served from CoreLib's IL (#451): constructors,
// constants, operators, the static factories without trigonometry (scale, translation, look-at, perspective, orthographic, reflection,
// shadow, from a quaternion; CreateFromYawPitchRoll goes through Vector128.SinCos, not lowered yet), Multiply, Transpose, Invert (and a singular matrix), Determinant, Decompose, Lerp, Slerp, Transform of
// Vector2/3/4 by matrices and quaternions, Equals/GetHashCode and ToString with a culture. Inputs have fractional parts, so the
// products and sums round as .NET's SIMD code does (fused multiply-adds included); the members that call sin/cos print with 5 digits.
using System;
using System.Globalization;
using System.Numerics;

static class Program
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static string R(float f) => f.ToString("R", Inv);
    static string S(Vector2 v) => $"<{R(v.X)} {R(v.Y)}>";
    static string S(Vector3 v) => $"<{R(v.X)} {R(v.Y)} {R(v.Z)}>";
    static string S(Vector4 v) => $"<{R(v.X)} {R(v.Y)} {R(v.Z)} {R(v.W)}>";
    static string S(Quaternion q) => $"[{R(q.X)} {R(q.Y)} {R(q.Z)} {R(q.W)}]";
    static string S(Plane p) => $"({S(p.Normal)} {R(p.D)})";
    static string S(Matrix4x4 m) => $"[{R(m.M11)} {R(m.M12)} {R(m.M13)} {R(m.M14)} | {R(m.M21)} {R(m.M22)} {R(m.M23)} {R(m.M24)} | {R(m.M31)} {R(m.M32)} {R(m.M33)} {R(m.M34)} | {R(m.M41)} {R(m.M42)} {R(m.M43)} {R(m.M44)}]";
    static string S(Matrix3x2 m) => $"[{R(m.M11)} {R(m.M12)} | {R(m.M21)} {R(m.M22)} | {R(m.M31)} {R(m.M32)}]";
    static string F(Quaternion q) => $"[{q.X:F5} {q.Y:F5} {q.Z:F5} {q.W:F5}]";
    static string F(Matrix4x4 m) => $"[{m.M11:F5} {m.M12:F5} {m.M13:F5} {m.M21:F5} {m.M22:F5} {m.M23:F5} {m.M31:F5} {m.M32:F5} {m.M33:F5}]";

    static void Main()
    {
        CultureInfo.CurrentCulture = Inv;

        // ---- Quaternion
        var q1 = new Quaternion(0.1f, 0.2f, 0.3f, 0.9f);
        var q2 = new Quaternion(new Vector3(-0.4f, 0.5f, 0.25f), 0.7f);
        Console.WriteLine(S(q1) + " " + S(q2) + " " + S(Quaternion.Identity) + " " + S(Quaternion.Zero) + " " + Quaternion.Identity.IsIdentity + " " + q1.IsIdentity);
        Console.WriteLine(S(q1 + q2) + " " + S(q1 - q2) + " " + S(q1 * q2) + " " + S(q1 * 0.3f) + " " + S(q1 / q2) + " " + S(-q1));
        Console.WriteLine(S(Quaternion.Concatenate(q1, q2)) + " " + S(Quaternion.Conjugate(q1)) + " " + S(Quaternion.Inverse(q1)) + " " + S(Quaternion.Normalize(q2)));
        Console.WriteLine(R(Quaternion.Dot(q1, q2)) + " " + R(q1.Length()) + " " + R(q2.LengthSquared()));
        Console.WriteLine(S(Quaternion.Lerp(q1, q2, 0.37f)) + " " + S(Quaternion.Lerp(q1, -q2, 0.37f)));
        Console.WriteLine(F(Quaternion.Slerp(Quaternion.Normalize(q1), Quaternion.Normalize(q2), 0.37f)) + " " + F(Quaternion.Slerp(q1, q1, 0.5f)));
        Console.WriteLine(F(Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.75f)) + " " + F(Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateRotationY(0.75f))));
        Console.WriteLine(R(q1[0]) + " " + R(q1[3]) + " " + (q1 == new Quaternion(0.1f, 0.2f, 0.3f, 0.9f)) + " " + (q1 != q2) + " " + q1.Equals(q2) + " " + q1.Equals((object)q1) + " " + (q1.GetHashCode() == new Quaternion(0.1f, 0.2f, 0.3f, 0.9f).GetHashCode()));
        Console.WriteLine(q1.ToString() + " " + Quaternion.Identity.ToString());

        // ---- Plane
        var p = new Plane(new Vector3(0.5f, -0.25f, 2.5f), 1.5f);
        var p2 = new Plane(1, 2, 3, 4);
        var p3 = new Plane(new Vector4(0.25f, 0.5f, -1, 2));
        Console.WriteLine(S(p) + " " + S(p2) + " " + S(p3) + " " + S(Plane.Normalize(p)) + " " + S(Plane.Normalize(p2)));
        Console.WriteLine(R(Plane.Dot(p, new Vector4(1.5f, 0.3f, -0.7f, 1))) + " " + R(Plane.DotCoordinate(p, new Vector3(1.5f, 0.3f, -0.7f))) + " " + R(Plane.DotNormal(p, new Vector3(1.5f, 0.3f, -0.7f))));
        Console.WriteLine(S(Plane.CreateFromVertices(new Vector3(0.1f, 0.2f, 0.3f), new Vector3(1.4f, -0.5f, 0.6f), new Vector3(-0.7f, 0.8f, 1.9f))));
        Console.WriteLine(p.ToString() + " " + (p == new Plane(0.5f, -0.25f, 2.5f, 1.5f)) + " " + p.Equals(p2) + " " + (p.GetHashCode() == new Plane(0.5f, -0.25f, 2.5f, 1.5f).GetHashCode()));

        // ---- Matrix4x4
        var m = new Matrix4x4(0.5f, 1.25f, -0.75f, 0, 2.1f, 0.3f, 0.4f, 0, -1.1f, 0.6f, 1.7f, 0, 0.2f, -3.3f, 4.4f, 1);
        var n = Matrix4x4.CreateScale(1.5f, 0.3f, 2.2f) * Matrix4x4.CreateTranslation(0.7f, -1.9f, 3.1f);
        Console.WriteLine(S(m));
        Console.WriteLine(S(n) + " " + Matrix4x4.Identity.IsIdentity + " " + m.IsIdentity + " " + S(m.Translation));
        Console.WriteLine(S(m * n));
        Console.WriteLine(S(Matrix4x4.Multiply(m, 0.3f)) + " " + S(m + n) + " " + S(m - n) + " " + S(-m));
        Console.WriteLine(S(Matrix4x4.Transpose(m)) + " " + R(m.GetDeterminant()) + " " + R(n.GetDeterminant()));
        Console.WriteLine(Matrix4x4.Invert(m, out var inverse) + " " + S(inverse));
        Console.WriteLine(Matrix4x4.Invert(n, out inverse) + " " + S(inverse));
        Console.WriteLine(Matrix4x4.Invert(new Matrix4x4(1, 2, 3, 4, 2, 4, 6, 8, 0, 1, 0, 1, 1, 0, 1, 0), out inverse) + " " + S(inverse));
        Console.WriteLine(S(Matrix4x4.Lerp(m, n, 0.37f)));
        Console.WriteLine(Matrix4x4.Decompose(n, out var scale, out var rotation, out var translation) + " " + S(scale) + " " + S(rotation) + " " + S(translation));
        Console.WriteLine(S(Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(q1))));
        Console.WriteLine(S(Matrix4x4.CreateLookAt(new Vector3(1.5f, 2.5f, -3.5f), new Vector3(0.1f, 0.2f, 0.3f), Vector3.UnitY)));
        Console.WriteLine(S(Matrix4x4.CreateLookTo(new Vector3(1.5f, 2.5f, -3.5f), new Vector3(0.6f, -0.2f, 0.3f), Vector3.UnitY)));
        Console.WriteLine(S(Matrix4x4.CreatePerspective(1.6f, 0.9f, 0.1f, 100f)) + " " + S(Matrix4x4.CreatePerspectiveOffCenter(-0.8f, 0.7f, -0.45f, 0.5f, 0.1f, 100f)));
        Console.WriteLine(S(Matrix4x4.CreateOrthographic(16f, 9f, 0.1f, 100f)) + " " + S(Matrix4x4.CreateOrthographicOffCenter(-0.8f, 0.7f, -0.45f, 0.5f, 0.1f, 100f)));
        Console.WriteLine(S(Matrix4x4.CreateReflection(Plane.Normalize(p))) + " " + S(Matrix4x4.CreateShadow(new Vector3(0.3f, -0.9f, 0.1f), Plane.Normalize(p))));
        Console.WriteLine(S(Matrix4x4.CreateWorld(new Vector3(0.5f, 0.6f, 0.7f), new Vector3(0, 0, -1), Vector3.UnitY)) + " " + S(Matrix4x4.CreateScale(new Vector3(0.5f, 1.5f, 2.5f), new Vector3(0.3f, 0.6f, 0.9f))));
        Console.WriteLine(F(Matrix4x4.CreateRotationX(0.4f)) + " " + F(Matrix4x4.CreateFromAxisAngle(Vector3.Normalize(new Vector3(1, 2, 3)), 0.6f)) + " " + F(Matrix4x4.CreatePerspectiveFieldOfView(1.1f, 1.3f, 0.1f, 100f)));
        Console.WriteLine(R(m[1, 2]) + " " + R(m[3, 1]) + " " + (m == new Matrix4x4(0.5f, 1.25f, -0.75f, 0, 2.1f, 0.3f, 0.4f, 0, -1.1f, 0.6f, 1.7f, 0, 0.2f, -3.3f, 4.4f, 1)) + " " + m.Equals(n) + " " + (m.GetHashCode() == m.GetHashCode()));
        Console.WriteLine(Matrix4x4.Identity.ToString());
        try { _ = m[4, 0]; } catch (Exception e) { Console.WriteLine(e.GetType().Name); }
        try { Matrix4x4.CreatePerspective(1, 1, -1, 10); } catch (Exception e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); }

        // ---- Matrix3x2
        var a = new Matrix3x2(0.5f, 1.25f, -0.75f, 2.1f, 0.3f, -1.4f);
        var b = Matrix3x2.CreateScale(1.5f, 0.3f) * Matrix3x2.CreateTranslation(0.7f, -1.9f);
        Console.WriteLine(S(a) + " " + S(b) + " " + S(a * b) + " " + S(a + b) + " " + S(a - b) + " " + S(-a) + " " + S(a * 0.3f));
        Console.WriteLine(Matrix3x2.Invert(a, out var inv2) + " " + S(inv2) + " " + R(a.GetDeterminant()) + " " + S(Matrix3x2.Lerp(a, b, 0.37f)));
        Console.WriteLine(Matrix3x2.Invert(new Matrix3x2(1, 2, 2, 4, 5, 6), out inv2) + " " + S(inv2));
        Console.WriteLine(S(Matrix3x2.CreateSkew(0.1f, 0.2f).Translation) + " " + S(Matrix3x2.CreateScale(0.5f, new Vector2(0.3f, 0.7f))) + " " + Matrix3x2.Identity.IsIdentity);
        Console.WriteLine(a.ToString() + " " + (a == new Matrix3x2(0.5f, 1.25f, -0.75f, 2.1f, 0.3f, -1.4f)) + " " + a.Equals(b));

        // ---- Transforms
        var v2 = new Vector2(0.3f, -1.7f);
        var v3 = new Vector3(0.3f, -1.7f, 2.9f);
        var v4 = new Vector4(0.3f, -1.7f, 2.9f, 0.6f);
        Console.WriteLine(S(Vector2.Transform(v2, a)) + " " + S(Vector2.TransformNormal(v2, a)) + " " + S(Vector2.Transform(v2, m)) + " " + S(Vector2.TransformNormal(v2, m)) + " " + S(Vector2.Transform(v2, q1)));
        Console.WriteLine(S(Vector3.Transform(v3, m)) + " " + S(Vector3.TransformNormal(v3, m)) + " " + S(Vector3.Transform(v3, q1)) + " " + S(Vector3.Transform(v3, m * n)));
        Console.WriteLine(S(Vector4.Transform(v4, m)) + " " + S(Vector4.Transform(v3, m)) + " " + S(Vector4.Transform(v2, m)) + " " + S(Vector4.Transform(v4, q1)) + " " + S(Vector4.Transform(v3, q1)));
        Console.WriteLine(S(Vector3.Cross(v3, new Vector3(1.1f, 0.4f, -0.2f))) + " " + S(Vector3.Reflect(v3, Vector3.Normalize(new Vector3(1, 2, 3)))) + " " + S(Vector3.Lerp(v3, Vector3.One, 0.37f)));
    }
}
