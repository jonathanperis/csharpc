// A message argument that is null at run time: most BCL exceptions then report their default text (ArgumentException(null, "digit") is
// "Value does not fall within the expected range. (Parameter 'digit')", which Uri.FromHex throws), while Exception, SystemException,
// ApplicationException and IOException keep the null and say "Exception of type 'X' was thrown." (#442 found the difference).
using System;
using System.Collections.Generic;
using System.IO;

string? none = Environment.GetEnvironmentVariable("CSHARPC_SAMPLE_UNSET_VARIABLE");
Exception[] all =
[
    new ArgumentException(none, "digit"), new ArgumentException(none), new ArgumentNullException("p", none),
    new ArgumentOutOfRangeException("p", none), new InvalidOperationException(none), new FormatException(none),
    new NotSupportedException(none), new NotImplementedException(none), new KeyNotFoundException(none), new OverflowException(none),
    new InvalidCastException(none), new IndexOutOfRangeException(none), new NullReferenceException(none), new DivideByZeroException(none),
    new ArithmeticException(none), new UnauthorizedAccessException(none), new TimeoutException(none), new UriFormatException(none),
    new OperationCanceledException(none), new PlatformNotSupportedException(none), new ObjectDisposedException("name", none),
    new Exception(none), new SystemException(none), new ApplicationException(none), new IOException(none),
    new ArgumentException("given", "digit"), new InvalidOperationException("given"),
];
foreach (var e in all) Console.WriteLine($"{e.GetType().Name}: {e.Message}");
try { Uri.FromHex('g'); }
catch (ArgumentException e) { Console.WriteLine($"FromHex: {e.Message}"); }
