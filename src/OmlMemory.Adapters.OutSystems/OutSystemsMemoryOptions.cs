using OmlMemory.Engine;
using OmlSearch.Adapters.OutSystems;
using OmlSearch.Models;

namespace OmlMemory.Adapters.OutSystems;

/// <summary>
/// Convenience factory wiring OutSystems search domain pack and OutSystems redaction firewall.
/// </summary>
public static class OutSystemsMemoryOptions
{
    public static MemoryOptions Create() => new()
    {
        Redactor = OutSystemsRedactionProvider.Instance,
        SearchOptions = new SearchOptions { DomainPack = OutSystemsDomainPack.Instance, Fusion = HybridFusion.Rrf },
    };
}
