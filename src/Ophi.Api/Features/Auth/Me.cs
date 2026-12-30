using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Ophi.Api.Common.Exceptions;
using Ophi.Api.Common.Extensions;
using Ophi.Domain.Entities;
using Ophi.Infrastructure.Email;
using Ophi.Infrastructure.Persistence;

namespace Ophi.Api.Features.Auth;

public static class Me
{
    private static readonly DateTime StartedAt = Process.GetCurrentProcess().StartTime.ToUniversalTime();

    public static void MapMeEndpoint(this IEndpointRouteBuilder routes) =>
        routes.MapGet("/api/v1/auth/me", async (HttpContext context, OphiDbContext dbContext, IEmailService emailService, TimeProvider timeProvider, CancellationToken cancellationToken) =>
        {
            // From the row, not the cookie claims: another browser may have changed the name or email since sign-in.
            var id = context.User.GetUserId();
            var user = await dbContext.Users.AsNoTracking()
                .Where(u => u.Id == id)
                .Select(u => new { u.Id, u.Email, u.Name, u.EmailVerified })
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new UnauthorizedException();

            var heartbeat = await dbContext.WorkerHeartbeats.AsNoTracking().FirstOrDefaultAsync(cancellationToken);

            return Results.Ok(new
            {
                id = user.Id,
                email = user.Email,
                name = user.Name,
                emailUnverified = !user.EmailVerified && emailService.IsConfigured,
                checksStalledSince = WorkerHeartbeat.StalledSince(heartbeat, StartedAt, timeProvider.GetUtcNow().UtcDateTime)
            });
        })
        .WithName("Me")
        .WithTags("Auth")
        .WithSummary("Get current user profile")
        .WithDescription("Returns the ID, email, and name of the currently authenticated user. `emailUnverified` is true while alert mail waits for the confirmation link; `checksStalledSince` is set while the price-check worker is not running. Used by the frontend to verify session state.")
        .Produces(200)
        .RequireAuthorization();
}
