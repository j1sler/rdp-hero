namespace RdpHero.Views;

/// <param name="Environment">What the server counted as when the session started.</param>
public sealed record LiveServer(string Host, Models.HostEnvironment Environment);

/// <summary>
/// Implemented by every tab content view so the tab can clean up
/// (disconnect, close streams, zero secrets) when it closes.
/// </summary>
public interface ISessionView
{
    void Cleanup();

    /// <summary>True while closing the tab would end a live session.</summary>
    bool IsConnected => false;

    /// <summary>What a live session is connected to. Editing, moving or deleting its connection changes nothing about it.</summary>
    LiveServer? Live => null;
}