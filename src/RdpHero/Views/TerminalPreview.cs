using System.Text;
using System.Windows;
using System.Windows.Controls;
using RdpHero.Controls;
using RdpHero.Services;

namespace RdpHero.Views;

/// <summary>Local xterm exercise. Input is never passed to a shell.</summary>
internal sealed class TerminalPreview : UserControl, ISessionView
{
    private readonly TerminalControl _terminal = new();
    private readonly StringBuilder _line = new();
    private const string Prompt = "\x1b[96moffline\x1b[0m > ";

    private readonly string _browserDirectory;
    internal Task Ready => _terminal.Ready;

    public TerminalPreview(AppServices services)
    {
        Content = _terminal;
        _terminal.Logger = services.Log;
        _terminal.Settings = services.Config.Terminal;
        _browserDirectory = services.ConfigService.BrowserDirectory;
        Loaded += Start;
    }

    private async void Start(object sender, RoutedEventArgs e)
    {
        Loaded -= Start;
        try
        {
            await _terminal.InitializeAsync(_browserDirectory);
            _terminal.InputReceived += Input;
            _terminal.Write("Offline terminal   \u00b7   Local preview only\r\nTry help, date, echo or clear.\r\n\r\n" + Prompt);
        }
        catch (Exception ex) { _terminal.Logger?.Error("Preview unavailable", ex); }
    }

    private void Input(string text)
    {
        if (text.StartsWith('\x1b')) return;
        foreach (var c in text)
        {
            if (c is '\r' or '\n')
            {
                string command = _line.ToString().Trim();
                _line.Clear();
                string response = command switch
                {
                    "" => "",
                    "help" => "help  \u00b7  date  \u00b7  echo <text>  \u00b7  clear\r\n",
                    "date" => $"{DateTime.Now:F}\r\n",
                    "clear" => "\x1b[2J\x1b[H",
                    _ when command.StartsWith("echo ") => command[5..] + "\r\n",
                    _ => "Unknown preview command. Type help.\r\n"
                };
                _terminal.Write("\r\n" + response + Prompt);
            }
            else if (c == '\x7f' && _line.Length > 0)
            {
                _line.Length--;
                _terminal.Write("\b \b");
            }
            else if (!char.IsControl(c) && _line.Length < 512)
            {
                _line.Append(c);
                _terminal.Write(c.ToString());
            }
        }
    }

    public void Cleanup()
    {
        _line.Clear();
        _terminal.Close();
    }
}
