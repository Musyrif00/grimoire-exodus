using AxShockwaveFlashObjects;
using Grimoire.Botting;
using Grimoire.Tools;
using Grimoire.Utils;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Grimoire.Clients.NativeRuffle
{
    /// <summary>
    /// Out-of-process native Ruffle implementation of the legacy synchronous
    /// game bridge. One bridge owns one engine process, its job object, both
    /// pipes, the writer and reader threads, the callback queue, and the
    /// engine slot of one ClientSession.
    /// </summary>
    /// <remarks>
    /// Threads: the UI thread starts and disposes the bridge and runs every
    /// game callback; a handshake thread connects, verifies, and runs the
    /// readiness probe; the reader thread never waits on the UI thread,
    /// because the engine writes host calls synchronously from ActionScript.
    /// Message bodies, credentials, command lines, and pipe names are never
    /// logged.
    /// </remarks>
    public sealed class NativeRuffleFlashBridge : IFlashBridge
    {
        // Worker (bot, auto-attack, timer) callers keep the original bound.
        private const int ScriptTimeoutMilliseconds = 15000;
        // UI-thread callers block without pumping, so they get a shorter
        // bound and fail fast after one timeout until the engine answers.
        private const int UiCallTimeoutMilliseconds = 5000;
        internal const int DefaultConnectTimeoutMilliseconds = 15000;
        internal const int DefaultReadyTimeoutMilliseconds = 30000;
        private const int ReadinessProbeTimeoutMilliseconds = 2000;
        private const int ReadinessProbeIntervalMilliseconds = 500;
        private const int GracefulShutdownMilliseconds = 2000;
        private const int MaximumOutboundMessages = 1024;
        private const string GameBaseUrl = "https://game.aq.com/game/";
        private const string ReadinessProbeFunction = "IsLoggedIn";
        private const string DiagnosticsContext = "Native Ruffle engine";
        private const string EngineStoppedMessage = "The native Ruffle engine stopped before the game answered.";

        private static readonly ConcurrentDictionary<Task, bool> PendingShutdowns = new ConcurrentDictionary<Task, bool>();

        private readonly int ownerThreadId;
        private readonly int storageSlot;
        private readonly NativeRuffleBridgeOptions options;
        private readonly NativeRuffleHostPanel panel;
        private readonly HostCallbackQueue hostCallbacks;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<string>> pendingCalls =
            new ConcurrentDictionary<long, TaskCompletionSource<string>>();
        private readonly BlockingCollection<string> outbound =
            new BlockingCollection<string>(new ConcurrentQueue<string>(), MaximumOutboundMessages);
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly ManualResetEventSlim readySignal = new ManualResetEventSlim(false);
        private volatile ClientSession session;
        private volatile INativeRuffleEngineProcess engine;
        private NativeRuffleSlot slot;
        private NativeRufflePipePair pipes;
        private Thread handshakeThread;
        private Thread readerThread;
        private Thread writerThread;
        private IntPtr childWindow;
        private long readyWindowHandle;
        private long nextCallId;
        // 1 after a UI-thread call timed out, until the engine answers again.
        private int uiFailFast;
        private int faultState;
        private int botStopRequested;
        private bool loadStarted;
        private volatile bool connected;
        private volatile bool engineReady;
        // Set by the readiness probe; ready alone proves nothing (C.5).
        private volatile bool callbacksReady;
        private volatile bool faulted;
        private volatile bool disposed;

        public NativeRuffleFlashBridge(int storageSlot)
            : this(storageSlot, null)
        {
        }

        internal NativeRuffleFlashBridge(int storageSlot, NativeRuffleBridgeOptions options)
        {
            ownerThreadId = Thread.CurrentThread.ManagedThreadId;
            this.storageSlot = Math.Max(0, Math.Min(NativeRuffleSlot.MaximumSlot, storageSlot));
            this.options = options ?? new NativeRuffleBridgeOptions();
            panel = new NativeRuffleHostPanel(FocusGame, () => disposed)
            {
                BackColor = Color.Black,
                Dock = DockStyle.Fill,
                TabIndex = 0,
                TabStop = true
            };
            panel.SizeChanged += Panel_LayoutChanged;
            panel.VisibleChanged += Panel_LayoutChanged;
            hostCallbacks = new HostCallbackQueue(
                () => panel,
                () => session,
                (function, arguments) => FlashCall?.Invoke(null, function, arguments),
                (exception, function) => HandleFailure(exception, function));
        }

        public GameEngineKind Engine => GameEngineKind.Ruffle;

        public AxShockwaveFlash Control => null;

        public Control HostControl => panel;

        public event Action<int> SwfLoadProgress;

        public event FlashBridgeCallHandler FlashCall;

        public event FlashBridgeErrorHandler FlashError;

        internal int? EngineProcessId => engine?.Id;

        internal bool IsFaulted => faulted;

        internal bool AreCallbacksReady => callbacksReady;

        internal void BindSession(ClientSession value)
        {
            if (value == null)
                throw new ArgumentNullException(nameof(value));
            if (session != null && !ReferenceEquals(session, value))
                throw new InvalidOperationException("A native Ruffle bridge cannot be moved to another client session.");
            session = value;
        }

        /// <summary>
        /// Waits, in parallel and within one bound, for every engine that is
        /// still shutting down after its client closed. For application exit.
        /// </summary>
        internal static bool WaitForPendingShutdowns(int timeoutMilliseconds)
        {
            Task[] shutdowns = PendingShutdowns.Keys.ToArray();
            if (shutdowns.Length == 0)
                return true;
            try
            {
                return Task.WaitAll(shutdowns, Math.Max(0, timeoutMilliseconds));
            }
            catch (AggregateException)
            {
                return true;
            }
        }

        /// <summary>
        /// Prepares the slot, creates the pipes, starts the engine in its job,
        /// and returns without blocking or pumping. The handshake continues
        /// off the UI thread; its failures fault the session.
        /// </summary>
        public void LoadMovie(byte[] swf)
        {
            if (swf == null || swf.Length == 0)
                throw new ArgumentException("The AQW client SWF is empty.", nameof(swf));
            ThrowIfDisposed();
            if (Thread.CurrentThread.ManagedThreadId != ownerThreadId)
                throw new InvalidOperationException("The native Ruffle engine must be started on its owning UI thread.");
            if (loadStarted)
                throw new InvalidOperationException("The native Ruffle engine was already started for this client.");
            loadStarted = true;

            NativeRuffleEngineInstallation.ThrowIfModsPresent(options.ApplicationDirectory);
            // A stable child of the panel that survives handle recreation.
            IntPtr parentWindow = panel.EngineParentHandle;
            Size size = panel.ClientSize;

            NativeRuffleSlot acquiredSlot = null;
            NativeRufflePipePair createdPipes = null;
            INativeRuffleEngineProcess startedEngine = null;
            try
            {
                acquiredSlot = NativeRuffleSlot.Acquire(options.DataRoot, storageSlot);
                acquiredSlot.WritePreferences();
                acquiredSlot.WriteMovie(swf);
                // Pipe servers exist before the engine starts, so it can
                // only ever connect to host-owned, user-only pipes.
                createdPipes = NativeRufflePipePair.Create(options.PipeBaseName);
                startedEngine = options.Launcher.Start(BuildLaunchRequest(acquiredSlot, createdPipes, parentWindow, size));
                if (startedEngine == null)
                    throw new InvalidOperationException("The native Ruffle engine could not be started.");
            }
            catch
            {
                if (startedEngine != null)
                {
                    startedEngine.Terminate();
                    startedEngine.Dispose();
                }
                createdPipes?.Dispose();
                acquiredSlot?.Dispose();
                throw;
            }

            slot = acquiredSlot;
            pipes = createdPipes;
            engine = startedEngine;
            startedEngine.Exited += Engine_Exited;
            handshakeThread = StartThread(RunHandshake, "Native Ruffle handshake");
            if (startedEngine.HasExited)
                Fault("The native Ruffle engine exited while starting.", true);
        }

        private static NativeRuffleLaunchRequest BuildLaunchRequest(
            NativeRuffleSlot slot,
            NativeRufflePipePair pipes,
            IntPtr parentWindow,
            Size size)
        {
            // Never a positional movie: --swf keeps the engine in its AQW mode.
            List<string> arguments = new List<string>
            {
                "--swf", slot.MoviePath,
                "--base", GameBaseUrl,
                "--spoof-url", GameBaseUrl,
                "--parent-hwnd", ToUnsignedWindowValue(parentWindow).ToString(CultureInfo.InvariantCulture),
                "--ipc-pipe", pipes.EnginePipePath,
                "--width", Math.Max(1, size.Width).ToString(CultureInfo.InvariantCulture),
                "--height", Math.Max(1, size.Height).ToString(CultureInfo.InvariantCulture),
                "--config", slot.ConfigDirectory,
                "--cache-directory", slot.CacheDirectory,
                "--save-directory", slot.SavesDirectory,
                "--open-url-mode", "deny",
                "--filesystem-access-mode", "deny",
                "--max-execution-duration", "30"
            };
            return new NativeRuffleLaunchRequest(arguments, slot.Directory);
        }

        internal static ulong ToUnsignedWindowValue(IntPtr window)
        {
            // Only the low 32 bits of an HWND are significant across bitness.
            return unchecked((uint)window.ToInt64());
        }

        internal static IntPtr ToWindowHandle(ulong value)
        {
            // new IntPtr(long) throws on x86 for handles >= 0x80000000.
            return new IntPtr(unchecked((int)(uint)value));
        }

        private static Thread StartThread(ThreadStart body, string name)
        {
            Thread thread = new Thread(body)
            {
                IsBackground = true,
                Name = name
            };
            thread.Start();
            return thread;
        }

        private void RunHandshake()
        {
            CancellationToken cancellation = lifetime.Token;
            try
            {
                NativeRufflePipePair ownedPipes = pipes;
                INativeRuffleEngineProcess process = engine;
                if (ownedPipes == null || process == null)
                    return;
                if (!ownedPipes.WaitForConnections(options.ConnectTimeoutMilliseconds, cancellation))
                {
                    if (!cancellation.IsCancellationRequested)
                        Fault("The native Ruffle engine did not connect before the safety timeout.", false);
                    return;
                }
                if (!ownedPipes.IsClientProcess(process.Id))
                {
                    Fault("The native Ruffle engine connection did not come from the engine process.", false);
                    return;
                }

                connected = true;
                writerThread = StartThread(RunWriter, "Native Ruffle writer");
                readerThread = StartThread(RunReader, "Native Ruffle reader");
                if (!readySignal.Wait(options.ReadyTimeoutMilliseconds, cancellation))
                {
                    Fault("The native Ruffle engine did not report ready before the safety timeout.", false);
                    return;
                }

                try
                {
                    // The engine raises itself to HIGH_PRIORITY_CLASS, which
                    // competes with the host UI thread and other clients.
                    process.SetNormalPriority();
                }
                catch (Exception exception) when (exception is InvalidOperationException
                    || exception is Win32Exception
                    || exception is NotSupportedException)
                {
                    StartupDiagnostics.RecordWarning(
                        DiagnosticsContext,
                        new InvalidOperationException("The native Ruffle engine priority could not be reset."));
                }

                PostToUi(ApplyEngineWindow);
                RunReadinessProbe(cancellation);
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
                // The bridge closed while the handshake was still running.
            }
            catch (Exception exception)
            {
                Fault("The native Ruffle engine handshake failed (" + exception.GetType().Name + ").", false);
            }
        }

        // ActionScript registers its callbacks only after the game SWF has
        // loaded, well after ready, and early calls return ok:true/null. The
        // first non-null IsLoggedIn answer ("true"/"false") opens the gate.
        private void RunReadinessProbe(CancellationToken cancellation)
        {
            while (!cancellation.IsCancellationRequested && !callbacksReady && !faulted && !disposed)
            {
                try
                {
                    JToken value = InvokeCore(
                        ReadinessProbeFunction,
                        Array.Empty<object>(),
                        ReadinessProbeTimeoutMilliseconds,
                        false);
                    if (value != null && value.Type != JTokenType.Null)
                    {
                        callbacksReady = true;
                        return;
                    }
                }
                catch (Exception exception) when (exception is TimeoutException
                    || exception is InvalidOperationException
                    || exception is JsonException)
                {
                    if (faulted || disposed)
                        return;
                }

                if (cancellation.WaitHandle.WaitOne(ReadinessProbeIntervalMilliseconds))
                    return;
            }
        }

        private void ApplyEngineWindow()
        {
            if (disposed || faulted || panel.IsDisposed)
                return;
            childWindow = ToWindowHandle(unchecked((ulong)Interlocked.Read(ref readyWindowHandle)));
            SendResize();
        }

        private void Panel_LayoutChanged(object sender, EventArgs e)
        {
            SendResize();
        }

        // When embedded, the engine ignores the numbers: it re-reads the
        // parent's client rectangle and resizes its child window itself.
        private void SendResize()
        {
            if (!engineReady || faulted || disposed || panel.IsDisposed)
                return;
            Size size = panel.ClientSize;
            TryEnqueue(NativeRuffleProtocol.BuildResize(size.Width, size.Height));
        }

        /// <summary>
        /// Gives the engine window keyboard focus. UI thread only. The host
        /// never attaches thread input itself.
        /// </summary>
        internal void FocusGame()
        {
            if (Thread.CurrentThread.ManagedThreadId != ownerThreadId || disposed || faulted)
                return;
            IntPtr window = childWindow;
            if (window != IntPtr.Zero)
                SetFocus(window);
        }

        private void RunWriter()
        {
            NativeRufflePipePair ownedPipes = pipes;
            try
            {
                Stream stream = ownedPipes.HostToEngine;
                foreach (string message in outbound.GetConsumingEnumerable())
                {
                    byte[] line = NativeRuffleProtocol.EncodeLine(message);
                    stream.Write(line, 0, line.Length);
                }
                // Shutdown (or a fault) completed the queue. Closing c2r also
                // gives the engine EOF, which it treats as an exit request.
                if (disposed)
                    stream.Dispose();
            }
            catch (Exception exception) when (exception is IOException
                || exception is ObjectDisposedException
                || exception is InvalidOperationException)
            {
                if (!disposed)
                    Fault("The native Ruffle engine stopped reading from Grimoire.", true);
            }
            catch (Exception exception)
            {
                if (!disposed)
                    Fault("The native Ruffle writer failed (" + exception.GetType().Name + ").", false);
            }
        }

        private void RunReader()
        {
            try
            {
                NativeRuffleLineReader reader = new NativeRuffleLineReader(
                    pipes.EngineToHost,
                    NativeRuffleProtocol.MaximumLineBytes);
                while (!faulted && !disposed)
                {
                    string line;
                    try
                    {
                        line = reader.ReadLine();
                    }
                    catch (NativeRuffleProtocolException exception)
                    {
                        Fault(exception.Message, false);
                        return;
                    }
                    catch (Exception exception) when (exception is IOException
                        || exception is ObjectDisposedException
                        || exception is InvalidOperationException)
                    {
                        line = null;
                    }

                    if (line == null)
                    {
                        if (!disposed)
                            Fault("The native Ruffle engine closed its connection.", true);
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(line))
                        continue;
                    if (!HandleEngineMessage(line))
                    {
                        Fault("The native Ruffle engine sent a malformed message.", false);
                        return;
                    }
                }
            }
            catch (Exception exception)
            {
                if (!disposed)
                    Fault("The native Ruffle reader failed (" + exception.GetType().Name + ").", false);
            }
        }

        // Reader thread, one message at a time in order. Never blocks on
        // the UI thread.
        private bool HandleEngineMessage(string line)
        {
            if (!NativeRuffleProtocol.TryReadEnvelope(line, out NativeRuffleEnvelope envelope))
                return false;

            switch (envelope.Type)
            {
                case "result":
                    if (pendingCalls.TryGetValue(envelope.Id, out TaskCompletionSource<string> completion))
                        completion.TrySetResult(line);
                    // Any answer, including a late one for a timed-out call,
                    // shows the engine is processing calls again.
                    Volatile.Write(ref uiFailFast, 0);
                    return true;
                case "ext_call":
                    if (envelope.NeedsReturn)
                        HandleReturningHostCall(envelope);
                    else
                        DispatchHostCall(envelope.Name, envelope.Arguments);
                    return true;
                case "ready":
                    if (!engineReady)
                    {
                        Interlocked.Exchange(ref readyWindowHandle, unchecked((long)envelope.WindowHandle));
                        engineReady = true;
                        readySignal.Set();
                    }
                    return true;
                default:
                    return false;
            }
        }

        private void DispatchHostCall(string function, JArray arguments)
        {
            if (RuffleFlashBridge.RequiresDeferredHostCallback(function))
            {
                // Thread-safe: parses and appends to the ordered queue, whose
                // drain is posted to the UI thread.
                Dispatch(function, arguments);
                return;
            }
            PostToUi(delegate { Dispatch(function, arguments); });
        }

        private void Dispatch(string function, JArray arguments)
        {
            if (disposed
                || string.IsNullOrWhiteSpace(function)
                || function.Length > NativeRuffleProtocol.MaximumFunctionCharacters)
            {
                return;
            }

            ClientSession owner = session;
            IDisposable scope = null;
            try
            {
                if (owner != null && !owner.IsDisposed)
                    scope = ClientSessionContext.Push(owner);
                JArray values = arguments ?? new JArray();
                string first = RuffleFlashBridge.FirstArgument(values);
                if (RuffleFlashBridge.RequiresDeferredHostCallback(function))
                {
                    object[] callbackArguments = values
                        .Select(argument => argument.ToObject<object>())
                        .ToArray();
                    hostCallbacks.Enqueue(function, first, callbackArguments);
                    return;
                }

                switch (function)
                {
                    case "progress":
                        if (int.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out int progress))
                        {
                            SwfLoadProgress?.Invoke(progress);
                            Flash.NotifySwfLoadProgress(progress);
                        }
                        return;
                    case "loadError":
                        HandleFailure(new InvalidOperationException(string.IsNullOrWhiteSpace(first)
                            ? "Ruffle reported a client loading error."
                            : first), function);
                        if (owner != null && !owner.IsDisposed && !owner.IsReady)
                            owner.MarkFaulted();
                        return;
                    default:
                        // modifyServers always carries a return slot from
                        // the engine; bridgeReady and bridgeDropped belong to
                        // the in-process page only.
                        return;
                }
            }
            catch (ObjectDisposedException) when (owner != null && owner.IsDisposed)
            {
                // The owning session closed while the engine was still sending.
            }
            catch (Exception exception)
            {
                HandleFailure(exception, function);
            }
            finally
            {
                scope?.Dispose();
            }
        }

        // Reader thread. The engine's ActionScript thread is blocked until
        // ext_result arrives (10 s, then null), and the UI thread may itself
        // be blocked in a call the engine cannot process before that. So the
        // pure rewrite runs here, the reply is queued at once, and the UI
        // and session side effects are posted.
        private void HandleReturningHostCall(NativeRuffleEnvelope envelope)
        {
            string value = null;
            Action applyLoginState = null;
            if (string.Equals(envelope.Name, "modifyServers", StringComparison.Ordinal) && !disposed)
            {
                ClientSession owner = session;
                IDisposable scope = null;
                try
                {
                    if (owner != null && !owner.IsDisposed)
                        scope = ClientSessionContext.Push(owner);
                    value = Flash.ModifyServerList(
                        RuffleFlashBridge.FirstArgument(envelope.Arguments).Trim(),
                        out applyLoginState);
                }
                catch (Exception exception)
                {
                    // null keeps the SWF's original server list.
                    value = null;
                    applyLoginState = null;
                    HandleFailure(exception, envelope.Name);
                }
                finally
                {
                    scope?.Dispose();
                }
            }

            if (!TryEnqueue(NativeRuffleProtocol.BuildExtResult(envelope.Id, value)) && !faulted && !disposed)
            {
                StartupDiagnostics.RecordWarning(
                    DiagnosticsContext,
                    new InvalidOperationException("The native Ruffle engine reply queue was full; a server-list answer was dropped."));
            }
            if (applyLoginState != null)
                PostToUi(delegate { RunInSession(applyLoginState, "modifyServers"); });
        }

        private void RunInSession(Action action, string function)
        {
            if (disposed)
                return;
            ClientSession owner = session;
            IDisposable scope = null;
            try
            {
                if (owner != null && !owner.IsDisposed)
                    scope = ClientSessionContext.Push(owner);
                action();
            }
            catch (Exception exception)
            {
                HandleFailure(exception, function);
            }
            finally
            {
                scope?.Dispose();
            }
        }

        private bool PostToUi(Action action)
        {
            if (disposed || panel.IsDisposed || !panel.IsHandleCreated)
                return false;
            try
            {
                panel.BeginInvoke(action);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private bool TryEnqueue(string message)
        {
            if (faulted || outbound.IsAddingCompleted)
                return false;
            try
            {
                return outbound.TryAdd(message);
            }
            catch (InvalidOperationException)
            {
                // Completed by a concurrent shutdown or fault.
                return false;
            }
        }

        private void Engine_Exited(object sender, EventArgs e)
        {
            Fault("The native Ruffle engine exited.", true);
        }

        /// <summary>
        /// Single fault path for engine exit, pipe loss, write failure,
        /// protocol violations, and handshake failures. Runs once.
        /// </summary>
        private void Fault(string reason, bool engineExited)
        {
            if (Interlocked.Exchange(ref faultState, 1) != 0)
                return;
            faulted = true;
            callbacksReady = false;
            bool closing = disposed;
            try
            {
                lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            // 1. Pending callers fail now instead of at their timeout.
            FailPendingCalls(new RuffleFlashBridge.RuffleNotReadyException(EngineStoppedMessage));
            // 2. Queued callbacks belong to the dead engine.
            hostCallbacks.Clear();
            try
            {
                outbound.CompleteAdding();
            }
            catch (ObjectDisposedException)
            {
            }

            INativeRuffleEngineProcess process = engine;
            if (!closing)
            {
                // 3. The session shows its existing faulted placeholder and
                // its bot stops. There is no automatic restart.
                PostToUi(MarkSessionFaulted);

                // 4. Diagnostics name the cause and exit code only.
                int? exitCode = null;
                if (engineExited && process != null && process.WaitForExit(250))
                    exitCode = process.ExitCode;
                string description = exitCode.HasValue
                    ? string.Format(CultureInfo.InvariantCulture, "{0} (exit code {1}, 0x{1:X8})", reason, exitCode.Value)
                    : reason;
                HandleFailure(new InvalidOperationException(description), "NativeEngine");
            }

            // 5. The engine never outlives a faulted session.
            try
            {
                process?.Terminate();
            }
            catch (Exception exception) when (exception is InvalidOperationException || exception is Win32Exception)
            {
            }
            pipes?.Dispose();
        }

        private void MarkSessionFaulted()
        {
            ClientSession owner = session;
            if (disposed || owner == null || owner.IsDisposed)
                return;
            owner.MarkFaulted();
            IBotEngine bot = owner.BotEngine;
            if (bot == null || Interlocked.Exchange(ref botStopRequested, 1) != 0)
                return;
            try
            {
                if (bot.IsRunning)
                {
                    using (ClientSessionContext.Push(owner))
                        bot.Stop();
                }
            }
            catch (Exception exception)
            {
                HandleFailure(exception, "BotStop");
            }
        }

        private void FailPendingCalls(Exception exception)
        {
            foreach (KeyValuePair<long, TaskCompletionSource<string>> pending in pendingCalls)
                pending.Value.TrySetException(exception);
        }

        public T Call<T>(string function, params object[] args)
        {
            try
            {
                JToken value = Invoke(function, args);
                if (value == null || value.Type == JTokenType.Null)
                    return default(T);
                return (T)RuffleFlashBridge.ConvertDirectResult(value, typeof(T));
            }
            catch (Exception exception)
            {
                HandleFailure(exception, function, args);
                return default(T);
            }
        }

        public object Call(string function, Type resultType, params object[] args)
        {
            if (resultType == null)
                throw new ArgumentNullException(nameof(resultType));
            try
            {
                JToken value = Invoke(function, args);
                return RuffleFlashBridge.ConvertDirectResult(value, resultType);
            }
            catch (Exception exception)
            {
                HandleFailure(exception, function, args);
                return null;
            }
        }

        public T CallWithStringArguments<T>(string function, params string[] args)
        {
            try
            {
                JToken value = Invoke(function, args?.Cast<object>().ToArray());
                if (value == null || value.Type == JTokenType.Null)
                    return default(T);
                return (T)RuffleFlashBridge.ConvertSerializedResult(value, typeof(T));
            }
            catch (Exception exception)
            {
                HandleFailure(exception, function, args?.Cast<object>().ToArray() ?? Array.Empty<object>());
                return default(T);
            }
        }

        public string CallString(string function, params object[] args)
        {
            return Call<string>(function, args);
        }

        public string CallGameFunction(string path, params object[] args)
        {
            if (args == null || args.Length == 0)
                return CallWithStringArguments<string>("callGameFunction0", path);
            object[] callArguments = new object[args.Length + 1];
            callArguments[0] = path;
            Array.Copy(args, 0, callArguments, 1, args.Length);
            return Call<string>("callGameFunction", callArguments);
        }

        public string GetGameObject(string path)
        {
            return CallWithStringArguments<string>("getGameObject", path);
        }

        public string GetGameObjectStatic(string path)
        {
            return CallWithStringArguments<string>("getGameObjectS", path);
        }

        public T GetGameObject<T>(string path, T defaultValue = default(T))
        {
            try
            {
                return JsonConvert.DeserializeObject<T>(GetGameObject(path));
            }
            catch
            {
                return defaultValue;
            }
        }

        public void SetGameObject(string path, object value)
        {
            Call<object>("setGameObject", path, value);
        }

        /// <summary>
        /// Sends a call the engine runs without answering. Returns false
        /// (after reporting why) when it could not be sent.
        /// </summary>
        internal bool CallWithoutReply(string function, params object[] args)
        {
            try
            {
                ThrowIfCallsUnavailable(function);
                if (!TryEnqueue(NativeRuffleProtocol.BuildNoReplyCall(function, args)))
                {
                    throw faulted
                        ? new RuffleFlashBridge.RuffleNotReadyException(EngineStoppedMessage)
                        : new RuffleFlashBridge.RuffleNotReadyException("The native Ruffle engine is busy; the game call was not sent.");
                }
                return true;
            }
            catch (Exception exception)
            {
                HandleFailure(exception, function, args);
                return false;
            }
        }

        private void ThrowIfCallsUnavailable(string function)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(function)
                || function.Length > NativeRuffleProtocol.MaximumFunctionCharacters)
            {
                throw new ArgumentException("A game callback name is required.", nameof(function));
            }
            if (faulted)
                throw new RuffleFlashBridge.RuffleNotReadyException("The native Ruffle engine stopped.");
            if (!callbacksReady)
                throw new RuffleFlashBridge.RuffleNotReadyException();
        }

        private JToken Invoke(string function, object[] args)
        {
            // Plain fields only: this runs on UI, bot, and timer threads.
            ThrowIfCallsUnavailable(function);
            bool onUiThread = Thread.CurrentThread.ManagedThreadId == ownerThreadId;
            if (onUiThread && Volatile.Read(ref uiFailFast) != 0)
                throw new RuffleFlashBridge.RuffleNotReadyException("Ruffle is still busy with an earlier game call.");
            return InvokeCore(
                function,
                args,
                onUiThread ? UiCallTimeoutMilliseconds : ScriptTimeoutMilliseconds,
                onUiThread);
        }

        private JToken InvokeCore(string function, object[] args, int timeoutMilliseconds, bool onUiThread)
        {
            long id = Interlocked.Increment(ref nextCallId);
            string message = NativeRuffleProtocol.BuildCall(id, function, args);
            TaskCompletionSource<string> completion =
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingCalls[id] = completion;
            try
            {
                // Registered before these checks so a concurrent engine exit
                // is either seen here or fails the call in FailPendingCalls.
                if (faulted || disposed)
                    throw new RuffleFlashBridge.RuffleNotReadyException(EngineStoppedMessage);
                if (!TryEnqueue(message))
                {
                    if (faulted || disposed)
                        throw new RuffleFlashBridge.RuffleNotReadyException(EngineStoppedMessage);
                    throw new RuffleFlashBridge.RuffleNotReadyException("The native Ruffle engine is busy; the game call was not sent.");
                }

                // Block the calling thread without pumping messages. The reply
                // is completed by the reader thread, so a UI-thread caller never
                // runs timers, clicks, or posted callbacks (and therefore never
                // re-enters the bridge) while it waits, matching Flash ActiveX
                // CallFunction.
                if (!WaitWithoutPumping(completion.Task, timeoutMilliseconds))
                {
                    if (onUiThread)
                    {
                        Volatile.Write(ref uiFailFast, 1);
                        // The answer may have landed between the timeout and
                        // the flag; the reader clears the flag only after it
                        // completes the call.
                        if (completion.Task.IsCompleted)
                            Volatile.Write(ref uiFailFast, 0);
                    }
                    throw new TimeoutException("Ruffle did not respond before the safety timeout.");
                }
                return RuffleFlashBridge.ParseInvocationResponse(completion.Task.GetAwaiter().GetResult());
            }
            finally
            {
                pendingCalls.TryRemove(id, out TaskCompletionSource<string> ignored);
            }
        }

        private static bool WaitWithoutPumping(Task task, int timeoutMilliseconds)
        {
            try
            {
                return task.Wait(timeoutMilliseconds);
            }
            catch (AggregateException)
            {
                // Completed with a failure; the caller rethrows the original
                // exception through GetAwaiter().GetResult().
                return true;
            }
        }

        private void HandleFailure(Exception exception, string function, params object[] args)
        {
            // Reader and handshake threads report here too; a throwing
            // subscriber must not take those threads (or the process) down.
            try
            {
                FlashError?.Invoke(null, exception, function, args);
                Flash.NotifyFlashError(null, exception, function, args);
            }
            catch (Exception handlerException)
            {
                Debug.WriteLine("Native Ruffle error handler failed: " + handlerException.GetType().Name);
            }
            // Callers poll while the game is still loading; that is expected
            // and must not produce a crash report per call.
            if (exception is RuffleFlashBridge.RuffleNotReadyException)
                StartupDiagnostics.RecordWarning(DiagnosticsContext, exception);
            else
                StartupDiagnostics.RecordException(DiagnosticsContext, exception, false);
        }

        private void ThrowIfDisposed()
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(NativeRuffleFlashBridge));
        }

        /// <summary>
        /// Fails pending calls, stops the threads, sends shutdown, and leaves
        /// the bounded wait (2 s, then the job is terminated), pipe cleanup,
        /// and slot release to a background task. UI thread only.
        /// </summary>
        public void Dispose()
        {
            if (disposed)
                return;
            if (Thread.CurrentThread.ManagedThreadId != ownerThreadId)
                throw new InvalidOperationException("The native Ruffle engine must be closed on its owning UI thread.");

            bool graceful = connected && Volatile.Read(ref faultState) == 0;
            disposed = true;
            callbacksReady = false;
            try
            {
                lifetime.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            // Worker threads may still be waiting on the engine; release
            // them now instead of at their timeout.
            FailPendingCalls(new ObjectDisposedException(nameof(NativeRuffleFlashBridge)));
            hostCallbacks.Close();

            // Hide first so the engine window leaves the screen before the
            // engine is asked to exit.
            if (!panel.IsDisposed)
                panel.Visible = false;
            if (graceful)
            {
                try
                {
                    outbound.TryAdd(NativeRuffleProtocol.BuildShutdown());
                }
                catch (InvalidOperationException)
                {
                    graceful = false;
                }
            }
            try
            {
                outbound.CompleteAdding();
            }
            catch (ObjectDisposedException)
            {
            }

            INativeRuffleEngineProcess process = engine;
            if (process != null)
                process.Exited -= Engine_Exited;
            if (process != null || pipes != null || slot != null)
            {
                bool waitForExit = graceful;
                Task shutdown = Task.Run(delegate { CompleteShutdown(process, waitForExit); });
                PendingShutdowns[shutdown] = true;
                shutdown.ContinueWith(
                    completed => PendingShutdowns.TryRemove(completed, out bool ignored),
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }

            childWindow = IntPtr.Zero;
            panel.Dispose();
            SwfLoadProgress = null;
            FlashCall = null;
            FlashError = null;
        }

        // Background thread after Dispose.
        private void CompleteShutdown(INativeRuffleEngineProcess process, bool waitForExit)
        {
            try
            {
                if (process != null)
                {
                    // A graceful exit lets the engine flush SharedObjects.
                    if (!waitForExit || !process.WaitForExit(GracefulShutdownMilliseconds))
                        process.Terminate();
                    process.WaitForExit(1000);
                }
            }
            catch (Exception exception)
            {
                StartupDiagnostics.RecordWarning(
                    DiagnosticsContext,
                    new InvalidOperationException("The native Ruffle engine shutdown failed (" + exception.GetType().Name + ")."));
            }
            finally
            {
                try
                {
                    process?.Dispose();
                }
                catch (Exception exception) when (exception is InvalidOperationException || exception is Win32Exception)
                {
                }
                pipes?.Dispose();
                JoinQuietly(writerThread);
                JoinQuietly(readerThread);
                JoinQuietly(handshakeThread);
                // The engine is gone, so its slot files can be handed to the
                // next client.
                slot?.Dispose();
            }
        }

        private static void JoinQuietly(Thread thread)
        {
            if (thread == null || thread == Thread.CurrentThread)
                return;
            try
            {
                thread.Join(1000);
            }
            catch (ThreadStateException)
            {
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr SetFocus(IntPtr window);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);

        /// <summary>
        /// The panel is selectable so focusing the client forwards keyboard
        /// focus to the engine window. The engine does not embed into the panel
        /// itself but into <see cref="EngineParentWindow"/>, a native child of
        /// the panel that outlives the panel's handle.
        /// </summary>
        /// <remarks>
        /// WinForms destroys and recreates every descendant handle when an
        /// ancestor's handle is recreated (for example when the main window's
        /// taskbar style changes on minimize-to-tray, or its border style
        /// changes for the modern shell). Destroying a window also destroys
        /// its child windows in other processes, which would leave the engine
        /// running with no window. On WM_DESTROY of the panel, unless the
        /// client is closing, the engine parent is moved to a message-only
        /// parent; when the panel's handle is created again it is moved back.
        /// Its handle, which the engine was given, never changes.
        /// </remarks>
        private sealed class NativeRuffleHostPanel : Panel
        {
            private const int WmDestroy = 0x0002;
            private const uint SwpNoZOrder = 0x0004;
            private const uint SwpNoActivate = 0x0010;
            private const uint SwpShowWindow = 0x0040;
            private static readonly IntPtr MessageOnlyParent = new IntPtr(-3);

            private readonly Action focusGame;
            private readonly Func<bool> closing;
            private EngineParentWindow engineParent;

            public NativeRuffleHostPanel(Action focusGame, Func<bool> closing)
            {
                this.focusGame = focusGame;
                this.closing = closing;
                SetStyle(ControlStyles.Selectable, true);
            }

            /// <summary>The window the engine embeds into. UI thread only.</summary>
            internal IntPtr EngineParentHandle
            {
                get
                {
                    IntPtr panelHandle = Handle;
                    if (engineParent == null || engineParent.Handle == IntPtr.Zero)
                    {
                        Size size = ClientSize;
                        engineParent = new EngineParentWindow();
                        engineParent.CreateHandle(new CreateParams
                        {
                            Parent = panelHandle,
                            Style = EngineParentWindow.ChildStyle,
                            X = 0,
                            Y = 0,
                            Width = Math.Max(1, size.Width),
                            Height = Math.Max(1, size.Height)
                        });
                    }
                    return engineParent.Handle;
                }
            }

            protected override void OnGotFocus(EventArgs e)
            {
                base.OnGotFocus(e);
                focusGame();
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                if (engineParent == null || engineParent.Handle == IntPtr.Zero)
                    return;
                // The panel's handle was recreated: bring the preserved engine
                // window back from its message-only parent.
                SetParent(engineParent.Handle, Handle);
                FitEngineParent(SwpShowWindow);
            }

            // Before the base SizeChanged event, which asks the engine to
            // re-read this window's client rectangle.
            protected override void OnSizeChanged(EventArgs e)
            {
                FitEngineParent(0);
                base.OnSizeChanged(e);
            }

            protected override void WndProc(ref Message m)
            {
                // Children are destroyed after their parent's WM_DESTROY, so
                // moving the engine parent away here keeps the engine window.
                if (m.Msg == WmDestroy
                    && engineParent != null
                    && engineParent.Handle != IntPtr.Zero
                    && !IsDisposed
                    && !Disposing
                    && !closing())
                {
                    SetParent(engineParent.Handle, MessageOnlyParent);
                }
                base.WndProc(ref m);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && engineParent != null)
                {
                    // Closing the client: the engine window goes with it.
                    engineParent.DestroyHandle();
                    engineParent = null;
                }
                base.Dispose(disposing);
            }

            private void FitEngineParent(uint extraFlags)
            {
                if (engineParent == null || engineParent.Handle == IntPtr.Zero || !IsHandleCreated)
                    return;
                Size size = ClientSize;
                SetWindowPos(
                    engineParent.Handle,
                    IntPtr.Zero,
                    0,
                    0,
                    Math.Max(1, size.Width),
                    Math.Max(1, size.Height),
                    SwpNoZOrder | SwpNoActivate | extraFlags);
            }
        }

        /// <summary>A plain child window that hosts the engine's embedded window.</summary>
        private sealed class EngineParentWindow : NativeWindow
        {
            // WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN
            internal const int ChildStyle = 0x40000000 | 0x10000000 | 0x04000000 | 0x02000000;
        }
    }

    /// <summary>
    /// Construction options. Production code uses the defaults; tests replace
    /// the launcher, the data root, the pipe name, and the handshake bounds.
    /// </summary>
    internal sealed class NativeRuffleBridgeOptions
    {
        public INativeRuffleEngineLauncher Launcher { get; set; } = new NativeRuffleEngineLauncher();

        public string ApplicationDirectory { get; set; } = AppPaths.ApplicationDirectory;

        public string DataRoot { get; set; } = AppPaths.NativeRuffleDataDirectory;

        /// <summary>Test-only fixed pipe base name; null creates a random one.</summary>
        public string PipeBaseName { get; set; }

        public int ConnectTimeoutMilliseconds { get; set; } = NativeRuffleFlashBridge.DefaultConnectTimeoutMilliseconds;

        public int ReadyTimeoutMilliseconds { get; set; } = NativeRuffleFlashBridge.DefaultReadyTimeoutMilliseconds;
    }
}
