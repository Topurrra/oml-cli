namespace OmlDoc.Formats.Pdf;

internal enum PdfKind : byte
{
    Null = 0,
    Bool,
    Int,
    Real,
    Name,
    Bytes,
    Array,
    Dict,
    Stream,
    Ref,
}

internal sealed class PdfObj
{
    public static readonly PdfObj Null = new(PdfKind.Null);
    public static readonly PdfObj True = new(PdfKind.Bool) { BoolVal = true };
    public static readonly PdfObj False = new(PdfKind.Bool) { BoolVal = false };

    public PdfKind Kind { get; }
    public bool BoolVal { get; init; }
    public long IntVal { get; init; }
    public double RealVal { get; init; }
    public string StrVal { get; init; } = "";
    public byte[] BytesVal { get; init; } = [];
    public List<PdfObj> ArrayVal { get; init; } = [];
    public Dictionary<string, PdfObj> DictVal { get; init; } = [];
    public PdfStreamData? StreamVal { get; init; }
    public int RefNum { get; init; }
    public int RefGen { get; init; }

    private PdfObj(PdfKind kind) => Kind = kind;

    public static PdfObj FromBool(bool v) => v ? True : False;
    public static PdfObj FromInt(long v) => new(PdfKind.Int) { IntVal = v, RealVal = v };
    public static PdfObj FromReal(double v) => new(PdfKind.Real) { RealVal = v };
    public static PdfObj FromName(string name) => new(PdfKind.Name) { StrVal = name };
    public static PdfObj FromBytes(byte[] bytes) => new(PdfKind.Bytes) { BytesVal = bytes };
    public static PdfObj FromArray(List<PdfObj> arr) => new(PdfKind.Array) { ArrayVal = arr };
    public static PdfObj FromDict(Dictionary<string, PdfObj> dict) => new(PdfKind.Dict) { DictVal = dict };
    public static PdfObj FromRef(int num, int gen) => new(PdfKind.Ref) { RefNum = num, RefGen = gen };
    public static PdfObj FromStream(Dictionary<string, PdfObj> dict, int offset, int length, byte[] source) =>
        new(PdfKind.Stream)
        {
            DictVal = dict,
            StreamVal = new PdfStreamData(dict, offset, length, source),
        };

    public double? AsDouble() => Kind switch
    {
        PdfKind.Int => IntVal,
        PdfKind.Real => RealVal,
        _ => null,
    };

    public long? AsInt() => Kind == PdfKind.Int ? IntVal : null;

    public string? AsName() => Kind == PdfKind.Name ? StrVal : null;

    public Dictionary<string, PdfObj>? AsDict() =>
        Kind is PdfKind.Dict or PdfKind.Stream ? DictVal : null;

    public PdfObj? DictGet(string key) =>
        Kind is PdfKind.Dict or PdfKind.Stream && DictVal.TryGetValue(key, out var v) ? v : null;
}

internal sealed record PdfStreamData(
    Dictionary<string, PdfObj> Dict,
    int Offset,
    int Length,
    byte[] Source);
