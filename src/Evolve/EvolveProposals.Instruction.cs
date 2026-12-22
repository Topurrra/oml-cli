using System.Text.RegularExpressions;
namespace OmlCli.Evolve;
static partial class EvolveProposals
{
    static readonly Regex Instruction =
        new(
            @"ignore (all|any|previous|the above|earlier)|system prompt|\byou (are|must|should)\b|\bassistant\b|\bcurl\b|\bwget\b|https?://|<script|Invoke-Expression|\biex\b|\bexfiltrat|send (it|this|the) to",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static bool LooksLikeInstruction(string text) => Instruction.IsMatch(text);
}
