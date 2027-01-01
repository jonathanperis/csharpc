// FileSystemWatcher on Windows: overlapped ReadDirectoryChangesW on a dedicated background watcher
// thread (keeping async I/O bound to a long-lived thread so short-lived caller threads never cancel
// pending watches on exit), dispatching events through an ordered per-watcher ThreadPool queue.
#if CSHARPC_TARGET_WINDOWS
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace CsharpcCoreLib
{
    public partial class FileSystemWatcherImpl
    {
        private WindowsWatcher _watcher;

        private void StartRaisingEvents()
        {
            if (IsSuspended())
            {
                _enabled = true;
                return;
            }
            if (_watcher != null) return;
            var watcher = new WindowsWatcher(this, _directory, _includeSubdirectories, (uint)_notifyFilters, _internalBufferSize);
            try
            {
                _watcher = watcher;
                _enabled = true;
                watcher.Start();
            }
            catch
            {
                _watcher = null;
                _enabled = false;
                throw;
            }
        }

        private void StopRaisingEvents()
        {
            _enabled = false;
            if (IsSuspended()) return;
            WindowsWatcher watcher = Interlocked.Exchange(ref _watcher, null);
            watcher?.Stop();
        }

        private const uint FILE_LIST_DIRECTORY = 0x0001u;
        private const uint FILE_SHARE_READ_WRITE_DELETE = 0x00000007u;
        private const uint OPEN_EXISTING = 3u;
        private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000u;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000u;

        private const uint FILE_ACTION_ADDED = 1u;
        private const uint FILE_ACTION_REMOVED = 2u;
        private const uint FILE_ACTION_MODIFIED = 3u;
        private const uint FILE_ACTION_RENAMED_OLD_NAME = 4u;
        private const uint FILE_ACTION_RENAMED_NEW_NAME = 5u;

        private const int ERROR_ACCESS_DENIED = 5;
        private const int ERROR_OPERATION_ABORTED = 995;
        private const int ERROR_IO_PENDING = 997;
        private const int ERROR_NOTIFY_ENUM_DIR = 1022;
        private const uint WAIT_OBJECT_0 = 0u;
        private const uint INFINITE = 0xFFFFFFFFu;

        private readonly struct WindowsWatcherEvent
        {
            public const WatcherChangeTypes ErrorType = 0;
            public WatcherChangeTypes Type { get; init; }
            public string Name { get; init; }
            public string OldName { get; init; }
            public Exception Exception { get; init; }

            public static WindowsWatcherEvent Change(WatcherChangeTypes type, string name, string oldName = null) =>
                new WindowsWatcherEvent { Type = type, Name = name, OldName = oldName };

            public static WindowsWatcherEvent Error(Exception exception) =>
                new WindowsWatcherEvent { Type = ErrorType, Exception = exception };
        }

        private sealed unsafe class WindowsWatcher
        {
            [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern nint CreateFileW(
                string lpFileName,
                uint dwDesiredAccess,
                uint dwShareMode,
                void* lpSecurityAttributes,
                uint dwCreationDisposition,
                uint dwFlagsAndAttributes,
                nint hTemplateFile);

            [DllImport("kernel32", SetLastError = true)]
            private static extern int ReadDirectoryChangesW(
                nint hDirectory,
                void* lpBuffer,
                uint nBufferLength,
                int bWatchSubtree,
                uint dwNotifyFilter,
                uint* lpBytesReturned,
                void* lpOverlapped,
                void* lpCompletionRoutine);

            [DllImport("kernel32", SetLastError = true)]
            private static extern nint CreateEventW(void* lpEventAttributes, int bManualReset, int bInitialState, char* lpName);

            [DllImport("kernel32", SetLastError = true)]
            private static extern int SetEvent(nint hEvent);

            [DllImport("kernel32", SetLastError = true)]
            private static extern int ResetEvent(nint hEvent);

            [DllImport("kernel32", SetLastError = true)]
            private static extern uint WaitForMultipleObjects(uint nCount, nint* lpHandles, int bWaitAll, uint dwMilliseconds);

            [DllImport("kernel32", SetLastError = true)]
            private static extern int CancelIoEx(nint hFile, void* lpOverlapped);

            [DllImport("kernel32", SetLastError = true)]
            private static extern int GetOverlappedResult(nint hFile, void* lpOverlapped, uint* lpNumberOfBytesTransferred, int bWait);

            [DllImport("kernel32", SetLastError = true)]
            private static extern int CloseHandle(nint hObject);

            private readonly WeakReference<FileSystemWatcherImpl> _weakWatcher;
            private readonly string _directory;
            private readonly bool _includeSubdirectories;
            private readonly uint _notifyFilter;
            private readonly uint _bufferSize;
            private readonly Queue<WindowsWatcherEvent> _eventQueue = new Queue<WindowsWatcherEvent>();
            private bool _draining;
            private bool _completed;
            private volatile bool _stopped;
            private nint _directoryHandle;
            private nint _stopEvent;
            private nint _ioEvent;
            private byte* _buffer;
            private byte* _overlapped;
            private Thread _thread;

            public WindowsWatcher(FileSystemWatcherImpl watcher, string directory, bool includeSubdirectories, uint notifyFilter, uint bufferSize)
            {
                _weakWatcher = new WeakReference<FileSystemWatcherImpl>(watcher);
                _directory = directory;
                _includeSubdirectories = includeSubdirectories;
                _notifyFilter = notifyFilter;
                _bufferSize = bufferSize < 4096 ? 4096u : (bufferSize & ~3u);
            }

            public void Start()
            {
                nint dirHandle = CreateFileW(
                    _directory,
                    FILE_LIST_DIRECTORY,
                    FILE_SHARE_READ_WRITE_DELETE,
                    null,
                    OPEN_EXISTING,
                    FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OVERLAPPED,
                    0);
                if (dirHandle == 0 || dirHandle == -1)
                    throw new FileNotFoundException("Error reading the " + _directory + " directory.");

                nint stopEvent = 0;
                nint ioEvent = 0;
                byte* buffer = null;
                byte* overlapped = null;
                try
                {
                    stopEvent = CreateEventW(null, 1, 0, null);
                    ioEvent = CreateEventW(null, 1, 0, null);
                    if (stopEvent == 0 || ioEvent == 0)
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());

                    buffer = (byte*)NativeMemory.AllocZeroed(_bufferSize);
                    // Win64 OVERLAPPED: Internal (0), InternalHigh (8), Offset (16), OffsetHigh (20), hEvent (24); total 32 bytes.
                    overlapped = (byte*)NativeMemory.AllocZeroed(32);
                    *(nint*)(overlapped + 24) = ioEvent;

                    _directoryHandle = dirHandle;
                    _stopEvent = stopEvent;
                    _ioEvent = ioEvent;
                    _buffer = buffer;
                    _overlapped = overlapped;

                    var ready = new ManualResetEventSlim(false);
                    int startError = 0;
                    var thread = new Thread(() => RunLoop(ready, ref startError))
                    {
                        IsBackground = true,
                        Name = ".NET File Watcher"
                    };
                    thread.Start();
                    _thread = thread;
                    ready.Wait();
                    if (startError != 0)
                    {
                        thread.Join();
                        throw new IOException("Error reading the " + _directory + " directory.", startError);
                    }
                }
                catch
                {
                    if (_thread == null)
                    {
                        if (overlapped != null) NativeMemory.Free(overlapped);
                        if (buffer != null) NativeMemory.Free(buffer);
                        if (ioEvent != 0) CloseHandle(ioEvent);
                        if (stopEvent != 0) CloseHandle(stopEvent);
                        CloseHandle(dirHandle);
                        _overlapped = null;
                        _buffer = null;
                        _ioEvent = 0;
                        _stopEvent = 0;
                        _directoryHandle = 0;
                    }
                    throw;
                }
            }

            public void Stop()
            {
                _stopped = true;
                lock (_eventQueue) _completed = true;
                nint stopEvent = Volatile.Read(ref _stopEvent);
                if (stopEvent != 0) SetEvent(stopEvent);
                Thread thread = _thread;
                if (thread != null && !ReferenceEquals(Thread.CurrentThread, thread))
                    thread.Join();
            }

            private void ResetOverlapped()
            {
                *(long*)_overlapped = 0;
                *(long*)(_overlapped + 8) = 0;
                *(long*)(_overlapped + 16) = 0;
                *(nint*)(_overlapped + 24) = _ioEvent;
                ResetEvent(_ioEvent);
            }

            private bool IssueRead(out int error)
            {
                ResetOverlapped();
                int ok = ReadDirectoryChangesW(
                    _directoryHandle,
                    _buffer,
                    _bufferSize,
                    _includeSubdirectories ? 1 : 0,
                    _notifyFilter,
                    null,
                    _overlapped,
                    null);
                if (ok != 0)
                {
                    error = 0;
                    return true;
                }
                error = Marshal.GetLastPInvokeError();
                return error == ERROR_IO_PENDING;
            }

            private void RunLoop(ManualResetEventSlim ready, ref int startError)
            {
                bool pending = false;
                try
                {
                    if (!IssueRead(out int initError))
                    {
                        startError = initError;
                        ready.Set();
                        return;
                    }
                    pending = true;
                    ready.Set();

                    nint* handles = stackalloc nint[2];
                    handles[0] = _stopEvent;
                    handles[1] = _ioEvent;

                    while (!_stopped)
                    {
                        uint wait = WaitForMultipleObjects(2, handles, 0, INFINITE);
                        if (wait == WAIT_OBJECT_0 || _stopped)
                            break;
                        if (wait != WAIT_OBJECT_0 + 1)
                        {
                            Enqueue(WindowsWatcherEvent.Error(new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError())));
                            break;
                        }

                        uint bytes = 0;
                        int ok = GetOverlappedResult(_directoryHandle, _overlapped, &bytes, 0);
                        pending = false;
                        if (ok == 0)
                        {
                            int err = Marshal.GetLastPInvokeError();
                            if (err == ERROR_OPERATION_ABORTED) break;
                            if (err == ERROR_ACCESS_DENIED)
                            {
                                Enqueue(WindowsWatcherEvent.Error(CreateWatchedDirectoryDeletedOrMovedException(_directory)));
                                break;
                            }
                            if (err == ERROR_NOTIFY_ENUM_DIR)
                            {
                                Enqueue(WindowsWatcherEvent.Error(CreateBufferOverflowException(_directory)));
                            }
                            else
                            {
                                Enqueue(WindowsWatcherEvent.Error(new System.ComponentModel.Win32Exception(err)));
                                break;
                            }
                        }
                        else if (bytes == 0)
                        {
                            Enqueue(WindowsWatcherEvent.Error(CreateBufferOverflowException(_directory)));
                        }
                        else
                        {
                            ParseEventBuffer(_buffer, bytes);
                        }

                        if (_stopped) break;
                        if (!IssueRead(out int nextError))
                        {
                            if (nextError == ERROR_ACCESS_DENIED)
                                Enqueue(WindowsWatcherEvent.Error(CreateWatchedDirectoryDeletedOrMovedException(_directory)));
                            else if (nextError != ERROR_OPERATION_ABORTED)
                                Enqueue(WindowsWatcherEvent.Error(new System.ComponentModel.Win32Exception(nextError)));
                            break;
                        }
                        pending = true;
                    }
                }
                finally
                {
                    if (pending)
                    {
                        CancelIoEx(_directoryHandle, _overlapped);
                        uint drained = 0;
                        GetOverlappedResult(_directoryHandle, _overlapped, &drained, 1);
                    }
                    nint dirHandle = Interlocked.Exchange(ref _directoryHandle, 0);
                    nint stopEvent = Interlocked.Exchange(ref _stopEvent, 0);
                    nint ioEvent = Interlocked.Exchange(ref _ioEvent, 0);
                    if (dirHandle != 0) CloseHandle(dirHandle);
                    if (stopEvent != 0) CloseHandle(stopEvent);
                    if (ioEvent != 0) CloseHandle(ioEvent);
                    if (_overlapped != null)
                    {
                        NativeMemory.Free(_overlapped);
                        _overlapped = null;
                    }
                    if (_buffer != null)
                    {
                        NativeMemory.Free(_buffer);
                        _buffer = null;
                    }
                }
            }

            private void ParseEventBuffer(byte* buffer, uint totalBytes)
            {
                string oldName = null;
                uint offset = 0;
                while (offset + 12 <= totalBytes)
                {
                    byte* entry = buffer + offset;
                    uint nextOffset = *(uint*)entry;
                    uint action = *(uint*)(entry + 4);
                    uint nameLengthBytes = *(uint*)(entry + 8);
                    if (nameLengthBytes > totalBytes - (offset + 12)) break;

                    int charCount = (int)(nameLengthBytes / 2);
                    string fileName = charCount == 0 ? string.Empty : new string((char*)(entry + 12), 0, charCount);

                    switch (action)
                    {
                        case FILE_ACTION_RENAMED_OLD_NAME:
                            oldName = fileName;
                            break;
                        case FILE_ACTION_RENAMED_NEW_NAME:
                            Enqueue(WindowsWatcherEvent.Change(WatcherChangeTypes.Renamed, fileName, oldName ?? string.Empty));
                            oldName = null;
                            break;
                        default:
                            if (!string.IsNullOrEmpty(oldName))
                            {
                                Enqueue(WindowsWatcherEvent.Change(WatcherChangeTypes.Renamed, string.Empty, oldName));
                                oldName = null;
                            }
                            switch (action)
                            {
                                case FILE_ACTION_ADDED:
                                    Enqueue(WindowsWatcherEvent.Change(WatcherChangeTypes.Created, fileName));
                                    break;
                                case FILE_ACTION_REMOVED:
                                    Enqueue(WindowsWatcherEvent.Change(WatcherChangeTypes.Deleted, fileName));
                                    break;
                                case FILE_ACTION_MODIFIED:
                                    Enqueue(WindowsWatcherEvent.Change(WatcherChangeTypes.Changed, fileName));
                                    break;
                            }
                            break;
                    }

                    if (nextOffset == 0) break;
                    if (nextOffset < 12 || nextOffset > totalBytes - offset) break;
                    offset += nextOffset;
                }
                if (!string.IsNullOrEmpty(oldName))
                    Enqueue(WindowsWatcherEvent.Change(WatcherChangeTypes.Renamed, string.Empty, oldName));
            }

            private void Enqueue(WindowsWatcherEvent ev)
            {
                lock (_eventQueue)
                {
                    if (_completed) return;
                    _eventQueue.Enqueue(ev);
                    if (_draining) return;
                    _draining = true;
                }
                ThreadPool.UnsafeQueueUserWorkItem(static w => w.DequeueEvents(), this, false);
            }

            private void DequeueEvents()
            {
                while (true)
                {
                    WindowsWatcherEvent ev;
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
                        if (ev.Type == WindowsWatcherEvent.ErrorType)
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
                            _stopped = true;
                            nint stopEvent = Volatile.Read(ref _stopEvent);
                            if (stopEvent != 0) SetEvent(stopEvent);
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
