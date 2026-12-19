using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Akiroute.Models;
using Akiroute.Services;
using Akiroute.ViewModels;

namespace Akiroute.Tests.ViewModels;

/// <summary>
/// Desired-vs-active configuration: edits while running only mark pending; an
/// explicit apply starts exactly the desired snapshot and a failed apply
/// restores the previously active connection.
/// </summary>
public class RuntimeConfigurationTests : IDisposable
{
    private const string Uuid = "b831381d-6324-4d53-ad4f-8cda48b30811";

    private readonly string _tempDir = Path.Combine(
        Path.GetTempPath(), "akiroute-runtime-" + Guid.NewGuid().ToString("N"));

    public RuntimeConfigurationTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Apply_SwitchesToDesiredNode()
    {
        var settings = new AppSettings { Port = FreePort(), SelectedNodeId = "a" };
        settings.Nodes.Add(Node("a", "Node A"));
        settings.Nodes.Add(Node("b", "Node B"));
        var factory = new FakeFactory();
        using var xray = NewService(factory);
        var vm = NewViewModel(xray, settings);

        await vm.StartProxyAsync();
        Assert.True(vm.IsRunning);
        Assert.Equal("Node A", vm.ActiveNodeName);

        settings.SelectedNodeId = "b";
        vm.MarkConfigurationChanged();
        Assert.True(vm.HasPendingChanges);

        var result = await vm.ApplyConfigurationAsync();

        Assert.True(result.Success);
        Assert.Equal("Node B", vm.ActiveNodeName);
        Assert.False(vm.HasPendingChanges);
        Assert.Equal(2, factory.Created.Count);
    }

    [Fact]
    public async Task Apply_Failure_RestoresPreviousActiveNode()
    {
        var settings = new AppSettings { Port = FreePort(), SelectedNodeId = "a" };
        settings.Nodes.Add(Node("a", "Node A"));
        var factory = new FakeFactory();
        using var xray = NewService(factory);
        var vm = NewViewModel(xray, settings);
        await vm.StartProxyAsync();
        Assert.True(vm.IsRunning);

        settings.SelectedNodeId = "missing";
        vm.MarkConfigurationChanged();

        var result = await vm.ApplyConfigurationAsync();

        Assert.False(result.Success);
        Assert.True(result.PreviousConnectionRestored);
        Assert.Equal("Node A", vm.ActiveNodeName);
        Assert.True(vm.HasPendingChanges);
    }

    [Fact]
    public void MarkConfigurationChanged_WhenStopped_DoesNotClaimPending()
    {
        var settings = new AppSettings { Port = FreePort() };
        using var xray = NewService(new FakeFactory());
        var vm = NewViewModel(xray, settings);

        vm.MarkConfigurationChanged();

        Assert.False(vm.HasPendingChanges);
    }

    private XrayService NewService(FakeFactory factory)
    {
        var exe = Path.Combine(_tempDir, "xray.exe");
        File.WriteAllText(exe, "placeholder");
        var service = new XrayService(exe, Path.Combine(_tempDir, Guid.NewGuid().ToString("N") + ".json"), factory);
        service.ReadinessProbeForTests = static (_, _) => Task.FromResult(true);
        return service;
    }

    private static ProxyStatusViewModel NewViewModel(XrayService xray, AppSettings settings) =>
        new(xray, settings, static action => action(), static () => 0);

    private static ProxyNode Node(string id, string name) => new()
    {
        Id = id,
        Name = name,
        Type = "vless",
        Address = "127.0.0.1",
        Port = 1,
        ExtraParams = new Dictionary<string, JsonNode>(StringComparer.Ordinal)
        {
            ["uuid"] = JsonValue.Create(Uuid)!,
            ["encryption"] = JsonValue.Create("none")!,
        },
    };

    private static int FreePort()
    {
        var port = PortFinder.FindFreePort(44000, 28);
        Assert.NotEqual(0, port);
        return port;
    }

    private sealed class FakeFactory : IEngineProcessFactory
    {
        public List<FakeProcess> Created { get; } = new();

        public IEngineProcess Create()
        {
            var process = new FakeProcess();
            Created.Add(process);
            return process;
        }
    }

    private sealed class FakeProcess : IEngineProcess
    {
        public event EventHandler? Exited { add { } remove { } }
        public event EventHandler<string>? OutputLine { add { } remove { } }

        public bool HasExited { get; private set; }
        public int Id => 4242;
        public int ExitCode => 0;

        public bool Start(ProcessStartInfo startInfo) => true;
        public void BeginOutputRead() { }
        public void WaitForOutputDrain(int milliseconds) { }
        public void KillTree() => HasExited = true;

        public Task<bool> WaitForExitAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
            Task.FromResult(HasExited);

        public void Dispose() { }
    }
}
