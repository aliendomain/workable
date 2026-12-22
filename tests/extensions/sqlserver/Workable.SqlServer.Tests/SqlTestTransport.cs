using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;

namespace Workable.Tests;

// Each instance serves only the test database's clients. Forward opaque bytes,
// including TLS. Arm a cut only on an otherwise idle, dedicated executor connection.
internal sealed class SqlTestTransport : IAsyncDisposable
{
    private readonly TcpListener? listener;
    private readonly string? pipeName;
    private readonly CancellationTokenSource stop = new();
    private readonly Task listening;
    private readonly Func<CancellationToken, Task<Stream>> connect;
    private readonly TaskCompletionSource<bool> cut = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int direction;
    private int rejected;

    public volatile bool Offline;
    public int Rejected => Volatile.Read(ref this.rejected);
    public string ConnectionString { get; }
    public Task<bool> Cut => this.cut.Task.WaitAsync(TimeSpan.FromSeconds(10));

    public void DropNext(bool reply) => Volatile.Write(ref this.direction, reply ? 2 : 1);

    public SqlTestTransport(string connectionString)
    {
        var options = new SqlConnectionStringBuilder(connectionString) { Pooling = false, ConnectRetryCount = 0 };
        this.connect = Upstream(options.DataSource);
        if (options.DataSource.StartsWith(@"(localdb)\", StringComparison.OrdinalIgnoreCase))
        {
            this.pipeName = $@"workable-{Guid.NewGuid():N}\tsql\query";
            options.DataSource = $@"np:\\.\pipe\{this.pipeName}";
            // SqlClient recognizes native LocalDB automatically but needs the same
            // setting explicitly for its current-user-only proxy pipe.
            options.Encrypt = SqlConnectionEncryptOption.Optional;
        }
        else
        {
            this.listener = new TcpListener(IPAddress.Loopback, 0);
            this.listener.Start();
            options.DataSource = $"tcp:127.0.0.1,{((IPEndPoint)this.listener.LocalEndpoint).Port}";
        }
        this.ConnectionString = options.ConnectionString;
        this.listening = this.Listen(this.stop.Token);
    }

    private static Func<CancellationToken, Task<Stream>> Upstream(string source)
    {
        const string local = @"(localdb)\";
        if (source.StartsWith(local, StringComparison.OrdinalIgnoreCase))
        {
            // The test fixture has already started LocalDB. Discover its current
            // pipe by name, without relying on localized field names.
            using var info = Process.Start(new ProcessStartInfo("SqlLocalDB.exe")
            {
                ArgumentList = { "info", source[local.Length..] },
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            })!;
            var output = info.StandardOutput.ReadToEnd();
            info.WaitForExit();
            const string prefix = @"np:\\.\pipe\";
            var start = output.IndexOf(prefix, StringComparison.OrdinalIgnoreCase);
            if (start < 0) throw new InvalidOperationException("Could not locate the SQL test instance's named pipe.");
            var name = output[(start + prefix.Length)..].Split('\r', '\n')[0].Trim();
            return async token =>
            {
                var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(5000, token);
                    return pipe;
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
            };
        }

        var endpoint = (source.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase) ? source[4..] : source).Split(',');
        var port = endpoint.Length == 2 ? int.Parse(endpoint[1]) : 1433;
        return async token =>
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(endpoint[0], port, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
    }

    private async Task Listen(CancellationToken token)
    {
        var sessions = new List<Task>();
        try
        {
            while (true)
            {
                Stream client;
                if (this.listener is not null)
                {
                    var socket = await this.listener.AcceptSocketAsync(token);
                    socket.NoDelay = true;
                    client = new NetworkStream(socket, ownsSocket: true);
                }
                else
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("LocalDB requires Windows.");
                    var pipe = new NamedPipeServerStream(this.pipeName!, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Message,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    try { await pipe.WaitForConnectionAsync(token); }
                    catch { pipe.Dispose(); throw; }
                    client = pipe;
                }
                if (this.Offline)
                {
                    Interlocked.Increment(ref this.rejected);
                    client.Dispose();
                }
                else sessions.Add(this.Relay(client, token));
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            Debug.WriteLine("SQL test transport stopped accepting connections.");
        }
        finally
        {
            await Task.WhenAll(sessions);
        }
    }

    private async Task Relay(Stream client, CancellationToken token)
    {
        using var downstream = client;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            using var server = await this.connect(token);
            var request = this.Pump(downstream, server, 1, session.Token);
            var reply = this.Pump(server, downstream, 2, session.Token);
            await Task.WhenAny(request, reply);
            session.Cancel();
            server.Dispose();
            downstream.Dispose();
            await Task.WhenAll(request, reply);
        }
        catch (Exception error) when (session.IsCancellationRequested &&
            error is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // Closing either stream can interrupt the other pump during an intentional cut.
            Debug.WriteLine($"SQL test relay stopped during teardown ({error.GetType().Name}).");
        }
    }

    private async Task Pump(Stream from, Stream to, int side, CancellationToken token)
    {
        var bytes = new byte[16384];
        int count;
        while ((count = await from.ReadAsync(bytes, token)) > 0)
        {
            if (Interlocked.CompareExchange(ref this.direction, 0, side) == side)
            {
                this.cut.TrySetResult(side == 2);
                return;
            }
            await to.WriteAsync(bytes.AsMemory(0, count), token);
        }
    }

    public async ValueTask DisposeAsync()
    {
        this.stop.Cancel();
        this.listener?.Stop();
        await this.listening;
        this.stop.Dispose();
    }
}
