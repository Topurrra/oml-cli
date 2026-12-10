using OmlCli.Core.Models;
using OmlCli.Core.Reviews;
namespace OmlCli.Tests.Core;

// oml review counts the unreadable parts as it lists them: a part that fails in both copies is one part.
public class ReviewTests
{
    static readonly Unreadable.Item Choice = new("MainFlow/TScreen/Main/Choice property SourceEntity", "InvalidCastException: AnonymousStructure");

    [Fact]
    public void A_part_that_fails_in_both_copies_is_one_part()
    {
        var (same, warning) = Review.UnreadableParts([Choice], [Choice]);
        Assert.True(same?.Length == 1 && warning == "1 part of the modules could not be read; it is not compared. It is listed in \"unreadable\".", $"one part in both copies: {same?.Length} listed, warning {warning}");
    }

    [Fact]
    public void Two_distinct_parts_are_counted_as_two()
    {
        var (two, warning) = Review.UnreadableParts([Choice], [Choice, new Unreadable.Item("Other", "x")]);
        Assert.True(two?.Length == 2 && warning?.StartsWith("2 parts of the modules could not be read", StringComparison.Ordinal) == true, $"two parts: {two?.Length} listed, warning {warning}");
    }

    [Fact]
    public void No_unreadable_part_gives_no_warning() => Assert.True(Review.UnreadableParts([], []) is (null, null), "none: a warning");
}
