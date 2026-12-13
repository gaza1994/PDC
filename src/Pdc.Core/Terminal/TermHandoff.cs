using System.IO.Pipes;
using System.Text.Json;

namespace Pdc.Core.Terminal;

/// <summary>
/// Passes a <see cref="TermSession"/> (which holds the login ticket) from PDC to pdc-term over a
/// one-shot named pipe that only the current Windows user can open. Nothing secret goes on a
/// command line or to disk.
/// </summary>
public static class TermHandoff
{
    /// <summary>Starts serving the session once; returns the pipe name to give pdc-term.</summary>
    public static string Offer(TermSession session, TimeSpan? timeout = null)
    {
        var name = $"pdc-term-{Guid.NewGuid():N}";
        var payload = JsonSerializer.SerializeToUtf8Bytes(session, TermSession.Json);
        var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(60));
            try
            {
                await server.WaitForConnectionAsync(cts.Token);
                await server.WriteAsync(payload, cts.Token);
                await server.FlushAsync(cts.Token);
                server.WaitForPipeDrain();
            }
            catch { /* pdc-term never came, or went away: nothing to clean up but the pipe */ }
            finally
            {
                Array.Clear(payload);
                await server.DisposeAsync();
            }
        });
        return name;
    }

    public static async Task<TermSession> ReceiveAsync(string pipeName, CancellationToken ct = default)
    {
        await using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.In, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await client.ConnectAsync(TimeSpan.FromSeconds(15), ct);
        using var ms = new MemoryStream();
        await client.CopyToAsync(ms, ct);
        return JsonSerializer.Deserialize<TermSession>(ms.ToArray(), TermSession.Json)
               ?? throw new InvalidDataException("Empty terminal session.");
    }
}
