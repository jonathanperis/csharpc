using System;
using System.Text;

static T[] CopyRef<T>(ReadOnlySpan<T> s) where T : class => s.ToArray();
static T[] CopyVal<T>(ReadOnlySpan<T> s) where T : struct => s.ToArray();

var bEmptyRos = ReadOnlySpan<byte>.Empty.ToArray();
var bEmptyS = Span<byte>.Empty.ToArray();
byte[] bSrc = [1, 2, 3, 4];
var bSliceEmpty = bSrc.AsSpan(2, 0).ToArray();
var bSlice = bSrc.AsSpan(1, 2).ToArray();
var utf8Empty = Encoding.UTF8.GetBytes("");
var utf8CharArr0 = Encoding.UTF8.GetBytes(new char[0]);

Console.WriteLine($"ros_byte_empty={ReferenceEquals(Array.Empty<byte>(), bEmptyRos)}");
Console.WriteLine($"span_byte_empty={ReferenceEquals(Array.Empty<byte>(), bEmptyS)}");
Console.WriteLine($"slice_byte_empty={ReferenceEquals(Array.Empty<byte>(), bSliceEmpty)}");
Console.WriteLine($"utf8_empty={ReferenceEquals(Array.Empty<byte>(), utf8Empty)}");
Console.WriteLine($"utf8_char0={ReferenceEquals(Array.Empty<byte>(), utf8CharArr0)}");
Console.WriteLine($"slice_byte_vals={bSlice.Length}:{bSlice[0]},{bSlice[1]}");
bSlice[0] = 99;
Console.WriteLine($"slice_byte_copy={bSrc[1]}");

string[] sSrc = ["a", "b", "c"];
var sSliceEmpty = sSrc.AsSpan(1, 0).ToArray();
var sSlice = sSrc.AsSpan(1, 2).ToArray();
Console.WriteLine($"slice_str_empty={ReferenceEquals(Array.Empty<string>(), sSliceEmpty)}");
Console.WriteLine($"slice_str_vals={sSlice.Length}:{sSlice[0]},{sSlice[1]}");

var gStr = CopyRef<string>(default);
var gObj = CopyRef<object>(default);
var gStrNonEmpty = CopyRef<string>(sSrc.AsSpan(0, 2));
Console.WriteLine($"gen_str_empty={ReferenceEquals(Array.Empty<string>(), gStr)}");
Console.WriteLine($"gen_obj_empty={ReferenceEquals(Array.Empty<object>(), gObj)}");
Console.WriteLine($"gen_distinct={(!ReferenceEquals(gStr, gObj))}");
Console.WriteLine($"gen_str_vals={gStrNonEmpty.Length}:{gStrNonEmpty[0]},{gStrNonEmpty[1]}");

var gInt = CopyVal<int>(default);
var gGuid = CopyVal<Guid>(default);
var gIntNonEmpty = CopyVal<int>(new int[] { 7, 8 }.AsSpan());
Console.WriteLine($"gen_int_empty={ReferenceEquals(Array.Empty<int>(), gInt)}");
Console.WriteLine($"gen_guid_empty={ReferenceEquals(Array.Empty<Guid>(), gGuid)}");
Console.WriteLine($"gen_int_vals={gIntNonEmpty.Length}:{gIntNonEmpty[0]},{gIntNonEmpty[1]}");

int[] iSrc = [10, 20, 30];
Console.WriteLine($"range_int_empty={ReferenceEquals(Array.Empty<int>(), iSrc[1..1])}");
Console.WriteLine($"range_int_zero={ReferenceEquals(Array.Empty<int>(), iSrc[0..0])}");
Console.WriteLine($"range_int_end={ReferenceEquals(Array.Empty<int>(), iSrc[3..3])}");
Console.WriteLine($"range_str_empty={ReferenceEquals(Array.Empty<string>(), sSrc[1..1])}");
var iRange = iSrc[1..3];
Console.WriteLine($"range_int_vals={iRange.Length}:{iRange[0]},{iRange[1]}:{iRange.GetType().Name}");
