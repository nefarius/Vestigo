namespace Vestigo.Configuration;

// Required to compile the linked host origin resolver, which shares its source
// file with TunnelOptions' origin validator. Listener tests use the real TunnelOptions.
internal sealed class VestigoOptions
{
    public string PublicOrigin { get; set; } = "";
    public TunnelOptions Tunnel { get; } = new();
}
