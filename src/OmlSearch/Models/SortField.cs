using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Models;

/// <summary>
/// One sort key of <see cref="SearchScope.SortBy"/>: a metadata key (or the built-ins <c>kind</c>, <c>id</c>,
/// <c>title</c>,
/// <c>parent</c>), or <c>_score</c> for relevance. Values compare as numbers when they parse as numbers, then as ISO
/// dates,
/// otherwise as text (ignoring case first, then ordinal); when one key mixes types, numbers sort before dates before
/// text.
/// A document without a value sorts after the others in either direction. Ties fall through to the next key, then to
/// relevance (higher first), then to the document id (ordinal), so the order is deterministic.
/// </summary>
public sealed record SortField(string Field, bool Descending = false)
{
    /// <summary>The pseudo-field that sorts by relevance score.</summary>
    public const string ScoreField = "_score";

    /// <summary>
    /// Parses <c>field</c>, <c>field:asc</c>, <c>field:desc</c> or <c>-field</c> (descending). Never throws: on bad
    /// input
    /// returns false and sets <paramref name="error"/>.
    /// </summary>
    public static bool TryParse(string? spec, out SortField field, out string error)
    {
        field = null!;
        error = "";
        if (string.IsNullOrWhiteSpace(spec))
        {
            error = "Empty sort key. Write field, field:asc, field:desc or -field.";
            return false;
        }

        spec = spec.Trim();
        var desc = false;
        if (spec[0] == '-')
        {
            desc = true;
            spec = spec[1..].Trim();
        }

        var colon = spec.LastIndexOf(':');
        if (colon >= 0)
        {
            var dir = spec[(colon + 1)..].Trim();
            if (dir.Equals("desc", StringComparison.OrdinalIgnoreCase)) { desc = true; }
            else if (dir.Equals("asc", StringComparison.OrdinalIgnoreCase)) { desc = false; }
            else
            {
                error = $"Sort key '{spec}': the direction must be asc or desc, not '{dir}'.";
                return false;
            }

            spec = spec[..colon].Trim();
        }

        var name = spec.ToLowerInvariant();
        if (name.Length == 0)
        {
            error = "Sort key has no field name. Write field, field:asc, field:desc or -field.";
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsLetterOrDigit(c) || c is '_' or '.' or '-'))
            {
                error = $"Sort key '{name}' may only contain letters, digits, '_', '.' and '-'.";
                return false;
            }
        }

        field = new SortField(name, desc);
        return true;
    }
}
