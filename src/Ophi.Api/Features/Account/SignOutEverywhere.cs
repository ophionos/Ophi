using Microsoft.EntityFrameworkCore;
using Ophi.Api.Common;
using Ophi.Api.Common.Auth;
using Ophi.Api.Common.Exceptions;
using Ophi.Api.Common.Extensions;
using Ophi.Api.Features.Auth;
using Ophi.Infrastructure.Persistence;
using Wolverine;

namespace Ophi.Api.Features.Account;

public static class SignOutEverywhere
{
    public record Request(bool RevokeApiKeys = false);

    public record Command(Guid UserId, bool RevokeApiKeys);

    public record Result(Guid Id, string Email, string Name, string SecurityStamp, int ApiKeysRevoked);

    public record Response(int ApiKeysRevoked);

    public class Handler(OphiDbContext dbContext, SecurityStampGuard stampGuard, ILogger<Handler> logger)
    {
        public async Task<Result> Handle(Command request, CancellationToken cancellationToken)
        {
            var user = await dbContext.Users.FirstOrDefaultAsync(u => u.Id == request.UserId, cancellationToken)
                ?? throw new UnauthorizedException();

            // Before the sessions: when either part fails, trying again finishes the job.
            var revoked = request.RevokeApiKeys
                ? await dbContext.ApiKeys.Where(k => k.UserId == user.Id).ExecuteDeleteAsync(cancellationToken)
                : 0;

            user.SignOutEverywhere();
            await dbContext.SaveChangesAsync(cancellationToken);
            stampGuard.Refresh(user.Id, user.SecurityStamp);

            logger.LogInformation("User {UserId} signed out everywhere; {Count} API keys revoked", user.Id, revoked);
            return new Result(user.Id, user.Email, user.Name, user.SecurityStamp, revoked);
        }
    }

    public static void MapSignOutEverywhereEndpoint(this IEndpointRouteBuilder routes) =>
        routes.MapPost("/api/v1/account/sign-out-everywhere", async (Request request, IMessageBus bus, HttpContext context) =>
        {
            var result = await bus.InvokeAsync<Result>(new Command(context.User.GetUserId(), request.RevokeApiKeys));
            // The new stamp ended this session too.
            await context.SignInUserAsync(result.Id, result.Email, result.Name, result.SecurityStamp);
            return Results.Ok(new Response(result.ApiKeysRevoked));
        })
        .WithName("SignOutEverywhere")
        .WithTags("Account")
        .WithSummary("Sign out all other sessions")
        .WithDescription("Ends every session of the account except the caller's, whose cookie is refreshed. With `revokeApiKeys` it also deletes all API keys.")
        .Produces<Response>(200)
        .RequireAuthorization(AuthPolicies.SessionOnly)
        .RequireAuthLimits();
}
