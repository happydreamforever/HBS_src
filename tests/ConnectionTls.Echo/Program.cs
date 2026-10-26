// Standalone transport test. This echoes framed bytes; it is NOT a game server.
using System;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Boom.Connection;

internal static class FrameEchoMain
{
    private static async Task Main(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("server.pfx port (password in BOOM_GAME_TLS_PFX_PASSWORD)");
        using (var certificate = new X509Certificate2(args[0],
            Environment.GetEnvironmentVariable("BOOM_GAME_TLS_PFX_PASSWORD")))
        using (var server = new GameTlsListener(new IPEndPoint(IPAddress.Loopback, int.Parse(args[1])), certificate,
            c => Console.WriteLine("CONNECTED " + c.RemoteEndPoint),
            (c, bytes) => { c.Send(bytes, 0, bytes.Length); Console.WriteLine("FRAME " + bytes.Length); },
            c => Console.WriteLine("CLOSED " + c.RemoteEndPoint),
            e => Console.Error.WriteLine("TLS_FAILED " + e.GetType().Name)))
        {
            server.Start();
            Console.WriteLine("LISTENING " + server.LocalEndPoint);
            await Console.In.ReadLineAsync();
            await server.StopAsync();
        }
    }
}
