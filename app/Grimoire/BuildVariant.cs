namespace Grimoire
{
    /// <summary>
    /// Identifies which desktop build this executable is. <c>exodus.ps1 -Variant Ruffle</c>
    /// passes <c>/p:GrimoireEngineVariant=NativeRuffle</c>, which defines
    /// <c>GRIMOIRE_NATIVE_RUFFLE</c> and produces <c>Grimoire Exodus Ruffle.exe</c>.
    /// This is the only conditional compilation for the variant: other code branches
    /// on the constant so that both builds compile every code path.
    /// </summary>
    internal static class BuildVariant
    {
#if GRIMOIRE_NATIVE_RUFFLE
        /// <summary>True in the native Ruffle build (no Flash.ocx, out-of-process engine).</summary>
        internal const bool NativeRuffle = true;
#else
        /// <summary>True in the native Ruffle build (no Flash.ocx, out-of-process engine).</summary>
        internal const bool NativeRuffle = false;
#endif

        /// <summary>
        /// <see cref="NativeRuffle"/> for ordinary branches. Reading the constant through a
        /// property keeps the other build's branch free of unreachable-code warnings.
        /// </summary>
        internal static bool IsNativeRuffle => NativeRuffle;

        /// <summary>The product name shown in the main window title and tray tooltip.</summary>
        internal static string ProductName => NativeRuffle ? "Grimoire Exodus Ruffle" : "Grimoire Exodus";

        /// <summary>Shown wherever the Flash build shows update status or an update action.</summary>
        internal const string UpdatesUnavailableMessage = "Updates are not available for the Ruffle build yet.";
    }
}
