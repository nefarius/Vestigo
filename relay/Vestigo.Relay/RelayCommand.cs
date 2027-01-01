using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Vestigo.Relay;

internal sealed class RelayCommandException(string message) : Exception(message);

internal static class RelayCommand
{
    public static int Run(string[] args, RelayOptions options, NodeRegistry registry)
    {
        try
        {
            if (args is ["node", "list"])
            {
                foreach ((string id, NodeRecord node) in registry.Read().Nodes.OrderBy(x => x.Key, StringComparer.Ordinal))
                    Console.WriteLine($"{id}\t{(node.AllowDirectHttp ? "direct" : "e2ee")}");
                return 0;
            }

            if (args is ["node", "revoke", string revokeId])
            {
                registry.Revoke(revokeId);
                return 0;
            }

            if (args.Length < 3 || (args[0], args[1]) is not (("node", "add" or "rotate") or ("invite", "create")))
                throw new RelayCommandException("Unknown command. Run vestigo-relay --help for usage.");

            string? origin = null;
            bool direct = false;
            int? expiresInMinutes = null;
            for (int i = 3; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--direct-http" when !direct && args[1] != "rotate":
                        direct = true;
                        break;
                    case "--relay-url" when origin is null && i + 1 < args.Length:
                        origin = RelayOptions.NormalizeOrigin(args[++i]);
                        break;
                    case "--expires-in-minutes" when args[0] == "invite" && expiresInMinutes is null &&
                        i + 1 < args.Length && int.TryParse(args[i + 1], out int minutes) && minutes is >= 1 and <= 1440:
                        expiresInMinutes = minutes;
                        i++;
                        break;
                    default:
                        throw new RelayCommandException("Invalid command options. Run vestigo-relay --help for usage.");
                }
            }

            origin ??= options.PublicOrigin ?? throw new RelayCommandException("Configure Relay:PublicOrigin or supply --relay-url.");
            switch ((args[0], args[1]))
            {
                case ("node", "add"):
                    Output(registry.Add(args[2], direct, origin), RelayJson.Default.IssuedNode);
                    break;
                case ("node", "rotate"):
                    Output(registry.Rotate(args[2], origin), RelayJson.Default.IssuedNode);
                    break;
                case ("invite", "create"):
                    Output(registry.CreateInvite(args[2], direct, origin, TimeSpan.FromMinutes(expiresInMinutes ?? 15)),
                        RelayJson.Default.IssuedInvite);
                    break;
            }
            return 0;
        }
        catch (RelayCommandException ex)
        {
            Console.Error.WriteLine(ex.Message);
        }
        catch (RegistryLockTimeoutException ex)
        {
            Console.Error.WriteLine(ex.Message);
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Invalid Relay:", StringComparison.Ordinal))
        {
            Console.Error.WriteLine(ex.Message);
        }
        catch (Exception ex) when (NodeRegistry.IsReadFailure(ex) || ex is FormatException)
        {
            Console.Error.WriteLine("Relay command failed. Check registry access, format and relay settings.");
        }
        return 1;
    }

    public static void Help() => Console.WriteLine("""
        vestigo-relay [serve] [--urls <urls>]
        vestigo-relay node add <id> [--direct-http] [--relay-url <https-origin>]
        vestigo-relay node rotate <id> [--relay-url <https-origin>]
        vestigo-relay node revoke <id>
        vestigo-relay node list
        vestigo-relay invite create <id> [--direct-http] [--relay-url <https-origin>] [--expires-in-minutes <1-1440>]

        Run administrative commands against the same Relay:RegistryPath as the server.
        Issuance commands write secrets to stdout exactly once; treat their output as credentials.
        """);

    private static void Output<T>(T value, JsonTypeInfo<T> typeInfo) =>
        Console.WriteLine(JsonSerializer.Serialize(value, typeInfo));
}
