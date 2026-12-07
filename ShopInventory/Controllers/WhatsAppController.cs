using ErrorOr;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Net;
using ShopInventory.Common.Errors;
using ShopInventory.Common.Security;
using ShopInventory.Configuration;
using ShopInventory.DTOs;
using ShopInventory.Features.WhatsApp.Commands.ReceiveOpenWAWebhook;
using ShopInventory.Features.WhatsApp.Queries.GetWhatsAppHealth;
using ShopInventory.Features.WhatsApp.Queries.GetWhatsAppInbox;
using ShopInventory.Features.WhatsApp.Queries.GetWhatsAppRawPayload;
using ShopInventory.Middleware;
using ShopInventory.Services;

namespace ShopInventory.Controllers;

[Route("api/whatsapp")]
[Authorize(Policy = "AdminOnly")]
public class WhatsAppController(
    IMediator mediator,
    IOpenWAClient openWaClient,
    IOpenWAWebhookRegistrar webhookRegistrar,
    IOptions<OpenWASettings> settings,
    ILogger<WhatsAppController> logger) : ApiControllerBase
{
    private readonly IMediator _mediator = mediator;
    private readonly IOpenWAClient _openWaClient = openWaClient;
    private readonly IOpenWAWebhookRegistrar _webhookRegistrar = webhookRegistrar;
    private readonly OpenWASettings _settings = settings.Value;
    private readonly ILogger<WhatsAppController> _logger = logger;

    /// <summary>
    /// Bridge health
    /// </summary>
    [HttpGet("health")]
    [ProducesResponseType(typeof(WhatsAppHealthDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetHealth(CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(new GetWhatsAppHealthQuery(), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// The WhatsApp inbox
    /// </summary>
    [HttpGet("messages")]
    [ProducesResponseType(typeof(WhatsAppInboxResponseDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetMessages(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? search = null,
        CancellationToken cancellationToken = default)
    {
        var result = await _mediator.Send(new GetWhatsAppInboxQuery(page, pageSize, search), cancellationToken);
        return result.Match(value => Ok(value), errors => Problem(errors));
    }

    /// <summary>
    /// One message's webhook body, as received
    /// </summary>
    /// <remarks>
    /// The inbox list does not carry it: a received attachment is kept in it whole, base64 in
    /// <c>data.media.data</c>, up to the webhook's 20 MB. This is the stored body verbatim,
    /// attachment included.
    /// </remarks>
    [HttpGet("messages/{id:int}/raw")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetMessageRawPayload(int id, CancellationToken cancellationToken)
    {
        var result = await _mediator.Send(new GetWhatsAppRawPayloadQuery(id), cancellationToken);
        return result.Match(value => Content(value, "application/json"), errors => Problem(errors));
    }

    /// <summary>
    /// List the WhatsApp bridge sessions
    /// </summary>
    [HttpGet("sessions")]
    [ProducesResponseType(typeof(List<WhatsAppSessionDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSessions(CancellationToken cancellationToken)
    {
        var configurationErrors = ValidateOperatorAccess();
        if (configurationErrors is not null)
        {
            return Problem(configurationErrors);
        }

        try
        {
            var sessions = await _openWaClient.GetSessionsAsync(cancellationToken);
            return Ok(sessions);
        }
        catch (Exception ex)
        {
            return BuildGatewayFailure(ex, "retrieve WhatsApp sessions");
        }
    }

    /// <summary>
    /// Create a WhatsApp bridge session
    /// </summary>
    [HttpPost("sessions")]
    [ProducesResponseType(typeof(WhatsAppSessionDto), StatusCodes.Status201Created)]
    public async Task<IActionResult> CreateSession([FromBody] WhatsAppCreateSessionRequestDto request, CancellationToken cancellationToken)
    {
        var configurationErrors = ValidateOperatorAccess();
        if (configurationErrors is not null)
        {
            return Problem(configurationErrors);
        }

        try
        {
            var session = await _openWaClient.CreateSessionAsync(request, cancellationToken);

            // A session with no webhook receives nothing. Register it here rather than leaving it
            // to a separate operator step that has no prompt and no reminder.
            await EnsureWebhookAsync(session.Id, cancellationToken);

            return StatusCode(StatusCodes.Status201Created, session);
        }
        catch (Exception ex)
        {
            return BuildGatewayFailure(ex, $"create WhatsApp session {request.Name}");
        }
    }

    /// <summary>
    /// Start a WhatsApp session
    /// </summary>
    /// <remarks>
    /// Answers 202 with the session when OpenWA is still starting it after the call's deadline (see
    /// <see cref="AnswerStartStillRunningAsync"/>), and 200 when OpenWA answered in time.
    /// </remarks>
    [HttpPost("sessions/{sessionId}/start")]
    [ProducesResponseType(typeof(WhatsAppSessionDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(WhatsAppSessionDto), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> StartSession(string sessionId, CancellationToken cancellationToken)
    {
        var configurationErrors = ValidateOperatorAccess();
        if (configurationErrors is not null)
        {
            return Problem(configurationErrors);
        }

        try
        {
            var session = await _openWaClient.StartSessionAsync(sessionId, cancellationToken);

            // Re-assert on every start. This is what repairs a session whose webhook was lost to
            // an OpenWA data reset, or whose secret no longer matches OpenWA:WebhookSecret.
            await EnsureWebhookAsync(sessionId, cancellationToken);

            return Ok(session);
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException && !cancellationToken.IsCancellationRequested)
        {
            return await AnswerStartStillRunningAsync(sessionId, ex, cancellationToken);
        }
        catch (Exception ex)
        {
            return BuildGatewayFailure(ex, $"start WhatsApp session {sessionId}");
        }
    }

    /// <summary>
    /// OpenWA answers a start only once its Chrome is up and WhatsApp Web has loaded, which on the
    /// gateway host often takes longer than the call's deadline. Its own watchdog gives each step
    /// five minutes. Giving up on the answer does not stop the start: OpenWA carries on, and the
    /// session moves on to QR READY or READY. On 2026-12-06 the console reported "OpenWA did not
    /// answer ... within 30 seconds" while it showed fiscal-alerts initializing beside the error.
    /// So the session is read back. If OpenWA is still starting it, or has finished, the start
    /// succeeded and is answered as such. A session that is not on its way up keeps the timeout as
    /// its error.
    /// </summary>
    private async Task<IActionResult> AnswerStartStillRunningAsync(
        string sessionId,
        TaskCanceledException startTimeout,
        CancellationToken cancellationToken)
    {
        // The id comes from the route, so it is neutralised before it reaches a log line
        var loggedSessionId = SensitiveDataSanitizer.SanitizeIdentifierForLog(sessionId);

        WhatsAppSessionDto? session = null;
        try
        {
            var sessions = await _openWaClient.GetSessionsAsync(cancellationToken);
            session = sessions.FirstOrDefault(candidate => string.Equals(candidate.Id, sessionId, StringComparison.Ordinal));
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read WhatsApp session {SessionId} back after its start timed out", loggedSessionId);
        }

        if (session is null || !IsStartingOrStarted(session.Status))
        {
            return BuildGatewayFailure(startTimeout, $"start WhatsApp session {sessionId}");
        }

        _logger.LogInformation(
            "OpenWA had not answered the start of WhatsApp session {SessionId} in time, but it is {Status}; the start goes on at the gateway",
            loggedSessionId,
            SensitiveDataSanitizer.SanitizeIdentifierForLog(session.Status));

        await EnsureWebhookAsync(sessionId, cancellationToken);

        return string.Equals(session.Status, "ready", StringComparison.OrdinalIgnoreCase)
            ? Ok(session)
            : Accepted(session);
    }

    private static bool IsStartingOrStarted(string? status) =>
        (status ?? string.Empty).ToLowerInvariant() is "initializing" or "authenticating" or "qr_ready" or "ready";

    /// <summary>
    /// Stop a WhatsApp session
    /// </summary>
    [HttpPost("sessions/{sessionId}/stop")]
    [ProducesResponseType(typeof(WhatsAppSessionDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> StopSession(string sessionId, CancellationToken cancellationToken)
    {
        var configurationErrors = ValidateOperatorAccess();
        if (configurationErrors is not null)
        {
            return Problem(configurationErrors);
        }

        try
        {
            var session = await _openWaClient.StopSessionAsync(sessionId, cancellationToken);
            return Ok(session);
        }
        catch (Exception ex)
        {
            return BuildGatewayFailure(ex, $"stop WhatsApp session {sessionId}");
        }
    }

    /// <summary>
    /// The QR code to scan
    /// </summary>
    [HttpGet("sessions/{sessionId}/qr")]
    [ProducesResponseType(typeof(WhatsAppQrCodeDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSessionQrCode(string sessionId, CancellationToken cancellationToken)
    {
        var configurationErrors = ValidateOperatorAccess();
        if (configurationErrors is not null)
        {
            return Problem(configurationErrors);
        }

        try
        {
            var qrCode = await _openWaClient.GetSessionQrCodeAsync(sessionId, cancellationToken);
            return Ok(qrCode);
        }
        catch (Exception ex)
        {
            return BuildGatewayFailure(ex, $"retrieve the QR code for session {sessionId}");
        }
    }

    /// <summary>
    /// Whether OpenWA is holding a webhook that delivers this session's messages to this API
    /// </summary>
    [HttpGet("sessions/{sessionId}/webhook")]
    [ProducesResponseType(typeof(WhatsAppWebhookStatusDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> GetSessionWebhook(string sessionId, CancellationToken cancellationToken)
    {
        var configurationErrors = ValidateOperatorAccess();
        if (configurationErrors is not null)
        {
            return Problem(configurationErrors);
        }

        return Ok(await _webhookRegistrar.GetStatusAsync(sessionId, cancellationToken));
    }

    /// <summary>
    /// Register or repair the inbound webhook for a session
    /// </summary>
    [HttpPost("sessions/{sessionId}/webhook")]
    [ProducesResponseType(typeof(WhatsAppWebhookStatusDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> EnsureSessionWebhook(string sessionId, CancellationToken cancellationToken)
    {
        var configurationErrors = ValidateOperatorAccess();
        if (configurationErrors is not null)
        {
            return Problem(configurationErrors);
        }

        return Ok(await _webhookRegistrar.EnsureAsync(sessionId, cancellationToken));
    }

    /// <summary>
    /// Send a message
    /// </summary>
    [HttpPost("sessions/{sessionId}/messages/send-text")]
    [ProducesResponseType(typeof(WhatsAppMessageDispatchDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> SendText(string sessionId, [FromBody] WhatsAppSendTextRequestDto request, CancellationToken cancellationToken)
    {
        var configurationErrors = ValidateOperatorAccess();
        if (configurationErrors is not null)
        {
            return Problem(configurationErrors);
        }

        try
        {
            var response = await _openWaClient.SendTextAsync(sessionId, request, cancellationToken);
            return Ok(response);
        }
        catch (Exception ex)
        {
            return BuildGatewayFailure(ex, $"send a WhatsApp message through session {sessionId}");
        }
    }

    /// <summary>
    /// Reply to a message in a WhatsApp session
    /// </summary>
    [HttpPost("sessions/{sessionId}/messages/reply")]
    [ProducesResponseType(typeof(WhatsAppMessageDispatchDto), StatusCodes.Status200OK)]
    public async Task<IActionResult> Reply(string sessionId, [FromBody] WhatsAppReplyRequestDto request, CancellationToken cancellationToken)
    {
        var configurationErrors = ValidateOperatorAccess();
        if (configurationErrors is not null)
        {
            return Problem(configurationErrors);
        }

        try
        {
            var response = await _openWaClient.ReplyAsync(sessionId, request, cancellationToken);
            return Ok(response);
        }
        catch (Exception ex)
        {
            return BuildGatewayFailure(ex, $"reply through WhatsApp session {sessionId}");
        }
    }

    /// <summary>
    /// Anonymous. Inbound from the bridge. application/json only, answers 202
    /// </summary>
    /// <remarks>
    /// OpenWA posts a received attachment inside the body, base64 in <c>data.media.data</c>, which
    /// is 4/3 of the file. Under the middleware's 1 MB default anything over about 750 KB was
    /// answered 413, retried three times by OpenWA and dropped. The limit is the 20 MB server cap
    /// (Program.cs, web.config), which holds what WhatsApp sends: an image (5 MB, 6.7 MB encoded)
    /// and audio, video or a document up to about 15 MB. A bigger file would need that cap raised
    /// for an anonymous route whose rows are kept for good, so it is still refused.
    /// </remarks>
    [HttpPost("webhook/openwa")]
    [AllowAnonymous]
    [Consumes("application/json")]
    [MaxRequestBodySize(20 * 1024 * 1024)]
    [ProducesResponseType(typeof(WhatsAppWebhookReceiptDto), StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ReceiveOpenWaWebhook(CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(Request.Body);
        var rawPayload = await reader.ReadToEndAsync(cancellationToken);

        var providedSignature = Request.Headers["X-OpenWA-Signature"].FirstOrDefault()
            ?? Request.Headers["X-Webhook-Signature"].FirstOrDefault();

        var providedEventType = Request.Headers["X-Webhook-Event"].FirstOrDefault()
            ?? Request.Headers["X-OpenWA-Event"].FirstOrDefault()
            ?? Request.Query["event"].FirstOrDefault();

        var idempotencyKey = Request.Headers["X-OpenWA-Idempotency-Key"].FirstOrDefault();
        var deliveryId = Request.Headers["X-OpenWA-Delivery-Id"].FirstOrDefault();

        var result = await _mediator.Send(
            new ReceiveOpenWAWebhookCommand(rawPayload, providedSignature, providedEventType, idempotencyKey, deliveryId, Request.Path.Value),
            cancellationToken);

        return result.Match(value => Accepted(value), errors => Problem(errors));
    }

    /// <summary>
    /// Registers the inbound webhook without letting a registration fault fail the caller's own
    /// operation. The session was still created or started, and saying otherwise would send an
    /// operator to undo work that succeeded. The registrar reports the fault in its status and
    /// logs it; the console reads it back from the webhook endpoint.
    /// </summary>
    private async Task EnsureWebhookAsync(string sessionId, CancellationToken cancellationToken)
    {
        var status = await _webhookRegistrar.EnsureAsync(sessionId, cancellationToken);

        if (!status.Registered)
        {
            _logger.LogWarning(
                "WhatsApp session {SessionId} has no working inbound webhook: {Message}",
                sessionId,
                status.Message);
        }
    }

    private List<Error>? ValidateOperatorAccess()
    {
        var errors = new List<Error>();

        if (!_settings.Enabled)
        {
            errors.Add(Errors.WhatsApp.Disabled);
        }

        if (string.IsNullOrWhiteSpace(_settings.BaseUrl) || _settings.BaseUrl.StartsWith("${", StringComparison.Ordinal))
        {
            errors.Add(Errors.WhatsApp.InvalidConfiguration("OpenWA:BaseUrl must be configured to a valid absolute URL."));
        }

        if (string.IsNullOrWhiteSpace(_settings.ApiKey) || _settings.ApiKey.StartsWith("${", StringComparison.Ordinal))
        {
            errors.Add(Errors.WhatsApp.InvalidConfiguration("OpenWA:ApiKey must be configured before using session and messaging controls."));
        }

        return errors.Count == 0 ? null : errors;
    }

    private IActionResult BuildGatewayFailure(Exception ex, string operation)
    {
        _logger.LogError(ex, "Failed to {Operation}", operation);

        return ex switch
        {
            OpenWAGatewayException gatewayException => Problem(
                statusCode: MapGatewayStatusCode(gatewayException.StatusCode),
                title: gatewayException.Message),
            HttpRequestException httpRequestException => Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: string.IsNullOrWhiteSpace(httpRequestException.Message)
                    ? "OpenWA is unreachable. Start the gateway and try again."
                    : httpRequestException.Message),
            _ => Problem(
                statusCode: StatusCodes.Status500InternalServerError,
                title: ex.Message)
        };
    }

    private static int MapGatewayStatusCode(HttpStatusCode statusCode)
    {
        return statusCode switch
        {
            HttpStatusCode.BadRequest => StatusCodes.Status400BadRequest,
            HttpStatusCode.NotFound => StatusCodes.Status404NotFound,
            HttpStatusCode.Conflict => StatusCodes.Status409Conflict,
            HttpStatusCode.Unauthorized => StatusCodes.Status503ServiceUnavailable,
            HttpStatusCode.Forbidden => StatusCodes.Status503ServiceUnavailable,
            _ when (int)statusCode >= 500 => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status502BadGateway
        };
    }
}