using System.IO;
using System.Runtime.CompilerServices;
using RdpHero.Models;
using RdpHero.Services;
using RdpHero.Services.Import;
using RdpHero.ViewModels;

namespace RdpHero.Tests;

/// <summary>samples/sample-connections.xml does what CONTRIBUTING.md promises to testers.</summary>
public sealed class SampleListTests
{
    private static string Repository([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheSampleShowsWhatTheGuideSaysAndLeavesNoPasswordBehind(bool ownList)
    {
        string sample = Path.Combine(Repository(), "samples", "sample-connections.xml");
        Assert.Contains("FAKE-PASSWORD-4@", File.ReadAllText(sample)); // otherwise this proves nothing
        var dir = Directory.CreateTempSubdirectory("rdphero-sample-");
        try
        {
            var config = new AppConfig();
            var vm = new ImportViewModel(config, []);
            await vm.LoadAsync(() => ImportReader.ReadFiles([sample]));
            Assert.Equal((5, "Import 5 connections"), (vm.Count, vm.ImportText));
            Assert.Contains("1 VNC", vm.Notes);
            vm.OwnList = ownList;
            var choice = vm.Choice()!;
            ConnectionImporter.Add(config, choice.Source, choice.Nodes, choice.OwnList);
            new ConfigService(dir.FullName).Save(config);
            ConnectionExport.Write(config, Path.Combine(dir.FullName, "export.json"));
            foreach (var file in dir.GetFiles()) Assert.DoesNotContain("FAKE-PASSWORD", File.ReadAllText(file.FullName));

            var servers = FolderDefaults.Walk(config.Connections).Select(x => FolderDefaults.ServerOf((CredentialConnection)x.Node));
            Assert.Equal(["files.example:3390", "db.example:3389", "web.example:2222", "backup.example:22", "192.0.2.10:3389"], servers);
        }
        finally { dir.Delete(true); }
    }
}
