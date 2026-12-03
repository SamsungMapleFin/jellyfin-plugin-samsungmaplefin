using System;
using System.Collections.Generic;
using System.IO;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace SamsungMapleFin;

/// <summary>Plugin settings (Dashboard -> Plugins -> SamsungMapleFin).</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>Accept log lines from the TV app (POST /SamsungMapleFin/Logs, feature 'tv-logs').</summary>
    public bool EnableTvLogs { get; set; } = true;
}

/// <summary>SamsungMapleFin plugin entry point. Only adds routes under /SamsungMapleFin; touches nothing else.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public static readonly Guid PluginId = new("df779506-c262-464e-a239-e9a2d4624227");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        TvLogStore.Current = new TvLogStore(Path.Combine(DataFolderPath, "tvlogs"));
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "SamsungMapleFin";

    public override Guid Id => PluginId;

    public override string Description => "Legacy Samsung TV (2010) HLS compatibility for the SamsungMapleFin client";

    /// <summary>The plugin page: TV logs (live) + settings.</summary>
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "SamsungMapleFin TV logs",
                EmbeddedResourcePath = GetType().Namespace + ".Web.tvlogs.html",
                EnableInMainMenu = true,
                MenuIcon = "tv",
            },
        };
    }
}
