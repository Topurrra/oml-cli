using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Text;
namespace OmlSearch.Storage;

/// <summary>
/// Reports a damaged segment as <see cref="InvalidDataException"/> at the public boundary of the index and the store.
/// The readers trust the structure that <see cref="SegmentHeader.ReadAndValidate"/> checked and leave the bytes inside
/// sections to the runtime's bounds checks (the unchecked fast paths check their own bounds first): a damaged file then
/// fails with an index, range or overflow exception from deep inside a decoder. Those are translated here, with the
/// original as <see cref="Exception.InnerException"/>, so callers only need to handle the documented corruption
/// exception. A valid index never raises them, so its results and exceptions are unchanged.
/// </summary>
internal static class SegmentCorruption
{
    /// <summary>The exceptions a decoder raises on damaged bytes.</summary>
    public static bool IsDecodeFailure(Exception ex) => ex switch
    {
        IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException => true,
        // Parallel fan-outs (store searches over segments): damaged when every inner failure is a decode or data error.
        AggregateException ae => ae.InnerExceptions.Count > 0
            && ae.InnerExceptions.All(static e => e is InvalidDataException || IsDecodeFailure(e)),
        _ => false,
    };

    /// <summary>The filter of a boundary catch: decode failures, and caller callback failures to give back
    /// unchanged.</summary>
    public static bool Handles(Exception ex) =>
        ex is CallbackFailure
        || (ex is AggregateException a && a.InnerExceptions.Any(static e => e is CallbackFailure))
        || IsDecodeFailure(ex);

    /// <summary>
    /// The exception a boundary throws for <paramref name="ex"/> (one that <see cref="Handles"/> accepted): an
    /// exception of a caller's callback is rethrown as it was, a decode failure becomes <see
    /// cref="InvalidDataException"/>.
    /// </summary>
    public static Exception Translate(Exception ex)
    {
        if (ex is CallbackFailure cf)
        {
            ExceptionDispatchInfo.Throw(cf.InnerException!);
        }

        if (ex is AggregateException a && a.InnerExceptions.Any(static e => e is CallbackFailure))
        {
            return new AggregateException(
                a.InnerExceptions.Select(static e => e is CallbackFailure c ? c.InnerException! : e));
        }

        if (ex is AggregateException agg && agg.InnerExceptions.Count == 1
            && agg.InnerExceptions[0] is InvalidDataException single)
        {
            return single;
        }

        return new InvalidDataException(
            "Corrupted OML2 index segment: a stored structure points outside its section. Rebuild the index: " +
                "omlsearch index <folder> --out <file>.",
            ex);
    }

    /// <summary>
    /// Wraps a caller's filter so that an exception of the kind <see cref="IsDecodeFailure"/> matches, thrown by the
    /// caller's own code, is not mistaken for a damaged segment: <see cref="Translate"/> rethrows it unchanged.
    /// </summary>
    public static Func<SearchDocument, bool>? Guard(Func<SearchDocument, bool>? filter) =>
        filter is null
            ? null
            : doc =>
            {
                try
                {
                    return filter(doc);
                }
                catch (Exception ex) when (IsDecodeFailure(ex))
                {
                    throw new CallbackFailure(ex);
                }
            };

    /// <summary>Carries an exception of a caller's callback through the boundary catch.</summary>
    private sealed class CallbackFailure(Exception inner) : Exception(inner.Message, inner);
}
