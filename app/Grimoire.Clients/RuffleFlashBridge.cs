using AxShockwaveFlashObjects;
using Grimoire.Networking;
using Grimoire.Tools;
using Grimoire.Utils;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Grimoire.Clients
{
    /// <summary>
    /// Ruffle/WebView2 implementation of the legacy synchronous game bridge.
    /// Every browser, loopback adapter, socket map, and callback stays owned by
    /// one ClientSession.
    /// </summary>
    public sealed class RuffleFlashBridge : IFlashBridge
    {
        // Worker (bot, auto-attack, timer) callers keep the original bound.
        private const int ScriptTimeoutMilliseconds = 15000;
        // UI-thread callers block without pumping, so they get a shorter
        // bound and fail fast after one timeout until the page answers again.
        private const int UiCallTimeoutMilliseconds = 5000;
        private const int MaximumBridgeFunctionCharacters = 128;
        private const int MaximumBridgeMessageCharacters = 4 * 1024 * 1024;
        private const int PersistentLoopbackPortBase = 39280;
        private const string PersistentProfileDirectoryName = "PersistentProfile";

        private readonly WebView2 webView;
        private readonly IRuffleFrameHost sharedFrameHost;
        private readonly Control sharedHostControl;
        private readonly int ownerThreadId;
        private readonly RuffleServerMap serverMap = new RuffleServerMap();
        private readonly RuffleHostObject hostObject;
        private readonly string profileDirectory;
        private readonly bool deleteProfileOnDispose;
        private readonly string frameName;
        private readonly int preferredLoopbackPort;
        private readonly HostCallbackQueue hostCallbacks;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<string>> pendingCalls =
            new ConcurrentDictionary<long, TaskCompletionSource<string>>();
        private Uri trustedDocumentUri;
        private ClientSession session;
        // Read by bot and timer threads; written on the UI thread.
        private volatile RuffleLocalHost localHost;
        private IRuffleFrame sharedFrame;
        // Read from bot and timer threads.
        private volatile bool navigationReady;
        // The page's bridge socket; written on the local host's reader thread.
        private volatile bool bridgeConnected;
        private long nextCallId;
        // 1 after a UI-thread call timed out, until the page answers again.
        private int uiFailFast;
        private volatile bool disposed;

        public RuffleFlashBridge()
            : this(null, Guid.NewGuid().ToString("N"), 0, true)
        {
        }

        public RuffleFlashBridge(
            IRuffleFrameHost sharedFrameHost,
            string storageKey,
            int storageSlot)
            : this(sharedFrameHost, storageKey, storageSlot, false)
        {
        }

        private RuffleFlashBridge(
            IRuffleFrameHost sharedFrameHost,
            string storageKey,
            int storageSlot,
            bool deleteProfileOnDispose)
        {
            ownerThreadId = Thread.CurrentThread.ManagedThreadId;
            this.sharedFrameHost = sharedFrameHost;
            this.deleteProfileOnDispose = deleteProfileOnDispose;
            frameName = "grimoire-ruffle-" + Guid.NewGuid().ToString("N");
            preferredLoopbackPort = PersistentLoopbackPortBase + Math.Max(0, Math.Min(63, storageSlot));
            profileDirectory = deleteProfileOnDispose
                ? Path.Combine(AppPaths.RuffleWebViewDataDirectory, NormalizeStorageKey(storageKey))
                : Path.Combine(
                    AppPaths.RuffleWebViewDataDirectory,
                    PersistentProfileDirectoryName,
                    NormalizeStorageKey(storageKey));
            if (sharedFrameHost == null)
            {
                webView = new WebView2
                {
                    BackColor = System.Drawing.Color.Black,
                    DefaultBackgroundColor = System.Drawing.Color.Black,
                    Dock = DockStyle.Fill,
                    TabIndex = 0
                };
            }
            else
            {
                sharedHostControl = sharedFrameHost.InvocationControl
                    ?? throw new ArgumentException("The shared Ruffle host has no invocation control.", nameof(sharedFrameHost));
            }
            hostObject = new RuffleHostObject(this);
            hostCallbacks = new HostCallbackQueue(
                () => sharedFrameHost == null ? (Control)webView : sharedHostControl,
                () => session,
                (function, arguments) => FlashCall?.Invoke(null, function, arguments),
                (exception, function) => HandleFailure(exception, function));
        }

        public GameEngineKind Engine => GameEngineKind.Ruffle;

        public AxShockwaveFlash Control => null;

        public Control HostControl => sharedFrameHost == null ? (Control)webView : sharedHostControl;

        public bool UsesSharedHost => sharedFrameHost != null;

        public event Action<int> SwfLoadProgress;

        public event FlashBridgeCallHandler FlashCall;

        public event FlashBridgeErrorHandler FlashError;

        internal void BindSession(ClientSession value)
        {
            if (value == null)
                throw new ArgumentNullException(nameof(value));
            if (session != null && !ReferenceEquals(session, value))
                throw new InvalidOperationException("A Ruffle bridge cannot be moved to another client session.");
            session = value;
        }

        public void LoadMovie(byte[] swf)
        {
            if (swf == null || swf.Length == 0)
                throw new ArgumentException("The AQW client SWF is empty.", nameof(swf));
            ThrowIfDisposed();
            if (Thread.CurrentThread.ManagedThreadId != ownerThreadId)
                throw new InvalidOperationException("Ruffle must be initialized on its owning UI thread.");

            string runtimeDirectory = Path.Combine(AppPaths.ApplicationDirectory, "Ruffle");
            string pagePath = Path.Combine(AppPaths.ApplicationDirectory, "Resources", "Ruffle", "index.html");
            string page = File.ReadAllText(pagePath);
            RuffleLocalHost host = new RuffleLocalHost(
                runtimeDirectory,
                swf,
                page,
                serverMap,
                preferredLoopbackPort);
            AttachLocalHost(host);
            trustedDocumentUri = new Uri(host.BaseUrl + "index.html");

            // Initialization still waits by pumping: WebView2 creation and
            // frame attachment complete through the UI message loop. Game
            // calls never do; see Invoke.
            if (sharedFrameHost != null)
            {
                try
                {
                    sharedFrame = WaitForUiTask(
                        sharedFrameHost.AttachRuffleFrameAsync(
                            frameName,
                            session.Id.ToString("D"),
                            trustedDocumentUri,
                            hostObject),
                        ScriptTimeoutMilliseconds);
                    sharedFrame.Failed += SharedFrame_Failed;
                    return;
                }
                catch
                {
                    sharedFrameHost.DetachRuffleFrame(frameName);
                    DetachLocalHost();
                    throw;
                }
            }

            Directory.CreateDirectory(profileDirectory);
            CoreWebView2Environment environment = WaitForUiTask(
                CoreWebView2Environment.CreateAsync(null, profileDirectory),
                ScriptTimeoutMilliseconds);
            WaitForUiTask(webView.EnsureCoreWebView2Async(environment), ScriptTimeoutMilliseconds);
            ConfigureBrowser();
            webView.NavigationCompleted += WebView_NavigationCompleted;
            webView.CoreWebView2.ProcessFailed += CoreWebView2_ProcessFailed;
            webView.CoreWebView2.Navigate(host.BaseUrl + "index.html");
        }

        // The page's bridge socket is the only call channel; it belongs to
        // the page, so standalone and shared-frame modes share this path.
        private void AttachLocalHost(RuffleLocalHost host)
        {
            host.BridgeConnected += LocalHost_BridgeConnected;
            host.BridgeMessageReceived += LocalHost_BridgeMessageReceived;
            host.BridgeClosed += LocalHost_BridgeClosed;
            host.SynchronousCallHandler = HandleSynchronousHostCall;
            localHost = host;
        }

        private void DetachLocalHost()
        {
            RuffleLocalHost host = localHost;
            localHost = null;
            bridgeConnected = false;
            if (host == null)
                return;
            host.BridgeConnected -= LocalHost_BridgeConnected;
            host.BridgeMessageReceived -= LocalHost_BridgeMessageReceived;
            host.BridgeClosed -= LocalHost_BridgeClosed;
            host.SynchronousCallHandler = null;
            host.Dispose();
        }

        private void SharedFrame_Failed(Exception exception)
        {
            navigationReady = false;
            FailPendingCalls(new InvalidOperationException("The embedded Ruffle frame stopped before the game answered."));
            HandleFailure(
                exception ?? new InvalidOperationException("The embedded Ruffle frame stopped unexpectedly."),
                "SharedFrame");
            if (session != null && !session.IsDisposed)
                session.MarkFaulted();
        }

        private void ConfigureBrowser()
        {
            CoreWebView2Settings settings = webView.CoreWebView2.Settings;
            settings.AreBrowserAcceleratorKeysEnabled = false;
            settings.AreDefaultContextMenusEnabled = false;
            settings.AreDevToolsEnabled = false;
            settings.IsBuiltInErrorPageEnabled = false;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;
            webView.CoreWebView2.NavigationStarting += CoreWebView2_NavigationStarting;
            webView.CoreWebView2.NewWindowRequested += delegate(object sender, CoreWebView2NewWindowRequestedEventArgs e)
            {
                e.Handled = true;
            };
            webView.CoreWebView2.PermissionRequested += delegate(object sender, CoreWebView2PermissionRequestedEventArgs e)
            {
                e.State = CoreWebView2PermissionState.Deny;
            };
        }

        private void CoreWebView2_NavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (!IsTrustedTopLevelDocument(e.Uri))
            {
                e.Cancel = true;
                return;
            }

            // A permitted navigation replaces the page that owns any call in
            // flight; it can never answer those calls.
            FailPendingCalls(new InvalidOperationException("The Ruffle page navigated before the game answered."));
        }

        private bool IsTrustedTopLevelDocument(string value)
        {
            return trustedDocumentUri != null
                && Uri.TryCreate(value, UriKind.Absolute, out Uri candidate)
                && string.Equals(candidate.Scheme, trustedDocumentUri.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(candidate.Host, trustedDocumentUri.Host, StringComparison.OrdinalIgnoreCase)
                && candidate.Port == trustedDocumentUri.Port
                && string.Equals(candidate.AbsolutePath, trustedDocumentUri.AbsolutePath, StringComparison.Ordinal)
                && string.IsNullOrEmpty(candidate.Query)
                && string.IsNullOrEmpty(candidate.Fragment);
        }

        private void WebView_NavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            bool trustedSource = IsTrustedTopLevelDocument(webView.Source?.AbsoluteUri);
            if (e.IsSuccess && trustedSource)
            {
                navigationReady = true;
                return;
            }

            // A cancelled attempt to leave the tokenized local document must
            // not take an already-running client offline.
            if (navigationReady && trustedSource)
                return;

            navigationReady = false;
            FailPendingCalls(new InvalidOperationException("The local Ruffle page could not be loaded."));
            if (!e.IsSuccess || !trustedSource)
                HandleFailure(new InvalidOperationException("The local Ruffle page could not be loaded."), "Navigation");
        }

        private void CoreWebView2_ProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            // Chromium restarts recoverable child processes such as the GPU,
            // utility, and plug-in processes. Treating those restarts as a
            // dead client hides an otherwise live Ruffle surface behind the
            // initialization-failed placeholder. Only loss of the browser or
            // a renderer that owns page state is terminal for this session.
            if (!IsFatalProcessFailure(e.ProcessFailedKind))
                return;

            navigationReady = false;
            FailPendingCalls(new InvalidOperationException("The Ruffle browser process stopped before the game answered."));
            HandleFailure(
                new InvalidOperationException(
                    "The Ruffle browser process stopped unexpectedly (" + e.ProcessFailedKind + ")."),
                "ProcessFailed");
            if (session != null && !session.IsDisposed)
                session.MarkFaulted();
        }

        internal static bool IsFatalProcessFailure(CoreWebView2ProcessFailedKind kind)
        {
            return kind == CoreWebView2ProcessFailedKind.BrowserProcessExited
                || kind == CoreWebView2ProcessFailedKind.RenderProcessExited
                || kind == CoreWebView2ProcessFailedKind.FrameRenderProcessExited;
        }

        internal string Dispatch(string function, string argumentsJson)
        {
            if (disposed
                || string.IsNullOrWhiteSpace(function)
                || function.Length > MaximumBridgeFunctionCharacters
                || (argumentsJson != null && argumentsJson.Length > MaximumBridgeMessageCharacters))
            {
                return null;
            }

            JArray arguments;
            try
            {
                arguments = string.IsNullOrWhiteSpace(argumentsJson)
                    ? new JArray()
                    : JArray.Parse(argumentsJson);
            }
            catch (JsonException exception)
            {
                HandleFailure(exception, function);
                return null;
            }

            IDisposable scope = session == null ? null : ClientSessionContext.Push(session);
            try
            {
                string first = FirstArgument(arguments);
                if (RequiresDeferredHostCallback(function))
                {
                    object[] callbackArguments = arguments
                        .Select(argument => argument.ToObject<object>())
                        .ToArray();
                    hostCallbacks.Enqueue(function, first, callbackArguments);
                    return null;
                }

                switch (function)
                {
                    case "progress":
                        if (int.TryParse(first, NumberStyles.Integer, CultureInfo.InvariantCulture, out int progress))
                        {
                            SwfLoadProgress?.Invoke(progress);
                            Flash.NotifySwfLoadProgress(progress);
                        }
                        return null;
                    case "modifyServers":
                        return serverMap.Rewrite(first.Trim());
                    case "bridgeReady":
                        navigationReady = true;
                        hostCallbacks.ScheduleDrain();
                        return null;
                    case "loadError":
                        HandleFailure(new InvalidOperationException(string.IsNullOrWhiteSpace(first)
                            ? "Ruffle reported a client loading error."
                            : first), function);
                        if (session != null && !session.IsDisposed && !session.IsReady)
                            session.MarkFaulted();
                        return null;
                    case "bridgeDropped":
                        HandleFailure(new InvalidOperationException(
                            "Ruffle dropped " + first + " host callbacks that did not fit the bridge queue or size limit."), function);
                        return null;
                    default:
                        return null;
                }
            }
            catch (Exception exception)
            {
                HandleFailure(exception, function);
                return null;
            }
            finally
            {
                scope?.Dispose();
            }
        }

        internal static string FirstArgument(JArray arguments)
        {
            return arguments.Count == 0 || arguments[0].Type == JTokenType.Null
                ? string.Empty
                : arguments[0].Type == JTokenType.String
                    ? arguments[0].Value<string>()
                    : arguments[0].ToString(Formatting.None);
        }

        // Local host server thread. Only return-bearing ActionScript calls
        // arrive here; everything that touches UI or session state is posted
        // to the UI thread so a UI thread blocked on the bridge cannot
        // deadlock the page's synchronous XHR.
        private bool HandleSynchronousHostCall(string function, string argumentsJson, out string value)
        {
            value = null;
            if (!string.Equals(function, "modifyServers", StringComparison.Ordinal))
                return false;
            if (disposed || (argumentsJson != null && argumentsJson.Length > MaximumBridgeMessageCharacters))
                return true;

            Action applyLoginState = null;
            IDisposable scope = null;
            try
            {
                JArray arguments = string.IsNullOrWhiteSpace(argumentsJson)
                    ? new JArray()
                    : JArray.Parse(argumentsJson);
                ClientSession owner = session;
                if (owner != null && !owner.IsDisposed)
                    scope = ClientSessionContext.Push(owner);
                value = serverMap.Rewrite(FirstArgument(arguments).Trim(), out applyLoginState);
            }
            catch (Exception exception)
            {
                value = null;
                HandleFailure(exception, function);
            }
            finally
            {
                scope?.Dispose();
                if (applyLoginState != null)
                    PostToUi(delegate { RunInSession(applyLoginState, function); });
            }
            return true;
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
            Control dispatcher = sharedFrameHost == null ? (Control)webView : sharedHostControl;
            if (disposed || dispatcher == null || dispatcher.IsDisposed || !dispatcher.IsHandleCreated)
                return false;
            try
            {
                dispatcher.BeginInvoke(action);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private void LocalHost_BridgeConnected()
        {
            if (disposed)
                return;
            Volatile.Write(ref uiFailFast, 0);
            bridgeConnected = true;
        }

        private void LocalHost_BridgeClosed()
        {
            bridgeConnected = false;
            FailPendingCalls(new InvalidOperationException("The Ruffle bridge closed before the game answered."));
            // The socket also closes when the browser surface is torn down
            // ahead of this bridge, so the close itself is only a warning.
            // Calls it interrupted report their own failures, and page loss is
            // reported by the navigation and process-failure handlers.
            if (!disposed)
                StartupDiagnostics.RecordWarning("Ruffle engine", new InvalidOperationException("The Ruffle bridge connection closed."));
        }

        // The connection's reader thread, one message at a time in order.
        private void LocalHost_BridgeMessageReceived(string text)
        {
            if (disposed)
                return;
            if (!TryReadBridgeEnvelope(text, out string type, out long id, out string name, out string arguments))
            {
                localHost?.CloseBridgeConnection();
                return;
            }

            if (string.Equals(type, "result", StringComparison.Ordinal))
            {
                if (pendingCalls.TryGetValue(id, out TaskCompletionSource<string> completion))
                    completion.TrySetResult(text);
                // Any answer, including a late one for a timed-out call, shows
                // the page is processing calls again.
                Volatile.Write(ref uiFailFast, 0);
                return;
            }

            if (name.Length > MaximumBridgeFunctionCharacters)
            {
                localHost?.CloseBridgeConnection();
                return;
            }
            try
            {
                if (RequiresDeferredHostCallback(name))
                {
                    // Thread-safe: parses and appends to the ordered queue,
                    // whose drain is posted to the UI thread.
                    Dispatch(name, arguments);
                }
                else
                {
                    PostToUi(delegate { Dispatch(name, arguments); });
                }
            }
            catch (ObjectDisposedException)
            {
                // The owning session closed while the page was still sending.
            }
        }

        /// <summary>
        /// Reads only the envelope fields of a page message. Results stop as
        /// soon as their id is known so a large value is parsed only once, by
        /// the waiting caller.
        /// </summary>
        internal static bool TryReadBridgeEnvelope(
            string text,
            out string type,
            out long id,
            out string name,
            out string arguments)
        {
            type = null;
            id = 0;
            name = null;
            arguments = null;
            bool hasId = false;
            if (string.IsNullOrEmpty(text))
                return false;
            try
            {
                using (JsonTextReader reader = new JsonTextReader(new StringReader(text)))
                {
                    reader.DateParseHandling = DateParseHandling.None;
                    if (!reader.Read() || reader.TokenType != JsonToken.StartObject)
                        return false;
                    while (reader.Read() && reader.TokenType != JsonToken.EndObject)
                    {
                        if (reader.TokenType != JsonToken.PropertyName)
                            return false;
                        string property = (string)reader.Value;
                        if (!reader.Read())
                            return false;
                        switch (property)
                        {
                            case "type":
                                if (reader.TokenType != JsonToken.String)
                                    return false;
                                type = (string)reader.Value;
                                break;
                            case "id":
                                if (reader.TokenType != JsonToken.Integer || !(reader.Value is long))
                                    return false;
                                id = (long)reader.Value;
                                hasId = true;
                                break;
                            case "name":
                                if (reader.TokenType != JsonToken.String)
                                    return false;
                                name = (string)reader.Value;
                                break;
                            case "args":
                                if (reader.TokenType != JsonToken.String)
                                    return false;
                                arguments = (string)reader.Value;
                                break;
                            default:
                                reader.Skip();
                                break;
                        }
                        if (hasId && string.Equals(type, "result", StringComparison.Ordinal))
                            return true;
                    }
                }
            }
            catch (JsonException)
            {
                return false;
            }
            return string.Equals(type, "ext", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(name);
        }

        private void FailPendingCalls(Exception exception)
        {
            foreach (KeyValuePair<long, TaskCompletionSource<string>> pending in pendingCalls)
                pending.Value.TrySetException(exception);
        }

        internal static bool RequiresDeferredHostCallback(string function)
        {
            return !string.Equals(function, "progress", StringComparison.Ordinal)
                && !string.Equals(function, "modifyServers", StringComparison.Ordinal)
                && !string.Equals(function, "bridgeReady", StringComparison.Ordinal)
                && !string.Equals(function, "loadError", StringComparison.Ordinal)
                && !string.Equals(function, "bridgeDropped", StringComparison.Ordinal);
        }

        public T Call<T>(string function, params object[] args)
        {
            try
            {
                JToken value = Invoke(function, args);
                if (value == null || value.Type == JTokenType.Null)
                    return default(T);
                return (T)ConvertDirectResult(value, typeof(T));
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
                return ConvertDirectResult(value, resultType);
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
                return (T)ConvertSerializedResult(value, typeof(T));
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

        internal static object ConvertDirectResult(JToken value, Type resultType)
        {
            if (resultType == null)
                throw new ArgumentNullException(nameof(resultType));
            return value == null || value.Type == JTokenType.Null
                ? null
                : value.ToObject(resultType);
        }

        internal static object ConvertSerializedResult(JToken value, Type resultType)
        {
            if (resultType == null)
                throw new ArgumentNullException(nameof(resultType));
            if (value == null || value.Type == JTokenType.Null)
                return null;
            string serialized = value.Type == JTokenType.String
                ? value.Value<string>()
                : value.ToString(Formatting.None);
            return JsonConvert.DeserializeObject(serialized, resultType);
        }

        private JToken Invoke(string function, object[] args)
        {
            ThrowIfDisposed();
            if (string.IsNullOrWhiteSpace(function)
                || function.Length > MaximumBridgeFunctionCharacters)
            {
                throw new ArgumentException("A game callback name is required.", nameof(function));
            }
            // Plain fields only: this runs on UI, bot, and timer threads.
            RuffleLocalHost host = localHost;
            if (!navigationReady || !bridgeConnected || host == null)
                throw new RuffleNotReadyException();

            bool onUiThread = Thread.CurrentThread.ManagedThreadId == ownerThreadId;
            if (onUiThread && Volatile.Read(ref uiFailFast) != 0)
                throw new RuffleNotReadyException("Ruffle is still busy with an earlier game call.");

            long id = Interlocked.Increment(ref nextCallId);
            string message = BuildCallMessage(id, function, args);
            TaskCompletionSource<string> completion =
                new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            pendingCalls[id] = completion;
            try
            {
                // Registered before this check so a concurrent close either
                // is seen here or fails the call through FailPendingCalls.
                if (!bridgeConnected)
                    throw new RuffleNotReadyException();
                try
                {
                    host.SendBridgeMessage(message);
                }
                catch (InvalidOperationException) when (!host.IsBridgeConnected)
                {
                    throw new RuffleNotReadyException();
                }

                // Block the calling thread without pumping messages. The
                // reply is completed by the local host's reader thread, so a
                // UI-thread caller never runs timers, clicks, or posted
                // callbacks (and therefore never re-enters the bridge) while
                // it waits, matching Flash ActiveX CallFunction.
                int timeout = onUiThread ? UiCallTimeoutMilliseconds : ScriptTimeoutMilliseconds;
                if (!WaitWithoutPumping(completion.Task, timeout))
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
                return ParseInvocationResponse(completion.Task.GetAwaiter().GetResult());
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

        private static string BuildCallMessage(long id, string function, object[] args)
        {
            string message = JsonConvert.SerializeObject(new
            {
                id,
                type = "call",
                name = function,
                args = args ?? Array.Empty<object>()
            });
            if (message.Length > MaximumBridgeMessageCharacters)
                throw new InvalidOperationException("The Ruffle game callback exceeded the safety limit.");
            return message;
        }

        /// <summary>
        /// Parses one result message: <c>{"id":n,"type":"result","ok":true,
        /// "value":...}</c> or <c>{"ok":false,"error":"..."}</c>.
        /// </summary>
        internal static JToken ParseInvocationResponse(string responseText)
        {
            if (responseText == null || responseText.Length > MaximumBridgeMessageCharacters)
                throw new InvalidOperationException("The Ruffle game response exceeded the safety limit.");
            JObject response = JObject.Parse(responseText);
            if (response["ok"]?.Value<bool>() != true)
                throw new InvalidOperationException(response["error"]?.Value<string>() ?? "The Ruffle game callback failed.");
            JToken value = response["value"];
            if (value != null && value.Type == JTokenType.String)
                return new JValue(NormalizeActionScriptJson(value.Value<string>()));
            return value;
        }

        /// <summary>
        /// Ruffle's ActionScript JSON.stringify writes integral Numbers as
        /// "1493773624.0" where Flash Player writes "1493773624". Game models
        /// and legacy bot code deserialize those strings into int/long fields,
        /// so rewrite integral floats to the Flash form. getGameObject
        /// stringifies any value, so a bare integral number ("-0.0") is
        /// rewritten too. Quoted strings, non-integral numbers, and non-JSON
        /// text are returned unchanged.
        /// </summary>
        internal static string NormalizeActionScriptJson(string text)
        {
            if (string.IsNullOrEmpty(text) || text.IndexOf(".0", StringComparison.Ordinal) < 0)
                return text;
            int start = 0;
            while (start < text.Length && char.IsWhiteSpace(text[start]))
                start++;
            if (start == text.Length)
                return text;
            if (text[start] == '-' || (text[start] >= '0' && text[start] <= '9'))
                return NormalizeActionScriptNumber(text);
            if (text[start] != '{' && text[start] != '[')
                return text;

            JContainer root;
            try
            {
                using (JsonTextReader reader = new JsonTextReader(new StringReader(text)))
                {
                    reader.DateParseHandling = DateParseHandling.None;
                    reader.FloatParseHandling = FloatParseHandling.Double;
                    root = JToken.ReadFrom(reader) as JContainer;
                    if (root == null || reader.Read())
                        return text;
                }
            }
            catch (JsonException)
            {
                return text;
            }

            bool changed = false;
            foreach (JValue number in root.DescendantsAndSelf().OfType<JValue>().Where(item => item.Type == JTokenType.Float).ToList())
            {
                double candidate = (double)number.Value;
                if (candidate == Math.Floor(candidate)
                    && Math.Abs(candidate) <= 9007199254740992d
                    && !double.IsInfinity(candidate))
                {
                    number.Value = (long)candidate;
                    changed = true;
                }
            }
            return changed ? root.ToString(Formatting.None) : text;
        }

        private static string NormalizeActionScriptNumber(string text)
        {
            try
            {
                using (JsonTextReader reader = new JsonTextReader(new StringReader(text)))
                {
                    reader.DateParseHandling = DateParseHandling.None;
                    reader.FloatParseHandling = FloatParseHandling.Double;
                    if (!reader.Read() || reader.TokenType != JsonToken.Float || !(reader.Value is double))
                        return text;
                    double candidate = (double)reader.Value;
                    if (reader.Read())
                        return text;
                    if (double.IsNaN(candidate)
                        || double.IsInfinity(candidate)
                        || candidate != Math.Floor(candidate)
                        || Math.Abs(candidate) > 9007199254740992d)
                    {
                        return text;
                    }
                    return ((long)candidate).ToString(CultureInfo.InvariantCulture);
                }
            }
            catch (JsonException)
            {
                return text;
            }
        }

        private static T WaitForUiTask<T>(Task<T> task, int timeoutMilliseconds)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (!task.IsCompleted && timer.ElapsedMilliseconds < timeoutMilliseconds)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }
            if (!task.IsCompleted)
                throw new TimeoutException("Ruffle did not respond before the safety timeout.");
            return task.GetAwaiter().GetResult();
        }

        private static void WaitForUiTask(Task task, int timeoutMilliseconds)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (!task.IsCompleted && timer.ElapsedMilliseconds < timeoutMilliseconds)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }
            if (!task.IsCompleted)
                throw new TimeoutException("Ruffle did not initialize before the safety timeout.");
            task.GetAwaiter().GetResult();
        }

        private void HandleFailure(Exception exception, string function, params object[] args)
        {
            FlashError?.Invoke(null, exception, function, args);
            Flash.NotifyFlashError(null, exception, function, args);
            // Callers poll while the game is still loading; that is expected
            // and must not produce a crash report per call.
            if (exception is RuffleNotReadyException)
                StartupDiagnostics.RecordWarning("Ruffle engine", exception);
            else
                StartupDiagnostics.RecordException("Ruffle engine", exception, false);
        }

        // Shared with NativeRuffleFlashBridge. Smoke tests match the type name.
        internal sealed class RuffleNotReadyException : InvalidOperationException
        {
            public RuffleNotReadyException()
                : base("Ruffle is not ready yet.")
            {
            }

            public RuffleNotReadyException(string message)
                : base(message)
            {
            }
        }

        private void ThrowIfDisposed()
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(RuffleFlashBridge));
        }

        private static string NormalizeStorageKey(string value)
        {
            string candidate = string.IsNullOrWhiteSpace(value) ? "Default" : value.Trim();
            char[] normalized = candidate
                .Take(40)
                .Select(character => char.IsLetterOrDigit(character) || character == '-' || character == '_'
                    ? character
                    : '-')
                .ToArray();
            string result = new string(normalized).Trim('-');
            return string.IsNullOrWhiteSpace(result) ? "Default" : result;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            if (Thread.CurrentThread.ManagedThreadId != ownerThreadId)
                throw new InvalidOperationException("Ruffle must be disposed on its owning UI thread.");

            disposed = true;
            navigationReady = false;
            bridgeConnected = false;
            // Worker threads may still be waiting on the page; release them
            // now instead of at their timeout.
            FailPendingCalls(new ObjectDisposedException(nameof(RuffleFlashBridge)));
            hostCallbacks.Close();
            DetachLocalHost();
            if (sharedFrame != null)
            {
                sharedFrame.Failed -= SharedFrame_Failed;
                sharedFrame.Dispose();
                sharedFrame = null;
            }
            else if (sharedFrameHost != null)
            {
                sharedFrameHost.DetachRuffleFrame(frameName);
            }
            if (webView != null)
            {
                if (webView.CoreWebView2 != null)
                {
                    webView.CoreWebView2.NavigationStarting -= CoreWebView2_NavigationStarting;
                    webView.CoreWebView2.ProcessFailed -= CoreWebView2_ProcessFailed;
                }
                webView.NavigationCompleted -= WebView_NavigationCompleted;
                webView.Dispose();
            }
            TryDeleteProfileDirectory();
            SwfLoadProgress = null;
            FlashCall = null;
            FlashError = null;
        }

        private void TryDeleteProfileDirectory()
        {
            if (!deleteProfileOnDispose)
                return;
            try
            {
                string root = Path.GetFullPath(AppPaths.RuffleWebViewDataDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string target = Path.GetFullPath(profileDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(Path.GetDirectoryName(target), root, StringComparison.OrdinalIgnoreCase))
                    return;
                if (Directory.Exists(target))
                    Directory.Delete(target, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        // Still handed to IRuffleFrameHost, whose contract requires a host
        // object for shared frames. The page itself no longer calls it: a
        // synchronous host-object call while the UI thread is blocked on the
        // bridge socket would deadlock. All page traffic uses the socket or
        // the synchronous XHR route.
        [ComVisible(true)]
        [ClassInterface(ClassInterfaceType.AutoDual)]
        public sealed class RuffleHostObject
        {
            private readonly RuffleFlashBridge bridge;

            internal RuffleHostObject(RuffleFlashBridge bridge)
            {
                this.bridge = bridge;
            }

            public string Dispatch(string function, string argumentsJson)
            {
                return bridge.Dispatch(function, argumentsJson);
            }
        }
    }
}
