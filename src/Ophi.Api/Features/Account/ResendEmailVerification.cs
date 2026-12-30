using Microsoft.EntityFrameworkCore;
using Ophi.Api.Common;
using Ophi.Api.Common.Auth;
using Ophi.Api.Common.Exceptions;
using Ophi.Api.Common.Extensions;
using Ophi.Infrastructure.Email;
using Ophi.Infrastructure.Persistence;
using Wolverine;

namespace Ophi.Api.Features.Account;

public static class ResendEmailVerification
{
    public record Command(Guid UserId);

    public class Handler(OphiDbContext dbContext, IEmailService emailService, IMessageBus bus)
    {
        public async Task Handle(Command request, CancellationToken cancellationToken)
        {
            var user = await dbContext.Users.FirstOrDefaultAsync(u => u.Id == request.UserId, cancellationToken)
                ?? throw new UnauthorizedException();

            if (user.EmailVerified) return;
            if (!emailService.IsConfigured)
                throw new ApiException("This server cannot send email", 409, "EmailNotConfigured");

            // The address of a change that is waiting is the one to confirm.
            var address = user.PendingEmail ?? user.Email;
            user.RequestEmailChange(address);
            await dbContext.SaveChangesAsync(cancellationToken);
            await bus.PublishAsync(new UpdateProfile.SendEmailChangeConfirmation(user.Id, address));
        }
    }

    public static void MapResendEmailVerificationEndpoint(this IEndpointRouteBuilder routes) =>
        routes.MapPost("/api/v1/account/email/verification", async (IMessageBus bus, HttpContext context) =>
        {
            await bus.InvokeAsync(new Command(context.User.GetUserId()));
            return Results.NoContent();
        })
        .WithName("ResendEmailVerification")
        .WithTags("Account")
        .WithSummary("Send the confirmation link again")
        .WithDescription("Mails a new confirmation link (valid 24 hours) to the address of an account that has not confirmed it. The earlier link stops working. Does nothing for a confirmed account.")
        .Produces(204)
        .RequireAuthorization(AuthPolicies.SessionOnly)
        .RequireAuthLimits();
}
