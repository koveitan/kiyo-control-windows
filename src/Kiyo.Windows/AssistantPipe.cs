using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Kiyo.Windows;

/// <summary>
/// One request, one reply over a named pipe that only the current user on this PC can open (the Mac version uses a
/// Unix socket). <c>kiyoctl mcp</c> uses it to reach the running app. Each message is a 4-byte length and its bytes.
/// </summary>
public static class AssistantPipe
{
    /// <summary>Per user: pipe names are shared by everyone signed in to the PC.</summary>
    public static string DefaultName => $"KiyoControl.Assistant.{WindowsIdentity.GetCurrent().User?.Value}";

    internal const int MaxRequest = 1 << 20, MaxReply = 32 << 20;

    /// <summary>
    /// Sends a request and waits for the reply. Throws <see cref="IOException"/>, <see cref="TimeoutException"/> or
    /// <see cref="UnauthorizedAccessException"/> if nobody is listening or it does not answer.
    /// </summary>
    public static byte[] Send(byte[] request, string? name = null, TimeSpan? timeout = null)
    {
        using var cancel = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(40));
        // CurrentUserOnly: refuse a pipe that another user made under this name.
        using var pipe = new NamedPipeClientStream(".", name ?? DefaultName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        pipe.Connect(500);
        try
        {
            return Task.Run(async () =>
            {
                await WriteAsync(pipe, request, cancel.Token);
                return await ReadAsync(pipe, MaxReply, cancel.Token);
            }).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) { throw new TimeoutException("Kiyo Control did not answer in time."); }
    }

    internal static async Task WriteAsync(Stream stream, byte[] data, CancellationToken cancel)
    {
        var message = new byte[4 + data.Length];
        BinaryPrimitives.WriteInt32LittleEndian(message, data.Length);
        data.CopyTo(message, 4);
        await stream.WriteAsync(message, cancel);
        await stream.FlushAsync(cancel);
    }

    internal static async Task<byte[]> ReadAsync(Stream stream, int limit, CancellationToken cancel)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancel);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 0 || length > limit) throw new IOException("Message too long.");
        var data = new byte[length];
        await stream.ReadExactlyAsync(data, cancel);
        return data;
    }
}

/// <summary>The app's side of <see cref="AssistantPipe"/>. Stops listening when disposed.</summary>
public sealed class AssistantPipeServer : IDisposable
{
    private const int MaxClients = 4;
    private readonly string _name;
    private readonly Func<byte[], Task<byte[]>> _handler;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _serving = new Task[MaxClients];

    /// <summary>
    /// Starts listening. The handler is called on a background thread. Throws <see cref="IOException"/> or
    /// <see cref="UnauthorizedAccessException"/> when something else already uses the name.
    /// </summary>
    public AssistantPipeServer(Func<byte[], Task<byte[]>> handler, string? name = null)
    {
        _handler = handler;
        _name = name ?? AssistantPipe.DefaultName;
        // FirstPipeInstance: fail instead of joining a pipe that another program made first.
        var first = Create(PipeOptions.FirstPipeInstance);
        for (var i = 0; i < MaxClients; i++)
        {
            var pipe = i == 0 ? first : Create(PipeOptions.None);
            _serving[i] = Task.Run(() => ServeAsync(pipe));
        }
    }

    private NamedPipeServerStream Create(PipeOptions options)
    {
        var security = new PipeSecurity();
        // Never over the network, not even with this user's own password.
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(_name, PipeDirection.InOut, MaxClients, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | options, 0, 0, security);
    }

    /// <summary>Serves one client after another on the same pipe instance, so the name is never free for others.</summary>
    private async Task ServeAsync(NamedPipeServerStream pipe)
    {
        await using (pipe)
        {
            while (!_stop.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(_stop.Token);
                    byte[] request;
                    using (var slow = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                    {
                        slow.CancelAfter(TimeSpan.FromSeconds(5));
                        request = await AssistantPipe.ReadAsync(pipe, AssistantPipe.MaxRequest, slow.Token);
                    }
                    var reply = await _handler(request);
                    using (var slow = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token))
                    {
                        slow.CancelAfter(TimeSpan.FromSeconds(10));
                        await AssistantPipe.WriteAsync(pipe, reply, slow.Token);
                        // The client closes its side once it has the reply; disconnecting earlier would drop it.
                        _ = await pipe.ReadAsync(new byte[1], slow.Token);
                    }
                }
                catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                try { if (!_stop.IsCancellationRequested) pipe.Disconnect(); }
                catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException) { }
            }
        }
    }

    /// <summary>Waits briefly for the pipes to close, so a new server can take the name right away.</summary>
    public void Dispose()
    {
        _stop.Cancel();
        try { Task.WaitAll(_serving, TimeSpan.FromSeconds(1)); } catch (AggregateException) { }
    }
}
