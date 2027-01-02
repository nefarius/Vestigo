using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Vestigo.Tunnel;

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
            string? profilePath = null;
            ProfileOptions profile = new();
            for (int i = 3; i < args.Length; i++)
            {
                if (args[0] == "node" && profile.TryParse(args, ref i)) continue;
                switch (args[i])
                {
                    case "--direct-http" when !direct && args[1] != "rotate":
                        direct = true;
                        break;
                    case "--profile-out" when args[0] == "node" && profilePath is null:
                        profilePath = ProfileOptions.Value(args, ref i);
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
            if (profile.Any && profilePath is null)
                throw new RelayCommandException("Profile options require --profile-out <path>.");
            using ProfileOutput? output = profilePath is null ? null : ProfileOutput.Prepare(profilePath);
            Action<IssuedNode>? stage = output is null ? null :
                node => output.Stage(profile.Build(TunnelPairingCode.Parse(node.PairingCode)));
            switch ((args[0], args[1]))
            {
                case ("node", "add"):
                    Issue(registry.Add(args[2], direct, origin, stage), output);
                    break;
                case ("node", "rotate"):
                    Issue(registry.Rotate(args[2], origin, stage), output);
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
        vestigo-relay node add <id> [--direct-http] [--relay-url <https-origin>] [--profile-out <path> [profile options]]
        vestigo-relay node rotate <id> [--relay-url <https-origin>] [--profile-out <path> [profile options]]
        vestigo-relay node revoke <id>
        vestigo-relay node list
        vestigo-relay invite create <id> [--direct-http] [--relay-url <https-origin>] [--expires-in-minutes <1-1440>]
        vestigo-relay profile create --relay-url <url> --node <id> (--secret-file <path> | --secret <secret>)
            [--mode e2ee|direct] [--relay-pin <pin>] [profile options] [--out <path>]
        vestigo-relay profile from-pairing <code-or-file> [profile options] [--out <path>]

        Profile options: [--ca-cert <path>] [--api-token-file <path> | --api-token <token> | --generate-api-token]
            [--port <1-65535>] [--public-origin <https-origin>]
        Prefer the file options: --secret, --api-token and an inline pairing code are visible to other processes.
        A tunnel profile is the .json file that Vestigo setup and /config import. Profile commands work offline
        and write to stdout unless --out is given. from-pairing also reads saved 'node add' output; use - to read it from stdin.
        An output file may replace an existing tunnel profile, but no other file.

        Run administrative commands against the same Relay:RegistryPath as the server.
        Issuance commands write secrets to stdout exactly once; treat their output and profiles as credentials.
        """);

    private static void Issue(IssuedNode node, ProfileOutput? output)
    {
        // Print first: the credentials are already committed and cannot be issued again.
        Output(node, RelayJson.Default.IssuedNode);
        output?.Commit();
    }

    private static void Output<T>(T value, JsonTypeInfo<T> typeInfo) =>
        Console.WriteLine(JsonSerializer.Serialize(value, typeInfo));
}
