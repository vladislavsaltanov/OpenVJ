using System.Collections.Concurrent;
using System.Diagnostics;
using OpenVJ.Platform.Contract;
using OpenVJ.Plugin.Contract;

namespace OpenVJ.Desktop.Rendering;

/// <summary>
/// Owns secondary monitor and clean output-window swapchains plus render-thread GPU cleanup tasks.
/// Every <see cref="IMonitorOutput"/> create, resize, present and dispose runs strictly on the render thread
/// (or during shutdown drain after the loop exits) so GPU contexts are never touched cross-thread.
/// </summary>
internal sealed class OutputSurfaceCoordinator
{
    private const long NoPendingResize = 0;

    private readonly Func<nint, int, int, IMonitorOutput>? _createMonitorOutput;
    private readonly ConcurrentQueue<OutputCommand> _outputCommands = new();
    private readonly ConcurrentQueue<(Action Cleanup, TaskCompletionSource Done)> _gpuCleanups = new();
    private readonly object _shutdownDrainGate = new();

    private IMonitorOutput? _monitor;
    private IMonitorOutput? _outputWindow;
    private long _pendingOutputResize = NoPendingResize;

    public OutputSurfaceCoordinator(Func<nint, int, int, IMonitorOutput>? createMonitorOutput)
    {
        _createMonitorOutput = createMonitorOutput;
    }

    public bool IsMonitorAvailable => _monitor is { IsAvailable: true };

    public bool HasPendingWork =>
        !_outputCommands.IsEmpty
        || !_gpuCleanups.IsEmpty
        || Interlocked.Read(ref _pendingOutputResize) != NoPendingResize;

    public Task<bool> AttachMonitorAsync(nint hwnd, int width, int height, Func<bool> isActive, Func<bool> isShuttingDown)
        => EnqueueAttachAsync(OutputSlot.Monitor, hwnd, width, height, isActive, isShuttingDown);

    public Task DetachMonitorAsync(Func<bool> isActive, Func<bool> isShuttingDown)
        => EnqueueDetachAsync(OutputSlot.Monitor, isActive, isShuttingDown);

    public Task<bool> AttachOutputWindowAsync(nint hwnd, int width, int height, Func<bool> isActive, Func<bool> isShuttingDown)
        => EnqueueAttachAsync(OutputSlot.OutputWindow, hwnd, width, height, isActive, isShuttingDown);

    public Task DetachOutputWindowAsync(Func<bool> isActive, Func<bool> isShuttingDown)
        => EnqueueDetachAsync(OutputSlot.OutputWindow, isActive, isShuttingDown);

    public void ResizeOutputWindow(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return;

        Interlocked.Exchange(ref _pendingOutputResize, ((long)width << 32) | (uint)height);
    }

    public Task RunGpuCleanupAsync(Action cleanup, Func<bool> isActive, Func<bool> isShuttingDown)
    {
        ArgumentNullException.ThrowIfNull(cleanup);
        if (!isActive())
        {
            cleanup();
            return Task.CompletedTask;
        }

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _gpuCleanups.Enqueue((cleanup, tcs));
        if (isShuttingDown())
            DrainOnShutdown();
        return tcs.Task;
    }

    public void ProcessPending(bool stopSignaled)
    {
        ProcessOutputCommands(stopSignaled);
        ProcessGpuCleanups();
        ApplyPendingOutputResize();
    }

    public void ProcessPendingIfAny(bool stopSignaled)
    {
        if (!_outputCommands.IsEmpty)
            ProcessOutputCommands(stopSignaled);
        if (!_gpuCleanups.IsEmpty)
            ProcessGpuCleanups();
        if (Interlocked.Read(ref _pendingOutputResize) != NoPendingResize)
            ApplyPendingOutputResize();
    }

    public void Present(GpuTextureRef frame)
    {
        PresentToSlot(ref _monitor, frame, "monitor");
        PresentToSlot(ref _outputWindow, frame, "output");
    }

    public void DrainOnShutdown()
    {
        lock (_shutdownDrainGate)
        {
            DisposeOutputSafe(ref _monitor, "monitor");
            DisposeOutputSafe(ref _outputWindow, "output");
            while (_outputCommands.TryDequeue(out OutputCommand cmd))
            {
                cmd.Attached?.TrySetResult(false);
                cmd.Detached?.TrySetResult();
            }

            ProcessGpuCleanups();
        }
    }

    private Task<bool> EnqueueAttachAsync(
        OutputSlot slot, nint hwnd, int width, int height, Func<bool> isActive, Func<bool> isShuttingDown)
    {
        if (_createMonitorOutput is null || !isActive())
            return Task.FromResult(false);

        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _outputCommands.Enqueue(new OutputCommand(slot, Attach: true, hwnd, width, height, tcs, null));
        if (isShuttingDown())
            DrainOnShutdown();
        return tcs.Task;
    }

    private Task EnqueueDetachAsync(OutputSlot slot, Func<bool> isActive, Func<bool> isShuttingDown)
    {
        if (!isActive())
        {
            DrainOnShutdown();
            return Task.CompletedTask;
        }

        TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _outputCommands.Enqueue(new OutputCommand(slot, Attach: false, 0, 0, 0, null, tcs));
        if (isShuttingDown())
            DrainOnShutdown();
        return tcs.Task;
    }

    private void ProcessOutputCommands(bool stopSignaled)
    {
        while (_outputCommands.TryDequeue(out OutputCommand cmd))
        {
            ref IMonitorOutput? target = ref (cmd.Slot == OutputSlot.Monitor ? ref _monitor : ref _outputWindow);
            string label = cmd.Slot == OutputSlot.Monitor ? "monitor" : "output";
            if (!cmd.Attach)
            {
                if (cmd.Slot == OutputSlot.OutputWindow)
                    Interlocked.Exchange(ref _pendingOutputResize, NoPendingResize);
                DisposeOutputSafe(ref target, label);
                cmd.Detached?.TrySetResult();
                continue;
            }

            DisposeOutputSafe(ref target, label);
            if (_createMonitorOutput is null || stopSignaled)
            {
                cmd.Attached?.TrySetResult(false);
                continue;
            }

            try
            {
                target = _createMonitorOutput(cmd.Hwnd, cmd.Width, cmd.Height);
                if (cmd.Slot == OutputSlot.OutputWindow)
                    Interlocked.Exchange(ref _pendingOutputResize, NoPendingResize);
                cmd.Attached?.TrySetResult(true);
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"[{label}] create failed: {exception.GetType().Name}: {exception.Message}");
                target = null;
                cmd.Attached?.TrySetResult(false);
            }
        }
    }

    private void ApplyPendingOutputResize()
    {
        long packed = Interlocked.Exchange(ref _pendingOutputResize, NoPendingResize);
        if (packed == NoPendingResize || _outputWindow is not { IsAvailable: true } output)
            return;

        int width = (int)(packed >> 32);
        int height = (int)(packed & 0xFFFF_FFFF);
        try
        {
            output.Resize(width, height);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[output] resize failed, detaching: {exception.GetType().Name}: {exception.Message}");
            DisposeOutputSafe(ref _outputWindow, "output");
        }
    }

    private void ProcessGpuCleanups()
    {
        while (_gpuCleanups.TryDequeue(out (Action Cleanup, TaskCompletionSource Done) item))
        {
            try
            {
                item.Cleanup();
            }
            catch (Exception exception)
            {
                Trace.WriteLine($"[render] GPU cleanup failed: {exception.GetType().Name}: {exception.Message}");
            }
            finally
            {
                item.Done.TrySetResult();
            }
        }
    }

    private static void PresentToSlot(ref IMonitorOutput? slot, GpuTextureRef frame, string label)
    {
        IMonitorOutput? output = slot;
        if (output is not { IsAvailable: true })
            return;

        bool presented;
        try
        {
            presented = output.Present(frame);
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[{label}] present threw, detaching: {exception.GetType().Name}: {exception.Message}");
            DisposeOutputSafe(ref slot, label);
            return;
        }

        if (presented)
            return;

        Trace.WriteLine($"[{label}] output lost, detaching");
        DisposeOutputSafe(ref slot, label);
    }

    private static void DisposeOutputSafe(ref IMonitorOutput? slot, string label)
    {
        IMonitorOutput? owned = slot;
        slot = null;
        if (owned is null)
            return;

        try
        {
            owned.Dispose();
        }
        catch (Exception exception)
        {
            Trace.WriteLine($"[{label}] teardown failed: {exception.Message}");
        }
    }

    private enum OutputSlot { Monitor, OutputWindow }

    private readonly record struct OutputCommand(
        OutputSlot Slot,
        bool Attach,
        nint Hwnd,
        int Width,
        int Height,
        TaskCompletionSource<bool>? Attached,
        TaskCompletionSource? Detached);
}
