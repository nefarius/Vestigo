using Vestigo.ConfigSnapshots;
using Vestigo.Configuration;

namespace Vestigo.Modules;

/// <summary>Named file snapshots, drift inspection, and conflict-checked rollback inside configured roots.</summary>
public sealed class ConfigSnapshotsModule : VestigoModule
{
    public override string Name => "ConfigSnapshots";

    public override string Description =>
        "Named file configuration snapshots, drift inspection, and conflict-checked rollback inside configured roots.";

    public override bool EnabledByDefault => false;

    public override IReadOnlyList<string> Dependencies { get; } = ["Files"];

    public override IReadOnlyList<Type> ToolTypes { get; } = [typeof(ConfigSnapshotTools)];

    public override void ConfigureServices(IServiceCollection services, VestigoOptions options)
    {
        services.AddSingleton<IFileAclStore, WindowsFileAclStore>();
        services.AddSingleton<ConfigSnapshotManager>();
        services.AddHostedService(sp => sp.GetRequiredService<ConfigSnapshotManager>());
    }
}
