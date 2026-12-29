using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// Photos chosen together on /pods are all kept. The API takes a second POD from one person within 15 seconds
/// for the first sent twice: of two photos sent as one POD each, it stored one and the page reported both.
/// </summary>
public sealed class PodSeveralPagesUploadTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_api_is_told_when_a_photo_is_one_of_several(bool several)
    {
        var forms = new List<string>();
        var session = ExpiringSession.RejectedByTheApi(request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/pod"))
            {
                forms.Add(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            }

            return "{}";
        });

        var (success, _, _) = await Pods(session).UploadPodAsync(
            7, new MemoryStream([1, 2, 3]), "page-2.jpg", "image/jpeg", isOneOfSeveral: several);

        Assert.True(success);
        Assert.Equal(several, Assert.Single(forms).Contains("name=isAdditionalPage"));
    }

    [Fact]
    public async Task A_photo_that_never_arrived_says_why()
    {
        var photo = new BrowserUploadStream(3, _ => throw new BrowserUploadException("the connection was lost"));

        var (success, message, _) = await Pods(ExpiringSession.RejectedByTheApi())
            .UploadPodAsync(7, photo, "page-1.jpg", "image/jpeg");

        Assert.False(success);
        Assert.Equal("the connection was lost", message);
    }

    private static PodService Pods(ExpiringSession session) =>
        new(session.HttpClient, NullLogger<PodService>.Instance, session.LocalStorage, session.AuthStateProvider);
}
