using System.IO;
using System.Net.Sockets;
using System.Text;
namespace OpenMUD.Core;

public sealed class MudSession : IAsyncDisposable
{
    private readonly string _host;
    private readonly int _port;
    private readonly Func<MudEvent, ValueTask> _emit;
    private readonly Socket _socket = new(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly object _lifecycleSync = new();
    private readonly TelnetCodec _telnet = new();
    private readonly AnsiParser _ansi = new();
    private readonly Decoder _decoder = new UTF8Encoding(false, false).GetDecoder();
    private Task? _receiveTask;
    private Task? _disconnectTask;
    private Task? _disposeTask;
    private int _closed;

    public Guid Id { get; } = Guid.NewGuid();
    public string Name { get; }
    public bool IsConnected { get; private set; }
    public bool ServerEcho => _telnet.ServerEcho;

    public MudSession(string name, string host, int port, Func<MudEvent, ValueTask> emit)
    {
        Name = name; _host = host; _port = port; _emit = emit;
        _socket.DualMode = true;
        _socket.NoDelay = true;
        _socket.ReceiveBufferSize = 64 * 1024;
        _socket.SendBufferSize = 32 * 1024;
    }

    public async Task ConnectAsync(CancellationToken token = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            await _socket.ConnectAsync(_host, _port, timeout.Token);
            IsConnected = true;
            await Emit(new MudEvent(MudEventKind.Connected, $"Подключено: {_host}:{_port}"));
            _receiveTask = ReceiveLoopAsync(_lifetime.Token);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException)
        {
            await Emit(new MudEvent(MudEventKind.Error, $"Не удалось подключиться: {ex.Message}"));
            await CloseSocketAsync();
            throw;
        }
    }

    public async Task SendTextAsync(string text, CancellationToken token = default)
    {
        if (!IsConnected || _socket.SafeHandle.IsClosed) throw new InvalidOperationException("Подключение не активно.");
        var payload = Encoding.UTF8.GetBytes(text + "\r\n");
        var escaped = new List<byte>(payload.Length);
        foreach (var b in payload) { escaped.Add(b); if (b == 255) escaped.Add(255); }
        await SendBytesAsync(escaped.ToArray(), token);
    }

    private async Task SendBytesAsync(byte[] bytes, CancellationToken token)
    {
        if (bytes.Length == 0 || _socket.SafeHandle.IsClosed) return;
        await _sendLock.WaitAsync(token);
        try
        {
            var sent = 0;
            while (sent < bytes.Length)
            {
                var n = await _socket.SendAsync(bytes.AsMemory(sent), SocketFlags.None, token);
                if (n <= 0) throw new SocketException((int)SocketError.ConnectionReset);
                sent += n;
            }
        }
        finally { _sendLock.Release(); }
    }

    private async Task ReceiveLoopAsync(CancellationToken token)
    {
        var buffer = new byte[16 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(buffer.Length)];
        try
        {
            while (!token.IsCancellationRequested)
            {
                var received = await _socket.ReceiveAsync(buffer, SocketFlags.None, token);
                if (received == 0) break;
                var telnet = _telnet.Process(buffer.AsSpan(0, received));
                if (telnet.Replies.Length > 0) await SendBytesAsync(telnet.Replies, token);
                foreach (var packet in telnet.GmcpMessages) await Emit(new MudEvent(MudEventKind.Gmcp, packet));
                if (telnet.Data.Length == 0) continue;

                _decoder.Convert(telnet.Data, 0, telnet.Data.Length, chars, 0, chars.Length, false,
                    out _, out var charsUsed, out _);
                if (charsUsed == 0) continue;
                var segments = _ansi.Feed(new string(chars, 0, charsUsed));
                if (segments.Count == 0) continue;
                var plain = string.Concat(segments.Select(s => s.Text));
                await Emit(new MudEvent(MudEventKind.Message, plain, segments));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            await Emit(new MudEvent(MudEventKind.Error, $"Сетевое соединение завершилось: {ex.Message}"));
        }
        finally
        {
            IsConnected = false;
            await CloseSocketAsync();
            await Emit(new MudEvent(MudEventKind.Disconnected, "Соединение закрыто."));
        }
    }

    private ValueTask Emit(MudEvent item) => _emit(item);

    public Task DisconnectAsync()
    {
        lock (_lifecycleSync)
            return _disconnectTask ??= DisconnectCoreAsync();
    }

    private async Task DisconnectCoreAsync()
    {
        Interlocked.Exchange(ref _closed, 1);
        IsConnected = false;
        _lifetime.Cancel();
        await CloseSocketAsync();
        if (_receiveTask is not null)
        {
            try { await _receiveTask; }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or IOException) { }
        }
    }

    private Task CloseSocketAsync()
    {
        try
        {
            if (!_socket.SafeHandle.IsClosed)
            {
                try { _socket.Shutdown(SocketShutdown.Both); } catch (SocketException) { }
                _socket.Close();
            }
        }
        catch (ObjectDisposedException) { }
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifecycleSync)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        await DisconnectAsync();

        // A send may already have passed the IsConnected check when shutdown
        // starts. Wait for it to leave the critical section before disposing
        // the semaphore; otherwise its finally block could access a disposed lock.
        await _sendLock.WaitAsync();
        try { _socket.Dispose(); }
        finally
        {
            _sendLock.Release();
            _sendLock.Dispose();
            _lifetime.Dispose();
        }
    }
}
