using System.Net;
using System.Text;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Configuration;
using ShopInventory.Controllers;
using ShopInventory.DTOs;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>
/// OpenWA answers <c>POST /api/sessions/{id}/start</c> only once its Chrome is up and WhatsApp Web
/// has loaded, which takes longer than the API's 30-second deadline. On 2026-12-06 the console said
/// "OpenWA did not answer ... within 30 seconds" in red while it listed fiscal-alerts as initializing
/// right beside the message, and the start carried on at the gateway. These tests run the real OpenWA
/// client against a gateway that never answers the start, as that one did.
/// </summary>
public sealed class WhatsAppSessionStartTimeoutTests
{
    private const string SessionId = "3270941b-0206-46dd-a56c-ff4e98f0d728";

    [Theory]
    [InlineData("initializing")]
    [InlineData("authenticating")]
    [InlineData("qr_ready")]
    public async Task A_start_the_gateway_is_still_working_on_is_accepted_not_failed(string status)
    {
        var gateway = new Gateway { SessionStatus = status };
        var registrar = new RecordingRegistrar();

        var result = await Controller(gateway, registrar).StartSession(SessionId, CancellationToken.None);

        var accepted = Assert.IsType<AcceptedResult>(result);
        var session = Assert.IsType<WhatsAppSessionDto>(accepted.Value);
        Assert.Equal(SessionId, session.Id);
        Assert.Equal(status, session.Status);

        // The webhook is still put right, as it is after a start that answered in time
        Assert.Equal([SessionId], registrar.Ensured);
    }

    [Fact]
    public async Task A_start_that_finished_just_after_the_deadline_is_answered_as_done()
    {
        var gateway = new Gateway { SessionStatus = "ready" };

        var result = await Controller(gateway, new RecordingRegistrar()).StartSession(SessionId, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal("ready", Assert.IsType<WhatsAppSessionDto>(ok.Value).Status);
    }

    [Theory]
    [InlineData("disconnected")]
    [InlineData("failed")]
    [InlineData("created")]
    public async Task A_session_that_is_not_on_its_way_up_keeps_the_timeout_as_its_error(string status)
    {
        var gateway = new Gateway { SessionStatus = status };
        var registrar = new RecordingRegistrar();

        var result = await Controller(gateway, registrar).StartSession(SessionId, CancellationToken.None);

        AssertTimeoutReported(result);
        Assert.Empty(registrar.Ensured);
    }

    [Fact]
    public async Task A_session_the_gateway_no_longer_lists_keeps_the_timeout_as_its_error()
    {
        var gateway = new Gateway { SessionStatus = "initializing", ListedSessionId = "another-session" };

        var result = await Controller(gateway, new RecordingRegistrar()).StartSession(SessionId, CancellationToken.None);

        AssertTimeoutReported(result);
    }

    [Fact]
    public async Task A_session_list_that_cannot_be_read_keeps_the_timeout_as_its_error()
    {
        var gateway = new Gateway { SessionStatus = "initializing", SessionListFails = true };

        var result = await Controller(gateway, new RecordingRegistrar()).StartSession(SessionId, CancellationToken.None);

        AssertTimeoutReported(result);
    }

    [Fact]
    public async Task A_start_answered_in_time_is_unchanged()
    {
        var gateway = new Gateway { SessionStatus = "initializing", StartAnswers = true };
        var registrar = new RecordingRegistrar();

        var result = await Controller(gateway, registrar).StartSession(SessionId, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.Equal(SessionId, Assert.IsType<WhatsAppSessionDto>(ok.Value).Id);
        Assert.Equal([SessionId], registrar.Ensured);
        Assert.DoesNotContain(gateway.Requests, request => request == "GET /api/sessions");
    }

    private static void AssertTimeoutReported(IActionResult result)
    {
        var problem = Assert.IsType<ObjectResult>(result);
        var details = Assert.IsType<ProblemDetails>(problem.Value);
        Assert.Equal(StatusCodes.Status500InternalServerError, problem.StatusCode);
        Assert.Contains($"OpenWA did not answer POST /api/sessions/{SessionId}/start within 1 seconds.", details.Title);
    }

    private static WhatsAppController Controller(Gateway gateway, RecordingRegistrar registrar)
    {
        var settings = new OpenWASettings
        {
            Enabled = true,
            BaseUrl = "http://127.0.0.1:2785",
            ApiKey = "key",
            TimeoutSeconds = 1
        };

        // HttpClient's own timeout is off, so the start can end only by the client's own deadline
        var http = new HttpClient(gateway)
        {
            BaseAddress = new Uri(settings.BaseUrl),
            Timeout = Timeout.InfiniteTimeSpan
        };
        var client = new OpenWAClient(http, Options.Create(settings), NullLogger<OpenWAClient>.Instance);

        return new WhatsAppController(
            StubProxy.Unused<IMediator>(),
            client,
            registrar,
            Options.Create(settings),
            NullLogger<WhatsAppController>.Instance);
    }

    /// <summary>
    /// The gateway as it was that morning: it takes the start and never answers it, and it answers the
    /// session list at once.
    /// </summary>
    private sealed class Gateway : HttpMessageHandler
    {
        public required string SessionStatus { get; init; }

        public string ListedSessionId { get; init; } = SessionId;

        public bool StartAnswers { get; init; }

        public bool SessionListFails { get; init; }

        public List<string> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Requests)
            {
                Requests.Add($"{request.Method} {path}");
            }

            if (request.Method == HttpMethod.Post && path == $"/api/sessions/{SessionId}/start")
            {
                if (!StartAnswers)
                {
                    // Bounded so that a deadline that never fires fails the test rather than hanging it
                    await Task.Delay(TimeSpan.FromSeconds(60), cancellationToken);
                    throw new InvalidOperationException("The client's deadline did not end the start.");
                }

                return Json(Session(SessionId));
            }

            if (request.Method == HttpMethod.Get && path == "/api/sessions")
            {
                return SessionListFails
                    ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") }
                    : Json($"[{Session(ListedSessionId)}]");
            }

            throw new InvalidOperationException($"Unexpected OpenWA call: {request.Method} {path}");
        }

        private string Session(string id) =>
            $$"""{"id":"{{id}}","name":"fiscal-alerts","status":"{{SessionStatus}}","phone":"263788682430"}""";

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private sealed class RecordingRegistrar : IOpenWAWebhookRegistrar
    {
        public List<string> Ensured { get; } = [];

        public Task<WhatsAppWebhookStatusDto> EnsureAsync(string sessionId, CancellationToken cancellationToken = default)
        {
            Ensured.Add(sessionId);
            return Task.FromResult(new WhatsAppWebhookStatusDto { SessionId = sessionId, Registered = true });
        }

        public Task<WhatsAppWebhookStatusDto> GetStatusAsync(string sessionId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
