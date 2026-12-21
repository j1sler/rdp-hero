namespace RdpHero.Views;

/// <summary>
/// Implemented by every tab content view so the tab can clean up
/// (disconnect, close streams, zero secrets) when it closes.
/// </summary>
public interface ISessionView
{
    void Cleanup();
}