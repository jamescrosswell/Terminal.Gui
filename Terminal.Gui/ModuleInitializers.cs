using System.Runtime.CompilerServices;
using Terminal.Gui.Configuration;

#pragma warning disable CS0618 // Obsolete - ConfigurationManager still used internally during transition

namespace Terminal.Gui;

/// <summary>
///     Contains module initializers that run when the Terminal.Gui assembly is loaded.
/// </summary>
internal static class ModuleInitializers
{
    /// <summary>
    /// Initializes the ConfigurationManager when the Terminal.Gui assembly is loaded.
    /// Ensures configuration properties are loaded deterministically before any part
    /// of the library is used.
    /// </summary>
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void InitializeConfigurationManager ()
    {
        // Initialize ConfigurationManager to ensure all configuration properties
        // are loaded deterministically
        ConfigurationManager.Initialize ();

        // Note: MEC-based settings (TuiConfigurationBuilder) are NOT initialized here.
        // They are lazily initialized on first access to avoid filesystem/environment
        // access at module-initializer time. Application.Init() is the proper place
        // to trigger MEC configuration loading.
    }
}

#pragma warning restore CS0618
