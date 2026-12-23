// Thin forwarder for FunctionCodeGen.Calls.cs (FormattableString and FormattableStringFactory come from upstream .NET 11 IL).
#nullable disable
using System;
using System.Runtime.CompilerServices;

namespace CsharpcCoreLib
{
    internal static class FormattableStringFactoryImpl
    {
        public static FormattableString Create(string format, params object[] arguments) =>
            FormattableStringFactory.Create(format, arguments);
    }
}
