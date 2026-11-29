// Writes Weaved.dll (tests/hosting.sh, #294): its <Module>..cctor has the shapes IL tools emit besides calls of
// [ModuleInitializer] methods: `ldnull; call GC.KeepAlive` and `newobj C::.ctor(); call M(C)`.
using System.Reflection;
using System.Reflection.Emit;

var assembly = new PersistedAssemblyBuilder(new AssemblyName("Weaved"), typeof(object).Assembly);
var module = assembly.DefineDynamicModule("Weaved");
var writeLine = typeof(Console).GetMethod(nameof(Console.WriteLine), [typeof(string)])!;

var registry = module.DefineType("Weaved.Registry", TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
var count = registry.DefineField("s_count", typeof(int), FieldAttributes.Private | FieldAttributes.Static);
var getCount = registry.DefineMethod("get_Count", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.SpecialName, typeof(int), Type.EmptyTypes);
var il = getCount.GetILGenerator();
il.Emit(OpCodes.Ldsfld, count);
il.Emit(OpCodes.Ret);
registry.DefineProperty("Count", PropertyAttributes.None, typeof(int), Type.EmptyTypes).SetGetMethod(getCount);

var registrar = module.DefineType("Weaved.Registrar", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Sealed);
var registrarCtor = registrar.DefineConstructor(MethodAttributes.Public, CallingConventions.Standard, Type.EmptyTypes);
il = registrarCtor.GetILGenerator();
il.Emit(OpCodes.Ldarg_0);
il.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
il.Emit(OpCodes.Ldstr, "module constructor: new Weaved.Registrar()");
il.Emit(OpCodes.Call, writeLine);
il.Emit(OpCodes.Ret);

var register = registry.DefineMethod("Register", MethodAttributes.Public | MethodAttributes.Static, typeof(void), [registrar]);
il = register.GetILGenerator();
il.Emit(OpCodes.Ldstr, "module constructor: Registry.Register");
il.Emit(OpCodes.Call, writeLine);
il.Emit(OpCodes.Ldsfld, count);
il.Emit(OpCodes.Ldc_I4_1);
il.Emit(OpCodes.Add);
il.Emit(OpCodes.Stsfld, count);
il.Emit(OpCodes.Ret);

var init = registry.DefineMethod("Init", MethodAttributes.Assembly | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
il = init.GetILGenerator();
il.Emit(OpCodes.Ldstr, "module initializer: Weaved");
il.Emit(OpCodes.Call, writeLine);
il.Emit(OpCodes.Ret);

var cctor = module.DefineGlobalMethod(".cctor", MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
    typeof(void), Type.EmptyTypes);
il = cctor.GetILGenerator();
il.Emit(OpCodes.Ldnull);
il.Emit(OpCodes.Call, typeof(GC).GetMethod(nameof(GC.KeepAlive))!);
il.Emit(OpCodes.Newobj, registrarCtor);
il.Emit(OpCodes.Call, register);
il.Emit(OpCodes.Call, init);
il.Emit(OpCodes.Ret);

registry.CreateType();
registrar.CreateType();
module.CreateGlobalFunctions();
assembly.Save(args[0]);
Console.WriteLine("wrote " + args[0]);
