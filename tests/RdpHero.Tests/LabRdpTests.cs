using System.IO;
using System.Windows;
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
            var poll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            var started = DateTime.UtcNow;
            poll.Tick += (_, _) =>
                frame.Continue = !view.IsConnected && DateTime.UtcNow - started < TimeSpan.FromSeconds(45) && !view.StatusText.Text.Contains("code");
            poll.Start();
            Dispatcher.PushFrame(frame);
            poll.Stop();
            Assert.True(view.IsConnected, view.StatusText.Text);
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
}
