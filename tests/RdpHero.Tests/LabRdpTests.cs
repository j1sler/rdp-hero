using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Forms.Integration;
using System.Windows.Threading;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.ViewModels;
using RdpHero.Views;

namespace RdpHero.Tests;

/// <summary>
/// Against the lab's SRV01 (lab/start-lab.ps1 -Only Vms -Vm SRV01). RDPHERO_LAB_RDP_PASSWORD holds the password
/// of LAB\labuser.
/// </summary>
[Collection(WindowsDesktop.Name)]
public sealed class LabRdpTests
{
    private const string Variable = "RDPHERO_LAB_RDP_PASSWORD";
    private const string Server = "srv01.lab.local";

    [LabFact(Variable)]
    public async Task Lab_CertificateIsVerifiedByNameAndAddress()
    {
        var check = new RdpServerCheck();
        var identity = await check.ProbeAsync(Server, 3389, default);
        Assert.Null(identity.Problem);
        Assert.True(identity.Nla);
        Assert.Null((await check.ProbeAsync("10.77.0.21", 3389, default)).Problem); // the address is on the certificate too
    }

    [LabFact(Variable)]
    public Task Lab_SignsInAndKeepsTheSessionThroughALock() => WindowsDesktop.OnControlThread(() =>
    {
        var dir = Directory.CreateTempSubdirectory("rdphero-lab-");
        var dialogs = new FakeDialogService
        {
            CredentialUsername = @"LAB\labuser",
            CredentialPassword = Environment.GetEnvironmentVariable(Variable),
        };
        var services = new AppServices(new AppConfig(), new ConfigService(dir.FullName), new LogService(dir.FullName), dialogs);
        var vm = new MainViewModel(services);
        var connection = new RdpConnection { Name = "srv01", Host = Server };
        connection.SetSignIn(RdpSignIn.Ask);
        var window = new MainWindow(vm) { ShowInTaskbar = false, ShowActivated = false };
        try
        {
            window.Show();
            vm.OpenConnection(connection);
            var view = Assert.IsType<RdpSessionView>(vm.SelectedTab!.Content);
            var frame = new DispatcherFrame();
            var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            var started = DateTime.UtcNow;
            bool hiddenWhileConnecting = false;
            poll.Tick += (_, _) =>
            {
                var control = ((Panel)view.FindName("Display")).Children.OfType<WindowsFormsHost>().SingleOrDefault();
                if (!view.IsConnected && control != null) hiddenWhileConnecting = !control.IsVisible;
                frame.Continue = !view.IsConnected && DateTime.UtcNow - started < TimeSpan.FromSeconds(45) && !view.StatusText.Text.Contains("code");
            };
            poll.Start();
            Dispatcher.PushFrame(frame);
            poll.Stop();
            Assert.True(view.IsConnected, view.StatusText.Text);
            Assert.True(hiddenWhileConnecting); // no white area before the first picture
            var display = (Panel)view.FindName("Display");
            var remote = display.Children.OfType<WindowsFormsHost>().Single();
            Assert.Equal((true, display.ActualWidth, display.ActualHeight), (remote.IsVisible, remote.ActualWidth, remote.ActualHeight));
            Assert.Equal(0, dialogs.ConfirmCount); // the certificate was verified without a question

            services.LockAll();
            Assert.True(view.IsConnected); // signed-in sessions survive a lock

            vm.CloseTabCommand.Execute(vm.SelectedTab); // "still connected, close it?" - No
            Assert.Equal(1, dialogs.ConfirmCount);
            Assert.True(view.IsConnected);
            dialogs.ConfirmResponse = true;
            vm.CloseTabCommand.Execute(vm.SelectedTab);
            Assert.False(view.IsConnected);
            string log = File.ReadAllText(Directory.GetFiles(dir.FullName, "*.log")[0]);
            Assert.DoesNotContain("srv01", log);
            Assert.DoesNotContain("labuser", log);
        }
        finally
        {
            services.Config.Ui.ConfirmClose = false;
            window.Close();
            try { dir.Delete(true); } catch (IOException) { }
        }
    });

    /// <summary>
    /// Pulls the network cable of the lab VM: the session comes back by itself, without a second password prompt, and
    /// after a lock it does not. Also needs RDPHERO_LAB_VM (RdpHeroLab-SRV01) and the right to manage that VM.
    /// </summary>
    [LabFact("RDPHERO_LAB_VM")]
    public Task Lab_ReconnectsAfterTheNetworkDropsButNotAfterALock() => WindowsDesktop.OnControlThread(() =>
    {
        string vm = Environment.GetEnvironmentVariable("RDPHERO_LAB_VM")!;
        var dir = Directory.CreateTempSubdirectory("rdphero-lab-");
        var dialogs = new FakeDialogService { CredentialPassword = Environment.GetEnvironmentVariable(Variable) };
        var account = new CredentialAccount { Username = "labuser", Domain = "LAB" };
        var connection = new RdpConnection { Name = "srv01", Host = Server };
        connection.SetSignIn(RdpSignIn.Account, account.Id);
        var services = new AppServices(new AppConfig { Accounts = { account }, Connections = { connection } }, new ConfigService(dir.FullName),
            new LogService(dir.FullName), dialogs);
        var model = new MainViewModel(services);
        var window = new MainWindow(model) { ShowInTaskbar = false, ShowActivated = false };
        RdpSessionView view = null!;
        var history = new List<string>();
        string Log() => string.Join(" | ", history) + Environment.NewLine + File.ReadAllText(Directory.GetFiles(dir.FullName, "*.log")[0]);
        void Until(Func<bool> done, int seconds)
        {
            var frame = new DispatcherFrame();
            var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            var started = DateTime.UtcNow;
            poll.Tick += (_, _) =>
            {
                if (history.Count == 0 || history[^1] != view.StatusText.Text) history.Add(view.StatusText.Text);
                frame.Continue = !done() && DateTime.UtcNow - started < TimeSpan.FromSeconds(seconds);
            };
            poll.Start();
            Dispatcher.PushFrame(frame);
            poll.Stop();
            Assert.True(done(), Log());
        }
        void Cable(bool plugged)
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                ["-NoProfile", "-Command", plugged
                    ? $"Get-VMNetworkAdapter -VMName '{vm}' | Connect-VMNetworkAdapter -SwitchName RdpHeroLab"
                    : $"Get-VMNetworkAdapter -VMName '{vm}' | Disconnect-VMNetworkAdapter"]) { CreateNoWindow = true })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        try
        {
            window.Show();
            model.OpenConnection(connection);
            view = Assert.IsType<RdpSessionView>(model.SelectedTab!.Content);
            Until(() => view.IsConnected, 60);
            Cable(false);
            Until(() => view.StatusText.Text.Contains("Waiting for"), 240);
            Cable(true);
            Until(() => view.IsConnected, 180);
            Assert.Single(dialogs.CredentialPrompts);

            services.LockAll(); // the running session stays
            Assert.True(view.IsConnected);
            Cable(false);
            Until(() => view.StatusText.Text.Contains("Waiting for"), 240);
            Cable(true);
            Until(() => view.StatusText.Text.Contains("answers again"), 180);
            Assert.False(view.IsConnected);
            Assert.Single(dialogs.CredentialPrompts); // it did not even ask
            if (Environment.GetEnvironmentVariable("RDPHERO_RENDER") is { } folder) File.WriteAllText(Path.Combine(folder, "reconnect.txt"), Log());
        }
        finally
        {
            Cable(true);
            services.Config.Ui.ConfirmClose = false;
            window.Close();
            try { dir.Delete(true); } catch (IOException) { }
        }
    }, seconds: 900);
}
