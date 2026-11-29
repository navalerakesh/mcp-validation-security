using System.Runtime.CompilerServices;
using System.Text.Json;
using Mcp.Benchmark.Core.Models;
using Mcp.Benchmark.Core.Services;

namespace Mcp.Benchmark.Infrastructure.Utilities;

internal static class SelectedCatalogReader
{
    public static async IAsyncEnumerable<JsonElement> ReadAsync(
        IAsyncEnumerable<JsonElement> source, InvocationSelection selection, string identityProperty, string invocationMethod,
        CatalogEnumerationEvidence enumeration, Action<bool> resolved,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (!selection.IsRestricted)
        {
            resolved(true);
            await foreach (var item in source.WithCancellation(cancellationToken)) yield return item;
            yield break;
        }

        var entries = new List<JsonElement>();
        var identities = new List<string>();
        await foreach (var item in source.WithCancellation(cancellationToken))
        {
            entries.Add(item.Clone());
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty(identityProperty, out var identity) &&
                identity.ValueKind == JsonValueKind.String)
                identities.Add(identity.GetString()!);
        }
        var scopeAdmitted = ValidationInvocationScope.BindCatalog(invocationMethod, identities, enumeration.IsComplete);
        resolved(selection.MatchesCompleteCatalog(identities, enumeration.IsComplete) && scopeAdmitted);
        foreach (var item in entries) yield return item;
    }
}
