using System.Text.Json;
using Slt.AiBridge;

namespace Slt.AiBridge.Tests;

public static class HostFixture
{
    public static async Task RunAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var sessionId = Guid.NewGuid(); var deviceId = Guid.NewGuid();
        var token = "sltai_" + Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await using var server = new SyntheticAiServer(token, sessionId, deviceId);
        var credentialFile = Path.Combine(directory, "credential.json");
        CredentialStore.Save(new(sessionId.ToString(), server.Endpoint, server.Pin, token), credentialFile);
        var publicInfo = new
        {
            schemaVersion = 1, sessionId = sessionId.ToString(), deviceId = deviceId.ToString(), credentialFile,
            endpoint = server.Endpoint, pin = server.Pin, bridgePath = typeof(BridgeApplication).Assembly.Location
        };
        await File.WriteAllTextAsync(Path.Combine(directory, "fixture.json"), JsonSerializer.Serialize(publicInfo, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        Console.WriteLine("Fixture MCP pronto; credencial protegida por DPAPI e nenhum segredo no JSON público.");
        while (true)
        {
            var requests = server.Requests.Select(request => new { request.Method, request.Path }).ToArray();
            await File.WriteAllTextAsync(Path.Combine(directory, "requests.json"), JsonSerializer.Serialize(requests));
            await Task.Delay(250);
        }
    }
}
