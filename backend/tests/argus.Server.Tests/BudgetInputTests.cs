using System.Text;
using argus.Server.Budgets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace argus.Server.Tests;

public sealed class BudgetInputTests
{
    private static readonly Guid _categoryA = Guid.Parse("a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d");

    private static readonly Guid _categoryB = Guid.Parse("f1e2d3c4-b5a6-4978-8a9b-0c1d2e3f4a5b");

    [Theory]
    [InlineData("1", "1.00")]
    [InlineData("0.01", "0.01")]
    [InlineData("1000", "1000.00")]
    [InlineData("1000.5", "1000.50")]
    [InlineData("1000.55", "1000.55")]
    [InlineData("0001.20", "1.20")]
    [InlineData("9999999999999999.99", "9999999999999999.99")]
    public void ValidAmountsAreCanonicalized(string input, string canonical)
    {
        Assert.True(BudgetMoney.TryParse(input, out decimal amount));
        Assert.Equal(canonical, BudgetMoney.Format(amount));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("0.00")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("1,000")]
    [InlineData("1 000")]
    [InlineData("1e3")]
    [InlineData("1.")]
    [InlineData(".5")]
    [InlineData("1.234")]
    [InlineData("10000000000000000")]
    [InlineData("R1")]
    public void InvalidAmountsAreRejected(string? input)
    {
        Assert.False(BudgetMoney.TryParse(input, out _));
    }

    [Theory]
    [InlineData("0", 0L)]
    [InlineData("1", 1L)]
    [InlineData("9223372036854775807", long.MaxValue)]
    public void CanonicalExpectedRevisionsAreAccepted(string input, long expected)
    {
        Assert.True(BudgetRevisions.TryParseExpected(input, out long revision));
        Assert.Equal(expected, revision);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("-1")]
    [InlineData("+1")]
    [InlineData("01")]
    [InlineData("1.0")]
    [InlineData("9223372036854775808")]
    public void NonCanonicalRevisionsAreRejected(string? input)
    {
        Assert.False(BudgetRevisions.TryParseExpected(input, out _));
        Assert.False(BudgetRevisions.TryParsePositive(input, out _));
    }

    [Fact]
    public void PositiveRevisionsRejectZero()
    {
        Assert.False(BudgetRevisions.TryParsePositive("0", out _));
        Assert.True(BudgetRevisions.TryParsePositive("1", out long revision));
        Assert.Equal(1L, revision);
    }

    [Fact]
    public void PatchAcceptsSetClearAndCanonicalValues()
    {
        string body = $$"""
            {"expected_revision":"3","changes":[
              {"category_id":"{{_categoryA:D}}","planned_amount":"5000.00"},
              {"category_id":"{{_categoryB:D}}","planned_amount":null}
            ]}
            """;

        Assert.True(BudgetJson.TryParsePatch(Encoding.UTF8.GetBytes(body), out BudgetPatchRequest? request, out string? error));
        Assert.Null(error);
        Assert.NotNull(request);
        Assert.Equal(3L, request!.ExpectedRevision);
        Assert.Equal(2, request.Changes.Count);
        Assert.Equal(5000.00m, request.Changes[0].PlannedAmount);
        Assert.Null(request.Changes[1].PlannedAmount);
    }

    [Fact]
    public void PatchRejectsDuplicateUnknownAndWrongTypedMembers()
    {
        string duplicateRoot = $$"""
            {"expected_revision":"0","expected_revision":"0","changes":[{"category_id":"{{_categoryA:D}}","planned_amount":"1.00"}]}
            """;
        string duplicateChange = $$"""
            {"expected_revision":"0","changes":[{"category_id":"{{_categoryA:D}}","category_id":"{{_categoryB:D}}","planned_amount":"1.00"}]}
            """;
        string unknownRoot = $$"""
            {"expected_revision":"0","extra":1,"changes":[{"category_id":"{{_categoryA:D}}","planned_amount":"1.00"}]}
            """;
        string numericAmount = $$"""
            {"expected_revision":"0","changes":[{"category_id":"{{_categoryA:D}}","planned_amount":1000}]}
            """;
        string uppercaseId = $$"""
            {"expected_revision":"0","changes":[{"category_id":"{{_categoryA.ToString("D").ToUpperInvariant()}}","planned_amount":"1.00"}]}
            """;
        string duplicateCategory = $$"""
            {"expected_revision":"0","changes":[{"category_id":"{{_categoryA:D}}","planned_amount":"1.00"},{"category_id":"{{_categoryA:D}}","planned_amount":"2.00"}]}
            """;

        Assert.False(BudgetJson.TryParsePatch(Encoding.UTF8.GetBytes(duplicateRoot), out _, out _));
        Assert.False(BudgetJson.TryParsePatch(Encoding.UTF8.GetBytes(duplicateChange), out _, out _));
        Assert.False(BudgetJson.TryParsePatch(Encoding.UTF8.GetBytes(unknownRoot), out _, out _));
        Assert.False(BudgetJson.TryParsePatch(Encoding.UTF8.GetBytes(numericAmount), out _, out _));
        Assert.False(BudgetJson.TryParsePatch(Encoding.UTF8.GetBytes(uppercaseId), out _, out _));
        Assert.False(BudgetJson.TryParsePatch(Encoding.UTF8.GetBytes(duplicateCategory), out _, out _));
    }

    [Fact]
    public void PatchRejectsEmptyAndOversizedChangeSets()
    {
        string empty = """{"expected_revision":"0","changes":[]}""";
        Assert.False(BudgetJson.TryParsePatch(Encoding.UTF8.GetBytes(empty), out _, out _));

        string changes = string.Join(',', Enumerable.Range(0, 101).Select(index =>
        {
            Guid id = Guid.NewGuid();
            return $$"""{"category_id":"{{id:D}}","planned_amount":"1.00"}""";
        }));
        string oversized = $$"""{"expected_revision":"0","changes":[{{changes}}]}""";
        Assert.False(BudgetJson.TryParsePatch(Encoding.UTF8.GetBytes(oversized), out _, out _));
    }

    [Fact]
    public void CategoryPatchAcceptsOnlyItsMembersAndNormalizesConfirmation()
    {
        string body = """{"display_name":"Coffee","kind":"Expense","confirm_kind_change":null}""";
        Assert.True(BudgetJson.TryParseCategoryPatch(Encoding.UTF8.GetBytes(body), out CategoryPatchRequest? request, out _));
        Assert.Equal("Coffee", request!.DisplayName);
        Assert.Equal("Expense", request.Kind);
        Assert.False(request.ConfirmKindChange);

        Assert.False(BudgetJson.TryParseCategoryPatch(
            Encoding.UTF8.GetBytes("""{"display_name":"Coffee","kind":"Expense","extra":true}"""), out _, out _));
        Assert.False(BudgetJson.TryParseCategoryPatch(
            Encoding.UTF8.GetBytes("""{"display_name":"Coffee","display_name":"Tea","kind":"Expense"}"""), out _, out _));
        Assert.False(BudgetJson.TryParseCategoryPatch(
            Encoding.UTF8.GetBytes("""{"display_name":"Coffee"}"""), out _, out _));
    }

    [Fact]
    public void ImpactHeaderAcceptsMatchingAmountAndNone()
    {
        Assert.True(BudgetJson.TryParseImpactHeader(
            new StringValues($"{_categoryA:D}:5"), _categoryA, out BudgetImpactRequest amount, out _));
        Assert.True(amount.Present);
        Assert.Equal(5L, amount.Confirmation!.Revision);

        Assert.True(BudgetJson.TryParseImpactHeader(
            new StringValues($"{_categoryA:D}:none"), _categoryA, out BudgetImpactRequest none, out _));
        Assert.True(none.Present);
        Assert.Null(none.Confirmation!.Revision);

        Assert.True(BudgetJson.TryParseImpactHeader(StringValues.Empty, _categoryA, out BudgetImpactRequest absent, out _));
        Assert.False(absent.Present);
    }

    [Fact]
    public void ImpactHeaderRejectsWrongCategoryNonCanonicalRevisionAndDuplicates()
    {
        Assert.False(BudgetJson.TryParseImpactHeader(new StringValues($"{_categoryB:D}:5"), _categoryA, out _, out _));
        Assert.False(BudgetJson.TryParseImpactHeader(new StringValues($"{_categoryA:D}:0"), _categoryA, out _, out _));
        Assert.False(BudgetJson.TryParseImpactHeader(new StringValues($"{_categoryA:D}:05"), _categoryA, out _, out _));
        Assert.False(BudgetJson.TryParseImpactHeader(new StringValues($"{_categoryA:D}:5:6"), _categoryA, out _, out _));
        Assert.False(BudgetJson.TryParseImpactHeader(new StringValues([$"{_categoryA:D}:5", $"{_categoryA:D}:none"]), _categoryA, out _, out _));
        Assert.False(BudgetJson.TryParseImpactHeader(new StringValues($"{_categoryA.ToString("D").ToUpperInvariant()}:5"), _categoryA, out _, out _));
    }

    [Fact]
    public async Task BoundedBodyRejectsContentLengthAndChunkedOverflow()
    {
        byte[] exact = new byte[BudgetLimits.BodyBytes];
        byte[] tooLarge = new byte[BudgetLimits.BodyBytes + 1];

        DefaultHttpContext exactContext = new();
        exactContext.Request.Body = new MemoryStream(exact);
        exactContext.Request.ContentLength = exact.Length;
        (byte[]? body, bool tooLargeByLength) = await BudgetJson.ReadBoundedBodyAsync(exactContext.Request, CancellationToken.None);
        Assert.False(tooLargeByLength);
        Assert.Equal(exact.Length, body!.Length);

        DefaultHttpContext declaredContext = new();
        declaredContext.Request.Body = new MemoryStream(tooLarge);
        declaredContext.Request.ContentLength = tooLarge.Length;
        (byte[]? declared, bool tooLargeDeclared) = await BudgetJson.ReadBoundedBodyAsync(declaredContext.Request, CancellationToken.None);
        Assert.True(tooLargeDeclared);
        Assert.Null(declared);

        DefaultHttpContext chunkedContext = new();
        chunkedContext.Request.Body = new MemoryStream(tooLarge);
        chunkedContext.Request.ContentLength = null;
        (byte[]? chunked, bool tooLargeChunked) = await BudgetJson.ReadBoundedBodyAsync(chunkedContext.Request, CancellationToken.None);
        Assert.True(tooLargeChunked);
        Assert.Null(chunked);
    }
}
