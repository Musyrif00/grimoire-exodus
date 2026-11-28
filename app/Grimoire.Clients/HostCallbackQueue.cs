using Grimoire.Networking;
using Grimoire.Tools;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace Grimoire.Clients
{
    /// <summary>
    /// Ordered, bounded queue of game-to-host callbacks shared by the Ruffle
    /// bridges. Callbacks arrive on a bridge reader thread and are delivered
    /// on the owning UI thread in arrival order, in short slices, inside the
    /// owning client session. A blocked bridge call never drains it because
    /// bridge calls wait without pumping messages.
    /// </summary>
    internal sealed class HostCallbackQueue
    {
        internal const int MaximumQueuedHostCallbacks = 4096;
        internal const int MaximumCallbacksPerDrain = 32;
        internal const int CallbackDrainTimeSliceMilliseconds = 8;

        private readonly Func<Control> dispatcherSource;
        private readonly Func<ClientSession> sessionSource;
        private readonly Action<string, object[]> raiseFlashCall;
        private readonly Action<Exception, string> reportFailure;
        private readonly object callbackSync = new object();
        private readonly Queue<QueuedHostCallback> callbackQueue = new Queue<QueuedHostCallback>();
        private bool callbackDrainRunning;
        private bool callbackDrainScheduled;
        private volatile bool closed;

        /// <param name="dispatcherSource">The control whose UI thread runs callbacks.</param>
        /// <param name="sessionSource">The owning session, or null before binding.</param>
        /// <param name="raiseFlashCall">Raises the owning bridge's FlashCall event.</param>
        /// <param name="reportFailure">Reports a handler failure through the bridge.</param>
        internal HostCallbackQueue(
            Func<Control> dispatcherSource,
            Func<ClientSession> sessionSource,
            Action<string, object[]> raiseFlashCall,
            Action<Exception, string> reportFailure)
        {
            this.dispatcherSource = dispatcherSource ?? throw new ArgumentNullException(nameof(dispatcherSource));
            this.sessionSource = sessionSource ?? throw new ArgumentNullException(nameof(sessionSource));
            this.raiseFlashCall = raiseFlashCall ?? throw new ArgumentNullException(nameof(raiseFlashCall));
            this.reportFailure = reportFailure ?? throw new ArgumentNullException(nameof(reportFailure));
        }

        internal int Count
        {
            get
            {
                lock (callbackSync)
                    return callbackQueue.Count;
            }
        }

        /// <summary>
        /// Appends one callback. Thread-safe. Throws when the bounded queue is
        /// full so the caller reports the dropped callback.
        /// </summary>
        internal void Enqueue(string function, string firstArgument, object[] arguments)
        {
            lock (callbackSync)
            {
                if (closed)
                    return;
                if (callbackQueue.Count >= MaximumQueuedHostCallbacks)
                    throw new InvalidOperationException("Ruffle produced callbacks faster than Grimoire could safely process them.");

                callbackQueue.Enqueue(new QueuedHostCallback(function, firstArgument, arguments));
            }

            ScheduleDrain();
        }

        internal void ScheduleDrain(bool yieldToMessageLoop = false)
        {
            lock (callbackSync)
            {
                if (closed || callbackQueue.Count == 0 || callbackDrainScheduled)
                    return;
                callbackDrainScheduled = true;
            }

            Control dispatcher = dispatcherSource();
            if (dispatcher == null || !dispatcher.IsHandleCreated || dispatcher.IsDisposed)
            {
                Clear();
                return;
            }

            try
            {
                // Callbacks arrive on a bridge reader thread. Packet handlers
                // run on the UI thread and may synchronously call back into
                // ActionScript, so one ordered drain is posted; it never runs
                // inside a blocked bridge call because those calls wait
                // without pumping messages.
                if (!yieldToMessageLoop)
                {
                    dispatcher.BeginInvoke(new Action(DrainHostCallbacks));
                    return;
                }

                // Posting another BeginInvoke while WinForms is already draining
                // posted callbacks can keep Application.DoEvents/message dispatch
                // inside the same work chain. Delay the continuation by one tick
                // so paint, input, and synchronous Control.Invoke work can run.
                Task.Delay(1).ContinueWith(
                    delegate
                    {
                        if (closed)
                            return;
                        try
                        {
                            dispatcher.BeginInvoke(new Action(DrainHostCallbacks));
                        }
                        catch (InvalidOperationException)
                        {
                            Clear();
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            catch (InvalidOperationException)
            {
                Clear();
            }
        }

        /// <summary>Drops every queued callback; the queue stays usable.</summary>
        internal void Clear()
        {
            lock (callbackSync)
            {
                callbackQueue.Clear();
                callbackDrainScheduled = false;
            }
        }

        /// <summary>Drops every queued callback and refuses new ones.</summary>
        internal void Close()
        {
            lock (callbackSync)
            {
                closed = true;
                callbackQueue.Clear();
                callbackDrainScheduled = false;
            }
        }

        private void DrainHostCallbacks()
        {
            lock (callbackSync)
                callbackDrainScheduled = false;
            // A handler that pumps messages itself (for example through
            // Application.DoEvents) must not start a second, nested drain;
            // the outer drain keeps going until the queue is empty or it
            // yields, so nothing is lost and order is preserved.
            if (callbackDrainRunning)
                return;
            callbackDrainRunning = true;
            try
            {
                DrainHostCallbackSlice();
            }
            finally
            {
                callbackDrainRunning = false;
            }
        }

        private void DrainHostCallbackSlice()
        {
            Stopwatch timeSlice = Stopwatch.StartNew();
            int processed = 0;
            while (true)
            {
                QueuedHostCallback callback;
                lock (callbackSync)
                {
                    if (closed || callbackQueue.Count == 0)
                    {
                        callbackQueue.Clear();
                        return;
                    }
                    callback = callbackQueue.Dequeue();
                }

                ClientSession session = sessionSource();
                IDisposable scope = session == null ? null : ClientSessionContext.Push(session);
                long started = PingDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;
                try
                {
                    raiseFlashCall(callback.Function, callback.Arguments);
                    Flash.NotifyFlashCall(null, callback.Function, callback.Arguments);
                    Proxy.Instance?.LogPackets(callback.Function, callback.FirstArgument);
                }
                catch (Exception exception)
                {
                    reportFailure(exception, callback.Function);
                }
                finally
                {
                    if (started != 0)
                        session?.PacketDispatcher?.Diagnostics?.RecordBridgeCall(Stopwatch.GetTimestamp() - started);
                    scope?.Dispose();
                }

                processed++;
                if (processed >= MaximumCallbacksPerDrain
                    || timeSlice.ElapsedMilliseconds >= CallbackDrainTimeSliceMilliseconds)
                {
                    // Login and room transitions can enqueue hundreds of packets
                    // at once. Yield between bounded slices so WinForms can paint
                    // and synchronous game/options calls can run without changing
                    // callback order or moving packet handlers off the UI thread.
                    ScheduleDrain(true);
                    return;
                }
            }
        }

        private sealed class QueuedHostCallback
        {
            public QueuedHostCallback(string function, string firstArgument, object[] arguments)
            {
                Function = function;
                FirstArgument = firstArgument;
                Arguments = arguments ?? Array.Empty<object>();
            }

            public string Function { get; }

            public string FirstArgument { get; }

            public object[] Arguments { get; }
        }
    }
}
