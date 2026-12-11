using Jellyfin.Plugin.Holotype.Matching;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Holotype;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<LookupLog>();
        serviceCollection.AddSingleton<HashLookupService>();
        serviceCollection.AddSingleton<MatchRefresher>();
        serviceCollection.AddSingleton<ReportStore>();
        serviceCollection.AddSingleton<TmdbLookup>();
        serviceCollection.AddSingleton<DifferenceStore>();
        serviceCollection.AddSingleton<DifferenceChecker>();
    }
}
