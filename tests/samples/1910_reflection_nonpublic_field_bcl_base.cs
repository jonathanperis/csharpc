// Type.GetField(name, NonPublic | Instance) on classes deriving from a BCL class (System.EventArgs here, as MSBuild's
// BuildEventArgs does). The reference assembly hides the BCL class's non-public fields, so csharpc can't list all of a derived
// type's non-public fields (GetFields throws NotSupportedException), but a field found by name among those it lists is the one
// .NET returns: they are the type's own and its bases' down to the BCL class, which a lookup by name finds first.
using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

static class Program
{
    const DynamicallyAccessedMemberTypes Fields = DynamicallyAccessedMemberTypes.NonPublicFields | DynamicallyAccessedMemberTypes.PublicFields;

    static FieldInfo Field<[DynamicallyAccessedMembers(Fields)] T>(string name, BindingFlags flags) => typeof(T).GetField(name, flags)!;

    static void Main()
    {
        var e = new MessageArgs();
        var message = Field<MessageArgs>("message", BindingFlags.Instance | BindingFlags.NonPublic);
        Console.WriteLine(message.Name + " " + message.DeclaringType!.Name + " " + message.FieldType.Name + " " + message.GetValue(e));
        message.SetValue(e, "changed");
        Console.WriteLine(e.Message);

        var count = Field<MessageArgs>("count", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Console.WriteLine(count.Name + " " + count.IsFamily + " " + count.GetValue(e));

        var derived = new ImportantArgs();
        Console.WriteLine(Field<ImportantArgs>("count", BindingFlags.Instance | BindingFlags.NonPublic).DeclaringType!.Name);
        Console.WriteLine(Field<ImportantArgs>("level", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(derived));
        Console.WriteLine(Field<ImportantArgs>("Tag", BindingFlags.Instance | BindingFlags.Public).DeclaringType!.Name);
        Console.WriteLine(Field<ImportantArgs>("TAG", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.IgnoreCase).Name);
        Console.WriteLine(Field<ImportantArgs>("LEVEL", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.IgnoreCase).Name);
    }
}

class MessageArgs : EventArgs
{
    private string message = "hello";
    protected int count = 3;
    public string Tag = "t";
    public string Message => message;
}

class ImportantArgs : MessageArgs
{
    internal long level = 7;
}
