using System.Diagnostics;
using System.Runtime.InteropServices;
using RolloutBay.Domain.Abstractions;
using RolloutBay.Infrastructure.Security;

namespace RolloutBay.Infrastructure.Execution;

/// <summary>
/// Executes child processes without shell interpretation (<c>UseShellExecute = false</c>,
/// <c>ArgumentList</c>) inside a Win32 Job Object so timeouts and cancellations
/// reliably terminate the entire process tree without leaving orphan child processes.
/// When the started process hands its work to a child and exits (NSIS uninstallers, bootstrappers),
/// the runner waits for that child instead of killing it.
/// </summary>
public sealed class ProcessJobRunner : IProcessRunner
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x00002000;
    private const int JobObjectBasicAccountingInformation = 1;
    private const int MaxCapturedOutputChars = 512 * 1024;

    private readonly TimeSpan _handOffGracePeriod;
    private readonly bool _isElevated;
    private readonly Func<string> _createElevatedTemp;

    /// <param name="handOffGracePeriod">
    /// How long to wait for child processes after the started process exits (default 30 seconds).
    /// Bounded because some installers finish by launching the installed application.
    /// </param>
    /// <param name="isElevated">Child processes get a clean environment when true; detected from this process by default.</param>
    /// <param name="createElevatedTemp">Provides the TEMP folder of that environment.</param>
    public ProcessJobRunner(TimeSpan? handOffGracePeriod = null, bool? isElevated = null, Func<string>? createElevatedTemp = null)
    {
        _createElevatedTemp = createElevatedTemp ?? ProtectedFolders.EnsureTemp;
        _isElevated = isElevated ?? System.Environment.IsPrivilegedProcess;
        _handOffGracePeriod = handOffGracePeriod ?? TimeSpan.FromSeconds(30);
    }

    public async Task<ProcessExecutionResult> RunAsync(
        ProcessExecutionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.FileName);

        var timeoutSeconds = request.TimeoutSeconds > 0 ? request.TimeoutSeconds : 300;
        var stopwatch = Stopwatch.StartNew();

        var startInfo = new ProcessStartInfo
        {
            FileName = request.FileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (request.Utf8Output)
        {
            startInfo.StandardOutputEncoding = System.Text.Encoding.UTF8;
            startInfo.StandardErrorEncoding = System.Text.Encoding.UTF8;
        }

        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            startInfo.WorkingDirectory = request.WorkingDirectory;
        }

        if (request.RawArguments is not null)
        {
            ValidateArgument(request.RawArguments);
            startInfo.Arguments = request.RawArguments;
        }
        else
        {
            foreach (var arg in request.Arguments)
            {
                ValidateArgument(arg);
                startInfo.ArgumentList.Add(arg);
            }
        }

        if (_isElevated)
        {
            startInfo.Environment.Clear();
            foreach (var (name, value) in ElevatedProcessEnvironment.Create(_createElevatedTemp()))
            {
                startInfo.Environment[name] = value;
            }
        }

        if (request.EnvironmentVariables is not null)
        {
            foreach (var kv in request.EnvironmentVariables)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key))
                {
                    ValidateArgument(kv.Value);
                    startInfo.Environment[kv.Key] = kv.Value;
                }
            }
        }

        using var process = new Process { StartInfo = startInfo };
        var jobHandle = IntPtr.Zero;

        try
        {
            if (OperatingSystem.IsWindows())
            {
                jobHandle = CreateKillOnCloseJobObject();
            }

            if (!process.Start())
            {
                throw new InvalidOperationException($"Failed to start process '{request.FileName}'.");
            }

            if (jobHandle != IntPtr.Zero)
            {
                // Best-effort assignment; if the host process is already in a nested restricted job,
                // Process.Kill(entireProcessTree: true) still acts as fallback.
                _ = AssignProcessToJobObject(jobHandle, process.Handle);
            }

            var stdoutTask = ReadBoundedAsync(process.StandardOutput, MaxCapturedOutputChars);
            var stderrTask = ReadBoundedAsync(process.StandardError, MaxCapturedOutputChars);

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

            var timedOut = false;
            try
            {
                await process.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                await WaitForChildProcessesAsync(jobHandle, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                timedOut = true;
                TerminateProcessTree(process, jobHandle);
            }
            catch (OperationCanceledException)
            {
                TerminateProcessTree(process, jobHandle);
                throw;
            }

            var stdout = await SafeReadOutputAsync(stdoutTask).ConfigureAwait(false);
            var stderr = await SafeReadOutputAsync(stderrTask).ConfigureAwait(false);

            if (!timedOut && jobHandle != IntPtr.Zero)
            {
                // The started process succeeded or failed on its own; children that are still busy must not be cut off.
                _ = SetJobLimitFlags(jobHandle, 0);
            }

            stopwatch.Stop();
            var exitCode = timedOut ? -1 : process.ExitCode;

            return new ProcessExecutionResult(
                ExitCode: exitCode,
                TimedOut: timedOut,
                StandardOutput: stdout,
                StandardError: stderr,
                Duration: stopwatch.Elapsed);
        }
        finally
        {
            if (jobHandle != IntPtr.Zero)
            {
                _ = CloseHandle(jobHandle);
            }
        }
    }

    private async Task WaitForChildProcessesAsync(IntPtr jobHandle, CancellationToken cancellationToken)
    {
        var waited = Stopwatch.StartNew();
        while (jobHandle != IntPtr.Zero
            && waited.Elapsed < _handOffGracePeriod
            && QueryInformationJobObject(
                jobHandle,
                JobObjectBasicAccountingInformation,
                out var accounting,
                (uint)Marshal.SizeOf<JobObjectBasicAccountingInformationStruct>(),
                IntPtr.Zero)
            && accounting.ActiveProcesses > 0)
        {
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ValidateArgument(string argument)
    {
        if (argument.Contains('\0', StringComparison.Ordinal)
            || argument.Contains('\r', StringComparison.Ordinal)
            || argument.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("Process argument contains forbidden control characters.");
        }
    }

    private static void TerminateProcessTree(Process process, IntPtr jobHandle)
    {
        if (jobHandle != IntPtr.Zero)
        {
            _ = TerminateJobObject(jobHandle, 1);
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Process already exited.
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int maxChars)
    {
        var sb = new System.Text.StringBuilder(Math.Min(4096, maxChars));
        var buffer = new char[4096];
        var truncated = false;

        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                if (sb.Length < maxChars)
                {
                    var take = Math.Min(read, maxChars - sb.Length);
                    sb.Append(buffer, 0, take);
                    if (take < read) truncated = true;
                }
                else
                {
                    truncated = true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Pipe closed cleanly during teardown.
        }

        if (truncated)
        {
            sb.Append("\n...[output truncated at 512 KB security cap]...");
        }

        return sb.ToString();
    }

    private static async Task<string> SafeReadOutputAsync(Task<string> outputTask)
    {
        try
        {
            return await outputTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException)
        {
            return string.Empty;
        }
    }

    private static IntPtr CreateKillOnCloseJobObject()
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (!SetJobLimitFlags(handle, JobObjectLimitKillOnJobClose))
        {
            _ = CloseHandle(handle);
            return IntPtr.Zero;
        }

        return handle;
    }

    private static bool SetJobLimitFlags(IntPtr jobHandle, uint limitFlags)
    {
        var extendedInfo = new JobObjectExtendedLimitInformationStruct
        {
            BasicLimitInformation = new JobObjectBasicLimitInformationStruct
            {
                LimitFlags = limitFlags
            }
        };

        var length = Marshal.SizeOf<JobObjectExtendedLimitInformationStruct>();
        var infoPtr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(extendedInfo, infoPtr, false);
            return SetInformationJobObject(jobHandle, JobObjectExtendedLimitInformation, infoPtr, (uint)length);
        }
        finally
        {
            Marshal.FreeHGlobal(infoPtr);
        }
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        IntPtr lpJobObjectInformation,
        uint cbJobObjectInformationLength);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(
        IntPtr hJob,
        int jobObjectInformationClass,
        out JobObjectBasicAccountingInformationStruct lpJobObjectInformation,
        uint cbJobObjectInformationLength,
        IntPtr lpReturnLength);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr hJob, uint uExitCode);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicAccountingInformationStruct
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformationStruct
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCountersStruct
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformationStruct
    {
        public JobObjectBasicLimitInformationStruct BasicLimitInformation;
        public IoCountersStruct IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
