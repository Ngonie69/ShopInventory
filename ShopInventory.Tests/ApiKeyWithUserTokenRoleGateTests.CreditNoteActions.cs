using System.Security.Claims;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Controllers;
using ShopInventory.Models;
using ApiBulkCancelCommand = ShopInventory.Features.CreditNotes.Commands.BulkCancelCreditNotes.BulkCancelCreditNotesCommand;
using ApiBulkCancelRequest = ShopInventory.Features.CreditNotes.Commands.BulkCancelCreditNotes.BulkCancelCreditNotesRequest;
using ApiDuplicateCommand = ShopInventory.Features.CreditNotes.Commands.DuplicateCancelledCreditNotes.DuplicateCancelledCreditNotesCommand;
using ApiDuplicateRequest = ShopInventory.Features.CreditNotes.Commands.DuplicateCancelledCreditNotes.DuplicateCancelledCreditNotesRequest;

namespace ShopInventory.Tests;

/// <summary>
/// What <see cref="CreditNoteController"/>'s bulk actions do with the caller the API authenticated:
/// past the policy and the permission filter, each needs the acting user's id.
/// </summary>
public sealed partial class ApiKeyWithUserTokenRoleGateTests
{
    /// <summary>
    /// The Web's key alone authenticates as the key, which names no user, so "Cancel selected" and
    /// "Duplicate" sent without the person's token are refused 401 by the action itself, even though
    /// the key's Admin roles pass the policy and the permission check. That is how both buttons failed
    /// for everyone while the Web's handlers sent on the long-running client with the key alone.
    /// </summary>
    [Fact]
    public async Task Credit_note_bulk_actions_refuse_the_web_key_alone_because_it_names_no_user()
    {
        await using var services = BuildServices();
        var keyAlone = await EvaluateAsync(services, BulkCancelCreditNotes, WebApiKey, bearerToken: null);
        Assert.True(keyAlone.Result.Succeeded, "the key passes the policy");
        Assert.Equal(StatusCodes.Status200OK, await EvaluateWithPermissionsAsync(services, BulkCancelCreditNotes, WebApiKey, bearerToken: null));
        Assert.Equal(StatusCodes.Status200OK, await EvaluateWithPermissionsAsync(services, DuplicateCancelledCreditNotes, WebApiKey, bearerToken: null));

        var (controller, reached) = CreditNoteControllerFor(keyAlone.User);

        Assert.IsType<UnauthorizedResult>(await controller.BulkCancel(new ApiBulkCancelRequest([4101], "Raised twice"), CancellationToken.None));
        Assert.IsType<UnauthorizedResult>(await controller.DuplicateCancelled(new ApiDuplicateRequest([4101], "Raised twice"), CancellationToken.None));
        Assert.Empty(reached);
    }

    /// <summary>
    /// With the person's token beside the key, as the Web's handlers now send, the actions go ahead
    /// for that person: the command carries the cashier's id.
    /// </summary>
    [Fact]
    public async Task Credit_note_bulk_actions_act_for_the_user_whose_token_comes_beside_the_key()
    {
        await using var services = BuildServices();
        var withUser = await EvaluateAsync(services, BulkCancelCreditNotes, WebApiKey, UserToken(ApplicationRoles.Cashier));
        Assert.True(withUser.Result.Succeeded);
        var cashierId = Guid.Parse(withUser.User.FindFirstValue(ClaimTypes.NameIdentifier)!);

        var (controller, reached) = CreditNoteControllerFor(withUser.User);

        await Assert.ThrowsAsync<ReachedMediator>(() =>
            controller.BulkCancel(new ApiBulkCancelRequest([4101], "Raised twice"), CancellationToken.None));
        await Assert.ThrowsAsync<ReachedMediator>(() =>
            controller.DuplicateCancelled(new ApiDuplicateRequest([4101], "Raised twice"), CancellationToken.None));

        Assert.Collection(
            reached,
            command => Assert.Equal(cashierId, Assert.IsType<ApiBulkCancelCommand>(command).UserId),
            command => Assert.Equal(cashierId, Assert.IsType<ApiDuplicateCommand>(command).UserId));
    }

    /// <summary>
    /// The controller over a mediator that records the command it is sent and stops there: what the
    /// command does in SAP is not what these tests are about.
    /// </summary>
    private static (CreditNoteController Controller, List<object> Reached) CreditNoteControllerFor(ClaimsPrincipal user)
    {
        var reached = new List<object>();
        var mediator = StubProxy.For<IMediator>((method, args) =>
        {
            if (method.Name == nameof(IMediator.Send) && args is [var command, ..] && command is not null)
            {
                reached.Add(command);
                throw new ReachedMediator();
            }

            return null;
        });

        var controller = new CreditNoteController(mediator)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = user } }
        };
        return (controller, reached);
    }

    private sealed class ReachedMediator : Exception;
}
