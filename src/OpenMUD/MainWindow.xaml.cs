using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OpenMUD.Core;
using OpenMUD.Scripting;

namespace OpenMUD;

public partial class MainWindow : Window
{
    private const int MaxSessions = 32;
    private const int MaxScriptTimers = 256;
    private const int MaxOutputBlocks = 2500;
    private const long MaxOutputBytes = 2 * 1024 * 1024;
    private sealed record QueuedUiEvent(Guid SessionId, MudEvent Event);

    private sealed class SessionViewModel : INotifyPropertyChanged
    {
        private const long MaxHistoryBytes = 2 * 1024 * 1024;
        private readonly object _lifecycleSync = new();
        private string _displayName;
        private long _historyBytes;
        private bool _logClosed;
        private int _disposed;
        private Task? _closeLogTask;
        private Task? _disposeTask;

        public Guid Id { get; }
        public MudSession Session { get; }
        public Queue<MudEvent> History { get; } = new();
        public StreamWriter? LogWriter { get; }
        public SemaphoreSlim LogLock { get; } = new(1, 1);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
        public event PropertyChangedEventHandler? PropertyChanged;

        public string DisplayName
        {
            get => _displayName;
            set { _displayName = value; OnPropertyChanged(); }
        }

        public SessionViewModel(string name, MudSession session, StreamWriter? logWriter)
        {
            Id = session.Id; Session = session; LogWriter = logWriter; _displayName = name;
        }

        public void AddHistory(MudEvent item)
        {
            History.Enqueue(item);
            _historyBytes += EstimateEventMemoryBytes(item);
            while (History.Count > 2500 || _historyBytes > MaxHistoryBytes)
            {
                var removed = History.Dequeue();
                _historyBytes -= EstimateEventMemoryBytes(removed);
            }
        }

        public async Task LogAsync(string text)
        {
            if (LogWriter is null) return;
            await LogLock.WaitAsync();
            try
            {
                if (!_logClosed) await LogWriter.WriteLineAsync(text);
            }
            catch (IOException) { }
            finally { LogLock.Release(); }
        }

        public Task CloseLogAsync()
        {
            lock (_lifecycleSync)
                return _closeLogTask ??= CloseLogCoreAsync();
        }

        private async Task CloseLogCoreAsync()
        {
            if (LogWriter is null) return;
            await LogLock.WaitAsync();
            try
            {
                _logClosed = true;
                await LogWriter.FlushAsync();
                await LogWriter.DisposeAsync();
            }
            catch (IOException) { _logClosed = true; }
            finally { LogLock.Release(); }
        }

        public Task DisposeAsync()
        {
            lock (_lifecycleSync)
                return _disposeTask ??= DisposeCoreAsync();
        }

        private async Task DisposeCoreAsync()
        {
            try { await Session.DisposeAsync(); }
            finally
            {
                await CloseLogAsync();
                Volatile.Write(ref _disposed, 1);
            }
        }

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    private static long EstimateEventMemoryBytes(MudEvent item)
    {
        long size = 128 + item.Text.Length * 2L;
        if (item.Segments is not null)
            foreach (var segment in item.Segments)
                size += 48 + segment.Text.Length * 2L;
        return size;
    }

    private readonly ObservableCollection<SessionViewModel> _sessions = [];
    private readonly Queue<long> _outputBlockSizes = new();
    private long _outputBytes;
    private readonly Channel<QueuedUiEvent> _uiQueue = Channel.CreateBounded<QueuedUiEvent>(
        new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true, SingleWriter = false });
    private readonly ProfileStore _profileStore = new();
    private readonly PerlScriptEngine _scripts = new();
    private readonly List<ServerProfile> _profiles = [];
    private readonly DispatcherTimer _flushTimer;
    private string _lastMessageText = "";
    private bool _closing;
    private readonly List<string> _commandHistory = [];
    private int _commandHistoryIndex;
    private readonly CancellationTokenSource _windowLifetime = new();
    private Task? _backgroundInitializationTask;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _scriptTimers = new();

    public MainWindow()
    {
        InitializeComponent();
        SessionList.ItemsSource = _sessions;
        AutomationProperties.SetLiveSetting(LiveAnnouncement, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(LiveAnnouncement, "Последнее сообщение сервера");
        _flushTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _flushTimer.Tick += (_, _) => DrainUiQueue();
        _flushTimer.Start();
        _scripts.StatusChanged += message =>
        {
            if (_closing || Dispatcher.HasShutdownStarted) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_closing) return;
                    StatusText.Text = message;
                    Announce(message);
                }));
            }
            catch (InvalidOperationException) { }
        };
        _scripts.ActionReceived += HandleScriptAction;
        Loaded += MainWindow_Loaded;
        InputBox.Focus();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Let WPF finish showing and rendering the window before disk and
        // child-process initialization begins.
        Loaded -= MainWindow_Loaded;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            if (!_closing)
                _backgroundInitializationTask = InitializeBackgroundServicesAsync();
        }));
    }

    private async Task InitializeBackgroundServicesAsync()
    {
        try
        {
            _profiles.AddRange(await _profileStore.LoadAsync());
            ProfileBox.ItemsSource = _profiles;
            StatusText.Text = "Готово. Для подключения укажите адрес и порт.";

            // Process.Start for the portable Perl runtime is synchronous.
            // Keep it off the UI thread so a slow runtime cannot hide/freeze
            // the already-visible client window.
            await Task.Run(() => _scripts.StartAsync());
        }
        catch (Exception exception)
        {
            App.WriteStartupDiagnostic(exception, "Background service initialization failed");
            StatusText.Text = "Клиент открыт, но не удалось запустить одну из фоновых служб.";
            Announce(StatusText.Text + " " + exception.Message);
        }
    }

    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        while (_sessions.Count >= MaxSessions)
        {
            var retired = _sessions.FirstOrDefault(session => session.IsDisposed);
            if (retired is null)
            {
                StatusText.Text = $"Достигнут предел подключений: {MaxSessions}. Сначала отключите лишние активные подключения.";
                Announce(StatusText.Text);
                return;
            }

            _sessions.Remove(retired);
        }

        var host = HostBox.Text.Trim();
        if (host.Length == 0 || !int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            StatusText.Text = "Проверьте адрес и порт (1–65535).";
            return;
        }

        var name = string.IsNullOrWhiteSpace(ProfileBox.Text) ? $"{host}:{port}" : ProfileBox.Text.Trim();
        SessionViewModel? viewModel = null;
        var logDirectory = Path.Combine(ProfileStore.AppDirectory, "logs");
        var logPath = Path.Combine(logDirectory, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");
        StreamWriter? writer = null;
        try
        {
            Directory.CreateDirectory(logDirectory);
            writer = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.Read,
                32 * 1024, FileOptions.Asynchronous), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Журналирование отключено: {ex.Message}";
            Announce(StatusText.Text);
        }

        var session = new MudSession(name, host, port, async mudEvent =>
        {
            if (mudEvent.Kind == MudEventKind.Message)
            {
                await viewModel!.LogAsync(mudEvent.Text);
                await _scripts.DispatchEventAsync("message", viewModel.Id, mudEvent.Text);
            }
            else if (mudEvent.Kind == MudEventKind.Connected)
                await _scripts.DispatchEventAsync("connected", viewModel!.Id, mudEvent.Text);
            else if (mudEvent.Kind == MudEventKind.Disconnected)
                await _scripts.DispatchEventAsync("disconnected", viewModel!.Id, mudEvent.Text);
            else if (mudEvent.Kind == MudEventKind.Gmcp)
                await _scripts.DispatchEventAsync("gmcp", viewModel!.Id, mudEvent.Text);
            await _uiQueue.Writer.WriteAsync(new QueuedUiEvent(viewModel!.Id, mudEvent));
        });
        viewModel = new SessionViewModel(name, session, writer);
        _sessions.Add(viewModel);
        SessionList.SelectedItem = viewModel;
        StatusText.Text = $"Подключение к {host}:{port}…";

        try
        {
            await session.ConnectAsync();
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or InvalidOperationException or ArgumentException or IOException)
        {
            StatusText.Text = ex.Message;
            Announce(ex.Message);
            if (viewModel is not null)
            {
                _sessions.Remove(viewModel);
                await viewModel.DisposeAsync();
            }
        }
        InputBox.Focus();
    }

    private void DrainUiQueue()
    {
        var count = 0;
        var shouldScroll = false;
        while (count++ < 250 && _uiQueue.Reader.TryRead(out var queued))
        {
            var vm = _sessions.FirstOrDefault(s => s.Id == queued.SessionId);
            if (vm is null) continue;
            var item = queued.Event;

            if (item.Kind == MudEventKind.Message)
            {
                vm.AddHistory(item);
                if (SessionList.SelectedItem == vm)
                {
                    AppendMessage(item);
                    shouldScroll = true;
                }
                // Every received message is exposed through UI Automation; never throttle or truncate it.
                Announce(item.Text);
            }
            else
            {
                if (item.Kind == MudEventKind.Connected) vm.DisplayName = "● " + vm.Session.Name;
                if (item.Kind == MudEventKind.Disconnected) vm.DisplayName = "○ " + vm.Session.Name;
                if (SessionList.SelectedItem == vm)
                {
                    AppendStatus(item.Text, item.Kind == MudEventKind.Error);
                    shouldScroll = true;
                    StatusText.Text = item.Text;
                }
                if (item.Kind is MudEventKind.Connected or MudEventKind.Disconnected or MudEventKind.Error)
                    Announce(item.Text);
                if (item.Kind == MudEventKind.Disconnected)
                    _ = DisposeSessionQuietlyAsync(vm);
            }
        }

        if (shouldScroll) Output.ScrollToEnd();
    }

    private async Task DisposeSessionQuietlyAsync(SessionViewModel vm)
    {
        try { await vm.DisposeAsync(); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            StatusText.Text = $"Ошибка освобождения ресурсов подключения: {ex.Message}";
            Announce(StatusText.Text);
        }
    }

    private void AppendMessage(MudEvent item)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 3) };
        var segments = item.Segments ?? [new AnsiSegment(item.Text, null, false)];
        if (segments.Count <= 512)
        {
            foreach (var segment in segments)
            {
                var brush = segment.Rgb is int rgb
                    ? new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb))
                    : Brushes.Gainsboro;
                paragraph.Inlines.Add(new Run(segment.Text)
                {
                    Foreground = brush,
                    FontWeight = segment.Bold ? FontWeights.Bold : FontWeights.Normal
                });
            }
        }
        else
        {
            // Pathological ANSI streams can fragment one packet into thousands
            // of tiny runs. Keep the text, but render that packet as plain text.
            paragraph.Inlines.Add(new Run(item.Text));
        }
        Output.Document.Blocks.Add(paragraph);
        TrackOutputBlock(EstimateEventMemoryBytes(item));
    }

    private void AppendStatus(string text, bool error = false)
    {
        var paragraph = new Paragraph { Margin = new Thickness(0, 4, 0, 4) };
        paragraph.Inlines.Add(new Run(text)
        {
            Foreground = error ? Brushes.OrangeRed : Brushes.LightSkyBlue,
            FontWeight = FontWeights.SemiBold
        });
        Output.Document.Blocks.Add(paragraph);
        TrackOutputBlock(128 + text.Length * 2L);
    }

    private void TrackOutputBlock(long sizeBytes)
    {
        _outputBlockSizes.Enqueue(sizeBytes);
        _outputBytes += sizeBytes;
        while ((_outputBlockSizes.Count > MaxOutputBlocks || _outputBytes > MaxOutputBytes)
               && Output.Document.Blocks.FirstBlock is not null)
        {
            Output.Document.Blocks.Remove(Output.Document.Blocks.FirstBlock);
            _outputBytes -= _outputBlockSizes.Dequeue();
        }
    }

    private void Announce(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        // Preserve the complete payload. NVDA receives one UIA live-region event per event.
        var value = text;
        _lastMessageText = value;
        LiveAnnouncement.Text = value;
        var peer = UIElementAutomationPeer.FromElement(LiveAnnouncement)
                   ?? UIElementAutomationPeer.CreatePeerForElement(LiveAnnouncement);
        peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private void ProfileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfileBox.SelectedItem is ServerProfile profile)
        {
            HostBox.Text = profile.Host;
            PortBox.Text = profile.Port.ToString();
        }
    }

    private void SessionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Output.Document = new FlowDocument();
        _outputBlockSizes.Clear();
        _outputBytes = 0;
        if (SessionList.SelectedItem is not SessionViewModel vm) return;
        foreach (var item in vm.History)
        {
            if (item.Kind == MudEventKind.Message) AppendMessage(item);
            else AppendStatus(item.Text, item.Kind == MudEventKind.Error);
        }
        Output.ScrollToEnd();
        InputBox.Focus();
    }

    private async void InputBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            await SendInputAsync();
        }
        else if (e.Key == Key.Up && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (_commandHistory.Count > 0)
            {
                _commandHistoryIndex = Math.Max(0, _commandHistoryIndex - 1);
                InputBox.Text = _commandHistory[_commandHistoryIndex];
                InputBox.CaretIndex = InputBox.Text.Length;
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Down && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (_commandHistory.Count > 0)
            {
                _commandHistoryIndex = Math.Min(_commandHistory.Count, _commandHistoryIndex + 1);
                InputBox.Text = _commandHistoryIndex == _commandHistory.Count ? "" : _commandHistory[_commandHistoryIndex];
                InputBox.CaretIndex = InputBox.Text.Length;
            }
            e.Handled = true;
        }
    }

    private async Task SendInputAsync()
    {
        if (SessionList.SelectedItem is not SessionViewModel vm || !vm.Session.IsConnected)
        {
            StatusText.Text = "Сначала подключитесь к серверу.";
            return;
        }

        var original = InputBox.Text;
        if (string.IsNullOrWhiteSpace(original)) return;
        if (original.Length > 16384)
        {
            StatusText.Text = "Команда слишком длинная (максимум 16 384 символа).";
            Announce(StatusText.Text);
            return;
        }
        InputBox.Clear();
        _commandHistory.Add(original);
        if (_commandHistory.Count > 200) _commandHistory.RemoveAt(0);
        _commandHistoryIndex = _commandHistory.Count;

        var transformed = await _scripts.TransformInputAsync(vm.Id, original);
        if (transformed.Handled) return;
        try
        {
            await vm.Session.SendTextAsync(transformed.Text);
            if (!vm.Session.ServerEcho)
            {
                var echo = "> " + transformed.Text;
                await vm.LogAsync(echo);
                await _uiQueue.Writer.WriteAsync(new QueuedUiEvent(vm.Id,
                    new MudEvent(MudEventKind.Message, echo, [new AnsiSegment(echo, 0x8EC07C, false)])));
            }
            await _scripts.DispatchEventAsync("command", vm.Id, transformed.Text);
        }
        catch (Exception ex) when (ex is SocketException or InvalidOperationException or OperationCanceledException)
        {
            StatusText.Text = $"Не удалось отправить команду: {ex.Message}";
            Announce(StatusText.Text);
        }
        InputBox.Focus();
    }

    private async void Disconnect_Click(object sender, RoutedEventArgs e)
    {
        if (SessionList.SelectedItem is SessionViewModel vm)
        {
            await vm.DisposeAsync();
            StatusText.Text = "Подключение отключено.";
        }
    }

    private async void SaveProfile_Click(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        if (host.Length == 0 || !int.TryParse(PortBox.Text, out var port) || port is < 1 or > 65535)
        {
            StatusText.Text = "Укажите корректные адрес и порт.";
            return;
        }
        var name = string.IsNullOrWhiteSpace(ProfileBox.Text) ? $"{host}:{port}" : ProfileBox.Text.Trim();
        var index = _profiles.FindIndex(p => p.Host.Equals(host, StringComparison.OrdinalIgnoreCase) && p.Port == port);
        var profile = new ServerProfile(name, host, port);
        if (index >= 0) _profiles[index] = profile; else _profiles.Add(profile);
        try
        {
            await _profileStore.SaveAsync(_profiles);
            ProfileBox.Items.Refresh();
            StatusText.Text = "Профиль сохранён.";
        }
        catch (IOException ex) { StatusText.Text = $"Не удалось сохранить профиль: {ex.Message}"; Announce(StatusText.Text); }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.F6)
        {
            FocusNextRegion();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.Tab)
        {
            if (_sessions.Count > 1)
                SessionList.SelectedIndex = (SessionList.SelectedIndex - 1 + _sessions.Count) % _sessions.Count;
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.Tab)
        {
            if (_sessions.Count > 1)
                SessionList.SelectedIndex = (SessionList.SelectedIndex + 1) % _sessions.Count;
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.R)
        {
            if (!string.IsNullOrWhiteSpace(_lastMessageText)) Announce(_lastMessageText);
            else StatusText.Text = "Пока нет сообщений для повтора.";
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.L)
        {
            Output.Focus();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.I)
        {
            InputBox.Focus();
            e.Handled = true;
        }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.D1) { HostBox.Focus(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.D2) { PortBox.Focus(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.D3) { ProfileBox.Focus(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.D4) { SessionList.Focus(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.D5) { Output.Focus(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.D6) { InputBox.Focus(); e.Handled = true; }
        else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.W)
        {
            Disconnect_Click(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.F1)
        {
            MessageBox.Show(this,
                "OpenMUD — доступный MUD-клиент для NVDA.\n\nEnter — отправить команду.\nF6 — перейти к следующей области.\nAlt+1…6 — адрес, порт, профиль, подключения, история, ввод.\nCtrl+Tab / Ctrl+Shift+Tab — следующее / предыдущее подключение.\nCtrl+L — перейти к истории. Ctrl+I — перейти к вводу. Ctrl+R — повторить последнее сообщение.\nCtrl+W — отключить выбранную сессию.\n\nЖурналы: AppData\\Roaming\\OpenMUD\\logs. Профили: profiles.json. Perl-скрипт: AppData\\Roaming\\OpenMUD\\scripts\\main.pl.",
                "Справка OpenMUD", MessageBoxButton.OK, MessageBoxImage.Information);
            e.Handled = true;
        }
    }

    private void FocusNextRegion()
    {
        UIElement[] regions = [HostBox, PortBox, ProfileBox, SessionList, Output, InputBox];
        var current = Array.FindIndex(regions, element => element.IsKeyboardFocusWithin);
        regions[(current + 1) % regions.Length].Focus();
    }

    private void HandleScriptAction(JsonElement action)
    {
        if (_closing || Dispatcher.HasShutdownStarted) return;
        if (!action.TryGetProperty("type", out var typeElement)) return;
        var type = typeElement.GetString() ?? "";
        var id = Guid.Empty;
        if (action.TryGetProperty("session", out var sessionElement))
            Guid.TryParse(sessionElement.GetString(), out id);
        var text = action.TryGetProperty("text", out var textElement) ? textElement.GetString() ?? "" : "";

        try
        {
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                if (_closing) return;
                var vm = _sessions.FirstOrDefault(s => s.Id == id);
            switch (type)
            {
                case "send" when vm is not null && vm.Session.IsConnected:
                    try { await vm.Session.SendTextAsync(text); }
                    catch (Exception ex) { StatusText.Text = "Perl send: " + ex.Message; }
                    break;
                case "echo" when vm is not null:
                    await _uiQueue.Writer.WriteAsync(new QueuedUiEvent(vm.Id,
                        new MudEvent(MudEventKind.Message, text, [new AnsiSegment(text, 0x8EC07C, false)])));
                    break;
                case "log":
                    StatusText.Text = "Perl: " + text;
                    break;
                case "timer":
                    var seconds = action.TryGetProperty("seconds", out var value) ? value.GetInt32() : 1;
                    _ = RunScriptTimerAsync(Math.Clamp(seconds, 1, 86400), id, text);
                    break;
            }
            }));
        }
        catch (InvalidOperationException) { }
    }

    private async Task RunScriptTimerAsync(int seconds, Guid sessionId, string text)
    {
        if (_scriptTimers.Count >= MaxScriptTimers) return;
        var timerId = Guid.NewGuid();
        var timerLifetime = CancellationTokenSource.CreateLinkedTokenSource(_windowLifetime.Token);
        if (!_scriptTimers.TryAdd(timerId, timerLifetime)) { timerLifetime.Dispose(); return; }
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), timerLifetime.Token);
            if (!_closing) await _scripts.DispatchEventAsync("timer", sessionId, text);
        }
        catch (OperationCanceledException) { }
        finally { _scriptTimers.TryRemove(timerId, out _); timerLifetime.Dispose(); }
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closing) return;
        e.Cancel = true;
        _closing = true;
        _windowLifetime.Cancel();
        foreach (var timer in _scriptTimers.Values) timer.Cancel();
        if (_backgroundInitializationTask is not null)
            await _backgroundInitializationTask;

        foreach (var vm in _sessions)
            await vm.DisposeAsync();
        await _scripts.DisposeAsync();
        _flushTimer.Stop();
        _uiQueue.Writer.TryComplete();
        _windowLifetime.Dispose();
        Close();
    }
}
