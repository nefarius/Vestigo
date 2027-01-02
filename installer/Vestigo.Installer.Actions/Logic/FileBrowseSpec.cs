#nullable enable
namespace Vestigo.Installer.Actions.Logic;

internal sealed class FileBrowseSpec(string title, string filter)
{
    public const string Target = "VESTIGO_BROWSE_TARGET";
    public const string Selection = "VESTIGO_BROWSE_PATH";
    private const string Text = "Text files (*.txt)|*.txt";
    public string Title { get; } = title;
    public string Filter { get; } = filter + "|All files (*.*)|*.*";

    public static FileBrowseSpec? For(string property) => property switch
    {
        TunnelSettings.Profile => new("Select Vestigo tunnel profile", "Tunnel profiles (*.json)|*.json"),
        SettingsHandoff.TlsCertPathProperty => new("Select HTTPS certificate", "Certificates (*.pfx;*.p12;*.pem;*.crt;*.cer)|*.pfx;*.p12;*.pem;*.crt;*.cer"),
        SettingsHandoff.TlsKeyPathProperty => new("Select private key file", "Keys (*.key;*.pem)|*.key;*.pem"),
        SettingsHandoff.TlsCertPasswordFileProperty => new("Select certificate password file", Text),
        _ => null
    };
}
