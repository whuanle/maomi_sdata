using Maomi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SData.Monitor.Api;
using SData.Monitor.Handlers;

namespace SData.Monitor;

/// <summary>
/// 监控模块.
/// </summary>
[InjectModule<SDataMonitorSharedModule>]
[InjectModule<SDataMonitorApiModule>]
public class MonitorCoreModule : IModule
{
    /// <inheritdoc/>
    public void ConfigureServices(ServiceContext context)
    {
        context.Services.TryAddSingleton(TimeProvider.System);
        context.Services.AddSingleton<OverviewTodayRowsCache>();
        context.Services.AddSingleton<ResourceSampler>();
        context.Services.AddSingleton<SData.Monitor.IResourceSnapshotProvider>(sp => sp.GetRequiredService<ResourceSampler>());
        context.Services.AddHostedService(sp => sp.GetRequiredService<ResourceSampler>());
    }
}
