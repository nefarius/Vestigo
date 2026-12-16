namespace Vestigo.Modules;

/// <summary>Module names enabled for this process, including external plugins.</summary>
public sealed class EnabledModules
{
    private readonly HashSet<string> _names;

    public EnabledModules(IEnumerable<string> names)
    {
        ArgumentNullException.ThrowIfNull(names);
        _names = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlySet<string> Names => _names;

    public bool Contains(string name) => !string.IsNullOrWhiteSpace(name) && _names.Contains(name);
}
