using Grimoire.Utils;
using Microsoft.Win32.SafeHandles;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Grimoire.Clients.NativeRuffle
{
    /// <summary>
    /// Starts one native Ruffle engine. Tests inject a fake through this
    /// seam; the real implementation is <see cref="NativeRuffleEngineLauncher"/>.
    /// </summary>
    internal interface INativeRuffleEngineLauncher
    {
        /// <summary>
        /// Starts the engine inside its own job object, or throws. The engine
        /// must never run outside a job.
        /// </summary>
        INativeRuffleEngineProcess Start(NativeRuffleLaunchRequest request);
    }

    /// <summary>A started engine and the job that owns it.</summary>
    internal interface INativeRuffleEngineProcess : IDisposable
    {
        int Id { get; }

        bool HasExited { get; }

        /// <summary>The exit code once the process has exited, otherwise null.</summary>
        int? ExitCode { get; }

        /// <summary>Raised on a thread-pool thread when the process exits.</summary>
        event EventHandler Exited;

        /// <summary>Undoes the engine's own HIGH_PRIORITY_CLASS.</summary>
        void SetNormalPriority();

        bool WaitForExit(int timeoutMilliseconds);

        /// <summary>Kills every process in the engine's job.</summary>
        void Terminate();
    }

    internal sealed class NativeRuffleLaunchRequest
    {
        internal NativeRuffleLaunchRequest(IList<string> arguments, string workingDirectory)
        {
            if (arguments == null)
                throw new ArgumentNullException(nameof(arguments));
            Arguments = new ReadOnlyCollection<string>(arguments.ToArray());
            WorkingDirectory = workingDirectory;
        }

        /// <summary>Arguments without the program name; never logged.</summary>
        public ReadOnlyCollection<string> Arguments { get; }

        public string WorkingDirectory { get; }

        /// <summary>The value that follows <paramref name="flag"/>, or null.</summary>
        public string GetArgument(string flag)
        {
            for (int index = 0; index + 1 < Arguments.Count; index++)
            {
                if (string.Equals(Arguments[index], flag, StringComparison.Ordinal))
                    return Arguments[index + 1];
            }
            return null;
        }
    }

    /// <summary>
    /// Real launcher: verified engine, scrubbed environment, no output
    /// redirection, and a job object assigned immediately after start.
    /// </summary>
    internal sealed class NativeRuffleEngineLauncher : INativeRuffleEngineLauncher
    {
        private readonly string applicationDirectory;
        private readonly string executableOverride;

        internal NativeRuffleEngineLauncher()
            : this(AppPaths.ApplicationDirectory, null)
        {
        }

        /// <param name="applicationDirectory">The folder that holds RuffleNative.</param>
        /// <param name="executableOverride">
        /// Test-only: another executable (a fake engine) started through the
        /// same process, environment, and job path. The engine integrity
        /// check is skipped for it; the Mods refusal is not.
        /// </param>
        internal NativeRuffleEngineLauncher(string applicationDirectory, string executableOverride)
        {
            if (string.IsNullOrWhiteSpace(applicationDirectory))
                throw new ArgumentException("An application directory is required.", nameof(applicationDirectory));
            this.applicationDirectory = applicationDirectory;
            this.executableOverride = string.IsNullOrWhiteSpace(executableOverride) ? null : executableOverride;
        }

        public INativeRuffleEngineProcess Start(NativeRuffleLaunchRequest request)
        {
            if (request == null)
                throw new ArgumentNullException(nameof(request));

            string executable;
            if (executableOverride != null)
            {
                NativeRuffleEngineInstallation.ThrowIfModsPresent(applicationDirectory);
                executable = executableOverride;
            }
            else
            {
                executable = NativeRuffleEngineInstallation.RequireVerifiedEngine(applicationDirectory);
            }

            ProcessStartInfo startInfo = new ProcessStartInfo(executable, NativeRuffleProtocol.BuildCommandLine(request.Arguments))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                ErrorDialog = false,
                // The engine writes its own log under <slot>\cache\log; its
                // output is never redirected or copied into host logs.
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false,
                WorkingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                    ? Path.GetDirectoryName(executable)
                    : request.WorkingDirectory
            };
            NativeRuffleEngineEnvironment.Apply(startInfo.EnvironmentVariables);

            NativeRuffleJobObject job = NativeRuffleJobObject.Create();
            Process process = null;
            try
            {
                process = new Process { StartInfo = startInfo };
                if (!process.Start())
                    throw new InvalidOperationException("The native Ruffle engine could not be started.");
                if (!job.TryAssign(process))
                {
                    TryKill(process);
                    throw new InvalidOperationException("The native Ruffle engine could not be placed in its job object.");
                }
                return new NativeRuffleEngineProcess(process, job);
            }
            catch
            {
                job.Dispose();
                process?.Dispose();
                throw;
            }
        }

        private static void TryKill(Process process)
        {
            try
            {
                process.Kill();
                process.WaitForExit(1000);
            }
            catch (Exception exception) when (exception is InvalidOperationException || exception is Win32Exception)
            {
            }
        }
    }

    internal sealed class NativeRuffleEngineProcess : INativeRuffleEngineProcess
    {
        private readonly Process process;
        private readonly NativeRuffleJobObject job;
        private int disposed;

        internal NativeRuffleEngineProcess(Process process, NativeRuffleJobObject job)
        {
            this.process = process ?? throw new ArgumentNullException(nameof(process));
            this.job = job ?? throw new ArgumentNullException(nameof(job));
            Id = process.Id;
            process.Exited += Process_Exited;
            process.EnableRaisingEvents = true;
        }

        public int Id { get; }

        public bool HasExited
        {
            get
            {
                try
                {
                    return process.HasExited;
                }
                catch (Exception exception) when (exception is InvalidOperationException || exception is Win32Exception)
                {
                    return true;
                }
            }
        }

        public int? ExitCode
        {
            get
            {
                try
                {
                    return process.HasExited ? process.ExitCode : (int?)null;
                }
                catch (Exception exception) when (exception is InvalidOperationException || exception is Win32Exception)
                {
                    return null;
                }
            }
        }

        public event EventHandler Exited;

        private void Process_Exited(object sender, EventArgs e)
        {
            Exited?.Invoke(this, EventArgs.Empty);
        }

        public void SetNormalPriority()
        {
            process.PriorityClass = ProcessPriorityClass.Normal;
        }

        public bool WaitForExit(int timeoutMilliseconds)
        {
            try
            {
                return process.WaitForExit(timeoutMilliseconds);
            }
            catch (Exception exception) when (exception is InvalidOperationException || exception is Win32Exception)
            {
                return true;
            }
        }

        public void Terminate()
        {
            job.Terminate();
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            process.Exited -= Process_Exited;
            // KILL_ON_JOB_CLOSE: closing the last job handle ends the engine.
            job.Dispose();
            process.Dispose();
        }
    }

    /// <summary>
    /// One job per engine: kill on close, and an active-process limit of one
    /// so the engine cannot respawn itself (its graphics-change restart) or
    /// start other programs.
    /// </summary>
    internal sealed class NativeRuffleJobObject : IDisposable
    {
        internal const uint JobObjectLimitActiveProcess = 0x00000008;
        internal const uint JobObjectLimitKillOnJobClose = 0x00002000;
        private const int JobObjectExtendedLimitInformation = 9;
        private const uint TerminatedExitCode = 1;

        private readonly SafeJobHandle handle;

        private NativeRuffleJobObject(SafeJobHandle handle)
        {
            this.handle = handle;
        }

        internal static NativeRuffleJobObject Create()
        {
            SafeJobHandle handle = CreateJobObject(IntPtr.Zero, null);
            if (handle == null || handle.IsInvalid)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The native Ruffle job object could not be created.");

            JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            limits.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose | JobObjectLimitActiveProcess;
            limits.BasicLimitInformation.ActiveProcessLimit = 1;
            if (!SetInformationJobObject(
                handle,
                JobObjectExtendedLimitInformation,
                ref limits,
                (uint)Marshal.SizeOf(typeof(JOBOBJECT_EXTENDED_LIMIT_INFORMATION))))
            {
                int error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error, "The native Ruffle job limits could not be set.");
            }
            return new NativeRuffleJobObject(handle);
        }

        internal bool TryAssign(Process process)
        {
            if (handle.IsClosed)
                return false;
            try
            {
                bool assigned = AssignProcessToJobObject(handle, process.Handle);
                GC.KeepAlive(process);
                return assigned;
            }
            catch (Exception exception) when (exception is InvalidOperationException || exception is Win32Exception)
            {
                return false;
            }
        }

        internal void Terminate()
        {
            try
            {
                if (!handle.IsClosed)
                    TerminateJobObject(handle, TerminatedExitCode);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            handle.Dispose();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IO_COUNTERS
        {
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
            public IO_COUNTERS IoInfo;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            private SafeJobHandle()
                : base(true)
            {
            }

            protected override bool ReleaseHandle()
            {
                return CloseHandle(handle);
            }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeJobHandle CreateJobObject(IntPtr jobAttributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(
            SafeJobHandle job,
            int informationClass,
            ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION information,
            uint informationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeJobHandle job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool TerminateJobObject(SafeJobHandle job, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);
    }

    /// <summary>Environment policy for the engine process.</summary>
    internal static class NativeRuffleEngineEnvironment
    {
        /// <summary>
        /// The engine's own safe default. It overrides an inherited value
        /// and the engine's verbose-log flag file, which would log AQW
        /// traces including account details.
        /// </summary>
        internal const string RustLog =
            "warn,ruffle_desktop=info,ruffle_aqw_perf=info,ruffle_core=warn,ruffle_core::avm2=off,ruffle_core::stub=off,avm_trace=off";

        internal static void Apply(StringDictionary environment)
        {
            if (environment == null)
                throw new ArgumentNullException(nameof(environment));
            // RUFFLE_* and GRIMCODEX_* are engine test switches and restart
            // markers; none may reach an embedded engine.
            List<string> scrubbed = environment.Keys
                .Cast<string>()
                .Where(IsScrubbed)
                .ToList();
            foreach (string name in scrubbed)
                environment.Remove(name);
            environment["RUST_LOG"] = RustLog;
        }

        internal static bool IsScrubbed(string name)
        {
            return name != null
                && (name.StartsWith("RUFFLE_", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("GRIMCODEX_", StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Integrity and layout checks for the app-local engine. There is no
    /// user-configurable engine path and no Flash fallback.
    /// </summary>
    internal static class NativeRuffleEngineInstallation
    {
        internal const string RuntimeDirectoryName = "RuffleNative";
        internal const string EngineFileName = "grimcodex-engine.exe";
        internal const string ModsDirectoryName = "Mods";

        /// <summary>grimcodex v1.1.0 grimcodex-engine.exe (see docs/native-ruffle-build-plan.md §A).</summary>
        internal const string EngineSha256 = "2C18C50991D7ED41D93B88C8C89F25D3AF8C3A6ED8D206BBD209779F48A2A26D";

        private static readonly object VerificationSync = new object();
        private static string verifiedEnginePath;

        internal static string GetEnginePath(string applicationDirectory)
        {
            return Path.Combine(applicationDirectory, RuntimeDirectoryName, EngineFileName);
        }

        /// <summary>
        /// The engine replaces any http(s) SWF fetch with files from a Mods
        /// folder next to it. A Mods folder in either location means the
        /// application folder was modified, so the engine is not started.
        /// </summary>
        internal static bool HasModsDirectory(string applicationDirectory)
        {
            return Directory.Exists(Path.Combine(applicationDirectory, RuntimeDirectoryName, ModsDirectoryName))
                || Directory.Exists(Path.Combine(applicationDirectory, ModsDirectoryName));
        }

        internal static void ThrowIfModsPresent(string applicationDirectory)
        {
            if (string.IsNullOrWhiteSpace(applicationDirectory))
                throw new ArgumentException("An application directory is required.", nameof(applicationDirectory));
            if (HasModsDirectory(applicationDirectory))
            {
                throw new InvalidOperationException(
                    "The native Ruffle engine will not start while a Mods folder exists in the application folder "
                    + "(RuffleNative\\Mods or Mods). Remove the folder and try again.");
            }
        }

        /// <summary>
        /// Returns the engine path after checking the Mods rule and the
        /// pinned SHA-256. A successful hash check is cached for the process.
        /// </summary>
        internal static string RequireVerifiedEngine(string applicationDirectory)
        {
            ThrowIfModsPresent(applicationDirectory);
            string enginePath = Path.GetFullPath(GetEnginePath(applicationDirectory));
            lock (VerificationSync)
            {
                if (string.Equals(verifiedEnginePath, enginePath, StringComparison.OrdinalIgnoreCase))
                    return enginePath;
            }

            if (!File.Exists(enginePath))
            {
                throw new InvalidOperationException(
                    "The native Ruffle engine is not installed (RuffleNative\\grimcodex-engine.exe is missing).");
            }
            string actualSha256;
            try
            {
                actualSha256 = ComputeSha256(enginePath);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
            {
                // The system message names the path; report the rule only.
                throw new InvalidOperationException(
                    "The native Ruffle engine could not be read for its integrity check (RuffleNative\\grimcodex-engine.exe).");
            }
            if (!string.Equals(actualSha256, EngineSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "The native Ruffle engine failed its integrity check (RuffleNative\\grimcodex-engine.exe does not match the pinned SHA-256).");
            }

            lock (VerificationSync)
                verifiedEnginePath = enginePath;
            return enginePath;
        }

        /// <summary>Non-throwing form for callers that refuse to create a client.</summary>
        internal static bool TryVerify(string applicationDirectory, out string failure)
        {
            try
            {
                RequireVerifiedEngine(applicationDirectory);
                failure = null;
                return true;
            }
            catch (InvalidOperationException exception)
            {
                failure = exception.Message;
                return false;
            }
        }

        private static string ComputeSha256(string path)
        {
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (SHA256 sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", string.Empty);
        }
    }
}
