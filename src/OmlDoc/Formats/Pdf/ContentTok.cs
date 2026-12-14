namespace OmlDoc.Formats.Pdf;

internal enum ContentTokKind : byte
{
    Null = 0,
    Bool,
    Number,
    Name,
    Bytes,
    Array,
    Dict,
    Op,
}

internal readonly struct ContentTok
{
    // Shared empty collections: every token used to allocate a byte[], a List and a Dictionary it never
    // used (three collections per token, millions of tokens per document). Consumers only touch the field
    // matching Kind; the static ContentTok.Null already shared its empties before this change.
    private static readonly byte[] NoBytes = [];
    private static readonly List<ContentTok> NoArray = [];
    private static readonly Dictionary<string, PdfObj> NoDict = new();

    public ContentTokKind Kind { get; init; }
    public bool BoolVal { get; init; }
    public double NumVal { get; init; }
    public string StrVal { get; init; }
    public byte[] BytesVal { get; init; }
    public List<ContentTok> ArrayVal { get; init; }
    public Dictionary<string, PdfObj> DictVal { get; init; }

    private static ContentTok Make(
        ContentTokKind kind, string str = "", byte[]? bytes = null, List<ContentTok>? array = null,
        Dictionary<string, PdfObj>? dict = null, double num = 0, bool flag = false) => new()
        {
            Kind = kind,
            NumVal = num,
            BoolVal = flag,
            StrVal = str,
            BytesVal = bytes ?? NoBytes,
            ArrayVal = array ?? NoArray,
            DictVal = dict ?? NoDict,
        };

    public static readonly ContentTok Null = Make(ContentTokKind.Null);
    public static ContentTok ForBool(bool v) => Make(ContentTokKind.Bool, flag: v);
    public static ContentTok ForNumber(double v) => Make(ContentTokKind.Number, num: v);
    public static ContentTok ForName(string s) => Make(ContentTokKind.Name, str: s);
    public static ContentTok ForOp(string op) => Make(ContentTokKind.Op, str: op);
    public static ContentTok ForBytes(byte[] b) => Make(ContentTokKind.Bytes, bytes: b);
    public static ContentTok ForArray(List<ContentTok> a) => Make(ContentTokKind.Array, array: a);
    public static ContentTok ForDict(Dictionary<string, PdfObj> d) => Make(ContentTokKind.Dict, dict: d);
}
