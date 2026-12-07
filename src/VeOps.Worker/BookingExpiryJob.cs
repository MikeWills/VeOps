using VeOps.Core.Booking;
using VeOps.Core.Entities;
using VeOps.Core.Jobs;

namespace VeOps.Worker;

/// <summary>
/// Expires pending booking requests whose every offered time has passed (#580). Hourly, per team;
/// see <see cref="BookingExpiryService"/>.
/// </summary>
public class BookingExpiryJob(IServiceScopeFactory scopeFactory, IConfiguration configuration, ILogger<BookingExpiryJob> logger)
    : PerTeamDailyJob(scopeFactory, configuration, logger, JobSchedules.BookingExpiry)
{
    protected override async Task<object?> RunForTeamAsync(IServiceProvider scopedServices, Team team, CancellationToken cancellationToken) =>
        await scopedServices.GetRequiredService<BookingExpiryService>().ExpireAsync(team.Id, cancellationToken);
}
