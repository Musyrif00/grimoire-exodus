using Microsoft.Win32.SafeHandles;
using System;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Grimoire.Clients.NativeRuffle
{
    /// <summary>
    /// The two host-owned pipe servers of one native Ruffle session: c2r
    /// (host to engine) and r2c (engine to host). Names are random per
    /// session and never logged. Only the current user can open them, and
    /// the connected client is checked against the engine process id.
    /// </summary>
    internal sealed class NativeRufflePipePair : IDisposable
    {
        internal const string NamePrefix = "grimoire-exodus-nr-";
        internal const string HostToEngineSuffix = "-c2r";
        internal const string EngineToHostSuffix = "-r2c";
        internal const int BufferBytes = 64 * 1024;

        private readonly NamedPipeServerStream hostToEngine;
        private readonly NamedPipeServerStream engineToHost;
        private int disposed;

        private NativeRufflePipePair(string baseName, NamedPipeServerStream hostToEngine, NamedPipeServerStream engineToHost)
        {
            BaseName = baseName;
            this.hostToEngine = hostToEngine;
            this.engineToHost = engineToHost;
        }

        /// <summary>The pipe base name without the \\.\pipe\ prefix or suffixes.</summary>
        internal string BaseName { get; }

        /// <summary>The value passed as --ipc-pipe; the engine appends the suffixes.</summary>
        internal string EnginePipePath => @"\\.\pipe\" + BaseName;

        internal NamedPipeServerStream HostToEngine => hostToEngine;

        internal NamedPipeServerStream EngineToHost => engineToHost;

        internal static string CreateBaseName()
        {
            byte[] random = new byte[16];
            using (RandomNumberGenerator generator = RandomNumberGenerator.Create())
                generator.GetBytes(random);
            StringBuilder name = new StringBuilder(NamePrefix, NamePrefix.Length + 32);
            foreach (byte value in random)
                name.Append(value.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return name.ToString();
        }

        /// <param name="baseName">Test-only fixed name; null creates a random one.</param>
        internal static NativeRufflePipePair Create(string baseName = null)
        {
            string name = string.IsNullOrEmpty(baseName) ? CreateBaseName() : baseName;
            NamedPipeServerStream c2r = null;
            NamedPipeServerStream r2c = null;
            try
            {
                // One instance each: .NET then creates the pipe with
                // FILE_FLAG_FIRST_PIPE_INSTANCE, so a name that another
                // process already holds fails here instead of being shared.
                c2r = new NamedPipeServerStream(
                    name + HostToEngineSuffix,
                    PipeDirection.Out,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    BufferBytes,
                    BufferBytes,
                    CreateSecurity());
                r2c = new NamedPipeServerStream(
                    name + EngineToHostSuffix,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    BufferBytes,
                    BufferBytes,
                    CreateSecurity());
                return new NativeRufflePipePair(name, c2r, r2c);
            }
            catch
            {
                c2r?.Dispose();
                r2c?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Protected DACL owned by the current user with a single allow ACE
        /// for that user. The engine runs as the same user and opens the
        /// pipes with plain generic read or write.
        /// </summary>
        internal static PipeSecurity CreateSecurity()
        {
            SecurityIdentifier currentUser = WindowsIdentity.GetCurrent().User
                ?? throw new InvalidOperationException("The current Windows user could not be resolved.");
            PipeSecurity security = new PipeSecurity();
            security.SetAccessRuleProtection(true, false);
            security.SetOwner(currentUser);
            security.AddAccessRule(new PipeAccessRule(
                currentUser,
                PipeAccessRights.ReadWrite,
                AccessControlType.Allow));
            return security;
        }

        /// <summary>
        /// Waits until the engine has opened both pipes. Returns false on
        /// timeout, cancellation, or a failed wait.
        /// </summary>
        internal bool WaitForConnections(int timeoutMilliseconds, CancellationToken cancellation)
        {
            Task hostToEngineWait = hostToEngine.WaitForConnectionAsync(cancellation);
            Task engineToHostWait = engineToHost.WaitForConnectionAsync(cancellation);
            ObserveFailure(hostToEngineWait);
            ObserveFailure(engineToHostWait);
            try
            {
                return Task.WaitAll(new[] { hostToEngineWait, engineToHostWait }, timeoutMilliseconds, cancellation);
            }
            catch (AggregateException)
            {
                return false;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        /// <summary>
        /// True when the client of both pipes is the given process. An ACL
        /// cannot single out the engine (it runs as the same user), so this
        /// is checked after connecting.
        /// </summary>
        internal bool IsClientProcess(int processId)
        {
            return processId > 0
                && GetClientProcessId(hostToEngine) == (uint)processId
                && GetClientProcessId(engineToHost) == (uint)processId;
        }

        private static uint GetClientProcessId(NamedPipeServerStream pipe)
        {
            try
            {
                return GetNamedPipeClientProcessId(pipe.SafePipeHandle, out uint clientProcessId)
                    ? clientProcessId
                    : 0;
            }
            catch (ObjectDisposedException)
            {
                return 0;
            }
            catch (InvalidOperationException)
            {
                return 0;
            }
        }

        private static void ObserveFailure(Task task)
        {
            task.ContinueWith(
                completed => { GC.KeepAlive(completed.Exception); },
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0)
                return;
            try
            {
                hostToEngine.Dispose();
            }
            catch (Exception exception) when (exception is System.IO.IOException || exception is ObjectDisposedException)
            {
            }
            try
            {
                engineToHost.Dispose();
            }
            catch (Exception exception) when (exception is System.IO.IOException || exception is ObjectDisposedException)
            {
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
    }
}
