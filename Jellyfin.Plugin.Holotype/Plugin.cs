using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Plugin.Holotype.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Holotype;

/// <summary>
/// Identifies movies, series and episodes by a fingerprint of the media file
/// instead of by its name.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>The name shown for this plugin's metadata readers.</summary>
    public const string ProviderName = "Holotype";

    /// <summary>The settings file of the plugin under its former name, Hash Matcher.</summary>
    internal const string FormerConfigurationFileName = "Jellyfin.Plugin.HashMatcher.xml";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        KeepFormerConfiguration(ConfigurationFilePath);
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => ProviderName;

    public override Guid Id => Guid.Parse("7c1a2f6e-4b0d-4e39-9a53-6c2f8d1b0e47");

    public override string Description =>
        "Matches movies, series and episodes by file hash against a Holotype server.";

    /// <summary>
    /// Jellyfin names a plugin's settings file after its DLL, which was
    /// Jellyfin.Plugin.HashMatcher.dll before the plugin was renamed Holotype:
    /// that file's settings are taken over, once, before any are read.
    /// </summary>
    internal static void KeepFormerConfiguration(string configurationFilePath)
    {
        var former = Path.Combine(Path.GetDirectoryName(configurationFilePath) ?? string.Empty, FormerConfigurationFileName);
        try
        {
            if (!File.Exists(configurationFilePath) && File.Exists(former))
            {
                File.Copy(former, configurationFilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The settings start from their defaults, as on a new install.
        }
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        // In the dashboard's menu too, to get to the movies and series to decide on in a click.
        yield return new PluginPageInfo
        {
            Name = Name,
            EmbeddedResourcePath = GetType().Namespace + ".Configuration.configPage.html",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = "fingerprint",
        };
    }
}
