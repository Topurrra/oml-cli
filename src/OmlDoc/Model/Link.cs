namespace OmlDoc.Model;

/// Where a link points.
public abstract record LinkTarget
{
    public abstract string Value { get; }
    public bool IsEmpty => Value.Length == 0;

    public sealed record External(string Url) : LinkTarget
    {
        public override string Value => Url;
    }

    public sealed record Relative(string Path) : LinkTarget
    {
        public override string Value => Path;
    }

    public sealed record Anchor(string Id) : LinkTarget
    {
        public override string Value => Id;
    }
}

/// Where an image's bytes live.
public abstract record ImageSource
{
    public sealed record External(string Url) : ImageSource;
    public sealed record Asset(AssetId Id) : ImageSource;
    public sealed record Unavailable() : ImageSource;
}
