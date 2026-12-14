using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Index;

/// <summary>
/// The query-time fan-out: <c>Parallel.For</c>, or the same parts in order on the calling thread when
/// <see cref="Models.SearchOptions.SingleThreadSearch"/> is set. The parts are identical either way, so are the
/// results.
/// </summary>
internal static class Fan
{
    public static void For(int count, bool oneThread, Action<int> body)
    {
        if (oneThread || count <= 1)
        {
            for (var i = 0; i < count; i++) body(i);
        }
        else
        {
            Parallel.For(0, count, body);
        }
    }
}
