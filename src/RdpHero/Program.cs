using System.Runtime.CompilerServices;
using RdpHero.Services;

namespace RdpHero;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        if (!ProcessProtection.HandOver()) Run();
    }

    // On its own, so that the process that only hands over never loads WPF.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run()
    {
        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
