using Grimoire.Clients;
using Grimoire.Game;
using Grimoire.Utils;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Grimoire.Botting
{
    /// <summary>
    /// User-editable skill rotation for the standalone auto attack bar. It is
    /// stored as plain JSON in the per-user data directory and is independent
    /// of GBot files and bot configurations.
    /// </summary>
    public sealed class AutoAttackProfile
    {
        public const int MinSkillIndex = 0;
        public const int MaxSkillIndex = 5;
        public const int MaxSteps = 16;
        public const int MinDelayMs = 50;
        public const int MaxDelayMs = 5000;
        public const int DefaultDelayMs = 200;

        public List<int> Sequence { get; set; } = new List<int> { 1, 2, 3, 4 };

        /// <summary>Pause after each cast, in milliseconds.</summary>
        public int DelayMs { get; set; } = DefaultDelayMs;

        /// <summary>Select the first living monster in the cell when there is no target.</summary>
        public bool AutoTarget { get; set; } = true;

        /// <summary>
        /// Cast each step immediately instead of waiting for its cooldown. A
        /// skill that is not ready is ignored by the game and the rotation
        /// moves on to the next step.
        /// </summary>
        public bool SkipCooldownWait { get; set; }

        public AutoAttackProfile Clone()
        {
            return new AutoAttackProfile
            {
                Sequence = new List<int>(Sequence ?? new List<int>()),
                DelayMs = DelayMs,
                AutoTarget = AutoTarget,
                SkipCooldownWait = SkipCooldownWait
            };
        }

        public void Normalize()
        {
            Sequence = (Sequence ?? new List<int>())
                .Where(index => index >= MinSkillIndex && index <= MaxSkillIndex)
                .Take(MaxSteps)
                .ToList();
            DelayMs = Math.Max(MinDelayMs, Math.Min(MaxDelayMs, DelayMs));
        }

        public static AutoAttackProfile Load()
        {
            try
            {
                string path = AppPaths.AutoAttackFile;
                if (File.Exists(path))
                {
                    AutoAttackProfile loaded = JsonConvert.DeserializeObject<AutoAttackProfile>(
                        File.ReadAllText(path),
                        new JsonSerializerSettings
                        {
                            TypeNameHandling = TypeNameHandling.None,
                            // Replace the default sequence instead of appending
                            // the saved steps to it.
                            ObjectCreationHandling = ObjectCreationHandling.Replace
                        });
                    if (loaded != null)
                    {
                        loaded.Normalize();
                        return loaded;
                    }
                }
            }
            catch (Exception)
            {
                // A damaged or unreadable profile falls back to defaults; the
                // next save replaces it atomically.
            }
            return new AutoAttackProfile();
        }

        public void Save()
        {
            Normalize();
            string json = JsonConvert.SerializeObject(this, Formatting.Indented);
            AtomicFile.WriteAllLines(AppPaths.AutoAttackFile, new[] { json });
        }
    }

    /// <summary>
    /// Runs one profile's skill rotation against one client session. Each run
    /// owns a snapshot of the profile and its own cancellation, and yields to
    /// that session's bot whenever a bot is running.
    /// </summary>
    public sealed class AutoAttackRunner : IDisposable
    {
        private const int MaxCooldownWaitMs = 15000;
        private const int IdlePollMs = 500;
        private const int ErrorBackoffMs = 1000;

        private readonly ClientSession session;
        private readonly object sync = new object();
        private CancellationTokenSource runCancellation;
        private string status = "Off";

        public AutoAttackRunner(ClientSession session)
        {
            this.session = session ?? throw new ArgumentNullException(nameof(session));
        }

        public ClientSession Session => session;

        public bool IsRunning
        {
            get
            {
                lock (sync)
                    return runCancellation != null;
            }
        }

        public string Status => status;

        /// <summary>Raised on a background thread when <see cref="Status"/> changes.</summary>
        public event EventHandler StatusChanged;

        public bool Start(AutoAttackProfile profile)
        {
            if (profile == null)
                throw new ArgumentNullException(nameof(profile));

            AutoAttackProfile snapshot = profile.Clone();
            snapshot.Normalize();
            if (snapshot.Sequence.Count == 0 || session.IsDisposed)
                return false;

            CancellationTokenSource cancellation;
            lock (sync)
            {
                if (runCancellation != null)
                    return false;
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(session.LifetimeToken);
                runCancellation = cancellation;
            }

            SetStatus("Starting");
            Task.Run(() => RunAsync(snapshot, cancellation));
            return true;
        }

        public void Stop()
        {
            CancellationTokenSource cancellation;
            lock (sync)
            {
                cancellation = runCancellation;
                runCancellation = null;
            }
            if (cancellation == null)
                return;

            try
            {
                cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The loop already finished and released its token source.
            }
            SetStatus("Off");
        }

        public void Dispose()
        {
            Stop();
            StatusChanged = null;
        }

        private async Task RunAsync(AutoAttackProfile profile, CancellationTokenSource cancellation)
        {
            CancellationToken token = cancellation.Token;
            int step = 0;
            try
            {
                using (ClientSessionContext.Push(session))
                {
                    while (!token.IsCancellationRequested && !session.IsDisposed)
                    {
                        try
                        {
                            if (session.BotEngine != null && session.BotEngine.IsRunning)
                            {
                                SetRunStatus(token, "Paused: bot running");
                                await Task.Delay(IdlePollMs, token).ConfigureAwait(false);
                                continue;
                            }

                            if (!Player.IsLoggedIn || !Player.IsAlive)
                            {
                                SetRunStatus(token, Player.IsLoggedIn ? "Waiting: dead" : "Waiting: not logged in");
                                await Task.Delay(IdlePollMs, token).ConfigureAwait(false);
                                continue;
                            }

                            if (!Player.HasTarget)
                            {
                                if (profile.AutoTarget)
                                    Player.AttackMonster("*");
                                if (!Player.HasTarget)
                                {
                                    SetRunStatus(token, "Waiting for a target");
                                    await Task.Delay(IdlePollMs, token).ConfigureAwait(false);
                                    continue;
                                }
                            }

                            string index = profile.Sequence[step].ToString(System.Globalization.CultureInfo.InvariantCulture);
                            if (!profile.SkipCooldownWait)
                            {
                                int cooldown = Math.Max(0, Math.Min(MaxCooldownWaitMs, Player.SkillAvailable(index)));
                                if (cooldown > 0)
                                    await Task.Delay(cooldown, token).ConfigureAwait(false);
                            }

                            if (!Player.HasTarget)
                                continue;

                            SetRunStatus(token, "Step " + (step + 1) + "/" + profile.Sequence.Count + " · skill " + index);
                            Player.UseSkill(index);
                            step = (step + 1) % profile.Sequence.Count;
                            await Task.Delay(profile.DelayMs, token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            break;
                        }
                        catch (Exception) when (!token.IsCancellationRequested && !session.IsDisposed)
                        {
                            // Bridge calls can fail briefly during room changes
                            // or reloads. Back off and keep the rotation alive.
                            SetRunStatus(token, "Waiting for the game");
                            await Task.Delay(ErrorBackoffMs, token).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                bool wasCurrent;
                lock (sync)
                {
                    wasCurrent = ReferenceEquals(runCancellation, cancellation);
                    if (wasCurrent)
                        runCancellation = null;
                }
                cancellation.Dispose();
                if (wasCurrent)
                    SetStatus("Off");
            }
        }

        private void SetRunStatus(CancellationToken token, string value)
        {
            // A cancelled loop must not overwrite the "Off" state that Stop set.
            if (!token.IsCancellationRequested)
                SetStatus(value);
        }

        private void SetStatus(string value)
        {
            if (string.Equals(status, value, StringComparison.Ordinal))
                return;
            status = value;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
