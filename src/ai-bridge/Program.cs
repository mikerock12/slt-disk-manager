using Slt.AiBridge;

return await BridgeApplication.RunAsync(args);

namespace Slt.AiBridge
{
    public static class BridgeApplication
    {
        public static async Task<int> RunAsync(string[] args)
        {
            if (args.Length > 0 && args[0] == "mcp" && !args.Contains("--help") && !args.Contains("-h"))
                return await RunMcpAsync(args.Skip(1).ToArray());
            return await Cli.RunAsync(args, Console.Out);
        }

        private static async Task<int> RunMcpAsync(string[] args)
        {
            string? session = null, credentialFile = null, endpoint = null, serverPin = null;
            var timeout = 30;
            try
            {
                for (var i = 0; i < args.Length; i++)
                {
                    switch (args[i])
                    {
                        case "--json": break;
                        case "--session": session = Next(args, ref i); break;
                        case "--credential-file": credentialFile = Next(args, ref i); break;
                        case "--endpoint": endpoint = Next(args, ref i); break;
                        case "--server-pin": serverPin = Next(args, ref i); break;
                        case "--timeout-seconds":
                            timeout = int.TryParse(Next(args, ref i), out var seconds) && seconds is >= 1 and <= 300 ? seconds : 0;
                            if (timeout == 0) throw new BridgeException(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", "Timeout inválido.");
                            break;
                        default: throw new BridgeException(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", "Opção MCP desconhecida.");
                    }
                }
                if (session is null) throw new BridgeException(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", "--session é obrigatório.");
                var credential = CredentialStore.Load(session, credentialFile, endpointOverride: endpoint, pinOverride: serverPin);
                using var client = new ControllerClient(credential, TimeSpan.FromSeconds(timeout));
                await new McpServer(client, Console.OpenStandardInput(), Console.OpenStandardOutput()).RunAsync();
                return ExitCodes.Success;
            }
            catch (BridgeException error)
            {
                Console.Error.WriteLine($"slt-ai: {error.Code}; {error.Message}");
                return error.ExitCode;
            }
            catch (Exception)
            {
                Console.Error.WriteLine("slt-ai: falha MCP sanitizada; encerrando sem expor dados da sessão.");
                return ExitCodes.Failure;
            }
        }

        private static string Next(string[] args, ref int index)
        {
            if (++index >= args.Length) throw new BridgeException(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", "Falta valor para " + args[index - 1]);
            return args[index];
        }
    }
}
