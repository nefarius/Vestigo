namespace Vestigo.Configuration;

/// <summary>
///     Settings for the <c>Processes</c> module, bound from <c>Vestigo:Processes</c>.
/// </summary>
public sealed class ProcessesOptions
{
    public const string SectionName = "Processes";

    /// <summary>
    ///     Allows <c>run_process</c> to resolve bare names such as <c>cmd.exe</c> from the service PATH.
    ///     When false only files inside roots with Execute access can be started.
    /// </summary>
    public bool AllowPathLookup { get; set; } = true;

    /// <summary>
    ///     Allows <c>run_process</c> with <c>context: interactive</c> to target an explicit WTS session id,
    ///     including an active RDP session or a disconnected user session that still holds a user token.
    ///     Session 0 is refused (<c>session_0_refused</c>). Vestigo does not reconnect, unlock, or elevate
    ///     a session to satisfy the request. Default is false for both the host and the MSI.
    /// </summary>
    public bool AllowSessionTargeting { get; set; } = false;
}
