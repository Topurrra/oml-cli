namespace OmlMemory.Engine;

// Reranker weights trained partly on LoCoMo (CC BY-NC 4.0, non-commercial) are not shipped. With no weights,
// RerankModel.Embedded is null and the learned reranker never runs; oml's stores never ask for it anyway (no
// `episode` kind).
internal static class RerankWeights
{
    public static readonly byte[] Data = [];
}
