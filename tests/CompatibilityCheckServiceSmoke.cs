using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Grimoire.Utils
{
    internal static class CompatibilityCheckServiceSmoke
    {
        private static readonly string[] RequiredFiles =
        {
            "Grimoire.Updater.exe",
            "Flash.ocx",
            "grimoire-exodus.swf",
            "AxInterop.ShockwaveFlashObjects.dll",
            "Interop.ShockwaveFlashObjects.dll",
            "DarkUI.dll"
        };

        private static readonly string[] NativeRuffleRequiredFiles =
        {
            "Grimoire.Updater.exe",
            "grimoire-exodus.swf",
            @"RuffleNative\grimcodex-engine.exe",
            @"RuffleNative\LICENSE",
            @"RuffleNative\LICENSE-RUFFLE.md",
            @"RuffleNative\SOURCE.txt",
            "AxInterop.ShockwaveFlashObjects.dll",
            "Interop.ShockwaveFlashObjects.dll",
            "DarkUI.dll"
        };

        public static int Main(string[] args)
        {
            string root = Path.Combine(
                Path.GetTempPath(),
                "grimoire-compatibility-test-" + Guid.NewGuid().ToString("N"));
            string applicationDirectory = Path.Combine(root, "app");
            string dataDirectory = Path.Combine(root, "data");
            string logsDirectory = Path.Combine(dataDirectory, "Logs");
            string updatesDirectory = Path.Combine(dataDirectory, "Updates");

            try
            {
                Directory.CreateDirectory(applicationDirectory);
                Directory.CreateDirectory(dataDirectory);

                List<CompatibilityCheckResult> pending =
                    CompatibilityCheckService.CreatePendingChecks();
                Assert(pending.Count == 11, "The Doctor must expose every planned check while pending.");
                Assert(
                    pending.Select(check => check.Id).Distinct(StringComparer.Ordinal).Count() == pending.Count,
                    "Check identifiers must be unique.");

                CompatibilityCheckContext context = new CompatibilityCheckContext
                {
                    ApplicationDirectory = applicationDirectory,
                    DataDirectory = dataDirectory,
                    LogsDirectory = logsDirectory,
                    UpdatesDirectory = updatesDirectory,
                    ApplicationVersion = "1.4.0.0",
                    ClientState = "Faulted",
                    GameReady = false,
                    GameLoadProgress = 0,
                    OpenClientCount = 1,
                    MultiClientEnabled = true,
                    GameEngine = "Ruffle",
                    GameEngineAvailabilityError = "The verified Ruffle runtime is unavailable.",
                    RenderingProfile = "Gpu",
                    WorkingSetBytes = 128L * 1024L * 1024L
                };

                List<CompatibilityCheckResult> failed =
                    CompatibilityCheckService.RunLocalChecks(context);
                AssertStatus(failed, "required-files", CompatibilityCheckStatus.Fail);
                AssertStatus(failed, "flash-runtime", CompatibilityCheckStatus.Fail);
                AssertStatus(failed, "writable-data", CompatibilityCheckStatus.Pass);
                AssertStatus(failed, "client-initialization", CompatibilityCheckStatus.Fail);
                AssertStatus(failed, "experimental-settings", CompatibilityCheckStatus.Warning);
                AssertNoProbeFiles(dataDirectory);

                string failedReport = CompatibilityCheckService.BuildReport(
                    context.ApplicationVersion,
                    failed);
                AssertPrivacySafe(failedReport, root);
                Assert(
                    failedReport.IndexOf("[FAIL] Required application files", StringComparison.Ordinal) >= 0,
                    "The copyable report must include failed checks.");

                foreach (string fileName in RequiredFiles)
                    File.WriteAllBytes(Path.Combine(applicationDirectory, fileName), new byte[] { 1 });

                context.ClientState = "Ready";
                context.GameReady = true;
                context.GameLoadProgress = 100;
                context.MultiClientEnabled = false;
                context.GameEngine = "FlashActiveX";
                context.GameEngineAvailabilityError = null;
                context.RenderingProfile = "Automatic";

                List<CompatibilityCheckResult> passing =
                    CompatibilityCheckService.RunLocalChecks(context);
                AssertStatus(passing, "required-files", CompatibilityCheckStatus.Pass);
                AssertStatus(passing, "flash-runtime", CompatibilityCheckStatus.Pass);
                AssertStatus(passing, "client-initialization", CompatibilityCheckStatus.Pass);
                AssertStatus(passing, "experimental-settings", CompatibilityCheckStatus.Pass);
                AssertNoProbeFiles(dataDirectory);
                AssertPrivacySafe(
                    CompatibilityCheckService.BuildReport(context.ApplicationVersion, passing),
                    root);

                VerifyNativeRuffleBuild(applicationDirectory, dataDirectory, root);
                if (args.Length > 0 && !string.IsNullOrWhiteSpace(args[0]))
                    VerifyNativeRuffleOutput(Path.GetFullPath(args[0]), context);

                Console.WriteLine("Compatibility check service validation passed.");
                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine(exception);
                return 1;
            }
            finally
            {
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        // Ruffle build: Flash.ocx is not required, the Flash runtime check is
        // replaced by the native-engine check in the same slot, and the shared
        // engine/rendering preferences are not reported as experimental.
        private static void VerifyNativeRuffleBuild(string flashApplicationDirectory, string dataDirectory, string privateRoot)
        {
            List<CompatibilityCheckResult> pending = CompatibilityCheckService.CreatePendingChecks(true);
            Assert(pending.Count == 11, "The Ruffle build must expose the same number of checks while pending.");
            Assert(pending[4].Id == "native-engine", "The native-engine check must replace the Flash runtime check in place.");
            Assert(pending.All(check => check.Id != "flash-runtime"), "The Ruffle build must not list the Flash runtime check.");

            string applicationDirectory = Path.Combine(Path.GetDirectoryName(flashApplicationDirectory), "ruffle-app");
            Directory.CreateDirectory(applicationDirectory);
            CompatibilityCheckContext context = new CompatibilityCheckContext
            {
                ApplicationDirectory = applicationDirectory,
                DataDirectory = dataDirectory,
                LogsDirectory = Path.Combine(dataDirectory, "Logs"),
                UpdatesDirectory = Path.Combine(dataDirectory, "Updates"),
                ApplicationVersion = "1.8.0.0",
                ClientState = "Ready",
                GameReady = true,
                GameLoadProgress = 100,
                OpenClientCount = 1,
                MultiClientEnabled = false,
                GameEngine = "Ruffle",
                GameEngineAvailabilityError = "The verified Ruffle runtime is unavailable.",
                RenderingProfile = "Gpu",
                WorkingSetBytes = 128L * 1024L * 1024L,
                NativeRuffleBuild = true,
                NativeEngineVerified = false
            };

            List<CompatibilityCheckResult> failed = CompatibilityCheckService.RunLocalChecks(context);
            Assert(failed.All(check => check.Id != "flash-runtime"), "The Ruffle build ran the Flash runtime check.");
            AssertStatus(failed, "required-files", CompatibilityCheckStatus.Fail);
            AssertStatus(failed, "native-engine", CompatibilityCheckStatus.Fail);
            AssertStatus(failed, "experimental-settings", CompatibilityCheckStatus.Pass);
            Assert(failed[4].Id == "native-engine", "The native-engine check must stay in the Flash runtime position.");
            string failedReport = CompatibilityCheckService.BuildReport(context.ApplicationVersion, failed);
            AssertPrivacySafe(failedReport, privateRoot);
            Assert(failedReport.IndexOf("Flash.ocx", StringComparison.OrdinalIgnoreCase) < 0,
                "The Ruffle build must not require or mention Flash.ocx.");
            Assert(failedReport.IndexOf("[FAIL] Native Ruffle engine", StringComparison.Ordinal) >= 0,
                "The report must include the failed native-engine check.");

            foreach (string fileName in NativeRuffleRequiredFiles)
            {
                string path = Path.Combine(applicationDirectory, fileName);
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllBytes(path, new byte[] { 1 });
            }
            context.NativeEngineVerified = true;
            context.MultiClientEnabled = true;
            List<CompatibilityCheckResult> passing = CompatibilityCheckService.RunLocalChecks(context);
            AssertStatus(passing, "required-files", CompatibilityCheckStatus.Pass);
            AssertStatus(passing, "native-engine", CompatibilityCheckStatus.Pass);
            AssertStatus(passing, "experimental-settings", CompatibilityCheckStatus.Warning);
            string passingReport = CompatibilityCheckService.BuildReport(context.ApplicationVersion, passing);
            AssertPrivacySafe(passingReport, privateRoot);
            Assert(passingReport.IndexOf("GPU", StringComparison.OrdinalIgnoreCase) < 0
                    && passingReport.IndexOf("Ruffle engine and", StringComparison.Ordinal) < 0,
                "The Ruffle build reported Flash-only engine or rendering preferences.");
        }

        // Runs from the variant build output: the required-file list must match
        // what the Ruffle build actually stages.
        private static void VerifyNativeRuffleOutput(string outputDirectory, CompatibilityCheckContext template)
        {
            Assert(Directory.Exists(outputDirectory), "The Ruffle build output directory was not found.");
            CompatibilityCheckContext context = new CompatibilityCheckContext
            {
                ApplicationDirectory = outputDirectory,
                DataDirectory = template.DataDirectory,
                LogsDirectory = template.LogsDirectory,
                UpdatesDirectory = template.UpdatesDirectory,
                ApplicationVersion = template.ApplicationVersion,
                ClientState = "Ready",
                GameReady = true,
                GameLoadProgress = 100,
                OpenClientCount = 1,
                NativeRuffleBuild = true,
                NativeEngineVerified = true
            };
            List<CompatibilityCheckResult> checks = CompatibilityCheckService.RunLocalChecks(context);
            CompatibilityCheckResult files = checks.First(check => check.Id == "required-files");
            Assert(files.Status == CompatibilityCheckStatus.Pass,
                "The Ruffle build output is missing required files: " + files.Message);
            Assert(!File.Exists(Path.Combine(outputDirectory, "Flash.ocx")), "The Ruffle build output contains Flash.ocx.");
            AssertPrivacySafe(CompatibilityCheckService.BuildReport(context.ApplicationVersion, checks), outputDirectory);
            Console.WriteLine("PASS: the Ruffle build output satisfies the variant required-file check.");
        }

        private static void AssertStatus(
            IEnumerable<CompatibilityCheckResult> checks,
            string id,
            string expectedStatus)
        {
            CompatibilityCheckResult result = checks.FirstOrDefault(check => check.Id == id);
            Assert(result != null, "Missing check: " + id);
            Assert(
                string.Equals(result.Status, expectedStatus, StringComparison.Ordinal),
                id + " returned " + result.Status + " instead of " + expectedStatus + ".");
        }

        private static void AssertNoProbeFiles(string dataDirectory)
        {
            string[] probes = Directory.Exists(dataDirectory)
                ? Directory.GetFiles(dataDirectory, ".grimoire-doctor-*.tmp", SearchOption.AllDirectories)
                : new string[0];
            Assert(probes.Length == 0, "Writable-folder probes must always be removed.");
        }

        private static void AssertPrivacySafe(string report, string privateRoot)
        {
            Assert(!string.IsNullOrWhiteSpace(report), "The copyable report must not be empty.");
            Assert(
                report.IndexOf(privateRoot, StringComparison.OrdinalIgnoreCase) < 0,
                "The report exposed a local path.");
            Assert(
                string.IsNullOrWhiteSpace(Environment.UserName)
                    || report.IndexOf(Environment.UserName, StringComparison.OrdinalIgnoreCase) < 0,
                "The report exposed the local username.");
            Assert(
                string.IsNullOrWhiteSpace(Environment.MachineName)
                    || report.IndexOf(Environment.MachineName, StringComparison.OrdinalIgnoreCase) < 0,
                "The report exposed the machine name.");
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
                throw new InvalidOperationException(message);
        }
    }
}
