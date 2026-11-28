using AxShockwaveFlashObjects;
using Grimoire.Clients;
using Microsoft.Web.WebView2.WinForms;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

// Compiled with the .NET Framework csc (C# 5): no interpolation, nameof,
// null-conditional operators, or out variables.
internal static class RuffleBridgeResponsivenessSmoke
{
    private const int CallbackCount = 24;
    private const int CallbackCostMilliseconds = 1;
    private const int MaximumHeartbeatDelayMilliseconds = 100;
    private const int TestTimeoutMilliseconds = 5000;
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private const string PageStub =
        "window.grimoireInvoke = function (name, args) {"
        + " if (name === 'busy') { var end = Date.now() + args[0]; while (Date.now() < end) { } return { ok: true, value: 'busy:' + args[0] }; }"
        + " if (name === 'emit') { for (var i = 0; i < args[1]; i++) { window.packetFromServer(args[0] + i); } return { ok: true, value: 'emitted' }; }"
        + " if (name === 'sync') { return { ok: true, value: window.modifyServers(args[0]) }; }"
        + " if (name === 'raw' || name === 'getGameObject') { return { ok: true, value: args[0] }; }"
        + " if (name === 'fail') { return { ok: false, error: 'stub failure' }; }"
        + " return { ok: true, value: name + ':' + (args.length ? args[0] : '') };"
        + " }; 'stubbed';";

    private const string ServerList = "{\"servers\":[{\"sIP\":\"twilly.aq.com\",\"iPort\":5588}]}";

    [STAThread]
    private static int Main()
    {
        RuffleFlashBridge bridge = null;
        Form host = null;
        try
        {
            Application.EnableVisualStyles();
            host = new Form
            {
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Left = -32000,
                Top = -32000,
                Width = 320,
                Height = 240
            };
            bridge = new RuffleFlashBridge();
            host.Controls.Add(bridge.HostControl);
            host.Show();

            TestCallbackBurst(bridge, host);
            TestRealPageChannel(bridge, host);
            TestFakePageChannel();
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            if (bridge != null)
                bridge.Dispose();
            if (host != null)
                host.Dispose();
        }
    }

    private static void TestCallbackBurst(RuffleFlashBridge bridge, Form host)
    {
        int processed = 0;
        Stopwatch timer = new Stopwatch();
        long heartbeatDelay = -1;
        FlashBridgeCallHandler onCall = delegate(AxShockwaveFlash flash, string function, object[] arguments)
        {
            if (processed == 0)
            {
                timer.Start();
                host.BeginInvoke(new Action(delegate
                {
                    heartbeatDelay = timer.ElapsedMilliseconds;
                }));
            }
            int sequence = Convert.ToInt32(arguments[0]);
            if (sequence != processed)
                throw new InvalidOperationException("The Ruffle callback queue changed packet order.");
            Thread.Sleep(CallbackCostMilliseconds);
            processed++;
        };
        bridge.FlashCall += onCall;
        try
        {
            MethodInfo dispatch = typeof(RuffleFlashBridge).GetMethod("Dispatch", Instance);
            if (dispatch == null)
                throw new InvalidOperationException("The Ruffle host callback entry point was not found.");

            for (int index = 0; index < CallbackCount; index++)
                dispatch.Invoke(bridge, new object[] { "packetFromServer", "[" + index + "]" });

            Stopwatch testTimer = Stopwatch.StartNew();
            while (heartbeatDelay < 0 && testTimer.ElapsedMilliseconds < TestTimeoutMilliseconds)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }

            if (heartbeatDelay < 0)
                throw new TimeoutException("The UI heartbeat was never processed.");
            if (heartbeatDelay > MaximumHeartbeatDelayMilliseconds)
            {
                throw new InvalidOperationException(
                    "The Ruffle callback burst starved the UI thread for "
                    + heartbeatDelay
                    + " ms; the maximum responsive interval is "
                    + MaximumHeartbeatDelayMilliseconds
                    + " ms.");
            }
            if (processed <= 0 || processed >= CallbackCount)
                throw new InvalidOperationException("The responsiveness probe did not observe a time-sliced callback drain.");

            PumpUntil(delegate { return processed >= CallbackCount; }, TestTimeoutMilliseconds, "Callback drain");
            if (processed != CallbackCount)
                throw new InvalidOperationException("The Ruffle callback queue did not preserve every callback.");
        }
        finally
        {
            bridge.FlashCall -= onCall;
        }

        Console.WriteLine(
            "PASS: Ruffle callback bursts preserve UI responsiveness and ordered delivery (heartbeat "
            + heartbeatDelay
            + " ms).");
    }

    // The real index.html in a real WebView2, with only the Ruffle player
    // call replaced by a stub. Every call travels over the bridge socket.
    private static void TestRealPageChannel(RuffleFlashBridge bridge, Form host)
    {
        // WebView2 initialization resumes through the UI synchronization
        // context, which Application.Run installs in the real client.
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        ErrorLog errors = new ErrorLog();
        bridge.FlashError += errors.Handler;

        bridge.LoadMovie(BuildMinimalSwf());
        PumpUntil(
            delegate { return GetField<bool>(bridge, "bridgeConnected") && GetField<bool>(bridge, "navigationReady"); },
            30000,
            "The Ruffle page bridge connection");
        WebView2 webView = (WebView2)bridge.HostControl;
        string stubbed = (string)PumpUntilComplete(webView.ExecuteScriptAsync(PageStub), "Page stub injection");
        if (stubbed != "\"stubbed\"")
            throw new InvalidOperationException("The page stub was not installed.");
        errors.Clear();

        TestConcurrentCalls(bridge, host, errors);
        TestNoPumping(bridge, host, errors);
        TestCallbacksDuringBlockedCall(bridge, errors);
        TestSynchronousXhr(bridge, errors);
        TestNormalization(bridge, errors);
        TestUiFailFast(bridge, errors);

        bridge.FlashError -= errors.Handler;
    }

    // a. Four worker threads and the UI thread call at once; every reply is
    // correlated by id. No call may be rejected for re-entrancy.
    private static void TestConcurrentCalls(RuffleFlashBridge bridge, Form host, ErrorLog errors)
    {
        const int Workers = 4;
        const int CallsPerWorker = 15;
        object sync = new object();
        int mismatches = 0;
        int completed = 0;
        Thread[] threads = new Thread[Workers];
        for (int worker = 0; worker < Workers; worker++)
        {
            int id = worker;
            threads[worker] = new Thread(delegate()
            {
                for (int call = 0; call < CallsPerWorker; call++)
                {
                    string argument = "w" + id + "-" + call;
                    string value = bridge.Call<string>("echo", argument);
                    lock (sync)
                    {
                        if (value != "echo:" + argument)
                            mismatches++;
                        completed++;
                    }
                }
            });
            threads[worker].IsBackground = true;
        }
        foreach (Thread thread in threads)
            thread.Start();

        int uiCalls = 0;
        int postedCalls = 0;
        Stopwatch timer = Stopwatch.StartNew();
        while (threads.Any(thread => thread.IsAlive) && timer.ElapsedMilliseconds < TestTimeoutMilliseconds * 6)
        {
            // A posted UI handler (timer, click) makes its own call after the
            // current UI call returns instead of nesting inside it.
            int postedId = uiCalls;
            host.BeginInvoke(new Action(delegate
            {
                string posted = bridge.Call<string>("posted", postedId.ToString());
                lock (sync)
                {
                    if (posted != "posted:" + postedId)
                        mismatches++;
                    postedCalls++;
                }
            }));

            string value = bridge.Call<string>("ui", uiCalls.ToString());
            if (value != "ui:" + uiCalls)
                lock (sync) mismatches++;
            uiCalls++;
            Application.DoEvents();
        }

        if (threads.Any(thread => thread.IsAlive))
            throw new TimeoutException("Concurrent Ruffle bridge calls did not finish.");
        PumpUntil(delegate { return postedCalls >= uiCalls; }, TestTimeoutMilliseconds, "Posted UI calls");
        errors.ThrowIfAny("Concurrent Ruffle bridge calls");
        if (mismatches != 0 || completed != Workers * CallsPerWorker || postedCalls != uiCalls)
        {
            throw new InvalidOperationException(
                "Concurrent Ruffle bridge calls returned wrong values (" + mismatches + " mismatches, "
                + completed + " worker calls, " + postedCalls + "/" + uiCalls + " posted calls).");
        }

        Console.WriteLine(
            "PASS: " + completed + " worker-thread, " + uiCalls + " UI-thread, and " + postedCalls
            + " posted UI-thread Ruffle calls returned their own values over the bridge socket.");
    }

    // b. A UI-thread call blocks without pumping: a callback posted and a
    // timer started before the call do not run until the call returns.
    private static void TestNoPumping(RuffleFlashBridge bridge, Form host, ErrorLog errors)
    {
        bool postedRan = false;
        int ticks = 0;
        System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1 };
        timer.Tick += delegate { ticks++; };
        try
        {
            timer.Start();
            host.BeginInvoke(new Action(delegate { postedRan = true; }));
            Stopwatch elapsed = Stopwatch.StartNew();
            string value = bridge.Call<string>("busy", 300);
            elapsed.Stop();
            bool postedDuringCall = postedRan;
            int ticksDuringCall = ticks;

            errors.ThrowIfAny("Blocking UI-thread call");
            if (value != "busy:300")
                throw new InvalidOperationException("The blocking UI-thread call returned the wrong value: " + value);
            if (elapsed.ElapsedMilliseconds < 250)
                throw new InvalidOperationException("The page did not keep the UI-thread call busy.");
            if (postedDuringCall || ticksDuringCall != 0)
            {
                throw new InvalidOperationException(
                    "A UI-thread Ruffle call pumped messages (posted callback ran: " + postedDuringCall
                    + ", timer ticks: " + ticksDuringCall + ").");
            }

            PumpUntil(delegate { return postedRan && ticks > 0; }, TestTimeoutMilliseconds, "Posted work after the call");
        }
        finally
        {
            timer.Stop();
            timer.Dispose();
        }

        Console.WriteLine(
            "PASS: a 300 ms UI-thread Ruffle call ran no posted callbacks or timer ticks until it returned.");
    }

    // c. Page-to-host callbacks sent while the UI thread is blocked in a call
    // are delivered after it returns, in order, and a handler can call back
    // into the page.
    private static void TestCallbacksDuringBlockedCall(RuffleFlashBridge bridge, ErrorLog errors)
    {
        const int Count = 20;
        List<string> received = new List<string>();
        string innerResult = null;
        FlashBridgeCallHandler onCall = delegate(AxShockwaveFlash flash, string function, object[] arguments)
        {
            if (function != "packetFromServer")
                return;
            received.Add(Convert.ToString(arguments[0]));
            if (received.Count == 1)
                innerResult = bridge.Call<string>("echo", "inner");
        };
        bridge.FlashCall += onCall;
        try
        {
            string value = bridge.Call<string>("emit", "e", Count);
            int deliveredDuringCall = received.Count;
            if (value != "emitted")
                throw new InvalidOperationException("The emitting call returned the wrong value: " + value);
            if (deliveredDuringCall != 0)
                throw new InvalidOperationException("A page callback ran inside a blocked UI-thread call.");

            PumpUntil(delegate { return received.Count >= Count; }, TestTimeoutMilliseconds, "Deferred page callbacks");
            for (int index = 0; index < Count; index++)
            {
                if (received[index] != "e" + index)
                    throw new InvalidOperationException("Page callbacks arrived out of order.");
            }
            if (innerResult != "echo:inner")
                throw new InvalidOperationException("A callback handler could not call back into the page.");
            errors.ThrowIfAny("Deferred page callbacks");
        }
        finally
        {
            bridge.FlashCall -= onCall;
        }

        Console.WriteLine(
            "PASS: " + Count + " page callbacks sent during a blocked UI-thread call arrived afterwards, in order.");
    }

    // d. modifyServers returns through synchronous XHR answered on a local
    // host thread, even while the UI thread is blocked in the outer call.
    private static void TestSynchronousXhr(RuffleFlashBridge bridge, ErrorLog errors)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        string rewritten = bridge.Call<string>("sync", ServerList);
        elapsed.Stop();
        errors.ThrowIfAny("Synchronous XHR host call");
        if (rewritten == null
            || rewritten.IndexOf("\"sIP\":\"127.0.0.1\"", StringComparison.Ordinal) < 0
            || rewritten.IndexOf("\"iPort\":41000", StringComparison.Ordinal) < 0
            || rewritten.IndexOf("\"RealAddress\":\"twilly.aq.com\"", StringComparison.Ordinal) < 0)
        {
            throw new InvalidOperationException("modifyServers did not return the socket-slot rewrite: " + rewritten);
        }
        if (elapsed.ElapsedMilliseconds > 2000)
            throw new InvalidOperationException("The synchronous XHR host call waited on the UI thread.");

        Console.WriteLine(
            "PASS: modifyServers returned its rewrite through synchronous XHR while the UI thread was blocked ("
            + elapsed.ElapsedMilliseconds + " ms).");
    }

    // g. Returned strings are normalized to Flash Player's number format.
    private static void TestNormalization(RuffleFlashBridge bridge, ErrorLog errors)
    {
        ExpectEqual("1493773624", bridge.GetGameObject("1493773624.0"), "bare integral getGameObject value");
        ExpectEqual("0", bridge.Call<string>("raw", "-0.0"), "bare negative zero");
        ExpectEqual("12.5", bridge.Call<string>("raw", "12.5"), "non-integral number");
        ExpectEqual("[{\"a\":3}]", bridge.Call<string>("raw", "[{\"a\":3.0}]"), "integral float in JSON");
        ExpectEqual("\"v1.0\"", bridge.Call<string>("raw", "\"v1.0\""), "quoted string");
        ExpectEqual("level 1.0", bridge.Call<string>("raw", "level 1.0"), "plain text");
        errors.ThrowIfAny("Normalization calls");

        string failed = bridge.Call<string>("fail");
        Exception failure = errors.Single();
        if (failed != null || failure == null || failure.Message != "stub failure")
            throw new InvalidOperationException("A failed page call was not surfaced with its page error.");

        Console.WriteLine("PASS: bridge results keep the legacy number format and surface page errors.");
    }

    // A UI-thread call that times out (5 s) makes later UI-thread calls fail
    // fast until the page answers again; worker calls keep working.
    private static void TestUiFailFast(RuffleFlashBridge bridge, ErrorLog errors)
    {
        Stopwatch elapsed = Stopwatch.StartNew();
        string value = bridge.Call<string>("busy", 5600);
        elapsed.Stop();
        Exception timeout = errors.Single();
        if (value != null || !(timeout is TimeoutException))
            throw new InvalidOperationException("A busy page did not time out the UI-thread call.");
        if (elapsed.ElapsedMilliseconds < 4800 || elapsed.ElapsedMilliseconds > 5800)
            throw new InvalidOperationException("The UI-thread timeout was " + elapsed.ElapsedMilliseconds + " ms instead of 5 s.");

        Stopwatch fast = Stopwatch.StartNew();
        value = bridge.Call<string>("echo", "fast");
        fast.Stop();
        Exception rejected = errors.Single();
        if (value != null
            || rejected == null
            || rejected.GetType().Name != "RuffleNotReadyException"
            || fast.ElapsedMilliseconds > 100)
        {
            throw new InvalidOperationException("A UI-thread call after a timeout did not fail fast.");
        }

        string workerValue = null;
        Thread worker = new Thread(delegate() { workerValue = bridge.Call<string>("echo", "worker"); });
        worker.IsBackground = true;
        worker.Start();
        PumpUntil(delegate { return !worker.IsAlive; }, TestTimeoutMilliseconds, "Worker call during UI fail-fast");
        if (workerValue != "echo:worker")
            throw new InvalidOperationException("A worker call failed while UI-thread calls were failing fast.");

        PumpUntil(delegate { return GetField<int>(bridge, "uiFailFast") == 0; }, TestTimeoutMilliseconds, "UI fail-fast recovery");
        ExpectEqual("echo:recovered", bridge.Call<string>("echo", "recovered"), "UI call after recovery");
        errors.ThrowIfAny("UI fail-fast recovery");

        Console.WriteLine(
            "PASS: a busy page timed out one UI-thread call after 5 s, later UI calls failed in "
            + fast.ElapsedMilliseconds + " ms until the page answered, and worker calls kept working.");
    }

    // e and f: the bridge route driven by a raw WebSocket client acting as
    // the page, so close and protocol violations can be produced exactly.
    private static void TestFakePageChannel()
    {
        RuffleFlashBridge bridge = new RuffleFlashBridge();
        ErrorLog errors = new ErrorLog();
        bridge.FlashError += errors.Handler;
        try
        {
            Type hostType = typeof(RuffleFlashBridge).Assembly.GetType("Grimoire.Clients.RuffleLocalHost", true);
            object serverMap = typeof(RuffleFlashBridge).GetField("serverMap", Instance).GetValue(bridge);
            object localHost = Activator.CreateInstance(
                hostType,
                Instance,
                null,
                new object[]
                {
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Ruffle"),
                    new byte[] { 1, 2, 3 },
                    "<html>__BASE_URL__</html>",
                    serverMap
                },
                null);
            typeof(RuffleFlashBridge).GetMethod("AttachLocalHost", Instance).Invoke(bridge, new[] { localHost });
            typeof(RuffleFlashBridge).GetField("navigationReady", Instance).SetValue(bridge, true);
            int port = (int)hostType.GetProperty("Port").GetValue(localHost, null);
            string token = (string)hostType.GetProperty("Token").GetValue(localHost, null);
            string origin = "http://127.0.0.1:" + port;
            string bridgePath = "/" + token + "/bridge";

            // e. Not connected is the expected not-ready state.
            ExpectNotReady(bridge, errors, "before the page connects");

            // f. Route security.
            ExpectHandshakeStatus(port, "/wrongtoken0123456789/bridge", origin, 404, "wrong token");
            ExpectHandshakeStatus(port, bridgePath, "http://127.0.0.1:1", 404, "wrong Origin");
            ExpectHandshakeStatus(port, bridgePath, "http://localhost:" + port, 404, "other loopback Origin");
            ExpectHandshakeStatus(port, bridgePath, null, 404, "missing Origin");
            ExpectHandshakeStatus(port, bridgePath + "?x=1", origin, 404, "query string");
            ExpectHandshakeStatus(port, bridgePath + "/extra", origin, 404, "extra path");

            using (FakePage page = FakePage.Connect(port, bridgePath, origin))
            {
                if (page.Status != 101)
                    throw new InvalidOperationException("The bridge route rejected the page: " + page.Status);
                PumpUntil(delegate { return GetField<bool>(bridge, "bridgeConnected"); }, TestTimeoutMilliseconds, "Fake page connection");
                ExpectHandshakeStatus(port, bridgePath, origin, 409, "second connection");

                // a (correlation): two worker calls answered in reverse order.
                string first = null;
                string second = null;
                Thread one = new Thread(delegate() { first = bridge.Call<string>("echo", "one"); });
                Thread two = new Thread(delegate() { second = bridge.Call<string>("echo", "two"); });
                one.IsBackground = true;
                two.IsBackground = true;
                one.Start();
                JObject callOne = page.ReadCall();
                two.Start();
                JObject callTwo = page.ReadCall();
                page.Reply(callTwo, "fake:" + (string)callTwo["args"][0]);
                page.Reply(callOne, "fake:" + (string)callOne["args"][0]);
                PumpUntil(delegate { return !one.IsAlive && !two.IsAlive; }, TestTimeoutMilliseconds, "Correlated fake-page calls");
                if (first != "fake:one" || second != "fake:two")
                    throw new InvalidOperationException("Out-of-order replies were not correlated by id.");
                if ((string)callOne["type"] != "call" || (string)callOne["name"] != "echo")
                    throw new InvalidOperationException("The host call message shape changed.");

                // e. Closing the socket fails a pending UI-thread call at once.
                Thread closer = new Thread(delegate()
                {
                    page.ReadCall();
                    page.Close();
                });
                closer.IsBackground = true;
                closer.Start();
                Stopwatch elapsed = Stopwatch.StartNew();
                string value = bridge.Call<string>("echo", "pending");
                elapsed.Stop();
                if (value != null || elapsed.ElapsedMilliseconds > 2000)
                    throw new InvalidOperationException("Socket close did not fail the pending call immediately.");
                if (!errors.Drain().Any(exception => exception.Message.IndexOf("closed", StringComparison.OrdinalIgnoreCase) >= 0))
                    throw new InvalidOperationException("Socket close did not report the closed bridge.");
                PumpUntil(delegate { return !GetField<bool>(bridge, "bridgeConnected"); }, TestTimeoutMilliseconds, "Bridge close");
                ExpectNotReady(bridge, errors, "after the page socket closes");
                Console.WriteLine(
                    "PASS: replies are correlated by id and a closed page socket failed the pending call in "
                    + elapsed.ElapsedMilliseconds + " ms.");
            }

            // f. Protocol violations close the connection.
            ExpectViolationCloses(bridge, port, bridgePath, origin, "oversized frame", delegate(FakePage page)
            {
                page.SendFrameHeader(1, 5L * 1024 * 1024);
            });
            ExpectViolationCloses(bridge, port, bridgePath, origin, "binary frame", delegate(FakePage page)
            {
                page.SendFrame(2, new byte[] { 1, 2, 3 }, true);
            });
            ExpectViolationCloses(bridge, port, bridgePath, origin, "invalid UTF-8", delegate(FakePage page)
            {
                page.SendFrame(1, new byte[] { 0xC3, 0x28 }, true);
            });
            ExpectViolationCloses(bridge, port, bridgePath, origin, "malformed message", delegate(FakePage page)
            {
                page.SendFrame(1, Encoding.UTF8.GetBytes("{\"type\":\"nonsense\"}"), true);
            });
            ExpectViolationCloses(bridge, port, bridgePath, origin, "oversized fragmented message", delegate(FakePage page)
            {
                page.SendFrame(1, new byte[3 * 1024 * 1024], false);
                page.SendFrame(0, new byte[2 * 1024 * 1024], true);
            });
            errors.Clear();
            Console.WriteLine("PASS: the bridge route rejects wrong tokens, origins, paths, second connections, and protocol violations.");

            TestSynchronousRoute(port, token, origin);
        }
        finally
        {
            bridge.FlashError -= errors.Handler;
            bridge.Dispose();
        }
    }

    private static void TestSynchronousRoute(int port, string token, string origin)
    {
        string path = "/" + token + "/bridge-sync/modifyServers";
        string body = new JArray(ServerList).ToString(Newtonsoft.Json.Formatting.None);

        // Sent from the bridge's UI thread without pumping: the answer must
        // not need that thread.
        HttpResult accepted = SendHttp(port, "POST", path, origin, Encoding.UTF8.GetBytes(body));
        if (accepted.Status != 200)
            throw new InvalidOperationException("The synchronous route rejected a valid call: " + accepted.Status);
        JObject response = JObject.Parse(accepted.Body);
        string value = (string)response["value"];
        if (response["ok"] == null || (bool)response["ok"] != true
            || value == null
            || value.IndexOf("\"sIP\":\"127.0.0.1\"", StringComparison.Ordinal) < 0)
        {
            throw new InvalidOperationException("The synchronous route did not return the rewrite.");
        }

        ExpectHttpStatus(SendHttp(port, "POST", path, "http://127.0.0.1:1", Encoding.UTF8.GetBytes(body)), 404, "wrong Origin");
        ExpectHttpStatus(SendHttp(port, "POST", path, null, Encoding.UTF8.GetBytes(body)), 404, "missing Origin");
        ExpectHttpStatus(SendHttp(port, "POST", "/wrongtoken0123456789/bridge-sync/modifyServers", origin, Encoding.UTF8.GetBytes(body)), 404, "wrong token");
        ExpectHttpStatus(SendHttp(port, "GET", path, origin, new byte[0]), 404, "GET");
        ExpectHttpStatus(SendHttp(port, "POST", "/" + token + "/bridge-sync/progress", origin, Encoding.UTF8.GetBytes("[1]")), 404, "non-returning call");
        ExpectHttpStatus(SendHttp(port, "POST", "/" + token + "/bridge-sync/..%2Fx", origin, Encoding.UTF8.GetBytes("[]")), 404, "unsafe name");
        ExpectHttpStatus(SendHttp(port, "POST", path, origin, new byte[4 * 1024 * 1024 + 1]), 413, "oversized body");

        Console.WriteLine("PASS: the synchronous host-call route answers off the UI thread and enforces token, Origin, name, and size.");
    }

    private static void ExpectViolationCloses(
        RuffleFlashBridge bridge,
        int port,
        string path,
        string origin,
        string scenario,
        Action<FakePage> violate)
    {
        PumpUntil(delegate { return !GetField<bool>(bridge, "bridgeConnected"); }, TestTimeoutMilliseconds, "Previous bridge release");
        using (FakePage page = FakePage.Connect(port, path, origin))
        {
            if (page.Status != 101)
                throw new InvalidOperationException("The bridge route rejected the page before " + scenario + ": " + page.Status);
            PumpUntil(delegate { return GetField<bool>(bridge, "bridgeConnected"); }, TestTimeoutMilliseconds, "Bridge connection before " + scenario);
            violate(page);
            if (!page.WaitForClose(TestTimeoutMilliseconds))
                throw new InvalidOperationException("The bridge stayed open after a " + scenario + ".");
        }
        PumpUntil(delegate { return !GetField<bool>(bridge, "bridgeConnected"); }, TestTimeoutMilliseconds, "Bridge close after " + scenario);
    }

    private static void ExpectNotReady(RuffleFlashBridge bridge, ErrorLog errors, string scenario)
    {
        errors.Clear();
        string value = bridge.Call<string>("echo", "x");
        // A close report from the host's reader thread may land here too.
        List<Exception> drained = errors.Drain();
        if (value != null || !drained.Any(error => error.GetType().Name == "RuffleNotReadyException"))
            throw new InvalidOperationException("A call " + scenario + " did not throw RuffleNotReadyException.");
    }

    private static void ExpectHandshakeStatus(int port, string path, string origin, int expected, string scenario)
    {
        using (FakePage page = FakePage.Connect(port, path, origin))
        {
            if (page.Status != expected)
            {
                throw new InvalidOperationException(
                    "The bridge route answered " + page.Status + " instead of " + expected + " for " + scenario + ".");
            }
        }
    }

    private static void ExpectHttpStatus(HttpResult result, int expected, string scenario)
    {
        if (result.Status != expected)
        {
            throw new InvalidOperationException(
                "The synchronous route answered " + result.Status + " instead of " + expected + " for " + scenario + ".");
        }
    }

    private static void ExpectEqual(string expected, string actual, string scenario)
    {
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected result for " + scenario + ": " + (actual ?? "<null>"));
    }

    private static T GetField<T>(object target, string name)
    {
        return (T)target.GetType().GetField(name, Instance).GetValue(target);
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMilliseconds, string scenario)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.ElapsedMilliseconds >= timeoutMilliseconds)
                throw new TimeoutException(scenario + " did not finish.");
            Application.DoEvents();
            Thread.Sleep(1);
        }
    }

    private static object PumpUntilComplete(Task task, string scenario)
    {
        PumpUntil(delegate { return task.IsCompleted; }, TestTimeoutMilliseconds * 6, scenario);
        task.GetAwaiter().GetResult();
        PropertyInfo result = task.GetType().GetProperty("Result");
        return result == null ? null : result.GetValue(task, null);
    }

    // A valid, empty SWF 10 movie so Ruffle loads without network access.
    private static byte[] BuildMinimalSwf()
    {
        List<byte> body = new List<byte>();
        BitWriter rect = new BitWriter();
        rect.Write(16, 5);
        rect.Write(0, 16);
        rect.Write(320 * 20, 16);
        rect.Write(0, 16);
        rect.Write(240 * 20, 16);
        body.AddRange(rect.ToArray());
        body.AddRange(new byte[] { 0x00, 0x18, 0x01, 0x00 });
        body.AddRange(new byte[] { 0x40, 0x00, 0x00, 0x00 });
        int length = 8 + body.Count;
        List<byte> swf = new List<byte> { (byte)'F', (byte)'W', (byte)'S', 10 };
        swf.AddRange(BitConverter.GetBytes(length));
        swf.AddRange(body);
        return swf.ToArray();
    }

    private static HttpResult SendHttp(int port, string method, string path, string origin, byte[] body)
    {
        using (TcpClient client = new TcpClient())
        {
            client.Connect(IPAddress.Loopback, port);
            NetworkStream stream = client.GetStream();
            stream.ReadTimeout = TestTimeoutMilliseconds;
            string header = method + " " + path + " HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n"
                + (origin == null ? string.Empty : "Origin: " + origin + "\r\n")
                + "Content-Type: application/json\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (body.Length > 0)
                stream.Write(body, 0, body.Length);

            using (MemoryStream response = new MemoryStream())
            {
                byte[] buffer = new byte[8192];
                int read;
                try
                {
                    while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        response.Write(buffer, 0, read);
                }
                catch (IOException)
                {
                    if (response.Length == 0)
                        throw;
                }
                string text = Encoding.UTF8.GetString(response.ToArray());
                int separator = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                string[] statusLine = text.Substring(0, text.IndexOf("\r\n", StringComparison.Ordinal)).Split(' ');
                return new HttpResult(int.Parse(statusLine[1]), separator < 0 ? string.Empty : text.Substring(separator + 4));
            }
        }
    }

    private sealed class HttpResult
    {
        public HttpResult(int status, string body)
        {
            Status = status;
            Body = body;
        }

        public int Status { get; private set; }

        public string Body { get; private set; }
    }

    private sealed class ErrorLog
    {
        private readonly object sync = new object();
        private readonly List<Exception> errors = new List<Exception>();

        public ErrorLog()
        {
            Handler = delegate(AxShockwaveFlash flash, Exception exception, string function, object[] args)
            {
                // Page load status is not part of these probes.
                if (function == "loadError" || function == "bridgeDropped")
                    return;
                lock (sync)
                    errors.Add(exception);
            };
        }

        public FlashBridgeErrorHandler Handler { get; private set; }

        public void Clear()
        {
            lock (sync)
                errors.Clear();
        }

        public List<Exception> Drain()
        {
            lock (sync)
            {
                List<Exception> copy = new List<Exception>(errors);
                errors.Clear();
                return copy;
            }
        }

        public Exception Single()
        {
            List<Exception> drained = Drain();
            return drained.Count == 1 ? drained[0] : null;
        }

        public void ThrowIfAny(string scenario)
        {
            List<Exception> drained = Drain();
            if (drained.Count == 0)
                return;
            throw new InvalidOperationException(
                drained.Count + " errors during " + scenario + "; first: " + drained[0]);
        }
    }

    private sealed class BitWriter
    {
        private readonly List<byte> bytes = new List<byte>();
        private int bitCount;

        public void Write(int value, int bits)
        {
            for (int bit = bits - 1; bit >= 0; bit--)
            {
                if (bitCount % 8 == 0)
                    bytes.Add(0);
                if (((value >> bit) & 1) != 0)
                    bytes[bytes.Count - 1] |= (byte)(0x80 >> (bitCount % 8));
                bitCount++;
            }
        }

        public byte[] ToArray()
        {
            return bytes.ToArray();
        }
    }

    // A minimal masked-frame WebSocket client standing in for the page.
    private sealed class FakePage : IDisposable
    {
        private readonly TcpClient client;
        private readonly NetworkStream stream;
        private readonly object writeSync = new object();

        private FakePage(TcpClient client, NetworkStream stream, int status)
        {
            this.client = client;
            this.stream = stream;
            Status = status;
        }

        public int Status { get; private set; }

        public static FakePage Connect(int port, string path, string origin)
        {
            TcpClient client = new TcpClient();
            client.Connect(IPAddress.Loopback, port);
            NetworkStream stream = client.GetStream();
            stream.ReadTimeout = TestTimeoutMilliseconds;
            byte[] keyBytes = new byte[16];
            using (RandomNumberGenerator random = RandomNumberGenerator.Create())
                random.GetBytes(keyBytes);
            string request = "GET " + path + " HTTP/1.1\r\nHost: 127.0.0.1:" + port + "\r\n"
                + "Upgrade: websocket\r\nConnection: Upgrade\r\n"
                + "Sec-WebSocket-Key: " + Convert.ToBase64String(keyBytes) + "\r\n"
                + "Sec-WebSocket-Version: 13\r\n"
                + (origin == null ? string.Empty : "Origin: " + origin + "\r\n")
                + "\r\n";
            byte[] requestBytes = Encoding.ASCII.GetBytes(request);
            stream.Write(requestBytes, 0, requestBytes.Length);

            List<byte> header = new List<byte>();
            while (header.Count < 4
                || header[header.Count - 4] != 13
                || header[header.Count - 3] != 10
                || header[header.Count - 2] != 13
                || header[header.Count - 1] != 10)
            {
                int value = stream.ReadByte();
                if (value < 0)
                    throw new IOException("The bridge route closed before answering.");
                header.Add((byte)value);
            }
            string statusLine = Encoding.ASCII.GetString(header.ToArray()).Split(new[] { "\r\n" }, StringSplitOptions.None)[0];
            return new FakePage(client, stream, int.Parse(statusLine.Split(' ')[1]));
        }

        public JObject ReadCall()
        {
            while (true)
            {
                int opcode;
                byte[] payload = ReadFrame(out opcode);
                if (payload == null)
                    throw new IOException("The bridge closed while the fake page waited for a call.");
                if (opcode == 1)
                    return JObject.Parse(Encoding.UTF8.GetString(payload));
            }
        }

        public void Reply(JObject call, string value)
        {
            JObject reply = new JObject();
            reply["id"] = call["id"];
            reply["type"] = "result";
            reply["ok"] = true;
            reply["value"] = value;
            SendFrame(1, Encoding.UTF8.GetBytes(reply.ToString(Newtonsoft.Json.Formatting.None)), true);
        }

        public void SendFrame(int opcode, byte[] payload, bool final)
        {
            lock (writeSync)
            {
                WriteHeader(opcode, payload.LongLength, final);
                byte[] masked = (byte[])payload.Clone();
                for (int index = 0; index < masked.Length; index++)
                    masked[index] ^= Mask[index % 4];
                stream.Write(masked, 0, masked.Length);
            }
        }

        public void SendFrameHeader(int opcode, long length)
        {
            lock (writeSync)
                WriteHeader(opcode, length, true);
        }

        private static readonly byte[] Mask = { 0x12, 0x34, 0x56, 0x78 };

        private void WriteHeader(int opcode, long length, bool final)
        {
            List<byte> header = new List<byte> { (byte)((final ? 0x80 : 0) | opcode) };
            if (length < 126)
            {
                header.Add((byte)(0x80 | length));
            }
            else if (length <= ushort.MaxValue)
            {
                header.Add(0x80 | 126);
                header.Add((byte)(length >> 8));
                header.Add((byte)length);
            }
            else
            {
                header.Add(0x80 | 127);
                for (int shift = 56; shift >= 0; shift -= 8)
                    header.Add((byte)(length >> shift));
            }
            header.AddRange(Mask);
            stream.Write(header.ToArray(), 0, header.Count);
        }

        // Returns null at end of stream.
        private byte[] ReadFrame(out int opcode)
        {
            opcode = -1;
            byte[] header = ReadExactly(2);
            if (header == null)
                return null;
            opcode = header[0] & 0x0F;
            long length = header[1] & 0x7F;
            if (length == 126)
            {
                byte[] extended = ReadExactly(2);
                if (extended == null)
                    return null;
                length = (extended[0] << 8) | extended[1];
            }
            else if (length == 127)
            {
                byte[] extended = ReadExactly(8);
                if (extended == null)
                    return null;
                length = 0;
                foreach (byte value in extended)
                    length = (length << 8) | value;
            }
            return ReadExactly((int)length);
        }

        private byte[] ReadExactly(int count)
        {
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read;
                try
                {
                    read = stream.Read(buffer, offset, count - offset);
                }
                catch (IOException exception)
                {
                    SocketException socketError = exception.InnerException as SocketException;
                    if (socketError != null && socketError.SocketErrorCode == SocketError.TimedOut)
                        throw new TimeoutException("The fake page read timed out.", exception);
                    return null;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
                if (read == 0)
                    return null;
                offset += read;
            }
            return buffer;
        }

        // True when the host ends the connection (close frame or EOF).
        public bool WaitForClose(int timeoutMilliseconds)
        {
            Stopwatch timer = Stopwatch.StartNew();
            while (timer.ElapsedMilliseconds < timeoutMilliseconds)
            {
                int opcode;
                byte[] payload;
                try
                {
                    payload = ReadFrame(out opcode);
                }
                catch (TimeoutException)
                {
                    return false;
                }
                if (payload == null || opcode == 8)
                    return true;
            }
            return false;
        }

        public void Close()
        {
            client.Close();
        }

        public void Dispose()
        {
            client.Close();
        }
    }
}
