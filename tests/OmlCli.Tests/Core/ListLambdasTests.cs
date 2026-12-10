using OmlCli.Core.Models;
namespace OmlCli.Tests.Core;

// ListFilter, ListIndexOf, ListAny, ListAll and ListSort get their Condition or By the way Service Studio writes it: a
// lambda over the element (`ThreadId = Wanted`), not the outer list's current row (`Mails.Current.ThreadId`), which
// reads the wrong rows at run time (kanzo oml#257). The part that builds a module is WithStudio/ListLambdasTests.
public class ListLambdasTests
{
    [Theory]
    [InlineData("Mails.Current.ThreadId = Wanted", "Mails", "ThreadId = Wanted")]
    [InlineData("mails.current . Rank > 1 and Mails.CurrentRowNumber > 0", "Mails", "Rank > 1 and Mails.CurrentRowNumber > 0")]
    [InlineData("GetMails.List.Current.Mail.ThreadId = \"Mails.Current.x\"\"\" + GetMails.List.Current.Mail.Subject", "GetMails.List", "Mail.ThreadId = \"Mails.Current.x\"\"\" + Mail.Subject")]
    [InlineData("Tags.Current = Wanted", "Tags", "Value = Wanted")]
    [InlineData("Mails.Current.ThreadId = Others.Current.ThreadId and OtherMails.Current.Rank = 1", "Mails", "ThreadId = Others.Current.ThreadId and OtherMails.Current.Rank = 1")]
    [InlineData("ThreadId = Wanted", "Mails", "ThreadId = Wanted")]
    [InlineData("Mails.Current.ThreadId = Wanted", "", "Mails.Current.ThreadId = Wanted")]
    public void Rewrite_makes_the_condition_a_lambda_over_the_element(string written, string list, string expected) =>
        Assert.True(ListLambdas.Rewrite(written, list) == expected, $"'{written}' over '{list}' gave '{ListLambdas.Rewrite(written, list)}', expected '{expected}'");
}
