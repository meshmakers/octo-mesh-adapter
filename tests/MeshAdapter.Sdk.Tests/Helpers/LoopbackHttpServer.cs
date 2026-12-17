using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MeshAdapter.Sdk.Tests.Helpers;

/// <summary>
///     A one-answer-per-connection HTTP server on a loopback port. <see cref="Requests" /> keeps every request,
///     head and body; the answer is the raw HTTP response.
/// </summary>
internal sealed class LoopbackHttpServer : IDisposable
{
    private const string HeadEnd = "\r\n\r\n";
    private const string ContentLengthHeader = "Content-Length:";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public LoopbackHttpServer(Func<string, string> answer)
    {
        _listener.Start();
        _loop = Task.Run(async () =>
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient connection;
                try
                {
                    connection = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                using (connection)
                {
                    var stream = connection.GetStream();
                    var request = await ReadRequestAsync(stream);
                    lock (Requests)
                    {
                        Requests.Add(request);
                    }

                    var bytes = Encoding.ASCII.GetBytes(answer(request));
                    await stream.WriteAsync(bytes);
                }
            }
        });
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
    public List<string> Requests { get; } = [];

    private static async Task<string> ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new byte[8192];
        var request = new StringBuilder();
        while (!IsComplete(request.ToString()))
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0)
            {
                break;
            }

            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return request.ToString();
    }

    /// <summary>The head has arrived and, when it names a length, the body too.</summary>
    private static bool IsComplete(string request)
    {
        var headLength = request.IndexOf(HeadEnd, StringComparison.Ordinal);
        if (headLength < 0)
        {
            return false;
        }

        var lengthLine = request[..headLength].Split("\r\n")
            .FirstOrDefault(line => line.StartsWith(ContentLengthHeader, StringComparison.OrdinalIgnoreCase));
        if (lengthLine == null)
        {
            return true;
        }

        var bodyLength = int.Parse(lengthLine[ContentLengthHeader.Length..], CultureInfo.InvariantCulture);
        return request.Length - headLength - HeadEnd.Length >= bodyLength;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // The loop ends with the listener.
        }

        _stop.Dispose();
    }
}
