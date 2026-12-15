using Microsoft.Extensions.Configuration;
using OpsPilot.Application.Knowledge;

namespace OpsPilot.Infrastructure.Knowledge;

/// <summary>Builds the configured document store without leaking storage-provider details into API or worker code.</summary>
public static class DocumentStoreFactory
{
    public const string ProviderSetting = "DocumentStorage:Provider";

    public static IDocumentStore Create(IConfiguration configuration)
    {
        var provider = configuration[ProviderSetting]?.Trim();
        return string.IsNullOrEmpty(provider) || provider.Equals("LocalDisk", StringComparison.OrdinalIgnoreCase)
            ? new LocalDiskDocumentStore(LocalDiskDocumentStore.ResolveRoot(configuration))
            : provider.Equals("R2", StringComparison.OrdinalIgnoreCase)
                ? R2DocumentStore.Create(R2DocumentStoreOptions.FromConfiguration(configuration))
                : throw new InvalidOperationException(
                    $"Unsupported document storage provider '{provider}'. Configure '{ProviderSetting}' as LocalDisk or R2.");
    }
}
