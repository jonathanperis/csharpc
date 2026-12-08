// What a runtime task (src/runtime/async.c) needs beyond basic completion: AsyncState and
// CreationOptions live inline in csrt_Task (optional trailing slot for non-null AsyncState; 7 bits in
// csrt_Task.flags for CreationOptions), so standard tasks and TaskCompletionSource/ContinueWith/StartNew
// allocate and read metadata without touching ConditionalWeakTable or gc_lock. Subclasses that lay out
// their own derived fields after payload[] fall back to s_info for AsyncState (WaitHandle stays lazy here too).
// Called from Intrinsics.cs (properties, TaskCompletionSource constructors), ModuleCodeGen.TaskSources.cs,
// and through the IAsyncResult slot table csharpc registers for Task (ModuleCodeGen.TaskAsyncResultSlots).
#nullable disable
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace CsharpcCoreLib
{
    internal static class TaskState
    {
        private sealed class Info
        {
            internal object State;
            internal ManualResetEvent WaitHandle;
        }

        private static readonly ConditionalWeakTable<Task, Info> s_info = new ConditionalWeakTable<Task, Info>();
        private static volatile bool s_hasCwtState;

        [DllImport("__Internal", EntryPoint = "csrt_task_creation_options")]
        private static extern int GetCreationOptions(IntPtr task);

        [DllImport("__Internal", EntryPoint = "csrt_task_set_creation_options")]
        private static extern void SetCreationOptions(IntPtr task, int options);

        [DllImport("__Internal", EntryPoint = "csrt_task_async_state")]
        private static extern IntPtr GetAsyncStateRaw(IntPtr task);

        /// <summary>Records non-default creation options inline on the task.</summary>
        internal static void SetOptions(Task task, TaskCreationOptions options)
        {
            if (options != TaskCreationOptions.None) SetCreationOptions(CoreIntrinsics.ObjectToPointer(task), (int)options);
        }

        /// <summary>Records the state and creation options of a task just created (inline unless it is a subclass without the trailing slot).</summary>
        internal static void Set(Task task, object state, TaskCreationOptions options)
        {
            SetOptions(task, options);
            if (state != null && GetAsyncStateRaw(CoreIntrinsics.ObjectToPointer(task)) == IntPtr.Zero)
            {
                Info info = s_info.GetValue(task, static _ => new Info());
                info.State = state;
                s_hasCwtState = true;
            }
        }

        // TaskCompletionSource(object state, TaskCreationOptions): only AttachedToParent and
        // RunContinuationsAsynchronously are legal for a promise-style task (Task's constructor).
        internal static void Promise(Task task, object state, TaskCreationOptions options)
        {
            if ((options & ~(TaskCreationOptions.AttachedToParent | TaskCreationOptions.RunContinuationsAsynchronously)) != 0)
                throw new ArgumentOutOfRangeException("creationOptions");
            TaskSupport.AttachToParent(task, options);
            Set(task, state, options);
        }

        public static object AsyncState(Task task)
        {
            IntPtr raw = GetAsyncStateRaw(CoreIntrinsics.ObjectToPointer(task));
            if (raw != IntPtr.Zero) return CoreIntrinsics.PointerToObject(raw);
            return s_hasCwtState && s_info.TryGetValue(task, out Info info) ? info.State : null;
        }

        public static TaskCreationOptions CreationOptions(Task task) =>
            (TaskCreationOptions)GetCreationOptions(CoreIntrinsics.ObjectToPointer(task));

        public static void Dispose(Task task)
        {
            if (!task.IsCompleted)
                throw new InvalidOperationException("A task may only be disposed if it is in a completion state (RanToCompletion, Faulted or Canceled).");
        }

        // ---- the IAsyncResult slots of a task: (object self, ...) like BoxedConvertible's -------------------

        private static ManualResetEvent WaitHandleOf(Task task)
        {
            Info info = s_info.GetValue(task, static _ => new Info());
            lock (info)
            {
                if (info.WaitHandle != null) return info.WaitHandle;
                // One read: a task that completes between two reads would leave the handle unset with no
                // continuation to set it (a WaitOne that only times out).
                bool completed = task.IsCompleted;
                var handle = new ManualResetEvent(completed);
                info.WaitHandle = handle;
                if (!completed) task.ConfigureAwait(false).GetAwaiter().UnsafeOnCompleted(() => handle.Set());
                return handle;
            }
        }

        public static bool get_IsCompleted(object self) => ((Task)self).IsCompleted;
        public static object get_AsyncState(object self) => AsyncState((Task)self);
        public static WaitHandle get_AsyncWaitHandle(object self) => WaitHandleOf((Task)self);

        // IAsyncResult.CompletedSynchronously of a Task is false for every task in .NET.
        public static bool get_CompletedSynchronously(object self) => false;
    }
}
