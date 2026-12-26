using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace McpHost.Core.Outlook;

public sealed class OutlookStaDispatcher : IDisposable
{
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private bool _disposed;

    public OutlookStaDispatcher()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Classic Outlook requires Windows.");
        _thread = new Thread(Run) { IsBackground = true, Name = "McpHost Outlook COM STA" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_queue)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _queue.Enqueue(() =>
            {
                if (cancellationToken.IsCancellationRequested) { source.TrySetCanceled(cancellationToken); return; }
                try { source.TrySetResult(action()); }
                catch (Exception error) { source.TrySetException(error); }
            });
            _signal.Set();
        }
        return source.Task;
    }

    private void Run()
    {
        // Initialize this STA's Windows message queue, then pump it while idle.
        PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
        var handles = new[] { _signal.SafeWaitHandle.DangerousGetHandle() };
        while (true)
        {
            while (_queue.TryDequeue(out var action)) action();
            lock (_queue) if (_disposed && _queue.IsEmpty) break;
            var result = MsgWaitForMultipleObjectsEx(1, handles, uint.MaxValue, 0x04FF, 0x0004);
            if (result == 1)
                while (PeekMessage(out var message, IntPtr.Zero, 0, 0, 1))
                { TranslateMessage(ref message); DispatchMessage(ref message); }
        }
    }

    public void Dispose()
    {
        lock (_queue)
        {
            if (_disposed) return;
            _disposed = true;
            _signal.Set();
        }
        if (Thread.CurrentThread != _thread && !_thread.Join(TimeSpan.FromSeconds(15))) return;
        _signal.Dispose();
    }

    internal static object GetRunningOutlook()
    {
        var hr = CLSIDFromProgID("Outlook.Application", out var clsid);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        hr = GetActiveObject(ref clsid, IntPtr.Zero, out var instance);
        if (hr < 0) Marshal.ThrowExceptionForHR(hr);
        return instance;
    }

    [DllImport("ole32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int CLSIDFromProgID(string progId, out Guid clsid);
    [DllImport("oleaut32.dll", PreserveSig = true)]
    private static extern int GetActiveObject(ref Guid clsid, IntPtr reserved, [MarshalAs(UnmanagedType.Interface)] out object instance);
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public IntPtr Hwnd;
        public uint Id;
        public IntPtr WParam, LParam;
        public uint Time;
        public Point Position;
        public uint Private;
    }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessage(out Message message, IntPtr window, uint first, uint last, uint remove);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll")]
    private static extern uint MsgWaitForMultipleObjectsEx(uint count, IntPtr[] handles, uint milliseconds, uint wakeMask, uint flags);

    internal static void Release(object? value)
    {
        if (OperatingSystem.IsWindows() && value is not null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value);
    }
}
