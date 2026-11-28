using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;

// A stand-in for grimcodex-engine.exe that speaks the engine side of the
// native Ruffle pipe protocol. It never renders anything and never opens a
// network connection.
//
// Compiled twice by tests\Test-NativeRuffleBridge.ps1:
//   - alone, as FakeNativeRuffleEngine-<pid>.exe, started through the real
//     launcher (job object, environment scrub, argument quoting); the
//     scenario comes from GRIMOIRE_FAKE_ENGINE_SCENARIO;
//   - into NativeRuffleBridgeSmoke, where the same classes act as the
//     in-process fake behind a test launcher.
//
// Compiled with the .NET Framework csc (C# 5): no interpolation, nameof,
// null-conditional operators, or out variables.
internal static class FakeNativeRuffleEngineProgram
{
    internal const string ScenarioVariable = "GRIMOIRE_FAKE_ENGINE_SCENARIO";

    private static int Main(string[] args)
    {
        string scenario = Environment.GetEnvironmentVariable(ScenarioVariable);
        if (string.IsNullOrEmpty(scenario))
            scenario = "standard";
        try
        {
            // The real engine raises itself to HIGH_PRIORITY_CLASS at start;
            // the host must lower it again after ready.
            try
            {
                Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.High;
            }
            catch (Exception)
            {
            }

            string pipe = FakeEngineConnection.ArgumentAfter(args, "--ipc-pipe");
            if (pipe == null)
                return 2;
            if (scenario == "never-connect")
            {
                Thread.Sleep(Timeout.Infinite);
                return 0;
            }

            using (FakeEngineConnection connection = FakeEngineConnection.Connect(pipe, 5000))
            {
                if (scenario == "no-ready")
                {
                    Thread.Sleep(Timeout.Infinite);
                    return 0;
                }

                FakeEngineResponder responder = new FakeEngineResponder(connection);
                responder.CommandLine = args;
                responder.IgnoreShutdown = scenario == "ignore-shutdown";
                responder.ExitAfterHolds = scenario == "crash" ? 2 : 0;
                connection.SendReady(0x12345);
                return responder.Run();
            }
        }
        catch (Exception)
        {
            return 4;
        }
    }
}

internal sealed class FakeEngineConnection : IDisposable
{
    internal const string PipePrefix = @"\\.\pipe\";

    private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

    private readonly NamedPipeClientStream fromHost;
    private readonly NamedPipeClientStream toHost;
    private readonly StreamReader reader;
    private readonly object writeSync = new object();
    private int closed;

    private FakeEngineConnection(NamedPipeClientStream fromHost, NamedPipeClientStream toHost)
    {
        this.fromHost = fromHost;
        this.toHost = toHost;
        // No BOM detection: a BOM from the host must stay visible.
        reader = new StreamReader(fromHost, Utf8, false, 64 * 1024);
    }

    // Same order and access as the engine: c2r read-only, then r2c
    // write-only (grim_ipc.rs open_pipe_with_retry).
    public static FakeEngineConnection Connect(string pipePath, int timeoutMilliseconds)
    {
        if (pipePath == null || !pipePath.StartsWith(PipePrefix, StringComparison.Ordinal))
            throw new ArgumentException("The --ipc-pipe value is not a local pipe path.");
        string name = pipePath.Substring(PipePrefix.Length);
        NamedPipeClientStream c2r = new NamedPipeClientStream(".", name + "-c2r", PipeDirection.In, PipeOptions.Asynchronous);
        NamedPipeClientStream r2c = null;
        try
        {
            c2r.Connect(timeoutMilliseconds);
            r2c = new NamedPipeClientStream(".", name + "-r2c", PipeDirection.Out, PipeOptions.Asynchronous);
            r2c.Connect(timeoutMilliseconds);
            return new FakeEngineConnection(c2r, r2c);
        }
        catch
        {
            c2r.Dispose();
            if (r2c != null)
                r2c.Dispose();
            throw;
        }
    }

    public static string ArgumentAfter(IList<string> args, string flag)
    {
        for (int index = 0; index + 1 < args.Count; index++)
        {
            if (string.Equals(args[index], flag, StringComparison.Ordinal))
                return args[index + 1];
        }
        return null;
    }

    // Returns null when the host closed c2r or the pipe broke.
    public JObject Read()
    {
        string line;
        try
        {
            line = reader.ReadLine();
        }
        catch (IOException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
        if (line == null)
            return null;
        if (line.Length > 0 && line[0] == '\uFEFF')
            throw new InvalidDataException("The host sent a byte-order mark.");
        return JObject.Parse(line);
    }

    public void Send(JObject message)
    {
        SendLine(message.ToString(Formatting.None));
    }

    public void SendLine(string line)
    {
        SendRaw(Utf8.GetBytes(line + "\n"));
    }

    public void SendRaw(byte[] bytes)
    {
        lock (writeSync)
        {
            toHost.Write(bytes, 0, bytes.Length);
            toHost.Flush();
        }
    }

    public void SendReady(long hwnd)
    {
        JObject message = new JObject();
        message["hwnd"] = hwnd;
        message["type"] = "ready";
        Send(message);
    }

    // serde_json sorts keys, so the engine writes id, ok, type, value.
    public void SendResult(JToken id, JToken value)
    {
        JObject message = new JObject();
        message["id"] = id;
        message["ok"] = true;
        message["type"] = "result";
        message["value"] = value ?? JValue.CreateNull();
        Send(message);
    }

    public void SendExtCall(long id, string name, JArray args, bool needsReturn)
    {
        JObject message = new JObject();
        message["args"] = args;
        message["id"] = id;
        message["name"] = name;
        message["needs_return"] = needsReturn;
        message["type"] = "ext_call";
        Send(message);
    }

    public void Close()
    {
        Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref closed, 1) != 0)
            return;
        try
        {
            toHost.Dispose();
        }
        catch (Exception)
        {
        }
        try
        {
            fromHost.Dispose();
        }
        catch (Exception)
        {
        }
    }
}

internal sealed class FakeEngineResponder
{
    private readonly FakeEngineConnection connection;
    private readonly object sync = new object();
    private readonly List<long> callIds = new List<long>();
    private readonly List<JObject> noReplyCalls = new List<JObject>();
    private long nextExtCallId = 1;
    private int holds;
    private int probes;
    private int resizes;
    private volatile bool shutdownReceived;

    public FakeEngineResponder(FakeEngineConnection connection)
    {
        this.connection = connection;
        Finished = new ManualResetEvent(false);
    }

    public string[] CommandLine { get; set; }

    // Keep running after shutdown and EOF, so only the job can end it.
    public bool IgnoreShutdown { get; set; }

    // Out-of-process crash: exit with code 3 once this many holds wait.
    public int ExitAfterHolds { get; set; }

    // In-process crash: drop both pipes once this many holds wait.
    public int DropAfterHolds { get; set; }

    // IsLoggedIn answers null this many times before "false".
    public int NullProbes { get; set; }

    // In-process scenarios; returns true when it handled the call.
    public Func<JObject, bool> CustomCall { get; set; }

    public ManualResetEvent Finished { get; private set; }

    public bool ShutdownReceived
    {
        get { return shutdownReceived; }
    }

    public int Holds
    {
        get { return Thread.VolatileRead(ref holds); }
    }

    public int Probes
    {
        get { return Thread.VolatileRead(ref probes); }
    }

    public int Resizes
    {
        get { return Thread.VolatileRead(ref resizes); }
    }

    public FakeEngineConnection Connection
    {
        get { return connection; }
    }

    public List<long> CallIds()
    {
        lock (sync)
            return new List<long>(callIds);
    }

    public List<JObject> NoReplyCalls()
    {
        lock (sync)
            return new List<JObject>(noReplyCalls);
    }

    public long NextExtCallId()
    {
        return Interlocked.Increment(ref nextExtCallId) - 1;
    }

    public int Run()
    {
        try
        {
            while (true)
            {
                JObject message = connection.Read();
                if (message == null)
                {
                    if (IgnoreShutdown)
                        Thread.Sleep(Timeout.Infinite);
                    return 0;
                }

                string type = (string)message["type"];
                if (type == "shutdown")
                {
                    shutdownReceived = true;
                    if (IgnoreShutdown)
                        continue;
                    return 0;
                }
                if (type == "resize")
                {
                    Interlocked.Increment(ref resizes);
                    continue;
                }
                if (type == "call" && !HandleCall(message))
                    return 0;
                // Like the engine, an ext_result nobody waits for is dropped.
            }
        }
        catch (IOException)
        {
            return 0;
        }
        catch (ObjectDisposedException)
        {
            return 0;
        }
        finally
        {
            Finished.Set();
        }
    }

    // Reads the next host message of the given type, skipping resizes.
    public JObject WaitFor(string type)
    {
        while (true)
        {
            JObject message = connection.Read();
            if (message == null)
                return null;
            if ((string)message["type"] == type)
                return message;
        }
    }

    public void Reply(JObject call, JToken value)
    {
        connection.SendResult(call["id"], value);
    }

    private bool HandleCall(JObject message)
    {
        string name = (string)message["name"];
        JArray args = message["args"] as JArray ?? new JArray();
        JToken noReply = message["no_reply"];
        if (noReply != null && noReply.Type == JTokenType.Boolean && (bool)noReply)
        {
            lock (sync)
                noReplyCalls.Add(message);
            return true;
        }

        lock (sync)
            callIds.Add((long)message["id"]);
        if (CustomCall != null && CustomCall(message))
            return true;

        switch (name)
        {
            case "IsLoggedIn":
                if (Interlocked.Increment(ref probes) <= NullProbes)
                    Reply(message, JValue.CreateNull());
                else
                    Reply(message, "false");
                return true;
            case "echo":
            case "value":
            case "getGameObject":
                Reply(message, args.Count > 0 ? args[0] : JValue.CreateNull());
                return true;
            case "busy":
                Thread.Sleep((int)args[0]);
                Reply(message, "busy:" + (int)args[0]);
                return true;
            case "emit":
                int count = (int)args[0];
                for (int index = 0; index < count; index++)
                    connection.SendExtCall(NextExtCallId(), "packetFromServer", new JArray("e" + index), false);
                Reply(message, "emitted");
                return true;
            case "hold":
                int waiting = Interlocked.Increment(ref holds);
                if (ExitAfterHolds > 0 && waiting >= ExitAfterHolds)
                {
                    Thread.Sleep(100);
                    Environment.Exit(3);
                }
                if (DropAfterHolds > 0 && waiting >= DropAfterHolds)
                {
                    Thread.Sleep(100);
                    connection.Close();
                    return false;
                }
                return true;
            case "env":
                Reply(message, DescribeEnvironment());
                return true;
            case "args":
                Reply(message, new JArray(CommandLine ?? new string[0]).ToString(Formatting.None));
                return true;
            case "pid":
                Reply(message, Process.GetCurrentProcess().Id);
                return true;
            case "priority":
                Reply(message, Process.GetCurrentProcess().PriorityClass.ToString());
                return true;
            case "spawn":
                Reply(message, TrySpawn());
                return true;
            default:
                Reply(message, name + ":" + (args.Count > 0 ? args[0].ToString(Formatting.None) : string.Empty));
                return true;
        }
    }

    private static string DescribeEnvironment()
    {
        JObject environment = new JObject();
        environment["RUFFLE_TEST_X"] = Environment.GetEnvironmentVariable("RUFFLE_TEST_X") != null;
        environment["GRIMCODEX_TEST_Y"] = Environment.GetEnvironmentVariable("GRIMCODEX_TEST_Y") != null;
        environment["RUST_LOG"] = Environment.GetEnvironmentVariable("RUST_LOG");
        environment["scenario"] = Environment.GetEnvironmentVariable(FakeNativeRuffleEngineProgram.ScenarioVariable);
        bool anyScrubbed = false;
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            string key = (string)entry.Key;
            if (key.StartsWith("RUFFLE_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("GRIMCODEX_", StringComparison.OrdinalIgnoreCase))
            {
                anyScrubbed = true;
            }
        }
        environment["anyScrubbed"] = anyScrubbed;
        return environment.ToString(Formatting.None);
    }

    // The job's active-process limit must block this, as it blocks the
    // engine's self-restart.
    private static string TrySpawn()
    {
        try
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/c exit 0");
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;
            using (Process child = Process.Start(startInfo))
            {
                try
                {
                    child.Kill();
                }
                catch (Exception)
                {
                }
            }
            return "spawned";
        }
        catch (Win32Exception exception)
        {
            return "blocked:" + exception.NativeErrorCode;
        }
    }
}
