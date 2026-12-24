using System.Net.Sockets;

namespace RdpHero.Services;

/// <summary>A sign-in that must not disturb the user would have to ask something.</summary>
public sealed class UserNeededException() : Exception("The sign-in needs you.");

/// <summary>Who signed in to one server.</summary>
/// <param name="Identity">Everything that decides which password is sent: the username and the Passbolt entry or saved account.</param>
/// <param name="Who">The same for the user, with where it came from.</param>
/// <param name="Typed">The user typed it for this very attempt.</param>
public sealed record SignedIn(string Identity, string Who, bool Typed = false);

/// <summary>
/// Waits until a server answers again and then connects one tab again. Only knocks on the port while it waits.
///
/// It never signs in after RDP Hero locked, and never opens a prompt by itself: a password prompt that appears while
/// someone types elsewhere could catch the wrong text. In both cases it says that the server is back and leaves the
/// rest to the user. UI thread only.
/// </summary>
public sealed class SessionReconnector(AppServices services, string server, Action<string> status, Action stateChanged, Func<Task> connectQuietly)
    : IDisposable
{
    /// <summary>Sign-ins in a row without a stable session. Limits lockouts and flapping connections.</summary>
    internal const int MaxAttempts = 5;

    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(1), Stable = TimeSpan.FromMinutes(1);

    private CancellationTokenSource? _waiting;
    private DateTime _connectedAt;
    private int _attempts;
    private int _lockCount = services.Credentials.Generation; // when the user last connected here
    private bool _byHand;
    private Dictionary<string, SignedIn>? _last; // by server, for the last session here

    /// <summary>Replaceable for tests.</summary>
    internal Func<string, int, CancellationToken, Task<bool>> Knock { get; set; } = KnockAsync;

    internal Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    internal Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

    public bool IsWaiting => _waiting != null;

    /// <summary>
    /// Call when the user starts to connect. A lock at any time after that, also while the session is fine, ends the right
    /// to sign in again without them.
    /// </summary>
    public void UserConnects()
    {
        Stop();
        _lockCount = services.Credentials.Generation;
    }

    /// <summary>True once RDP Hero locked after the user last connected here.</summary>
    public bool LockedSince => _lockCount != services.Credentials.Generation;

    /// <summary>Still allowed to sign in without the user? Ask again right before anything is sent.</summary>
    public bool MaySignIn => !LockedSince && (_byHand || services.Config.Ui.AutoReconnect);

    /// <param name="stops">Every server that was signed in to.</param>
    public void SessionStarted(params (string Server, SignedIn By)[] stops)
    {
        _connectedAt = Now();
        _byHand = false;
        _last = new Dictionary<string, SignedIn>(StringComparer.OrdinalIgnoreCase); // "SRV01" is srv01
        foreach (var (at, by) in stops) _last[at.Trim()] = by;
    }

    /// <summary>
    /// Passbolt can offer another entry for the same server than it did when the user connected. Without the user, only the
    /// sign-in that worked before goes out again. True when the last session here did not sign in to that server.
    /// </summary>
    public bool IsSameSignIn(SignedIn now, string server) =>
        _last == null || !_last.TryGetValue(server.Trim(), out var was) || was.Identity == now.Identity;

    /// <summary>
    /// For an attempt of the user: asks when it would send something else to a server than the last session here, unless they
    /// just typed it. False stops.
    /// </summary>
    public bool MayUse(SignedIn now, string server)
    {
        if (now.Typed || IsSameSignIn(now, server)) return true;
        var was = _last![server.Trim()];
        // Two entries can have the same name and username.
        static string Id(SignedIn by) => " " + by.Identity[(by.Identity.IndexOf('\n') + 1)..].Replace('\n', ' ').Trim();
        bool alike = was.Who == now.Who;
        return services.Dialogs.Confirm("Another sign-in than before",
            $"The sign-in for {server} is another one than in your last session, because the connection was changed or Passbolt has a better match.\n\n" +
            $"Before: {was.Who}{(alike ? Id(was) : "")}\nNow: {now.Who}{(alike ? Id(now) : "")}\n\n" +
            "Use the new one? Choose No and edit the connection to pin the right one.");
    }

    /// <summary>Call when the user disconnects or stops waiting.</summary>
    public void Stop()
    {
        _attempts = 0;
        _byHand = false;
        End();
    }

    private void End()
    {
        var waiting = _waiting;
        _waiting = null;
        waiting?.Cancel();
        if (waiting != null) stateChanged();
    }

    /// <summary>The network dropped a session, or an attempt of this class could not reach the server.</summary>
    /// <returns>False when it tried often enough and leaves it to the user.</returns>
    public bool ConnectionLost(string host, int port)
    {
        if (_connectedAt != default && Now() - _connectedAt >= Stable) _attempts = 0;
        _connectedAt = default;
        if (_attempts >= MaxAttempts) return false;
        _ = WaitAsync(host, port, $"Connection to {server} lost.", restarting: false);
        return true;
    }

    /// <summary>The user wants to be connected once a restarting server is back.</summary>
    public void WaitForRestart(string host, int port)
    {
        UserConnects();
        _byHand = true; // until the session is up; what happens to that one is a new question
        _ = WaitAsync(host, port, "", restarting: true);
    }

    private async Task WaitAsync(string host, int port, string reason, bool restarting)
    {
        End();
        using var waiting = new CancellationTokenSource();
        _waiting = waiting;
        stateChanged();
        void Report() => status((LockedSince
            ? $"{reason} Waiting for {server}. RDP Hero locked, so it will not sign in by itself."
            : $"{reason} Waiting for {server} to answer...").TrimStart());
        // Counts as a sign-in under way, so the idle lock also covers it.
        var pending = services.BeginSignIn(() => { if (_waiting == waiting) Report(); }, needsPassbolt: () => false);
        try
        {
            Report();
            var giveUp = Now() + GiveUpAfter;
            // A server that is shutting down still answers for a while: wait first, then want it to answer twice.
            await Delay(restarting ? TimeSpan.FromSeconds(15) : TimeSpan.FromSeconds(2), waiting.Token);
            int needed = restarting ? 2 : 1;
            for (int answers = 0, tries = 0; ; tries++)
            {
                answers = await Knock(host, port, waiting.Token) ? answers + 1 : 0;
                waiting.Token.ThrowIfCancellationRequested();
                if (answers >= needed) break;
                if (Now() > giveUp)
                {
                    status($"{server} did not answer for an hour. Select Connect to try again.");
                    return;
                }
                await Delay(TimeSpan.FromSeconds(Math.Min(30, 3 + tries * 2)), waiting.Token);
            }
            if (!MaySignIn)
            {
                status($"{server} answers again. Select Connect to sign in.");
                return;
            }
        }
        catch (OperationCanceledException) { return; }
        finally
        {
            pending.Dispose();
            if (_waiting == waiting)
            {
                _waiting = null;
                stateChanged();
            }
        }
        _attempts++;
        await connectQuietly();
    }

    public void Dispose() => End();

    private static async Task<bool> KnockAsync(string host, int port, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, limit.Token);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ArgumentException) { return false; }
    }
}
