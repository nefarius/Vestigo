using Microsoft.Extensions.DependencyInjection.Extensions;

using Vestigo.Configuration;
using Vestigo.Desktop;
using Vestigo.Jobs;
using Vestigo.Security;
using Vestigo.Services;

namespace Vestigo.Modules;

/// <summary>Background job registry shared by long-running tools.</summary>
public sealed class JobsModule : VestigoModule
{
    public override string Name => "Jobs";

    public override string Description => "Background jobs with paged output, wait, cancel, and wait-for-condition.";

    public override IReadOnlyList<Type> ToolTypes { get; } = [typeof(JobTools), typeof(WaitTools)];

    public override void ConfigureServices(IServiceCollection services, VestigoOptions options)
    {
        services.AddSingleton<JobManager>();
        services.AddHostedService(provider => provider.GetRequiredService<JobManager>());
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IProcessWaitProbe, ProcessControlWaitProbe>();
        services.TryAddSingleton<ITcpConnectProbe, SocketTcpConnectProbe>();
        services.AddSingleton(provider => new WaitConditionService(
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<JobManager>(),
            provider.GetRequiredService<RootPolicy>(),
            options,
            provider.GetService<EnabledModules>(),
            provider.GetService<IProcessWaitProbe>(),
            provider.GetService<IServiceControl>(),
            provider.GetService<IWindowWaitProbe>(),
            provider.GetService<ITcpConnectProbe>(),
            delay: null,
            logger: provider.GetService<ILogger<WaitConditionService>>(),
            desktop: provider.GetService<DesktopInventory>()));
    }
}
