using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;

using Npgsql;

namespace Moonlight.Tests;

// The database telling a booking that somebody else got the slot first. The booking path turns these into 409 SLOT_TAKEN
// instead of a 500 and logs the exception type; anything else must stay a real error.
public sealed class BookingConflictTests
{
    private static PostgresException Pg(string sqlState, string? constraint = null) =>
        new("message", "ERROR", "ERROR", sqlState, constraintName: constraint);

    [Theory]
    [InlineData(PostgresErrorCodes.UniqueViolation, "ux_appointments_active_slot", true)]
    // A unique violation on any other constraint is a bug, not a lost race.
    [InlineData(PostgresErrorCodes.UniqueViolation, "ux_users_phone", false)]
    [InlineData(PostgresErrorCodes.ExclusionViolation, null, true)]
    [InlineData(PostgresErrorCodes.SerializationFailure, null, true)]
    [InlineData(PostgresErrorCodes.DeadlockDetected, null, true)]
    [InlineData(PostgresErrorCodes.LockNotAvailable, null, true)]
    [InlineData(PostgresErrorCodes.SyntaxError, null, false)]
    [InlineData(PostgresErrorCodes.NotNullViolation, null, false)]
    public void Only_a_lost_race_counts_as_a_conflict(string sqlState, string? constraint, bool conflict)
    {
        Assert.Equal(conflict, Pg(sqlState, constraint).IsBookingConflict());
    }

    [Fact]
    public void A_conflict_wrapped_by_ef_is_still_a_conflict()
    {
        var wrapped = new DbUpdateException("Save failed", Pg(PostgresErrorCodes.UniqueViolation, "ux_appointments_active_slot"));

        Assert.True(wrapped.IsBookingConflict());
    }

    [Fact]
    public void Anything_else_is_not_a_conflict()
    {
        Assert.False(new InvalidOperationException("boom").IsBookingConflict());
        Assert.False(new NpgsqlException("The connection pool has been exhausted").IsBookingConflict());
    }
}
