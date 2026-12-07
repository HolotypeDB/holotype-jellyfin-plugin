using System;
using System.IO;
using System.Xml.Serialization;
using Jellyfin.Plugin.Holotype.Configuration;
using Jellyfin.Plugin.Holotype.Matching;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Model.Serialization;
using Xunit;

namespace Jellyfin.Plugin.Holotype.Tests;

/// <summary>What the plugin, once called Hash Matcher, takes over from its former name.</summary>
public sealed class FormerNameTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("holotype-former-test-").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private string Configurations => Path.Combine(_dir, "plugins", "configurations");

    private Plugin NewPlugin()
    {
        Directory.CreateDirectory(Configurations);
        return new Plugin(new Paths(_dir), new Xml());
    }

    private void WriteFormer(string serverUrl) =>
        File.WriteAllText(
            Path.Combine(Configurations, Plugin.FormerConfigurationFileName),
            $"<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<PluginConfiguration><ServerUrl>{serverUrl}</ServerUrl><SeriesProbeFiles>7</SeriesProbeFiles></PluginConfiguration>");

    [Fact]
    public void SettingsSavedUnderTheFormerNameAreKept()
    {
        Directory.CreateDirectory(Configurations);
        WriteFormer("http://192.168.1.5:9080");

        var plugin = NewPlugin();

        Assert.Equal("Jellyfin.Plugin.Holotype.xml", Path.GetFileName(plugin.ConfigurationFilePath));
        Assert.Equal("http://192.168.1.5:9080", plugin.Configuration.ServerUrl);
        Assert.Equal(7, plugin.Configuration.SeriesProbeFiles);
        Assert.True(File.Exists(plugin.ConfigurationFilePath));
    }

    [Fact]
    public void SettingsOfTheNewNameWin()
    {
        Directory.CreateDirectory(Configurations);
        WriteFormer("http://old:9080");
        File.WriteAllText(
            Path.Combine(Configurations, "Jellyfin.Plugin.Holotype.xml"),
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<PluginConfiguration><ServerUrl>http://new:9080</ServerUrl></PluginConfiguration>");

        Assert.Equal("http://new:9080", NewPlugin().Configuration.ServerUrl);
    }

    [Fact]
    public void WithoutSettingsThePublicDatabaseIsUsed()
    {
        var config = NewPlugin().Configuration;
        Assert.Equal(string.Empty, config.ServerUrl);
        Assert.Equal("https://api.holotype.info", config.GetServerUrl());
    }

    [Fact]
    public void AnEmptyFormerServerUrlMeansThePublicDatabase()
    {
        Directory.CreateDirectory(Configurations);
        WriteFormer(string.Empty);
        Assert.Equal(PluginConfiguration.PublicServerUrl, NewPlugin().Configuration.GetServerUrl());
    }

    [Fact]
    public void LookupLogsOfTheFormerNameAreMoved()
    {
        var data = Path.Combine(_dir, "data");
        Directory.CreateDirectory(Path.Combine(data, "hash-matcher"));
        File.WriteAllText(Path.Combine(data, "hash-matcher", "lookups-2026-11.jsonl"), "{}\n");

        var folder = LookupLog.FolderIn(data);

        Assert.Equal(Path.Combine(data, "holotype"), folder);
        Assert.Equal("{}\n", File.ReadAllText(Path.Combine(folder, "lookups-2026-11.jsonl")));
        Assert.False(Directory.Exists(Path.Combine(data, "hash-matcher")));
    }

    [Fact]
    public void LookupLogsOfTheNewNameAreNotMixedWithFormerOnes()
    {
        var data = Path.Combine(_dir, "data");
        Directory.CreateDirectory(Path.Combine(data, "hash-matcher"));
        Directory.CreateDirectory(Path.Combine(data, "holotype"));

        Assert.Equal(Path.Combine(data, "holotype"), LookupLog.FolderIn(data));
        Assert.True(Directory.Exists(Path.Combine(data, "hash-matcher")));
    }

    private sealed class Paths(string root) : IApplicationPaths
    {
        public string ProgramDataPath => root;

        public string WebPath => Path.Combine(root, "web");

        public string ProgramSystemPath => root;

        public string DataPath => Path.Combine(root, "data");

        public string ImageCachePath => Path.Combine(root, "cache", "images");

        public string PluginsPath => Path.Combine(root, "plugins");

        public string PluginConfigurationsPath => Path.Combine(root, "plugins", "configurations");

        public string LogDirectoryPath => Path.Combine(root, "log");

        public string ConfigurationDirectoryPath => Path.Combine(root, "config");

        public string SystemConfigurationFilePath => Path.Combine(root, "config", "system.xml");

        public string CachePath => Path.Combine(root, "cache");

        public string TempDirectory => Path.Combine(root, "tmp");

        public string VirtualDataPath => DataPath;

        public string TrickplayPath => Path.Combine(root, "trickplay");

        public string BackupPath => Path.Combine(root, "backup");

        public void MakeSanityCheckOrThrow()
        {
        }

        public void CreateAndCheckMarker(string path, string markerName, bool recursive = false)
        {
        }
    }

    /// <summary>Reads and writes settings as Jellyfin does, with the framework's XmlSerializer.</summary>
    private sealed class Xml : IXmlSerializer
    {
        public object? DeserializeFromStream(Type type, Stream stream) => new XmlSerializer(type).Deserialize(stream);

        public void SerializeToStream(object obj, Stream stream) => new XmlSerializer(obj.GetType()).Serialize(stream, obj);

        public void SerializeToFile(object obj, string file)
        {
            using var stream = File.Create(file);
            SerializeToStream(obj, stream);
        }

        public object? DeserializeFromFile(Type type, string file)
        {
            using var stream = File.OpenRead(file);
            return DeserializeFromStream(type, stream);
        }

        public object? DeserializeFromBytes(Type type, byte[] buffer)
        {
            using var stream = new MemoryStream(buffer);
            return DeserializeFromStream(type, stream);
        }
    }
}
