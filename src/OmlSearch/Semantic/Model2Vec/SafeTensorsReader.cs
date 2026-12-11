using System.Buffers.Binary;
using System.Text.Json;

namespace OmlSearch.Semantic.Model2Vec;

/// <summary>
/// Pure-C# NativeAOT-safe reader for HuggingFace .safetensors weight files.
/// Validates header bounds before allocating and quantizes 2D embedding matrices directly to Int8.
/// </summary>
public static class SafeTensorsReader
{
    private const long MaxHeaderBytes = 64 * 1024 * 1024;

    public sealed record QuantizedMatrix(
        string TensorName,
        string SourceDtype,
        int Rows,
        int Cols,
        sbyte[] Weights,
        float[] Scales);

    public static QuantizedMatrix LoadEmbeddingMatrixQuantized(string path, string? preferredTensorName = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        using var fs = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
        return LoadEmbeddingMatrixQuantized(fs, preferredTensorName);
    }

    public static QuantizedMatrix LoadEmbeddingMatrixQuantized(Stream stream, string? preferredTensorName = null)
    {
        try
        {
            return LoadEmbeddingMatrixQuantizedCore(stream, preferredTensorName);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException
                                       or EndOfStreamException or IOException or OverflowException
                                       or ArgumentOutOfRangeException)
        {
            throw new InvalidDataException("Corrupted SafeTensors file.", ex);
        }
    }

    private static QuantizedMatrix LoadEmbeddingMatrixQuantizedCore(Stream stream, string? preferredTensorName)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (stream.Length < 8)
        {
            throw new InvalidDataException("SafeTensors stream is truncated.");
        }

        Span<byte> lenBuf = stackalloc byte[8];
        stream.ReadExactly(lenBuf);
        var headerLen = BinaryPrimitives.ReadUInt64LittleEndian(lenBuf);
        if (headerLen == 0 || headerLen > MaxHeaderBytes || headerLen > (ulong)(stream.Length - 8))
        {
            throw new InvalidDataException($"Invalid SafeTensors header length: {headerLen}.");
        }

        var headerBytes = new byte[(int)headerLen];
        stream.ReadExactly(headerBytes);
        var dataBaseOffset = 8L + (long)headerLen;

        using var doc = JsonDocument.Parse(headerBytes);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidDataException("SafeTensors header must be a JSON object.");
        }

        string? chosenName = null;
        string? dtype = null;
        int rows = 0, cols = 0;
        long startOff = 0, endOff = 0;

        string[] candidates = preferredTensorName is not null
            ? [preferredTensorName, "embeddings", "embedding.weight", "model.embed_tokens.weight"]
            : ["embeddings", "embedding.weight", "model.embed_tokens.weight"];

        foreach (var candidate in candidates)
        {
            if (doc.RootElement.TryGetProperty(candidate, out var tensorObj) &&
                TryParse2DTensor(
                    tensorObj, stream.Length - dataBaseOffset, out var dt, out var r, out var c, out var s, out var e))
            {
                chosenName = candidate;
                dtype = dt;
                rows = r;
                cols = c;
                startOff = s;
                endOff = e;
                break;
            }
        }

        if (chosenName is null)
        {
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name == "__metadata__") continue;
                if (TryParse2DTensor(
                        prop.Value, stream.Length - dataBaseOffset,
                        out var dt, out var r, out var c, out var s, out var e))
                {
                    chosenName = prop.Name;
                    dtype = dt;
                    rows = r;
                    cols = c;
                    startOff = s;
                    endOff = e;
                    break;
                }
            }
        }

        if (chosenName is null || dtype is null)
        {
            throw new InvalidDataException("No valid 2D embedding tensor found inside SafeTensors file.");
        }

        var elemBytes = dtype switch
        {
            "F32" => 4,
            "F16" or "BF16" => 2,
            "I8" => 1,
            _ => throw new InvalidDataException(
                $"Unsupported SafeTensors dtype '{dtype}'. Supported: F32, F16, BF16, I8."),
        };

        var expectedBytes = (long)rows * cols * elemBytes;
        if (endOff - startOff != expectedBytes)
        {
            throw new InvalidDataException(
                $"SafeTensors byte span ({endOff - startOff}) does not match shape [{rows}, {cols}] for {dtype}.");
        }

        stream.Seek(dataBaseOffset + startOff, SeekOrigin.Begin);
        var weights = new sbyte[(long)rows * cols];
        var scales = new float[rows];
        var rowByteLen = cols * elemBytes;
        var rowBuf = new byte[rowByteLen];
        var floatRow = cols <= 1024 ? null : new float[cols];
        Span<float> stackRow = cols <= 1024 ? stackalloc float[1024] : default;
        var fSpan = floatRow is not null ? floatRow.AsSpan() : stackRow[..cols];

        for (var r = 0; r < rows; r++)
        {
            stream.ReadExactly(rowBuf);
            DecodeRowToFloat(rowBuf, dtype, fSpan);
            var qSlice = weights.AsSpan(r * cols, cols);
            scales[r] = SimdVectorMath.QuantizeInt8(fSpan, qSlice);
        }

        return new QuantizedMatrix(chosenName, dtype, rows, cols, weights, scales);
    }

    private static bool TryParse2DTensor(
        JsonElement el,
        long dataRegionLength,
        out string dtype,
        out int rows,
        out int cols,
        out long start,
        out long end)
    {
        dtype = "";
        rows = cols = 0;
        start = end = 0;

        if (el.ValueKind != JsonValueKind.Object) return false;
        if (!el.TryGetProperty("dtype", out var dtEl) || dtEl.ValueKind != JsonValueKind.String) return false;
        dtype = dtEl.GetString() ?? "";

        if (!el.TryGetProperty("shape", out var shEl) || shEl.ValueKind != JsonValueKind.Array
            || shEl.GetArrayLength() != 2) return false;
        rows = shEl[0].GetInt32();
        cols = shEl[1].GetInt32();
        if (rows <= 0 || cols <= 0) return false;

        if (!el.TryGetProperty("data_offsets", out var offEl) || offEl.ValueKind != JsonValueKind.Array
            || offEl.GetArrayLength() != 2) return false;
        start = offEl[0].GetInt64();
        end = offEl[1].GetInt64();
        return start >= 0 && end >= start && end <= dataRegionLength;
    }

    private static void DecodeRowToFloat(ReadOnlySpan<byte> raw, string dtype, Span<float> dest)
    {
        switch (dtype)
        {
            case "F32":
                for (var i = 0; i < dest.Length; i++)
                {
                    dest[i] = BinaryPrimitives.ReadSingleLittleEndian(raw[(i * 4)..]);
                }
                break;

            case "F16":
                for (var i = 0; i < dest.Length; i++)
                {
                    dest[i] = (float)BinaryPrimitives.ReadHalfLittleEndian(raw[(i * 2)..]);
                }
                break;

            case "BF16":
                for (var i = 0; i < dest.Length; i++)
                {
                    var bits = (uint)BinaryPrimitives.ReadUInt16LittleEndian(raw[(i * 2)..]) << 16;
                    dest[i] = BitConverter.Int32BitsToSingle((int)bits);
                }
                break;

            case "I8":
                for (var i = 0; i < dest.Length; i++)
                {
                    dest[i] = (sbyte)raw[i];
                }
                break;
        }
    }
}
