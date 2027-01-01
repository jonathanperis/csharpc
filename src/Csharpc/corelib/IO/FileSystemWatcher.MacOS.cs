// FileSystemWatcher on macOS: port of dotnet/runtime's FileSystemWatcher.OSX.cs (release/11.0, MIT).
// All watchers share one CFRunLoop thread; each watcher creates an FSEvents stream with file-level
// events and dispatches callbacks through an ordered per-watcher queue on the thread pool so user
// handlers never block or deadlock the shared CFRunLoop thread.
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
#if CSHARPC_TARGET_MACOS
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CsharpcCoreLib
{
    public partial class FileSystemWatcherImpl
    {
        private RunningInstance _runningInstance;

        private void StartRaisingEvents()
        {
            if (IsSuspended())
            {
                _enabled = true;
                return;
            }
            if (_runningInstance != null) return;
            var instance = new RunningInstance(this, _directory, _includeSubdirectories, TranslateFlags(_notifyFilters));
            try
            {
                _runningInstance = instance;
                _enabled = true;
                instance.Start();
            }
            catch
            {
                _runningInstance = null;
                _enabled = false;
                throw;
            }
        }

        private void StopRaisingEvents()
        {
            _enabled = false;
            if (IsSuspended()) return;
            RunningInstance instance = Interlocked.Exchange(ref _runningInstance, null);
            instance?.Stop();
        }

        private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        private const string CoreServices = "/System/Library/Frameworks/CoreServices.framework/CoreServices";

        private const uint kCFStringEncodingUTF8 = 0x08000100u;
        private const ulong kFSEventStreamEventIdSinceNow = 0xFFFFFFFFFFFFFFFFul;

        // FSEventStreamCreateFlags
        private const uint kFSEventStreamCreateFlagNoDefer = 0x00000002u;
        private const uint kFSEventStreamCreateFlagWatchRoot = 0x00000004u;
        private const uint kFSEventStreamCreateFlagFileEvents = 0x00000010u;
        private const uint EventStreamFlags = kFSEventStreamCreateFlagFileEvents | kFSEventStreamCreateFlagNoDefer | kFSEventStreamCreateFlagWatchRoot;

        // FSEventStreamEventFlags
        private const uint kFSEventStreamEventFlagMustScanSubDirs = 0x00000001u;
        private const uint kFSEventStreamEventFlagUserDropped = 0x00000002u;
        private const uint kFSEventStreamEventFlagKernelDropped = 0x00000004u;
        private const uint kFSEventStreamEventFlagRootChanged = 0x00000020u;
        private const uint kFSEventStreamEventFlagMount = 0x00000040u;
        private const uint kFSEventStreamEventFlagUnmount = 0x00000080u;
        private const uint kFSEventStreamEventFlagItemCreated = 0x00000100u;
        private const uint kFSEventStreamEventFlagItemRemoved = 0x00000200u;
        private const uint kFSEventStreamEventFlagItemInodeMetaMod = 0x00000400u;
        private const uint kFSEventStreamEventFlagItemRenamed = 0x00000800u;
        private const uint kFSEventStreamEventFlagItemModified = 0x00001000u;
        private const uint kFSEventStreamEventFlagItemFinderInfoMod = 0x00002000u;
        private const uint kFSEventStreamEventFlagItemChangeOwner = 0x00004000u;
        private const uint kFSEventStreamEventFlagItemXattrMod = 0x00008000u;
        private const uint kFSEventStreamEventFlagItemIsFile = 0x00010000u;
        private const uint kFSEventStreamEventFlagItemIsDir = 0x00020000u;
        private const uint kFSEventStreamEventFlagItemIsSymlink = 0x00040000u;
        private const uint kFSEventStreamEventFlagItemIsHardlink = 0x00100000u;
        private const uint kFSEventStreamEventFlagItemIsLastHardlink = 0x00200000u;

        private const uint ChangedFlags =
            kFSEventStreamEventFlagItemInodeMetaMod
            | kFSEventStreamEventFlagItemFinderInfoMod
            | kFSEventStreamEventFlagItemModified
            | kFSEventStreamEventFlagItemChangeOwner
            | kFSEventStreamEventFlagItemXattrMod;

        [StructLayout(LayoutKind.Sequential)]
        private struct FSEventStreamContext
        {
            public nint Version;
            public nint Info;
            public nint Retain;
            public nint Release;
            public nint CopyDescription;
        }

        private static unsafe class Native
        {
            [DllImport(CoreFoundation)] internal static extern nint CFStringCreateWithCString(nint alloc, byte* cStr, uint encoding);
            [DllImport(CoreFoundation)] internal static extern nint CFArrayCreate(nint allocator, nint* values, nint numValues, nint callBacks);
            [DllImport(CoreFoundation)] internal static extern nint CFRetain(nint cf);
            [DllImport(CoreFoundation)] internal static extern void CFRelease(nint cf);
            [DllImport(CoreFoundation)] internal static extern nint CFRunLoopGetCurrent();
            [DllImport(CoreFoundation)] internal static extern void CFRunLoopRun();
            [DllImport(CoreFoundation)] internal static extern void CFRunLoopStop(nint rl);

            [DllImport(CoreServices, SetLastError = true)]
            internal static extern nint FSEventStreamCreate(
                nint allocator,
                delegate* unmanaged<nint, nint, nuint, byte**, uint*, ulong*, void> callback,
                FSEventStreamContext* context,
                nint pathsToWatch,
                ulong sinceWhen,
                double latency,
                uint flags);

            [DllImport(CoreServices)] internal static extern void FSEventStreamScheduleWithRunLoop(nint streamRef, nint runLoop, nint runLoopMode);
            [DllImport(CoreServices)] internal static extern void FSEventStreamUnscheduleFromRunLoop(nint streamRef, nint runLoop, nint runLoopMode);
            [DllImport(CoreServices, SetLastError = true)] internal static extern byte FSEventStreamStart(nint streamRef);
            [DllImport(CoreServices)] internal static extern void FSEventStreamStop(nint streamRef);
            [DllImport(CoreServices)] internal static extern void FSEventStreamInvalidate(nint streamRef);
            [DllImport(CoreServices)] internal static extern void FSEventStreamRelease(nint streamRef);
        }

        private static uint TranslateFlags(NotifyFilters flagsToTranslate)
        {
            uint flags = 0;
            if ((flagsToTranslate & (NotifyFilters.Attributes | NotifyFilters.CreationTime | NotifyFilters.LastAccess | NotifyFilters.LastWrite | NotifyFilters.Size)) != 0)
            {
                flags = kFSEventStreamEventFlagItemInodeMetaMod
                    | kFSEventStreamEventFlagItemFinderInfoMod
                    | kFSEventStreamEventFlagItemModified
                    | kFSEventStreamEventFlagItemChangeOwner;
            }
            if ((flagsToTranslate & NotifyFilters.Security) != 0)
            {
                flags |= kFSEventStreamEventFlagItemChangeOwner | kFSEventStreamEventFlagItemXattrMod;
            }
            if ((flagsToTranslate & NotifyFilters.DirectoryName) != 0)
            {
                flags |= kFSEventStreamEventFlagItemIsDir
                    | kFSEventStreamEventFlagItemIsSymlink
                    | kFSEventStreamEventFlagItemCreated
                    | kFSEventStreamEventFlagItemRemoved
                    | kFSEventStreamEventFlagItemRenamed;
            }
            if ((flagsToTranslate & NotifyFilters.FileName) != 0)
            {
                flags |= kFSEventStreamEventFlagItemIsFile
                    | kFSEventStreamEventFlagItemIsSymlink
                    | kFSEventStreamEventFlagItemCreated
                    | kFSEventStreamEventFlagItemRemoved
                    | kFSEventStreamEventFlagItemRenamed;
            }
            return flags;
        }

        private readonly struct WatcherEvent
        {
            public const WatcherChangeTypes ErrorType = 0;
            public WatcherChangeTypes Type { get; init; }
            public string Name { get; init; }
            public string OldName { get; init; }
            public Exception Exception { get; init; }

            public static WatcherEvent Change(WatcherChangeTypes type, string name, string oldName = null) =>
                new WatcherEvent { Type = type, Name = name, OldName = oldName };

            public static WatcherEvent Error(Exception exception) =>
                new WatcherEvent { Type = ErrorType, Exception = exception };
        }

        private sealed unsafe class RunningInstance
        {
            private readonly WeakReference<FileSystemWatcherImpl> _weakWatcher;
            private readonly string _fullDirectory;
            private readonly bool _includeChildren;
            private readonly uint _filterFlags;
            private readonly Queue<WatcherEvent> _eventQueue = new Queue<WatcherEvent>();
            private bool _draining;
            private bool _completed;
            private volatile bool _stopped;
            private GCHandle _gcHandle;
            private nint _eventStream;

            private static readonly object s_runLoopLock = new object();
            private static nint s_watcherRunLoop;
            private static nint s_kCFRunLoopDefaultMode;
            private static int s_scheduledStreamsCount;

            private static nint DefaultRunLoopMode()
            {
                nint mode = Volatile.Read(ref s_kCFRunLoopDefaultMode);
                if (mode != 0) return mode;
                fixed (byte* name = "kCFRunLoopDefaultMode\0"u8)
                {
                    nint created = Native.CFStringCreateWithCString(0, name, kCFStringEncodingUTF8);
                    nint existing = Interlocked.CompareExchange(ref s_kCFRunLoopDefaultMode, created, 0);
                    if (existing != 0)
                    {
                        Native.CFRelease(created);
                        return existing;
                    }
                    return created;
                }
            }

            public RunningInstance(FileSystemWatcherImpl watcher, string directory, bool includeChildren, uint filterFlags)
            {
                string full = System.IO.Path.GetFullPath(directory);
                byte* utf8 = Utf8.ToNative(full);
                byte* real = null;
                try
                {
                    real = SystemNative.realpath(utf8, null);
                    if (real == null)
                        throw Posix.IOError(Marshal.GetLastPInvokeError(), full, true);
                    _fullDirectory = Utf8.FromNative(real);
                }
                finally
                {
                    if (real != null) Libc.free(real);
                    Libc.free(utf8);
                }
                if (!_fullDirectory.EndsWith('/')) _fullDirectory += "/";
                _weakWatcher = new WeakReference<FileSystemWatcherImpl>(watcher);
                _includeChildren = includeChildren;
                _filterFlags = filterFlags;
            }

            public void Start()
            {
                nint pathRef = 0;
                nint arrRef = 0;
                bool freeHandle = false;
                byte* dirUtf8 = null;
                try
                {
                    dirUtf8 = Utf8.ToNative(_fullDirectory);
                    pathRef = Native.CFStringCreateWithCString(0, dirUtf8, kCFStringEncodingUTF8);
                    if (pathRef == 0)
                        throw Posix.IOError(Marshal.GetLastPInvokeError(), _fullDirectory, true);

                    nint* values = stackalloc nint[1];
                    values[0] = pathRef;
                    arrRef = Native.CFArrayCreate(0, values, 1, 0);
                    if (arrRef == 0)
                        throw Posix.IOError(Marshal.GetLastPInvokeError(), _fullDirectory, true);

                    _gcHandle = GCHandle.Alloc(this);
                    freeHandle = true;

                    var context = new FSEventStreamContext
                    {
                        Info = GCHandle.ToIntPtr(_gcHandle),
                        Release = (nint)(delegate* unmanaged<nint, void>)&ReleaseCallback,
                    };

                    nint stream = Native.FSEventStreamCreate(
                        0,
                        &FileSystemEventCallback,
                        &context,
                        arrRef,
                        kFSEventStreamEventIdSinceNow,
                        0.0,
                        EventStreamFlags);
                    if (stream == 0)
                        throw Posix.IOError(Marshal.GetLastPInvokeError(), _fullDirectory, true);

                    freeHandle = false;
                    _eventStream = stream;
                }
                finally
                {
                    if (freeHandle && _gcHandle.IsAllocated) _gcHandle.Free();
                    if (arrRef != 0) Native.CFRelease(arrRef);
                    if (pathRef != 0) Native.CFRelease(pathRef);
                    if (dirUtf8 != null) Libc.free(dirUtf8);
                }

                bool started = false;
                try
                {
                    ScheduleEventStream(_eventStream);
                    if (Native.FSEventStreamStart(_eventStream) == 0)
                    {
                        int error = Marshal.GetLastPInvokeError();
                        throw new IOException("Failed to start FSEvents stream for '" + _fullDirectory + "'.", error);
                    }
                    started = true;
                }
                finally
                {
                    if (!started) Stop();
                }
            }

            public void Stop()
            {
                _stopped = true;
                lock (_eventQueue) _completed = true;
                nint stream = Interlocked.Exchange(ref _eventStream, 0);
                if (stream != 0)
                {
                    Native.FSEventStreamStop(stream);
                    UnscheduleFromRunLoop(stream);
                    Native.FSEventStreamInvalidate(stream);
                    Native.FSEventStreamRelease(stream);
                }
            }

            private static void ScheduleEventStream(nint eventStream)
            {
                nint mode = DefaultRunLoopMode();
                lock (s_runLoopLock)
                {
                    if (s_watcherRunLoop != 0)
                    {
                        s_scheduledStreamsCount++;
                        Native.FSEventStreamScheduleWithRunLoop(eventStream, s_watcherRunLoop, mode);
                        return;
                    }
                    s_scheduledStreamsCount = 1;
                    var started = new ManualResetEventSlim(false);
                    var thread = new Thread(() => RunLoopThread(started, eventStream, mode))
                    {
                        IsBackground = true,
                        Name = ".NET File Watcher"
                    };
                    thread.Start();
                    started.Wait();
                }
            }

            private static void UnscheduleFromRunLoop(nint eventStream)
            {
                nint mode = DefaultRunLoopMode();
                lock (s_runLoopLock)
                {
                    if (s_watcherRunLoop == 0) return;
                    Native.FSEventStreamUnscheduleFromRunLoop(eventStream, s_watcherRunLoop, mode);
                    s_scheduledStreamsCount--;
                    if (s_scheduledStreamsCount <= 0)
                    {
                        s_scheduledStreamsCount = 0;
                        nint runLoop = s_watcherRunLoop;
                        s_watcherRunLoop = 0;
                        Native.CFRunLoopStop(runLoop);
                    }
                }
            }

            private static void RunLoopThread(ManualResetEventSlim started, nint eventStream, nint mode)
            {
                nint runLoop = Native.CFRunLoopGetCurrent();
                Native.CFRetain(runLoop);
                s_watcherRunLoop = runLoop;
                Native.FSEventStreamScheduleWithRunLoop(eventStream, runLoop, mode);
                started.Set();
                try
                {
                    Native.CFRunLoopRun();
                }
                finally
                {
                    lock (s_runLoopLock)
                    {
                        if (s_watcherRunLoop == runLoop)
                        {
                            s_watcherRunLoop = 0;
                            s_scheduledStreamsCount = 0;
                        }
                        Native.CFRelease(runLoop);
                    }
                }
            }

            [UnmanagedCallersOnly]
            private static void ReleaseCallback(nint info)
            {
                if (info == 0) return;
                GCHandle handle = GCHandle.FromIntPtr(info);
                if (handle.IsAllocated) handle.Free();
            }

            [UnmanagedCallersOnly]
            private static void FileSystemEventCallback(
                nint streamRef,
                nint clientCallBackInfo,
                nuint numEvents,
                byte** eventPaths,
                uint* eventFlags,
                ulong* eventIds)
            {
                if (clientCallBackInfo == 0) return;
                GCHandle handle = GCHandle.FromIntPtr(clientCallBackInfo);
                if (!handle.IsAllocated || handle.Target is not RunningInstance instance || instance._stopped) return;
                if (!instance._weakWatcher.TryGetTarget(out _))
                {
                    instance.Stop();
                    return;
                }
                instance.ProcessEvents((int)numEvents, eventPaths, eventFlags, eventIds);
            }

            private void ProcessEvents(int numEvents, byte** eventPaths, uint* eventFlags, ulong* eventIds)
            {
                int handledRenameIndex = -1;
                for (int i = 0; i < numEvents; i++)
                {
                    if (_stopped) return;
                    if (eventPaths[i] == null) continue;
                    string path = Utf8.FromNative(eventPaths[i]).TrimEnd('/');
                    if (path.Length == 0) path = "/";

                    uint flags = eventFlags[i];
                    if ((flags & kFSEventStreamEventFlagRootChanged) != 0)
                    {
                        Enqueue(WatcherEvent.Error(CreateWatchedDirectoryDeletedOrMovedException(_fullDirectory)));
                        Stop();
                        return;
                    }

                    // Match Windows and dotnet/runtime: ignore changes on the root directory itself.
                    if (_fullDirectory.Length >= path.Length && _fullDirectory.AsSpan(0, path.Length).Equals(path.AsSpan(), StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (ShouldRescanOccur(flags))
                    {
                        Enqueue(WatcherEvent.Error(CreateBufferOverflowException(_fullDirectory)));
                        break;
                    }
                    if (handledRenameIndex == i) continue;

                    WatcherChangeTypes eventType = FilterEvents(flags);
                    if (eventType == 0 || !CheckIfPathIsNested(path.AsSpan())) continue;

                    string relativePath = RelativePath(path);
                    if ((eventType & WatcherChangeTypes.Changed) != 0)
                        Enqueue(WatcherEvent.Change(WatcherChangeTypes.Changed, relativePath));
                    if ((eventType & WatcherChangeTypes.Created) != 0)
                        Enqueue(WatcherEvent.Change(WatcherChangeTypes.Created, relativePath));
                    if ((eventType & WatcherChangeTypes.Deleted) != 0)
                        Enqueue(WatcherEvent.Change(WatcherChangeTypes.Deleted, relativePath));
                    if ((eventType & WatcherChangeTypes.Renamed) != 0)
                    {
                        int paired = FindRenamePair(i, numEvents, eventFlags, eventIds);
                        if (paired < 0)
                        {
                            bool isFile = (flags & kFSEventStreamEventFlagItemIsFile) != 0;
                            if (DoesItemExist(path, isFile))
                            {
                                if ((eventType & WatcherChangeTypes.Created) == 0)
                                    Enqueue(WatcherEvent.Change(WatcherChangeTypes.Created, relativePath));
                            }
                            else
                            {
                                if ((eventType & WatcherChangeTypes.Deleted) == 0)
                                    Enqueue(WatcherEvent.Change(WatcherChangeTypes.Deleted, relativePath));
                            }
                        }
                        else
                        {
                            string newPath = Utf8.FromNative(eventPaths[paired]).TrimEnd('/');
                            if (newPath.Length == 0) newPath = "/";
                            string newRelative = RelativePath(newPath);
                            Enqueue(WatcherEvent.Change(WatcherChangeTypes.Renamed, newRelative, relativePath));
                            handledRenameIndex = paired;
                        }
                    }
                }
            }

            private string RelativePath(string path)
            {
                if (path.Length > _fullDirectory.Length && path.AsSpan().StartsWith(_fullDirectory.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return path.Substring(_fullDirectory.Length);
                return string.Empty;
            }

            private WatcherChangeTypes FilterEvents(uint eventFlags)
            {
                WatcherChangeTypes eventType = 0;
                if (((_filterFlags & ChangedFlags) & (eventFlags & ChangedFlags)) != 0)
                    eventType |= WatcherChangeTypes.Changed;

                bool allowDirs = (_filterFlags & kFSEventStreamEventFlagItemIsDir) != 0;
                bool allowFiles = (_filterFlags & kFSEventStreamEventFlagItemIsFile) != 0;
                bool isDir = (eventFlags & kFSEventStreamEventFlagItemIsDir) != 0;
                bool isFile = (eventFlags & kFSEventStreamEventFlagItemIsFile) != 0;
                bool correctType = (isDir && allowDirs) || (isFile && allowFiles);
                bool isLink = (eventFlags & (kFSEventStreamEventFlagItemIsHardlink | kFSEventStreamEventFlagItemIsSymlink | kFSEventStreamEventFlagItemIsLastHardlink)) != 0;

                if (correctType || ((allowDirs || allowFiles) && isLink))
                {
                    if ((eventFlags & kFSEventStreamEventFlagItemRenamed) != 0) eventType |= WatcherChangeTypes.Renamed;
                    if ((eventFlags & kFSEventStreamEventFlagItemCreated) != 0) eventType |= WatcherChangeTypes.Created;
                    if ((eventFlags & kFSEventStreamEventFlagItemRemoved) != 0) eventType |= WatcherChangeTypes.Deleted;
                }
                return eventType;
            }

            private static bool ShouldRescanOccur(uint flags) =>
                (flags & (kFSEventStreamEventFlagMustScanSubDirs
                    | kFSEventStreamEventFlagUserDropped
                    | kFSEventStreamEventFlagKernelDropped
                    | kFSEventStreamEventFlagMount
                    | kFSEventStreamEventFlagUnmount)) != 0;

            private bool CheckIfPathIsNested(ReadOnlySpan<char> eventPath)
            {
                if (_includeChildren) return true;
                ReadOnlySpan<char> parent = System.IO.Path.GetDirectoryName(eventPath);
                if (parent.IsEmpty) return false;
                if (_fullDirectory.Length == 1) return parent.Length == 1 && parent[0] == '/';
                return parent.Length + 1 == _fullDirectory.Length
                    && _fullDirectory.AsSpan(0, parent.Length).Equals(parent, StringComparison.OrdinalIgnoreCase);
            }

            private static int FindRenamePair(int index, int count, uint* flags, ulong* ids)
            {
                int next = index + 1;
                if (next >= count) return -1;
                if (ids[index] + 1 == ids[next] && (flags[next] & kFSEventStreamEventFlagItemRenamed) != 0)
                    return next;
                return -1;
            }

            private static bool DoesItemExist(string path, bool isFile)
            {
                if (string.IsNullOrEmpty(path)) return false;
                if (!isFile) return Directory.Exists(path);
                return path[path.Length - 1] != '/' && File.Exists(path);
            }

            private void Enqueue(WatcherEvent ev)
            {
                lock (_eventQueue)
                {
                    if (_completed) return;
                    _eventQueue.Enqueue(ev);
                    if (_draining) return;
                    _draining = true;
                }
                ThreadPool.UnsafeQueueUserWorkItem(static inst => inst.DequeueEvents(), this, false);
            }

            private void DequeueEvents()
            {
                while (true)
                {
                    WatcherEvent ev;
                    lock (_eventQueue)
                    {
                        if (_eventQueue.Count == 0 || _stopped)
                        {
                            _eventQueue.Clear();
                            _draining = false;
                            return;
                        }
                        ev = _eventQueue.Dequeue();
                    }
                    try
                    {
                        if (!_weakWatcher.TryGetTarget(out FileSystemWatcherImpl fsw))
                        {
                            Stop();
                            lock (_eventQueue)
                            {
                                _eventQueue.Clear();
                                _draining = false;
                            }
                            return;
                        }
                        if (ev.Type == WatcherEvent.ErrorType)
                        {
                            fsw.OnError(new ErrorEventArgs(ev.Exception));
                            if (ev.Exception is InternalBufferOverflowException && !_stopped) fsw.Restart();
                        }
                        else if (ev.Type == WatcherChangeTypes.Renamed)
                        {
                            fsw.NotifyRenameEventArgs(WatcherChangeTypes.Renamed, ev.Name.AsSpan(), ev.OldName.AsSpan());
                        }
                        else
                        {
                            fsw.NotifyFileSystemEventArgs(ev.Type, ev.Name.AsSpan());
                        }
                    }
                    catch (Exception ex)
                    {
                        if (!_stopped)
                        {
                            Stop();
                            try
                            {
                                if (_weakWatcher.TryGetTarget(out FileSystemWatcherImpl fsw))
                                    fsw.OnError(new ErrorEventArgs(ex));
                            }
                            catch { }
                        }
                    }
                }
            }
        }
    }
}
#endif
