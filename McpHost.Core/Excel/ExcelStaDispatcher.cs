using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace McpHost.Core.Excel;

internal sealed class ExcelStaDispatcher : IDisposable
{
    private readonly ConcurrentQueue<Action> _queue = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly Thread _thread;
    private bool _disposed;

    public ExcelStaDispatcher()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        _thread = new Thread(Run) { IsBackground = true, Name = "McpHost Excel COM STA" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken)
    {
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

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Message
    { public IntPtr Hwnd; public uint Id; public IntPtr WParam, LParam; public uint Time; public Point Position; public uint Private; }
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
}
