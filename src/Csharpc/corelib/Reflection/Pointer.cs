// System.Reflection.Pointer: boxes an unmanaged pointer paired with its pointer Type for reflection.
#nullable disable
using System;
using System.Reflection;
using System.Runtime.Serialization;

namespace CsharpcCoreLib
{
    [Shadows("System.Reflection.Pointer")]
    public sealed unsafe class PointerImpl : ISerializable
    {
        private readonly void* _ptr;
        private readonly Type _ptrType;

        private PointerImpl(void* ptr, Type ptrType)
        {
            _ptr = ptr;
            _ptrType = ptrType;
        }

        internal void* RawValue => _ptr;
        internal Type PointerType => _ptrType;

        public static object Box(void* ptr, Type type)
        {
            if (type == null) throw new ArgumentNullException("type");
            // All runtime Type objects in csharpc share csrt_Type_MT (same method table as typeof(Type));
            // user-subclassed Types such as TypeDelegator have their own method table.
            if (*(nint*)CoreIntrinsics.ObjectToPointer(type) != *(nint*)CoreIntrinsics.ObjectToPointer(typeof(Type)))
                throw new ArgumentException("Type must be a type provided by the runtime.", "type");
            if (!type.IsPointer)
                throw new ArgumentException("Type must be a Pointer.", "ptr");
            return new PointerImpl(ptr, type);
        }

        public static void* Unbox(object ptr)
        {
            if (ptr is not PointerImpl p)
                throw new ArgumentException("Type must be a Pointer.", "ptr");
            return p._ptr;
        }

        public override bool Equals(object obj) => obj is PointerImpl other && _ptr == other._ptr;

        public override int GetHashCode() => ((IntPtr)_ptr).GetHashCode();

        void ISerializable.GetObjectData(SerializationInfo info, StreamingContext context) =>
            throw new PlatformNotSupportedException();
    }
}
