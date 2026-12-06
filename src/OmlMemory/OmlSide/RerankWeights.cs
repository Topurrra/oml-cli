namespace OmlMemory.Engine;

// oml's own file, not the source's (see VENDORED.md): the engine's Engine\RerankWeights.cs holds reranker weights trained
// partly on LoCoMo (CC BY-NC 4.0, non-commercial), which oml does not ship (owner's decision, 2026-12-07). With no weights,
// RerankModel.Embedded is null and the learned reranker never runs; oml's stores never ask for it anyway (no `episode` kind).
internal static class RerankWeights
{
    public static readonly byte[] Data = [];
}
