using System.Runtime.InteropServices;
using System.Windows.Forms;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Controls;

// MsRdpClient10NotSafeForScripting, registered by Windows in mstscax.dll.
// Keep COM access on the owning STA. Each attempt gets a fresh control.
internal sealed class RdpHost() : AxHost("A0C63C30-F08D-4AB4-907C-34905D770C7D")
{
    private static readonly Guid EventInterface = new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6");

    // IMsTscAxEvents dispatch ids.
    private const int DispLoginComplete = 3;
    private const int DispDisconnected = 4;
    private const int DispRequestGoFullScreen = 8;
    private const int DispRequestLeaveFullScreen = 9;

    private object ControlObject => GetOcx() ?? throw new InvalidOperationException("RDP control is unavailable.");
    private dynamic Client => ControlObject;
    private bool _containerFullScreen;

    /// <summary>
    /// True when RDP Hero, not the control, draws full screen. The control then only
    /// raises requests (button, Ctrl+Alt+Break) and keeps hooking Windows keys.
    /// </summary>
    internal bool ContainerHandlesFullScreen => _containerFullScreen;

    internal void Configure(RdpConnection profile, int width, int height, uint scalePercent = 100, string? title = null)
    {
        if (profile.RemoteCredentialGuard && profile.RestrictedAdmin)
            throw new InvalidOperationException("Choose one Windows authentication mode.");
        dynamic client = Client;
        client.Server = profile.Host;
        client.DesktopWidth = ClampDimension(width);
        client.DesktopHeight = ClampDimension(height);
        client.ColorDepth = 32;
        client.FullScreenTitle = title ?? $"{profile.Name} - RDP Hero";
        dynamic options = client.AdvancedSettings9;
        options.RDPPort = profile.Port;
        options.EnableCredSspSupport = true;
        options.AuthenticationLevel = 1u;
        options.SmartSizing = true;
        options.RedirectClipboard = profile.RedirectClipboard;
        options.RedirectDrives = profile.RedirectDrives;
        options.RedirectPrinters = profile.RedirectPrinters;
        options.EnableAutoReconnect = false;
        options.KeepAliveInterval = 30_000; // ms; without it an idle session does not notice a dead network
        options.PublicMode = true;
        var security = (INonScriptable5)ControlObject;
        security.AllowPrompting(false);
        var extended = (IExtendedSettings)ControlObject;
        TryPut(extended, "DesktopScaleFactor", ClampScale(scalePercent));
        TryPut(extended, "DeviceScaleFactor", 100u);
        if (profile.MultiMonitor)
        {
            // Spanning every monitor stays with the control's own full-screen window.
            security.UseMultimon(true);
            client.FullScreen = true;
        }
        else
        {
            options.ContainerHandledFullScreen = 1;
            options.DisplayConnectionBar = false;
            _containerFullScreen = true;
        }
        if (profile.RemoteCredentialGuard || profile.RestrictedAdmin)
        {
            object enabled = true;
            extended.Put(profile.RemoteCredentialGuard ? "RedirectedAuthentication" : "RestrictedLogon", ref enabled);
        }
    }

    /// <param name="signIn">Null for Remote Credential Guard / Restricted Admin.</param>
    internal void Start(RdpConnection profile, SignInResult? signIn, Action loggedIn, Action<int> disconnected,
        Action? requestFullScreen = null, Action? requestLeaveFullScreen = null)
    {
        ComEventsHelper.Combine(ControlObject, EventInterface, DispLoginComplete, loggedIn);
        ComEventsHelper.Combine(ControlObject, EventInterface, DispDisconnected, disconnected);
        if (requestFullScreen != null)
            ComEventsHelper.Combine(ControlObject, EventInterface, DispRequestGoFullScreen, requestFullScreen);
        if (requestLeaveFullScreen != null)
            ComEventsHelper.Combine(ControlObject, EventInterface, DispRequestLeaveFullScreen, requestLeaveFullScreen);
        if (!profile.RemoteCredentialGuard && !profile.RestrictedAdmin)
        {
            ArgumentNullException.ThrowIfNull(signIn);
            Client.UserName = signIn.Username;
            if (!string.IsNullOrEmpty(signIn.Domain)) Client.Domain = signIn.Domain;
            Client.AdvancedSettings9.ClearTextPassword = signIn.Password.Expose();
        }
        Client.Connect();
    }

    /// <summary>
    /// Best effort: asks the control to drop the password it was given. After login the control may
    /// already have released it and answers E_UNEXPECTED; that must not break the login handling.
    /// </summary>
    internal bool ClearPassword()
    {
        try
        {
            ((IPasswordControl)ControlObject).ResetPassword();
            return true;
        }
        catch (COMException) { return false; }
    }

    internal bool IsFullScreen
    {
        get { try { return Client.FullScreen; } catch (COMException) { return false; } }
    }

    /// <summary>
    /// Tells the control whether it is full screen. In container mode this only
    /// switches keyboard hooking (Windows key, Alt+Tab go to the server); RDP Hero
    /// sizes the window itself.
    /// </summary>
    internal void SetFullScreen(bool value)
    {
        try { if (Client.FullScreen != value) Client.FullScreen = value; }
        catch (COMException) { }
    }

    /// <summary>
    /// Asks the server to change the session resolution (Windows 8.1 / Server 2012 R2 and newer).
    /// Returns false when the server or session refuses; smart sizing then scales the picture.
    /// </summary>
    internal bool TryResizeSession(int width, int height, uint scalePercent)
    {
        try
        {
            uint w = (uint)ClampDimension(width) & ~1u;
            uint h = (uint)ClampDimension(height);
            Client.UpdateSessionDisplaySettings(w, h, w, h, 0u, ClampScale(scalePercent), 100u);
            return true;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return false;
        }
    }

    /// <summary>Windows' own text for a disconnect code, e.g. "Your credentials did not work". Null if unavailable.</summary>
    internal string? DescribeDisconnect(int reason)
    {
        try
        {
            uint extended = Client.ExtendedDisconnectReason;
            string text = Client.GetErrorDescription((uint)reason, extended);
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    /// <summary>
    /// The server's own reason for ending the session (sign-out, an administrator, a time limit, another client);
    /// 0 when it gave none, null when the control does not say.
    /// </summary>
    internal int? ServerReason()
    {
        try { return (int)Client.ExtendedDisconnectReason; }
        catch (Exception ex) when (ex is COMException or InvalidOperationException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the network failed, false when a person or the server ended the session or refused the sign-in.
    /// Codes: IMsTscAxEvents::OnDisconnected. The list there is not complete: a pulled cable gives 267.
    /// </summary>
    internal static bool WasConnectionLost(int reason, int? serverReason, bool loggedIn) => serverReason == 0 && (loggedIn
        // 0 to 3: no information, disconnected here, by the user on the server, by the server.
        ? reason > 3
        // Could also be a refused sign-in, so only what is certain: DNS (260, 520, 1540), timeouts (264, 267, 1796) and
        // sockets that failed (516, 772, 1028, 2308).
        : reason is 260 or 264 or 267 or 516 or 520 or 772 or 1028 or 1540 or 1796 or 2308);

    /// <summary>
    /// True when an attempt surely ended before anything about the user went out: the name was not found (260, 520, 1540) or nothing answered at the
    /// port (516). The other codes of <see cref="WasConnectionLost"/> also come when the server closes the connection after the sign-in, or says
    /// nothing. The control does not tell the two apart.
    /// </summary>
    internal static bool NeverReached(int reason, int? serverReason) => serverReason == 0 && reason is 260 or 516 or 520 or 1540;

    internal void DisconnectSession()
    {
        if (Client.Connected != 0) Client.Disconnect();
    }

    private static int ClampDimension(int value) => Math.Clamp(value, 200, 8192);

    // Windows accepts 100-500 %.
    private static uint ClampScale(uint percent) => Math.Clamp(percent, 100u, 500u);

    private static void TryPut(IExtendedSettings settings, string name, object value)
    {
        try { settings.Put(name, ref value); }
        catch (Exception ex) when (ex is COMException or ArgumentException) { }
    }

    [ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IExtendedSettings
    {
        void Put([MarshalAs(UnmanagedType.BStr)] string name, [MarshalAs(UnmanagedType.Struct)] ref object value);
    }

    // Method slots from the Windows type library, relative to IUnknown.
    [ComImport, Guid("4F6996D5-D7B1-412C-B0FF-063718566907"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface INonScriptable5
    {
        void _VtblGap1_50();
        void UseMultimon([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
        void _VtblGap2_9();
        void AllowPrompting([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
    }

    [ComImport, Guid("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPasswordControl
    {
        void _VtblGap1_9();
        void ResetPassword();
    }
}
