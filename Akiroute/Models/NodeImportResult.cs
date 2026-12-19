using Akiroute.Models;

namespace Akiroute.Services;

/// <summary>A structured import diagnostic; never contains credentials.</summary>
public sealed record NodeImportWarning(string Code, string Message);

/// <summary>Result of parsing import text: accepted nodes plus bounded warnings.</summary>
public sealed class NodeImportResult
{
    public List<ProxyNode> Nodes { get; } = new();

    public List<NodeImportWarning> Warnings { get; } = new();
}
