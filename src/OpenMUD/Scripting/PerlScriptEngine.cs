using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OpenMUD.Scripting;

public sealed record PerlInputResult(bool Handled, string Text);

public sealed class PerlScriptEngine : IAsyncDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly object _disposeSync = new();
    private Task? _disposeTask;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _readerLifetime;
    private int _stopping;
    private readonly ConcurrentDictionary<string, TaskCompletionSource<PerlInputResult>> _inputRequests = new();
    private Process? _process;
    private Task? _stdoutTask;
    private Task? _stderrTask;

    public event Action<string>? StatusChanged;
    public event Action<JsonElement>? ActionReceived;
    public bool IsRunning
    {
        get
        {
            if (Volatile.Read(ref _stopping) != 0) return false;
            try { return _process is { HasExited: false }; }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { return false; }
        }
    }

    public async Task StartAsync(CancellationToken token = default)
    {
        if (Volatile.Read(ref _stopping) != 0 || _process is not null) return;
        var perl = FindPerl();
        if (perl is null)
        {
            StatusChanged?.Invoke("Perl runtime не найден — скрипты отключены.");
            return;
        }

        var baseDir = AppContext.BaseDirectory;
        var host = Path.Combine(baseDir, "scripts", "host.pl");
        if (!File.Exists(host))
        {
            StatusChanged?.Invoke("Не найден файл scripts/host.pl.");
            return;
        }

        var scriptDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "OpenMUD", "scripts");
        Directory.CreateDirectory(scriptDirectory);
        var userScript = Path.Combine(scriptDirectory, "main.pl");
        if (!File.Exists(userScript))
        {
            var sample = Path.Combine(baseDir, "scripts", "example.pl");
            if (File.Exists(sample)) File.Copy(sample, userScript, false);
        }

        var info = new ProcessStartInfo
        {
            FileName = perl,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = scriptDirectory,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false)
        };
        info.ArgumentList.Add(host);
        info.ArgumentList.Add(userScript);

        try
        {
            _process = Process.Start(info) ?? throw new InvalidOperationException("Не удалось запустить Perl.");
            _readerLifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
            _stdoutTask = ReadStdoutAsync(_process, _readerLifetime.Token);
            _stderrTask = ReadStderrAsync(_process, _readerLifetime.Token);
            StatusChanged?.Invoke("Perl scripting активен.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or ObjectDisposedException)
        {
            if (_process is { HasExited: false } failedProcess)
            {
                try { failedProcess.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }
            _process?.Dispose();
            _process = null;
            StatusChanged?.Invoke($"Perl не запущен: {ex.Message}");
        }

        await Task.CompletedTask;
    }

    public async Task DispatchEventAsync(string eventName, Guid sessionId, string text)
    {
        if (!IsRunning) return;
        try
        {
            await WriteEventAsync(new { @event = eventName, session = sessionId.ToString("D"), text });
        }
        catch (TimeoutException ex)
        {
            StatusChanged?.Invoke("Perl host не принимает события; процесс остановлен: " + ex.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            StatusChanged?.Invoke("Perl событие не отправлено: " + ex.Message);
        }
    }

    public async Task<PerlInputResult> TransformInputAsync(Guid sessionId, string text, TimeSpan? timeout = null)
    {
        if (!IsRunning) return new PerlInputResult(false, text);
        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<PerlInputResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_inputRequests.TryAdd(id, completion)) return new PerlInputResult(false, text);

        try
        {
            await WriteEventAsync(new { @event = "input", requestId = id, session = sessionId.ToString("D"), text });
            return await completion.Task.WaitAsync(timeout ?? TimeSpan.FromMilliseconds(350));
        }
        catch (TimeoutException) { return new PerlInputResult(false, text); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            return new PerlInputResult(false, text);
        }
        finally { _inputRequests.TryRemove(id, out _); }
    }

    private async Task WriteEventAsync(object payload)
    {
        if (Volatile.Read(ref _stopping) != 0) return;
        if (!await _writeLock.WaitAsync(TimeSpan.FromSeconds(2)))
            throw new TimeoutException("истекло время ожидания очереди Perl.");

        try
        {
            if (Volatile.Read(ref _stopping) != 0) return;
            var process = _process;
            if (process is null || process.HasExited) return;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                var json = JsonSerializer.Serialize(payload);
                await process.StandardInput.WriteLineAsync(json.AsMemory(), timeout.Token);
                await process.StandardInput.FlushAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw new TimeoutException("Perl host перестал читать входные события.");
            }
        }
        finally { _writeLock.Release(); }
    }

    private async Task ReadStdoutAsync(Process process, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(token);
                if (line is null) break;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement.Clone();
                    var type = root.TryGetProperty("type", out var value) ? value.GetString() : "";
                    if (type == "input_result")
                    {
                        var id = root.TryGetProperty("requestId", out var idValue) ? idValue.GetString() : null;
                        if (id is not null && _inputRequests.TryGetValue(id, out var tcs))
                        {
                            var handled = root.TryGetProperty("handled", out var handledValue) && handledValue.GetBoolean();
                            var rewritten = root.TryGetProperty("text", out var textValue) ? textValue.GetString() ?? "" : "";
                            tcs.TrySetResult(new PerlInputResult(handled, rewritten));
                        }
                    }
                    else ActionReceived?.Invoke(root);
                }
                catch (JsonException) { StatusChanged?.Invoke("Perl host прислал некорректное JSON-сообщение."); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            StatusChanged?.Invoke($"Perl output остановлен: {ex.Message}");
        }
    }

    private async Task ReadStderrAsync(Process process, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var line = await process.StandardError.ReadLineAsync(token);
                if (line is null) break;
                StatusChanged?.Invoke("Perl: " + line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }
    }

    private static string? FindPerl()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "perl", "bin", "perl.exe"),
            Path.Combine(AppContext.BaseDirectory, "perl", "perl", "bin", "perl.exe"),
            Path.Combine(AppContext.BaseDirectory, "perl.exe")
        };
        foreach (var candidate in candidates)
            if (File.Exists(candidate)) return candidate;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(directory.Trim('"'), "perl.exe");
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        Interlocked.Exchange(ref _stopping, 1);

        try
        {
            var lockAcquired = await _writeLock.WaitAsync(TimeSpan.FromSeconds(2));
            if (lockAcquired)
            {
                try
                {
                    if (_process is { HasExited: false } process)
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        try
                        {
                            await process.StandardInput.WriteLineAsync("{\"event\":\"shutdown\"}".AsMemory(), timeout.Token);
                            await process.StandardInput.FlushAsync(timeout.Token);
                            process.StandardInput.Close();
                        }
                        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
                        {
                            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                        }
                        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
                    }
                }
                finally { _writeLock.Release(); }
            }
            else if (_process is { HasExited: false } unresponsiveProcess)
            {
                try { unresponsiveProcess.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            }

            if (_process is { HasExited: false } runningProcess)
            {
                try
                {
                    await runningProcess.WaitForExitAsync()
                        .WaitAsync(TimeSpan.FromSeconds(3));
                }
                catch (TimeoutException)
                {
                    try { runningProcess.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                    await runningProcess.WaitForExitAsync();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException or ObjectDisposedException or TimeoutException) { }
        finally
        {
            _lifetime.Cancel();
            foreach (var request in _inputRequests.Values)
                request.TrySetResult(new PerlInputResult(false, string.Empty));
            _inputRequests.Clear();

            var readers = new[] { _stdoutTask, _stderrTask }.Where(task => task is not null).Cast<Task>();
            try { await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (Exception ex) when (ex is TimeoutException or IOException or ObjectDisposedException or InvalidOperationException or OperationCanceledException) { }

            _process?.Dispose();
            _readerLifetime?.Dispose();
            // SemaphoreSlim is managed-only unless its WaitHandle is requested.
            // Keep it undisposed so a late caller that passed the initial
            // stopping check cannot race an ObjectDisposedException.
            _lifetime.Dispose();
        }
    }
}
