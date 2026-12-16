namespace Vestigo.RegistryProbe;

/// <summary>
///     Writes one registry value in an explicit view. Implementations must not follow a registry symbolic link
///     and must not log value bytes or strings.
/// </summary>
public interface IRegistryWriter
{
    /// <summary>
    ///     Replaces one value, preserving <paramref name="valueType" /> and <paramref name="data" /> exactly.
    ///     An empty <paramref name="valueName" /> is the key's default value. The key must already exist.
    /// </summary>
    OperationResult<bool> SetValue(
        RegistryViewKind view,
        RegistryHiveKind hive,
        string subKey,
        string valueName,
        string valueType,
        byte[] data);

    /// <summary>Deletes one value. An empty <paramref name="valueName" /> is the key's default value.</summary>
    OperationResult<bool> DeleteValue(
        RegistryViewKind view,
        RegistryHiveKind hive,
        string subKey,
        string valueName);
}
