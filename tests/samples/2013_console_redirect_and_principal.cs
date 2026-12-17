using System;
using System.Globalization;
using System.IO;
using System.Security.Principal;
using System.Threading;

var origOut = Console.Out;
var origErr = Console.Error;
var origIn = Console.In;

var swOut = new StringWriter();
var swErr = new StringWriter();
Console.SetOut(swOut);
Console.SetError(swErr);
Console.Write("hello ");
Console.WriteLine(42);
Console.Error.Write("err:");
Console.Error.WriteLine("ok");
Console.SetOut(origOut);
Console.SetError(origErr);

Console.SetIn(new StringReader("line1\nline2\n"));
var r1 = Console.ReadLine();
var r2 = Console.ReadLine();
Console.SetIn(origIn);

Console.WriteLine("out=" + swOut.ToString().TrimEnd().Replace("\r\n", "\n"));
Console.WriteLine("err=" + swErr.ToString().TrimEnd().Replace("\r\n", "\n"));
Console.WriteLine("in=" + r1 + "|" + r2);
Console.WriteLine("str=" + "abc".ToString(CultureInfo.InvariantCulture));

AppDomain.CurrentDomain.SetPrincipalPolicy(PrincipalPolicy.UnauthenticatedPrincipal);
var p = Thread.CurrentPrincipal;
Console.WriteLine("principal=" + (p is GenericPrincipal) + "," + p?.Identity?.IsAuthenticated + "," + (p?.Identity?.Name == ""));
var custom = new GenericPrincipal(new GenericIdentity("alice"), new[] { "admin" });
Thread.CurrentPrincipal = custom;
Console.WriteLine("custom=" + Thread.CurrentPrincipal?.Identity?.Name + "," + Thread.CurrentPrincipal?.IsInRole("admin"));
