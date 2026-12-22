using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;

namespace RdpHero.Models;

/// <summary>When Passbolt locks by itself, apart from typed passwords and open sessions.</summary>
public enum PassboltLock
{
    /// <summary>Only when everything locks: idle, Windows lock, minimizing if chosen, the Lock button.</summary>
    WithEverything,
    AfterOneMinute,
    AfterFiveMinutes,
    AfterEachConnection,
}

/// <summary>Redirection and display choices a new RDP connection starts with. Existing ones keep theirs.</summary>
public sealed class RdpDefaults
{
    public bool RedirectClipboard { get; set; }

    public bool RedirectPrinters { get; set; }

    public bool RedirectDrives { get; set; }

    public bool MultiMonitor { get; set; }

    public RdpDefaults Copy() => (RdpDefaults)MemberwiseClone();

    public RdpConnection ApplyTo(RdpConnection connection)
    {
        connection.RedirectClipboard = RedirectClipboard;
        connection.RedirectPrinters = RedirectPrinters;
        connection.RedirectDrives = RedirectDrives;
        connection.MultiMonitor = MultiMonitor;
        return connection;
    }
}

/// <summary>
/// Look and behaviour of SSH and serial terminals. Open terminals follow changes at once.
/// Setters limit the values, because config.json can be edited by hand.
/// </summary>
public sealed partial class TerminalSettings : ObservableObject
{
    public const string DefaultFont = "Cascadia Mono";

    private string _fontFamily = DefaultFont;
    private int _fontSize = 14;
    private int _scrollback = 5000;
    private bool _cursorBlink = true;
    private bool _copyOnSelect;
    private bool _rightClickPaste = true;
    private bool _warnBeforeMultilinePaste = true;

    // The name ends up inside a CSS font list.
    [GeneratedRegex(@"^[\p{L}\p{N} _-]{1,64}$")]
    private static partial Regex FontName();

    public string FontFamily
    {
        get => _fontFamily;
        set => SetProperty(ref _fontFamily, value != null && FontName().IsMatch(value) ? value : DefaultFont);
    }

    public int FontSize
    {
        get => _fontSize;
        set => SetProperty(ref _fontSize, Math.Clamp(value, 8, 32));
    }

    /// <summary>Lines kept above the visible screen.</summary>
    public int Scrollback
    {
        get => _scrollback;
        set => SetProperty(ref _scrollback, Math.Clamp(value, 100, 100_000));
    }

    public bool CursorBlink
    {
        get => _cursorBlink;
        set => SetProperty(ref _cursorBlink, value);
    }

    public bool CopyOnSelect
    {
        get => _copyOnSelect;
        set => SetProperty(ref _copyOnSelect, value);
    }

    /// <summary>Right-click copies the selection, or pastes when nothing is selected.</summary>
    public bool RightClickPaste
    {
        get => _rightClickPaste;
        set => SetProperty(ref _rightClickPaste, value);
    }

    /// <summary>Ask before pasting text with line breaks: a shell can run each line at once.</summary>
    public bool WarnBeforeMultilinePaste
    {
        get => _warnBeforeMultilinePaste;
        set => SetProperty(ref _warnBeforeMultilinePaste, value);
    }
}
