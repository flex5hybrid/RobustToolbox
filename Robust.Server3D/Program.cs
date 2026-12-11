using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Robust.Shared3D;

namespace Robust.Server3D;

internal static class Program
{
    private const string DefaultWorldResource = "Worlds/bootstrap-world3d.json";

    public static async Task<int> Main(string[] args)
    {
        try
        {
            var port = ReadInteger(args, "--port=", NetworkProtocol3D.DefaultPort);
            var tickLimit = ReadInteger(args, "--ticks=", 0);
            var worldResource = WorldResourceIdentity3D.NormalizeResourcePath(
                ReadString(args, "--world=", DefaultWorldResource));
            var worldPath = WorldResourceIdentity3D.ResolveUnderRoot(
                AppContext.BaseDirectory,
                worldResource);
            var worldBytes = File.ReadAllBytes(worldPath);
            var worldIdentity = WorldResourceIdentity3D.Create(worldResource, worldBytes);
            var worldDefinition = WorldDefinition3DLoader.Load(worldBytes);

            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };

            var server = new AuthoritativeServer3D(port, worldDefinition, worldIdentity);
            await server.RunAsync(tickLimit > 0 ? tickLimit : null, cancellation.Token);
            return 0;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static int ReadInteger(string[] args, string prefix, int fallback)
    {
        foreach (var argument in args)
        {
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(argument[prefix.Length..], out var value))
            {
                return value;
            }
        }

        return fallback;
    }

    private static string ReadString(string[] args, string prefix, string fallback)
    {
        foreach (var argument in args)
        {
            if (argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(argument[prefix.Length..]))
            {
                return argument[prefix.Length..];
            }
        }

        return fallback;
    }
}
