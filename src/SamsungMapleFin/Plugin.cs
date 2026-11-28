using System;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace SamsungMapleFin;

/// <summary>SamsungMapleFin plugin entry point. Only adds routes under /SamsungMapleFin; touches nothing else.</summary>
public class Plugin : BasePlugin<BasePluginConfiguration>
{
    public static readonly Guid PluginId = new("df779506-c262-464e-a239-e9a2d4624227");

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
    }

    public override string Name => "SamsungMapleFin";

    public override Guid Id => PluginId;

    public override string Description => "Legacy Samsung TV (2010) HLS compatibility for the SamsungMapleFin client";
}
