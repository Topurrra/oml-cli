using OmlCli.Core.Reviews;
namespace OmlCli.Tests.Core;

// The row-exclusion rule of oml review on plain texts: a filter on the optional side of a left join, and the SQL form.
public class ReviewRowExclusionTests
{
    [Theory]
    [InlineData("CustomerCredit.ApplicationId = ApplicationId", true)]
    [InlineData("Order.Total > 0 and CustomerCredit.Amount >= 5", true)]
    [InlineData("(CustomerCredit.IsActive)", true)]
    [InlineData("Order.Total > 0", false)]
    [InlineData("CustomerCredit.Id = NullIdentifier() or CustomerCredit.Id = Order.CreditId", false)]
    [InlineData("CustomerCredit.Id = NullIdentifier()", false)]
    [InlineData("(CustomerCredit.Id = Order.CreditId or Order.CreditId = NullIdentifier()) and Order.Total > 0", false)]
    [InlineData("CustomerCredit.Name <> \"x\"", false)]
    [InlineData("CustomerCredit.Name = \"a and b\"", true)]
    [InlineData("CustomerCredit.Name = \"\"", false)]
    [InlineData("not CustomerCredit.IsActive", false)]
    public void Filter_on_the_optional_side(string condition, bool warns) =>
        Assert.True((ReviewRowExclusion.Rejects(condition, "CustomerCredit") is not null) == warns, $"row exclusion: '{condition}' on CustomerCredit should {(warns ? "" : "not ")}warn");

    [Theory]
    [InlineData("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Customer}.[Name] = 'Ann'", 1)]
    [InlineData("SELECT {Order}.[Id] FROM {Order} LEFT OUTER JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Order}.[Total] > 0 AND {Customer}.[Age] >= 18 ORDER BY {Order}.[Id]", 1)]
    [InlineData("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Order}.[Total] > 0", 0)]
    [InlineData("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Customer}.[Id] IS NULL", 0)]
    [InlineData("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE ({Customer}.[Name] = 'a' OR {Order}.[Total] = 0)", 0)]
    [InlineData("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE COALESCE({Customer}.[Name], '') = 'x'", 0)]
    [InlineData("SELECT {Order}.[Id] FROM {Order} INNER JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Customer}.[Name] = 'Ann'", 0)]
    [InlineData("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] AND {Customer}.[Name] = 'Ann'", 0)]
    [InlineData("SELECT {Order}.[Id] FROM {Order} LEFT JOIN {Customer} ON {Customer}.[Id] = {Order}.[CustomerId] WHERE {Customer}.[Name] = 'a and b'", 1)]
    public void Sql_statement(string statement, int count) =>
        Assert.True(ReviewRowExclusion.SqlExclusions(statement).Count == count, $"row exclusion sql: '{statement}' should give {count} warning(s)");
}
