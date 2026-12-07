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

    /// <summary>Remote control + state of the TV app for administrators (/SamsungMapleFin/Remote, feature 'tv-remote').</summary>
    public bool EnableRemote { get; set; } = true;

    /// <summary>
    /// Administrators may run JavaScript in the TV app (remote command "eval"). Gives no more power than
    /// the plugin already has (it serves the app code the TVs run), but can be turned off.
    /// </summary>
    public bool EnableRemoteEval { get; set; } = true;

    /// <summary>Download new TV app releases (signed) from GitHub (scheduled task, feature 'app-update').</summary>
    public bool AutoUpdateApp { get; set; } = true;

    /// <summary>
    /// Install downloaded apps only with a verified post-quantum (ML-DSA) signature. Servers that cannot check
    /// ML-DSA (OpenSSL older than 3.5) then get no automatic app updates. Off: such servers rely on ECDSA P-384 alone.
    /// </summary>
    public bool RequirePqSignature { get; set; }

    /// <summary>The app.json to check; empty = <see cref="AppUpdater.DefaultUrl"/> (for forks and tests).</summary>
    public string AppUpdateUrl { get; set; } = string.Empty;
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
        RemoteStore.Current = new RemoteStore();
        AppBundle.OverrideDir = DataFolderPath;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "SamsungMapleFin";

    public override Guid Id => PluginId;

    public override string Description => "Legacy Samsung TV (2010) HLS compatibility for the SamsungMapleFin client";

    /// <summary>
    /// The plugin pages, not in the main menu: the settings page (Dashboard → Plugins → SamsungMapleFin: TV app,
    /// TV logs) and the TV view (the app screen, state, remote control), linked from the settings page.
    /// </summary>
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return new[]
        {
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "SamsungMapleFin",
                EmbeddedResourcePath = GetType().Namespace + ".Web.tvlogs.html",
                EnableInMainMenu = false,
            },
            new PluginPageInfo
            {
                Name = "SamsungMapleFinRemote",
                DisplayName = "SamsungMapleFin TV view",
                EmbeddedResourcePath = GetType().Namespace + ".Web.tvremote.html",
                EnableInMainMenu = false,
            },
        };
    }
}
