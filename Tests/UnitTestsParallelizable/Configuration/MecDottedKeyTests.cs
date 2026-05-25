// Copilot - Claude Opus 4.6
// Tests that verify MEC JSON provider behavior with dotted keys

using Microsoft.Extensions.Configuration;
using Terminal.Gui.Configuration;

namespace ConfigurationTests;

/// <summary>
///     Tests verifying that flat dotted keys (as used in config.json) are properly handled
///     by the TuiConfigurationBuilder.
/// </summary>
[Collection ("StaticSettingsTests")]
public class MecDottedKeyTests
{
    /// <summary>
    ///     Verifies that MEC JSON provider does NOT interpret dots as section separators.
    ///     This is the reason we need BindFlatDottedKeys in TuiConfigurationBuilder.
    /// </summary>
    [Fact]
    public void JsonProvider_DotInKey_DoesNotCreateSection ()
    {
        string json = """{ "Driver.Force16Colors": true }""";

        IConfiguration config = new ConfigurationBuilder ()
                                .AddTuiRuntimeConfig (json)
                                .Build ();

        // MEC JSON provider stores "Driver.Force16Colors" as a literal key, not a section path
        IConfigurationSection section = config.GetSection ("Driver");
        Assert.False (section.Exists (), "MEC JSON does not auto-split dotted keys into sections");
    }

    /// <summary>
    ///     Verifies our BindFlatDottedKeys workaround works via ApplyToStaticFacades.
    /// </summary>
    [Fact]
    public void ApplyToStaticFacades_HandlesFlatDottedKeys ()
    {
        // Save originals
        DriverSettings original = DriverSettings.Defaults;

        try
        {
            TuiConfigurationBuilder builder = new ();
            builder.RuntimeConfig = """{ "Driver.Force16Colors": true }""";
            builder.ApplyToStaticFacades ();

            Assert.True (DriverSettings.Defaults.Force16Colors);
        }
        finally
        {
            DriverSettings.Defaults = original;
        }
    }
}
