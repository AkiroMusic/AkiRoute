using System.Diagnostics;

namespace Akiroute.Services;

/// <summary>
/// Minimal process seam for <see cref="XrayService"/>: the production adapter
/// wraps <see cref="Process"/>, while lifecycle tests supply a controllable fake
/// whose exit timing is driven by barriers instead of sleeps.
/// </summary>
internal interface IEngineProcess : IDisposable
{
    event EventHandler? Exited;
    event EventHandler<string>? OutputLine;

    bool HasExited { get; }
    int Id { get; }
    int ExitCode { get; }

    bool Start(ProcessStartInfo startInfo);
    void BeginOutputRead();
    void KillTree();

    /// <summary>Flushes async output readers after exit; never throws.</summary>
    void WaitForOutputDrain(int milliseconds);

    /// <summary>Waits up to <paramref name="timeout"/>; true when exit was observed.</summary>
    Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>Creates engine processes; injectable for lifecycle tests.</summary>
internal interface IEngineProcessFactory
{
    IEngineProcess Create();
}

/// <summary>Production factory for real xray processes.</summary>
internal sealed class SystemEngineProcessFactory : IEngineProcessFactory
{
    public IEngineProcess Create() => new SystemEngineProcess();
}

/// <summary>Adapter over <see cref="Process"/>; all members are exception-safe.</summary>
internal sealed class SystemEngineProcess : IEngineProcess
{
    private readonly Process _process = new() { EnableRaisingEvents = true };

    public SystemEngineProcess()
    {
        _process.Exited += (_, _) => Exited?.Invoke(this, EventArgs.Empty);
        _process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                OutputLine?.Invoke(this, e.Data);
            }
        };
        _process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                OutputLine?.Invoke(this, e.Data);
            }
        };
    }

    public event EventHandler? Exited;
    public event EventHandler<string>? OutputLine;

    public bool HasExited
    {
        get
        {
            try
            {
                return _process.HasExited;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                return true;
            }
        }
    }

    public int Id
    {
        get
        {
            try
            {
                return _process.Id;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                return -1;
            }
        }
    }

    public int ExitCode
    {
        get
        {
            try
            {
                return _process.ExitCode;
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                return -1;
            }
        }
    }

    public bool Start(ProcessStartInfo startInfo)
    {
        _process.StartInfo = startInfo;
        return _process.Start();
    }

    public void BeginOutputRead()
    {
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    public void KillTree()
    {
        try
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
        }
    }

    public void WaitForOutputDrain(int milliseconds)
    {
        try
        {
            _process.WaitForExit(milliseconds);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    public async Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            var waitTask = _process.WaitForExitAsync(CancellationToken.None);
            var completed = await Task.WhenAny(waitTask, Task.Delay(timeout, cancellationToken)).ConfigureAwait(false);
            if (completed != waitTask)
            {
                // Observe a late fault so an abandoned wait never surfaces as unobserved.
                _ = waitTask.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
        {
            return true;
        }
    }

    public void Dispose() => _process.Dispose();
}
