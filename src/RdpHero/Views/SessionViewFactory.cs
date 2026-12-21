using System;
using System.Windows;
using RdpHero.Models;
using RdpHero.Services;

namespace RdpHero.Views;

public static class SessionViewFactory
{
    public static FrameworkElement Create(ConnectionNode node, AppServices services)
    {
        return node switch
        {
            SshConnection ssh => new SshSessionView(ssh, services),
            RdpConnection rdp => new RdpSessionView(rdp, services),
            SerialConnection serial => new SerialSessionView(serial, services),
            _ => throw new NotSupportedException($"No session view for node type {node.GetType().Name}"),
        };
    }
}