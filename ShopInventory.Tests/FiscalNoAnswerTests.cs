using System.Net;
using ShopInventory.Common.Fiscalization;

namespace ShopInventory.Tests;

/// <summary>
/// Which failures the passes that file treat as "nobody answered" rather than as an answer.
/// </summary>
public sealed class FiscalNoAnswerTests
{
    [Fact]
    public void Only_a_missing_answer_counts_not_an_answer_the_caller_disliked()
    {
        Assert.True(FiscalNoAnswer.IsNoAnswer(
            new InvalidOperationException("The device could not be asked.", new HttpRequestException("refused"))));
        Assert.True(FiscalNoAnswer.IsNoAnswer(
            new TaskCanceledException("timed out", new TimeoutException())));
        Assert.True(FiscalNoAnswer.IsNoAnswer(new TimeoutException()));

        Assert.False(FiscalNoAnswer.IsNoAnswer(
            new HttpRequestException("Internal Server Error", null, HttpStatusCode.InternalServerError)));
        Assert.False(FiscalNoAnswer.IsNoAnswer(
            new InvalidOperationException("The device did not say whether it already holds this receipt.")));
        Assert.False(FiscalNoAnswer.IsNoAnswer(new TaskCanceledException("the caller gave up")));
    }
}
