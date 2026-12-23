// Semantic/copied attributes kept outside CsharpcUpstream.dll because the slicer and CodeGen match their
// original System.* attribute type tokens (tools/il-first/slicer/Emit.cs CopiedAttributes/SemanticAttributes,
// Verify.cs, CodeGen/StackTraces.cs). The remaining compiler and assembly attributes come from upstream .NET 11 IL.
#nullable disable
using System;

namespace CsharpcCoreLib
{
    [Shadows("System.Runtime.CompilerServices.ExtensionAttribute")]
    public sealed class ExtensionAttributeImpl : Attribute { public ExtensionAttributeImpl() { } }

    [Shadows("System.Runtime.CompilerServices.IsReadOnlyAttribute")]
    public sealed class IsReadOnlyAttributeImpl : Attribute { public IsReadOnlyAttributeImpl() { } }

    [Shadows("System.Reflection.DefaultMemberAttribute")]
    public sealed class DefaultMemberAttributeImpl : Attribute
    {
        public DefaultMemberAttributeImpl(string memberName) { MemberName = memberName; }
        public string MemberName { get; }
    }

    [Shadows("System.Runtime.CompilerServices.StateMachineAttribute")]
    public class StateMachineAttributeImpl : Attribute
    {
        public StateMachineAttributeImpl(Type stateMachineType) { StateMachineType = stateMachineType; }
        public Type StateMachineType { get; }
    }

    [Shadows("System.Runtime.CompilerServices.AsyncStateMachineAttribute")]
    public sealed class AsyncStateMachineAttributeImpl : System.Runtime.CompilerServices.StateMachineAttribute
    {
        public AsyncStateMachineAttributeImpl(Type stateMachineType) : base(stateMachineType) { }
    }

    [Shadows("System.Runtime.CompilerServices.IteratorStateMachineAttribute")]
    public sealed class IteratorStateMachineAttributeImpl : System.Runtime.CompilerServices.StateMachineAttribute
    {
        public IteratorStateMachineAttributeImpl(Type stateMachineType) : base(stateMachineType) { }
    }

    [Shadows("System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute")]
    public sealed class AsyncIteratorStateMachineAttributeImpl : System.Runtime.CompilerServices.StateMachineAttribute
    {
        public AsyncIteratorStateMachineAttributeImpl(Type stateMachineType) : base(stateMachineType) { }
    }

    [Shadows("System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembersAttribute")]
    public sealed class DynamicallyAccessedMembersAttributeImpl : Attribute
    {
        public DynamicallyAccessedMembersAttributeImpl(System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes memberTypes) { MemberTypes = memberTypes; }
        public System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes MemberTypes { get; }
    }

    [Shadows("System.Diagnostics.CodeAnalysis.RequiresUnreferencedCodeAttribute")]
    public sealed class RequiresUnreferencedCodeAttributeImpl : Attribute
    {
        public RequiresUnreferencedCodeAttributeImpl(string message) { Message = message; }
        public string Message { get; }
        public string Url { get; set; }
        public bool ExcludeStatics { get; set; }
    }

    [Shadows("System.FlagsAttribute")]
    public sealed class FlagsAttributeImpl : Attribute { public FlagsAttributeImpl() { } }

    [Shadows("System.Diagnostics.StackTraceHiddenAttribute")]
    public sealed class StackTraceHiddenAttributeImpl : Attribute { public StackTraceHiddenAttributeImpl() { } }
}
