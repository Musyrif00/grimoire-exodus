using Grimoire.Clients;
using Grimoire.Game.Data;
using Grimoire.UI;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Grimoire.Networking
{
    /// <summary>
    /// Opt-in ping breakdown for one client session. The in-game ping is
    /// measured inside the SWF, so it includes time Flash spends waiting for a
    /// frame or for the shared WinForms UI thread. This compares it with an
    /// independent network probe and reports the measured client-side causes.
    /// Lines never contain server addresses or account names because the
    /// debug log can be included in support bundles.
    /// </summary>
    internal sealed class PingDiagnostics
    {
        private const int IcmpTimeoutMilliseconds = 1000;
        private const int TcpTimeoutMilliseconds = 2000;
        private static readonly TimeSpan TcpFallbackInterval = TimeSpan.FromSeconds(30);

        private static volatile bool enabled;

        private readonly ClientSession session;
        private readonly object bridgeSync = new object();
        private long bridgeCalls;
        private long bridgeTicks;
        private long bridgeMaxTicks;
        private int probeInFlight;
        private DateTime lastTcpProbeUtc = DateTime.MinValue;

        public PingDiagnostics(ClientSession session)
        {
            this.session = session;
        }

        public static bool Enabled => enabled;

        /// <summary>Raised on the thread that changed the state.</summary>
        public static event Action<bool> EnabledChanged;

        /// <summary>Toggles diagnostics for every client and returns the new state.</summary>
        public static bool Toggle()
        {
            SetEnabled(!enabled);
            return enabled;
        }

        public static void SetEnabled(bool value)
        {
            if (enabled == value)
                return;

            enabled = value;
            if (value)
                UiThreadLagSampler.Start();
            else
                UiThreadLagSampler.Stop();
            EnabledChanged?.Invoke(value);
        }

        /// <summary>Records time spent synchronously handling one Flash callback.</summary>
        public void RecordBridgeCall(long elapsedTicks)
        {
            if (!enabled || elapsedTicks < 0)
                return;

            lock (bridgeSync)
            {
                bridgeCalls++;
                bridgeTicks += elapsedTicks;
                if (elapsedTicks > bridgeMaxTicks)
                    bridgeMaxTicks = elapsedTicks;
            }
        }

        /// <summary>
        /// Called from the Flash "ping" callback. Work that touches Flash is
        /// posted so it never re-enters the bridge from inside a callback.
        /// </summary>
        public void OnGamePing(int gamePing)
        {
            if (!enabled || session == null || session.IsDisposed)
                return;
            if (Interlocked.CompareExchange(ref probeInFlight, 1, 0) != 0)
                return;

            BridgeSnapshot bridge = TakeBridgeSnapshot();
            Root root = Root.Instance;
            if (root == null || root.IsDisposed || !root.IsHandleCreated)
            {
                Interlocked.Exchange(ref probeInFlight, 0);
                return;
            }

            try
            {
                root.BeginInvoke((Action)delegate
                {
                    ServerTarget target = ResolveTarget();
                    Task.Run(() => ProbeAndReportAsync(gamePing, bridge, target));
                });
            }
            catch (InvalidOperationException)
            {
                Interlocked.Exchange(ref probeInFlight, 0);
            }
        }

        private async Task ProbeAndReportAsync(int gamePing, BridgeSnapshot bridge, ServerTarget target)
        {
            try
            {
                NetworkResult network = target == null
                    ? NetworkResult.Failed("server unknown")
                    : await ProbeNetworkAsync(target).ConfigureAwait(false);
                UiThreadLagSampler.Snapshot lag = UiThreadLagSampler.GetRecent();
                LogForm.Instance?.AppendDebug(FormatLine(gamePing, network, lag, bridge));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Ping diagnostics failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref probeInFlight, 0);
            }
        }

        private ServerTarget ResolveTarget()
        {
            if (session.IsDisposed)
                return null;

            try
            {
                IFlashBridge flash = session.FlashBridge;
                if (flash is RuffleFlashBridge)
                {
                    // In-process Ruffle sees a loopback address; the real one
                    // is kept beside it. The native engine connects directly.
                    string host = Unquote(flash.CallString("RealAddress"));
                    int.TryParse(Unquote(flash.CallString("RealPort")), out int port);
                    return IsUsableHost(host) ? new ServerTarget(host, port) : null;
                }

                string ip = Unquote(flash.CallString("ServerIP"));
                if (!IsUsableHost(ip))
                    return null;
                Server server = session.GameState.Servers?
                    .FirstOrDefault(item => string.Equals(item.Ip, ip, StringComparison.OrdinalIgnoreCase));
                return new ServerTarget(ip, server?.Port ?? 0);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Ping diagnostics could not resolve the server: {ex.Message}");
                return null;
            }
        }

        private async Task<NetworkResult> ProbeNetworkAsync(ServerTarget target)
        {
            try
            {
                using (Ping ping = new Ping())
                {
                    PingReply reply = await ping.SendPingAsync(target.Host, IcmpTimeoutMilliseconds).ConfigureAwait(false);
                    if (reply.Status == IPStatus.Success)
                        return NetworkResult.Measured(reply.RoundtripTime, "ICMP");
                }
            }
            catch (PingException)
            {
            }

            if (target.Port <= 0)
                return NetworkResult.Failed("ICMP blocked, port unknown");
            if (DateTime.UtcNow - lastTcpProbeUtc < TcpFallbackInterval)
                return NetworkResult.Failed("ICMP blocked, TCP probe rate-limited");

            lastTcpProbeUtc = DateTime.UtcNow;
            using (TcpClient client = new TcpClient())
            {
                Stopwatch watch = Stopwatch.StartNew();
                Task connect = client.ConnectAsync(target.Host, target.Port);
                Task finished = await Task.WhenAny(connect, Task.Delay(TcpTimeoutMilliseconds)).ConfigureAwait(false);
                watch.Stop();
                if (finished == connect && !connect.IsFaulted && client.Connected)
                    return NetworkResult.Measured(watch.ElapsedMilliseconds, "TCP connect");
                return NetworkResult.Failed("ICMP and TCP probe failed");
            }
        }

        private BridgeSnapshot TakeBridgeSnapshot()
        {
            lock (bridgeSync)
            {
                BridgeSnapshot snapshot = new BridgeSnapshot(bridgeCalls, TicksToMs(bridgeTicks), TicksToMs(bridgeMaxTicks));
                bridgeCalls = 0;
                bridgeTicks = 0;
                bridgeMaxTicks = 0;
                return snapshot;
            }
        }

        private string FormatLine(int gamePing, NetworkResult network, UiThreadLagSampler.Snapshot lag, BridgeSnapshot bridge)
        {
            CultureInfo c = CultureInfo.InvariantCulture;
            string networkText;
            string nonNetworkText;
            if (network.Milliseconds.HasValue)
            {
                long net = network.Milliseconds.Value;
                networkText = string.Format(c, "network {0} ms ({1})", net, network.Method);
                nonNetworkText = string.Format(c, "non-network ~{0} ms", Math.Max(0, gamePing - net));
            }
            else
            {
                networkText = "network n/a (" + network.Method + ")";
                nonNetworkText = "non-network n/a";
            }

            string lagText = lag.Samples == 0
                ? "UI-thread lag n/a"
                : string.Format(c, "UI-thread lag avg {0:0} / max {1:0} ms", lag.AverageMs, lag.MaxMs);
            string bridgeText = string.Format(c, "bridge {0} calls, {1:0} ms blocked, max {2:0.0} ms",
                bridge.Calls, bridge.TotalMs, bridge.MaxMs);

            return string.Format(c, "[{0:HH:mm:ss}] [PingDiag {1}] ping {2} ms | {3} | {4} | {5} | {6}\r\n",
                DateTime.Now, session.DefaultDisplayName, gamePing, networkText, nonNetworkText, lagText, bridgeText);
        }

        private static string Unquote(string value)
        {
            return value?.Trim().Trim('"').Trim();
        }

        private static bool IsUsableHost(string host)
        {
            return !string.IsNullOrWhiteSpace(host)
                && host.Length <= 255
                && !string.Equals(host, "undefined", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(host, "null", StringComparison.OrdinalIgnoreCase)
                && host != "127.0.0.1";
        }

        private static double TicksToMs(long ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }

        private sealed class ServerTarget
        {
            public ServerTarget(string host, int port)
            {
                Host = host;
                Port = port;
            }

            public string Host { get; }

            public int Port { get; }
        }

        private struct NetworkResult
        {
            public long? Milliseconds;
            public string Method;

            public static NetworkResult Measured(long ms, string method) =>
                new NetworkResult { Milliseconds = ms, Method = method };

            public static NetworkResult Failed(string reason) =>
                new NetworkResult { Milliseconds = null, Method = reason };
        }

        private struct BridgeSnapshot
        {
            public BridgeSnapshot(long calls, double totalMs, double maxMs)
            {
                Calls = calls;
                TotalMs = totalMs;
                MaxMs = maxMs;
            }

            public long Calls { get; }

            public double TotalMs { get; }

            public double MaxMs { get; }
        }

        /// <summary>
        /// Measures how long a posted message waits for the shared UI thread,
        /// which also hosts the ActiveX Flash control. One sample is in flight
        /// at a time and the history is a fixed-size ring.
        /// </summary>
        internal static class UiThreadLagSampler
        {
            private const int IntervalMilliseconds = 250;
            private const int Capacity = 64;
            private static readonly TimeSpan Window = TimeSpan.FromSeconds(10);
            private static readonly object sync = new object();
            private static readonly double[] lagMs = new double[Capacity];
            private static readonly DateTime[] takenUtc = new DateTime[Capacity];
            private static int next;
            private static int count;
            private static int sampleInFlight;
            private static Timer timer;

            internal struct Snapshot
            {
                public int Samples;
                public double AverageMs;
                public double MaxMs;
            }

            public static void Start()
            {
                lock (sync)
                {
                    if (timer != null)
                        return;
                    count = 0;
                    next = 0;
                    timer = new Timer(_ => PostSample(), null, IntervalMilliseconds, IntervalMilliseconds);
                }
            }

            public static void Stop()
            {
                lock (sync)
                {
                    timer?.Dispose();
                    timer = null;
                }
            }

            public static Snapshot GetRecent()
            {
                DateTime cutoff = DateTime.UtcNow - Window;
                Snapshot snapshot = new Snapshot();
                double sum = 0;
                lock (sync)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (takenUtc[i] < cutoff)
                            continue;
                        snapshot.Samples++;
                        sum += lagMs[i];
                        if (lagMs[i] > snapshot.MaxMs)
                            snapshot.MaxMs = lagMs[i];
                    }
                }
                if (snapshot.Samples > 0)
                    snapshot.AverageMs = sum / snapshot.Samples;
                return snapshot;
            }

            private static void PostSample()
            {
                Root root = Root.Instance;
                if (root == null || root.IsDisposed || !root.IsHandleCreated)
                    return;
                if (Interlocked.CompareExchange(ref sampleInFlight, 1, 0) != 0)
                    return;

                long posted = Stopwatch.GetTimestamp();
                try
                {
                    root.BeginInvoke((Action)delegate
                    {
                        Record(TicksToMs(Stopwatch.GetTimestamp() - posted));
                        Interlocked.Exchange(ref sampleInFlight, 0);
                    });
                }
                catch (InvalidOperationException)
                {
                    Interlocked.Exchange(ref sampleInFlight, 0);
                }
            }

            private static void Record(double ms)
            {
                lock (sync)
                {
                    lagMs[next] = ms;
                    takenUtc[next] = DateTime.UtcNow;
                    next = (next + 1) % Capacity;
                    if (count < Capacity)
                        count++;
                }
            }
        }
    }
}
