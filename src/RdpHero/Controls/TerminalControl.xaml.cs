using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Web.WebView2.Core;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Views.Dialogs;

namespace RdpHero.Controls;

/// <summary>
/// xterm.js terminal hosted in WebView2. Talks to the JS side with
/// WebView2 web messages: JS posts {type: ready|input|resize|ack|copy|paste}, C# posts
/// {type: output|clear|reset|options|paste} (output payload is base64 of UTF-8 bytes).
/// Output goes out one batch at a time; the page acknowledges a batch once it is drawn.
/// All events fire on the UI thread.
/// </summary>
public partial class TerminalControl : UserControl
{
    public TerminalControl() => InitializeComponent();

    /// <summary>Longest input (typing or a paste) accepted in one message from the page.</summary>
    private const int MaxInputChars = 1024 * 1024;

    private const int MaxDimension = 1000;

    private readonly TerminalOutputQueue _output = new(4 * 1024 * 1024, 64 * 1024, TimeSpan.FromMilliseconds(250));
    private int _pumpQueued;
    private bool _pageReady;
    private bool _batchInFlight;
    private CoreWebView2? _core;
    private readonly TaskCompletionSource<(int Cols, int Rows)> _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Ready => _ready.Task;

    /// <summary>True once the page has drawn everything written so far.</summary>
    internal bool IsDrained => _output.Count == 0 && !_batchInFlight;
    private const string Page = "https://terminal.example/index.html";

    /// <summary>Look and clipboard behaviour. Set before <see cref="InitializeAsync()"/>; later changes apply at once.</summary>
    public TerminalSettings Settings { get; set; } = new();

    /// <summary>
    /// Name of the production server behind this terminal, null for others. Line breaks are then always asked
    /// about, whatever the setting says, and the question names the server. Asked at each paste, because folders change.
    /// </summary>
    public Func<string?> GuardedServer { get; set; } = () => null;

    /// <summary>Asks before text with line breaks is pasted. Replaceable for tests.</summary>
    internal Func<string, bool>? ConfirmPaste { get; set; }

    /// <summary>The Windows clipboard. Replaceable, so tests leave the real one alone.</summary>
    internal Func<string> ReadClipboard { get; set; } = Clipboard.GetText;

    internal Action<string> WriteClipboard { get; set; } = Clipboard.SetText;

    /// <summary>Optional logger for startup diagnostics.</summary>
    public LogService? Logger { get; set; }

    public void Close()
    {
        _ready.TrySetCanceled();
        Settings.PropertyChanged -= OnSettingsChanged;
        _core = null;
        _output.Close();
        Web.Dispose();
    }

    /// <summary>Terminal input, including escape sequences.</summary>
    public event Action<string>? InputReceived;

    /// <summary>Terminal was resized (cols, rows).</summary>
    public event Action<int, int>? ResizeReceived;

    /// <summary>The terminal page is gone and cannot show output any more; the session should end.</summary>
    public event Action? Failed;

    /// <summary>
    /// Creates the WebView2 environment, maps the bundled xterm assets to a
    /// virtual host and navigates to the terminal page. Shows an inline
    /// error instead of throwing when the runtime or assets are missing.
    /// </summary>
    public Task<(int Cols, int Rows)> InitializeAsync() =>
        InitializeAsync(Path.Combine(ConfigService.AppDataDir, "webview2"));

    internal async Task<(int Cols, int Rows)> InitializeAsync(string userData)
    {
        try
        {
            string assets = Path.Combine(AppContext.BaseDirectory, "Assets", "xterm");
            if (!File.Exists(Path.Combine(assets, "index.html")))
            {
                throw new FileNotFoundException("Terminal assets were not found next to the executable.", assets);
            }

            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: userData);
            if (_ready.Task.IsCanceled) throw new OperationCanceledException();
            await Web.EnsureCoreWebView2Async(environment);

            _core = Web.CoreWebView2;
            _core.SetVirtualHostNameToFolderMapping(
                "terminal.example",
                assets,
                CoreWebView2HostResourceAccessKind.Deny);
            _core.WebMessageReceived += OnWebMessageReceived;
            _core.NavigationStarting += (_, args) => args.Cancel = args.Uri != Page;
            _core.FrameNavigationStarting += (_, args) => args.Cancel = true; // the page has no frames
            _core.NewWindowRequested += (_, args) => args.Handled = true;
            _core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            _core.Settings.AreDevToolsEnabled = false;
            _core.Settings.AreDefaultContextMenusEnabled = false;
            _core.NavigationCompleted += (_, args) =>
            {
                if (!args.IsSuccess)
                    _ready.TrySetException(new InvalidOperationException($"Terminal navigation failed ({args.WebErrorStatus})."));
            };
            _core.ProcessFailed += (_, args) =>
            {
                if (_ready.TrySetException(new InvalidOperationException($"Terminal runtime failed ({args.ProcessFailedKind}).")))
                    return;
                // Other kinds (GPU, utility process, a busy page) recover by themselves.
                if (args.ProcessFailedKind is CoreWebView2ProcessFailedKind.RenderProcessExited
                    or CoreWebView2ProcessFailedKind.BrowserProcessExited)
                    OnPageGone();
            };
            // The page starts with the right font, so its first size report is already correct.
            await _core.AddScriptToExecuteOnDocumentCreatedAsync($"window.rdpHeroOptions = {JsonSerializer.Serialize(PageOptions())};");
            if (_ready.Task.IsCanceled) throw new OperationCanceledException();
            Settings.PropertyChanged += OnSettingsChanged;
            _core.Navigate(Page);
            return await _ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (Exception ex)
        {
            _ready.TrySetException(ex);
            Logger?.Error("Terminal failed to start", ex);
            ErrorText.Text = "The terminal could not start:\n" + ex.Message;
            Web.Visibility = Visibility.Collapsed;
            ErrorText.Visibility = Visibility.Visible;
            throw;
        }
    }

    private object PageOptions() => new
    {
        fontFamily = $"'{Settings.FontFamily}', 'Cascadia Mono', Consolas, 'Courier New', monospace",
        fontSize = Settings.FontSize,
        scrollback = Settings.Scrollback,
        cursorBlink = Settings.CursorBlink,
        copyOnSelect = Settings.CopyOnSelect,
        rightClickPaste = Settings.RightClickPaste,
    };

    private void OnSettingsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) =>
        Post(new { type = "options", options = PageOptions() });

    /// <summary>
    /// The page never sees the clipboard by itself: it asks, and only gets text the user agreed to paste.
    /// </summary>
    private void PasteFromClipboard()
    {
        string text;
        try { text = ReadClipboard(); }
        catch (System.Runtime.InteropServices.ExternalException) { return; } // another program holds the clipboard
        if (text.Length is 0 or > MaxInputChars || _core == null) return;
        string? production = GuardedServer();
        if ((Settings.WarnBeforeMultilinePaste || production != null) && text.AsSpan().IndexOfAny('\r', '\n') >= 0)
        {
            int lines = text.TrimEnd('\r', '\n').ReplaceLineEndings("\n").Split('\n').Length;
            string message = (lines == 1 ? "The clipboard text ends with a line break." : $"The clipboard holds {lines} lines.") +
                " The other side may run it right away.\n\n" +
                (production == null ? "Paste it?" : $"{production} is a PRODUCTION server. Paste it there?");
            bool agreed = ConfirmPaste?.Invoke(message) ??
                (Window.GetWindow(this) is { } owner && ConfirmDialog.Show(owner, "Paste with line breaks?", message));
            if (!agreed) return;
        }
        Post(new { type = "paste", data = text });
    }

    private void CopyToClipboard(string? text)
    {
        if (text is not { Length: > 0 and <= MaxInputChars }) return;
        try { WriteClipboard(text); }
        catch (System.Runtime.InteropServices.ExternalException) { } // another program holds the clipboard
    }

    private void OnPageGone()
    {
        if (_core == null) return;
        _core = null;
        _output.Close();
        Logger?.Warn("The terminal page stopped working.");
        ErrorText.Text = "The terminal stopped working and the session was closed. Open the connection again.";
        Web.Visibility = Visibility.Collapsed;
        ErrorText.Visibility = Visibility.Visible;
        Failed?.Invoke();
    }

    /// <summary>
    /// Queues output for the page. Call it from the session's reader thread: that thread is briefly held
    /// back when the page cannot keep up. On the UI thread it never waits.
    /// </summary>
    public void Write(byte[] data)
    {
        bool onUi = Dispatcher.CheckAccess();
        _output.Enqueue(data, mayWait: !onUi);
        if (onUi) Pump();
        else if (Interlocked.Exchange(ref _pumpQueued, 1) == 0)
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _pumpQueued, 0);
                Pump();
            });
    }

    public void Write(string text) => Write(Encoding.UTF8.GetBytes(text));

    private void Pump()
    {
        if (_core == null || !_pageReady || _batchInFlight || _output.NextBatch() is not { } batch) return;
        _batchInFlight = true;
        Post(new { type = "output", data = Convert.ToBase64String(batch) });
    }

    internal static bool IsValidSize(int cols, int rows) => cols is >= 1 and <= MaxDimension && rows is >= 1 and <= MaxDimension;

    public void Clear()
    {
        Post(new { type = "clear" });
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (e.Source != Page) return;
        try
        {
            string json = e.WebMessageAsJson;
            if (json.Length > MaxInputChars * 6 + 256) return; // JSON escapes a character to at most six
            using var document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            string type = root.TryGetProperty("type", out var typeElement) ? typeElement.GetString() ?? "" : "";

            switch (type)
            {
                case "error":
                    _ready.TrySetException(new InvalidOperationException(root.GetProperty("message").GetString()));
                    break;

                case "ready":
                    var (cols, rows) = (ReadInt(root, "cols"), ReadInt(root, "rows"));
                    _pageReady = true;
                    _ready.TrySetResult(IsValidSize(cols, rows) ? (cols, rows) : (80, 24));
                    Pump();
                    break;

                case "copy":
                    CopyToClipboard(root.TryGetProperty("data", out var selection) ? selection.GetString() : null);
                    break;

                case "paste":
                    // Later: WebView2 raises no further events while a dialog runs inside this handler.
                    Dispatcher.BeginInvoke(PasteFromClipboard);
                    break;

                case "ack":
                    _batchInFlight = false;
                    Pump();
                    break;

                case "input":
                    if (root.TryGetProperty("data", out var dataElement) &&
                        dataElement.GetString() is { Length: > 0 and <= MaxInputChars } input)
                    {
                        InputReceived?.Invoke(input);
                    }

                    break;

                case "resize":
                    var (newCols, newRows) = (ReadInt(root, "cols"), ReadInt(root, "rows"));
                    if (IsValidSize(newCols, newRows)) ResizeReceived?.Invoke(newCols, newRows);
                    break;
            }
        }
        catch
        {
            // Malformed or unexpected message: ignore.
        }
    }

    private static int ReadInt(JsonElement root, string property)
    {
        return root.TryGetProperty(property, out var value) && value.TryGetInt32(out int result)
            ? result
            : 0;
    }

    private void Post(object message)
    {
        CoreWebView2? core = _core;
        if (core == null)
        {
            return;
        }

        string json = JsonSerializer.Serialize(message);
        if (Dispatcher.CheckAccess())
        {
            core.PostWebMessageAsJson(json);
        }
        else
        {
            Dispatcher.BeginInvoke(() => _core?.PostWebMessageAsJson(json));
        }
    }
}