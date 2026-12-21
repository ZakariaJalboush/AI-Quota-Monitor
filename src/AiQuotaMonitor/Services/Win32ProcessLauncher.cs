using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using AiQuotaMonitor.Providers;

namespace AiQuotaMonitor.Services;

/// <summary>
/// Creates the CLI process suspended, inside a Job Object at creation time
/// (<c>PROC_THREAD_ATTRIBUTE_JOB_LIST</c>), with only the three standard pipes inherited
/// (<c>PROC_THREAD_ATTRIBUTE_HANDLE_LIST</c>). Containment is verified before the initial
/// thread is resumed, so no CLI code can run outside the job and no descendant can escape.
/// Any failure aborts before execution; there is no uncontained fallback.
/// </summary>
internal static class Win32ProcessLauncher
{
    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const int StartfUseStdHandles = 0x00000100;

    private static readonly IntPtr ProcThreadAttributeJobList = new(0x0002000D);
    private static readonly IntPtr ProcThreadAttributeHandleList = new(0x00020002);

    private const uint HandleFlagInherit = 0x00000001;

    public static ContainedProcess Start(
        string executablePath,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string> environment,
        Win32JobObject job)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(arguments);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(job);

        if (job.IsInvalid)
        {
            throw new AgyProcessContainmentException(
                "The Job Object is not valid; the CLI was not started.");
        }

        SafeFileHandle? stdinChild = null;
        SafeFileHandle? stdoutChild = null;
        SafeFileHandle? stderrChild = null;
        FileStream? stdoutStream = null;
        FileStream? stderrStream = null;

        IntPtr attributeList = IntPtr.Zero;
        IntPtr environmentBlock = IntPtr.Zero;
        IntPtr jobHandles = IntPtr.Zero;
        IntPtr inheritedHandles = IntPtr.Zero;
        var attributeListInitialized = false;
        ProcessInformation processInformation = default;
        Process? process = null;

        try
        {
            stdinChild = CreatePipeForChildStdin();
            CreateOutputPipe(out var stdoutRead, out stdoutChild);
            CreateOutputPipe(out var stderrRead, out stderrChild);

            stdoutStream = new FileStream(stdoutRead, FileAccess.Read, bufferSize: 4096, isAsync: false);
            stderrStream = new FileStream(stderrRead, FileAccess.Read, bufferSize: 4096, isAsync: false);

            environmentBlock = BuildEnvironmentBlock(environment);

            var attributeCount = 2;
            var size = IntPtr.Zero;
            _ = InitializeProcThreadAttributeList(IntPtr.Zero, attributeCount, 0, ref size);

            if (size == IntPtr.Zero)
            {
                throw new AgyProcessContainmentException(
                    "The process attribute list could not be sized; the CLI was not started.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            attributeList = Marshal.AllocHGlobal(size);

            if (!InitializeProcThreadAttributeList(attributeList, attributeCount, 0, ref size))
            {
                throw new AgyProcessContainmentException(
                    "The process attribute list could not be created; the CLI was not started.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            attributeListInitialized = true;

            jobHandles = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(jobHandles, job.Handle);

            if (!UpdateProcThreadAttribute(
                attributeList,
                0,
                ProcThreadAttributeJobList,
                jobHandles,
                new IntPtr(IntPtr.Size),
                IntPtr.Zero,
                IntPtr.Zero))
            {
                throw new AgyProcessContainmentException(
                    "The Job Object could not be attached at process creation; the CLI was not started.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            var inherited = new[]
            {
                stdinChild.DangerousGetHandle(),
                stdoutChild.DangerousGetHandle(),
                stderrChild.DangerousGetHandle()
            };

            inheritedHandles = Marshal.AllocHGlobal(IntPtr.Size * inherited.Length);
            for (var index = 0; index < inherited.Length; index++)
            {
                Marshal.WriteIntPtr(inheritedHandles, index * IntPtr.Size, inherited[index]);
            }

            if (!UpdateProcThreadAttribute(
                attributeList,
                0,
                ProcThreadAttributeHandleList,
                inheritedHandles,
                new IntPtr(IntPtr.Size * inherited.Length),
                IntPtr.Zero,
                IntPtr.Zero))
            {
                throw new AgyProcessContainmentException(
                    "The inherited handles could not be restricted; the CLI was not started.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            var startupInfo = new StartupInfoEx
            {
                StartupInfo = new StartupInfo
                {
                    cb = Marshal.SizeOf<StartupInfoEx>(),
                    dwFlags = StartfUseStdHandles,
                    hStdInput = stdinChild.DangerousGetHandle(),
                    hStdOutput = stdoutChild.DangerousGetHandle(),
                    hStdError = stderrChild.DangerousGetHandle()
                },
                lpAttributeList = attributeList
            };

            var commandLine = BuildCommandLine(executablePath, arguments);

            if (!CreateProcess(
                executablePath,
                commandLine,
                IntPtr.Zero,
                IntPtr.Zero,
                inheritHandles: true,
                CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow | ExtendedStartupInfoPresent,
                environmentBlock,
                workingDirectory,
                ref startupInfo,
                out processInformation))
            {
                throw new AgyProcessStartException(
                    "The CLI process could not be created.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            CloseChildHandle(ref stdinChild);
            CloseChildHandle(ref stdoutChild);
            CloseChildHandle(ref stderrChild);

            if (!IsProcessInJob(processInformation.hProcess, job.Handle, out var isInJob) || !isInJob)
            {
                TerminateProcess(processInformation.hProcess, 1);
                throw new AgyProcessContainmentException(
                    "The CLI process was not contained by the Job Object and was terminated.");
            }

            try
            {
                process = Process.GetProcessById(processInformation.dwProcessId);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                TerminateProcess(processInformation.hProcess, 1);
                throw new AgyProcessContainmentException(
                    "The contained CLI process could not be observed and was terminated.",
                    ex);
            }

            if (ResumeThread(processInformation.hThread) == uint.MaxValue)
            {
                job.Terminate();
                throw new AgyProcessContainmentException(
                    "The contained CLI process could not be resumed and was terminated.",
                    new Win32Exception(Marshal.GetLastPInvokeError()));
            }

            return new ContainedProcess(process, stdoutStream, stderrStream);
        }
        catch
        {
            if (process is not null)
            {
                process.Dispose();
            }
            else if (processInformation.hProcess != IntPtr.Zero)
            {
                TerminateProcess(processInformation.hProcess, 1);
            }

            stdoutStream?.Dispose();
            stderrStream?.Dispose();
            throw;
        }
        finally
        {
            CloseChildHandle(ref stdinChild);
            CloseChildHandle(ref stdoutChild);
            CloseChildHandle(ref stderrChild);

            if (attributeListInitialized)
            {
                DeleteProcThreadAttributeList(attributeList);
            }

            Free(ref attributeList);
            Free(ref environmentBlock);
            Free(ref jobHandles);
            Free(ref inheritedHandles);

            if (processInformation.hThread != IntPtr.Zero)
            {
                CloseHandle(processInformation.hThread);
            }

            if (processInformation.hProcess != IntPtr.Zero)
            {
                CloseHandle(processInformation.hProcess);
            }
        }
    }

    private static SafeFileHandle CreatePipeForChildStdin()
    {
        CreatePipe(out var read, out var write);

        var inheritedRead = new SafeFileHandle(read, ownsHandle: true);
        var parentWrite = new SafeFileHandle(write, ownsHandle: true);

        // The child sees end-of-input immediately; no command can be injected over stdin.
        parentWrite.Dispose();
        return inheritedRead;
    }

    private static void CreateOutputPipe(out SafeFileHandle read, out SafeFileHandle write)
    {
        CreatePipe(out var readPointer, out var writePointer);

        read = new SafeFileHandle(readPointer, ownsHandle: true);
        write = new SafeFileHandle(writePointer, ownsHandle: true);

        if (!SetHandleInformation(read.DangerousGetHandle(), HandleFlagInherit, 0))
        {
            read.Dispose();
            write.Dispose();
            throw new AgyProcessStartException(
                "The process pipe could not be protected from inheritance.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    private static void CreatePipe(out IntPtr read, out IntPtr write)
    {
        var attributes = new SecurityAttributes
        {
            Length = Marshal.SizeOf<SecurityAttributes>(),
            InheritHandle = 1
        };

        if (!CreatePipeNative(out read, out write, ref attributes, 0))
        {
            throw new AgyProcessStartException(
                "The process pipes could not be created.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    private static IntPtr BuildEnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var block = new StringBuilder();

        foreach (var pair in environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            block.Append(pair.Key).Append('=').Append(pair.Value).Append('\0');
        }

        block.Append('\0');
        return Marshal.StringToHGlobalUni(block.ToString());
    }

    private static StringBuilder BuildCommandLine(string executablePath, IReadOnlyList<string> arguments)
    {
        var commandLine = new StringBuilder();
        AppendArgument(commandLine, executablePath);

        foreach (var argument in arguments)
        {
            commandLine.Append(' ');
            AppendArgument(commandLine, argument);
        }

        return commandLine;
    }

    /// <summary>Standard Windows command-line quoting; arguments are fixed, never user text.</summary>
    private static void AppendArgument(StringBuilder builder, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny([' ', '\t', '"']) < 0)
        {
            builder.Append(argument);
            return;
        }

        builder.Append('"');
        var backslashes = 0;

        foreach (var character in argument)
        {
            if (character == '\\')
            {
                backslashes++;
                continue;
            }

            if (character == '"')
            {
                builder.Append('\\', (backslashes * 2) + 1);
                builder.Append('"');
            }
            else
            {
                builder.Append('\\', backslashes);
                builder.Append(character);
            }

            backslashes = 0;
        }

        builder.Append('\\', backslashes * 2);
        builder.Append('"');
    }

    private static void CloseChildHandle(ref SafeFileHandle? handle)
    {
        handle?.Dispose();
        handle = null;
    }

    private static void Free(ref IntPtr pointer)
    {
        if (pointer != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(pointer);
            pointer = IntPtr.Zero;
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreatePipe", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipeNative(
        out IntPtr readPipe,
        out IntPtr writePipe,
        ref SecurityAttributes pipeAttributes,
        uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(
        IntPtr attributeList,
        int attributeCount,
        int flags,
        ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(
        IntPtr attributeList,
        uint flags,
        IntPtr attribute,
        IntPtr value,
        IntPtr size,
        IntPtr previousValue,
        IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr attributeList);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(
        string? applicationName,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfoEx startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(
        IntPtr process,
        IntPtr job,
        [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr SecurityDescriptor;
        public int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr lpAttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }
}

/// <summary>
/// A CLI process that is verified to be inside its Job Object. Disposing closes the pipes and
/// process handle; the caller keeps the Job Object and closes it to terminate any descendants.
/// </summary>
internal sealed class ContainedProcess : IDisposable
{
    private readonly Process _process;
    private readonly FileStream _standardOutput;
    private readonly FileStream _standardError;

    internal ContainedProcess(Process process, FileStream standardOutput, FileStream standardError)
    {
        _process = process;
        _standardOutput = standardOutput;
        _standardError = standardError;
    }

    public Process Process => _process;

    public Stream StandardOutput => _standardOutput;

    public Stream StandardError => _standardError;

    public void Dispose()
    {
        _standardOutput.Dispose();
        _standardError.Dispose();
        _process.Dispose();
    }
}
