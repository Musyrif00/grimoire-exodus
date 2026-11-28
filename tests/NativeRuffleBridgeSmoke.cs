using AxShockwaveFlashObjects;
using Grimoire.Botting;
using Grimoire.Clients;
using Grimoire.Clients.NativeRuffle;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

// Fake-engine suite for NativeRuffleFlashBridge (docs/native-ruffle-build-plan.md,
// Task 3). Real named pipes everywhere; the real grimcodex engine is never
// started. Compiled with the .NET Framework csc (C# 5) together with
// FakeNativeRuffleEngine.cs: no interpolation, nameof, null-conditional
// operators, or out variables.
internal static class NativeRuffleBridgeSmoke
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private const int TestTimeoutMilliseconds = 10000;

    private const string LoginResponse =
        "{\"login\":{\"iAge\":12,\"unm\":\"NativeSmokeHero\",\"userid\":42},"
        + "\"servers\":[{\"bOnline\":1,\"bUpg\":0,\"iChat\":2,\"iCount\":10,\"iMax\":500,"
        + "\"iPort\":5588,\"sIP\":\"twilly.aq.com\",\"sLang\":\"xx\",\"sName\":\"Twilly\"}]}";

    private static readonly Assembly ClientAssembly = typeof(NativeRuffleFlashBridge).Assembly;
    private static readonly Type OptionsType = ClientAssembly.GetType("Grimoire.Clients.NativeRuffle.NativeRuffleBridgeOptions", true);
    private static readonly Type LauncherInterface = ClientAssembly.GetType("Grimoire.Clients.NativeRuffle.INativeRuffleEngineLauncher", true);
    private static readonly Type ProcessInterface = ClientAssembly.GetType("Grimoire.Clients.NativeRuffle.INativeRuffleEngineProcess", true);
    private static readonly Type RealLauncherType = ClientAssembly.GetType("Grimoire.Clients.NativeRuffle.NativeRuffleEngineLauncher", true);
    private static readonly Type ProtocolType = ClientAssembly.GetType("Grimoire.Clients.NativeRuffle.NativeRuffleProtocol", true);
    private static readonly Type EnvironmentType = ClientAssembly.GetType("Grimoire.Clients.NativeRuffle.NativeRuffleEngineEnvironment", true);
    private static readonly byte[] MovieBytes = { (byte)'F', (byte)'W', (byte)'S', 10, 1, 2, 3, 4, 5, 6, 7, 8 };

    private static Form host;
    private static string dataRoot;
    private static int nextSlot;
    private static readonly List<int> startedProcessIds = new List<int>();

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Application.EnableVisualStyles();
            host = new Form
            {
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.Manual,
                Left = -32000,
                Top = -32000,
                Width = 480,
                Height = 320
            };
            host.Show();
            dataRoot = Path.Combine(Path.GetTempPath(), "Grimoire Native Ruffle Smoke " + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dataRoot);

            if (args.Length == 1 && args[0] == "--mods-refusal")
            {
                TestModsRefusal();
                return 0;
            }
            if (args.Length != 2 || args[0] != "--fake-engine" || !File.Exists(args[1]))
                throw new ArgumentException("Usage: --fake-engine <path> | --mods-refusal");
            string fakeEngine = Path.GetFullPath(args[1]);

            string[] applicationFilesBefore = SnapshotApplicationDirectory();
            TestRoundTrip();
            TestReadinessGate();
            TestNoPump();
            TestOrdering();
            TestTimeouts();
            TestModifyServers();
            TestCrash(fakeEngine);
            TestLifecycle(fakeEngine);
            TestSecurity();
            TestHandshake(fakeEngine);
            TestHandleRecreation();
            ExpectSameApplicationDirectory(applicationFilesBefore);
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
        finally
        {
            if (host != null)
                host.Dispose();
            try
            {
                typeof(NativeRuffleFlashBridge).GetMethod("WaitForPendingShutdowns", Static).Invoke(null, new object[] { 5000 });
            }
            catch (Exception)
            {
            }
            foreach (int processId in startedProcessIds)
                KillIfRunning(processId);
            TryDeleteDataRoot();
        }
    }

    // 1. call -> result for every value kind, normalization, no_reply, ids.
    private static void TestRoundTrip()
    {
        InProcessEngine engine = new InProcessEngine();
        using (TestClient client = TestClient.Start(engine, null))
        {
            client.WaitForCallbacks();
            NativeRuffleFlashBridge bridge = client.Bridge;
            ExpectEqual("abc", bridge.Call<string>("value", "abc"), "string result");
            ExpectEqual(42, bridge.Call<int>("value", 42), "integer result");
            ExpectEqual(1493773624L, bridge.Call<long>("value", 1493773624L), "large integer result");
            ExpectEqual(1.5, bridge.Call<double>("value", 1.5), "float result");
            ExpectEqual(true, bridge.Call<bool>("value", true), "Boolean result");
            ExpectEqual<string>(null, bridge.Call<string>("value", new object[] { null }), "null result");
            int[] array = bridge.Call<int[]>("value", new object[] { new[] { 1, 2, 3 } });
            if (array == null || array.Length != 3 || array[2] != 3)
                throw new InvalidOperationException("An array result did not round-trip.");
            Dictionary<string, int> map = bridge.Call<Dictionary<string, int>>(
                "value",
                new object[] { new Dictionary<string, int> { { "a", 1 }, { "b", 2 } } });
            if (map == null || map["b"] != 2)
                throw new InvalidOperationException("An object result did not round-trip.");
            ExpectEqual("{\"a\":1493773624}", bridge.Call<string>("value", "{\"a\":1493773624.0}"), "integral float normalization");
            ExpectEqual("1493773624", bridge.GetGameObject("1493773624.0"), "bare integral getGameObject value");
            client.Errors.ThrowIfAny("round-trip calls");

            // no_reply: sent without an id, nothing is awaited.
            MethodInfo withoutReply = typeof(NativeRuffleFlashBridge).GetMethod("CallWithoutReply", Instance);
            Stopwatch noReplyTimer = Stopwatch.StartNew();
            bool sent = (bool)withoutReply.Invoke(bridge, new object[] { "noReplyProbe", new object[] { "x" } });
            noReplyTimer.Stop();
            PumpUntil(delegate { return engine.Responder.NoReplyCalls().Count == 1; }, TestTimeoutMilliseconds, "no_reply delivery");
            JObject noReply = engine.Responder.NoReplyCalls()[0];
            if (!sent || noReply["id"] != null || (string)noReply["name"] != "noReplyProbe" || noReplyTimer.ElapsedMilliseconds > 200)
                throw new InvalidOperationException("A no_reply call was not sent as a fire-and-forget call.");
            if (PendingCallCount(bridge) != 0)
                throw new InvalidOperationException("A no_reply call left a pending call behind.");

            // Unique ids under concurrent worker and UI callers.
            const int Workers = 4;
            const int CallsPerWorker = 25;
            int mismatches = 0;
            Thread[] threads = new Thread[Workers];
            for (int worker = 0; worker < Workers; worker++)
            {
                int workerId = worker;
                threads[worker] = new Thread(delegate()
                {
                    for (int call = 0; call < CallsPerWorker; call++)
                    {
                        string argument = "w" + workerId + "-" + call;
                        if (bridge.Call<string>("echo", argument) != argument)
                            Interlocked.Increment(ref mismatches);
                    }
                });
                threads[worker].IsBackground = true;
                threads[worker].Start();
            }
            int uiCalls = 0;
            Stopwatch timer = Stopwatch.StartNew();
            while (threads.Any(thread => thread.IsAlive) && timer.ElapsedMilliseconds < TestTimeoutMilliseconds * 3)
            {
                string argument = "ui-" + uiCalls;
                if (bridge.Call<string>("echo", argument) != argument)
                    Interlocked.Increment(ref mismatches);
                uiCalls++;
            }
            if (threads.Any(thread => thread.IsAlive) || mismatches != 0)
                throw new InvalidOperationException("Concurrent calls returned wrong values (" + mismatches + " mismatches).");
            client.Errors.ThrowIfAny("concurrent calls");
            List<long> ids = engine.Responder.CallIds();
            if (ids.Count == 0 || ids[0] != 1 || ids.Min() != 1 || ids.Distinct().Count() != ids.Count)
                throw new InvalidOperationException("Host call ids did not start at 1 or were not unique.");

            Console.WriteLine(
                "PASS: case 1 round trip: strings, numbers, Booleans, null, arrays, and objects; \"{\\\"a\\\":1493773624.0}\" normalized; "
                + "no_reply sent without an answer; " + ids.Count + " ids unique from 1 across "
                + Workers + " workers and " + uiCalls + " UI calls.");
        }
    }

    // 2. ready alone never enables calls; the IsLoggedIn probe does.
    private static void TestReadinessGate()
    {
        InProcessEngine engine = new InProcessEngine();
        engine.NullProbes = 3;
        using (TestClient client = TestClient.Start(engine, null))
        {
            PumpUntil(delegate { return GetField<bool>(client.Bridge, "engineReady"); }, TestTimeoutMilliseconds, "ready");
            Stopwatch sinceReady = Stopwatch.StartNew();
            if (client.Bridge.Call<string>("echo", "early") != null || !client.Errors.DrainNotReady())
                throw new InvalidOperationException("A call after ready but before the probe did not throw RuffleNotReadyException.");
            if (GetField<bool>(client.Bridge, "callbacksReady"))
                throw new InvalidOperationException("ready alone enabled calls.");

            PumpUntil(delegate { return engine.Responder != null && engine.Responder.Probes >= 2; }, TestTimeoutMilliseconds, "second probe");
            if (client.Bridge.Call<string>("echo", "still-early") != null || !client.Errors.DrainNotReady())
                throw new InvalidOperationException("A null probe answer enabled calls.");

            client.WaitForCallbacks();
            sinceReady.Stop();
            if (engine.Responder.Probes < 4)
                throw new InvalidOperationException("The readiness gate opened before the first non-null probe answer.");
            ExpectEqual("late", client.Bridge.Call<string>("echo", "late"), "call after readiness");
            client.Errors.ThrowIfAny("readiness gate");
            Console.WriteLine(
                "PASS: case 2 readiness: calls threw RuffleNotReadyException after ready and through 3 null IsLoggedIn probes; "
                + "the first \"false\" opened the gate after " + sinceReady.ElapsedMilliseconds + " ms.");
        }
    }

    // 3. A UI-thread call never pumps messages.
    private static void TestNoPump()
    {
        InProcessEngine engine = new InProcessEngine();
        using (TestClient client = TestClient.Start(engine, null))
        {
            client.WaitForCallbacks();
            bool postedRan = false;
            int ticks = 0;
            System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1 };
            timer.Tick += delegate { ticks++; };
            try
            {
                timer.Start();
                host.BeginInvoke(new Action(delegate { postedRan = true; }));
                Stopwatch elapsed = Stopwatch.StartNew();
                string value = client.Bridge.Call<string>("busy", 300);
                elapsed.Stop();
                bool postedDuringCall = postedRan;
                int ticksDuringCall = ticks;
                client.Errors.ThrowIfAny("blocking UI-thread call");
                ExpectEqual("busy:300", value, "blocking UI-thread call");
                if (elapsed.ElapsedMilliseconds < 250)
                    throw new InvalidOperationException("The fake engine did not keep the UI-thread call busy.");
                if (postedDuringCall || ticksDuringCall != 0)
                    throw new InvalidOperationException("A UI-thread native call pumped messages.");
                PumpUntil(delegate { return postedRan && ticks > 0; }, TestTimeoutMilliseconds, "posted work after the call");
            }
            finally
            {
                timer.Stop();
                timer.Dispose();
            }
            Console.WriteLine("PASS: case 3 no pump: a 300 ms UI-thread call ran no queued BeginInvoke or timer tick until it returned.");
        }
    }

    // 4. 1,000 ext_calls before a result: the call returns first, then all
    // callbacks drain in order on the UI thread in slices.
    private static void TestOrdering()
    {
        const int Count = 1000;
        InProcessEngine engine = new InProcessEngine();
        using (TestClient client = TestClient.Start(engine, null))
        {
            client.WaitForCallbacks();
            int uiThread = Thread.CurrentThread.ManagedThreadId;
            int received = 0;
            int outOfOrder = 0;
            int offThread = 0;
            int heartbeatAt = -1;
            Stopwatch heartbeatTimer = new Stopwatch();
            long heartbeatDelay = -1;
            FlashBridgeCallHandler onCall = delegate(AxShockwaveFlash flash, string function, object[] arguments)
            {
                if (function != "packetFromServer")
                    return;
                if (Thread.CurrentThread.ManagedThreadId != uiThread)
                    offThread++;
                if (Convert.ToString(arguments[0]) != "e" + received)
                    outOfOrder++;
                if (received == 0)
                {
                    heartbeatTimer.Start();
                    host.BeginInvoke(new Action(delegate
                    {
                        heartbeatDelay = heartbeatTimer.ElapsedMilliseconds;
                        heartbeatAt = received;
                    }));
                }
                // A small, timer-resolution-independent handler cost.
                Stopwatch cost = Stopwatch.StartNew();
                while (cost.ElapsedTicks < Stopwatch.Frequency / 10000)
                {
                }
                received++;
            };
            client.Bridge.FlashCall += onCall;
            try
            {
                string value = client.Bridge.Call<string>("emit", Count);
                int deliveredDuringCall = received;
                ExpectEqual("emitted", value, "emitting call");
                if (deliveredDuringCall != 0)
                    throw new InvalidOperationException("A callback ran inside a blocked UI-thread call.");
                PumpUntil(delegate { return received >= Count; }, TestTimeoutMilliseconds * 3, "ordered callback drain");
                if (outOfOrder != 0 || offThread != 0)
                    throw new InvalidOperationException("Callbacks arrived out of order or off the UI thread.");
                if (heartbeatAt < 0 || heartbeatAt >= Count || heartbeatDelay > 100)
                    throw new InvalidOperationException("The callback drain did not yield to the UI thread (heartbeat at " + heartbeatAt + ").");
                client.Errors.ThrowIfAny("ordered callbacks");
            }
            finally
            {
                client.Bridge.FlashCall -= onCall;
            }
            Console.WriteLine(
                "PASS: case 4 ordering: " + Count + " packetFromServer ext_calls drained after the call returned, in order, on the UI thread; "
                + "a heartbeat ran after " + heartbeatAt + " callbacks (" + heartbeatDelay + " ms).");
        }
    }

    // 5. UI 5 s timeout with fail-fast until any result; worker 15 s.
    private static void TestTimeouts()
    {
        InProcessEngine engine = new InProcessEngine();
        using (TestClient client = TestClient.Start(engine, null))
        {
            client.WaitForCallbacks();
            NativeRuffleFlashBridge bridge = client.Bridge;
            long workerElapsed = -1;
            string workerValue = "unset";
            Thread worker = new Thread(delegate()
            {
                Stopwatch watch = Stopwatch.StartNew();
                workerValue = bridge.Call<string>("hold", "worker");
                workerElapsed = watch.ElapsedMilliseconds;
            });
            worker.IsBackground = true;
            worker.Start();
            PumpUntil(delegate { return engine.Responder.Holds >= 1; }, TestTimeoutMilliseconds, "worker hold");

            Stopwatch elapsed = Stopwatch.StartNew();
            string value = bridge.Call<string>("hold", "ui");
            elapsed.Stop();
            if (value != null || !client.Errors.Drain("hold").Any(error => error is TimeoutException))
                throw new InvalidOperationException("An ignored UI-thread call did not time out.");
            if (elapsed.ElapsedMilliseconds < 4800 || elapsed.ElapsedMilliseconds > 5800)
                throw new InvalidOperationException("The UI-thread timeout was " + elapsed.ElapsedMilliseconds + " ms instead of 5 s.");

            Stopwatch fast = Stopwatch.StartNew();
            value = bridge.Call<string>("echo", "fast");
            fast.Stop();
            List<Exception> rejected = client.Errors.Drain("echo");
            if (value != null
                || rejected.Count != 1
                || rejected[0].GetType().Name != "RuffleNotReadyException"
                || fast.ElapsedMilliseconds > 100)
            {
                throw new InvalidOperationException("A UI-thread call after a timeout did not fail fast.");
            }

            // Any result clears fail-fast.
            string answered = null;
            Thread unblock = new Thread(delegate() { answered = bridge.Call<string>("echo", "worker-answer"); });
            unblock.IsBackground = true;
            unblock.Start();
            PumpUntil(delegate { return !unblock.IsAlive; }, TestTimeoutMilliseconds, "worker call during fail-fast");
            ExpectEqual("worker-answer", answered, "worker call during UI fail-fast");
            ExpectEqual("recovered", bridge.Call<string>("echo", "recovered"), "UI call after a result");

            PumpUntil(delegate { return !worker.IsAlive; }, TestTimeoutMilliseconds * 2, "worker timeout");
            if (workerValue != null || workerElapsed < 14500 || workerElapsed > 16500)
                throw new InvalidOperationException("The worker timeout was " + workerElapsed + " ms instead of 15 s.");
            if (!client.Errors.Drain("hold").Any(error => error is TimeoutException))
                throw new InvalidOperationException("The worker timeout was not reported.");
            client.Errors.ThrowIfAny("timeouts");
            Console.WriteLine(
                "PASS: case 5 timeouts: UI call failed at " + elapsed.ElapsedMilliseconds + " ms, the next UI call failed fast in "
                + fast.ElapsedMilliseconds + " ms until a result arrived, and a worker call failed at " + workerElapsed + " ms.");
        }
    }

    // 6. modifyServers with a return value while the UI thread is blocked.
    private static void TestModifyServers()
    {
        InProcessEngine engine = new InProcessEngine();
        engine.ConfigureResponder = delegate(FakeEngineResponder responder)
        {
            responder.CustomCall = delegate(JObject call)
            {
                if ((string)call["name"] != "modify")
                    return false;
                // Hold the UI call's result; ask the host for the rewrite.
                const long ExtId = 7;
                Stopwatch watch = Stopwatch.StartNew();
                responder.Connection.SendExtCall(ExtId, "modifyServers", new JArray(LoginResponse), true);
                JObject result = responder.WaitFor("ext_result");
                watch.Stop();
                JObject report = new JObject();
                report["elapsed"] = watch.ElapsedMilliseconds;
                report["id"] = result == null ? JValue.CreateNull() : result["id"];
                report["value"] = result == null ? JValue.CreateNull() : result["value"];
                responder.Reply(call, report.ToString(Newtonsoft.Json.Formatting.None));
                return true;
            };
        };
        using (TestClient client = TestClient.Start(engine, null))
        {
            client.WaitForCallbacks();
            string reportText = client.Bridge.Call<string>("modify");
            string usernameAtReturn = client.Session.GameState.Username;
            client.Errors.ThrowIfAny("modifyServers call");
            JObject report = JObject.Parse(reportText);
            string rewritten = (string)report["value"];
            if ((long)report["elapsed"] > 500)
                throw new InvalidOperationException("ext_result took " + report["elapsed"] + " ms.");
            if ((long)report["id"] != 7)
                throw new InvalidOperationException("ext_result did not echo the ext_call id.");
            if (rewritten == null
                || rewritten.IndexOf("\"iAge\":99", StringComparison.Ordinal) < 0
                || rewritten.IndexOf("\"sIP\":\"twilly.aq.com\"", StringComparison.Ordinal) < 0
                || rewritten.IndexOf("RealAddress", StringComparison.Ordinal) >= 0
                || rewritten.IndexOf("127.0.0.1", StringComparison.Ordinal) >= 0)
            {
                throw new InvalidOperationException("modifyServers did not return the plain iAge rewrite.");
            }
            if (!string.IsNullOrEmpty(usernameAtReturn))
                throw new InvalidOperationException("The login action ran while the UI thread was blocked.");
            PumpUntil(
                delegate { return client.Session.GameState.Username == "NativeSmokeHero" || client.Errors.Count > 0; },
                TestTimeoutMilliseconds,
                "login action");
            client.Errors.ThrowIfAny("login action");
            Console.WriteLine(
                "PASS: case 6 modifyServers: ext_result id 7 echoed in " + report["elapsed"]
                + " ms with \"iAge\":99, no sIP rewrite or RealAddress; the login action ran only after the UI call returned.");
        }
    }

    // 7. Crash with a worker and a UI call pending: both fail within 1 s,
    // the session faults once pumped, the bot stops once, no relaunch.
    private static void TestCrash(string fakeEngine)
    {
        InProcessEngine engine = new InProcessEngine();
        engine.ConfigureResponder = delegate(FakeEngineResponder responder) { responder.DropAfterHolds = 2; };
        using (TestClient client = TestClient.Start(engine, null))
        {
            client.WaitForCallbacks();
            client.Bot.IsRunning = true;
            long[] timings = RunPendingPair(client, engine);
            ExpectFaultedAfterPumping(client, "in-process crash");
            Thread.Sleep(1000);
            Application.DoEvents();
            if (engine.StartCount != 1 || client.Bot.StopCount != 1 || engine.TerminateCount < 1)
            {
                throw new InvalidOperationException(
                    "In-process crash: starts " + engine.StartCount + ", bot stops " + client.Bot.StopCount + ", job closes " + engine.TerminateCount + ".");
            }
            Console.WriteLine(
                "PASS: case 7 crash (in-process, pipes dropped): UI call failed in " + timings[0] + " ms, worker call "
                + timings[1] + " ms after; session Faulted after pumping; bot stopped once; no relaunch.");
        }

        Environment.SetEnvironmentVariable(FakeNativeRuffleEngineProgram.ScenarioVariable, "crash");
        try
        {
            using (TestClient client = TestClient.StartOutOfProcess(fakeEngine, null))
            {
                client.WaitForCallbacks();
                client.Bot.IsRunning = true;
                int processId = client.EngineProcessId;
                Thread worker = null;
                long workerDone = -1;
                Stopwatch watch = new Stopwatch();
                worker = new Thread(delegate()
                {
                    client.Bridge.Call<string>("hold", "worker");
                    workerDone = watch.ElapsedMilliseconds;
                });
                worker.IsBackground = true;
                worker.Start();
                Thread.Sleep(200);
                watch.Start();
                string value = client.Bridge.Call<string>("hold", "ui");
                long uiDone = watch.ElapsedMilliseconds;
                if (value != null || uiDone > 1000)
                    throw new InvalidOperationException("Out-of-process crash: the UI call took " + uiDone + " ms.");
                if (!worker.Join(1000) || workerDone > 1000)
                    throw new InvalidOperationException("Out-of-process crash: the worker call did not fail within 1 s.");
                ExpectFaultedAfterPumping(client, "out-of-process crash");
                PumpUntil(delegate { return !IsProcessRunning(processId); }, TestTimeoutMilliseconds, "crashed engine exit");
                Thread.Sleep(500);
                Application.DoEvents();
                if (client.Bot.StopCount != 1)
                    throw new InvalidOperationException("Out-of-process crash stopped the bot " + client.Bot.StopCount + " times.");
                if (!client.Errors.All().Any(error => error.Message.IndexOf("exit code 3", StringComparison.Ordinal) >= 0))
                    throw new InvalidOperationException("The engine exit was not reported with its exit code.");
                if (client.EngineProcessId != processId)
                    throw new InvalidOperationException("The crashed engine was relaunched.");
                Console.WriteLine(
                    "PASS: case 7 crash (out-of-process, exit code 3): UI call failed in " + uiDone + " ms, worker in "
                    + workerDone + " ms; session Faulted; bot stopped once; diagnostics carry the exit code only; no relaunch.");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(FakeNativeRuffleEngineProgram.ScenarioVariable, null);
        }
    }

    private static long[] RunPendingPair(TestClient client, InProcessEngine engine)
    {
        long workerDone = -1;
        Stopwatch watch = new Stopwatch();
        Thread worker = new Thread(delegate()
        {
            client.Bridge.Call<string>("hold", "worker");
            workerDone = watch.ElapsedMilliseconds;
        });
        worker.IsBackground = true;
        worker.Start();
        PumpUntil(delegate { return engine.Responder.Holds >= 1; }, TestTimeoutMilliseconds, "worker hold before crash");
        watch.Start();
        string value = client.Bridge.Call<string>("hold", "ui");
        long uiDone = watch.ElapsedMilliseconds;
        if (value != null || uiDone > 1000)
            throw new InvalidOperationException("The UI call took " + uiDone + " ms to fail after the crash.");
        if (!worker.Join(1000) || workerDone > 1000)
            throw new InvalidOperationException("The worker call did not fail within 1 s of the crash.");
        if (!client.Errors.Drain("hold").All(error => error.GetType().Name == "RuffleNotReadyException"))
            throw new InvalidOperationException("Pending calls did not fail with RuffleNotReadyException.");
        return new[] { uiDone, workerDone };
    }

    private static void ExpectFaultedAfterPumping(TestClient client, string scenario)
    {
        PumpUntil(
            delegate { return client.Session.State == ClientSessionState.Faulted; },
            TestTimeoutMilliseconds,
            scenario + " session fault");
    }

    // 8. Dispose sends shutdown; the job kills an engine that ignores it;
    // the job blocks child processes; the environment is scrubbed.
    private static void TestLifecycle(string fakeEngine)
    {
        TestArgumentQuoting();
        TestEnvironmentPolicy();

        Environment.SetEnvironmentVariable("RUFFLE_TEST_X", "1");
        Environment.SetEnvironmentVariable("GRIMCODEX_TEST_Y", "1");
        Environment.SetEnvironmentVariable("RUST_LOG", "trace");
        Environment.SetEnvironmentVariable(FakeNativeRuffleEngineProgram.ScenarioVariable, "standard");
        int processId;
        string slotDirectory;
        Process observed = null;
        try
        {
            TestClient client = TestClient.StartOutOfProcess(fakeEngine, null);
            try
            {
                client.WaitForCallbacks();
                processId = client.EngineProcessId;
                // A second handle, only to read the exit code later: 0 is the
                // fake's own exit after shutdown, 1 is the job's kill code.
                observed = OpenForExitCode(processId);
                ExpectEqual(processId, client.Bridge.Call<int>("pid"), "engine process id");

                JObject environment = JObject.Parse(client.Bridge.Call<string>("env"));
                if ((bool)environment["RUFFLE_TEST_X"]
                    || (bool)environment["GRIMCODEX_TEST_Y"]
                    || (bool)environment["anyScrubbed"]
                    || (string)environment["scenario"] != "standard")
                {
                    throw new InvalidOperationException("The engine environment was not scrubbed: " + environment);
                }
                string expectedRustLog = (string)EnvironmentType.GetField("RustLog", Static).GetRawConstantValue();
                ExpectEqual(
                    "warn,ruffle_desktop=info,ruffle_aqw_perf=info,ruffle_core=warn,ruffle_core::avm2=off,ruffle_core::stub=off,avm_trace=off",
                    expectedRustLog,
                    "pinned RUST_LOG");
                ExpectEqual(expectedRustLog, (string)environment["RUST_LOG"], "engine RUST_LOG");

                slotDirectory = (string)GetProperty(GetField<object>(client.Bridge, "slot"), "Directory");
                CheckCommandLine(client, JArray.Parse(client.Bridge.Call<string>("args")), slotDirectory);
                ExpectEqual("Normal", client.Bridge.Call<string>("priority"), "engine priority after ready");
                string spawn = client.Bridge.Call<string>("spawn");
                if (spawn == null || !spawn.StartsWith("blocked:", StringComparison.Ordinal))
                    throw new InvalidOperationException("The engine could start a child process: " + spawn);
                CheckSlotLayout(slotDirectory);
                client.Errors.ThrowIfAny("lifecycle calls");
            }
            finally
            {
                Stopwatch shutdown = Stopwatch.StartNew();
                client.Dispose();
                if (shutdown.ElapsedMilliseconds > 500)
                    throw new InvalidOperationException("Dispose blocked the UI thread for " + shutdown.ElapsedMilliseconds + " ms.");
            }
            Stopwatch exitTimer = Stopwatch.StartNew();
            PumpUntil(delegate { return !IsProcessRunning(processId); }, 2000, "graceful engine exit");
            long gracefulExit = exitTimer.ElapsedMilliseconds;
            observed.WaitForExit(2000);
            ExpectEqual(0, observed.ExitCode, "exit code after shutdown");
            if (!(bool)typeof(NativeRuffleFlashBridge).GetMethod("WaitForPendingShutdowns", Static).Invoke(null, new object[] { 5000 }))
                throw new InvalidOperationException("The engine shutdown task did not finish.");
            ExpectSlotUnlocked(slotDirectory);

            Environment.SetEnvironmentVariable(FakeNativeRuffleEngineProgram.ScenarioVariable, "ignore-shutdown");
            int stubbornId;
            Process stubbornProcess;
            using (TestClient stubborn = TestClient.StartOutOfProcess(fakeEngine, null))
            {
                stubborn.WaitForCallbacks();
                stubbornId = stubborn.EngineProcessId;
                stubbornProcess = OpenForExitCode(stubbornId);
            }
            Stopwatch killTimer = Stopwatch.StartNew();
            Thread.Sleep(1200);
            if (!IsProcessRunning(stubbornId))
                throw new InvalidOperationException("An engine that ignored shutdown was killed before the 2 s grace period.");
            PumpUntil(delegate { return !IsProcessRunning(stubbornId); }, 4000, "job kill of an engine that ignored shutdown");
            long killedAfter = killTimer.ElapsedMilliseconds;
            using (stubbornProcess)
            {
                stubbornProcess.WaitForExit(2000);
                ExpectEqual(1, stubbornProcess.ExitCode, "exit code after the job kill");
            }

            Console.WriteLine(
                "PASS: case 8 lifecycle: Dispose returned at once, shutdown ended the engine in " + gracefulExit + " ms with exit code 0 (checked by PID); "
                + "an engine that ignored shutdown was killed by the job (exit code 1) after " + killedAfter + " ms; a child process was "
                + "blocked by ActiveProcessLimit; RUFFLE_TEST_X/GRIMCODEX_* absent and RUST_LOG exact; priority reset to Normal; "
                + "slot layout and lock release checked.");
        }
        finally
        {
            if (observed != null)
                observed.Dispose();
            Environment.SetEnvironmentVariable("RUFFLE_TEST_X", null);
            Environment.SetEnvironmentVariable("GRIMCODEX_TEST_Y", null);
            Environment.SetEnvironmentVariable("RUST_LOG", null);
            Environment.SetEnvironmentVariable(FakeNativeRuffleEngineProgram.ScenarioVariable, null);
        }
    }

    private static void CheckCommandLine(TestClient client, JArray arguments, string slotDirectory)
    {
        List<string> values = arguments.Select(argument => (string)argument).ToList();
        Dictionary<string, string> expected = new Dictionary<string, string>
        {
            { "--swf", Path.Combine(slotDirectory, "client.swf") },
            { "--base", "https://game.aq.com/game/" },
            { "--spoof-url", "https://game.aq.com/game/" },
            { "--config", Path.Combine(slotDirectory, "config") },
            { "--cache-directory", Path.Combine(slotDirectory, "cache") },
            { "--save-directory", Path.Combine(slotDirectory, "saves") },
            { "--open-url-mode", "deny" },
            { "--filesystem-access-mode", "deny" },
            { "--max-execution-duration", "30" }
        };
        foreach (KeyValuePair<string, string> pair in expected)
            ExpectEqual(pair.Value, FakeEngineConnection.ArgumentAfter(values, pair.Key), "engine argument " + pair.Key);
        string pipe = FakeEngineConnection.ArgumentAfter(values, "--ipc-pipe");
        if (pipe == null
            || !pipe.StartsWith(@"\\.\pipe\grimoire-exodus-nr-", StringComparison.Ordinal)
            || pipe.Length != @"\\.\pipe\grimoire-exodus-nr-".Length + 32
            || pipe.Substring(pipe.Length - 32).Any(character => !Uri.IsHexDigit(character)))
        {
            throw new InvalidOperationException("The engine pipe name is not a random 32-hex name.");
        }
        ulong parent = ulong.Parse(FakeEngineConnection.ArgumentAfter(values, "--parent-hwnd"));
        IntPtr parentWindow = new IntPtr(unchecked((int)(uint)parent));
        if (!IsWindow(parentWindow) || GetParent(parentWindow) != client.Bridge.HostControl.Handle)
            throw new InvalidOperationException("The engine parent window is not a child window of the bridge panel.");
        if (int.Parse(FakeEngineConnection.ArgumentAfter(values, "--width")) < 1
            || int.Parse(FakeEngineConnection.ArgumentAfter(values, "--height")) < 1)
        {
            throw new InvalidOperationException("The engine size arguments are invalid.");
        }
        // Thirteen flag/value pairs and no positional movie.
        bool positional = false;
        for (int index = 0; index < values.Count; index += 2)
            positional |= !values[index].StartsWith("--", StringComparison.Ordinal);
        if (values.Count != 26 || positional)
            throw new InvalidOperationException("The engine received unexpected arguments (" + values.Count + ").");
        if (slotDirectory.IndexOf(' ') < 0)
            throw new InvalidOperationException("The test slot path should contain a space to exercise quoting.");
    }

    private static void CheckSlotLayout(string slotDirectory)
    {
        ExpectEqual(
            Path.Combine(dataRoot, "Slots"),
            Path.GetDirectoryName(slotDirectory),
            "slot parent directory");
        if (!Path.GetFileName(slotDirectory).StartsWith("slot-", StringComparison.Ordinal))
            throw new InvalidOperationException("The slot directory name is not slot-NN.");
        if (!File.ReadAllBytes(Path.Combine(slotDirectory, "client.swf")).SequenceEqual(MovieBytes))
            throw new InvalidOperationException("client.swf does not hold the LoadMovie bytes.");
        string preferences = File.ReadAllText(Path.Combine(slotDirectory, "config", "preferences.toml"));
        ExpectEqual("enable_openh264 = false", preferences.Trim(), "engine preferences");
        foreach (string directory in new[] { "config", "cache", "saves" })
        {
            if (!Directory.Exists(Path.Combine(slotDirectory, directory)))
                throw new InvalidOperationException("The slot is missing " + directory + ".");
        }
        try
        {
            using (new FileStream(Path.Combine(slotDirectory, "slot.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
            }
            throw new InvalidOperationException("slot.lock was not held while the engine ran.");
        }
        catch (IOException)
        {
        }
        foreach (string entry in Directory.GetFileSystemEntries(dataRoot))
        {
            string name = Path.GetFileName(entry);
            if (name != "Slots" && name != "Sessions")
                throw new InvalidOperationException("Unexpected entry in the native Ruffle data root: " + name);
        }
    }

    private static void ExpectSlotUnlocked(string slotDirectory)
    {
        using (new FileStream(Path.Combine(slotDirectory, "slot.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
        }
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);

    // 11. WinForms destroys and recreates every descendant handle when an
    // ancestor's handle is recreated (minimize-to-tray toggles the main
    // window's ShowInTaskbar). Destroying a window destroys its child windows
    // in other processes too, so the engine parent must survive and be
    // re-attached, keeping the handle the engine was given.
    private static void TestHandleRecreation()
    {
        InProcessEngine engine = new InProcessEngine();
        using (TestClient client = TestClient.Start(engine, null))
        {
            client.WaitForCallbacks();
            IntPtr engineParent = engine.ParentWindow;
            NativeWindow engineWindow = new NativeWindow();
            // WS_CHILD | WS_VISIBLE: a stand-in for the engine's embedded window.
            engineWindow.CreateHandle(new CreateParams { Parent = engineParent, Style = 0x40000000 | 0x10000000, Width = 10, Height = 10 });
            try
            {
                IntPtr panelBefore = client.Bridge.HostControl.Handle;
                bool showInTaskbar = host.ShowInTaskbar;
                host.ShowInTaskbar = !showInTaskbar;
                PumpFor(100);
                IntPtr panelAfter = client.Bridge.HostControl.Handle;
                host.ShowInTaskbar = showInTaskbar;
                PumpFor(100);
                IntPtr panelRestored = client.Bridge.HostControl.Handle;
                if (panelAfter == panelBefore || panelRestored == panelAfter)
                    throw new InvalidOperationException("The host form handle recreation did not recreate the panel handle; the test is not exercising the case.");
                if (!IsWindow(engineParent) || GetParent(engineParent) != panelRestored)
                    throw new InvalidOperationException("The engine parent window did not survive the panel handle being recreated.");
                if (!IsWindow(engineWindow.Handle) || GetParent(engineWindow.Handle) != engineParent)
                    throw new InvalidOperationException("The embedded engine window was destroyed with the old panel handle.");
                ExpectEqual("after-recreate", client.Bridge.Call<string>("echo", "after-recreate"), "call after handle recreation");
                client.Errors.ThrowIfAny("handle recreation");
            }
            finally
            {
                if (engineWindow.Handle != IntPtr.Zero)
                    engineWindow.DestroyHandle();
            }
            Console.WriteLine(
                "PASS: case 11 handle recreation: the engine parent window and its embedded child survived two host-form handle "
                + "recreations and were re-attached to the new panel handle with the same engine parent handle.");
        }
    }

    private static void PumpFor(int milliseconds)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            Thread.Sleep(1);
        }
    }

    [DllImport("shell32.dll", SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW([MarshalAs(UnmanagedType.LPWStr)] string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static void TestArgumentQuoting()
    {
        MethodInfo build = ProtocolType.GetMethod("BuildCommandLine", Static);
        string[] samples =
        {
            string.Empty,
            "plain",
            "two words",
            "tab\tinside",
            "quote\"inside",
            "\"",
            "\\\"",
            "trailing\\",
            "trailing space\\",
            "C:\\Program Files\\Grimoire Exodus\\",
            "\\\\.\\pipe\\grimoire-exodus-nr-0123",
            "a\\\\b c\\\\\"d",
            "https://game.aq.com/game/",
            "unicode \u00e9\u4e2d"
        };
        string commandLine = "program.exe " + (string)build.Invoke(null, new object[] { samples });
        int count;
        IntPtr argv = CommandLineToArgvW(commandLine, out count);
        if (argv == IntPtr.Zero)
            throw new InvalidOperationException("CommandLineToArgvW failed.");
        try
        {
            if (count != samples.Length + 1)
                throw new InvalidOperationException("Quoted arguments split into " + (count - 1) + " instead of " + samples.Length + ".");
            for (int index = 0; index < samples.Length; index++)
            {
                string parsed = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, (index + 1) * IntPtr.Size));
                ExpectEqual(samples[index], parsed, "quoted argument " + index);
            }
        }
        finally
        {
            LocalFree(argv);
        }
        Console.WriteLine("PASS: case 8 launcher: " + samples.Length + " tricky arguments survive CommandLineToArgvW quoting.");
    }

    private static void TestEnvironmentPolicy()
    {
        MethodInfo apply = EnvironmentType.GetMethod("Apply", Static);
        System.Collections.Specialized.StringDictionary environment = new ProcessStartInfo().EnvironmentVariables;
        environment["Ruffle_Mixed_Case"] = "1";
        environment["GRIMCODEX_RESTART_PID"] = "1";
        environment["RUST_LOG"] = "trace";
        environment["GRIMOIRE_FAKE_ENGINE_SCENARIO"] = "kept";
        apply.Invoke(null, new object[] { environment });
        if (environment.ContainsKey("Ruffle_Mixed_Case")
            || environment.ContainsKey("GRIMCODEX_RESTART_PID")
            || environment["GRIMOIRE_FAKE_ENGINE_SCENARIO"] != "kept"
            || environment["RUST_LOG"] != (string)EnvironmentType.GetField("RustLog", Static).GetRawConstantValue())
        {
            throw new InvalidOperationException("The engine environment policy is wrong.");
        }
    }

    // 9. Pipe ACL, squatting, PID mismatch, oversized and malformed lines.
    private static void TestSecurity()
    {
        // DACL: protected, owner and single allow ACE for the current user.
        InProcessEngine engine = new InProcessEngine();
        using (TestClient client = TestClient.Start(engine, null))
        {
            client.WaitForCallbacks();
            object pipes = GetField<object>(client.Bridge, "pipes");
            SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
            foreach (string property in new[] { "HostToEngine", "EngineToHost" })
            {
                NamedPipeServerStream pipe = (NamedPipeServerStream)GetProperty(pipes, property);
                PipeSecurity security = pipe.GetAccessControl();
                AuthorizationRuleCollection rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
                if (!security.AreAccessRulesProtected
                    || rules.Count != 1
                    || !user.Equals(((PipeAccessRule)rules[0]).IdentityReference)
                    || ((PipeAccessRule)rules[0]).AccessControlType != AccessControlType.Allow
                    || (((PipeAccessRule)rules[0]).PipeAccessRights & PipeAccessRights.ReadWrite) != PipeAccessRights.ReadWrite
                    || (((PipeAccessRule)rules[0]).PipeAccessRights & (PipeAccessRights.ChangePermissions | PipeAccessRights.TakeOwnership | PipeAccessRights.CreateNewInstance)) != 0
                    || !user.Equals(security.GetOwner(typeof(SecurityIdentifier))))
                {
                    throw new InvalidOperationException("The " + property + " pipe DACL is not a protected single current-user ACE.");
                }
            }
            Console.WriteLine("PASS: case 9 security: both pipes have a protected DACL owned by the current user with one read/write allow ACE.");
        }

        // Squatting: a pre-created pipe with the same name fails closed.
        string squattedName = "grimoire-exodus-nr-" + Guid.NewGuid().ToString("N");
        using (NamedPipeServerStream squatter = new NamedPipeServerStream(
            squattedName + "-c2r",
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances))
        {
            InProcessEngine squatted = new InProcessEngine();
            TestClient client = TestClient.Create(squatted, delegate(object options) { SetProperty(options, "PipeBaseName", squattedName); });
            try
            {
                try
                {
                    client.Bridge.LoadMovie(MovieBytes);
                    throw new InvalidOperationException("The bridge shared a pre-created pipe name.");
                }
                catch (UnauthorizedAccessException)
                {
                }
                catch (IOException)
                {
                }
                if (squatted.StartCount != 0)
                    throw new InvalidOperationException("The engine started although its pipe name was squatted.");
            }
            finally
            {
                client.Dispose();
            }
            GC.KeepAlive(squatter);
        }
        Console.WriteLine("PASS: case 9 security: a pre-created (multi-instance) pipe with the same name made LoadMovie fail closed before launch.");

        // PID mismatch between the launcher's process and the pipe client.
        InProcessEngine impostor = new InProcessEngine();
        impostor.ReportedId = Process.GetCurrentProcess().Id + 4;
        using (TestClient client = TestClient.Start(impostor, null))
        {
            ExpectFaultedAfterPumping(client, "PID mismatch");
            if (impostor.TerminateCount < 1 || GetField<bool>(client.Bridge, "callbacksReady"))
                throw new InvalidOperationException("A PID mismatch did not close the job.");
            if (!client.Errors.All().Any(error => error.Message.IndexOf("did not come from the engine process", StringComparison.Ordinal) >= 0))
                throw new InvalidOperationException("A PID mismatch was not reported.");
        }
        Console.WriteLine("PASS: case 9 security: a pipe client whose PID differs from the engine process faulted the session and closed the job.");

        ExpectViolationFaults("a line over 4 MiB", delegate(FakeEngineResponder responder)
        {
            byte[] line = new byte[(4 * 1024 * 1024) + 16];
            for (int index = 0; index < line.Length; index++)
                line[index] = (byte)'a';
            line[line.Length - 1] = (byte)'\n';
            responder.Connection.SendRaw(line);
        });
        ExpectViolationFaults("a malformed line", delegate(FakeEngineResponder responder)
        {
            responder.Connection.SendLine("{\"type\":\"result\",\"id\":\"1\"}");
        });
        ExpectViolationFaults("an unknown message type", delegate(FakeEngineResponder responder)
        {
            responder.Connection.SendLine("{\"type\":\"nonsense\"}");
        });
        Console.WriteLine("PASS: case 9 security: a line over 4 MiB, a malformed line, and an unknown type each faulted the session and killed the engine.");
    }

    private static void ExpectViolationFaults(string scenario, Action<FakeEngineResponder> violate)
    {
        InProcessEngine engine = new InProcessEngine();
        engine.ConfigureResponder = delegate(FakeEngineResponder responder)
        {
            responder.CustomCall = delegate(JObject call)
            {
                if ((string)call["name"] != "violate")
                    return false;
                violate(responder);
                return true;
            };
        };
        using (TestClient client = TestClient.Start(engine, null))
        {
            client.WaitForCallbacks();
            Stopwatch elapsed = Stopwatch.StartNew();
            string value = client.Bridge.Call<string>("violate");
            elapsed.Stop();
            if (value != null || elapsed.ElapsedMilliseconds > 2000)
                throw new InvalidOperationException("The pending call outlived " + scenario + ".");
            ExpectFaultedAfterPumping(client, scenario);
            if (engine.TerminateCount < 1)
                throw new InvalidOperationException(scenario + " did not kill the engine.");
        }
    }

    // 10. Handshake bounds (shortened for the test; defaults asserted).
    private static void TestHandshake(string fakeEngine)
    {
        ExpectEqual(15000, (int)typeof(NativeRuffleFlashBridge).GetField("DefaultConnectTimeoutMilliseconds", Static).GetRawConstantValue(), "default connect timeout");
        ExpectEqual(30000, (int)typeof(NativeRuffleFlashBridge).GetField("DefaultReadyTimeoutMilliseconds", Static).GetRawConstantValue(), "default ready timeout");
        MethodInfo toHandle = typeof(NativeRuffleFlashBridge).GetMethod("ToWindowHandle", Static);
        ExpectEqual(unchecked((int)0x80001234), ((IntPtr)toHandle.Invoke(null, new object[] { 0x80001234UL })).ToInt32(), "high HWND conversion");
        ExpectEqual(unchecked((int)0x80001234), ((IntPtr)toHandle.Invoke(null, new object[] { 0xFFFFFFFF80001234UL })).ToInt32(), "sign-extended HWND conversion");

        Environment.SetEnvironmentVariable(FakeNativeRuffleEngineProgram.ScenarioVariable, "never-connect");
        try
        {
            using (TestClient client = TestClient.StartOutOfProcess(fakeEngine, delegate(object options)
            {
                SetProperty(options, "ConnectTimeoutMilliseconds", 1500);
            }))
            {
                int processId = client.EngineProcessId;
                Stopwatch elapsed = Stopwatch.StartNew();
                ExpectFaultedAfterPumping(client, "connect timeout");
                long faultedAfter = elapsed.ElapsedMilliseconds;
                PumpUntil(delegate { return !IsProcessRunning(processId); }, 3000, "kill after the connect timeout");
                if (faultedAfter < 1200)
                    throw new InvalidOperationException("The connect timeout fired early (" + faultedAfter + " ms).");
                Console.WriteLine("PASS: case 10 handshake: an engine that never connected faulted the session at " + faultedAfter + " ms (1.5 s test bound; default 15 s) and was killed.");
            }

            Environment.SetEnvironmentVariable(FakeNativeRuffleEngineProgram.ScenarioVariable, "no-ready");
            using (TestClient client = TestClient.StartOutOfProcess(fakeEngine, delegate(object options)
            {
                SetProperty(options, "ReadyTimeoutMilliseconds", 2000);
            }))
            {
                int processId = client.EngineProcessId;
                PumpUntil(delegate { return GetField<bool>(client.Bridge, "connected"); }, TestTimeoutMilliseconds, "no-ready connection");
                Stopwatch elapsed = Stopwatch.StartNew();
                ExpectFaultedAfterPumping(client, "ready timeout");
                long faultedAfter = elapsed.ElapsedMilliseconds;
                PumpUntil(delegate { return !IsProcessRunning(processId); }, 3000, "kill after the ready timeout");
                if (faultedAfter < 1500)
                    throw new InvalidOperationException("The ready timeout fired early (" + faultedAfter + " ms).");
                Console.WriteLine("PASS: case 10 handshake: an engine that connected but never sent ready faulted the session at " + faultedAfter + " ms (2 s test bound; default 30 s) and was killed.");
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(FakeNativeRuffleEngineProgram.ScenarioVariable, null);
        }
    }

    // 9 (Mods) and the integrity refusal, run from a temp copy of the output.
    private static void TestModsRefusal()
    {
        string application = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory)
            .TrimEnd(Path.DirectorySeparatorChar);
        if (!application.StartsWith(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The Mods refusal test only runs from a temporary copy of the output folder.");

        foreach (string modsDirectory in new[] { Path.Combine(application, "RuffleNative", "Mods"), Path.Combine(application, "Mods") })
        {
            Directory.CreateDirectory(modsDirectory);
            try
            {
                InProcessEngine engine = new InProcessEngine();
                ExpectLoadRefused(TestClient.Create(engine, null), "Mods", modsDirectory);
                if (engine.StartCount != 0)
                    throw new InvalidOperationException("The engine started with a Mods folder present.");
            }
            finally
            {
                Directory.Delete(modsDirectory, true);
            }
        }
        Console.WriteLine("PASS: case 9 security: RuffleNative\\Mods and Mods in the application folder each refused the launch.");

        // The real launcher: missing engine, then a file with the wrong hash.
        object realLauncher = Activator.CreateInstance(RealLauncherType, true);
        ExpectLoadRefused(TestClient.Create(null, delegate(object options) { SetProperty(options, "Launcher", realLauncher); }), "not installed", "missing engine");
        string runtime = Path.Combine(application, "RuffleNative");
        Directory.CreateDirectory(runtime);
        try
        {
            File.WriteAllBytes(Path.Combine(runtime, "grimcodex-engine.exe"), new byte[] { (byte)'M', (byte)'Z', 0, 0 });
            ExpectLoadRefused(TestClient.Create(null, delegate(object options) { SetProperty(options, "Launcher", realLauncher); }), "integrity", "tampered engine");
        }
        finally
        {
            Directory.Delete(runtime, true);
        }
        Console.WriteLine("PASS: case 9 security: a missing engine and an engine with the wrong SHA-256 were refused without being executed.");
    }

    private static void ExpectLoadRefused(TestClient client, string messagePart, string scenario)
    {
        try
        {
            try
            {
                client.Bridge.LoadMovie(MovieBytes);
            }
            catch (InvalidOperationException exception)
            {
                if (exception.Message.IndexOf(messagePart, StringComparison.OrdinalIgnoreCase) < 0)
                    throw new InvalidOperationException("Unexpected refusal for " + scenario + ": " + exception.Message);
                return;
            }
            throw new InvalidOperationException("The launch was not refused for " + scenario + ".");
        }
        finally
        {
            client.Dispose();
        }
    }

    private static string[] SnapshotApplicationDirectory()
    {
        string application = Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory);
        return Directory.GetFileSystemEntries(application, "*", SearchOption.AllDirectories)
            .Select(path => path.Substring(application.Length))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void ExpectSameApplicationDirectory(string[] before)
    {
        string[] after = SnapshotApplicationDirectory();
        string[] added = after.Except(before, StringComparer.OrdinalIgnoreCase).ToArray();
        if (added.Length != 0)
            throw new InvalidOperationException("The bridge wrote beside the executable: " + added.Length + " new entries.");
        Console.WriteLine("PASS: nothing was written beside the executable; engine files stayed under the slot root.");
    }

    private static int PendingCallCount(NativeRuffleFlashBridge bridge)
    {
        return ((ICollection)GetField<object>(bridge, "pendingCalls")).Count;
    }

    // Opens the process handle now so the exit code stays readable after exit.
    private static Process OpenForExitCode(int processId)
    {
        Process process = Process.GetProcessById(processId);
        GC.KeepAlive(process.Handle);
        return process;
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using (Process process = Process.GetProcessById(processId))
                return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static void KillIfRunning(int processId)
    {
        try
        {
            using (Process process = Process.GetProcessById(processId))
            {
                if (!process.HasExited)
                    process.Kill();
            }
        }
        catch (Exception)
        {
        }
    }

    private static void TryDeleteDataRoot()
    {
        if (dataRoot == null)
            return;
        for (int attempt = 0; attempt < 20 && Directory.Exists(dataRoot); attempt++)
        {
            try
            {
                Directory.Delete(dataRoot, true);
            }
            catch (IOException)
            {
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void ExpectEqual<T>(T expected, T actual, string scenario)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException("Unexpected result for " + scenario + ": " + (actual == null ? "<null>" : actual.ToString()));
    }

    private static T GetField<T>(object target, string name)
    {
        FieldInfo field = target.GetType().GetField(name, Instance);
        if (field == null)
            throw new MissingFieldException(target.GetType().Name, name);
        return (T)field.GetValue(target);
    }

    private static object GetProperty(object target, string name)
    {
        return target.GetType().GetProperty(name, Instance).GetValue(target, null);
    }

    private static void SetProperty(object target, string name, object value)
    {
        target.GetType().GetProperty(name, Instance).SetValue(target, value, null);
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

    // One bridge + session on the hidden host form.
    private sealed class TestClient : IDisposable
    {
        private bool disposed;

        private TestClient(NativeRuffleFlashBridge bridge)
        {
            Bridge = bridge;
            Errors = new ErrorLog();
            Bot = new FakeBot();
            bridge.FlashError += Errors.Handler;
            host.Controls.Add(bridge.HostControl);
            Session = new ClientSession("Native smoke " + nextSlot, bridge, Bot);
        }

        public NativeRuffleFlashBridge Bridge { get; private set; }

        public ClientSession Session { get; private set; }

        public FakeBot Bot { get; private set; }

        public ErrorLog Errors { get; private set; }

        public int EngineProcessId
        {
            get
            {
                object value = typeof(NativeRuffleFlashBridge).GetProperty("EngineProcessId", Instance).GetValue(Bridge, null);
                return value == null ? 0 : (int)value;
            }
        }

        public static TestClient Create(InProcessEngine engine, Action<object> configure)
        {
            object options = Activator.CreateInstance(OptionsType, true);
            if (engine != null)
                SetProperty(options, "Launcher", engine.Launcher);
            SetProperty(options, "DataRoot", dataRoot);
            if (configure != null)
                configure(options);
            ConstructorInfo constructor = typeof(NativeRuffleFlashBridge).GetConstructor(
                Instance,
                null,
                new[] { typeof(int), OptionsType },
                null);
            int slot = Interlocked.Increment(ref nextSlot) % 64;
            return new TestClient((NativeRuffleFlashBridge)constructor.Invoke(new object[] { slot, options }));
        }

        public static TestClient Start(InProcessEngine engine, Action<object> configure)
        {
            TestClient client = Create(engine, configure);
            try
            {
                client.Bridge.LoadMovie(MovieBytes);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public static TestClient StartOutOfProcess(string fakeEngine, Action<object> configure)
        {
            object launcher = Activator.CreateInstance(
                RealLauncherType,
                Instance,
                null,
                new object[] { Path.GetFullPath(AppDomain.CurrentDomain.BaseDirectory), fakeEngine },
                null);
            TestClient client = Create(null, delegate(object options)
            {
                SetProperty(options, "Launcher", launcher);
                if (configure != null)
                    configure(options);
            });
            try
            {
                client.Bridge.LoadMovie(MovieBytes);
                lock (startedProcessIds)
                    startedProcessIds.Add(client.EngineProcessId);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public void WaitForCallbacks()
        {
            PumpUntil(delegate { return GetField<bool>(Bridge, "callbacksReady"); }, TestTimeoutMilliseconds, "native readiness gate");
            Errors.Clear();
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            Session.Dispose();
            Bridge.FlashError -= Errors.Handler;
        }
    }

    private sealed class FakeBot : IBotEngine
    {
        private int stopCount;

        public int StopCount
        {
            get { return Thread.VolatileRead(ref stopCount); }
        }

        public bool IsRunning { get; set; }

        public int Index { get; set; }

        public Configuration Configuration { get; set; }

        public int CurrentConfiguration { get; set; }

        public event Action<bool> IsRunningChanged;

        public event Action<int> IndexChanged;

        public event Action<Configuration> ConfigurationChanged;

        public bool IsVar(string value)
        {
            return false;
        }

        public string GetVar(string value)
        {
            return value;
        }

        public string Value(string var)
        {
            return var;
        }

        public void Start(Configuration config)
        {
            IsRunning = true;
        }

        public void Stop()
        {
            Interlocked.Increment(ref stopCount);
            IsRunning = false;
            if (IsRunningChanged != null)
                IsRunningChanged(false);
        }

        public void Resume(Configuration config)
        {
        }

        public void Pause()
        {
        }

        internal void Touch()
        {
            if (IndexChanged != null)
                IndexChanged(0);
            if (ConfigurationChanged != null)
                ConfigurationChanged(null);
        }
    }

    private sealed class ErrorLog
    {
        private readonly object sync = new object();
        private readonly List<KeyValuePair<string, Exception>> errors = new List<KeyValuePair<string, Exception>>();
        private readonly List<Exception> all = new List<Exception>();

        public ErrorLog()
        {
            Handler = delegate(AxShockwaveFlash flash, Exception exception, string function, object[] args)
            {
                lock (sync)
                {
                    errors.Add(new KeyValuePair<string, Exception>(function, exception));
                    all.Add(exception);
                }
            };
        }

        public FlashBridgeErrorHandler Handler { get; private set; }

        public int Count
        {
            get
            {
                lock (sync)
                    return errors.Count;
            }
        }

        public void Clear()
        {
            lock (sync)
                errors.Clear();
        }

        public List<Exception> All()
        {
            lock (sync)
                return new List<Exception>(all);
        }

        public List<Exception> Drain(string function)
        {
            lock (sync)
            {
                List<Exception> matched = errors.Where(pair => pair.Key == function).Select(pair => pair.Value).ToList();
                errors.RemoveAll(pair => pair.Key == function);
                return matched;
            }
        }

        public bool DrainNotReady()
        {
            lock (sync)
            {
                bool any = errors.Any(pair => pair.Value.GetType().Name == "RuffleNotReadyException");
                errors.Clear();
                return any;
            }
        }

        public void ThrowIfAny(string scenario)
        {
            lock (sync)
            {
                if (errors.Count == 0)
                    return;
                KeyValuePair<string, Exception> first = errors[0];
                int count = errors.Count;
                errors.Clear();
                throw new InvalidOperationException(count + " errors during " + scenario + "; first (" + first.Key + "): " + first.Value);
            }
        }
    }

    // The in-process fake: a test INativeRuffleEngineLauncher whose process
    // stand-in reports a chosen PID and whose engine runs on a test thread
    // over the real pipes.
    private sealed class InProcessEngine
    {
        private readonly object sync = new object();
        private readonly List<EventHandler> exitedHandlers = new List<EventHandler>();
        private readonly ManualResetEvent exited = new ManualResetEvent(false);
        private volatile FakeEngineResponder responder;
        private volatile FakeEngineConnection connection;
        private int startCount;
        private int terminateCount;

        public InProcessEngine()
        {
            ReportedId = Process.GetCurrentProcess().Id;
            Launcher = new DelegatingProxy(LauncherInterface, delegate(IMethodCallMessage call)
            {
                if (call.MethodName != "Start")
                    throw new NotSupportedException(call.MethodName);
                return Start(call.Args[0]);
            }).GetTransparentProxy();
        }

        public object Launcher { get; private set; }

        /// <summary>The --parent-hwnd the bridge passed (the window the engine embeds into).</summary>
        public IntPtr ParentWindow { get; private set; }

        public int ReportedId { get; set; }

        public int NullProbes { get; set; }

        public Action<FakeEngineResponder> ConfigureResponder { get; set; }

        public FakeEngineResponder Responder
        {
            get { return responder; }
        }

        public int StartCount
        {
            get { return Thread.VolatileRead(ref startCount); }
        }

        public int TerminateCount
        {
            get { return Thread.VolatileRead(ref terminateCount); }
        }

        private object Start(object request)
        {
            Interlocked.Increment(ref startCount);
            string pipe = (string)request.GetType().GetMethod("GetArgument").Invoke(request, new object[] { "--ipc-pipe" });
            string parent = (string)request.GetType().GetMethod("GetArgument").Invoke(request, new object[] { "--parent-hwnd" });
            ParentWindow = new IntPtr(unchecked((int)uint.Parse(parent)));
            Thread engineThread = new Thread(delegate() { Run(pipe); });
            engineThread.IsBackground = true;
            engineThread.Start();
            return new DelegatingProxy(ProcessInterface, HandleProcessCall).GetTransparentProxy();
        }

        private void Run(string pipe)
        {
            try
            {
                FakeEngineConnection opened = FakeEngineConnection.Connect(pipe, 5000);
                connection = opened;
                FakeEngineResponder created = new FakeEngineResponder(opened);
                created.NullProbes = NullProbes;
                if (ConfigureResponder != null)
                    ConfigureResponder(created);
                responder = created;
                opened.SendReady(0x12345);
                created.Run();
            }
            catch (Exception)
            {
            }
            finally
            {
                MarkExited();
            }
        }

        private void MarkExited()
        {
            FakeEngineConnection current = connection;
            if (current != null)
                current.Close();
            if (exited.WaitOne(0))
                return;
            exited.Set();
            EventHandler[] handlers;
            lock (sync)
                handlers = exitedHandlers.ToArray();
            ThreadPool.QueueUserWorkItem(delegate
            {
                foreach (EventHandler handler in handlers)
                    handler(this, EventArgs.Empty);
            });
        }

        private object HandleProcessCall(IMethodCallMessage call)
        {
            switch (call.MethodName)
            {
                case "get_Id":
                    return ReportedId;
                case "get_HasExited":
                    return exited.WaitOne(0);
                case "get_ExitCode":
                    return exited.WaitOne(0) ? (object)1 : null;
                case "add_Exited":
                    lock (sync)
                        exitedHandlers.Add((EventHandler)call.Args[0]);
                    return null;
                case "remove_Exited":
                    lock (sync)
                        exitedHandlers.Remove((EventHandler)call.Args[0]);
                    return null;
                case "SetNormalPriority":
                    return null;
                case "WaitForExit":
                    return exited.WaitOne((int)call.Args[0]);
                case "Terminate":
                    // The job kills the engine: its pipes close with it.
                    Interlocked.Increment(ref terminateCount);
                    MarkExited();
                    return null;
                case "Dispose":
                    MarkExited();
                    return null;
                default:
                    throw new NotSupportedException(call.MethodName);
            }
        }
    }

    // Implements an internal interface of the client assembly for the test.
    private sealed class DelegatingProxy : RealProxy
    {
        private readonly Func<IMethodCallMessage, object> handler;

        public DelegatingProxy(Type interfaceType, Func<IMethodCallMessage, object> handler)
            : base(interfaceType)
        {
            this.handler = handler;
        }

        public override IMessage Invoke(IMessage message)
        {
            IMethodCallMessage call = (IMethodCallMessage)message;
            try
            {
                return new ReturnMessage(handler(call), null, 0, call.LogicalCallContext, call);
            }
            catch (Exception exception)
            {
                return new ReturnMessage(exception, call);
            }
        }
    }
}
