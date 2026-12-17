// StartupHookProvider behavior matching dotnet/runtime's System.StartupHookProvider (NativeAOT):
// when System.StartupHookProvider.IsSupported is true, reads DOTNET_STARTUP_HOOKS and AppContext("STARTUP_HOOKS")
// before Main and invokes StartupHook.Initialize() on each listed assembly.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;

namespace CsharpcCoreLib
{
    public static class StartupHookProviderImpl
    {
        private const string StartupHookTypeName = "StartupHook";
        private const string InitializeMethodName = "Initialize";

        private struct StartupHookNameOrPath
        {
            public AssemblyName AssemblyName;
            public string Path;
        }

        public static void ProcessStartupHooks()
        {
            string diagnosticStartupHooks = Environment.GetEnvironmentVariable("DOTNET_STARTUP_HOOKS");
            string startupHooksVariable = AppContext.GetData("STARTUP_HOOKS") as string;
            if (startupHooksVariable == null && string.IsNullOrEmpty(diagnosticStartupHooks))
                return;

            var parts = new List<string>();
            if (!string.IsNullOrEmpty(diagnosticStartupHooks))
                parts.AddRange(diagnosticStartupHooks.Split(Path.PathSeparator));
            if (startupHooksVariable != null)
                parts.AddRange(startupHooksVariable.Split(Path.PathSeparator));

            var hooks = new StartupHookNameOrPath[parts.Count];
            for (int i = 0; i < parts.Count; i++)
                ParseStartupHook(ref hooks[i], parts[i]);

            for (int i = 0; i < hooks.Length; i++)
                CallStartupHook(hooks[i]);
        }

        private static void ParseStartupHook(ref StartupHookNameOrPath startupHook, string startupHookPart)
        {
            if (string.IsNullOrEmpty(startupHookPart))
                return;

            if (Path.IsPathFullyQualified(startupHookPart))
            {
                startupHook.Path = startupHookPart;
                return;
            }

            if (startupHookPart.IndexOf(Path.DirectorySeparatorChar) >= 0
                || startupHookPart.IndexOf(Path.AltDirectorySeparatorChar) >= 0
                || startupHookPart.IndexOf(' ') >= 0
                || startupHookPart.IndexOf(',') >= 0
                || startupHookPart.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("The startup hook simple assembly name '" + startupHookPart + "' is invalid. It must be a valid assembly name without path separators, spaces, commas, or '.dll' extension.");
            }

            try
            {
                startupHook.AssemblyName = new AssemblyName(startupHookPart);
            }
            catch (Exception ex)
            {
                throw new ArgumentException("The startup hook simple assembly name '" + startupHookPart + "' is invalid.", ex);
            }
        }

        private static void CallStartupHook(StartupHookNameOrPath startupHook)
        {
            Assembly assembly;
            try
            {
                if (startupHook.Path != null)
                    assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(startupHook.Path);
                else if (startupHook.AssemblyName != null)
                    assembly = AssemblyLoadContext.Default.LoadFromAssemblyName(startupHook.AssemblyName);
                else
                    return;
            }
            catch (Exception ex)
            {
                throw new ArgumentException("Startup hook assembly failed to load: " + (startupHook.Path ?? startupHook.AssemblyName.ToString()), ex);
            }

            Type type = assembly.GetType(StartupHookTypeName, throwOnError: true);
            MethodInfo initializeMethod = type.GetMethod(
                InitializeMethodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                Type.EmptyTypes);

            if (initializeMethod == null)
            {
                try
                {
                    MethodInfo wrongSigMethod = type.GetMethod(
                        InitializeMethodName,
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
                    if (wrongSigMethod == null)
                        throw new MissingMethodException(StartupHookTypeName, InitializeMethodName);
                }
                catch (AmbiguousMatchException)
                {
                }
                throw new ArgumentException("The signature of startup hook method '" + StartupHookTypeName + "." + InitializeMethodName + "' is invalid.");
            }

            if (initializeMethod.ReturnType != typeof(void))
                throw new ArgumentException("The signature of startup hook method '" + StartupHookTypeName + "." + InitializeMethodName + "' is invalid.");

            initializeMethod.Invoke(null, null);
        }
    }
}
