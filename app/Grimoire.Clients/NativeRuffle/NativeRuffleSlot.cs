using Grimoire.Utils;
using System;
using System.Globalization;
using System.IO;

namespace Grimoire.Clients.NativeRuffle
{
    /// <summary>
    /// Engine-owned storage for one client: Slots\slot-NN\{client.swf,
    /// config\, cache\, saves\} under the native Ruffle data root, held by
    /// slot.lock for the session lifetime. When another process holds the
    /// slot, a throwaway Sessions\&lt;guid&gt;\ is used and deleted on dispose.
    /// </summary>
    internal sealed class NativeRuffleSlot : IDisposable
    {
        internal const int MaximumSlot = 63;
        internal const string SlotsDirectoryName = "Slots";
        internal const string SessionsDirectoryName = "Sessions";
        internal const string LockFileName = "slot.lock";
        internal const string MovieFileName = "client.swf";
        internal const string PreferencesFileName = "preferences.toml";

        private const int ErrorSharingViolation = 32;
        private const int ErrorLockViolation = 33;

        private readonly string root;
        private FileStream slotLock;
        private bool disposed;

        private NativeRuffleSlot(string root, string directory, bool isTemporary, FileStream slotLock)
        {
            this.root = root;
            Directory = directory;
            IsTemporary = isTemporary;
            this.slotLock = slotLock;
            ConfigDirectory = Path.Combine(directory, "config");
            CacheDirectory = Path.Combine(directory, "cache");
            SavesDirectory = Path.Combine(directory, "saves");
            MoviePath = Path.Combine(directory, MovieFileName);
        }

        internal string Directory { get; }

        internal bool IsTemporary { get; }

        internal string ConfigDirectory { get; }

        internal string CacheDirectory { get; }

        internal string SavesDirectory { get; }

        internal string MoviePath { get; }

        internal static NativeRuffleSlot Acquire(string dataRoot, int storageSlot)
        {
            if (string.IsNullOrWhiteSpace(dataRoot))
                throw new ArgumentException("A data directory is required.", nameof(dataRoot));
            string root = Path.GetFullPath(dataRoot);
            int slotNumber = Math.Max(0, Math.Min(MaximumSlot, storageSlot));
            string slotDirectory = Path.Combine(
                root,
                SlotsDirectoryName,
                "slot-" + slotNumber.ToString("00", CultureInfo.InvariantCulture));
            System.IO.Directory.CreateDirectory(slotDirectory);

            NativeRuffleSlot slot;
            FileStream lockStream = TryLock(Path.Combine(slotDirectory, LockFileName));
            if (lockStream != null)
            {
                slot = new NativeRuffleSlot(root, slotDirectory, false, lockStream);
            }
            else
            {
                // Another client (or a second Ruffle-build process) owns the
                // slot; its engine state must not be shared.
                string sessionDirectory = Path.Combine(root, SessionsDirectoryName, Guid.NewGuid().ToString("N"));
                System.IO.Directory.CreateDirectory(sessionDirectory);
                slot = new NativeRuffleSlot(root, sessionDirectory, true, null);
            }

            try
            {
                System.IO.Directory.CreateDirectory(slot.ConfigDirectory);
                System.IO.Directory.CreateDirectory(slot.CacheDirectory);
                System.IO.Directory.CreateDirectory(slot.SavesDirectory);
                return slot;
            }
            catch
            {
                slot.Dispose();
                throw;
            }
        }

        private static FileStream TryLock(string path)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException exception)
            {
                int error = exception.HResult & 0xFFFF;
                if (error == ErrorSharingViolation || error == ErrorLockViolation)
                    return null;
                throw;
            }
        }

        internal void WriteMovie(byte[] swf)
        {
            AtomicFile.WriteAllBytes(MoviePath, swf);
        }

        /// <summary>
        /// Keeps the engine from downloading and loading the OpenH264 DLL,
        /// which it otherwise does on the first player.
        /// </summary>
        internal void WritePreferences()
        {
            AtomicFile.WriteAllLines(
                Path.Combine(ConfigDirectory, PreferencesFileName),
                new[] { "enable_openh264 = false" });
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            slotLock?.Dispose();
            slotLock = null;
            if (IsTemporary)
                TryDeleteTemporaryDirectory();
        }

        private void TryDeleteTemporaryDirectory()
        {
            try
            {
                // Bounded to <root>\Sessions\<guid>; nothing else is removed.
                string sessionsRoot = Path.Combine(root, SessionsDirectoryName)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string target = Path.GetFullPath(Directory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (!string.Equals(Path.GetDirectoryName(target), sessionsRoot, StringComparison.OrdinalIgnoreCase)
                    || !Guid.TryParseExact(Path.GetFileName(target), "N", out Guid ignored))
                {
                    return;
                }
                if (System.IO.Directory.Exists(target))
                    System.IO.Directory.Delete(target, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
